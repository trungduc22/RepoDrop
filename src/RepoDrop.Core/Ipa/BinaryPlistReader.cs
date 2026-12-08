using System.Buffers.Binary;
using System.Text;
using System.Xml.Linq;

namespace RepoDrop.Core.Ipa;

/// <summary>
/// AOT-safe reader for Apple XML and binary (bplist00) Info.plist dictionaries inside .ipa archives.
/// </summary>
public static class BinaryPlistReader
{
    public static Dictionary<string, string> ReadRootStrings(byte[] bytes)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (bytes.Length == 0)
            return result;

        if (bytes.Length >= 8 && Encoding.ASCII.GetString(bytes, 0, 6) == "bplist")
            return ReadBinaryPlist(bytes);

        return ReadXmlPlist(bytes);
    }

    private static Dictionary<string, string> ReadXmlPlist(byte[] bytes)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        string text = Encoding.UTF8.GetString(bytes);
        var doc = XDocument.Parse(text);
        var rootDict = doc.Root?.Element("dict");
        if (rootDict is null)
            return result;

        string? currentKey = null;
        foreach (var el in rootDict.Elements())
        {
            if (el.Name.LocalName == "key")
            {
                currentKey = el.Value;
            }
            else if (currentKey is not null)
            {
                if (el.Name.LocalName == "string")
                    result[currentKey] = el.Value;
                currentKey = null;
            }
        }
        return result;
    }

    private static Dictionary<string, string> ReadBinaryPlist(byte[] data)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (data.Length < 40)
            return result;

        // Trailer is last 32 bytes
        int trailer = data.Length - 32;
        int offsetIntSize = data[trailer + 6];
        int objectRefSize = data[trailer + 7];
        ulong numObjects = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(trailer + 8, 8));
        ulong topObject = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(trailer + 16, 8));
        ulong offsetTableOffset = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(trailer + 24, 8));

        if (offsetIntSize is not (1 or 2 or 4 or 8) || objectRefSize is not (1 or 2 or 4 or 8))
            return result;
        if (numObjects == 0 || numObjects > 1_000_000 || offsetTableOffset >= (ulong)trailer)
            return result;

        ulong ReadSizedInt(int pos, int size) => size switch
        {
            1 => data[pos],
            2 => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2)),
            4 => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4)),
            8 => BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(pos, 8)),
            _ => 0
        };

        int GetObjectOffset(ulong index)
        {
            int entryPos = checked((int)offsetTableOffset + (int)index * offsetIntSize);
            if (entryPos < 0 || entryPos + offsetIntSize > trailer)
                return -1;
            return checked((int)ReadSizedInt(entryPos, offsetIntSize));
        }

        int ReadLength(ref int cursor, int lowNibble)
        {
            if (lowNibble != 0x0F)
                return lowNibble;
            if (cursor >= trailer)
                return -1;
            byte lenMarker = data[cursor++];
            if ((lenMarker & 0xF0) != 0x10)
                return -1;
            int intBytes = 1 << (lenMarker & 0x0F);
            if (intBytes > 8 || cursor + intBytes > trailer)
                return -1;
            ulong len = ReadSizedInt(cursor, intBytes);
            cursor += intBytes;
            return len > int.MaxValue ? -1 : (int)len;
        }

        string? ReadStringObject(ulong objIndex)
        {
            int pos = GetObjectOffset(objIndex);
            if (pos < 0 || pos >= trailer)
                return null;
            byte marker = data[pos++];
            int kind = marker & 0xF0;
            int low = marker & 0x0F;
            if (kind == 0x50) // ASCII
            {
                int len = ReadLength(ref pos, low);
                if (len < 0 || pos + len > trailer)
                    return null;
                return Encoding.ASCII.GetString(data, pos, len);
            }
            if (kind == 0x60) // UTF-16BE
            {
                int charCount = ReadLength(ref pos, low);
                if (charCount < 0 || pos + charCount * 2 > trailer)
                    return null;
                return Encoding.BigEndianUnicode.GetString(data, pos, charCount * 2);
            }
            return null;
        }

        int topOffset = GetObjectOffset(topObject);
        if (topOffset < 0 || topOffset >= trailer)
            return result;

        byte topMarker = data[topOffset++];
        if ((topMarker & 0xF0) != 0xD0) // must be dict
            return result;

        int count = ReadLength(ref topOffset, topMarker & 0x0F);
        if (count < 0 || topOffset + count * 2 * objectRefSize > trailer)
            return result;

        for (int i = 0; i < count; i++)
        {
            ulong keyIdx = ReadSizedInt(topOffset + i * objectRefSize, objectRefSize);
            ulong valIdx = ReadSizedInt(topOffset + (count + i) * objectRefSize, objectRefSize);
            string? key = ReadStringObject(keyIdx);
            string? val = ReadStringObject(valIdx);
            if (!string.IsNullOrEmpty(key) && val is not null)
                result[key] = val;
        }

        return result;
    }
}
