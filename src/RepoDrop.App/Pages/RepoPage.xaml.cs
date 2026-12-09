using System.Diagnostics;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using NativeShellKit.DesignSystem.Controls;
using RepoDrop.App.Services;
using RepoDrop.Core.Apt;
using RepoDrop.Core.Models;
using RepoDrop.Core.Network;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinRT.Interop;

namespace RepoDrop.App.Pages;

public sealed partial class RepoPage : Page
{
    private readonly RepoServerController controller;
    private readonly Window window;
    private bool suppressToggleEvents;

    private readonly TextBlock heroTitle = new() { FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock heroUrlText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Border heroStatusPill = new()
    {
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(10, 4, 10, 4),
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock heroStatusText = new() { FontSize = 12, FontWeight = FontWeights.SemiBold };
    private readonly Button copyUrlBtn = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button qrBtn = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button syncQuickBtn = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button serverToggleBtn = new() { VerticalAlignment = VerticalAlignment.Center };

    public RepoPage(RepoServerController controller, Window window, SpotlightEffects effects)
    {
        this.controller = controller;
        this.window = window;
        InitializeComponent();

        OpenFolderBtn.Content = BuildIconLabel("folder", "Mở thư mục");
        AddDriveIpaBtn.Content = BuildIconLabel("link", "IPA từ Drive");
        BrowseDebBtn.Content = BuildIconLabel("add", "Chọn .deb / .ipa");
        DropIconHost.Background = ResBrush("NskAccentSubtleBrush");
        DropIconHost.Child = NskIcon.Create("arrow_download", filled: true);

        BuildHeroBanner(effects);

        Loaded += (_, _) =>
        {
            controller.StateChanged += OnControllerStateChanged;
            RefreshUi();
        };
        Unloaded += (_, _) => controller.StateChanged -= OnControllerStateChanged;
    }

    private void BuildHeroBanner(SpotlightEffects effects)
    {
        heroStatusPill.Child = heroStatusText;

        var iconHost = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(10),
            Background = ResBrush("NskAccentSubtleBrush"),
            Child = NskIcon.Create("globe", filled: true)
        };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        titleRow.Children.Add(heroTitle);
        titleRow.Children.Add(heroStatusPill);

        var textCol = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        textCol.Children.Add(titleRow);
        textCol.Children.Add(heroUrlText);

        copyUrlBtn.Content = BuildIconLabel("copy", "Sao chép");
        copyUrlBtn.Click += OnCopyUrlClick;

        qrBtn.Content = BuildIconLabel("qr_code", "Mã QR");
        qrBtn.Click += OnShowQrClick;

        syncQuickBtn.Content = BuildIconLabel("arrow_sync", "Đồng bộ");
        syncQuickBtn.Click += OnQuickSyncClick;

        serverToggleBtn.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        serverToggleBtn.Click += OnToggleServerClick;

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(copyUrlBtn);
        actions.Children.Add(qrBtn);
        actions.Children.Add(syncQuickBtn);
        actions.Children.Add(serverToggleBtn);

        var heroGrid = new Grid { ColumnSpacing = 16, RowSpacing = 12 };
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(iconHost, 0);
        Grid.SetColumn(textCol, 1);
        Grid.SetColumn(actions, 2);
        heroGrid.Children.Add(iconHost);
        heroGrid.Children.Add(textCol);
        heroGrid.Children.Add(actions);

        var spotlight = new SpotlightBanner { Body = heroGrid };
        spotlight.Attach(window, effects);
        ServerBannerHost.Content = spotlight;
    }

    private void OnControllerStateChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(RefreshUi);
    }

    private void RefreshUi()
    {
        var manifest = controller.LoadManifest();
        bool running = controller.IsRunning;

        heroTitle.Text = manifest.Config.Label;
        heroUrlText.Text = running
            ? $"Địa chỉ kho: {controller.ActiveLanUrl}"
            : $"Sẵn sàng phát tại {controller.ActiveLanUrl}";
        heroUrlText.Foreground = ResBrush("TextFillColorSecondaryBrush");

        heroStatusText.Text = running ? "Đang chạy" : "Đã dừng";
        heroStatusPill.Background = ResBrush(running ? "NskAccentSubtleBrush" : "ControlFillColorSecondaryBrush");
        heroStatusText.Foreground = ResBrush(running ? "NskAccentBrush" : "TextFillColorSecondaryBrush");
        serverToggleBtn.Content = running ? "Tắt máy chủ" : "Bật máy chủ";

        RebuildPackageList(manifest);
    }

    private void RebuildPackageList(RepoManifest manifest)
    {
        suppressToggleEvents = true;
        try
        {
            PackageListPanel.Children.Clear();
            var items = manifest.Packages
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.Version, StringComparer.OrdinalIgnoreCase)
                .ToList();

            int enabledCount = items.Count(p => p.Enabled);
            PackageCountText.Text = items.Count == 0
                ? "0 ứng dụng"
                : $"{enabledCount}/{items.Count} đang cho phép tải";

            if (items.Count == 0)
            {
                PackageListPanel.Children.Add(new Border
                {
                    Style = (Style)Application.Current.Resources["SettingsRowBorderStyle"],
                    Padding = new Thickness(20, 24, 20, 24),
                    Child = new TextBlock
                    {
                        Text = "Chưa có ứng dụng nào trong kho. Kéo thả tệp .deb vào khung phía trên để thêm.",
                        Foreground = ResBrush("TextFillColorSecondaryBrush"),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        TextAlignment = TextAlignment.Center,
                        TextWrapping = TextWrapping.Wrap
                    }
                });
                return;
            }

            foreach (var entry in items)
                PackageListPanel.Children.Add(BuildPackageRow(entry));
        }
        finally
        {
            suppressToggleEvents = false;
        }
    }

    private Border BuildPackageRow(RepoPackageEntry entry)
    {
        var rowGrid = new Grid { ColumnSpacing = 12 };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconHost = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = entry.Enabled ? 1.0 : 0.55,
            Background = ResBrush(entry.Enabled ? "NskAccentSubtleBrush" : "ControlFillColorSecondaryBrush"),
            Child = NskIcon.Create("archive")
        };

        string archLabel = entry.Architecture switch
        {
            "iphoneos-arm" => "Rootful",
            "iphoneos-arm64" => "Rootless",
            _ => entry.Architecture
        };

        var titleText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(entry.Name) ? entry.Package : entry.Name,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            TextTrimming = TextTrimming.CharacterEllipsis,
            Opacity = entry.Enabled ? 1.0 : 0.65
        };

        string kindLabel = entry.SourceKind switch
        {
            "hot-ipa" => " · Drive Cài nóng",
            "ipa" => " · IPA",
            _ => ""
        };
        var metaText = new TextBlock
        {
            Text = $"v{entry.Version}  ·  {archLabel}  ·  {AptMetadataBuilder.FormatSize(entry.Size)}{kindLabel}",
            Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
        };

        var infoCol = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        infoCol.Children.Add(titleText);
        infoCol.Children.Add(metaText);

        var deleteBtn = new Button
        {
            Content = NskIcon.Create("delete"),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(deleteBtn, "Xóa khỏi kho");
        string fileToRemove = entry.FileName;
        deleteBtn.Click += (_, _) =>
        {
            controller.RemovePackage(fileToRemove);
            ShowInfo(InfoBarSeverity.Informational, "Đã xóa ứng dụng", $"Đã gỡ {entry.Name} khỏi kho.");
        };

        var toggle = new ToggleSwitch
        {
            IsOn = entry.Enabled,
            OnContent = "Cho tải",
            OffContent = "Tạm tắt",
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        string fileToToggle = entry.FileName;
        toggle.Toggled += (_, _) =>
        {
            if (suppressToggleEvents)
                return;
            controller.SetPackageEnabled(fileToToggle, toggle.IsOn);
        };

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        controls.Children.Add(deleteBtn);
        controls.Children.Add(toggle);

        Grid.SetColumn(iconHost, 0);
        Grid.SetColumn(infoCol, 1);
        Grid.SetColumn(controls, 2);
        rowGrid.Children.Add(iconHost);
        rowGrid.Children.Add(infoCol);
        rowGrid.Children.Add(controls);

        return new Border
        {
            Style = (Style)Application.Current.Resources["SettingsRowBorderStyle"],
            Child = rowGrid
        };
    }

    private async void OnQuickSyncClick(object sender, RoutedEventArgs e)
    {
        syncQuickBtn.IsEnabled = false;
        try
        {
            var sources = controller.GetSyncSources();
            if (sources.Count == 0)
            {
                ShowInfo(InfoBarSeverity.Informational, "Chưa có nguồn đồng bộ", "Mở mục 'Đồng bộ' bên trái để thêm repo GitHub hoặc Google Drive API.");
                return;
            }

            var res = await controller.SyncAsync();
            if (res.Errors.Count > 0)
                ShowInfo(InfoBarSeverity.Warning, "Đồng bộ hoàn tất kèm cảnh báo", $"+{res.AddedCount} thêm, ~{res.UpdatedCount} cập nhật, {res.Errors.Count} lỗi ({res.Errors[0]}).");
            else
                ShowInfo(InfoBarSeverity.Success, "Đã đồng bộ nguồn", $"Đã quét {res.SourcesProcessed} nguồn: +{res.AddedCount} thêm, ~{res.UpdatedCount} cập nhật, ={res.SkippedCount} giữ nguyên.");
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "Lỗi đồng bộ", ex.Message);
        }
        finally
        {
            syncQuickBtn.IsEnabled = true;
        }
    }

    private async void OnToggleServerClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await controller.ToggleServerAsync();
            if (controller.IsRunning)
                ShowInfo(InfoBarSeverity.Success, "Máy chủ đang chạy", $"Thêm địa chỉ {controller.ActiveLanUrl} vào Cydia hoặc Sileo.");
            else
                StatusInfoBar.IsOpen = false;
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "Không thể bật máy chủ", ex.Message);
        }
    }

    private void OnCopyUrlClick(object sender, RoutedEventArgs e)
    {
        var pkg = new DataPackage();
        pkg.SetText(controller.ActiveLanUrl);
        Clipboard.SetContent(pkg);
        ShowInfo(InfoBarSeverity.Success, "Đã sao chép địa chỉ kho", controller.ActiveLanUrl);
    }

    private async void OnShowQrClick(object sender, RoutedEventArgs e)
    {
        byte[] bmp = QrRenderer.RenderBmpBytes(controller.ActiveLanUrl, scale: 8, border: 2);
        var bitmap = new BitmapImage();
        using (var ras = new InMemoryRandomAccessStream())
        {
            using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bmp);
                await writer.StoreAsync();
            }
            ras.Seek(0);
            await bitmap.SetSourceAsync(ras);
        }

        var qrImage = new Image
        {
            Source = bitmap,
            Width = 220,
            Height = 220,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var qrFrame = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            Background = new SolidColorBrush(Microsoft.UI.Colors.White),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = qrImage
        };

        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(qrFrame);
        content.Children.Add(new TextBlock
        {
            Text = controller.ActiveLanUrl,
            TextAlignment = TextAlignment.Center,
            IsTextSelectionEnabled = true,
            FontWeight = FontWeights.SemiBold
        });
        content.Children.Add(new TextBlock
        {
            Text = "Quét mã trên iPhone để mở trang kho hoặc nhập đúng địa chỉ http:// trên vào Cydia / Sileo.",
            Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"],
            TextAlignment = TextAlignment.Center
        });

        var dialog = new ContentDialog
        {
            Title = "Thêm nguồn trên iPhone",
            Content = content,
            CloseButtonText = "Đóng",
            XamlRoot = XamlRoot
        };
        await dialog.ShowAsync();
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(controller.RepoPath);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{controller.RepoPath}\"") { UseShellExecute = true });
    }

    private async void OnAddDriveIpaClick(object sender, RoutedEventArgs e)
    {
        var urlBox = new TextBox
        {
            Header = "Link Google Drive hoặc URL tệp .ipa",
            PlaceholderText = "https://drive.google.com/file/d/.../view",
            TextWrapping = TextWrapping.Wrap
        };
        var nameBox = new TextBox
        {
            Header = "Tên hiển thị (để trống để tự nhận)",
            PlaceholderText = "Ví dụ: Filza IPA hoặc BackThread"
        };
        var versionBox = new TextBox
        {
            Header = "Phiên bản",
            Text = "1.0"
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 400 };
        panel.Children.Add(urlBox);
        panel.Children.Add(nameBox);
        panel.Children.Add(versionBox);
        panel.Children.Add(new TextBlock
        {
            Text = "iPhone sẽ tự tải & cài .ipa qua máy chủ cục bộ RepoDrop khi bạn nhấn Cài đặt trong Cydia / Sileo (cần bật quyền chia sẻ công khai trên Drive).",
            Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
        });

        var dialog = new ContentDialog
        {
            Title = "Thêm IPA cài nóng từ Google Drive",
            Content = panel,
            PrimaryButtonText = "Thêm vào kho",
            CloseButtonText = "Hủy",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        string url = urlBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            ShowInfo(InfoBarSeverity.Warning, "Thiếu đường dẫn", "Vui lòng nhập link Google Drive hoặc URL .ipa.");
            return;
        }

        try
        {
            var res = await controller.AddHotIpaAsync(
                remoteUrl: url,
                name: string.IsNullOrWhiteSpace(nameBox.Text) ? null : nameBox.Text.Trim(),
                version: string.IsNullOrWhiteSpace(versionBox.Text) ? "1.0" : versionBox.Text.Trim());
            ShowInfo(InfoBarSeverity.Success, "Đã thêm IPA cài nóng", $"{res.Entry.Name} (v{res.Entry.Version}) sẵn sàng tải trên iPhone.");
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "Không thể thêm liên kết Drive", ex.Message);
        }
    }

    private async void OnBrowseDebClick(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".deb");
        picker.FileTypeFilter.Add(".ipa");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));

        var files = await picker.PickMultipleFilesAsync();
        if (files is null || files.Count == 0)
            return;

        ImportPaths(files.Select(f => f.Path));
    }

    private void OnRootDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Thêm vào kho RepoDrop";
            e.DragUIOverride.IsCaptionVisible = true;
            DropZoneBorder.BorderBrush = ResBrush("NskAccentBrush");
            DropZoneBorder.Background = ResBrush("NskAccentSubtleBrush");
        }
        else
        {
            e.AcceptedOperation = DataPackageOperation.None;
        }
        e.Handled = true;
    }

    private void OnRootDragLeave(object sender, DragEventArgs e)
    {
        ResetDropHighlight();
    }

    private async void OnRootDrop(object sender, DragEventArgs e)
    {
        ResetDropHighlight();
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        var items = await e.DataView.GetStorageItemsAsync();
        ImportPaths(items.Select(i => i.Path));
        e.Handled = true;
    }

    private void ImportPaths(IEnumerable<string> paths)
    {
        try
        {
            var added = controller.AddPaths(paths);
            if (added.Count == 0)
            {
                ShowInfo(InfoBarSeverity.Warning, "Không tìm thấy tệp .deb hoặc .ipa", "Hãy chọn hoặc kéo thả tệp có đuôi .deb hoặc .ipa hợp lệ.");
                return;
            }

            string summary = added.Count == 1
                ? $"Đã thêm {added[0].Entry.Name} (v{added[0].Entry.Version})."
                : $"Đã thêm {added.Count} ứng dụng vào kho.";
            ShowInfo(InfoBarSeverity.Success, "Đã cập nhật kho", summary);
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "Tệp .deb không hợp lệ", ex.Message);
        }
    }

    private void ResetDropHighlight()
    {
        DropZoneBorder.BorderBrush = ResBrush("NskStrokeCardBrush");
        DropZoneBorder.Background = ResBrush("NskSurfaceCardBrush");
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
