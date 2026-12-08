using System.IO.Compression;
using System.Security.Cryptography;
using RepoDrop.Core.Models;

namespace RepoDrop.Core.Ipa;

/// <summary>
/// Inspects iOS .ipa archives to extract app bundle identity, version, executable, and SHA-256 digest.
/// </summary>
public static class IpaInspector
{
    public static IpaMetadata Inspect(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string full = Path.GetFullPath(filePath);
        if (!File.Exists(full))
            throw new FileNotFoundException($"IPA file not found: {full}", full);

        byte[] fileBytes = File.ReadAllBytes(full);
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(fileBytes));

        using var ms = new MemoryStream(fileBytes, writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);

        ZipArchiveEntry? infoPlistEntry = null;
        string? appFolderName = null;

        foreach (var entry in zip.Entries)
        {
            string norm = entry.FullName.Replace('\\', '/');
            if (norm.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
                continue;

            // Match exactly Payload/<App>.app/Info.plist
            if (!norm.StartsWith("Payload/", StringComparison.Ordinal))
                continue;
            string[] segs = norm.Split('/');
            if (segs.Length == 3 &&
                segs[1].EndsWith(".app", StringComparison.OrdinalIgnoreCase) &&
                segs[2].Equals("Info.plist", StringComparison.Ordinal))
            {
                infoPlistEntry = entry;
                appFolderName = segs[1];
                break;
            }
        }

        if (infoPlistEntry is null || appFolderName is null)
            throw new InvalidDataException($"Invalid .ipa archive (missing Payload/*.app/Info.plist): {Path.GetFileName(full)}");

        byte[] plistBytes;
        using (var ps = infoPlistEntry.Open())
        using (var copy = new MemoryStream())
        {
            ps.CopyTo(copy);
            plistBytes = copy.ToArray();
        }

        var props = BinaryPlistReader.ReadRootStrings(plistBytes);
        string rawName = props.GetValueOrDefault("CFBundleDisplayName")
            ?? props.GetValueOrDefault("CFBundleName")
            ?? Path.GetFileNameWithoutExtension(appFolderName);
        string rawBundleId = props.GetValueOrDefault("CFBundleIdentifier")
            ?? $"local.ipa.{SanitizePackageId(rawName)}";
        string version = props.GetValueOrDefault("CFBundleShortVersionString")
            ?? props.GetValueOrDefault("CFBundleVersion")
            ?? "1.0";
        string minOs = props.GetValueOrDefault("MinimumOSVersion") ?? "12.0";
        string execName = props.GetValueOrDefault("CFBundleExecutable") ?? Path.GetFileNameWithoutExtension(appFolderName);

        return new IpaMetadata
        {
            FileName = Path.GetFileName(full),
            BundleId = SanitizePackageId(rawBundleId),
            DisplayName = string.IsNullOrWhiteSpace(rawName) ? Path.GetFileNameWithoutExtension(appFolderName) : rawName.Trim(),
            Version = SanitizeDebianVersion(version),
            MinimumOSVersion = minOs,
            ExecutableName = execName,
            AppFolderName = appFolderName,
            Size = fileBytes.LongLength,
            Sha256 = sha256
        };
    }

    public static string SanitizePackageId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "com.repodrop.app";

        var chars = new List<char>(raw.Length);
        foreach (char ch in raw.Trim().ToLowerInvariant())
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '+' or '-' or '.')
                chars.Add(ch);
            else if (ch is '_' or ' ')
                chars.Add('-');
        }
        while (chars.Count > 0 && chars[0] is not ((>= 'a' and <= 'z') or (>= '0' and <= '9')))
            chars.RemoveAt(0);
        if (chars.Count < 2)
            return "com.repodrop.app";
        return new string(chars.ToArray());
    }

    public static string SanitizeDebianVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "1.0";
        var chars = new List<char>(raw.Length);
        foreach (char ch in raw.Trim())
        {
            if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '+' or '-' or '~')
                chars.Add(ch);
        }
        if (chars.Count == 0 || !char.IsAsciiDigit(chars[0]))
            return "1.0";
        return new string(chars.ToArray());
    }
}
