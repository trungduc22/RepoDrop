using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using RepoDrop.Core.Deb;
using SharpCompress.Compressors;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.ZStandard;
using Xunit;

namespace RepoDrop.Tests;

public sealed class DebInspectorTests
{
    public static byte[] BuildSyntheticDeb(
        string package,
        string name,
        string version,
        string architecture,
        string compression = "gz",
        string? description = null)
    {
        string desc = description ?? $"Synthetic package for {name}";
        string control =
            $"Package: {package}\n" +
            $"Name: {name}\n" +
            $"Version: {version}\n" +
            $"Architecture: {architecture}\n" +
            $"Maintainer: Test Maintainer\n" +
            $"Author: Test Author\n" +
            $"Section: Utilities\n" +
            $"Description: {desc}\n";

        byte[] tarBytes;
        using (var tarMs = new MemoryStream())
        {
            using (var writer = new TarWriter(tarMs, TarEntryFormat.Ustar, leaveOpen: true))
            {
                var entry = new UstarTarEntry(TarEntryType.RegularFile, "./control")
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(control))
                };
                writer.WriteEntry(entry);
            }
            tarBytes = tarMs.ToArray();
        }

        string controlName;
        byte[] compressedControl;
        using (var compMs = new MemoryStream())
        {
            switch (compression)
            {
                case "gz":
                    controlName = "control.tar.gz";
                    using (var gz = new GZipStream(compMs, CompressionLevel.Fastest, leaveOpen: true))
                        gz.Write(tarBytes, 0, tarBytes.Length);
                    break;
                case "bz2":
                    controlName = "control.tar.bz2";
                    using (var bz = new BZip2Stream(compMs, SharpCompress.Compressors.CompressionMode.Compress, decompressConcatenated: false))
                        bz.Write(tarBytes, 0, tarBytes.Length);
                    break;
                case "zst":
                    controlName = "control.tar.zst";
                    using (var zst = new CompressionStream(compMs))
                        zst.Write(tarBytes, 0, tarBytes.Length);
                    break;
                default:
                    controlName = "control.tar";
                    compMs.Write(tarBytes, 0, tarBytes.Length);
                    break;
            }
            compressedControl = compMs.ToArray();
        }

        byte[] debianBinary = "2.0\n"u8.ToArray();
        byte[] dataDummy = "dummy-data"u8.ToArray();

        using var ar = new MemoryStream();
        ar.Write("!<arch>\n"u8);
        WriteArMember(ar, "debian-binary", debianBinary);
        WriteArMember(ar, controlName, compressedControl);
        WriteArMember(ar, "data.tar.gz", dataDummy);
        return ar.ToArray();
    }

    private static void WriteArMember(Stream dest, string name, byte[] payload)
    {
        string hdr = string.Format(
            CultureInfo.InvariantCulture,
            "{0,-16}{1,-12}{2,-6}{3,-6}{4,-8}{5,-10}`\n",
            name,
            "0",
            "0",
            "0",
            "100644",
            payload.Length);
        byte[] hdrBytes = Encoding.ASCII.GetBytes(hdr);
        Assert.Equal(60, hdrBytes.Length);
        dest.Write(hdrBytes, 0, hdrBytes.Length);
        dest.Write(payload, 0, payload.Length);
        if ((payload.Length & 1) == 1)
            dest.WriteByte((byte)'\n');
    }

    [Theory]
    [InlineData("gz", "iphoneos-arm")]
    [InlineData("bz2", "iphoneos-arm64")]
    [InlineData("zst", "iphoneos-arm64")]
    [InlineData("tar", "iphoneos-arm")]
    public void Inspect_ParsesSyntheticDebFormats(string compression, string arch)
    {
        byte[] deb = BuildSyntheticDeb(
            "com.example.tweak",
            "Example Tweak",
            "1.2.3",
            arch,
            compression,
            "Line one summary\n Line two details");

        var meta = DebInspector.Inspect(deb, $"com.example.tweak_1.2.3_{arch}.deb");

        Assert.Equal("com.example.tweak", meta.Package);
        Assert.Equal("Example Tweak", meta.Name);
        Assert.Equal("1.2.3", meta.Version);
        Assert.Equal(arch, meta.Architecture);
        Assert.Contains("Line two details", meta.Description);
        Assert.Equal(deb.LongLength, meta.Size);
        Assert.Equal(32, meta.Md5.Length);
        Assert.Equal(40, meta.Sha1.Length);
        Assert.Equal(64, meta.Sha256.Length);
    }

    [Fact]
    public void Inspect_ParsesRealBackThreadAndOmniPushDebs_WhenAvailable()
    {
        string btDeb = @"C:\Users\Duc\.gemini\antigravity\scratch\lopitan-cydia-repo\debs\app.backthread.companion_0.3.2_iphoneos-arm.deb";
        string opDeb = @"C:\Users\Duc\.gemini\antigravity\scratch\lopitan-cydia-repo\debs\com.lopitan.omnipush_1.0.1_iphoneos-arm.deb";

        if (File.Exists(btDeb))
        {
            var bt = DebInspector.Inspect(btDeb);
            Assert.Equal("app.backthread.companion", bt.Package);
            Assert.Equal("BackThread", bt.Name);
            Assert.Equal("0.3.2", bt.Version);
            Assert.Equal("iphoneos-arm", bt.Architecture);
        }

        if (File.Exists(opDeb))
        {
            var op = DebInspector.Inspect(opDeb);
            Assert.Equal("com.lopitan.omnipush", op.Package);
            Assert.Equal("OmniPush", op.Name);
            Assert.Equal("1.0.1", op.Version);
            Assert.Equal("iphoneos-arm", op.Architecture);
        }
    }

    [Fact]
    public void Inspect_RejectsInvalidFile()
    {
        byte[] garbage = "not a deb archive"u8.ToArray();
        Assert.Throws<InvalidDataException>(() => DebInspector.Inspect(garbage, "bad.deb"));
    }
}
