using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using NativeShellKit.Abstractions.DependencyInjection;
using NativeShellKit.Abstractions.Identity;
using NativeShellKit.Communication;
using NativeShellKit.Diagnostics;
using NativeShellKit.Hosting.Hosting;
using NativeShellKit.Notifications;
using NativeShellKit.Security;
using NativeShellKit.Updating;
using NativeShellKit.Windows;
using NativeShellKit.Windows.SingleInstance;
using NativeShellKit.Windows.Startup;
using NativeShellKit.WinUI;
using NativeShellKit.WinUI.Shell;
using RepoDrop.App.Services;
using RepoDrop.Core.Workspace;
using WinRT;

namespace RepoDrop.App;

public static partial class Program
{
    public static int Main(string[] args)
    {
        // Non-AOT CoreCLR defaults the entry thread to MTA before Main; fall back to a dedicated STA thread for WinUI 3.
        int hr = CoInitializeEx(0, 0x2);
        if (hr == unchecked((int)0x80010106))
        {
            int exitCode = 0;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo? captured = null;
            var sta = new Thread(() =>
            {
                try { exitCode = RunApp(args); }
                catch (Exception ex) { captured = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
            captured?.Throw();
            return exitCode;
        }

        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr);

        try
        {
            return RunApp(args);
        }
        finally
        {
            CoUninitialize();
        }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint flags);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    private static int RunApp(string[] args)
    {
        Microsoft.Windows.ApplicationModel.DynamicDependency.BootstrapCS.AutoInitialize.AccessWindowsAppSDK();

        string? repoArg = ParseArg(args, "--repo");
        string repoPath = RepoWorkspace.ResolveDefaultRepoPath(repoArg);

        var identity = new AppIdentity("RepoDrop", "Lopitan", "RepoDrop");
        identity.EnsureDirectoriesExist();

        var coordinator = new SingleInstanceCoordinator(
            identity,
            "Local\\RepoDrop.App.SingleInstance",
            "RepoDrop.App.Activation");

        try
        {
            if (!coordinator.TryAcquirePrimaryInstance())
            {
                string cmd = string.IsNullOrWhiteSpace(repoArg) ? "--activate" : "--repo:" + repoPath;
                coordinator.SignalExistingPrimaryInstanceAsync(cmd).GetAwaiter().GetResult();
                return 0;
            }

            var host = NativeShellHostBuilder.Create(identity, args)
                .AddWinUiShell()
                .AddUnifiedNotifications()
                .ConfigureServices(services =>
                {
                    services.AddWindowsServices(new Win32RegistryStartupBackend());
                    services.AddSingleton(coordinator);
                    services.AddCommunicationServices();
                    services.AddSecurityAndDiagnostics();
                    services.AddSingleton(new RepoServerController(repoPath));
                    services.AddSingleton(_ => new UpdateManager(new UpdateOptions
                    {
                        RepositoryOwner = "trungduc22",
                        RepositoryName = "RepoDrop",
                        CurrentVersion = "2.0.1",
                        Channel = UpdateChannel.Stable,
                        Architecture = "x64",
                        AutoCheckOnStartup = false,
                        AssetNamePattern = "RepoDrop-Setup-x64.exe",
                        InstallerKind = UpdateInstallerKind.InnoSetup
                    }));
                })
                .Build();

            try
            {
                ComWrappersSupport.InitializeComWrappers();
                NativeShellApplication.ConfigureXaml();
                Application.Start(callbackParams =>
                {
                    SynchronizationContext.SetSynchronizationContext(
                        new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                    _ = new App(host);
                });
                host.StopAsync().GetAwaiter().GetResult();
                return 0;
            }
            finally
            {
                host.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        finally
        {
            coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static string? ParseArg(string[] args, string name)
    {
        int i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
