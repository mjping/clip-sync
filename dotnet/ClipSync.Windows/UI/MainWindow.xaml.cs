using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Wire;
using ClipSync.Windows.Network;
using ClipSync.Windows.Storage;
using QRCoder;
using MediaColor = System.Windows.Media.Color;

namespace ClipSync.Windows.UI;

public partial class MainWindow : Window
{
    private const int MaxHistoryItems = 50;
    private const int MaxFileItems = 50;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpRound = 2;

    private readonly ObservableCollection<SyncHistoryItem> _history = [];
    private readonly ObservableCollection<FileTransferItem> _files = [];
    private AppSettings _settings;
    private string _currentGroupId = string.Empty;
    private string _currentPairingUri = string.Empty;
    private bool _allowClose;

    public event Action? ReconnectClicked;
    public event Action? TogglePauseClicked;
    public event Action<AppSettings>? SettingsSaved;
    public event Action<SyncHistoryItem>? HistoryRecopyRequested;
    public event Action<IReadOnlyList<string>>? FilesSendRequested;

    public MainWindow(AppSettings initialSettings)
    {
        InitializeComponent();
        Icon = CreateAppWindowIcon();
        _settings = initialSettings;

        _history.CollectionChanged += (_, _) => UpdateHistoryEmptyState();
        _files.CollectionChanged += (_, _) => UpdateFilesEmptyState();
        HistoryList.ItemsSource = _history;
        FileList.ItemsSource = _files;

        AddHandler(ContextMenuOpeningEvent, new ContextMenuEventHandler(OnAnyContextMenuOpening), true);
        LoadSettingsIntoForm(initialSettings);
        UpdateHistoryEmptyState();
        UpdateFilesEmptyState();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyWindows11ChromePolish();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        RootGrid.Margin = WindowState == WindowState.Maximized
            ? new Thickness(7)
            : new Thickness(0);
    }

    public void AllowRealClose() => _allowClose = true;

    public void UpdateStatus(SyncStatusSnapshot snapshot, bool syncEnabled)
    {
        Dispatcher.Invoke(() =>
        {
            StatusTitleText.Text = snapshot.SummaryText;
            StatusDetailText.Text = string.IsNullOrWhiteSpace(snapshot.DetailText)
                ? "等待设备连接或剪贴板变化"
                : snapshot.DetailText;

            PauseButtonLabel.Text = syncEnabled ? "暂停" : "恢复";
            PauseButtonIcon.Text = syncEnabled ? "\uE769" : "\uE768";

            var (dotColor, haloColor) = snapshot.Level switch
            {
                TrayStatusLevel.LanDirect => (MediaColor.FromRgb(0, 179, 134), MediaColor.FromRgb(204, 243, 232)),
                TrayStatusLevel.RelayOnline => (MediaColor.FromRgb(37, 99, 235), MediaColor.FromRgb(219, 234, 254)),
                TrayStatusLevel.Connecting => (MediaColor.FromRgb(245, 158, 11), MediaColor.FromRgb(254, 243, 199)),
                TrayStatusLevel.Error => (MediaColor.FromRgb(239, 68, 68), MediaColor.FromRgb(254, 226, 226)),
                TrayStatusLevel.Paused => (MediaColor.FromRgb(148, 163, 184), MediaColor.FromRgb(226, 232, 240)),
                _ => (MediaColor.FromRgb(100, 116, 139), MediaColor.FromRgb(226, 232, 240))
            };
            StatusDot.Fill = new SolidColorBrush(dotColor);
            StatusHalo.Fill = new SolidColorBrush(haloColor);

            _currentGroupId = snapshot.GroupId;
            GroupIdText.Text = string.IsNullOrWhiteSpace(snapshot.GroupId) ? "-" : snapshot.GroupId;
            LanEndpointText.Text = snapshot.LanEndpoint ?? "未检测到局域网 IP";
            RefreshQrCode(snapshot.LanEndpoint);
        });
    }

    public void AddHistoryItem(SyncHistoryItem item)
    {
        Dispatcher.Invoke(() =>
        {
            _history.Insert(0, item);
            while (_history.Count > MaxHistoryItems)
                _history.RemoveAt(_history.Count - 1);
        });
    }

    public void AddFileTransferItem(FileTransferItem item)
    {
        Dispatcher.Invoke(() =>
        {
            _files.Insert(0, item);
            while (_files.Count > MaxFileItems)
                _files.RemoveAt(_files.Count - 1);
        });
    }

    public void ShowNotice(string text)
    {
        Dispatcher.Invoke(() => FooterNoticeText.Text = $"{DateTime.Now:HH:mm:ss} · {text}");
    }

    public void LoadSettingsIntoForm(AppSettings settings)
    {
        _settings = settings;
        Dispatcher.Invoke(() =>
        {
            DeviceNameBox.Text = settings.DeviceName;
            SyncKeyBox.Text = settings.SyncKey;
            RelayUrlBox.Text = settings.RelayUrl;
            RelayTokenBox.Text = settings.RelayToken;
            LanWsPortBox.Text = settings.LanWsPort.ToString();
            LanUdpPortBox.Text = settings.LanUdpPort.ToString();
            FileDownloadDirBox.Text = settings.FileDownloadDir;
            AutoStartCheck.IsChecked = settings.AutoStart;

            PairingDeviceNameText.Text = settings.DeviceName;
            PairingRelaySummaryText.Text = string.IsNullOrWhiteSpace(settings.RelayUrl)
                ? "未配置（仅局域网直连）"
                : settings.RelayUrl;
            FileDirHintText.Text = $"接收文件自动保存至 {settings.FileDownloadDir}（最多显示 50 条记录）";

            RefreshQrCode(LanUdpDiscovery.GetPrimaryLanIp() is { } ip ? $"{ip}:{settings.LanWsPort}" : null);
        });
    }

    private void UpdateHistoryEmptyState()
    {
        var hasItems = _history.Count > 0;
        HistoryCountText.Text = _history.Count.ToString();
        HistoryList.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        EmptyHistoryState.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateFilesEmptyState()
    {
        var hasItems = _files.Count > 0;
        FileCountText.Text = _files.Count.ToString();
        FileList.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        EmptyFilesState.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnSidebarNavChanged(object sender, RoutedEventArgs e)
    {
        if (ClipboardView is null || FilesView is null || PairingView is null || SettingsView is null)
            return;

        ClipboardView.Visibility = NavClipboard.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        FilesView.Visibility = NavFiles.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PairingView.Visibility = NavPairing.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        (PageTitleText.Text, PageSubtitleText.Text) = NavClipboard.IsChecked == true
            ? ("剪贴板同步", "纯文本与图片静默双向加密同步")
            : NavFiles.IsChecked == true
                ? ("文件传输", "支持拖拽或多选发送，单文件上限 50 MB")
                : NavPairing.IsChecked == true
                    ? ("设备配对", "扫码快速建立端到端加密信任组")
                    : ("系统设置", "常规、接收路径、安全密钥与中转配置");
    }

    private void OnGoToSettingsClick(object sender, RoutedEventArgs e)
    {
        NavSettings.IsChecked = true;
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnHideToTrayClick(object sender, RoutedEventArgs e) => Hide();

    private void OnSelectFilesToSendClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要发送到手机的文件（单文件 ≤ 50 MB）",
            Multiselect = true,
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
        {
            DispatchFilesToSend(dlg.FileNames);
        }
    }

    private void OnWindowDragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = System.Windows.DragDropEffects.None;
            e.Handled = true;
        }
    }

    private void OnWindowDrop(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is not string[] dropped || dropped.Length == 0) return;

        NavFiles.IsChecked = true;
        DispatchFilesToSend(dropped);
        e.Handled = true;
    }

    private void OnFileDropDragEnter(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        FileDropBg.Background = new SolidColorBrush(MediaColor.FromRgb(230, 248, 243));
        FileDropDash.Stroke = new SolidColorBrush(MediaColor.FromRgb(0, 179, 134));
    }

    private void OnFileDropDragLeave(object sender, System.Windows.DragEventArgs e)
    {
        ResetFileDropVisual();
    }

    private void OnFileDropZoneDrop(object sender, System.Windows.DragEventArgs e)
    {
        ResetFileDropVisual();
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] dropped && dropped.Length > 0)
        {
            DispatchFilesToSend(dropped);
        }
        e.Handled = true;
    }

    private void ResetFileDropVisual()
    {
        FileDropBg.Background = new SolidColorBrush(MediaColor.FromRgb(255, 255, 255));
        FileDropDash.Stroke = new SolidColorBrush(MediaColor.FromRgb(203, 213, 225));
    }

    private void DispatchFilesToSend(string[] rawPaths)
    {
        var filesOnly = rawPaths.Where(File.Exists).ToList();
        if (filesOnly.Count == 0)
        {
            ShowNotice("暂不支持直接发送文件夹，请选择具体文件");
            return;
        }

        ShowNotice(filesOnly.Count == 1
            ? $"正在加密发送 {Path.GetFileName(filesOnly[0])}..."
            : $"正在加密发送 {filesOnly.Count} 个文件...");
        FilesSendRequested?.Invoke(filesOnly);
    }

    private void OnClearFilesClick(object sender, RoutedEventArgs e)
    {
        _files.Clear();
        ShowNotice("已清空文件传输记录（本地已保存文件不受影响）");
    }

    private void OnOpenFileClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FileTransferItem item }) return;
        if (string.IsNullOrWhiteSpace(item.LocalFilePath) || !File.Exists(item.LocalFilePath))
        {
            ShowNotice("文件不存在或已被移动");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(item.LocalFilePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowNotice($"无法打开文件: {ex.Message}");
        }
    }

    private void OnRevealFileClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FileTransferItem item }) return;
        if (string.IsNullOrWhiteSpace(item.LocalFilePath) || !File.Exists(item.LocalFilePath))
        {
            ShowNotice("文件不存在或已被移动");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.LocalFilePath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowNotice($"无法定位文件: {ex.Message}");
        }
    }

    private void OnOpenDownloadDirClick(object sender, RoutedEventArgs e)
    {
        var dir = string.IsNullOrWhiteSpace(FileDownloadDirBox.Text)
            ? _settings.FileDownloadDir
            : FileDownloadDirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(dir)) dir = AppSettingsStore.DefaultFileDownloadDir;

        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowNotice($"无法打开目录: {ex.Message}");
        }
    }

    private void OnBrowseDownloadDirClick(object sender, RoutedEventArgs e)
    {
        var current = FileDownloadDirBox.Text.Trim();
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择接收文件的默认保存目录",
            InitialDirectory = Directory.Exists(current) ? current : AppSettingsStore.DefaultFileDownloadDir
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            FileDownloadDirBox.Text = dlg.FolderName;
        }
    }

    private static void OnAnyContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        var target = FindAncestorOrSelf<System.Windows.Controls.TextBox>(source);
        if (target?.ContextMenu is not { } menu) return;

        var isMouse = e.CursorLeft >= 0 && e.CursorTop >= 0;
        var dipPos = isMouse
            ? Mouse.GetPosition(target)
            : new System.Windows.Point(0, target.ActualHeight);
        var dpi = VisualTreeHelper.GetDpi(target);

        e.Handled = true;
        target.Focus();
        menu.IsOpen = false;
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.Custom;
        menu.HorizontalOffset = 0;
        menu.VerticalOffset = 0;
        menu.CustomPopupPlacementCallback = (popupSize, _, _) =>
        {
            var shadowLeft = 12.0 * dpi.DpiScaleX;
            var shadowTop = 8.0 * dpi.DpiScaleY;
            var anchorX = dipPos.X * dpi.DpiScaleX;
            var anchorY = dipPos.Y * dpi.DpiScaleY;
            return
            [
                new CustomPopupPlacement(
                    new System.Windows.Point(anchorX - shadowLeft, anchorY - shadowTop),
                    PopupPrimaryAxis.Horizontal),
                new CustomPopupPlacement(
                    new System.Windows.Point(anchorX - popupSize.Width + shadowLeft, anchorY - shadowTop),
                    PopupPrimaryAxis.Horizontal)
            ];
        };
        menu.IsOpen = true;
    }

    private static T? FindAncestorOrSelf<T>(DependencyObject current) where T : DependencyObject
    {
        var node = current;
        while (node is not null)
        {
            if (node is T match) return match;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    private void RefreshQrCode(string? lanEndpoint)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_settings.SyncKey)) return;
            _currentPairingUri = PairingUri.Encode(_settings.SyncKey, _settings.RelayUrl, _settings.RelayToken, lanEndpoint);

            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(_currentPairingUri, QRCodeGenerator.ECCLevel.M);
            using var pngCode = new PngByteQRCode(data);
            var pngBytes = pngCode.GetGraphic(8);

            using var ms = new MemoryStream(pngBytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            QrCodeImage.Source = bmp;
        }
        catch
        {
            // Ignore transient QR render failure.
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void OnReconnectClick(object sender, RoutedEventArgs e) => ReconnectClicked?.Invoke();
    private void OnTogglePauseClick(object sender, RoutedEventArgs e) => TogglePauseClicked?.Invoke();

    private void OnClearHistoryClick(object sender, RoutedEventArgs e)
    {
        _history.Clear();
        ShowNotice("已清空最近同步列表");
    }

    private void OnHistoryItemClick(object sender, MouseButtonEventArgs e)
    {
        if (HistoryList.SelectedItem is SyncHistoryItem item)
        {
            HistoryRecopyRequested?.Invoke(item);
            HistoryList.SelectedItem = null;
        }
    }

    private void OnRegenerateKeyClick(object sender, RoutedEventArgs e)
    {
        SyncKeyBox.Text = SyncCrypto.GenerateSyncKey();
        ShowNotice("已生成新同步密钥，点击“保存设置并重连”后生效");
    }

    private void OnCopyGroupIdClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentGroupId)) return;
        System.Windows.Clipboard.SetText(_currentGroupId);
        ShowNotice("已复制组 ID（可用于中转端 CLIPSYNC_ALLOWED_GROUPS）");
    }

    private void OnCopyPairingUriClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentPairingUri)) return;
        System.Windows.Clipboard.SetText(_currentPairingUri);
        ShowNotice("已复制配对链接");
    }

    private void OnSaveSettingsClick(object sender, RoutedEventArgs e)
    {
        var syncKey = SyncKeyBox.Text.Trim();
        if (syncKey.Length < 8)
        {
            ShowNotice("同步密钥长度至少 8 位");
            return;
        }

        var relayUrl = RelayUrlBox.Text.Trim();
        if (!string.IsNullOrEmpty(relayUrl) &&
            (!Uri.TryCreate(relayUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("ws" or "wss")))
        {
            ShowNotice("中转地址需以 ws:// 或 wss:// 开头（或留空仅用局域网）");
            return;
        }

        if (!int.TryParse(LanWsPortBox.Text.Trim(), out var wsPort) || wsPort is <= 1024 or > 65535)
        {
            ShowNotice("局域网 WS 端口需在 1025~65535 之间");
            return;
        }

        if (!int.TryParse(LanUdpPortBox.Text.Trim(), out var udpPort) || udpPort is <= 1024 or > 65535)
        {
            ShowNotice("局域网 UDP 端口需在 1025~65535 之间");
            return;
        }

        var downloadDir = string.IsNullOrWhiteSpace(FileDownloadDirBox.Text)
            ? AppSettingsStore.DefaultFileDownloadDir
            : FileDownloadDirBox.Text.Trim();

        var updated = new AppSettings
        {
            DeviceId = _settings.DeviceId,
            DeviceName = string.IsNullOrWhiteSpace(DeviceNameBox.Text) ? Environment.MachineName : DeviceNameBox.Text.Trim(),
            SyncKey = syncKey,
            RelayUrl = relayUrl,
            RelayToken = RelayTokenBox.Text.Trim(),
            LanWsPort = wsPort,
            LanUdpPort = udpPort,
            FileDownloadDir = downloadDir,
            AutoStart = AutoStartCheck.IsChecked == true,
            SyncEnabled = _settings.SyncEnabled
        };

        SettingsSaved?.Invoke(updated);
        ShowNotice("设置已保存并重新连接");
    }

    private void ApplyWindows11ChromePolish()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            var cornerPreference = DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPreference, sizeof(int));

            var borderColor = 0x00EEE3DC;
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(int));

            var margins = new DwmMargins { Left = 0, Top = 0, Right = 0, Bottom = 1 };
            _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);
        }
        catch
        {
            // Gracefully ignore on unsupported Windows versions.
        }
    }

    private static ImageSource? CreateAppWindowIcon()
    {
        try
        {
            using var bmp = new Bitmap(64, 64);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(System.Drawing.Color.Transparent);

                using var path = CreateRoundedRectPath(new RectangleF(4, 4, 56, 56), 16);
                using var bgBrush = new SolidBrush(System.Drawing.Color.FromArgb(0, 179, 134));
                g.FillPath(bgBrush, path);

                using var boardPath = CreateRoundedRectPath(new RectangleF(19, 19, 26, 30), 6);
                using var pen = new System.Drawing.Pen(System.Drawing.Color.White, 4f);
                g.DrawPath(pen, boardPath);

                using var clipPath = CreateRoundedRectPath(new RectangleF(25, 13, 14, 9), 3.5f);
                using var clipBrush = new SolidBrush(System.Drawing.Color.White);
                g.FillPath(clipBrush, clipPath);
            }

            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            ms.Position = 0;

            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = ms;
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch
        {
            return null;
        }
    }

    private static GraphicsPath CreateRoundedRectPath(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DwmMargins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref DwmMargins margins);
}
