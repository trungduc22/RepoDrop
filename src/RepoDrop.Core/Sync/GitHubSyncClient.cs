using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using RepoDrop.Core.Models;
using RepoDrop.Core.Workspace;

namespace RepoDrop.Core.Sync;

public sealed class GitHubSyncClient
{
    private readonly HttpClient http;

    public GitHubSyncClient(HttpClient http)
    {
        this.http = http;
    }

    public async Task<(List<SyncItemOutcome> Outcomes, string? TagOrSha)> SyncAsync(
        RepoWorkspace workspace,
        SyncSourceConfig source,
        string? baseUrl,
        CancellationToken ct)
    {
        var outcomes = new List<SyncItemOutcome>();
        string repo = NormalizeRepoSlug(source.Repository);
        string? token = ResolveToken(source.GitHubToken);

        var release = await FetchReleaseAsync(repo, source.IncludePrereleases, token, ct).ConfigureAwait(false);
        string? tagOrSha = release?.TagName;

        var candidates = new List<SyncAssetCandidate>();
        if (release?.Assets is not null)
        {
            foreach (var asset in release.Assets)
            {
                if (string.IsNullOrWhiteSpace(asset.Name) || string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
                    continue;
                string dlUrl = (!string.IsNullOrWhiteSpace(token) && asset.Id > 0)
                    ? $"https://api.github.com/repos/{repo}/releases/assets/{asset.Id}"
                    : asset.BrowserDownloadUrl;
                candidates.Add(new SyncAssetCandidate(
                    Id: $"gh-rel:{asset.Id}",
                    Name: asset.Name,
                    DownloadUrl: dlUrl,
                    Size: asset.Size,
                    Sha256: AssetSelectionHelper.NormalizeSha256Digest(asset.Digest)));
            }
        }

        var selected = AssetSelectionHelper.SelectAssets(candidates, source.PreferKind, source.AssetPattern);
        string tempDir = Path.Combine(Path.GetTempPath(), "RepoDropSync_GH_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);

        try
        {
            if (selected.Count > 0)
            {
                foreach (var asset in selected)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!string.IsNullOrWhiteSpace(asset.Sha256) &&
                        workspace.HasMatchingSyncedPackage(source.Id, asset.Id, expectedSha256: asset.Sha256))
                    {
                        outcomes.Add(new SyncItemOutcome
                        {
                            SourceId = source.Id,
                            SourceName = source.Name,
                            AssetName = asset.Name,
                            Action = "Skipped",
                            Message = $"Up-to-date ({tagOrSha ?? "latest"})"
                        });
                        continue;
                    }

                    string localFile = Path.Combine(tempDir, Path.GetFileName(asset.Name));
                    await DownloadFileAsync(asset.DownloadUrl, localFile, token, ct).ConfigureAwait(false);
                    var outcome = IngestDownloadedPackage(workspace, source, asset.Id, asset.Name, localFile, null, baseUrl);
                    outcomes.Add(outcome);
                }
            }

            if (source.IncludeActionsArtifacts || selected.Count == 0)
            {
                if (source.IncludeActionsArtifacts)
                {
                    var artifactOutcome = await TrySyncLatestWorkflowArtifactsAsync(
                        workspace, source, repo, token, tempDir, baseUrl, outcomes, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(artifactOutcome))
                        tagOrSha ??= artifactOutcome;
                }
                else if (selected.Count == 0)
                {
                    outcomes.Add(new SyncItemOutcome
                    {
                        SourceId = source.Id,
                        SourceName = source.Name,
                        AssetName = repo,
                        Action = "Skipped",
                        Message = release is null
                            ? "No GitHub Release found (enable Actions artifacts + token if needed)."
                            : $"Release {release.TagName} contains no matching .deb/.ipa assets."
                    });
                }
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        return (outcomes, tagOrSha);
    }

    private async Task<string?> TrySyncLatestWorkflowArtifactsAsync(
        RepoWorkspace workspace,
        SyncSourceConfig source,
        string repo,
        string? token,
        string tempDir,
        string? baseUrl,
        List<SyncItemOutcome> outcomes,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            outcomes.Add(new SyncItemOutcome
            {
                SourceId = source.Id,
                SourceName = source.Name,
                AssetName = repo,
                Action = "Skipped",
                Message = "GitHub Actions artifact download requires a GitHub Token."
            });
            return null;
        }

        using var runsReq = CreateGitHubRequest($"https://api.github.com/repos/{repo}/actions/runs?status=success&per_page=5", token);
        using var runsResp = await http.SendAsync(runsReq, ct).ConfigureAwait(false);
        if (!runsResp.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub Actions runs API returned HTTP {(int)runsResp.StatusCode} for {repo}.");

        string runsJson = await runsResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var runs = JsonSerializer.Deserialize(runsJson, RepoJsonContext.Default.GitHubWorkflowRunsResponseDto);
        var run = runs?.WorkflowRuns?.FirstOrDefault();
        if (run is null)
            return null;

        using var artReq = CreateGitHubRequest($"https://api.github.com/repos/{repo}/actions/runs/{run.Id}/artifacts", token);
        using var artResp = await http.SendAsync(artReq, ct).ConfigureAwait(false);
        if (!artResp.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub Actions artifacts API returned HTTP {(int)artResp.StatusCode} for {repo}.");

        string artJson = await artResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var artifacts = JsonSerializer.Deserialize(artJson, RepoJsonContext.Default.GitHubArtifactsResponseDto)?.Artifacts;
        if (artifacts is null || artifacts.Count == 0)
            return null;

        var extractedCandidates = new List<(SyncAssetCandidate Candidate, string LocalPath)>();
        foreach (var art in artifacts.Where(a => !a.Expired && !string.IsNullOrWhiteSpace(a.ArchiveDownloadUrl)))
        {
            string zipPath = Path.Combine(tempDir, $"artifact_{art.Id}.zip");
            await DownloadFileAsync(art.ArchiveDownloadUrl!, zipPath, token, ct).ConfigureAwait(false);

            string extractDir = Path.Combine(tempDir, $"extract_{art.Id}");
            Directory.CreateDirectory(extractDir);
            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

            foreach (string file in Directory.GetFiles(extractDir, "*.*", SearchOption.AllDirectories))
            {
                string fileName = Path.GetFileName(file);
                if (!AssetSelectionHelper.IsSupportedPackageFile(fileName))
                    continue;
                byte[] bytes = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
                string sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                extractedCandidates.Add((
                    new SyncAssetCandidate($"gh-art:{art.Id}:{fileName}", fileName, file, bytes.LongLength, Sha256: sha),
                    file));
            }
        }

        var selected = AssetSelectionHelper.SelectAssets(
            extractedCandidates.Select(x => x.Candidate),
            source.PreferKind,
            source.AssetPattern);

        foreach (var pick in selected)
        {
            var match = extractedCandidates.First(x => x.Candidate.Id == pick.Id);
            if (!string.IsNullOrWhiteSpace(pick.Sha256) &&
                workspace.HasMatchingSyncedPackage(source.Id, pick.Id, expectedSha256: pick.Sha256))
            {
                outcomes.Add(new SyncItemOutcome
                {
                    SourceId = source.Id,
                    SourceName = source.Name,
                    AssetName = pick.Name,
                    Action = "Skipped",
                    Message = $"Artifact up-to-date (run {run.Id})"
                });
                continue;
            }

            outcomes.Add(IngestDownloadedPackage(workspace, source, pick.Id, pick.Name, match.LocalPath, null, baseUrl));
        }

        return $"run-{run.Id}";
    }

    private async Task<GitHubReleaseDto?> FetchReleaseAsync(string repo, bool includePrereleases, string? token, CancellationToken ct)
    {
        if (!includePrereleases)
        {
            using var req = CreateGitHubRequest($"https://api.github.com/repos/{repo}/releases/latest", token);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.OK)
            {
                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return JsonSerializer.Deserialize(json, RepoJsonContext.Default.GitHubReleaseDto);
            }
            if (resp.StatusCode != HttpStatusCode.NotFound)
                throw new HttpRequestException($"GitHub Releases API returned HTTP {(int)resp.StatusCode} for {repo}.");
        }

        using var listReq = CreateGitHubRequest($"https://api.github.com/repos/{repo}/releases?per_page=10", token);
        using var listResp = await http.SendAsync(listReq, ct).ConfigureAwait(false);
        if (listResp.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!listResp.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub Releases API returned HTTP {(int)listResp.StatusCode} for {repo}.");

        string listJson = await listResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var releases = JsonSerializer.Deserialize(listJson, RepoJsonContext.Default.ListGitHubReleaseDto);
        return releases?.FirstOrDefault(r => !r.Draft && (includePrereleases || !r.Prerelease));
    }

    private async Task DownloadFileAsync(string url, string destPath, string? token, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("RepoDrop/2.0");
        if (url.Contains("/releases/assets/", StringComparison.OrdinalIgnoreCase))
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        if (!string.IsNullOrWhiteSpace(token) && url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Failed to download '{url}': HTTP {(int)resp.StatusCode}");

        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = File.Create(destPath);
        await src.CopyToAsync(dst, ct).ConfigureAwait(false);
    }

    private static HttpRequestMessage CreateGitHubRequest(string url, string? token)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("RepoDrop/2.0");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        if (!string.IsNullOrWhiteSpace(token))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    internal static SyncItemOutcome IngestDownloadedPackage(
        RepoWorkspace workspace,
        SyncSourceConfig source,
        string assetId,
        string fileName,
        string localFilePath,
        string? sourceMd5,
        string? baseUrl)
    {
        bool isIpa = fileName.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase);
        AddDebResult res = isIpa
            ? workspace.AddIpa(
                localFilePath,
                architecture: AssetSelectionHelper.InferArchitectureFromFileName(fileName, source.DefaultArchitecture),
                enabled: true,
                replaceSamePackage: true,
                baseUrl: baseUrl,
                syncSourceId: source.Id,
                sourceAssetId: assetId,
                sourceMd5: sourceMd5)
            : workspace.AddDeb(
                localFilePath,
                enabled: true,
                replaceSamePackage: true,
                baseUrl: baseUrl,
                syncSourceId: source.Id,
                sourceAssetId: assetId,
                sourceMd5: sourceMd5);

        return new SyncItemOutcome
        {
            SourceId = source.Id,
            SourceName = source.Name,
            AssetName = fileName,
            Action = res.ReplacedExisting ? "Updated" : "Added",
            PackageId = res.Entry.Package,
            Version = res.Entry.Version,
            Architecture = res.Entry.Architecture,
            Message = isIpa
                ? $"Converted IPA -> {res.Entry.FileName}"
                : $"Imported {res.Entry.FileName}"
        };
    }

    private static string NormalizeRepoSlug(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidDataException("GitHub source requires repository slug (owner/repo).");

        string trimmed = raw.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = uri.AbsolutePath.Trim('/');
            if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed[..^4];
        }

        string[] parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            throw new InvalidDataException($"Invalid GitHub repository '{raw}'. Expected 'owner/repo'.");

        return $"{parts[0]}/{parts[1]}";
    }

    private static string? ResolveToken(string? configuredToken)
    {
        if (!string.IsNullOrWhiteSpace(configuredToken))
            return configuredToken.Trim();
        string? env = Environment.GetEnvironmentVariable("GITHUB_TOKEN")
            ?? Environment.GetEnvironmentVariable("GH_TOKEN");
        return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
    }
}
