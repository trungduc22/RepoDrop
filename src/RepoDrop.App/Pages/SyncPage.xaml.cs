using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NativeShellKit.DesignSystem.Controls;
using RepoDrop.App.Services;
using RepoDrop.Core.Models;

namespace RepoDrop.App.Pages;

public sealed partial class SyncPage : Page
{
    private readonly RepoServerController controller;
    private readonly Window window;

    public SyncPage(RepoServerController controller, Window window)
    {
        this.controller = controller;
        this.window = window;
        InitializeComponent();

        AddEcosystemBtn.Content = BuildIconLabel("cloud_checkmark", "Bộ 4 repo hệ sinh thái");
        AddGitHubBtn.Content = BuildIconLabel("add", "GitHub");
        AddDriveBtn.Content = BuildIconLabel("cloud", "Google Drive API");
        SyncAllBtn.Content = BuildIconLabel("arrow_sync", "Đồng bộ tất cả");
        SyncAllBtn.Style = (Style)Application.Current.Resources["AccentButtonStyle"];

        Loaded += (_, _) =>
        {
            controller.StateChanged += OnControllerStateChanged;
            RefreshUi();
        };
        Unloaded += (_, _) => controller.StateChanged -= OnControllerStateChanged;
    }

    private void OnControllerStateChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(RefreshUi);
    }

    private void RefreshUi()
    {
        var sources = controller.GetSyncSources();
        SourceCountText.Text = $"{sources.Count} nguồn";
        SourcesPanel.Children.Clear();

        if (sources.Count == 0)
        {
            SourcesPanel.Children.Add(new Border
            {
                Style = (Style)Application.Current.Resources["SettingsRowBorderStyle"],
                Padding = new Thickness(20, 24, 20, 24),
                Child = new TextBlock
                {
                    Text = "Chưa có nguồn đồng bộ nào. Bấm 'Bộ 4 repo hệ sinh thái' để nạp nhanh BackThread, LiteChat, JetSlim, OmniPush hoặc thêm nguồn Google Drive API.",
                    Foreground = ResBrush("TextFillColorSecondaryBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                }
            });
            return;
        }

        foreach (var src in sources)
            SourcesPanel.Children.Add(BuildSourceRow(src));
    }

    private Border BuildSourceRow(SyncSourceConfig src)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        bool isGh = string.Equals(src.Kind, "github", StringComparison.OrdinalIgnoreCase);
        var iconHost = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Center,
            Background = ResBrush("NskAccentSubtleBrush"),
            Child = NskIcon.Create(isGh ? "globe" : "cloud")
        };

        string target = isGh
            ? (src.Repository ?? "")
            : (!string.IsNullOrWhiteSpace(src.DriveFolderId) ? $"Folder: {src.DriveFolderId}" : $"File: {src.DriveFileId}");
        string lastInfo = string.IsNullOrWhiteSpace(src.LastSyncSummary)
            ? "Chưa đồng bộ"
            : $"{src.LastSyncSummary} ({src.LastSyncedUtc?.ToLocalTime():HH:mm dd/MM})";

        var titleText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(src.Name) ? target : src.Name,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var metaText = new TextBlock
        {
            Text = $"{(isGh ? "GitHub" : "Google Drive")} · {target} · prefer={src.PreferKind} · {lastInfo}",
            Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
        };

        var infoCol = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        infoCol.Children.Add(titleText);
        infoCol.Children.Add(metaText);

        var syncOneBtn = new Button
        {
            Content = NskIcon.Create("arrow_sync"),
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8)
        };
        ToolTipService.SetToolTip(syncOneBtn, "Đồng bộ nguồn này");
        string sourceId = src.Id;
        syncOneBtn.Click += async (_, _) => await RunSyncAsync(sourceId);

        var deleteBtn = new Button
        {
            Content = NskIcon.Create("delete"),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(deleteBtn, "Xóa nguồn");
        deleteBtn.Click += (_, _) =>
        {
            controller.RemoveSyncSource(sourceId);
            ShowInfo(InfoBarSeverity.Informational, "Đã xóa nguồn", $"Đã gỡ nguồn {src.Name}.");
        };

        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        controls.Children.Add(syncOneBtn);
        controls.Children.Add(deleteBtn);

        Grid.SetColumn(iconHost, 0);
        Grid.SetColumn(infoCol, 1);
        Grid.SetColumn(controls, 2);
        grid.Children.Add(iconHost);
        grid.Children.Add(infoCol);
        grid.Children.Add(controls);

        return new Border
        {
            Style = (Style)Application.Current.Resources["SettingsRowBorderStyle"],
            Child = grid
        };
    }

    private void OnAddEcosystemClick(object sender, RoutedEventArgs e)
    {
        string[] repos =
        [
            "trungduc22/BackThread",
            "trungduc22/LiteChat",
            "trungduc22/JetSlim",
            "trungduc22/OmniPush"
        ];
        foreach (string repo in repos)
        {
            controller.AddOrUpdateSyncSource(new SyncSourceConfig
            {
                Kind = "github",
                Name = repo.Split('/')[1],
                Repository = repo,
                PreferKind = "deb",
                IncludeActionsArtifacts = false
            });
        }
        ShowInfo(InfoBarSeverity.Success, "Đã thêm 4 repo hệ sinh thái", "BackThread, LiteChat, JetSlim, OmniPush sẵn sàng đồng bộ.");
    }

    private async void OnAddGitHubClick(object sender, RoutedEventArgs e)
    {
        var repoBox = new TextBox { PlaceholderText = "trungduc22/BackThread" };
        var nameBox = new TextBox { PlaceholderText = "Tên hiển thị (tùy chọn)" };
        var tokenBox = new PasswordBox { PlaceholderText = "GitHub PAT (tùy chọn cho repo private / Actions)" };
        var patternBox = new TextBox { PlaceholderText = "Lọc tên tệp (tùy chọn, VD: *rootful*)" };
        var preferCombo = new ComboBox { SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        preferCombo.Items.Add("deb (ưu tiên .deb, tự đóng gói .ipa nếu thiếu)");
        preferCombo.Items.Add("ipa (ưu tiên .ipa)");
        preferCombo.Items.Add("all (cả .deb và .ipa)");
        var actionsCheck = new CheckBox { Content = "Tải thêm từ GitHub Actions Artifacts (cần Token)" };
        var preCheck = new CheckBox { Content = "Bao gồm bản Pre-release" };

        var stack = new StackPanel { Spacing = 10, MinWidth = 420 };
        stack.Children.Add(new TextBlock { Text = "Repository (owner/repo)" });
        stack.Children.Add(repoBox);
        stack.Children.Add(new TextBlock { Text = "Tên hiển thị" });
        stack.Children.Add(nameBox);
        stack.Children.Add(new TextBlock { Text = "GitHub Token (tùy chọn)" });
        stack.Children.Add(tokenBox);
        stack.Children.Add(new TextBlock { Text = "Chế độ chọn gói" });
        stack.Children.Add(preferCombo);
        stack.Children.Add(new TextBlock { Text = "Mẫu tên tệp" });
        stack.Children.Add(patternBox);
        stack.Children.Add(actionsCheck);
        stack.Children.Add(preCheck);

        var dialog = new ContentDialog
        {
            Title = "Thêm nguồn GitHub",
            Content = stack,
            PrimaryButtonText = "Lưu nguồn",
            CloseButtonText = "Hủy",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        string repo = repoBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(repo))
        {
            ShowInfo(InfoBarSeverity.Warning, "Thiếu thông tin", "Vui lòng nhập repository dạng owner/repo.");
            return;
        }

        string prefer = preferCombo.SelectedIndex switch { 1 => "ipa", 2 => "all", _ => "deb" };
        controller.AddOrUpdateSyncSource(new SyncSourceConfig
        {
            Kind = "github",
            Repository = repo,
            Name = string.IsNullOrWhiteSpace(nameBox.Text) ? repo : nameBox.Text.Trim(),
            GitHubToken = string.IsNullOrWhiteSpace(tokenBox.Password) ? null : tokenBox.Password.Trim(),
            PreferKind = prefer,
            AssetPattern = string.IsNullOrWhiteSpace(patternBox.Text) ? null : patternBox.Text.Trim(),
            IncludeActionsArtifacts = actionsCheck.IsChecked == true,
            IncludePrereleases = preCheck.IsChecked == true
        });
        ShowInfo(InfoBarSeverity.Success, "Đã thêm nguồn GitHub", repo);
    }

    private async void OnAddDriveClick(object sender, RoutedEventArgs e)
    {
        var nameBox = new TextBox { PlaceholderText = "Kho IPA cá nhân" };
        var folderBox = new TextBox { PlaceholderText = "Folder ID (VD: 1AbCdEf...)" };
        var fileBox = new TextBox { PlaceholderText = "Hoặc File ID riêng lẻ" };
        var apiKeyBox = new PasswordBox { PlaceholderText = "Google Drive API Key (AIza...)" };
        var oauthBox = new PasswordBox { PlaceholderText = "Hoặc OAuth Bearer Token (cho file riêng tư)" };
        var patternBox = new TextBox { PlaceholderText = "Lọc tên tệp (tùy chọn, VD: *.ipa)" };

        var stack = new StackPanel { Spacing = 10, MinWidth = 420 };
        stack.Children.Add(new TextBlock { Text = "Tên nguồn" });
        stack.Children.Add(nameBox);
        stack.Children.Add(new TextBlock { Text = "Google Drive Folder ID" });
        stack.Children.Add(folderBox);
        stack.Children.Add(new TextBlock { Text = "Hoặc Google Drive File ID" });
        stack.Children.Add(fileBox);
        stack.Children.Add(new TextBlock { Text = "Google Drive API Key" });
        stack.Children.Add(apiKeyBox);
        stack.Children.Add(new TextBlock { Text = "Hoặc OAuth Bearer Token" });
        stack.Children.Add(oauthBox);
        stack.Children.Add(new TextBlock { Text = "Mẫu tên tệp" });
        stack.Children.Add(patternBox);

        var dialog = new ContentDialog
        {
            Title = "Thêm nguồn Google Drive API",
            Content = stack,
            PrimaryButtonText = "Lưu nguồn",
            CloseButtonText = "Hủy",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        string folder = folderBox.Text.Trim();
        string file = fileBox.Text.Trim();
        string apiKey = apiKeyBox.Password.Trim();
        string oauth = oauthBox.Password.Trim();

        if ((string.IsNullOrWhiteSpace(folder) && string.IsNullOrWhiteSpace(file)) ||
            (string.IsNullOrWhiteSpace(apiKey) && string.IsNullOrWhiteSpace(oauth)))
        {
            ShowInfo(InfoBarSeverity.Warning, "Thiếu thông tin", "Cần nhập Folder ID (hoặc File ID) và API Key (hoặc OAuth Token).");
            return;
        }

        controller.AddOrUpdateSyncSource(new SyncSourceConfig
        {
            Kind = "gdrive",
            Name = string.IsNullOrWhiteSpace(nameBox.Text) ? "Google Drive" : nameBox.Text.Trim(),
            DriveFolderId = string.IsNullOrWhiteSpace(folder) ? null : folder,
            DriveFileId = string.IsNullOrWhiteSpace(file) ? null : file,
            DriveApiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey,
            DriveOAuthToken = string.IsNullOrWhiteSpace(oauth) ? null : oauth,
            PreferKind = "deb",
            AssetPattern = string.IsNullOrWhiteSpace(patternBox.Text) ? null : patternBox.Text.Trim()
        });
        ShowInfo(InfoBarSeverity.Success, "Đã thêm nguồn Google Drive", "Sẵn sàng đồng bộ.");
    }

    private async void OnSyncAllClick(object sender, RoutedEventArgs e)
        => await RunSyncAsync(null);

    private async Task RunSyncAsync(string? selector)
    {
        SyncAllBtn.IsEnabled = false;
        SyncProgressBar.Visibility = Visibility.Visible;
        try
        {
            var result = await controller.SyncAsync(selector);
            RenderResults(result);

            if (result.Errors.Count > 0)
            {
                ShowInfo(InfoBarSeverity.Warning, "Đồng bộ hoàn tất kèm lỗi",
                    $"+{result.AddedCount} thêm, ~{result.UpdatedCount} cập nhật, ={result.SkippedCount} giữ nguyên, {result.Errors.Count} lỗi.");
            }
            else
            {
                ShowInfo(InfoBarSeverity.Success, "Đồng bộ hoàn tất",
                    $"+{result.AddedCount} thêm, ~{result.UpdatedCount} cập nhật, ={result.SkippedCount} giữ nguyên.");
            }
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "Không thể đồng bộ", ex.Message);
        }
        finally
        {
            SyncProgressBar.Visibility = Visibility.Collapsed;
            SyncAllBtn.IsEnabled = true;
        }
    }

    private void RenderResults(SyncRunResult result)
    {
        ResultsPanel.Children.Clear();
        ResultsSection.Visibility = result.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in result.Items)
        {
            var tb = new TextBlock
            {
                Text = $"[{item.Action}] {item.SourceName} · {item.AssetName} — {item.Message}",
                Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
            };
            ResultsPanel.Children.Add(new Border
            {
                Style = (Style)Application.Current.Resources["SettingsRowBorderStyle"],
                Padding = new Thickness(12, 8, 12, 8),
                Child = tb
            });
        }
    }

    private void ShowInfo(InfoBarSeverity severity, string title, string message)
    {
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Title = title;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
    }

    private static StackPanel BuildIconLabel(string iconName, string text)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var icon = NskIcon.Create(iconName);
        icon.VerticalAlignment = VerticalAlignment.Center;
        panel.Children.Add(icon);
        panel.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        return panel;
    }

    private static Brush? ResBrush(string key)
        => Application.Current.Resources.TryGetValue(key, out object? val) ? val as Brush : null;
}
