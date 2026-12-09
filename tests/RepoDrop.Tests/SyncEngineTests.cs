using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RepoDrop.Cli;
using RepoDrop.Core.Models;
using RepoDrop.Core.Sync;
using RepoDrop.Core.Workspace;
using Xunit;

namespace RepoDrop.Tests;

public sealed class SyncEngineTests : IDisposable
{
    private readonly string tempDir;

    public SyncEngineTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "RepoDropSyncTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task GitHubSync_PrefersDebAndKeepsBothArchitectures_AndSkipsUnchanged()
    {
        string repoDir = Path.Combine(tempDir, "repo-gh-deb");
        var ws = new RepoWorkspace(repoDir);
        ws.Initialize();

        byte[] debRootful = DebInspectorTests.BuildSyntheticDeb("app.backthread.companion", "BackThread", "0.3.15", "iphoneos-arm");
        byte[] debRootless = DebInspectorTests.BuildSyntheticDeb("app.backthread.companion", "BackThread", "0.3.15", "iphoneos-arm64");
        byte[] ipaBytes = BuildSyntheticIpaBytes("BackThread.app", "app.backthread.companion", "BackThread", "0.3.15");
        string shaRootful = Convert.ToHexStringLower(SHA256.HashData(debRootful));
        string shaRootless = Convert.ToHexStringLower(SHA256.HashData(debRootless));

        ws.AddOrUpdateSyncSource(new SyncSourceConfig
        {
            Id = "bt",
            Kind = "github",
            Name = "BackThread",
            Repository = "trungduc22/BackThread",
            PreferKind = "deb"
        });

        string releaseJson = $$"""
        {
          "tag_name": "v0.3.15",
          "name": "BackThread 0.3.15",
          "prerelease": false,
          "draft": false,
          "assets": [
            { "id": 101, "name": "BackThread-iOS12-rootful.deb", "size": {{debRootful.Length}}, "digest": "sha256:{{shaRootful}}", "browser_download_url": "https://dl.test/bt-rootful.deb" },
            { "id": 102, "name": "BackThread-iOS15-18-rootless.deb", "size": {{debRootless.Length}}, "digest": "sha256:{{shaRootless}}", "browser_download_url": "https://dl.test/bt-rootless.deb" },
            { "id": 103, "name": "BackThread-iOS12.ipa", "size": {{ipaBytes.Length}}, "browser_download_url": "https://dl.test/bt.ipa" }
          ]
        }
        """;

        int ipaDownloads = 0;
        var handler = new MockHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url == "https://api.github.com/repos/trungduc22/BackThread/releases/latest")
                return JsonResponse(releaseJson);
            if (url == "https://dl.test/bt-rootful.deb")
                return BytesResponse(debRootful);
            if (url == "https://dl.test/bt-rootless.deb")
                return BytesResponse(debRootless);
            if (url == "https://dl.test/bt.ipa")
            {
                ipaDownloads++;
                return BytesResponse(ipaBytes);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var engine = new RepoSyncEngine(http);

        var run1 = await engine.SyncAsync(ws);
        Assert.Empty(run1.Errors);
        Assert.Equal(2, run1.AddedCount);
        Assert.Equal(0, ipaDownloads);

        var manifest = ws.Load();
        Assert.Equal(2, manifest.Packages.Count);
        Assert.Contains(manifest.Packages, p => p.Architecture == "iphoneos-arm");
        Assert.Contains(manifest.Packages, p => p.Architecture == "iphoneos-arm64");

        // Second sync should skip unchanged assets by SHA256
        var run2 = await engine.SyncAsync(ws);
        Assert.Equal(0, run2.AddedCount);
        Assert.Equal(2, run2.SkippedCount);
    }

    [Fact]
    public async Task GitHubSync_FallsBackToDebBuilder_WhenReleaseHasOnlyIpa()
    {
        string repoDir = Path.Combine(tempDir, "repo-gh-ipa");
        var ws = new RepoWorkspace(repoDir);
        ws.Initialize();

        byte[] ipaBytes = BuildSyntheticIpaBytes("OnlyIpa.app", "com.test.onlyipa", "OnlyIPA", "1.4.0");
        ws.AddOrUpdateSyncSource(new SyncSourceConfig
        {
            Id = "onlyipa",
            Kind = "github",
            Name = "OnlyIPA",
            Repository = "trungduc22/OnlyIPA",
            PreferKind = "deb"
        });

        string releaseJson = $$"""
        {
          "tag_name": "v1.4.0",
          "prerelease": false,
          "draft": false,
          "assets": [
            { "id": 201, "name": "OnlyIPA-iOS12.ipa", "size": {{ipaBytes.Length}}, "browser_download_url": "https://dl.test/OnlyIPA-iOS12.ipa" }
          ]
        }
        """;

        var handler = new MockHttpMessageHandler(req => req.RequestUri!.ToString() switch
        {
            "https://api.github.com/repos/trungduc22/OnlyIPA/releases/latest" => JsonResponse(releaseJson),
            "https://dl.test/OnlyIPA-iOS12.ipa" => BytesResponse(ipaBytes),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        using var http = new HttpClient(handler);
        using var engine = new RepoSyncEngine(http);
        var run = await engine.SyncAsync(ws);

        Assert.Empty(run.Errors);
        Assert.Equal(1, run.AddedCount);
        var pkgs = ws.Load().Packages;
        Assert.Single(pkgs);
        Assert.Equal("ipa", pkgs[0].SourceKind);
        Assert.Equal("com.test.onlyipa", pkgs[0].Package);
        Assert.Equal("1.4.0", pkgs[0].Version);
    }

    [Fact]
    public async Task GitHubSync_ActionsArtifactsZip_ExtractsAndImportsDeb()
    {
        string repoDir = Path.Combine(tempDir, "repo-gh-actions");
        var ws = new RepoWorkspace(repoDir);
        ws.Initialize();

        byte[] debBytes = DebInspectorTests.BuildSyntheticDeb("com.lopitan.jetslim", "JetSlim", "1.2.0", "iphoneos-arm");
        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = zip.CreateEntry("dist/JetSlim-1.2.0-rootful.deb");
                using var s = entry.Open();
                s.Write(debBytes);
            }
            zipBytes = ms.ToArray();
        }

        ws.AddOrUpdateSyncSource(new SyncSourceConfig
        {
            Id = "js",
            Kind = "github",
            Name = "JetSlim",
            Repository = "trungduc22/JetSlim",
            GitHubToken = "ghp_testtoken",
            IncludeActionsArtifacts = true,
            PreferKind = "deb"
        });

        var handler = new MockHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url == "https://api.github.com/repos/trungduc22/JetSlim/releases/latest")
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (url == "https://api.github.com/repos/trungduc22/JetSlim/releases?per_page=10")
                return JsonResponse("[]");
            if (url == "https://api.github.com/repos/trungduc22/JetSlim/actions/runs?status=success&per_page=5")
                return JsonResponse("""{"workflow_runs":[{"id":99001,"head_sha":"abc123","conclusion":"success"}]}""");
            if (url == "https://api.github.com/repos/trungduc22/JetSlim/actions/runs/99001/artifacts")
                return JsonResponse("""{"artifacts":[{"id":55001,"name":"JetSlim-deb","size_in_bytes":1024,"expired":false,"archive_download_url":"https://api.github.com/repos/trungduc22/JetSlim/actions/artifacts/55001/zip"}]}""");
            if (url == "https://api.github.com/repos/trungduc22/JetSlim/actions/artifacts/55001/zip")
            {
                Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
                return BytesResponse(zipBytes);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var engine = new RepoSyncEngine(http);
        var run = await engine.SyncAsync(ws);

        Assert.Empty(run.Errors);
        Assert.Equal(1, run.AddedCount);
        Assert.Single(ws.Load().Packages);
        Assert.Equal("com.lopitan.jetslim", ws.Load().Packages[0].Package);
    }

    [Fact]
    public async Task GoogleDriveSync_DownloadsDebAndIpaWithApiKey_AndSkipsOnMatchingMd5()
    {
        string repoDir = Path.Combine(tempDir, "repo-gdrive");
        var ws = new RepoWorkspace(repoDir);
        ws.Initialize();

        byte[] debBytes = DebInspectorTests.BuildSyntheticDeb("com.drive.tweak", "Drive Tweak", "2.0.0", "iphoneos-arm");
        byte[] ipaBytes = BuildSyntheticIpaBytes("DriveApp.app", "com.drive.app", "Drive App", "1.1.0");
        string debMd5 = Convert.ToHexStringLower(MD5.HashData(debBytes));
        string ipaMd5 = Convert.ToHexStringLower(MD5.HashData(ipaBytes));

        ws.AddOrUpdateSyncSource(new SyncSourceConfig
        {
            Id = "gd1",
            Kind = "gdrive",
            Name = "My Drive Repo",
            DriveFolderId = "FOLDER_XYZ",
            DriveApiKey = "AIzaTestKey123",
            PreferKind = "all"
        });

        string listJson = $$"""
        {
          "files": [
            { "id": "FILE_DEB", "name": "DriveTweak.deb", "size": "{{debBytes.Length}}", "md5Checksum": "{{debMd5}}" },
            { "id": "FILE_IPA", "name": "DriveApp.ipa", "size": "{{ipaBytes.Length}}", "md5Checksum": "{{ipaMd5}}" },
            { "id": "FILE_TXT", "name": "readme.txt", "size": "12", "md5Checksum": "0000" }
          ]
        }
        """;

        var handler = new MockHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.StartsWith("https://www.googleapis.com/drive/v3/files?q=", StringComparison.Ordinal))
            {
                Assert.Contains("key=AIzaTestKey123", url);
                return JsonResponse(listJson);
            }
            if (url.StartsWith("https://www.googleapis.com/drive/v3/files/FILE_DEB?alt=media", StringComparison.Ordinal))
                return BytesResponse(debBytes);
            if (url.StartsWith("https://www.googleapis.com/drive/v3/files/FILE_IPA?alt=media", StringComparison.Ordinal))
                return BytesResponse(ipaBytes);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var engine = new RepoSyncEngine(http);
        var run1 = await engine.SyncAsync(ws);

        Assert.Empty(run1.Errors);
        Assert.Equal(2, run1.AddedCount);
        Assert.Equal(2, ws.Load().Packages.Count);
        Assert.True(File.Exists(Path.Combine(repoDir, "Packages")));
        Assert.True(File.Exists(Path.Combine(repoDir, "Release")));

        var run2 = await engine.SyncAsync(ws);
        Assert.Equal(0, run2.AddedCount);
        Assert.Equal(2, run2.SkippedCount);
    }

    [Fact]
    public async Task CliSourceAndStatusCommands_WorkAndRedactSecrets()
    {
        string repoDir = Path.Combine(tempDir, "repo-cli-sync");

        Assert.Equal(0, await RunCli("--repo", repoDir, "init", "--origin", "Sync CLI"));
        Assert.Equal(0, await RunCli("--repo", repoDir, "source", "add", "github", "trungduc22/LiteChat", "--token", "ghp_secret123", "--prefer", "deb"));
        Assert.Equal(0, await RunCli("--repo", repoDir, "source", "add", "gdrive", "--folder", "FLD123", "--api-key", "AIzaSecret999"));

        var (listCode, listJson, _) = await RunCliWithOutput("--repo", repoDir, "source", "list", "--json");
        Assert.Equal(0, listCode);
        Assert.DoesNotContain("ghp_secret123", listJson);
        Assert.DoesNotContain("AIzaSecret999", listJson);
        var sources = JsonSerializer.Deserialize(listJson, RepoJsonContext.Default.ListSyncSourceConfig);
        Assert.NotNull(sources);
        Assert.Equal(2, sources!.Count);

        var (stCode, stJson, _) = await RunCliWithOutput("--repo", repoDir, "status", "--json");
        Assert.Equal(0, stCode);
        var status = JsonSerializer.Deserialize(stJson, RepoJsonContext.Default.RepoStatusSummary);
        Assert.NotNull(status);
        Assert.Equal(2, status!.SyncSourceCount);

        Assert.Equal(0, await RunCli("--repo", repoDir, "source", "remove", "trungduc22/LiteChat"));
        var (_, afterJson, _) = await RunCliWithOutput("--repo", repoDir, "source", "list", "--json");
        var after = JsonSerializer.Deserialize(afterJson, RepoJsonContext.Default.ListSyncSourceConfig);
        Assert.Single(after!);
    }

    private static async Task<int> RunCli(params string[] args)
    {
        var (code, _, _) = await RunCliWithOutput(args);
        return code;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCliWithOutput(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int code = await CliRunner.ExecuteAsync(args, stdout, stderr);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage BytesResponse(byte[] bytes)
    {
        var msg = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes)
        };
        msg.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return msg;
    }

    private static byte[] BuildSyntheticIpaBytes(string appFolder, string bundleId, string displayName, string version)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            string execName = Path.GetFileNameWithoutExtension(appFolder);
            string plist = $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0">
                <dict>
                    <key>CFBundleIdentifier</key><string>{bundleId}</string>
                    <key>CFBundleDisplayName</key><string>{displayName}</string>
                    <key>CFBundleShortVersionString</key><string>{version}</string>
                    <key>MinimumOSVersion</key><string>12.0</string>
                    <key>CFBundleExecutable</key><string>{execName}</string>
                </dict>
                </plist>
                """;
            var plistEntry = zip.CreateEntry($"Payload/{appFolder}/Info.plist");
            using (var s = plistEntry.Open())
                s.Write(Encoding.UTF8.GetBytes(plist));

            var binEntry = zip.CreateEntry($"Payload/{appFolder}/{execName}");
            using (var s = binEntry.Open())
                s.Write([0xCF, 0xFA, 0xED, 0xFE, 0x00, 0x00, 0x00, 0x00]);
        }
        return ms.ToArray();
    }

    private sealed class MockHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
