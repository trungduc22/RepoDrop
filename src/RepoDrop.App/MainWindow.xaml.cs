using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using NativeShellKit.Abstractions.DependencyInjection;
using NativeShellKit.Abstractions.Identity;
using NativeShellKit.Abstractions.Lifecycle;
using NativeShellKit.Abstractions.Navigation;
using NativeShellKit.Abstractions.Notifications;
using NativeShellKit.Abstractions.Settings;
using NativeShellKit.DesignSystem.Controls;
using NativeShellKit.DesignSystem.Pages;
using NativeShellKit.Diagnostics.Logging;
using NativeShellKit.Updating;
using NativeShellKit.Windows.SingleInstance;
using NativeShellKit.WinUI.Shell;
using NativeShellKit.WinUI.Theming;
using RepoDrop.App.Pages;
using RepoDrop.App.Services;
using Windows.Storage.Pickers;
using WinRT.Interop;
using SdkText = NativeShellKit.Localization.LocalizationService;

namespace RepoDrop.App;

public sealed partial class MainWindow : Window
{
    private readonly INavigationService navigation;
    private readonly IThemeService theme;
    private readonly INotificationService notifications;
    private readonly IShellWindowService windowService;
    private readonly SingleInstanceCoordinator coordinator;
    private readonly UpdateManager updater;
    private readonly ISettingsStore<AppearancePreferences> appearance;
    private readonly ISettingsStore<UpdateStartupSettings> updateSettings;
    private readonly RepoServerController controller;
    private readonly SdkText sdkText;
    private readonly SpotlightEffects effects = new();
    private readonly RedactingFileLogger logger;
    private readonly IDisposable shellAttachment;

    public MainWindow(
        IAppHost host,
        ISettingsStore<AppearancePreferences> appearance,
        ISettingsStore<UpdateStartupSettings> updateSettings)
    {
        InitializeComponent();

        navigation = host.Services.GetRequiredService<INavigationService>();
        theme = host.Services.GetRequiredService<IThemeService>();
        notifications = host.Services.GetRequiredService<INotificationService>();
        windowService = host.Services.GetRequiredService<IShellWindowService>();
        coordinator = host.Services.GetRequiredService<SingleInstanceCoordinator>();
        updater = host.Services.GetRequiredService<UpdateManager>();
        controller = host.Services.GetRequiredService<RepoServerController>();
        this.appearance = appearance;
        this.updateSettings = updateSettings;

        sdkText = new SdkText(SdkText.Vietnamese);
        logger = new RedactingFileLogger(host.Services.GetRequiredService<AppIdentity>());
        effects.Enabled = appearance.Current.VisualEffects;
        ShellFrame.NavigationAnimationsEnabled = effects.Enabled;
        effects.Changed += (_, _) => ShellFrame.NavigationAnimationsEnabled = effects.Enabled;

        RegisterRoutes();

        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "repodrop.ico");
        if (File.Exists(iconPath))
        {
            try { ShellFrame.AppIconSource = new BitmapImage(new Uri(iconPath)); } catch { }
        }

        shellAttachment = ShellFrame.AttachServices(
            navigation,
            theme,
            notifications,
            windowService,
            window: this,
            appTitle: "RepoDrop");

        if (theme is WinUiThemeService wts)
        {
            wts.ApplyTheme(appearance.Current.Theme, AccentSourceMode.System, null, ShellBackdropKind.MicaAlt);
            wts.TryApplyBackdrop(this, ShellBackdropKind.MicaAlt);
        }
        else
        {
            theme.ApplyTheme(appearance.Current.Theme);
        }

        if (windowService is ShellWindowService sws)
        {
            if (File.Exists(iconPath))
                sws.TrySetWindowIcon(iconPath);

            sws.SetSizeConstraints(
                new WindowSizeConstraints(
                    MinWidthDip: 760,
                    MinHeightDip: 540,
                    RecommendedWidthDip: 980,
                    RecommendedHeightDip: 700),
                resizeToRecommended: true);
        }

        coordinator.ActivationCommandReceived += OnActivationCommand;
        Closed += async (_, _) =>
        {
            coordinator.ActivationCommandReceived -= OnActivationCommand;
            shellAttachment.Dispose();
            if (windowService is IDisposable disposableWindowService)
                disposableWindowService.Dispose();
            await controller.DisposeAsync();
        };

        navigation.Navigate("repo");
    }

    private void RegisterRoutes()
    {
        Add("repo", "Kho gói", "apps", () => new RepoPage(controller, this, effects), 0);
        Add("sync", "Đồng bộ", "arrow_sync", () => new SyncPage(controller, this), 1);
        Add("settings", sdkText["Settings"], "settings", CreateSettings, 9, footer: true);
        Add("diagnostics", sdkText["Diagnostics"], "stethoscope", () => new DiagnosticsPage(sdkText, logger), 10, hidden: true);
        Add("about", sdkText["About"], "info", CreateAbout, 11, hidden: true);

        void Add(string id, string label, string icon, Func<object> factory, int order, bool footer = false, bool hidden = false) =>
            navigation.RegisterRoute(new NavigationRouteDescriptor(id, label, "", factory, Order: order,
                IsFooterItem: footer, CachePolicy: NavigationCachePolicy.Transient)
            { FluentIcon = icon, ShowInNavigation = !hidden });
    }

    private StandardSettingsPage CreateSettings()
    {
        var page = new StandardSettingsPage(
            sdkText,
            appearance,
            updateSettings,
            theme,
            effects,
            () => navigation.Navigate("diagnostics"),
            () => navigation.Navigate("about"),
            updater,
            AppSettingsCapabilities.None);

        if (page.Content is ScrollViewer { Content: StackPanel body })
        {
            body.Padding = new Thickness(16, 0, 16, 16);
            foreach (var card in body.Children.OfType<UpdateSettingsCard>().ToList())
                card.Visibility = Visibility.Collapsed;

            var manifest = controller.LoadManifest();

            var repoHeader = new TextBlock
            {
                Text = "Kho Cydia & Sileo",
                Style = (Style)Application.Current.Resources["SettingsSectionHeaderStyle"]
            };

            var folderRow = new SettingsRow
            {
                Header = "Thư mục kho cục bộ",
                Description = controller.RepoPath,
                Icon = NskIcon.Create("folder")
            };
            var pickFolderBtn = new Button { Content = "Đổi thư mục" };
            pickFolderBtn.Click += async (_, _) =>
            {
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
                var folder = await picker.PickSingleFolderAsync();
                if (folder is not null)
                {
                    await controller.SwitchRepositoryAsync(folder.Path);
                    folderRow.Description = controller.RepoPath;
                }
            };
            folderRow.ActionContent = pickFolderBtn;

            var labelBox = new TextBox { Text = manifest.Config.Label, Width = 200 };
            var portBox = new NumberBox
            {
                Value = manifest.Config.Port,
                Minimum = 1024,
                Maximum = 65535,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                Width = 120
            };
            var saveBtn = new Button { Content = "Lưu" };
            saveBtn.Click += async (_, _) =>
            {
                int newPort = double.IsNaN(portBox.Value) ? manifest.Config.Port : (int)portBox.Value;
                await controller.UpdateRepoConfigAsync(labelBox.Text, newPort);
            };

            var labelRow = new SettingsRow
            {
                Header = "Tên kho hiển thị",
                Description = "Hiển thị trong Cydia và Sileo khi thêm nguồn.",
                Icon = NskIcon.Create("info"),
                ActionContent = labelBox
            };

            var portPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            portPanel.Children.Add(portBox);
            portPanel.Children.Add(saveBtn);
            var portRow = new SettingsRow
            {
                Header = "Cổng máy chủ HTTP",
                Description = "Khuyên dùng cổng cố định (mặc định 8088) để Cydia không phải thêm lại nguồn.",
                Icon = NskIcon.Create("plug_connected"),
                ActionContent = portPanel
            };

            // Insert right after the Settings page title (index 1) so "Cài đặt" remains cleanly at the top.
            int insertAt = body.Children.Count > 0 ? 1 : 0;
            body.Children.Insert(insertAt++, repoHeader);
            body.Children.Insert(insertAt++, folderRow);
            body.Children.Insert(insertAt++, labelRow);
            body.Children.Insert(insertAt, portRow);
        }

        return page;
    }

    private AboutPage CreateAbout()
    {
        var asm = typeof(MainWindow).Assembly;
        return new AboutPage(
            sdkText,
            new("RepoDrop",
                "2.0.1",
                typeof(NskIcon).Assembly.GetName().Version?.ToString(3) ?? "1.1.4",
                asm.GetName().Version?.ToString() ?? "2.0.1",
                "local",
                "Stable",
                "MIT",
                new Uri("https://github.com/trungduc22/RepoDrop")));
    }

    private async void OnActivationCommand(string command)
    {
        if (command.StartsWith("--repo:", StringComparison.OrdinalIgnoreCase))
        {
            string path = command["--repo:".Length..].Trim();
            if (!string.IsNullOrWhiteSpace(path))
                await controller.SwitchRepositoryAsync(path);
        }

        DispatcherQueue.TryEnqueue(Activate);
    }
}
