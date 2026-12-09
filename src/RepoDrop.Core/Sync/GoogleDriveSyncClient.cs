using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using RepoDrop.Core.Models;
using RepoDrop.Core.Workspace;

namespace RepoDrop.Core.Sync;

public sealed class GoogleDriveSyncClient
{
    private readonly HttpClient http;

    public GoogleDriveSyncClient(HttpClient http)
    {
        this.http = http;
    }

    public async Task<(List<SyncItemOutcome> Outcomes, string? Marker)> SyncAsync(
        RepoWorkspace workspace,
        SyncSourceConfig source,
        string? baseUrl,
        CancellationToken ct)
    {
        string? apiKey = string.IsNullOrWhiteSpace(source.DriveApiKey) ? null : source.DriveApiKey.Trim();
        string? oauthToken = string.IsNullOrWhiteSpace(source.DriveOAuthToken) ? null : source.DriveOAuthToken.Trim();
        if (apiKey is null && oauthToken is null)
            throw new InvalidDataException("Google Drive sync requires either an API Key or an OAuth Bearer Token.");

        var files = new List<GoogleDriveFileDto>();
        if (!string.IsNullOrWhiteSpace(source.DriveFolderId))
        {
            string folderId = source.DriveFolderId.Trim();
            string? pageToken = null;
            do
            {
                string query = Uri.EscapeDataString($"'{folderId}' in parents and trashed = false");
                string url = $"https://www.googleapis.com/drive/v3/files?q={query}&fields=nextPageToken,files(id,name,mimeType,size,md5Checksum,modifiedTime)&pageSize=100&supportsAllDrives=true&includeItemsFromAllDrives=true";
                if (!string.IsNullOrWhiteSpace(pageToken))
                    url += "&pageToken=" + Uri.EscapeDataString(pageToken);
                if (apiKey is not null)
                    url += "&key=" + Uri.EscapeDataString(apiKey);

                using var req = CreateRequest(url, oauthToken);
                using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    throw new HttpRequestException($"Google Drive list API returned HTTP {(int)resp.StatusCode}: {Truncate(body, 220)}");
                }

                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var list = JsonSerializer.Deserialize(json, RepoJsonContext.Default.GoogleDriveFileListDto);
                if (list?.Files is not null)
                    files.AddRange(list.Files);
                pageToken = list?.NextPageToken;
            }
            while (!string.IsNullOrWhiteSpace(pageToken));
        }
        else if (!string.IsNullOrWhiteSpace(source.DriveFileId))
        {
            string fileId = source.DriveFileId.Trim();
            string url = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(fileId)}?fields=id,name,mimeType,size,md5Checksum,modifiedTime&supportsAllDrives=true";
            if (apiKey is not null)
                url += "&key=" + Uri.EscapeDataString(apiKey);

            using var req = CreateRequest(url, oauthToken);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new HttpRequestException($"Google Drive file API returned HTTP {(int)resp.StatusCode}: {Truncate(body, 220)}");
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var file = JsonSerializer.Deserialize(json, RepoJsonContext.Default.GoogleDriveFileDto);
            if (file is not null)
                files.Add(file);
        }
        else
        {
            throw new InvalidDataException("Google Drive source requires either DriveFolderId or DriveFileId.");
        }

        var candidates = files
            .Where(f => !string.IsNullOrWhiteSpace(f.Id) && !string.IsNullOrWhiteSpace(f.Name))
            .Select(f =>
            {
                long size = long.TryParse(f.Size, NumberStyles.Integer, CultureInfo.InvariantCulture, out long s) ? s : 0;
                string dlUrl = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(f.Id!)}?alt=media&supportsAllDrives=true";
                if (apiKey is not null)
                    dlUrl += "&key=" + Uri.EscapeDataString(apiKey);
                return new SyncAssetCandidate(
                    Id: $"gdrive:{f.Id}",
                    Name: f.Name!,
                    DownloadUrl: dlUrl,
                    Size: size,
                    Md5: f.Md5Checksum?.ToLowerInvariant());
            })
            .ToList();

        var selected = AssetSelectionHelper.SelectAssets(candidates, source.PreferKind, source.AssetPattern);
        var outcomes = new List<SyncItemOutcome>();
        if (selected.Count == 0)
        {
            outcomes.Add(new SyncItemOutcome
            {
                SourceId = source.Id,
                SourceName = source.Name,
                AssetName = source.DriveFolderId ?? source.DriveFileId ?? "gdrive",
                Action = "Skipped",
                Message = "No matching .deb or .ipa files found in Google Drive source."
            });
            return (outcomes, null);
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "RepoDropSync_GDrive_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);

        try
        {
            foreach (var asset in selected)
            {
                ct.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(asset.Md5) &&
                    workspace.HasMatchingSyncedPackage(source.Id, asset.Id, expectedMd5: asset.Md5))
                {
                    outcomes.Add(new SyncItemOutcome
                    {
                        SourceId = source.Id,
                        SourceName = source.Name,
                        AssetName = asset.Name,
                        Action = "Skipped",
                        Message = "Drive MD5 unchanged"
                    });
                    continue;
                }

                string localPath = Path.Combine(tempDir, Path.GetFileName(asset.Name));
                using var dlReq = CreateRequest(asset.DownloadUrl, oauthToken);
                using var dlResp = await http.SendAsync(dlReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!dlResp.IsSuccessStatusCode)
                    throw new HttpRequestException($"Failed to download Drive file '{asset.Name}': HTTP {(int)dlResp.StatusCode}");

                await using (var srcStream = await dlResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var dstStream = File.Create(localPath))
                {
                    await srcStream.CopyToAsync(dstStream, ct).ConfigureAwait(false);
                }

                outcomes.Add(GitHubSyncClient.IngestDownloadedPackage(
                    workspace, source, asset.Id, asset.Name, localPath, asset.Md5, baseUrl));
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        return (outcomes, $"{selected.Count} file(s)");
    }

    private static HttpRequestMessage CreateRequest(string url, string? oauthToken)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("RepoDrop/2.0");
        if (!string.IsNullOrWhiteSpace(oauthToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", oauthToken);
        return req;
    }

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max] + "...";
}
