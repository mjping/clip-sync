using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Wire;
using ClipSync.Windows.Network;
using ClipSync.Windows.Storage;
using QRCoder;

namespace ClipSync.Windows.UI;

public partial class MainWindow : Window
{
    private const int MaxHistoryItems = 50;

    private readonly ObservableCollection<SyncHistoryItem> _history = [];
    private AppSettings _settings;
    private string _currentGroupId = string.Empty;
    private string _currentPairingUri = string.Empty;
    private bool _allowClose;

    public event Action? ReconnectClicked;
    public event Action? TogglePauseClicked;
    public event Action<AppSettings>? SettingsSaved;
    public event Action<SyncHistoryItem>? HistoryRecopyRequested;

    public MainWindow(AppSettings initialSettings)
    {
        InitializeComponent();
        _settings = initialSettings;
        HistoryList.ItemsSource = _history;
        LoadSettingsIntoForm(initialSettings);
    }

    public void AllowRealClose() => _allowClose = true;

    public void UpdateStatus(SyncStatusSnapshot snapshot, bool syncEnabled)
    {
        Dispatcher.Invoke(() =>
        {
            StatusTitleText.Text = snapshot.SummaryText;
            StatusDetailText.Text = snapshot.DetailText;
            PauseButton.Content = syncEnabled ? "暂停" : "恢复";
            StatusDot.Fill = new SolidColorBrush(snapshot.Level switch
            {
                TrayStatusLevel.LanDirect => System.Windows.Media.Color.FromRgb(16, 185, 129),
                TrayStatusLevel.RelayOnline => System.Windows.Media.Color.FromRgb(37, 99, 235),
                TrayStatusLevel.Connecting => System.Windows.Media.Color.FromRgb(245, 158, 11),
                TrayStatusLevel.Error => System.Windows.Media.Color.FromRgb(239, 68, 68),
                TrayStatusLevel.Paused => System.Windows.Media.Color.FromRgb(148, 163, 184),
                _ => System.Windows.Media.Color.FromRgb(100, 116, 139)
            });

            _currentGroupId = snapshot.GroupId;
            GroupIdText.Text = $"组 ID: {snapshot.GroupId}";
            LanEndpointText.Text = $"局域网: {snapshot.LanEndpoint ?? "未检测到局域网 IP"}";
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
            AutoStartCheck.IsChecked = settings.AutoStart;
            RefreshQrCode(LanUdpDiscovery.GetPrimaryLanIp() is { } ip ? $"{ip}:{settings.LanWsPort}" : null);
        });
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

        var updated = new AppSettings
        {
            DeviceId = _settings.DeviceId,
            DeviceName = string.IsNullOrWhiteSpace(DeviceNameBox.Text) ? Environment.MachineName : DeviceNameBox.Text.Trim(),
            SyncKey = syncKey,
            RelayUrl = relayUrl,
            RelayToken = RelayTokenBox.Text.Trim(),
            LanWsPort = wsPort,
            LanUdpPort = udpPort,
            AutoStart = AutoStartCheck.IsChecked == true,
            SyncEnabled = _settings.SyncEnabled
        };

        SettingsSaved?.Invoke(updated);
        ShowNotice("设置已保存并重新连接");
    }
}
