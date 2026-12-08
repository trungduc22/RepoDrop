using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using RepoDrop.Core.Server;
using RepoDrop.Core.Workspace;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.ZStandard;
using Xunit;

namespace RepoDrop.Tests;

public sealed class AptMetadataAndServerTests : IDisposable
{
    private readonly string tempDir;

    public AptMetadataAndServerTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "RepoDropTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task WorkspaceAndHttpServer_GenerateValidMetadata_AndEnforceEnableDisableToggle()
    {
        var ws = new RepoWorkspace(tempDir);
        ws.Initialize(cfg =>
        {
            cfg.Origin = "Test Repo";
            cfg.Label = "Test Repo";
            cfg.BindAddress = "127.0.0.1";
            cfg.Port = 0;
        });

        string deb1 = Path.Combine(tempDir, "pkg1.deb");
        string deb2 = Path.Combine(tempDir, "pkg2.deb");
        File.WriteAllBytes(deb1, DebInspectorTests.BuildSyntheticDeb("com.test.rootful", "Rootful App", "1.0.0", "iphoneos-arm", "gz"));
        File.WriteAllBytes(deb2, DebInspectorTests.BuildSyntheticDeb("com.test.rootless", "Rootless Tweak", "2.1.0", "iphoneos-arm64", "zst"));

        var r1 = ws.AddDeb(deb1);
        var r2 = ws.AddDeb(deb2);

        // Verify Release LF-only & matching hashes
        string release = File.ReadAllText(Path.Combine(tempDir, "Release"), Encoding.UTF8);
        Assert.DoesNotContain("\r", release);
        Assert.Contains("Architectures: iphoneos-arm iphoneos-arm64", release);

        byte[] pkgBytes = File.ReadAllBytes(Path.Combine(tempDir, "Packages"));
        string expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(pkgBytes));
        Assert.Contains(expectedSha256, release);

        // Decompress Packages.gz, Packages.bz2, Packages.zst and compare exact bytes
        using (var fs = File.OpenRead(Path.Combine(tempDir, "Packages.gz")))
        using (var gz = new GZipStream(fs, CompressionMode.Decompress))
        using (var outMs = new MemoryStream())
        {
            gz.CopyTo(outMs);
            Assert.Equal(pkgBytes, outMs.ToArray());
        }

        using (var fs = File.OpenRead(Path.Combine(tempDir, "Packages.bz2")))
        using (var bz = new BZip2Stream(fs, SharpCompress.Compressors.CompressionMode.Decompress, decompressConcatenated: false))
        using (var outMs = new MemoryStream())
        {
            bz.CopyTo(outMs);
            Assert.Equal(pkgBytes, outMs.ToArray());
        }

        using (var fs = File.OpenRead(Path.Combine(tempDir, "Packages.zst")))
        using (var zst = new DecompressionStream(fs))
        using (var outMs = new MemoryStream())
        {
            zst.CopyTo(outMs);
            Assert.Equal(pkgBytes, outMs.ToArray());
        }

        // Start server on ephemeral port 0
        await using var server = new AptHttpServer(ws);
        await server.StartAsync("127.0.0.1", 0);
        Assert.True(server.BoundPort > 0);

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };

        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/Release")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/Packages.bz2")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/Packages.zst")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/depictions/{r1.Entry.Package}.json")).StatusCode);

        // Cydia/APT flat-repo /./ path requests must resolve cleanly
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/./Release")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/./Packages.bz2")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/./Packages.gz")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/./Packages")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/./debs/{r1.Entry.FileName}")).StatusCode);

        // HEAD & Range test on enabled deb
        using var headResp = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/debs/{r2.Entry.FileName}"));
        Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
        Assert.Equal(r2.Entry.Size, headResp.Content.Headers.ContentLength);

        var rangeReq = new HttpRequestMessage(HttpMethod.Get, $"/debs/{r2.Entry.FileName}");
        rangeReq.Headers.Range = new RangeHeaderValue(0, 15);
        using var rangeResp = await http.SendAsync(rangeReq);
        Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
        byte[] slice = await rangeResp.Content.ReadAsByteArrayAsync();
        Assert.Equal(16, slice.Length);

        // Disable package 2 -> removed from Packages & returns 404 on /debs/ and /depictions/
        Assert.Equal(1, ws.SetEnabled(r2.Entry.Package, enabled: false, baseUrl: server.LanUrl.TrimEnd('/')));
        string packagesAfterDisable = await http.GetStringAsync("/Packages");
        Assert.Contains("com.test.rootful", packagesAfterDisable);
        Assert.DoesNotContain("com.test.rootless", packagesAfterDisable);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/debs/{r2.Entry.FileName}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/./debs/{r2.Entry.FileName}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/depictions/{r2.Entry.Package}.json")).StatusCode);

        // Re-enable package 2 -> back in Packages & 200 OK
        Assert.Equal(1, ws.SetEnabled(r2.Entry.FileName, enabled: true, baseUrl: server.LanUrl.TrimEnd('/')));
        string packagesAfterEnable = await http.GetStringAsync("/Packages");
        Assert.Contains("com.test.rootless", packagesAfterEnable);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/debs/{r2.Entry.FileName}")).StatusCode);

        // Path traversal blocked
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/debs/..%2Frepo.json")).StatusCode);
    }
}
