using System.Text.Json;
using RepoDrop.Cli;
using RepoDrop.Core.Models;
using Xunit;

namespace RepoDrop.Tests;

public sealed class CliCommandTests : IDisposable
{
    private readonly string tempDir;

    public CliCommandTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "RepoDropCliTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task CliWorkflow_InitAddToggleListRemove_WorksEndToEnd()
    {
        string repoDir = Path.Combine(tempDir, "repo");
        string srcDeb = Path.Combine(tempDir, "sample.deb");
        File.WriteAllBytes(srcDeb, DebInspectorTests.BuildSyntheticDeb("com.cli.app", "CLI App", "0.9.1", "iphoneos-arm64", "gz"));

        Assert.Equal(0, await RunCli("--repo", repoDir, "init", "--origin", "CLI Repo", "--port", "8099"));
        Assert.Equal(0, await RunCli("--repo", repoDir, "add", srcDeb));

        var (listCode, listJson, _) = await RunCliWithOutput("--repo", repoDir, "list", "--json");
        Assert.Equal(0, listCode);
        var entries = JsonSerializer.Deserialize(listJson, RepoJsonContext.Default.ListRepoPackageEntry);
        Assert.NotNull(entries);
        Assert.Single(entries!);
        Assert.True(entries[0].Enabled);

        Assert.Equal(0, await RunCli("--repo", repoDir, "disable", "com.cli.app"));
        var (_, disabledJson, _) = await RunCliWithOutput("--repo", repoDir, "list", "--disabled", "--json");
        var disabled = JsonSerializer.Deserialize(disabledJson, RepoJsonContext.Default.ListRepoPackageEntry);
        Assert.Single(disabled!);

        Assert.Equal(0, await RunCli("--repo", repoDir, "enable", "all"));
        Assert.Equal(0, await RunCli("--repo", repoDir, "config", "set", "--label", "Updated Label"));
        Assert.Equal(0, await RunCli("--repo", repoDir, "rebuild"));
        Assert.Equal(0, await RunCli("--repo", repoDir, "remove", "com.cli.app"));

        var (_, finalJson, _) = await RunCliWithOutput("--repo", repoDir, "list", "--json");
        var finalEntries = JsonSerializer.Deserialize(finalJson, RepoJsonContext.Default.ListRepoPackageEntry);
        Assert.Empty(finalEntries!);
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
}
