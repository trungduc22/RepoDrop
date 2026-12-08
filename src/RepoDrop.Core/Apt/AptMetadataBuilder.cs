using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RepoDrop.Core.Models;
using SharpCompress.Compressors;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.ZStandard;

namespace RepoDrop.Core.Apt;

/// <summary>
/// Generates Cydia (Rootful) and Sileo (Rootful/Rootless) APT index files, Release digests, Sileo depictions, and index.html.
/// </summary>
public static class AptMetadataBuilder
{
    public static void RebuildAll(string repoRoot, RepoManifest manifest, string? baseUrl = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        ArgumentNullException.ThrowIfNull(manifest);

        Directory.CreateDirectory(repoRoot);
        string debsDir = Path.Combine(repoRoot, "debs");
        string depictionsDir = Path.Combine(repoRoot, "depictions");
        Directory.CreateDirectory(debsDir);
        Directory.CreateDirectory(depictionsDir);

        string effectiveBaseUrl = (baseUrl ?? manifest.Config.BaseUrlOverride ?? "").TrimEnd('/');

        var enabledPackages = manifest.Packages
            .Where(p => p.Enabled && File.Exists(Path.Combine(debsDir, p.FileName)))
            .OrderBy(p => p.Package, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Version, StringComparer.OrdinalIgnoreCase)
            .ToList();

        string packagesText = BuildPackagesText(enabledPackages, effectiveBaseUrl);
        byte[] packagesBytes = Encoding.UTF8.GetBytes(packagesText);
        byte[] gzBytes = CompressGzip(packagesBytes);
        byte[] bz2Bytes = CompressBZip2(packagesBytes);
        byte[] zstBytes = CompressZstd(packagesBytes);

        WriteFileAtomic(Path.Combine(repoRoot, "Packages"), packagesBytes);
        WriteFileAtomic(Path.Combine(repoRoot, "Packages.gz"), gzBytes);
        WriteFileAtomic(Path.Combine(repoRoot, "Packages.bz2"), bz2Bytes);
        WriteFileAtomic(Path.Combine(repoRoot, "Packages.zst"), zstBytes);

        string releaseText = BuildReleaseText(
            manifest.Config,
            enabledPackages,
            new (string Name, byte[] Data)[]
            {
                ("Packages", packagesBytes),
                ("Packages.gz", gzBytes),
                ("Packages.bz2", bz2Bytes),
                ("Packages.zst", zstBytes)
            });
        WriteFileAtomic(Path.Combine(repoRoot, "Release"), Encoding.UTF8.GetBytes(releaseText));

        SyncDepictions(depictionsDir, enabledPackages);

        string html = BuildIndexHtml(manifest.Config, enabledPackages, effectiveBaseUrl);
        WriteFileAtomic(Path.Combine(repoRoot, "index.html"), Encoding.UTF8.GetBytes(html));
    }

    public static string BuildPackagesText(IEnumerable<RepoPackageEntry> enabledPackages, string? baseUrl = null)
    {
        var sb = new StringBuilder();
        string cleanBase = (baseUrl ?? "").TrimEnd('/');

        foreach (var pkg in enabledPackages)
        {
            AppendField(sb, "Package", pkg.Package);
            AppendField(sb, "Version", pkg.Version);
            AppendField(sb, "Architecture", pkg.Architecture);
            AppendField(sb, "Name", string.IsNullOrWhiteSpace(pkg.Name) ? pkg.Package : pkg.Name);
            if (!string.IsNullOrWhiteSpace(pkg.Section))
                AppendField(sb, "Section", pkg.Section);
            if (!string.IsNullOrWhiteSpace(pkg.Maintainer))
                AppendField(sb, "Maintainer", pkg.Maintainer);
            if (!string.IsNullOrWhiteSpace(pkg.Author))
                AppendField(sb, "Author", pkg.Author);
            if (!string.IsNullOrWhiteSpace(pkg.InstalledSize))
                AppendField(sb, "Installed-Size", pkg.InstalledSize);
            if (!string.IsNullOrWhiteSpace(pkg.Depends))
                AppendField(sb, "Depends", pkg.Depends);

            if (pkg.ExtraFields is not null)
            {
                foreach (var kv in pkg.ExtraFields)
                    AppendField(sb, kv.Key, kv.Value);
            }

            AppendField(sb, "Filename", $"./debs/{pkg.FileName}");
            AppendField(sb, "Size", pkg.Size.ToString(CultureInfo.InvariantCulture));
            AppendField(sb, "MD5sum", pkg.Md5);
            AppendField(sb, "SHA1", pkg.Sha1);
            AppendField(sb, "SHA256", pkg.Sha256);

            if (!string.IsNullOrWhiteSpace(cleanBase))
                AppendField(sb, "SileoDepiction", $"{cleanBase}/depictions/{Uri.EscapeDataString(pkg.Package)}.json");

            string desc = string.IsNullOrWhiteSpace(pkg.Description)
                ? (string.IsNullOrWhiteSpace(pkg.Name) ? pkg.Package : pkg.Name)
                : pkg.Description;
            AppendField(sb, "Description", desc);
            sb.Append('\n');
        }

        return sb.ToString();
    }

    private static string BuildReleaseText(
        RepoConfig config,
        IReadOnlyCollection<RepoPackageEntry> enabledPackages,
        IReadOnlyList<(string Name, byte[] Data)> indexFiles)
    {
        var archs = enabledPackages
            .Select(p => p.Architecture)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(a => a, StringComparer.Ordinal)
            .ToList();

        if (archs.Count == 0)
            archs = ["iphoneos-arm", "iphoneos-arm64"];

        var sb = new StringBuilder();
        sb.Append("Origin: ").Append(SanitizeSingleLine(config.Origin)).Append('\n');
        sb.Append("Label: ").Append(SanitizeSingleLine(config.Label)).Append('\n');
        sb.Append("Suite: ").Append(SanitizeSingleLine(config.Suite)).Append('\n');
        sb.Append("Version: ").Append(SanitizeSingleLine(config.Version)).Append('\n');
        sb.Append("Codename: ").Append(SanitizeSingleLine(config.Codename)).Append('\n');
        sb.Append("Architectures: ").Append(string.Join(' ', archs)).Append('\n');
        sb.Append("Components: main\n");
        sb.Append("Description: ").Append(SanitizeSingleLine(config.Description)).Append('\n');

        sb.Append("MD5Sum:\n");
        foreach (var f in indexFiles)
            sb.Append(' ').Append(Convert.ToHexStringLower(MD5.HashData(f.Data))).Append(' ').Append(f.Data.Length.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(f.Name).Append('\n');

        sb.Append("SHA1:\n");
        foreach (var f in indexFiles)
            sb.Append(' ').Append(Convert.ToHexStringLower(SHA1.HashData(f.Data))).Append(' ').Append(f.Data.Length.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(f.Name).Append('\n');

        sb.Append("SHA256:\n");
        foreach (var f in indexFiles)
            sb.Append(' ').Append(Convert.ToHexStringLower(SHA256.HashData(f.Data))).Append(' ').Append(f.Data.Length.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(f.Name).Append('\n');

        return sb.ToString();
    }

    private static void SyncDepictions(string depictionsDir, IReadOnlyCollection<RepoPackageEntry> enabledPackages)
    {
        var keepFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pkg in enabledPackages)
        {
            string safeFile = $"{pkg.Package}.json";
            keepFiles.Add(safeFile);

            string title = string.IsNullOrWhiteSpace(pkg.Name) ? pkg.Package : pkg.Name;
            string archLabel = FormatArchitecture(pkg.Architecture);
            string desc = string.IsNullOrWhiteSpace(pkg.Description) ? title : pkg.Description.Replace("\n ", "\n");

            var doc = new SileoDepictionDocument
            {
                tabs =
                [
                    new SileoDepictionTab
                    {
                        tabname = "Details",
                        views =
                        [
                            new SileoDepictionView
                            {
                                @class = "DepictionHeaderView",
                                title = title,
                                useBoldText = true,
                                useBottomMargin = false
                            },
                            new SileoDepictionView
                            {
                                @class = "DepictionSubheaderView",
                                title = $"v{pkg.Version} · {archLabel}",
                                useBottomMargin = true
                            },
                            new SileoDepictionView
                            {
                                @class = "DepictionMarkdownView",
                                markdown = desc,
                                useSpacing = true
                            },
                            new SileoDepictionView { @class = "DepictionSeparatorView" },
                            new SileoDepictionView { @class = "DepictionTableTextView", title = "Package", text = pkg.Package },
                            new SileoDepictionView { @class = "DepictionTableTextView", title = "Version", text = pkg.Version },
                            new SileoDepictionView { @class = "DepictionTableTextView", title = "Architecture", text = archLabel },
                            new SileoDepictionView { @class = "DepictionTableTextView", title = "Size", text = FormatSize(pkg.Size) }
                        ]
                    }
                ]
            };

            if (!string.IsNullOrWhiteSpace(pkg.Author))
                doc.tabs[0].views.Add(new SileoDepictionView { @class = "DepictionTableTextView", title = "Author", text = pkg.Author });

            string json = JsonSerializer.Serialize(doc, RepoJsonContext.Default.SileoDepictionDocument);
            WriteFileAtomic(Path.Combine(depictionsDir, safeFile), Encoding.UTF8.GetBytes(json));
        }

        foreach (string existing in Directory.GetFiles(depictionsDir, "*.json"))
        {
            if (!keepFiles.Contains(Path.GetFileName(existing)))
                File.Delete(existing);
        }
    }

    private static string BuildIndexHtml(RepoConfig config, IReadOnlyCollection<RepoPackageEntry> enabledPackages, string baseUrl)
    {
        string displayUrl = string.IsNullOrWhiteSpace(baseUrl) ? "/" : baseUrl + "/";
        string sileoHref = string.IsNullOrWhiteSpace(baseUrl)
            ? "#"
            : $"sileo://source/{baseUrl}/";

        var items = new StringBuilder();
        foreach (var pkg in enabledPackages)
        {
            string title = System.Net.WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(pkg.Name) ? pkg.Package : pkg.Name);
            string ver = System.Net.WebUtility.HtmlEncode(pkg.Version);
            string arch = System.Net.WebUtility.HtmlEncode(FormatArchitecture(pkg.Architecture));
            string file = Uri.EscapeDataString(pkg.FileName);
            string size = System.Net.WebUtility.HtmlEncode(FormatSize(pkg.Size));
            string desc = System.Net.WebUtility.HtmlEncode(pkg.Description.Split('\n')[0]);
            string badge = pkg.SourceKind switch
            {
                "hot-ipa" => " · Drive Cài nóng",
                "ipa" => " · IPA",
                _ => ""
            };
            string extraBtn = pkg.SourceKind switch
            {
                "hot-ipa" => $"<a class=\"btn sec\" href=\"./hot-ipa/{Uri.EscapeDataString(pkg.Package)}.ipa\">Stream .ipa</a> ",
                "ipa" when !string.IsNullOrWhiteSpace(pkg.LocalIpaFileName) => $"<a class=\"btn sec\" href=\"./ipas/{Uri.EscapeDataString(pkg.LocalIpaFileName!)}\">Download .ipa</a> ",
                _ => ""
            };

            items.Append($"""
                  <div class="card">
                    <div class="row">
                      <div>
                        <div class="pkg">{title}</div>
                        <div class="meta">v{ver} · {arch} · {size}{badge}</div>
                        <div class="desc">{desc}</div>
                      </div>
                      <div class="actions">{extraBtn}<a class="btn" href="./debs/{file}">Download .deb</a></div>
                    </div>
                  </div>

                """);
        }

        if (enabledPackages.Count == 0)
        {
            items.Append("""
                  <div class="card">
                    <div class="meta">No packages are currently enabled for download.</div>
                  </div>
                """);
        }

        string safeLabel = System.Net.WebUtility.HtmlEncode(config.Label);
        string safeDesc = System.Net.WebUtility.HtmlEncode(config.Description);
        string safeDisplayUrl = System.Net.WebUtility.HtmlEncode(displayUrl);
        string safeSileoHref = System.Net.WebUtility.HtmlEncode(sileoHref);

        return $$"""
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width,initial-scale=1">
              <title>{{safeLabel}}</title>
              <style>
                body{font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif;background:#0f1115;color:#eef2f7;margin:0;padding:20px}
                .wrap{max-width:680px;margin:0 auto}
                h1{margin:0 0 6px;font-size:24px}
                .sub{color:#9ca8b8;margin:0 0 18px;font-size:14px}
                .hero{background:#181c23;border:1px solid #2b3240;border-radius:14px;padding:16px;margin-bottom:18px}
                .url{font-family:ui-monospace,SFMono-Regular,Menlo,monospace;background:#101319;padding:8px 10px;border-radius:8px;word-break:break-all;font-size:13px;margin:8px 0 12px}
                .actions{display:flex;gap:10px;flex-wrap:wrap}
                .btn{display:inline-block;background:#2563eb;color:#fff;text-decoration:none;padding:8px 14px;border-radius:9px;font-weight:600;font-size:14px;white-space:nowrap}
                .btn.sec{background:#272e3b}
                .card{background:#181c23;border:1px solid #262c38;border-radius:12px;padding:14px;margin-bottom:10px}
                .row{display:flex;justify-content:space-between;align-items:center;gap:12px;flex-wrap:wrap}
                .pkg{font-weight:600;font-size:16px}
                .meta{color:#9ca8b8;font-size:13px;margin-top:2px}
                .desc{color:#c9d2df;font-size:13px;margin-top:6px}
              </style>
            </head>
            <body>
              <div class="wrap">
                <h1>{{safeLabel}}</h1>
                <p class="sub">{{safeDesc}}</p>
                <div class="hero">
                  <div class="meta">Add this plain HTTP URL in Cydia or Sileo:</div>
                  <div class="url">{{safeDisplayUrl}}</div>
                  <div class="actions">
                    <a class="btn" href="{{safeSileoHref}}">Add to Sileo</a>
                  </div>
                </div>
                {{items}}
              </div>
            </body>
            </html>
            """;
    }

    public static string FormatArchitecture(string? arch) => arch?.Trim() switch
    {
        "iphoneos-arm" => "Rootful (iphoneos-arm)",
        "iphoneos-arm64" => "Rootless (iphoneos-arm64)",
        null or "" => "Unknown",
        var other => other
    };

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";
        if (bytes < 1024 * 1024)
            return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / (1024.0 * 1024.0):0.##} MB";
    }

    private static byte[] CompressGzip(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(data, 0, data.Length);
        return ms.ToArray();
    }

    private static byte[] CompressBZip2(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var bz = new BZip2Stream(ms, SharpCompress.Compressors.CompressionMode.Compress, decompressConcatenated: false))
            bz.Write(data, 0, data.Length);
        return ms.ToArray();
    }

    private static byte[] CompressZstd(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var zst = new CompressionStream(ms))
            zst.Write(data, 0, data.Length);
        return ms.ToArray();
    }

    private static void AppendField(StringBuilder sb, string key, string value)
    {
        string normalized = value.Replace("\r\n", "\n").Replace('\r', '\n');
        sb.Append(key).Append(": ").Append(normalized).Append('\n');
    }

    private static string SanitizeSingleLine(string value)
        => value.Replace("\r", " ").Replace("\n", " ").Trim();

    internal static void WriteFileAtomic(string destinationPath, byte[] bytes)
    {
        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tempPath = destinationPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
                try { File.Delete(tempPath); } catch { }
        }
    }
}
