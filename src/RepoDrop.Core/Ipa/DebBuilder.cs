using System.IO.Compression;
using System.Text;
using RepoDrop.Core.Apt;
using RepoDrop.Core.Models;

namespace RepoDrop.Core.Ipa;

/// <summary>
/// Pure C# Debian .deb packager (ar archive + ustar tar.gz) for converting local .ipa apps
/// or generating lightweight hot-install stub .deb packages that stream Google Drive IPAs at install time.
/// </summary>
public static class DebBuilder
{
    public static void BuildDebFromLocalIpa(
        string ipaPath,
        IpaMetadata meta,
        string outputDebPath,
        string architecture = "iphoneos-arm")
    {
        var controlItems = new List<TarInput>
        {
            TarInput.File("control", Encoding.UTF8.GetBytes(BuildControlText(
                packageId: meta.BundleId,
                name: meta.DisplayName,
                version: meta.Version,
                architecture: architecture,
                installedSizeKb: Math.Max(64, (int)Math.Ceiling(meta.Size * 1.4 / 1024.0)),
                depends: $"firmware (>= {meta.MinimumOSVersion})",
                description: $"{meta.DisplayName} packaged from local .ipa via RepoDrop")), 0b110_100_100),
            TarInput.File("postinst", Encoding.UTF8.GetBytes(BuildLocalIpaPostInst(meta)), 0b111_101_101),
            TarInput.File("prerm", Encoding.UTF8.GetBytes(BuildLocalIpaPrerm(meta)), 0b111_101_101)
        };

        var dataItems = new List<TarInput>
        {
            TarInput.Directory("."),
            TarInput.Directory("./Applications"),
            TarInput.Directory($"./Applications/{meta.AppFolderName}")
        };
        var seenDirs = new HashSet<string>(StringComparer.Ordinal)
        {
            ".",
            "./Applications",
            $"./Applications/{meta.AppFolderName}"
        };

        string prefix = $"Payload/{meta.AppFolderName}/";
        string mainExecRel = $"Payload/{meta.AppFolderName}/{meta.ExecutableName}";

        using (var fs = File.OpenRead(ipaPath))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
        {
            foreach (var entry in zip.Entries)
            {
                string norm = entry.FullName.Replace('\\', '/');
                if (norm.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase) ||
                    !norm.StartsWith(prefix, StringComparison.Ordinal))
                    continue;

                string relInsideApp = norm[prefix.Length..].TrimEnd('/');
                if (relInsideApp.Length == 0)
                    continue;

                string tarPath = $"./Applications/{meta.AppFolderName}/{relInsideApp}";
                if (norm.EndsWith('/'))
                {
                    AddParentDirs(tarPath, seenDirs, dataItems);
                    if (seenDirs.Add(tarPath))
                        dataItems.Add(TarInput.Directory(tarPath));
                    continue;
                }

                string? parent = GetTarParent(tarPath);
                if (parent is not null)
                    AddParentDirs(parent, seenDirs, dataItems);

                byte[] content;
                using (var es = entry.Open())
                using (var ms = new MemoryStream())
                {
                    es.CopyTo(ms);
                    content = ms.ToArray();
                }

                bool isExec = string.Equals(norm, mainExecRel, StringComparison.Ordinal) ||
                    tarPath.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase) ||
                    IsMachO(content);
                int mode = isExec ? 0b111_101_101 : 0b110_100_100;
                dataItems.Add(TarInput.File(tarPath, content, mode));
            }
        }

        WriteDebArchive(outputDebPath, controlItems, dataItems);
    }

    public static void BuildHotIpaStubDeb(
        string packageId,
        string displayName,
        string version,
        string architecture,
        string description,
        string hotProxyUrl,
        string? fallbackDirectUrl,
        string outputDebPath)
    {
        var controlItems = new List<TarInput>
        {
            TarInput.File("control", Encoding.UTF8.GetBytes(BuildControlText(
                packageId: packageId,
                name: displayName,
                version: version,
                architecture: architecture,
                installedSizeKb: 16,
                depends: "firmware (>= 12.0)",
                description: description)), 0b110_100_100),
            TarInput.File("postinst", Encoding.UTF8.GetBytes(BuildHotIpaPostInst(packageId, hotProxyUrl, fallbackDirectUrl)), 0b111_101_101),
            TarInput.File("prerm", Encoding.UTF8.GetBytes(BuildHotIpaPrerm(packageId)), 0b111_101_101)
        };

        var dataItems = new List<TarInput>
        {
            TarInput.Directory("."),
            TarInput.Directory("./var"),
            TarInput.Directory("./var/mobile"),
            TarInput.Directory("./var/mobile/Library"),
            TarInput.Directory("./var/mobile/Library/Caches")
        };

        WriteDebArchive(outputDebPath, controlItems, dataItems);
    }

    private static string BuildControlText(
        string packageId,
        string name,
        string version,
        string architecture,
        int installedSizeKb,
        string depends,
        string description)
    {
        var sb = new StringBuilder();
        sb.Append("Package: ").Append(SingleLine(packageId)).Append('\n');
        sb.Append("Name: ").Append(SingleLine(name)).Append('\n');
        sb.Append("Version: ").Append(SingleLine(version)).Append('\n');
        sb.Append("Architecture: ").Append(SingleLine(architecture)).Append('\n');
        sb.Append("Section: Applications\n");
        sb.Append("Author: RepoDrop\n");
        sb.Append("Maintainer: RepoDrop\n");
        sb.Append("Installed-Size: ").Append(installedSizeKb).Append('\n');
        sb.Append("Depends: ").Append(SingleLine(depends)).Append('\n');
        sb.Append("Description: ").Append(SingleLine(description)).Append('\n');
        return sb.ToString();
    }

    private static string BuildLocalIpaPostInst(IpaMetadata meta)
    {
        string escapedApp = EscapeShellSingleQuotes($"/Applications/{meta.AppFolderName}");
        return
            "#!/bin/sh\n" +
            $"APP='{escapedApp}'\n" +
            "if [ -d \"$APP\" ]; then\n" +
            $"  chmod 0755 \"$APP/{EscapeShellSingleQuotes(meta.ExecutableName)}\" 2>/dev/null || true\n" +
            "  uicache -p \"$APP\" 2>/dev/null || uicache 2>/dev/null || true\n" +
            "fi\n" +
            "exit 0\n";
    }

    private static string BuildLocalIpaPrerm(IpaMetadata meta)
    {
        string escapedApp = EscapeShellSingleQuotes($"/Applications/{meta.AppFolderName}");
        return
            "#!/bin/sh\n" +
            $"uicache -u '{escapedApp}' 2>/dev/null || uicache 2>/dev/null || true\n" +
            "exit 0\n";
    }

    private static string BuildHotIpaPostInst(string packageId, string hotProxyUrl, string? fallbackUrl)
    {
        string marker = EscapeShellSingleQuotes($"/var/mobile/Library/Caches/repodrop-{packageId}.path");
        string proxy = EscapeShellSingleQuotes(hotProxyUrl);
        string direct = EscapeShellSingleQuotes(fallbackUrl ?? hotProxyUrl);
        return
            "#!/bin/sh\n" +
            "set -e\n" +
            "TMP_DIR=\"$(mktemp -d /tmp/repodrop-ipa.XXXXXX)\"\n" +
            "TMP_IPA=\"$TMP_DIR/app.ipa\"\n" +
            "cleanup() { rm -rf \"$TMP_DIR\"; }\n" +
            "trap cleanup EXIT\n" +
            "download_ipa() {\n" +
            "  if command -v curl >/dev/null 2>&1; then\n" +
            $"    curl -fSL --connect-timeout 15 --max-time 600 -o \"$TMP_IPA\" '{proxy}' && return 0\n" +
            $"    curl -fSL --connect-timeout 15 --max-time 600 -o \"$TMP_IPA\" '{direct}' && return 0\n" +
            "  elif command -v wget >/dev/null 2>&1; then\n" +
            $"    wget -T 30 -O \"$TMP_IPA\" '{proxy}' && return 0\n" +
            $"    wget -T 30 -O \"$TMP_IPA\" '{direct}' && return 0\n" +
            "  fi\n" +
            "  return 1\n" +
            "}\n" +
            "echo 'RepoDrop: Downloading .ipa...'\n" +
            "download_ipa || { echo 'RepoDrop: Download failed (check PC RepoDrop server or Drive share link).'; exit 1; }\n" +
            "if command -v appinst >/dev/null 2>&1; then\n" +
            "  appinst \"$TMP_IPA\" && exit 0\n" +
            "fi\n" +
            "unzip -q -o \"$TMP_IPA\" 'Payload/*' -d \"$TMP_DIR\"\n" +
            "SRC_APP=\"$(find \"$TMP_DIR/Payload\" -maxdepth 1 -name '*.app' -print | head -n 1)\"\n" +
            "if [ -z \"$SRC_APP\" ]; then\n" +
            "  echo 'RepoDrop: No .app bundle found inside Payload/'\n" +
            "  exit 1\n" +
            "fi\n" +
            "APP_BASE=\"$(basename \"$SRC_APP\")\"\n" +
            "DEST_APP=\"/Applications/$APP_BASE\"\n" +
            "rm -rf \"$DEST_APP\"\n" +
            "mv \"$SRC_APP\" \"$DEST_APP\"\n" +
            "chmod -R a+rX \"$DEST_APP\"\n" +
            "find \"$DEST_APP\" -type f -maxdepth 2 -exec chmod +x {} + 2>/dev/null || true\n" +
            $"printf '%s\\n' \"$DEST_APP\" > '{marker}'\n" +
            "uicache -p \"$DEST_APP\" 2>/dev/null || uicache 2>/dev/null || true\n" +
            "exit 0\n";
    }

    private static string BuildHotIpaPrerm(string packageId)
    {
        string marker = EscapeShellSingleQuotes($"/var/mobile/Library/Caches/repodrop-{packageId}.path");
        return
            "#!/bin/sh\n" +
            $"MARKER='{marker}'\n" +
            "if [ -f \"$MARKER\" ]; then\n" +
            "  DEST_APP=\"$(cat \"$MARKER\")\"\n" +
            "  rm -f \"$MARKER\"\n" +
            "  if [ -n \"$DEST_APP\" ] && [ -d \"$DEST_APP\" ]; then\n" +
            "    rm -rf \"$DEST_APP\"\n" +
            "    uicache -u \"$DEST_APP\" 2>/dev/null || uicache 2>/dev/null || true\n" +
            "  fi\n" +
            "fi\n" +
            "exit 0\n";
    }

    private static void WriteDebArchive(string outputDebPath, IReadOnlyList<TarInput> controlItems, IReadOnlyList<TarInput> dataItems)
    {
        byte[] debianBinary = "2.0\n"u8.ToArray();
        byte[] controlTarGz = BuildTarGz(controlItems);
        byte[] dataTarGz = BuildTarGz(dataItems);

        using var ms = new MemoryStream();
        ms.Write("!<arch>\n"u8);
        WriteArMember(ms, "debian-binary", debianBinary);
        WriteArMember(ms, "control.tar.gz", controlTarGz);
        WriteArMember(ms, "data.tar.gz", dataTarGz);
        AptMetadataBuilder.WriteFileAtomic(outputDebPath, ms.ToArray());
    }

    private static void WriteArMember(Stream dest, string name, byte[] data)
    {
        string paddedName = (name.Length > 16 ? name[..16] : name).PadRight(16, ' ');
        string header = string.Concat(
            paddedName,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString().PadRight(12, ' '),
            "0     ",
            "0     ",
            "100644  ",
            data.Length.ToString().PadRight(10, ' '),
            "`\n");
        dest.Write(Encoding.ASCII.GetBytes(header));
        dest.Write(data);
        if ((data.Length & 1) != 0)
            dest.WriteByte((byte)'\n');
    }

    private static byte[] BuildTarGz(IReadOnlyList<TarInput> items)
    {
        using var tar = new MemoryStream();
        foreach (var item in items)
        {
            WriteUstarHeader(tar, item.Path, item.IsDirectory, item.Mode, item.Data.Length);
            if (!item.IsDirectory && item.Data.Length > 0)
            {
                tar.Write(item.Data);
                int rem = item.Data.Length % 512;
                if (rem != 0)
                    tar.Write(new byte[512 - rem]);
            }
        }
        // End-of-archive marker: two 512-byte zero blocks
        tar.Write(new byte[1024]);

        byte[] tarBytes = tar.ToArray();
        using var gzOut = new MemoryStream();
        using (var gz = new GZipStream(gzOut, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(tarBytes, 0, tarBytes.Length);
        return gzOut.ToArray();
    }

    private static void WriteUstarHeader(Stream tar, string fullPath, bool isDir, int mode, int size)
    {
        string normalized = isDir && !fullPath.EndsWith('/') ? fullPath + "/" : fullPath;
        byte[] pathBytes = Encoding.UTF8.GetBytes(normalized);
        string namePart;
        string prefixPart = "";

        if (pathBytes.Length <= 100)
        {
            namePart = normalized;
        }
        else
        {
            int splitAt = normalized.LastIndexOf('/', Math.Min(normalized.Length - 1, 154));
            if (splitAt > 0 && Encoding.UTF8.GetByteCount(normalized[(splitAt + 1)..]) <= 100)
            {
                prefixPart = normalized[..splitAt];
                namePart = normalized[(splitAt + 1)..];
            }
            else
            {
                namePart = normalized[..Math.Min(100, normalized.Length)];
            }
        }

        byte[] hdr = new byte[512];
        WriteAscii(hdr, 0, 100, namePart);
        WriteAscii(hdr, 100, 8, Convert.ToString(mode, 8).PadLeft(6, '0') + " \0");
        WriteAscii(hdr, 108, 8, "000000 \0");
        WriteAscii(hdr, 116, 8, "000000 \0");
        WriteAscii(hdr, 124, 12, Convert.ToString(isDir ? 0 : size, 8).PadLeft(11, '0') + " ");
        WriteAscii(hdr, 136, 12, Convert.ToString(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 8).PadLeft(11, '0') + " ");
        for (int i = 148; i < 156; i++) hdr[i] = (byte)' ';
        hdr[156] = (byte)(isDir ? '5' : '0');
        WriteAscii(hdr, 257, 6, "ustar\0");
        WriteAscii(hdr, 263, 2, "00");
        WriteAscii(hdr, 265, 32, "root");
        WriteAscii(hdr, 297, 32, "wheel");
        if (prefixPart.Length > 0)
            WriteAscii(hdr, 345, 155, prefixPart);

        int sum = 0;
        for (int i = 0; i < 512; i++)
            sum += hdr[i];
        WriteAscii(hdr, 148, 8, Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ");

        tar.Write(hdr, 0, 512);
    }

    private static void WriteAscii(byte[] dest, int offset, int maxLen, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        Array.Copy(bytes, 0, dest, offset, Math.Min(bytes.Length, maxLen));
    }

    private static void AddParentDirs(string path, HashSet<string> seen, List<TarInput> list)
    {
        string[] segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var cur = new StringBuilder();
        for (int i = 0; i < segs.Length - 1; i++)
        {
            if (i > 0) cur.Append('/');
            cur.Append(segs[i]);
            string dir = cur.ToString();
            if (seen.Add(dir))
                list.Add(TarInput.Directory(dir));
        }
    }

    private static string? GetTarParent(string path)
    {
        int idx = path.LastIndexOf('/');
        return idx > 0 ? path[..idx] : null;
    }

    private static bool IsMachO(byte[] bytes)
    {
        if (bytes.Length < 4) return false;
        uint magic = BitConverter.ToUInt32(bytes, 0);
        return magic is 0xFEEDFACE or 0xFEEDFACF or 0xCEFAEDFE or 0xCFFAEDFE or 0xCAFEBABE or 0xBEBAFECA;
    }

    private static string SingleLine(string text)
        => text.Replace("\r", " ").Replace("\n", " ").Trim();

    private static string EscapeShellSingleQuotes(string text)
        => text.Replace("'", "'\"'\"'");

    private sealed record TarInput(string Path, bool IsDirectory, byte[] Data, int Mode)
    {
        public static TarInput Directory(string path) => new(path, true, [], 0b111_101_101);
        public static TarInput File(string path, byte[] data, int mode) => new(path, false, data, mode);
    }
}
