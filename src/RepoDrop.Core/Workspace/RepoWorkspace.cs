using System.Text;
using System.Text.Json;
using RepoDrop.Core.Apt;
using RepoDrop.Core.Deb;
using RepoDrop.Core.Models;

namespace RepoDrop.Core.Workspace;

/// <summary>
/// Manages repository state (repo.json), package storage (debs/), and synchronized APT metadata generation.
/// </summary>
public sealed class RepoWorkspace
{
    private readonly object gate = new();

    public string RootPath { get; }
    public string DebsPath => Path.Combine(RootPath, "debs");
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
            Directory.CreateDirectory(DepictionsPath);

            var manifest = File.Exists(ManifestPath) ? LoadUnsafe() : new RepoManifest();
            configure?.Invoke(manifest.Config);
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
            Directory.CreateDirectory(RootPath);
            Directory.CreateDirectory(DebsPath);
            var manifest = File.Exists(ManifestPath) ? LoadUnsafe() : new RepoManifest();

            string targetFileName = BuildCanonicalDebFileName(meta);
            string destPath = Path.Combine(DebsPath, targetFileName);
            if (!string.Equals(fullSource, destPath, StringComparison.OrdinalIgnoreCase))
                File.Copy(fullSource, destPath, overwrite: true);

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
                ExtraFields = meta.ExtraFields.Count > 0 ? meta.ExtraFields : null
            };

            manifest.Packages.Add(entry);
            SaveUnsafe(manifest);
            AptMetadataBuilder.RebuildAll(RootPath, manifest, baseUrl);
            return new AddDebResult(entry, replaced);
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
            var manifest = File.Exists(ManifestPath) ? LoadUnsafe() : new RepoManifest();
            if (!File.Exists(ManifestPath))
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
