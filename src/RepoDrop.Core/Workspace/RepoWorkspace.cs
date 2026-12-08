using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RepoDrop.Core.Apt;
using RepoDrop.Core.Deb;
using RepoDrop.Core.Ipa;
using RepoDrop.Core.Models;

namespace RepoDrop.Core.Workspace;

/// <summary>
/// Manages repository state (repo.json), package storage (debs/, ipas/), and synchronized APT metadata generation.
/// </summary>
public sealed class RepoWorkspace
{
    private readonly object gate = new();

    public string RootPath { get; }
    public string DebsPath => Path.Combine(RootPath, "debs");
    public string IpasPath => Path.Combine(RootPath, "ipas");
    public string DepictionsPath => Path.Combine(RootPath, "depictions");
    public string ManifestPath => Path.Combine(RootPath, "repo.json");

    public RepoWorkspace(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        RootPath = Path.GetFullPath(rootPath);
    }

    public static string GetAppDataDirectory()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RepoDrop");

    public static string GetDefaultRepoPointerPath()
        => Path.Combine(GetAppDataDirectory(), "workspace.json");

    public static string ResolveDefaultRepoPath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(explicitPath);

        string? env = Environment.GetEnvironmentVariable("REPODROP_DIR");
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env);

        string pointerPath = GetDefaultRepoPointerPath();
        if (File.Exists(pointerPath))
        {
            try
            {
                string json = File.ReadAllText(pointerPath, Encoding.UTF8);
                var ptr = JsonSerializer.Deserialize(json, RepoJsonContext.Default.WorkspacePointer);
                if (!string.IsNullOrWhiteSpace(ptr?.DefaultRepoPath))
                    return Path.GetFullPath(ptr.DefaultRepoPath);
            }
            catch
            {
            }
        }

        return Path.Combine(GetAppDataDirectory(), "default-repo");
    }

    public static void SaveDefaultRepoPath(string repoPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoPath);
        string full = Path.GetFullPath(repoPath);
        Directory.CreateDirectory(GetAppDataDirectory());
        string json = JsonSerializer.Serialize(
            new WorkspacePointer { DefaultRepoPath = full },
            RepoJsonContext.Default.WorkspacePointer);
        AptMetadataBuilder.WriteFileAtomic(GetDefaultRepoPointerPath(), Encoding.UTF8.GetBytes(json));
    }

    public RepoManifest Initialize(Action<RepoConfig>? configure = null, string? baseUrl = null)
    {
        lock (gate)
        {
            Directory.CreateDirectory(RootPath);
            Directory.CreateDirectory(DebsPath);
            Directory.CreateDirectory(IpasPath);
            Directory.CreateDirectory(DepictionsPath);

            var manifest = File.Exists(ManifestPath) ? LoadUnsafe() : new RepoManifest();
            configure?.Invoke(manifest.Config);
            RefreshHotIpaStubsUnsafe(manifest, baseUrl);
            SaveUnsafe(manifest);
            AptMetadataBuilder.RebuildAll(RootPath, manifest, baseUrl);
            return manifest;
        }
    }

    public RepoManifest Load()
    {
        lock (gate)
        {
            return LoadUnsafe();
        }
    }

    public AddDebResult AddDeb(string sourceFilePath, bool enabled = true, bool replaceSamePackage = false, string? baseUrl = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);
        string fullSource = Path.GetFullPath(sourceFilePath);
        var meta = DebInspector.Inspect(fullSource);

        lock (gate)
        {
            return RegisterDebLocked(
                meta: meta,
                copyOrBuildDeb: destPath =>
                {
                    if (!string.Equals(fullSource, destPath, StringComparison.OrdinalIgnoreCase))
                        File.Copy(fullSource, destPath, overwrite: true);
                },
                enabled: enabled,
                replaceSamePackage: replaceSamePackage,
                baseUrl: baseUrl,
                sourceKind: "deb");
        }
    }

    public AddDebResult AddIpa(
        string ipaFilePath,
        string architecture = "iphoneos-arm",
        bool enabled = true,
        bool replaceSamePackage = false,
        string? baseUrl = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ipaFilePath);
        string fullIpa = Path.GetFullPath(ipaFilePath);
        var ipaMeta = IpaInspector.Inspect(fullIpa);

        string safeArch = string.IsNullOrWhiteSpace(architecture) ? "iphoneos-arm" : architecture.Trim();
        string localIpaName = $"{SanitizeFileToken(ipaMeta.BundleId)}_{SanitizeFileToken(ipaMeta.Version)}.ipa";

        lock (gate)
        {
            Directory.CreateDirectory(RootPath);
            Directory.CreateDirectory(DebsPath);
            Directory.CreateDirectory(IpasPath);

            string destIpaPath = Path.Combine(IpasPath, localIpaName);
            if (!string.Equals(fullIpa, destIpaPath, StringComparison.OrdinalIgnoreCase))
                File.Copy(fullIpa, destIpaPath, overwrite: true);

            string tempDeb = Path.Combine(DebsPath, $".tmp_{Guid.NewGuid():N}.deb");
            try
            {
                DebBuilder.BuildDebFromLocalIpa(destIpaPath, ipaMeta, tempDeb, safeArch);
                var debMeta = DebInspector.Inspect(tempDeb);
                return RegisterDebLocked(
                    meta: debMeta,
                    copyOrBuildDeb: destPath => File.Move(tempDeb, destPath, overwrite: true),
                    enabled: enabled,
                    replaceSamePackage: replaceSamePackage,
                    baseUrl: baseUrl,
                    sourceKind: "ipa",
                    localIpaFileName: localIpaName,
                    appFolderName: ipaMeta.AppFolderName);
            }
            finally
            {
                if (File.Exists(tempDeb))
                    try { File.Delete(tempDeb); } catch { }
            }
        }
    }

    public AddDebResult AddHotIpa(
        string remoteUrl,
        string? displayName = null,
        string? packageId = null,
        string? version = null,
        string architecture = "iphoneos-arm",
        string? description = null,
        bool enabled = true,
        bool replaceSamePackage = false,
        string? baseUrl = null)
    {
        string normalizedRemote = GoogleDriveUrlHelper.NormalizeDownloadUrl(remoteUrl);
        string safeName = string.IsNullOrWhiteSpace(displayName)
            ? (GoogleDriveUrlHelper.TryExtractDriveFileId(remoteUrl, out string driveId)
                ? $"Drive IPA ({driveId[..Math.Min(8, driveId.Length)]})"
                : InferNameFromUrl(normalizedRemote))
            : displayName.Trim();

        string safePkg = string.IsNullOrWhiteSpace(packageId)
            ? $"com.repodrop.hot.{IpaInspector.SanitizePackageId(safeName)}"
            : IpaInspector.SanitizePackageId(packageId);
        string safeVer = IpaInspector.SanitizeDebianVersion(string.IsNullOrWhiteSpace(version) ? "1.0" : version);
        string safeArch = string.IsNullOrWhiteSpace(architecture) ? "iphoneos-arm" : architecture.Trim();
        string safeDesc = string.IsNullOrWhiteSpace(description)
            ? $"Cài nóng trực tiếp từ {(GoogleDriveUrlHelper.IsGoogleDriveUrl(remoteUrl) ? "Google Drive" : "liên kết từ xa")} qua RepoDrop."
            : description.Trim();

        lock (gate)
        {
            Directory.CreateDirectory(RootPath);
            Directory.CreateDirectory(DebsPath);
            var manifest = File.Exists(ManifestPath) ? LoadUnsafe() : new RepoManifest();

            string effectiveBase = ResolveEffectiveBaseUrl(manifest, baseUrl);
            string proxyUrl = $"{effectiveBase.TrimEnd('/')}/hot-ipa/{Uri.EscapeDataString(safePkg)}.ipa";

            string tempDeb = Path.Combine(DebsPath, $".tmp_{Guid.NewGuid():N}.deb");
            try
            {
                DebBuilder.BuildHotIpaStubDeb(
                    packageId: safePkg,
                    displayName: safeName,
                    version: safeVer,
                    architecture: safeArch,
                    description: safeDesc,
                    hotProxyUrl: proxyUrl,
                    fallbackDirectUrl: normalizedRemote,
                    outputDebPath: tempDeb);

                var debMeta = DebInspector.Inspect(tempDeb);
                return RegisterDebLocked(
                    meta: debMeta,
                    copyOrBuildDeb: destPath => File.Move(tempDeb, destPath, overwrite: true),
                    enabled: enabled,
                    replaceSamePackage: replaceSamePackage,
                    baseUrl: effectiveBase,
                    sourceKind: "hot-ipa",
                    remoteUrl: normalizedRemote);
            }
            finally
            {
                if (File.Exists(tempDeb))
                    try { File.Delete(tempDeb); } catch { }
            }
        }
    }

    public IReadOnlyList<AddDebResult> AddDirectory(string dirPath, bool enabled = true, bool replaceSamePackage = false, string? baseUrl = null)
    {
        if (!Directory.Exists(dirPath))
            throw new DirectoryNotFoundException($"Directory not found: {dirPath}");

        var results = new List<AddDebResult>();
        foreach (string debFile in Directory.GetFiles(dirPath, "*.deb", SearchOption.TopDirectoryOnly)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            results.Add(AddDeb(debFile, enabled, replaceSamePackage, baseUrl));
        }
        foreach (string ipaFile in Directory.GetFiles(dirPath, "*.ipa", SearchOption.TopDirectoryOnly)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            results.Add(AddIpa(ipaFile, "iphoneos-arm", enabled, replaceSamePackage, baseUrl));
        }

        return results;
    }

    public int Remove(string selector, string? baseUrl = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selector);

        lock (gate)
        {
            var manifest = LoadUnsafe();
            int removed = 0;

            for (int i = manifest.Packages.Count - 1; i >= 0; i--)
            {
                var pkg = manifest.Packages[i];
                if (Matches(pkg, selector))
                {
                    string filePath = Path.Combine(DebsPath, pkg.FileName);
                    if (File.Exists(filePath))
                        File.Delete(filePath);
                    if (!string.IsNullOrWhiteSpace(pkg.LocalIpaFileName))
                    {
                        string ipaPath = Path.Combine(IpasPath, pkg.LocalIpaFileName);
                        if (File.Exists(ipaPath))
                            File.Delete(ipaPath);
                    }
                    manifest.Packages.RemoveAt(i);
                    removed++;
                }
            }

            if (removed > 0)
            {
                SaveUnsafe(manifest);
                AptMetadataBuilder.RebuildAll(RootPath, manifest, baseUrl);
            }

            return removed;
        }
    }

    public int SetEnabled(string selector, bool enabled, string? baseUrl = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selector);

        lock (gate)
        {
            var manifest = LoadUnsafe();
            bool matchAll = string.Equals(selector.Trim(), "all", StringComparison.OrdinalIgnoreCase);
            int matched = 0;

            foreach (var pkg in manifest.Packages)
            {
                if (matchAll || Matches(pkg, selector))
                {
                    pkg.Enabled = enabled;
                    matched++;
                }
            }

            if (matched > 0)
            {
                RefreshHotIpaStubsUnsafe(manifest, baseUrl);
                SaveUnsafe(manifest);
                AptMetadataBuilder.RebuildAll(RootPath, manifest, baseUrl);
            }

            return matched;
        }
    }

    public RepoManifest UpdateConfig(Action<RepoConfig> mutator, string? baseUrl = null)
    {
        ArgumentNullException.ThrowIfNull(mutator);

        lock (gate)
        {
            var manifest = File.Exists(ManifestPath) ? LoadUnsafe() : new RepoManifest();
            mutator(manifest.Config);
            RefreshHotIpaStubsUnsafe(manifest, baseUrl);
            SaveUnsafe(manifest);
            AptMetadataBuilder.RebuildAll(RootPath, manifest, baseUrl);
            return manifest;
        }
    }

    public void Rebuild(string? baseUrl = null)
    {
        lock (gate)
        {
            Directory.CreateDirectory(RootPath);
            Directory.CreateDirectory(DebsPath);
            Directory.CreateDirectory(IpasPath);
            var manifest = File.Exists(ManifestPath) ? LoadUnsafe() : new RepoManifest();
            RefreshHotIpaStubsUnsafe(manifest, baseUrl);
            SaveUnsafe(manifest);
            AptMetadataBuilder.RebuildAll(RootPath, manifest, baseUrl);
        }
    }

    public bool IsDebDownloadAllowed(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        lock (gate)
        {
            if (!File.Exists(ManifestPath))
                return false;

            var manifest = LoadUnsafe();
            return manifest.Packages.Any(p =>
                p.Enabled
                && string.Equals(p.FileName, fileName, StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(DebsPath, p.FileName)));
        }
    }

    public bool IsIpaDownloadAllowed(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        lock (gate)
        {
            if (!File.Exists(ManifestPath))
                return false;

            var manifest = LoadUnsafe();
            return manifest.Packages.Any(p =>
                p.Enabled
                && string.Equals(p.LocalIpaFileName, fileName, StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(IpasPath, fileName)));
        }
    }

    public bool TryGetHotIpaTarget(string packageOrSlug, out RepoPackageEntry? entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(packageOrSlug))
            return false;

        string clean = packageOrSlug.Trim();
        if (clean.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase))
            clean = clean[..^4];

        lock (gate)
        {
            if (!File.Exists(ManifestPath))
                return false;

            var manifest = LoadUnsafe();
            entry = manifest.Packages.FirstOrDefault(p =>
                p.Enabled &&
                string.Equals(p.SourceKind, "hot-ipa", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(p.RemoteUrl) &&
                string.Equals(p.Package, clean, StringComparison.OrdinalIgnoreCase));
            return entry is not null;
        }
    }

    public bool IsDepictionAllowed(string depictionFileName)
    {
        if (string.IsNullOrWhiteSpace(depictionFileName) || !depictionFileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return false;

        string packageId = depictionFileName[..^5];
        lock (gate)
        {
            if (!File.Exists(ManifestPath))
                return false;

            var manifest = LoadUnsafe();
            return manifest.Packages.Any(p =>
                p.Enabled && string.Equals(p.Package, packageId, StringComparison.OrdinalIgnoreCase));
        }
    }

    private AddDebResult RegisterDebLocked(
        DebControlMetadata meta,
        Action<string> copyOrBuildDeb,
        bool enabled,
        bool replaceSamePackage,
        string? baseUrl,
        string sourceKind,
        string? remoteUrl = null,
        string? localIpaFileName = null,
        string? appFolderName = null)
    {
        Directory.CreateDirectory(RootPath);
        Directory.CreateDirectory(DebsPath);
        var manifest = File.Exists(ManifestPath) ? LoadUnsafe() : new RepoManifest();

        string targetFileName = BuildCanonicalDebFileName(meta);
        string destPath = Path.Combine(DebsPath, targetFileName);
        copyOrBuildDeb(destPath);

        bool replaced = false;
        int existingByFile = manifest.Packages.FindIndex(p =>
            string.Equals(p.FileName, targetFileName, StringComparison.OrdinalIgnoreCase));

        if (existingByFile >= 0)
        {
            manifest.Packages.RemoveAt(existingByFile);
            replaced = true;
        }
        else if (replaceSamePackage)
        {
            for (int i = manifest.Packages.Count - 1; i >= 0; i--)
            {
                if (string.Equals(manifest.Packages[i].Package, meta.Package, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(manifest.Packages[i].Architecture, meta.Architecture, StringComparison.OrdinalIgnoreCase))
                {
                    string oldDeb = Path.Combine(DebsPath, manifest.Packages[i].FileName);
                    if (File.Exists(oldDeb) && !string.Equals(manifest.Packages[i].FileName, targetFileName, StringComparison.OrdinalIgnoreCase))
                        File.Delete(oldDeb);
                    manifest.Packages.RemoveAt(i);
                    replaced = true;
                }
            }
        }

        var entry = new RepoPackageEntry
        {
            FileName = targetFileName,
            Package = meta.Package,
            Name = meta.Name,
            Version = meta.Version,
            Architecture = meta.Architecture,
            Section = meta.Section,
            Description = meta.Description,
            Author = meta.Author,
            Maintainer = meta.Maintainer,
            Depends = meta.Depends,
            InstalledSize = meta.InstalledSize,
            Size = meta.Size,
            Md5 = meta.Md5,
            Sha1 = meta.Sha1,
            Sha256 = meta.Sha256,
            Enabled = enabled,
            AddedUtc = DateTimeOffset.UtcNow,
            SourceKind = sourceKind,
            RemoteUrl = remoteUrl,
            LocalIpaFileName = localIpaFileName,
            AppFolderName = appFolderName,
            ExtraFields = meta.ExtraFields.Count > 0 ? meta.ExtraFields : null
        };

        manifest.Packages.Add(entry);
        SaveUnsafe(manifest);
        AptMetadataBuilder.RebuildAll(RootPath, manifest, baseUrl);
        return new AddDebResult(entry, replaced);
    }

    private void RefreshHotIpaStubsUnsafe(RepoManifest manifest, string? baseUrl)
    {
        string effectiveBase = ResolveEffectiveBaseUrl(manifest, baseUrl);
        if (string.IsNullOrWhiteSpace(effectiveBase))
            return;

        foreach (var pkg in manifest.Packages)
        {
            if (!string.Equals(pkg.SourceKind, "hot-ipa", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(pkg.RemoteUrl))
                continue;

            string destPath = Path.Combine(DebsPath, pkg.FileName);
            string proxyUrl = $"{effectiveBase.TrimEnd('/')}/hot-ipa/{Uri.EscapeDataString(pkg.Package)}.ipa";
            DebBuilder.BuildHotIpaStubDeb(
                packageId: pkg.Package,
                displayName: pkg.Name,
                version: pkg.Version,
                architecture: string.IsNullOrWhiteSpace(pkg.Architecture) ? "iphoneos-arm" : pkg.Architecture,
                description: pkg.Description,
                hotProxyUrl: proxyUrl,
                fallbackDirectUrl: pkg.RemoteUrl,
                outputDebPath: destPath);

            byte[] bytes = File.ReadAllBytes(destPath);
            pkg.Size = bytes.LongLength;
            pkg.Md5 = Convert.ToHexStringLower(MD5.HashData(bytes));
            pkg.Sha1 = Convert.ToHexStringLower(SHA1.HashData(bytes));
            pkg.Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        }
    }

    private static string ResolveEffectiveBaseUrl(RepoManifest manifest, string? explicitBaseUrl)
    {
        if (!string.IsNullOrWhiteSpace(explicitBaseUrl))
            return explicitBaseUrl.TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(manifest.Config.BaseUrlOverride))
            return manifest.Config.BaseUrlOverride!.TrimEnd('/');
        return $"http://{Network.NetworkDiscovery.GetPreferredLanIp()}:{manifest.Config.Port}";
    }

    private static string InferNameFromUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            string seg = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(uri.AbsolutePath));
            if (!string.IsNullOrWhiteSpace(seg))
                return seg;
        }
        return "Remote IPA App";
    }

    private static bool Matches(RepoPackageEntry entry, string selector)
    {
        string clean = selector.Trim();
        return string.Equals(entry.Package, clean, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.FileName, clean, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Name, clean, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildCanonicalDebFileName(DebControlMetadata meta)
    {
        string safePkg = SanitizeFileToken(meta.Package);
        string safeVer = SanitizeFileToken(meta.Version);
        string safeArch = SanitizeFileToken(meta.Architecture);
        return $"{safePkg}_{safeVer}_{safeArch}.deb";
    }

    private static string SanitizeFileToken(string token)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(token.Length);
        foreach (char c in token.Trim())
        {
            if (Array.IndexOf(invalid, c) >= 0 || c == '/' || c == '\\' || c == ':' || c == ' ')
                sb.Append('_');
            else
                sb.Append(c);
        }

        return sb.Length > 0 ? sb.ToString() : "package";
    }

    private RepoManifest LoadUnsafe()
    {
        if (!File.Exists(ManifestPath))
            return new RepoManifest();

        string json = File.ReadAllText(ManifestPath, Encoding.UTF8);
        return JsonSerializer.Deserialize(json, RepoJsonContext.Default.RepoManifest) ?? new RepoManifest();
    }

    private void SaveUnsafe(RepoManifest manifest)
    {
        string json = JsonSerializer.Serialize(manifest, RepoJsonContext.Default.RepoManifest);
        AptMetadataBuilder.WriteFileAtomic(ManifestPath, Encoding.UTF8.GetBytes(json));
    }
}
