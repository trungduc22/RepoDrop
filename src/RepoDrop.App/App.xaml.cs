using Microsoft.UI.Xaml;
using NativeShellKit.Abstractions.DependencyInjection;
using NativeShellKit.Abstractions.Lifecycle;
using NativeShellKit.Abstractions.Settings;
using NativeShellKit.DesignSystem.Pages;
using NativeShellKit.DesignSystem.Themes;
using NativeShellKit.Updating;

namespace RepoDrop.App;

public sealed partial class App : Application
{
    private readonly IAppHost host;
    private MainWindow? window;

    public App(IAppHost host)
    {
        this.host = host;
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        DesignSystemThemeResources.EnsureLoaded();
        await host.StartAsync();
        var settings = host.Services.GetRequiredService<ISettingsService>();
        var appearance = AppearancePreferences.GetStore(settings);
        var updates = UpdateStartupSettings.GetStore(settings);
        await appearance.LoadAsync();
        await updates.LoadAsync();
        window = new MainWindow(host, appearance, updates);
        window.Activate();
    }
}
