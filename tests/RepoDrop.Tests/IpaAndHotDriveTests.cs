using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RepoDrop.Cli;
using RepoDrop.Core.Deb;
using RepoDrop.Core.Ipa;
using RepoDrop.Core.Models;
using RepoDrop.Core.Server;
using RepoDrop.Core.Workspace;
using Xunit;

namespace RepoDrop.Tests;

public sealed class IpaAndHotDriveTests : IDisposable
{
    private readonly string tempDir;

    public IpaAndHotDriveTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "RepoDropIpaTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void BinaryPlistAndIpaInspector_BuildDebRoundtrip_WorksForBothXmlAndBinaryPlist()
    {
        string xmlIpa = Path.Combine(tempDir, "DemoXml.ipa");
        CreateSyntheticIpa(xmlIpa, "DemoXml.app", "com.example.demoxml", "Demo XML App", "2.1.0", binaryPlist: false);

        var xmlMeta = IpaInspector.Inspect(xmlIpa);
        Assert.Equal("com.example.demoxml", xmlMeta.BundleId);
        Assert.Equal("Demo XML App", xmlMeta.DisplayName);
        Assert.Equal("2.1.0", xmlMeta.Version);
        Assert.Equal("DemoXml", xmlMeta.ExecutableName);
        Assert.Equal("DemoXml.app", xmlMeta.AppFolderName);

        string binIpa = Path.Combine(tempDir, "DemoBin.ipa");
        CreateSyntheticIpa(binIpa, "DemoBin.app", "com.example.demobin", "Demo Bin App", "3.4.5", binaryPlist: true);

        var binMeta = IpaInspector.Inspect(binIpa);
        Assert.Equal("com.example.demobin", binMeta.BundleId);
        Assert.Equal("Demo Bin App", binMeta.DisplayName);
        Assert.Equal("3.4.5", binMeta.Version);

        string outDeb = Path.Combine(tempDir, "out.deb");
        DebBuilder.BuildDebFromLocalIpa(binIpa, binMeta, outDeb, "iphoneos-arm");
        var debMeta = DebInspector.Inspect(outDeb);
        Assert.Equal("com.example.demobin", debMeta.Package);
        Assert.Equal("Demo Bin App", debMeta.Name);
        Assert.Equal("3.4.5", debMeta.Version);
        Assert.Equal("iphoneos-arm", debMeta.Architecture);
    }

    [Fact]
    public async Task Workspace_AddIpaAndServe_ExposesDebAndRawIpa()
    {
        string repoDir = Path.Combine(tempDir, "repo-ipa");
        string ipaPath = Path.Combine(tempDir, "Sample.ipa");
        CreateSyntheticIpa(ipaPath, "Sample.app", "org.lopitan.sampleipa", "Sample IPA", "1.2.3", binaryPlist: true);

        var ws = new RepoWorkspace(repoDir);
        ws.Initialize();
        var added = ws.AddIpa(ipaPath);
        Assert.Equal("ipa", added.Entry.SourceKind);
        Assert.Equal("org.lopitan.sampleipa", added.Entry.Package);
        Assert.True(ws.IsDebDownloadAllowed(added.Entry.FileName));
        Assert.True(ws.IsIpaDownloadAllowed(added.Entry.LocalIpaFileName!));

        await using var server = new AptHttpServer(ws);
        await server.StartAsync("127.0.0.1", 0);

        using var http = new HttpClient();
        var debResp = await http.GetAsync($"{server.LanUrl}debs/{added.Entry.FileName}");
        Assert.Equal(HttpStatusCode.OK, debResp.StatusCode);

        var ipaResp = await http.GetAsync($"{server.LanUrl}ipas/{added.Entry.LocalIpaFileName}");
        Assert.Equal(HttpStatusCode.OK, ipaResp.StatusCode);
        byte[] downloadedIpa = await ipaResp.Content.ReadAsByteArrayAsync();
        Assert.Equal(File.ReadAllBytes(ipaPath), downloadedIpa);
    }

    [Fact]
    public void GoogleDriveUrlHelper_NormalizesLinksAndParsesHtmlConfirmForm()
    {
        string shareUrl = "https://drive.google.com/file/d/1AbCdEfGhIjKlMnOpQrStUvWxYz/view?usp=sharing";
        string openUrl = "https://drive.google.com/open?id=1AbCdEfGhIjKlMnOpQrStUvWxYz";

        Assert.True(GoogleDriveUrlHelper.IsGoogleDriveUrl(shareUrl));
        Assert.Equal(
            "https://drive.usercontent.google.com/download?id=1AbCdEfGhIjKlMnOpQrStUvWxYz&export=download&confirm=t",
            GoogleDriveUrlHelper.NormalizeDownloadUrl(shareUrl));
        Assert.Equal(
            "https://drive.usercontent.google.com/download?id=1AbCdEfGhIjKlMnOpQrStUvWxYz&export=download&confirm=t",
            GoogleDriveUrlHelper.NormalizeDownloadUrl(openUrl));

        string fakeHtml = """
            <html><body>
            <form id="download-form" action="https://drive.usercontent.google.com/download" method="get">
              <input type="hidden" name="id" value="1AbCdEfGhIjKlMnOpQrStUvWxYz">
              <input type="hidden" name="export" value="download">
              <input type="hidden" name="confirm" value="t">
              <input type="hidden" value="abc-uuid-123" name="uuid">
            </form>
            </body></html>
            """;
        string? confirmed = GoogleDriveUrlHelper.ExtractConfirmUrlFromHtml(fakeHtml, shareUrl);
        Assert.NotNull(confirmed);
        Assert.Contains("id=1AbCdEfGhIjKlMnOpQrStUvWxYz", confirmed);
        Assert.Contains("confirm=t", confirmed);
        Assert.Contains("uuid=abc-uuid-123", confirmed);
    }

    [Fact]
    public async Task HotIpaStubAndProxyStream_WorksEndToEnd()
    {
        string upstreamIpa = Path.Combine(tempDir, "Upstream.ipa");
        CreateSyntheticIpa(upstreamIpa, "HotApp.app", "com.example.hotapp", "Hot App", "5.0", binaryPlist: false);
        byte[] expectedBytes = File.ReadAllBytes(upstreamIpa);

        // Start a tiny local HTTP upstream simulating remote/Drive .ipa hosting
        using var upstreamListener = new TcpListener(IPAddress.Loopback, 0);
        upstreamListener.Start();
        int upstreamPort = ((IPEndPoint)upstreamListener.LocalEndpoint).Port;
        using var stopUpstream = new CancellationTokenSource();
        var upstreamTask = Task.Run(async () =>
        {
            while (!stopUpstream.IsCancellationRequested)
            {
                try
                {
                    using var client = await upstreamListener.AcceptTcpClientAsync(stopUpstream.Token);
                    using var ns = client.GetStream();
                    byte[] reqBuf = new byte[2048];
                    _ = await ns.ReadAsync(reqBuf, stopUpstream.Token);
                    string hdr = $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {expectedBytes.Length}\r\nConnection: close\r\n\r\n";
                    await ns.WriteAsync(Encoding.ASCII.GetBytes(hdr), stopUpstream.Token);
                    await ns.WriteAsync(expectedBytes, stopUpstream.Token);
                }
                catch { break; }
            }
        });

        try
        {
            string repoDir = Path.Combine(tempDir, "repo-hot");
            var ws = new RepoWorkspace(repoDir);
            ws.Initialize();
            string remoteUrl = $"http://127.0.0.1:{upstreamPort}/HotApp.ipa";
            var added = ws.AddHotIpa(remoteUrl, displayName: "Hot App", packageId: "com.example.hotapp", version: "5.0");
            Assert.Equal("hot-ipa", added.Entry.SourceKind);
            Assert.Equal("com.example.hotapp", added.Entry.Package);

            await using var server = new AptHttpServer(ws);
            await server.StartAsync("127.0.0.1", 0);

            using var http = new HttpClient();
            byte[] proxied = await http.GetByteArrayAsync($"{server.LanUrl}hot-ipa/com.example.hotapp.ipa");
            Assert.Equal(expectedBytes, proxied);

            string packages = await http.GetStringAsync($"{server.LanUrl}Packages");
            Assert.Contains("Package: com.example.hotapp", packages);
        }
        finally
        {
            stopUpstream.Cancel();
            upstreamListener.Stop();
            try { await upstreamTask; } catch { }
        }
    }

    [Fact]
    public async Task Cli_AddIpaInspectAndAddDrive_WorkEndToEnd()
    {
        string repoDir = Path.Combine(tempDir, "repo-cli-ipa");
        string ipaPath = Path.Combine(tempDir, "Tool.ipa");
        CreateSyntheticIpa(ipaPath, "Tool.app", "org.lopitan.tool", "Tool IPA", "1.0.4", binaryPlist: false);

        using (var outW = new StringWriter())
        using (var errW = new StringWriter())
        {
            int code = await CliRunner.ExecuteAsync(["inspect", ipaPath, "--json"], outW, errW);
            Assert.Equal(0, code);
            var meta = JsonSerializer.Deserialize(outW.ToString(), RepoJsonContext.Default.IpaMetadata);
            Assert.NotNull(meta);
            Assert.Equal("org.lopitan.tool", meta!.BundleId);
        }

        using (var outW = new StringWriter())
        using (var errW = new StringWriter())
        {
            int code = await CliRunner.ExecuteAsync(["--repo", repoDir, "add", ipaPath], outW, errW);
            Assert.Equal(0, code);
        }

        using (var outW = new StringWriter())
        using (var errW = new StringWriter())
        {
            int code = await CliRunner.ExecuteAsync(
                ["--repo", repoDir, "add-drive", "https://drive.google.com/file/d/1AbCdEfGhIjKlMnOpQr/view", "--name", "Drive App", "--id", "com.example.driveapp", "--ver", "2.0"],
                outW,
                errW);
            Assert.Equal(0, code);
        }

        using (var outW = new StringWriter())
        using (var errW = new StringWriter())
        {
            Assert.Equal(0, await CliRunner.ExecuteAsync(["--repo", repoDir, "list", "--json"], outW, errW));
            var list = JsonSerializer.Deserialize(outW.ToString(), RepoJsonContext.Default.ListRepoPackageEntry);
            Assert.NotNull(list);
            Assert.Equal(2, list!.Count);
            Assert.Contains(list, e => e.Package == "org.lopitan.tool" && e.SourceKind == "ipa");
            Assert.Contains(list, e => e.Package == "com.example.driveapp" && e.SourceKind == "hot-ipa");
        }
    }

    private static void CreateSyntheticIpa(string outputPath, string appFolder, string bundleId, string displayName, string version, bool binaryPlist)
    {
        string execName = Path.GetFileNameWithoutExtension(appFolder);
        byte[] infoBytes = binaryPlist
            ? BuildBinaryPlistDict(new (string Key, string Val)[]
            {
                ("CFBundleIdentifier", bundleId),
                ("CFBundleDisplayName", displayName),
                ("CFBundleShortVersionString", version),
                ("CFBundleExecutable", execName),
                ("MinimumOSVersion", "12.0")
            })
            : Encoding.UTF8.GetBytes($"""
                <?xml version="1.0" encoding="UTF-8"?>
                <plist version="1.0"><dict>
                  <key>CFBundleIdentifier</key><string>{bundleId}</string>
                  <key>CFBundleDisplayName</key><string>{displayName}</string>
                  <key>CFBundleShortVersionString</key><string>{version}</string>
                  <key>CFBundleExecutable</key><string>{execName}</string>
                  <key>MinimumOSVersion</key><string>12.0</string>
                </dict></plist>
                """);

        using var fs = File.Create(outputPath);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        var plistEntry = zip.CreateEntry($"Payload/{appFolder}/Info.plist");
        using (var s = plistEntry.Open())
            s.Write(infoBytes);

        var binEntry = zip.CreateEntry($"Payload/{appFolder}/{execName}");
        using (var s = binEntry.Open())
        {
            s.Write(new byte[] { 0xCF, 0xFA, 0xED, 0xFE, 0x00, 0x00, 0x00, 0x00 });
        }
    }

    private static byte[] BuildBinaryPlistDict((string Key, string Val)[] pairs)
    {
        using var ms = new MemoryStream();
        ms.Write("bplist00"u8);

        int count = pairs.Length;
        var offsets = new List<int>();
        // Object 0 is root dict (header marker + 2*count refs of 1 byte each)
        offsets.Add((int)ms.Position);
        byte dictMarker = count < 15 ? (byte)(0xD0 | count) : throw new NotSupportedException();
        ms.WriteByte(dictMarker);
        for (int i = 0; i < count; i++) ms.WriteByte((byte)(1 + i));
        for (int i = 0; i < count; i++) ms.WriteByte((byte)(1 + count + i));

        void WriteAsciiObj(string text)
        {
            offsets.Add((int)ms.Position);
            byte[] ascii = Encoding.ASCII.GetBytes(text);
            if (ascii.Length < 15)
            {
                ms.WriteByte((byte)(0x50 | ascii.Length));
            }
            else
            {
                ms.WriteByte(0x5F);
                ms.WriteByte(0x10);
                ms.WriteByte((byte)ascii.Length);
            }
            ms.Write(ascii);
        }

        foreach (var p in pairs) WriteAsciiObj(p.Key);
        foreach (var p in pairs) WriteAsciiObj(p.Val);

        long offsetTableStart = ms.Position;
        Span<byte> b = stackalloc byte[2];
        foreach (int off in offsets)
        {
            BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)off);
            ms.Write(b);
        }

        byte[] trailer = new byte[32];
        trailer[6] = 2; // offsetIntSize
        trailer[7] = 1; // objectRefSize
        BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(8, 8), (ulong)offsets.Count);
        BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(16, 8), 0); // topObject
        BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(24, 8), (ulong)offsetTableStart);
        ms.Write(trailer);

        return ms.ToArray();
    }
}
