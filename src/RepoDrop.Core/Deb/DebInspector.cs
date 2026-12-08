using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using RepoDrop.Core.Models;
using SharpCompress.Compressors;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.Xz;
using SharpCompress.Compressors.ZStandard;

namespace RepoDrop.Core.Deb;

/// <summary>
/// Pure-C# .deb archive inspector supporting ar archives and control.tar.{gz,bz2,xz,zst,raw}.
/// </summary>
public static class DebInspector
{
    private static readonly byte[] ArMagic = "!<arch>\n"u8.ToArray();

    private static readonly HashSet<string> StandardKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Package", "Name", "Version", "Architecture", "Section",
        "Description", "Author", "Maintainer", "Depends", "Installed-Size"
    };

    private static readonly HashSet<string> IgnoredControlKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Filename", "Size", "MD5sum", "SHA1", "SHA256", "SHA512", "SileoDepiction"
    };

    public static DebControlMetadata Inspect(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Debian package file was not found.", filePath);

        byte[] allBytes = File.ReadAllBytes(filePath);
        return Inspect(allBytes, Path.GetFileName(filePath));
    }

    public static DebControlMetadata Inspect(byte[] debBytes, string fileName)
    {
        ArgumentNullException.ThrowIfNull(debBytes);
        if (debBytes.Length < 68 || !debBytes.AsSpan(0, ArMagic.Length).SequenceEqual(ArMagic))
            throw new InvalidDataException($"'{fileName}' is not a valid .deb archive (missing ar header).");

        string? controlEntryName = null;
        ReadOnlyMemory<byte> controlArchiveBytes = default;

        int offset = ArMagic.Length;
        while (offset + 60 <= debBytes.Length)
        {
            ReadOnlySpan<byte> header = debBytes.AsSpan(offset, 60);
            if (header[58] != (byte)'`' || header[59] != (byte)'\n')
                throw new InvalidDataException($"'{fileName}' has a corrupted ar member header at byte {offset}.");

            string rawName = Encoding.ASCII.GetString(header[..16]);
            string sizeStr = Encoding.ASCII.GetString(header.Slice(48, 10)).Trim();
            if (!long.TryParse(sizeStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long memberSize) || memberSize < 0)
                throw new InvalidDataException($"'{fileName}' has an invalid ar member size '{sizeStr}'.");

            int dataStart = offset + 60;
            if (dataStart + memberSize > debBytes.Length)
                throw new InvalidDataException($"'{fileName}' is truncated inside ar member '{rawName.Trim()}'.");

            string memberName = rawName.TrimEnd(' ', '\0');
            int nameAdjust = 0;

            // BSD extended name format: #1/<length>
            if (memberName.StartsWith("#1/", StringComparison.Ordinal)
                && int.TryParse(memberName[3..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int bsdNameLen)
                && bsdNameLen > 0
                && bsdNameLen <= memberSize)
            {
                memberName = Encoding.UTF8.GetString(debBytes.AsSpan(dataStart, bsdNameLen)).TrimEnd('\0');
                nameAdjust = bsdNameLen;
            }
            else if (memberName.EndsWith('/'))
            {
                memberName = memberName[..^1];
            }

            if (memberName.StartsWith("control.tar", StringComparison.Ordinal))
            {
                controlEntryName = memberName;
                controlArchiveBytes = debBytes.AsMemory(dataStart + nameAdjust, checked((int)(memberSize - nameAdjust)));
                break;
            }

            long nextOffset = dataStart + memberSize;
            if ((nextOffset & 1) == 1)
                nextOffset++; // ar members are 2-byte aligned
            offset = checked((int)nextOffset);
        }

        if (controlEntryName is null)
            throw new InvalidDataException($"'{fileName}' does not contain a control.tar.* member.");

        string controlText = ExtractControlText(controlEntryName, controlArchiveBytes, fileName);
        var fields = ParseControlStanza(controlText);

        string package = GetRequired(fields, "Package", fileName);
        string version = GetRequired(fields, "Version", fileName);
        string architecture = GetRequired(fields, "Architecture", fileName);

        var extra = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in fields)
        {
            if (!StandardKeys.Contains(kv.Key) && !IgnoredControlKeys.Contains(kv.Key))
                extra[kv.Key] = kv.Value;
        }

        return new DebControlMetadata
        {
            FileName = fileName,
            Package = package,
            Name = fields.TryGetValue("Name", out var name) && !string.IsNullOrWhiteSpace(name) ? name : package,
            Version = version,
            Architecture = architecture,
            Section = fields.GetValueOrDefault("Section") ?? "",
            Description = fields.GetValueOrDefault("Description") ?? "",
            Author = fields.GetValueOrDefault("Author") ?? "",
            Maintainer = fields.GetValueOrDefault("Maintainer") ?? "",
            Depends = fields.GetValueOrDefault("Depends") ?? "",
            InstalledSize = fields.GetValueOrDefault("Installed-Size") ?? "",
            Size = debBytes.LongLength,
            Md5 = Convert.ToHexStringLower(MD5.HashData(debBytes)),
            Sha1 = Convert.ToHexStringLower(SHA1.HashData(debBytes)),
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(debBytes)),
            ExtraFields = extra
        };
    }

    private static string ExtractControlText(string entryName, ReadOnlyMemory<byte> compressedBytes, string fileName)
    {
        using var rawStream = new MemoryStream(compressedBytes.ToArray(), writable: false);
        using Stream tarStream = OpenDecompressedTarStream(entryName, rawStream, fileName);
        using var tar = new TarReader(tarStream, leaveOpen: false);

        while (tar.GetNextEntry() is { } entry)
        {
            if (entry.EntryType is not TarEntryType.RegularFile and not TarEntryType.V7RegularFile)
                continue;

            string normalized = entry.Name.Replace('\\', '/').TrimStart('.', '/');
            if (!string.Equals(normalized, "control", StringComparison.Ordinal))
                continue;

            if (entry.DataStream is null)
                break;

            using var reader = new StreamReader(entry.DataStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }

        throw new InvalidDataException($"'{fileName}' does not contain ./control inside {entryName}.");
    }

    private static Stream OpenDecompressedTarStream(string entryName, Stream source, string fileName)
    {
        if (entryName.Equals("control.tar", StringComparison.Ordinal))
            return source;
        if (entryName.Equals("control.tar.gz", StringComparison.Ordinal))
            return new GZipStream(source, System.IO.Compression.CompressionMode.Decompress, leaveOpen: false);
        if (entryName.Equals("control.tar.bz2", StringComparison.Ordinal))
            return new BZip2Stream(source, SharpCompress.Compressors.CompressionMode.Decompress, decompressConcatenated: false);
        if (entryName.Equals("control.tar.xz", StringComparison.Ordinal))
            return new XZStream(source);
        if (entryName.Equals("control.tar.zst", StringComparison.Ordinal))
            return new DecompressionStream(source);

        throw new InvalidDataException($"'{fileName}' uses an unsupported control archive format '{entryName}'.");
    }

    public static Dictionary<string, string> ParseControlStanza(string text)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? currentKey = null;
        var currentVal = new StringBuilder();

        string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        foreach (string line in normalized.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line) && currentKey is null)
                continue;

            if (line.Length == 0)
            {
                Flush();
                break;
            }

            if ((line[0] == ' ' || line[0] == '\t') && currentKey is not null)
            {
                currentVal.Append('\n').Append(line);
                continue;
            }

            int colon = line.IndexOf(':');
            if (colon <= 0)
                continue;

            Flush();
            currentKey = line[..colon].Trim();
            currentVal.Clear();
            currentVal.Append(line[(colon + 1)..].TrimStart());
        }

        Flush();
        return fields;

        void Flush()
        {
            if (currentKey is not null)
            {
                fields[currentKey] = currentVal.ToString().TrimEnd();
                currentKey = null;
                currentVal.Clear();
            }
        }
    }

    private static string GetRequired(Dictionary<string, string> fields, string key, string fileName)
    {
        if (!fields.TryGetValue(key, out string? value) || string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException($"'{fileName}' control file is missing required field '{key}'.");
        return value.Trim();
    }
}
