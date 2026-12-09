using RepoDrop.Core.Models;
using RepoDrop.Core.Network;
using RepoDrop.Core.Server;
using RepoDrop.Core.Sync;
using RepoDrop.Core.Workspace;

namespace RepoDrop.App.Services;

/// <summary>
/// Bridges RepoWorkspace, AptHttpServer, and external CLI edits for the WinUI 3 shell.
/// </summary>
public sealed class RepoServerController : IAsyncDisposable
{
    private RepoWorkspace workspace;
    private AptHttpServer server;
    private FileSystemWatcher? watcher;
    private CancellationTokenSource? debounceCts;

    public string RepoPath => workspace.RootPath;
    public bool IsRunning => server.IsRunning;
    public int BoundPort => server.BoundPort;
    public string LanIp { get; private set; }
    private string DefaultBaseUrl => $"http://{LanIp}:8088";
    public string ActiveBaseUrl => server is { IsRunning: true }
        ? $"http://{server.LanIp}:{server.BoundPort}"
        : $"http://{LanIp}:{LoadManifest().Config.Port}";
    public string ActiveLanUrl => ActiveBaseUrl + "/";
    public string ActiveSileoUrl => $"sileo://source/{ActiveLanUrl}";

    public event EventHandler? StateChanged;

    public RepoServerController(string initialRepoPath)
    {
        LanIp = NetworkDiscovery.GetPreferredLanIp();
        workspace = new RepoWorkspace(initialRepoPath);
        if (!File.Exists(workspace.ManifestPath))
            workspace.Initialize(baseUrl: DefaultBaseUrl);
        server = new AptHttpServer(workspace);
        StartWatcher();
    }

    public RepoManifest LoadManifest()
    {
        if (!File.Exists(workspace.ManifestPath))
            return workspace.Initialize(baseUrl: DefaultBaseUrl);
        return workspace.Load();
    }

    public async Task SwitchRepositoryAsync(string newRepoPath)
    {
        bool wasRunning = server.IsRunning;
        await StopServerAsync().ConfigureAwait(false);
        StopWatcher();

        workspace = new RepoWorkspace(newRepoPath);
        if (!File.Exists(workspace.ManifestPath))
            workspace.Initialize(baseUrl: DefaultBaseUrl);
        RepoWorkspace.SaveDefaultRepoPath(workspace.RootPath);

        server = new AptHttpServer(workspace);
        StartWatcher();

        if (wasRunning)
            await StartServerAsync().ConfigureAwait(false);

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task StartServerAsync()
    {
        LanIp = NetworkDiscovery.GetPreferredLanIp();
        await server.StartAsync().ConfigureAwait(false);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task StopServerAsync()
    {
        await server.StopAsync().ConfigureAwait(false);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task ToggleServerAsync()
    {
        if (IsRunning)
            await StopServerAsync().ConfigureAwait(false);
        else
            await StartServerAsync().ConfigureAwait(false);
    }

    public IReadOnlyList<AddDebResult> AddPaths(IEnumerable<string> paths)
    {
        var added = new List<AddDebResult>();
        string baseUrl = ActiveBaseUrl;

        foreach (string p in paths)
        {
            if (Directory.Exists(p))
            {
                added.AddRange(workspace.AddDirectory(p, enabled: true, replaceSamePackage: false, baseUrl: baseUrl));
            }
            else if (File.Exists(p))
            {
                string ext = Path.GetExtension(p);
                if (ext.Equals(".deb", StringComparison.OrdinalIgnoreCase))
                    added.Add(workspace.AddDeb(p, enabled: true, replaceSamePackage: false, baseUrl: baseUrl));
                else if (ext.Equals(".ipa", StringComparison.OrdinalIgnoreCase))
                    added.Add(workspace.AddIpa(p, "iphoneos-arm", enabled: true, replaceSamePackage: false, baseUrl: baseUrl));
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return added;
    }

    public async Task<AddDebResult> AddHotIpaAsync(
        string remoteUrl,
        string? name = null,
        string? packageId = null,
        string? version = null,
        string architecture = "iphoneos-arm",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            string? probed = await RepoDrop.Core.Ipa.GoogleDriveUrlHelper.TryProbeSuggestedFileNameAsync(remoteUrl, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(probed))
                name = Path.GetFileNameWithoutExtension(probed);
        }

        var result = workspace.AddHotIpa(
            remoteUrl: remoteUrl,
            displayName: name,
            packageId: packageId,
            version: version,
            architecture: architecture,
            enabled: true,
            replaceSamePackage: true,
            baseUrl: ActiveBaseUrl);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public void SetPackageEnabled(string fileName, bool enabled)
    {
        workspace.SetEnabled(fileName, enabled, ActiveBaseUrl);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RemovePackage(string fileName)
    {
        workspace.Remove(fileName, ActiveBaseUrl);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<SyncSourceConfig> GetSyncSources()
        => workspace.GetSyncSources();

    public SyncSourceConfig AddOrUpdateSyncSource(SyncSourceConfig source)
    {
        var saved = workspace.AddOrUpdateSyncSource(source);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return saved;
    }

    public void RemoveSyncSource(string selector)
    {
        workspace.RemoveSyncSource(selector);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<SyncRunResult> SyncAsync(string? selector = null, CancellationToken ct = default)
    {
        using var engine = new RepoSyncEngine();
        var res = await engine.SyncAsync(workspace, selector, ActiveBaseUrl, ct).ConfigureAwait(false);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return res;
    }

    public async Task UpdateRepoConfigAsync(string label, int port)
    {
        bool restartNeeded = IsRunning && LoadManifest().Config.Port != port;
        workspace.UpdateConfig(cfg =>
        {
            if (!string.IsNullOrWhiteSpace(label))
            {
                cfg.Origin = label.Trim();
                cfg.Label = label.Trim();
            }
            if (port is > 0 and <= 65535)
                cfg.Port = port;
        }, ActiveBaseUrl);

        if (restartNeeded)
        {
            await server.StopAsync().ConfigureAwait(false);
            await server.StartAsync().ConfigureAwait(false);
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void StartWatcher()
    {
        try
        {
            Directory.CreateDirectory(workspace.RootPath);
            watcher = new FileSystemWatcher(workspace.RootPath, "repo.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            watcher.Changed += OnRepoFileChanged;
            watcher.Created += OnRepoFileChanged;
        }
        catch
        {
        }
    }

    private void StopWatcher()
    {
        if (watcher is not null)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Changed -= OnRepoFileChanged;
            watcher.Created -= OnRepoFileChanged;
            watcher.Dispose();
            watcher = null;
        }
    }

    private void OnRepoFileChanged(object sender, FileSystemEventArgs e)
    {
        debounceCts?.Cancel();
        debounceCts?.Dispose();
        debounceCts = new CancellationTokenSource();
        var token = debounceCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, token).ConfigureAwait(false);
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (OperationCanceledException)
            {
            }
        }, token);
    }

    public async ValueTask DisposeAsync()
    {
        debounceCts?.Cancel();
        debounceCts?.Dispose();
        StopWatcher();
        await server.DisposeAsync().ConfigureAwait(false);
    }
}
