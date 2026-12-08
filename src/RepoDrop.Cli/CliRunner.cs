using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using RepoDrop.Core.Apt;
using RepoDrop.Core.Deb;
using RepoDrop.Core.Ipa;
using RepoDrop.Core.Models;
using RepoDrop.Core.Network;
using RepoDrop.Core.Server;
using RepoDrop.Core.Workspace;

namespace RepoDrop.Cli;

public static class CliRunner
{
    public const string VersionText = "RepoDrop CLI 1.1.0";

    public static async Task<int> ExecuteAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct = default)
    {
        if (args.Length == 0)
        {
            PrintHelp(stdout);
            return 0;
        }

        string? repoOverride = null;
        var remaining = new List<string>();
        bool showHelp = false;
        bool showVersion = false;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a is "--repo" or "-r")
            {
                if (i + 1 >= args.Length)
                {
                    await stderr.WriteLineAsync("Error: --repo requires a directory path.").ConfigureAwait(false);
                    return 2;
                }
                repoOverride = args[++i];
            }
            else if (a is "-h" or "--help")
            {
                showHelp = true;
            }
            else if (a is "-v" or "--version")
            {
                showVersion = true;
            }
            else
            {
                remaining.Add(a);
            }
        }

        if (showVersion)
        {
            await stdout.WriteLineAsync(VersionText).ConfigureAwait(false);
            return 0;
        }

        if (showHelp || remaining.Count == 0)
        {
            PrintHelp(stdout);
            return 0;
        }

        string command = remaining[0].ToLowerInvariant();
        string[] cmdArgs = remaining.Skip(1).ToArray();

        try
        {
            return command switch
            {
                "init" => HandleInit(cmdArgs, repoOverride, stdout),
                "add" => await HandleAddAsync(cmdArgs, repoOverride, stdout, stderr, ct).ConfigureAwait(false),
                "add-drive" => await HandleAddDriveAsync(cmdArgs, repoOverride, stdout, stderr, ct).ConfigureAwait(false),
                "remove" or "rm" => HandleRemove(cmdArgs, repoOverride, stdout, stderr),
                "list" or "ls" => HandleList(cmdArgs, repoOverride, stdout),
                "enable" => HandleSetEnabled(cmdArgs, repoOverride, enabled: true, stdout, stderr),
                "disable" => HandleSetEnabled(cmdArgs, repoOverride, enabled: false, stdout, stderr),
                "inspect" => HandleInspect(cmdArgs, stdout, stderr),
                "config" => HandleConfig(cmdArgs, repoOverride, stdout, stderr),
                "rebuild" => HandleRebuild(repoOverride, stdout),
                "serve" => await HandleServeAsync(cmdArgs, repoOverride, stdout, stderr, ct).ConfigureAwait(false),
                "gui" => HandleGui(repoOverride, stdout, stderr),
                "help" => PrintHelpReturn(stdout),
                _ => await UnknownCommandAsync(command, stderr).ConfigureAwait(false)
            };
        }
        catch (Exception ex)
        {
            await stderr.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    private static int HandleInit(string[] args, string? repoOverride, TextWriter stdout)
    {
        string? targetDir = repoOverride;
        string? origin = null;
        string? label = null;
        string? desc = null;
        int? port = null;
        bool setDefault = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--origin" when i + 1 < args.Length:
                    origin = args[++i];
                    break;
                case "--label" when i + 1 < args.Length:
                    label = args[++i];
                    break;
                case "--desc" or "--description" when i + 1 < args.Length:
                    desc = args[++i];
                    break;
                case "--port" when i + 1 < args.Length && int.TryParse(args[++i], out int p):
                    port = p;
                    break;
                case "--set-default":
                    setDefault = true;
                    break;
                default:
                    if (!args[i].StartsWith('-') && targetDir is null)
                        targetDir = args[i];
                    break;
            }
        }

        string resolvedDir = RepoWorkspace.ResolveDefaultRepoPath(targetDir);
        var ws = new RepoWorkspace(resolvedDir);
        var manifest = ws.Initialize(cfg =>
        {
            if (!string.IsNullOrWhiteSpace(origin)) cfg.Origin = origin;
            if (!string.IsNullOrWhiteSpace(label)) cfg.Label = label;
            if (!string.IsNullOrWhiteSpace(desc)) cfg.Description = desc;
            if (port is > 0 and <= 65535) cfg.Port = port.Value;
        });

        if (setDefault)
            RepoWorkspace.SaveDefaultRepoPath(ws.RootPath);

        stdout.WriteLine($"Initialized repository: {ws.RootPath}");
        stdout.WriteLine($"Origin: {manifest.Config.Origin} | Port: {manifest.Config.Port}");
        return 0;
    }

    private static async Task<int> HandleAddAsync(string[] args, string? repoOverride, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        bool disabled = false;
        bool replace = false;
        string arch = "iphoneos-arm";
        var inputs = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--disabled") disabled = true;
            else if (a == "--replace") replace = true;
            else if (a == "--arch" && i + 1 < args.Length) arch = args[++i];
            else inputs.Add(a);
        }

        if (inputs.Count == 0)
        {
            await stderr.WriteLineAsync("Usage: repodrop add <file.deb|file.ipa|folder|drive-url ...> [--disabled] [--replace] [--arch <arch>]").ConfigureAwait(false);
            return 2;
        }

        var ws = OpenWorkspace(repoOverride, createIfMissing: true);
        int count = 0;

        foreach (string input in inputs)
        {
            if (input.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                input.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                string? guessedName = await GoogleDriveUrlHelper.TryProbeSuggestedFileNameAsync(input, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(guessedName))
                    guessedName = Path.GetFileNameWithoutExtension(guessedName);
                var item = ws.AddHotIpa(input, displayName: guessedName, architecture: arch, enabled: !disabled, replaceSamePackage: replace);
                count++;
                await stdout.WriteLineAsync($"+ [DRIVE] {item.Entry.Name} ({item.Entry.Package} v{item.Entry.Version}, {item.Entry.Architecture}) [{(item.Entry.Enabled ? "ON" : "OFF")}]").ConfigureAwait(false);
            }
            else if (Directory.Exists(input))
            {
                var added = ws.AddDirectory(input, enabled: !disabled, replaceSamePackage: replace);
                foreach (var item in added)
                {
                    count++;
                    string tag = item.Entry.SourceKind == "ipa" ? "[IPA] " : "";
                    await stdout.WriteLineAsync($"+ {tag}{item.Entry.Name} ({item.Entry.Package} v{item.Entry.Version}, {item.Entry.Architecture}) [{(item.Entry.Enabled ? "ON" : "OFF")}]").ConfigureAwait(false);
                }
            }
            else if (File.Exists(input))
            {
                bool isIpa = Path.GetExtension(input).Equals(".ipa", StringComparison.OrdinalIgnoreCase);
                var item = isIpa
                    ? ws.AddIpa(input, architecture: arch, enabled: !disabled, replaceSamePackage: replace)
                    : ws.AddDeb(input, enabled: !disabled, replaceSamePackage: replace);
                count++;
                string tag = isIpa ? "[IPA] " : "";
                await stdout.WriteLineAsync($"+ {tag}{item.Entry.Name} ({item.Entry.Package} v{item.Entry.Version}, {item.Entry.Architecture}) [{(item.Entry.Enabled ? "ON" : "OFF")}]").ConfigureAwait(false);
            }
            else
            {
                await stderr.WriteLineAsync($"Warning: Path not found: {input}").ConfigureAwait(false);
            }
        }

        if (count == 0)
        {
            await stderr.WriteLineAsync("No .deb, .ipa, or URL items were added.").ConfigureAwait(false);
            return 1;
        }

        await stdout.WriteLineAsync($"Updated APT metadata ({count} package(s) processed).").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> HandleAddDriveAsync(string[] args, string? repoOverride, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        string? url = null;
        string? name = null;
        string? pkgId = null;
        string? ver = null;
        string arch = "iphoneos-arm";
        string? desc = null;
        bool disabled = false;
        bool replace = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--name" when i + 1 < args.Length: name = args[++i]; break;
                case "--id" or "--package" when i + 1 < args.Length: pkgId = args[++i]; break;
                case "--ver" or "--version" when i + 1 < args.Length: ver = args[++i]; break;
                case "--arch" when i + 1 < args.Length: arch = args[++i]; break;
                case "--desc" or "--description" when i + 1 < args.Length: desc = args[++i]; break;
                case "--disabled": disabled = true; break;
                case "--replace": replace = true; break;
                default:
                    if (!args[i].StartsWith('-') && url is null)
                        url = args[i];
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(url))
        {
            await stderr.WriteLineAsync("Usage: repodrop add-drive <drive-or-ipa-url> [--name <name>] [--id <bundleId>] [--ver <version>] [--arch <arch>] [--desc <text>] [--disabled] [--replace]").ConfigureAwait(false);
            return 2;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            string? probed = await GoogleDriveUrlHelper.TryProbeSuggestedFileNameAsync(url, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(probed))
                name = Path.GetFileNameWithoutExtension(probed);
        }

        var ws = OpenWorkspace(repoOverride, createIfMissing: true);
        var item = ws.AddHotIpa(url, name, pkgId, ver, arch, desc, enabled: !disabled, replaceSamePackage: replace);
        await stdout.WriteLineAsync($"+ [DRIVE CÀI NÓNG] {item.Entry.Name} ({item.Entry.Package} v{item.Entry.Version}, {item.Entry.Architecture}) [{(item.Entry.Enabled ? "ON" : "OFF")}]").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Remote source: {item.Entry.RemoteUrl}").ConfigureAwait(false);
        return 0;
    }

    private static int HandleRemove(string[] args, string? repoOverride, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0)
        {
            stderr.WriteLine("Usage: repodrop remove <package|filename>");
            return 2;
        }

        var ws = OpenWorkspace(repoOverride, createIfMissing: false);
        int total = 0;
        foreach (string selector in args)
            total += ws.Remove(selector);

        if (total == 0)
        {
            stderr.WriteLine("No matching package found.");
            return 1;
        }

        stdout.WriteLine($"Removed {total} package(s) and rebuilt index.");
        return 0;
    }

    private static int HandleList(string[] args, string? repoOverride, TextWriter stdout)
    {
        bool onlyEnabled = args.Contains("--enabled", StringComparer.OrdinalIgnoreCase);
        bool onlyDisabled = args.Contains("--disabled", StringComparer.OrdinalIgnoreCase);
        bool json = args.Contains("--json", StringComparer.OrdinalIgnoreCase);

        var ws = OpenWorkspace(repoOverride, createIfMissing: true);
        var manifest = ws.Load();

        var filtered = manifest.Packages
            .Where(p => (!onlyEnabled || p.Enabled) && (!onlyDisabled || !p.Enabled))
            .OrderBy(p => p.Package, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Version, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (json)
        {
            stdout.WriteLine(JsonSerializer.Serialize(filtered, RepoJsonContext.Default.ListRepoPackageEntry));
            return 0;
        }

        stdout.WriteLine($"Repository: {ws.RootPath}");
        stdout.WriteLine($"Origin: {manifest.Config.Origin} | Port: {manifest.Config.Port} | Packages: {filtered.Count(p => p.Enabled)}/{manifest.Packages.Count} enabled");
        if (filtered.Count == 0)
        {
            stdout.WriteLine("(empty)");
            return 0;
        }

        stdout.WriteLine($"{"STATE",-6} {"TYPE",-6} {"PACKAGE",-28} {"VERSION",-10} {"ARCH",-16} {"SIZE",-10} {"NAME"}");
        foreach (var p in filtered)
        {
            string state = p.Enabled ? "ON" : "OFF";
            string kind = p.SourceKind switch
            {
                "hot-ipa" => "DRIVE",
                "ipa" => "IPA",
                _ => "DEB"
            };
            stdout.WriteLine($"{state,-6} {kind,-6} {Truncate(p.Package, 28),-28} {Truncate(p.Version, 10),-10} {Truncate(p.Architecture, 16),-16} {AptMetadataBuilder.FormatSize(p.Size),-10} {p.Name}");
        }

        return 0;
    }

    private static int HandleSetEnabled(string[] args, string? repoOverride, bool enabled, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0)
        {
            stderr.WriteLine($"Usage: repodrop {(enabled ? "enable" : "disable")} <package|filename|all>");
            return 2;
        }

        var ws = OpenWorkspace(repoOverride, createIfMissing: false);
        int updated = 0;
        foreach (string selector in args)
            updated += ws.SetEnabled(selector, enabled);

        if (updated == 0)
        {
            stderr.WriteLine("No matching package found.");
            return 1;
        }

        stdout.WriteLine($"{(enabled ? "Enabled" : "Disabled")} {updated} package(s) and rebuilt index.");
        return 0;
    }

    private static int HandleInspect(string[] args, TextWriter stdout, TextWriter stderr)
    {
        bool json = args.Contains("--json", StringComparer.OrdinalIgnoreCase);
        string? file = args.FirstOrDefault(a => !a.StartsWith('-'));
        if (string.IsNullOrWhiteSpace(file))
        {
            stderr.WriteLine("Usage: repodrop inspect <file.deb|file.ipa> [--json]");
            return 2;
        }

        if (Path.GetExtension(file).Equals(".ipa", StringComparison.OrdinalIgnoreCase))
        {
            var ipa = IpaInspector.Inspect(file);
            if (json)
            {
                stdout.WriteLine(JsonSerializer.Serialize(ipa, RepoJsonContext.Default.IpaMetadata));
                return 0;
            }
            stdout.WriteLine($"File:       {ipa.FileName} ({AptMetadataBuilder.FormatSize(ipa.Size)})");
            stdout.WriteLine($"Bundle ID:  {ipa.BundleId}");
            stdout.WriteLine($"Name:       {ipa.DisplayName}");
            stdout.WriteLine($"Version:    {ipa.Version}");
            stdout.WriteLine($"Min iOS:    {ipa.MinimumOSVersion}");
            stdout.WriteLine($"Executable: {ipa.ExecutableName}");
            stdout.WriteLine($"SHA256:     {ipa.Sha256}");
            return 0;
        }

        var meta = DebInspector.Inspect(file);
        if (json)
        {
            stdout.WriteLine(JsonSerializer.Serialize(meta, RepoJsonContext.Default.DebControlMetadata));
            return 0;
        }

        stdout.WriteLine($"File:         {meta.FileName} ({AptMetadataBuilder.FormatSize(meta.Size)})");
        stdout.WriteLine($"Package:      {meta.Package}");
        stdout.WriteLine($"Name:         {meta.Name}");
        stdout.WriteLine($"Version:      {meta.Version}");
        stdout.WriteLine($"Architecture: {AptMetadataBuilder.FormatArchitecture(meta.Architecture)}");
        stdout.WriteLine($"Section:      {meta.Section}");
        stdout.WriteLine($"Author:       {meta.Author}");
        stdout.WriteLine($"Maintainer:   {meta.Maintainer}");
        stdout.WriteLine($"Depends:      {meta.Depends}");
        stdout.WriteLine($"SHA256:       {meta.Sha256}");
        stdout.WriteLine($"Description:  {meta.Description}");
        return 0;
    }

    private static int HandleConfig(string[] args, string? repoOverride, TextWriter stdout, TextWriter stderr)
    {
        var ws = OpenWorkspace(repoOverride, createIfMissing: true);
        if (args.Length == 0 || args[0].Equals("show", StringComparison.OrdinalIgnoreCase))
        {
            var cfg = ws.Load().Config;
            stdout.WriteLine(JsonSerializer.Serialize(cfg, RepoJsonContext.Default.RepoConfig));
            return 0;
        }

        if (!args[0].Equals("set", StringComparison.OrdinalIgnoreCase))
        {
            stderr.WriteLine("Usage: repodrop config show | config set [--origin ...] [--label ...] [--desc ...] [--port N] [--bind IP] [--set-default]");
            return 2;
        }

        string? origin = null, label = null, desc = null, bind = null;
        int? port = null;
        bool setDefault = false;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--origin" when i + 1 < args.Length: origin = args[++i]; break;
                case "--label" when i + 1 < args.Length: label = args[++i]; break;
                case "--desc" or "--description" when i + 1 < args.Length: desc = args[++i]; break;
                case "--bind" when i + 1 < args.Length: bind = args[++i]; break;
                case "--port" when i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int p): port = p; break;
                case "--set-default": setDefault = true; break;
            }
        }

        var manifest = ws.UpdateConfig(cfg =>
        {
            if (!string.IsNullOrWhiteSpace(origin)) cfg.Origin = origin;
            if (!string.IsNullOrWhiteSpace(label)) cfg.Label = label;
            if (!string.IsNullOrWhiteSpace(desc)) cfg.Description = desc;
            if (!string.IsNullOrWhiteSpace(bind)) cfg.BindAddress = bind;
            if (port is > 0 and <= 65535) cfg.Port = port.Value;
        });

        if (setDefault)
            RepoWorkspace.SaveDefaultRepoPath(ws.RootPath);

        stdout.WriteLine(JsonSerializer.Serialize(manifest.Config, RepoJsonContext.Default.RepoConfig));
        return 0;
    }

    private static int HandleRebuild(string? repoOverride, TextWriter stdout)
    {
        var ws = OpenWorkspace(repoOverride, createIfMissing: true);
        var manifest = ws.Load();
        string baseUrl = $"http://{NetworkDiscovery.GetPreferredLanIp()}:{manifest.Config.Port}";
        ws.Rebuild(baseUrl);
        stdout.WriteLine($"Rebuilt Release, Packages(.gz/.bz2/.zst), depictions, and index.html in {ws.RootPath}");
        return 0;
    }

    private static async Task<int> HandleServeAsync(
        string[] args,
        string? repoOverride,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        int? port = null;
        string? bind = null;
        bool noQr = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port" or "-p" when i + 1 < args.Length && int.TryParse(args[++i], out int p):
                    port = p;
                    break;
                case "--bind" or "-b" when i + 1 < args.Length:
                    bind = args[++i];
                    break;
                case "--no-qr":
                    noQr = true;
                    break;
            }
        }

        var ws = OpenWorkspace(repoOverride, createIfMissing: true);
        await using var server = new AptHttpServer(ws);
        server.RequestLogged += log =>
            stdout.WriteLine($"[{log.TimestampUtc.ToLocalTime():HH:mm:ss}] {log.Method,-4} {log.Path,-40} -> {log.StatusCode} ({log.BytesSent} B)");

        await server.StartAsync(bind, port, ct).ConfigureAwait(false);
        var manifest = ws.Load();

        await stdout.WriteLineAsync($"Serving:  {ws.RootPath}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Origin:   {manifest.Config.Origin} ({manifest.Packages.Count(p => p.Enabled)}/{manifest.Packages.Count} enabled)").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Cydia:    {server.LanUrl}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Sileo:    {server.SileoUrl}").ConfigureAwait(false);
        await stdout.WriteLineAsync("Note:     Use plain http:// (not https://) on iOS 12 Cydia.").ConfigureAwait(false);

        if (!noQr)
        {
            await stdout.WriteLineAsync().ConfigureAwait(false);
            await stdout.WriteLineAsync(QrRenderer.RenderTerminal(server.LanUrl)).ConfigureAwait(false);
        }

        await stdout.WriteLineAsync("Press Ctrl+C to stop server...").ConfigureAwait(false);

        try
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        await server.StopAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync("Server stopped.").ConfigureAwait(false);
        return 0;
    }

    private static int HandleGui(string? repoOverride, TextWriter stdout, TextWriter stderr)
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "RepoDrop.App.exe"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "RepoDrop.App", "bin", "x64", "Release", "net10.0-windows10.0.19041.0", "win-x64", "RepoDrop.App.exe")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "RepoDrop.App", "bin", "x64", "Debug", "net10.0-windows10.0.19041.0", "win-x64", "RepoDrop.App.exe"))
        ];

        string? exe = candidates.FirstOrDefault(File.Exists);
        if (exe is null)
        {
            stderr.WriteLine("RepoDrop.App.exe was not found next to repodrop.exe.");
            return 1;
        }

        var psi = new ProcessStartInfo(exe) { UseShellExecute = true };
        if (!string.IsNullOrWhiteSpace(repoOverride))
            psi.Arguments = $"--repo \"{Path.GetFullPath(repoOverride)}\"";

        Process.Start(psi);
        stdout.WriteLine($"Launched GUI: {exe}");
        return 0;
    }

    private static RepoWorkspace OpenWorkspace(string? repoOverride, bool createIfMissing)
    {
        string path = RepoWorkspace.ResolveDefaultRepoPath(repoOverride);
        var ws = new RepoWorkspace(path);
        if (createIfMissing && !File.Exists(ws.ManifestPath))
            ws.Initialize();
        return ws;
    }

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static int PrintHelpReturn(TextWriter stdout)
    {
        PrintHelp(stdout);
        return 0;
    }

    private static async Task<int> UnknownCommandAsync(string cmd, TextWriter stderr)
    {
        await stderr.WriteLineAsync($"Unknown command '{cmd}'. Run 'repodrop --help' for usage.").ConfigureAwait(false);
        return 2;
    }

    public static void PrintHelp(TextWriter stdout)
    {
        stdout.WriteLine("""
            RepoDrop CLI - Local Cydia & Sileo APT Repository Tool

            Usage:
              repodrop [--repo <dir>] <command> [options]

            Commands:
              init [dir] [--origin <name>] [--label <name>] [--desc <text>] [--port <n>] [--set-default]
              add <file.deb|file.ipa|folder|drive-url...> [--disabled] [--replace] [--arch <arch>]
              add-drive <url> [--name <name>] [--id <bundleId>] [--ver <version>] [--arch <arch>] [--desc <text>] [--disabled] [--replace]
              remove <package|filename...>
              list [--enabled] [--disabled] [--json]
              enable <package|filename|all>
              disable <package|filename|all>
              inspect <file.deb|file.ipa> [--json]
              config show | set [--origin ...] [--label ...] [--desc ...] [--port <n>] [--bind <ip>] [--set-default]
              rebuild
              serve [--port <n>] [--bind <ip>] [--no-qr]
              gui
            """);
    }
}
