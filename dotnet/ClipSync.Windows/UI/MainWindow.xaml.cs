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
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Wire;
using ClipSync.Windows.Network;
using ClipSync.Windows.Storage;
using QRCoder;
using MediaColor = System.Windows.Media.Color;

namespace ClipSync.Windows.UI;

public partial class MainWindow : Window
{
    private const int HistoryPageSize = 100;
    private const int MaxFileItems = 50;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpRound = 2;

    private readonly HistoryDatabase _historyDb;
    private readonly ObservableCollection<SyncHistoryItem> _history = [];
    private readonly ObservableCollection<FileTransferItem> _files = [];
    private readonly ObservableCollection<DiscoveredLanDevice> _lanDevices = [];
    private readonly ObservableCollection<RelayPeerDisplayItem> _relayPeers = [];
    private List<FileTargetDevice> _onlineFileTargets = [];
    private string _selectedFileTargetId = string.Empty;
    private readonly DispatcherTimer _historySearchDebounceTimer;
    private readonly DispatcherTimer _historyPruneTimer;
    private CancellationTokenSource? _historyQueryCts;
    private int _totalHistoryCount;
    private bool _hasMoreHistory;
    private bool _isLoadingHistoryPage;
    private string _historySearchQuery = string.Empty;
    private string _historyKindFilter = "all"; // "all" | "text" | "image"
    private AppSettings _settings = new();
    private string _currentGroupId = string.Empty;
    private string _currentPairingUri = string.Empty;
    private RelayStatusLevel _lastRelayLevel = RelayStatusLevel.Disabled;
    private bool _allowClose;
    private bool _loadingSettingsForm;

    public event Action? ReconnectClicked;
    public event Action? TogglePauseClicked;
    public event Action<AppSettings>? SettingsSaved;
    public event Action<string>? PairingKeySaved;
    public event Action<string, string>? CopyPairingTextRequested;
    public event Action<bool>? AutoStartChanged;
    public event Action<bool, string>? QuickPopupConfigChanged;
    public event Action<SyncHistoryItem>? HistoryRecopyRequested;
    public event Action<IReadOnlyList<string>, FileTargetDevice?>? FilesSendRequested;
    public event Action<string>? FileTargetSelected;
    public event Action<string>? FileCancelRequested;
    public event Action? ScanLanDevicesRequested;
    public event Action<DiscoveredLanDevice>? ConnectLanDeviceRequested;
    public event Action<string>? DisconnectLanDeviceRequested;
    public event Action? CancelOutboundPairRequested;

    public MainWindow(AppSettings initialSettings, HistoryDatabase historyDb)
    {
        InitializeComponent();
        Icon = CreateAppWindowIcon();
        _historyDb = historyDb;

        _historySearchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _historySearchDebounceTimer.Tick += (_, _) =>
        {
            _historySearchDebounceTimer.Stop();
            _ = ReloadHistoryFromDbAsync();
        };

        _historyPruneTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
        _historyPruneTimer.Tick += (_, _) => _ = PruneExpiredHistoryAsync();
        _historyPruneTimer.Start();

        _files.CollectionChanged += (_, _) => UpdateFilesEmptyState();
        HistoryList.ItemsSource = _history;
        FileList.ItemsSource = _files;
        LanDevicesList.ItemsSource = _lanDevices;
        RelayPeersList.ItemsSource = _relayPeers;

        AddHandler(ContextMenuOpeningEvent, new ContextMenuEventHandler(OnAnyContextMenuOpening), true);
        LoadSettingsIntoForm(initialSettings);
        UpdateFilesEmptyState();
        _ = ReloadHistoryFromDbAsync();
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

    public void AllowRealClose()
    {
        _allowClose = true;
        _historyQueryCts?.Cancel();
        _historySearchDebounceTimer.Stop();
        _historyPruneTimer.Stop();
    }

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

            var showReconnect = snapshot.Level is TrayStatusLevel.Connecting or TrayStatusLevel.Error or TrayStatusLevel.Idle
                || snapshot.RelayLevel == RelayStatusLevel.Error;
            ReconnectButton.Visibility = showReconnect ? Visibility.Visible : Visibility.Collapsed;
            ReconnectCol.Width = showReconnect ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            ActionGapCol.Width = showReconnect ? new GridLength(6) : new GridLength(0);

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

            UpdateRelayStatusIndicators(snapshot);
            UpdateOnlineFileTargets(snapshot.OnlineFileTargets ?? []);

            _currentGroupId = snapshot.GroupId;
            GroupIdText.Text = string.IsNullOrWhiteSpace(snapshot.GroupId) ? "-" : snapshot.GroupId;
            LanEndpointText.Text = snapshot.LanEndpoint ?? "未检测到局域网 IP";
            RefreshQrCode(snapshot.LanEndpoint);
        });
    }

    private void UpdateRelayStatusIndicators(SyncStatusSnapshot snapshot)
    {
        var (bg, border, dot, fg) = snapshot.RelayLevel switch
        {
            RelayStatusLevel.Connected => (
                MediaColor.FromRgb(230, 248, 243),
                MediaColor.FromRgb(167, 232, 212),
                MediaColor.FromRgb(0, 179, 134),
                MediaColor.FromRgb(4, 120, 87)),
            RelayStatusLevel.Connecting => (
                MediaColor.FromRgb(254, 243, 199),
                MediaColor.FromRgb(253, 230, 138),
                MediaColor.FromRgb(245, 158, 11),
                MediaColor.FromRgb(180, 83, 9)),
            RelayStatusLevel.Error => (
                MediaColor.FromRgb(254, 242, 242),
                MediaColor.FromRgb(254, 202, 202),
                MediaColor.FromRgb(239, 68, 68),
                MediaColor.FromRgb(220, 38, 38)),
            _ => (
                MediaColor.FromRgb(241, 245, 249),
                MediaColor.FromRgb(226, 232, 240),
                MediaColor.FromRgb(148, 163, 184),
                MediaColor.FromRgb(100, 116, 139))
        };

        var bgBrush = new SolidColorBrush(bg);
        var borderBrush = new SolidColorBrush(border);
        var dotBrush = new SolidColorBrush(dot);
        var fgBrush = new SolidColorBrush(fg);

        // 1. Sidebar dedicated relay pill (visible whenever relay is active)
        var relayActive = snapshot.RelayLevel != RelayStatusLevel.Disabled;
        SidebarRelayBadge.Visibility = relayActive ? Visibility.Visible : Visibility.Collapsed;
        if (relayActive)
        {
            SidebarRelayBadge.Background = bgBrush;
            SidebarRelayDot.Fill = dotBrush;
            SidebarRelayText.Foreground = fgBrush;
            SidebarRelayText.Text = $"中转：{snapshot.RelayBadgeText}";
            SidebarRelayBadge.ToolTip = snapshot.RelayDetailText;
        }

        // 2. Settings "跨网中转" card header pill & detail banner
        RelayCardStatusPill.Background = bgBrush;
        RelayCardStatusDot.Fill = dotBrush;
        RelayCardStatusText.Foreground = fgBrush;
        RelayCardStatusText.Text = snapshot.RelayBadgeText;
        RelayCardStatusPill.ToolTip = snapshot.RelayDetailText;

        RelayLiveStatusBanner.Visibility = relayActive ? Visibility.Visible : Visibility.Collapsed;
        if (relayActive)
        {
            RelayLiveStatusBanner.Background = bgBrush;
            RelayLiveStatusBanner.BorderBrush = borderBrush;
            RelayLiveStatusText.Foreground = fgBrush;
            RelayLiveStatusText.Text = snapshot.RelayDetailText;
        }

        // 3. Pairing page relay online devices card & relay summary tile
        RelayPeersCard.Visibility = relayActive ? Visibility.Visible : Visibility.Collapsed;
        if (relayActive)
        {
            RelayPeersStatusPill.Background = bgBrush;
            RelayPeersStatusText.Foreground = fgBrush;
            RelayPeersStatusText.Text = snapshot.RelayBadgeText;
            RelayPeersSubtitleText.Text = snapshot.RelayDetailText;

            _relayPeers.Clear();
            if (snapshot.RelayPeers is not null)
            {
                foreach (var peer in snapshot.RelayPeers)
                    _relayPeers.Add(peer);
            }

            var hasRelayPeers = _relayPeers.Count > 0;
            RelayPeersCountText.Text = $"{_relayPeers.Count} 台";
            RelayPeersList.Visibility = hasRelayPeers ? Visibility.Visible : Visibility.Collapsed;
            EmptyRelayPeersState.Visibility = hasRelayPeers ? Visibility.Collapsed : Visibility.Visible;
            EmptyRelayPeersText.Text = snapshot.RelayLevel == RelayStatusLevel.Connected
                ? "请确认其他设备已上线，并使用相同的中转地址和配对口令。"
                : snapshot.RelayDetailText;
        }

        // 4. Footer toast feedback when relay connects or fails after saving/reconnecting
        if (snapshot.RelayLevel != _lastRelayLevel)
        {
            if (snapshot.RelayLevel == RelayStatusLevel.Connected &&
                _lastRelayLevel is RelayStatusLevel.Connecting or RelayStatusLevel.Error)
            {
                FooterNoticeText.Text = $"{DateTime.Now:HH:mm:ss} · {snapshot.RelayDetailText}";
            }
            else if (snapshot.RelayLevel == RelayStatusLevel.Error &&
                     _lastRelayLevel is RelayStatusLevel.Connecting or RelayStatusLevel.Connected)
            {
                FooterNoticeText.Text = $"{DateTime.Now:HH:mm:ss} · {snapshot.RelayDetailText}";
            }
            _lastRelayLevel = snapshot.RelayLevel;
        }
    }

    public void AddHistoryItem(SyncHistoryItem item)
    {
        Dispatcher.Invoke(() =>
        {
            _totalHistoryCount++;
            var isFiltering = !string.IsNullOrWhiteSpace(_historySearchQuery) || _historyKindFilter != "all";
            if (isFiltering)
            {
                _ = ReloadHistoryFromDbAsync();
                return;
            }

            var insertIdx = 0;
            if (!item.IsPinned)
            {
                while (insertIdx < _history.Count && _history[insertIdx].IsPinned)
                    insertIdx++;
            }
            _history.Insert(insertIdx, item);
            UpdateHistoryEmptyState();
        });
    }

    public void ApplyHistoryStatusUpdate(string eventId, string transportLabel, string statusLabel, bool isError, bool isPendingBackfill)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var match = _history.FirstOrDefault(i => string.Equals(i.EventId, eventId, StringComparison.Ordinal));
            if (match is null) return;
            match.TransportLabel = transportLabel;
            match.StatusLabel = statusLabel;
            match.IsError = isError;
            match.IsPendingBackfill = isPendingBackfill;
        });
    }

    public void TogglePinItem(SyncHistoryItem item)
    {
        Dispatcher.Invoke(() =>
        {
            if (!item.CanPin) return;

            var nowPinned = !item.IsPinned;
            var pinnedAtMs = nowPinned ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : 0L;
            _historyDb.UpdatePin(item.EventId, nowPinned, pinnedAtMs);

            var live = _history.FirstOrDefault(i => string.Equals(i.EventId, item.EventId, StringComparison.Ordinal));
            if (live is not null)
            {
                live.IsPinned = nowPinned;
                live.PinnedAtUnixMs = pinnedAtMs;
                var oldIdx = _history.IndexOf(live);
                if (oldIdx >= 0)
                {
                    _history.RemoveAt(oldIdx);
                    var targetIdx = 0;
                    while (targetIdx < _history.Count &&
                           SyncHistoryItem.CompareDisplayOrder(live, _history[targetIdx]) > 0)
                    {
                        targetIdx++;
                    }
                    _history.Insert(targetIdx, live);
                }
            }
            else
            {
                _ = ReloadHistoryFromDbAsync();
            }

            ShowNotice(nowPinned ? "已置顶（不受过期与清空影响）" : "已取消置顶");
        });
    }

    private async Task ReloadHistoryFromDbAsync()
    {
        _historyQueryCts?.Cancel();
        _historyQueryCts?.Dispose();
        var cts = new CancellationTokenSource();
        _historyQueryCts = cts;
        var ct = cts.Token;

        var query = _historySearchQuery;
        var kind = _historyKindFilter;
        _isLoadingHistoryPage = true;

        try
        {
            var page = await Task.Run(
                () => _historyDb.QueryPage(query, kind, HistoryPageSize, 0, ct),
                ct).ConfigureAwait(true);

            if (ct.IsCancellationRequested) return;

            _history.Clear();
            foreach (var row in page.Items)
                _history.Add(SyncHistoryItem.FromRow(row));

            _totalHistoryCount = page.TotalCount;
            _hasMoreHistory = page.HasMore;
            UpdateHistoryEmptyState();
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer search keystroke.
        }
        catch (Exception ex)
        {
            AppLogger.Warn("History", $"Failed querying SQLite history: {ex.Message}", ex);
        }
        finally
        {
            if (ReferenceEquals(_historyQueryCts, cts))
                _isLoadingHistoryPage = false;
        }
    }

    private async Task LoadNextHistoryPageAsync()
    {
        if (_isLoadingHistoryPage || !_hasMoreHistory) return;
        var cts = _historyQueryCts;
        var ct = cts?.Token ?? CancellationToken.None;
        var query = _historySearchQuery;
        var kind = _historyKindFilter;
        var offset = _history.Count;

        _isLoadingHistoryPage = true;
        try
        {
            var page = await Task.Run(
                () => _historyDb.QueryPage(query, kind, HistoryPageSize, offset, ct),
                ct).ConfigureAwait(true);

            if (ct.IsCancellationRequested ||
                !string.Equals(query, _historySearchQuery, StringComparison.Ordinal) ||
                !string.Equals(kind, _historyKindFilter, StringComparison.Ordinal))
                return;

            var existingIds = _history.Select(i => i.EventId).ToHashSet(StringComparer.Ordinal);
            foreach (var row in page.Items)
            {
                if (existingIds.Add(row.EventId))
                    _history.Add(SyncHistoryItem.FromRow(row));
            }

            _totalHistoryCount = page.TotalCount;
            _hasMoreHistory = page.HasMore;
            UpdateHistoryEmptyState();
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer query.
        }
        catch (Exception ex)
        {
            AppLogger.Warn("History", $"Failed loading next SQLite history page: {ex.Message}", ex);
        }
        finally
        {
            _isLoadingHistoryPage = false;
        }
    }

    private void OnHistoryListScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_hasMoreHistory || _isLoadingHistoryPage) return;
        if (e.ExtentHeight <= 0) return;

        var remaining = e.ExtentHeight - (e.VerticalOffset + e.ViewportHeight);
        if (remaining < 180)
            _ = LoadNextHistoryPageAsync();
    }

    private async Task PruneExpiredHistoryAsync()
    {
        var hours = _settings.HistoryRetentionHours;
        try
        {
            var deleted = await Task.Run(() =>
            {
                var count = _historyDb.PruneExpired(hours);
                var activeImages = _historyDb.GetAllActiveImagePaths();
                ImageCacheHelper.PruneExpiredImages(hours, activeImages);
                return count;
            }).ConfigureAwait(true);

            if (deleted > 0)
                await ReloadHistoryFromDbAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("History", $"PruneExpiredHistory failed: {ex.Message}", ex);
        }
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

    public void UpdateLanDevices(IReadOnlyList<DiscoveredLanDevice> devices)
    {
        Dispatcher.Invoke(() =>
        {
            _lanDevices.Clear();
            foreach (var d in devices)
                _lanDevices.Add(d);

            LanDevicesCountText.Text = $"{_lanDevices.Count} 台";
            var hasDevices = _lanDevices.Count > 0;
            LanDevicesList.Visibility = hasDevices ? Visibility.Visible : Visibility.Collapsed;
            EmptyLanDevicesState.Visibility = hasDevices ? Visibility.Collapsed : Visibility.Visible;
        });
    }

    public void SetLanScanningState(bool scanning)
    {
        Dispatcher.Invoke(() =>
        {
            ScanLanButton.IsEnabled = !scanning;
            ScanLanButtonLabel.Text = scanning ? "扫描中..." : "刷新扫描";
        });
    }

    public void ShowOutboundPairBanner(string? text)
    {
        Dispatcher.Invoke(() =>
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                OutboundPairBanner.Visibility = Visibility.Collapsed;
            }
            else
            {
                OutboundPairBannerText.Text = text;
                OutboundPairBanner.Visibility = Visibility.Visible;
            }
        });
    }

    public void LoadPairingSettings(AppSettings settings)
    {
        var keyChanged = _settings.SyncKey != settings.SyncKey;
        _settings = settings;
        if (keyChanged)
        {
            SyncKeyBox.Text = settings.SyncKey;
            UpdatePairingActions();
        }
        RefreshQrCode(LanUdpDiscovery.GetPrimaryLanIp() is { } ip ? $"{ip}:{settings.LanWsPort}" : null);
    }

    public void LoadSettingsIntoForm(AppSettings settings)
    {
        Dispatcher.Invoke(() =>
        {
            LoadPairingSettings(settings);
            _selectedFileTargetId = settings.LastFileTargetDeviceId ?? string.Empty;
            RebuildFileTargetSelector();
            _loadingSettingsForm = true;
            try
            {
                DeviceNameBox.Text = settings.DeviceName;
                RelayEnabledCheck.IsChecked = settings.RelayEnabled;
                RelayConfigPanel.Visibility = settings.RelayEnabled ? Visibility.Visible : Visibility.Collapsed;
                RelayUrlBox.Text = settings.RelayUrl;
                UpdateRelayUrlPreview();
                RelayTokenBox.Text = settings.RelayToken;
                LanWsPortBox.Text = settings.LanWsPort.ToString();
                LanUdpPortBox.Text = settings.LanUdpPort.ToString();
                FileDownloadDirBox.Text = settings.FileDownloadDir;
                AutoStartCheck.IsChecked = settings.AutoStart;
                ApplyRetentionSelection(settings.HistoryRetentionHours);
                ApplyQuickPopupSelection(settings.TakeOverSystemWinV, settings.AlternatePopupShortcut);

                FileDirHintText.Text = $"接收文件自动保存至 {settings.FileDownloadDir}（最多显示 50 条记录）";

                _ = PruneExpiredHistoryAsync();
                UpdateHistoryEmptyState();
            }
            finally
            {
                _loadingSettingsForm = false;
            }
        });
    }

    public void SetQuickPopupControlsEnabled(bool enabled)
    {
        Dispatcher.Invoke(() =>
        {
            TakeOverWinVCheck.IsEnabled = enabled;
            AltShortcutAltVBtn.IsEnabled = enabled;
            AltShortcutCtrlAltVBtn.IsEnabled = enabled;
            AltShortcutCtrlShiftVBtn.IsEnabled = enabled;
        });
    }

    private void ApplyQuickPopupSelection(bool takeOverWinV, string? alternateShortcut)
    {
        var normalized = AppSettings.NormalizeAlternateShortcut(alternateShortcut);
        TakeOverWinVCheck.IsChecked = takeOverWinV;
        AlternateShortcutPanel.Visibility = takeOverWinV ? Visibility.Collapsed : Visibility.Visible;
        TakeOverWinVHintPanel.Visibility = takeOverWinV ? Visibility.Visible : Visibility.Collapsed;
        AltShortcutAltVBtn.IsChecked = normalized == AppSettings.ShortcutAltV;
        AltShortcutCtrlAltVBtn.IsChecked = normalized == AppSettings.ShortcutCtrlAltV;
        AltShortcutCtrlShiftVBtn.IsChecked = normalized == AppSettings.ShortcutCtrlShiftV;
    }

    private string ReadSelectedAlternateShortcut() =>
        AltShortcutCtrlAltVBtn.IsChecked == true ? AppSettings.ShortcutCtrlAltV :
        AltShortcutCtrlShiftVBtn.IsChecked == true ? AppSettings.ShortcutCtrlShiftV :
        AppSettings.ShortcutAltV;

    private void ApplyRetentionSelection(int hours)
    {
        var normalized = AppSettings.NormalizeRetentionHours(hours);
        Retention24hBtn.IsChecked = normalized == 24;
        Retention3dBtn.IsChecked = normalized == 72;
        Retention7dBtn.IsChecked = normalized == 168;
        Retention30dBtn.IsChecked = normalized == 720;
        RetentionForeverBtn.IsChecked = normalized == 0;
        if (Retention24hBtn.IsChecked != true &&
            Retention3dBtn.IsChecked != true &&
            Retention7dBtn.IsChecked != true &&
            Retention30dBtn.IsChecked != true &&
            RetentionForeverBtn.IsChecked != true)
        {
            Retention7dBtn.IsChecked = true;
        }
    }

    private int ReadSelectedRetentionHours() =>
        Retention24hBtn.IsChecked == true ? 24 :
        Retention3dBtn.IsChecked == true ? 72 :
        Retention30dBtn.IsChecked == true ? 720 :
        RetentionForeverBtn.IsChecked == true ? 0 :
        168;

    private void UpdateHistoryEmptyState()
    {
        var loadedCount = _history.Count;
        var totalCount = Math.Max(_totalHistoryCount, loadedCount);
        var isFiltering = !string.IsNullOrWhiteSpace(_historySearchQuery) || _historyKindFilter != "all";

        HistoryCountText.Text = totalCount.ToString();
        HistoryList.Visibility = loadedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyHistoryState.Visibility = loadedCount > 0 ? Visibility.Collapsed : Visibility.Visible;

        if (isFiltering && totalCount > 0)
        {
            var moreHint = _hasMoreHistory ? "+" : string.Empty;
            HistorySubheaderText.Text = $"已加载 {loadedCount}{moreHint} 条匹配记录（共 {totalCount} 条）· 点击任意卡片可重新复制";
            EmptyHistoryIcon.Text = "\uE721";
            EmptyHistoryTitle.Text = "未找到匹配的剪贴板记录";
            EmptyHistorySubtitle.Text = "试试更换关键词或切换类型筛选（在搜索框按 Esc 可快速清空）。";
        }
        else
        {
            var retentionLabel = AppSettings.FormatRetentionLabel(_settings.HistoryRetentionHours);
            var pagedNote = _hasMoreHistory ? $" · 已加载 {loadedCount}/{totalCount} 条，下滑加载更多" : string.Empty;
            HistorySubheaderText.Text = $"点击任意卡片可重新复制（保留时长：{retentionLabel} · 图片 ≤10MB{pagedNote}）";
            EmptyHistoryIcon.Text = "\uE77F";
            EmptyHistoryTitle.Text = "暂无剪贴板同步记录";
            EmptyHistorySubtitle.Text = "在电脑或手机复制文本 / 图片后，将自动加密同步并显示在这里。";
        }
    }

    private void OnHistorySearchTextChanged(object sender, TextChangedEventArgs e)
    {
        _historySearchQuery = HistorySearchBox.Text.Trim();
        ClearHistorySearchButton.Visibility = string.IsNullOrEmpty(HistorySearchBox.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
        _historySearchDebounceTimer.Stop();
        _historySearchDebounceTimer.Start();
    }

    private void OnHistorySearchKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !string.IsNullOrEmpty(HistorySearchBox.Text))
        {
            HistorySearchBox.Clear();
            e.Handled = true;
        }
    }

    private void OnClearHistorySearchClick(object sender, RoutedEventArgs e)
    {
        HistorySearchBox.Clear();
        HistorySearchBox.Focus();
    }

    private void OnHistoryFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        _historyKindFilter = FilterTextBtn.IsChecked == true
            ? ProtocolConstants.KindText
            : FilterImageBtn.IsChecked == true
                ? ProtocolConstants.KindImage
                : "all";
        _historySearchDebounceTimer.Stop();
        _ = ReloadHistoryFromDbAsync();
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            NavClipboard.IsChecked = true;
            HistorySearchBox.Focus();
            HistorySearchBox.SelectAll();
            e.Handled = true;
        }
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
                ? ("文件传输", "支持拖拽或多选流式发送，无文件大小上限")
                : NavPairing.IsChecked == true
                    ? ("设备配对", "使用配对口令、扫码或选择局域网设备连接")
                    : ("系统设置", "常规、接收路径、中转与高级选项");

        if (NavPairing.IsChecked == true)
            ScanLanDevicesRequested?.Invoke();
    }

    private void OnScanLanDevicesClick(object sender, RoutedEventArgs e)
    {
        ScanLanDevicesRequested?.Invoke();
    }

    private void OnConnectLanDeviceClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DiscoveredLanDevice device })
            ConnectLanDeviceRequested?.Invoke(device);
    }

    private void OnDisconnectLanDeviceClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DiscoveredLanDevice device })
            DisconnectLanDeviceRequested?.Invoke(device.DeviceId);
    }

    private void OnCancelOutboundPairClick(object sender, RoutedEventArgs e)
    {
        CancelOutboundPairRequested?.Invoke();
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnHideToTrayClick(object sender, RoutedEventArgs e) => Hide();

    private void OnSelectFilesToSendClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要发送的文件",
            Multiselect = true,
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
        {
            DispatchFilesToSend(dlg.FileNames, promptWhenMultipleTargets: false);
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
        DispatchFilesToSend(dropped, promptWhenMultipleTargets: true);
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
            DispatchFilesToSend(dropped, promptWhenMultipleTargets: true);
        }
        e.Handled = true;
    }

    private void ResetFileDropVisual()
    {
        FileDropBg.Background = new SolidColorBrush(MediaColor.FromRgb(255, 255, 255));
        FileDropDash.Stroke = new SolidColorBrush(MediaColor.FromRgb(203, 213, 225));
    }

    private void UpdateOnlineFileTargets(IReadOnlyList<FileTargetDevice> targets)
    {
        _onlineFileTargets = targets.ToList();
        if (_onlineFileTargets.Count > 0 &&
            !_onlineFileTargets.Any(t => string.Equals(t.DeviceId, _selectedFileTargetId, StringComparison.Ordinal)))
        {
            _selectedFileTargetId = _onlineFileTargets[0].DeviceId;
        }
        RebuildFileTargetSelector();
    }

    private void RebuildFileTargetSelector()
    {
        if (_onlineFileTargets.Count == 1)
        {
            var only = _onlineFileTargets[0];
            FileTargetSelectorCard.Visibility = Visibility.Collapsed;
            FileDropSubtitleText.Text = only.HasLan
                ? $"将优先经局域网直连发给 {only.DeviceName}（跨网自动中转 · 无文件大小上限）"
                : $"将经跨网中转发给 {only.DeviceName} · 端到端加密流式传输 · 无文件大小上限";
            return;
        }

        if (_onlineFileTargets.Count == 0)
        {
            FileTargetSelectorCard.Visibility = Visibility.Collapsed;
            FileDropSubtitleText.Text = "端到端逐块加密流式传输 · 优先局域网直连，跨网自动中转 · 无文件大小上限";
            return;
        }

        FileTargetSelectorCard.Visibility = Visibility.Visible;
        FileDropSubtitleText.Text = "端到端逐块加密流式传输 · 仅发给下方选定设备，不广播打扰其他在线设备";
        FileTargetChipsPanel.Children.Clear();

        foreach (var device in _onlineFileTargets)
        {
            var isSelected = string.Equals(device.DeviceId, _selectedFileTargetId, StringComparison.Ordinal);
            var chip = BuildFileTargetChip(device, isSelected);
            FileTargetChipsPanel.Children.Add(chip);
        }
    }

    private System.Windows.Controls.Button BuildFileTargetChip(FileTargetDevice device, bool isSelected)
    {
        var contentPanel = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        contentPanel.Children.Add(new TextBlock
        {
            Text = device.PlatformGlyph,
            FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 11.5,
            Foreground = new SolidColorBrush(isSelected
                ? MediaColor.FromRgb(4, 120, 87)
                : MediaColor.FromRgb(100, 116, 139)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0)
        });
        contentPanel.Children.Add(new TextBlock
        {
            Text = device.DeviceName,
            FontSize = 12,
            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Medium,
            Foreground = new SolidColorBrush(isSelected
                ? MediaColor.FromRgb(4, 120, 87)
                : MediaColor.FromRgb(30, 41, 59)),
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 140,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        contentPanel.Children.Add(new Border
        {
            Background = new SolidColorBrush(device.HasLan
                ? MediaColor.FromRgb(220, 244, 236)
                : MediaColor.FromRgb(235, 245, 255)),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = device.ChannelBadgeText,
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(device.HasLan
                    ? MediaColor.FromRgb(4, 120, 87)
                    : MediaColor.FromRgb(29, 78, 216))
            }
        });

        var border = new Border
        {
            Background = new SolidColorBrush(isSelected
                ? MediaColor.FromRgb(236, 250, 245)
                : MediaColor.FromRgb(248, 250, 252)),
            BorderBrush = new SolidColorBrush(isSelected
                ? MediaColor.FromRgb(0, 179, 134)
                : MediaColor.FromRgb(226, 232, 240)),
            BorderThickness = new Thickness(isSelected ? 1.3 : 1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(9, 4, 8, 4),
            Child = contentPanel
        };

        var btn = new System.Windows.Controls.Button
        {
            Content = border,
            Margin = new Thickness(0, 2, 6, 2),
            Padding = new Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            FocusVisualStyle = null,
            ToolTip = device.SubtitleText
        };
        var tpl = new ControlTemplate(typeof(System.Windows.Controls.Button));
        tpl.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));
        btn.Template = tpl;
        btn.Click += (_, _) =>
        {
            _selectedFileTargetId = device.DeviceId;
            RebuildFileTargetSelector();
            FileTargetSelected?.Invoke(device.DeviceId);
        };
        return btn;
    }

    private FileTargetDevice? ResolveSelectedFileTarget()
    {
        if (_onlineFileTargets.Count == 0) return null;
        if (_onlineFileTargets.Count == 1) return _onlineFileTargets[0];
        return _onlineFileTargets.FirstOrDefault(t => string.Equals(t.DeviceId, _selectedFileTargetId, StringComparison.Ordinal))
               ?? _onlineFileTargets[0];
    }

    private void DispatchFilesToSend(string[] rawPaths, bool promptWhenMultipleTargets)
    {
        var filesOnly = rawPaths.Where(File.Exists).ToList();
        if (filesOnly.Count == 0)
        {
            ShowNotice("暂不支持直接发送文件夹，请选择具体文件");
            return;
        }

        FileTargetDevice? target;
        if (promptWhenMultipleTargets && _onlineFileTargets.Count >= 2)
        {
            var summary = filesOnly.Count == 1
                ? $"将加密发送 {Path.GetFileName(filesOnly[0])}"
                : $"将加密发送 {filesOnly.Count} 个文件";
            var picker = new FileTargetPickerWindow(_onlineFileTargets, _selectedFileTargetId, summary)
            {
                Owner = this
            };
            if (picker.ShowDialog() != true || picker.SelectedDevice is null)
                return;

            target = picker.SelectedDevice;
            _selectedFileTargetId = target.DeviceId;
            RebuildFileTargetSelector();
            FileTargetSelected?.Invoke(target.DeviceId);
        }
        else
        {
            target = ResolveSelectedFileTarget();
        }

        var targetHint = target is not null ? $"给 {target.DeviceName} " : string.Empty;
        ShowNotice(filesOnly.Count == 1
            ? $"正在加密发送{targetHint}{Path.GetFileName(filesOnly[0])}..."
            : $"正在加密发送{targetHint}{filesOnly.Count} 个文件...");
        FilesSendRequested?.Invoke(filesOnly, target);
    }

    private void OnClearFilesClick(object sender, RoutedEventArgs e)
    {
        for (var i = _files.Count - 1; i >= 0; i--)
        {
            if (!_files[i].IsInProgress)
                _files.RemoveAt(i);
        }
        ShowNotice("已清空已完成的文件记录（传输中及本地文件不受影响）");
    }

    private void OnCancelFileTransferClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FileTransferItem item }) return;
        FileCancelRequested?.Invoke(item.EventId);
        ShowNotice($"正在取消传输 {item.FileName}...");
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
            ShowNotice($"无法打开文件所在目录: {ex.Message}");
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

    private void OnOpenLogDirClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppLogger.LogDirectory);
            Process.Start(new ProcessStartInfo(AppLogger.LogDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowNotice($"无法打开日志目录: {ex.Message}");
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
            var nextUri = PairingUri.Encode(_settings.SyncKey, _settings.EffectiveRelayUrl, _settings.EffectiveRelayToken, lanEndpoint);
            if (string.Equals(nextUri, _currentPairingUri, StringComparison.Ordinal) && QrCodeImage.Source is not null)
                return;
            _currentPairingUri = nextUri;

            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(_currentPairingUri, QRCodeGenerator.ECCLevel.H);
            QrCodeImage.Source = RenderStyledQrCode(data);
        }
        catch
        {
            // Ignore transient QR render failure.
        }
    }

    private static BitmapImage RenderStyledQrCode(QRCodeData data)
    {
        var matrix = data.ModuleMatrix;
        var rawSize = matrix.Count;

        // Trim QRCoder's built-in quiet zone so we control exact balanced padding
        var minIdx = rawSize;
        var maxIdx = -1;
        for (var r = 0; r < rawSize; r++)
        {
            for (var c = 0; c < rawSize; c++)
            {
                if (matrix[r][c])
                {
                    if (r < minIdx) minIdx = r;
                    if (c < minIdx) minIdx = c;
                    if (r > maxIdx) maxIdx = r;
                    if (c > maxIdx) maxIdx = c;
                }
            }
        }

        if (maxIdx < minIdx)
        {
            minIdx = 0;
            maxIdx = rawSize - 1;
        }

        var activeModules = maxIdx - minIdx + 1;
        const int quietModules = 2;
        var totalModules = activeModules + quietModules * 2;
        const int canvasPx = 540;
        var cell = (float)canvasPx / totalModules;
        var origin = quietModules * cell;

        // Center logo cutout (~21% of active QR width, ~4.4% of area; well inside ECC-H 30% tolerance)
        var logoModules = (int)Math.Floor(activeModules * 0.21);
        if (logoModules % 2 == 0) logoModules--;
        logoModules = Math.Clamp(logoModules, 5, 11);
        var logoStart = (activeModules - logoModules) / 2;
        var logoEnd = logoStart + logoModules - 1;

        using var bmp = new Bitmap(canvasPx, canvasPx);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(System.Drawing.Color.White);

            var darkNavy = System.Drawing.Color.FromArgb(15, 23, 42);      // #0F172A
            var brandEmerald = System.Drawing.Color.FromArgb(4, 120, 87);  // #047857 (5.5:1 contrast for reliable scanning)

            using var darkBrush = new SolidBrush(darkNavy);
            using var emeraldBrush = new SolidBrush(brandEmerald);

            bool IsInFinder(int r, int c) =>
                (r < 7 && c < 7) ||
                (r < 7 && c >= activeModules - 7) ||
                (r >= activeModules - 7 && c < 7);

            bool IsInLogoCutout(int r, int c) =>
                r >= logoStart && r <= logoEnd && c >= logoStart && c <= logoEnd;

            // 1. Draw rounded data modules
            var dotInset = cell * 0.08f;
            var dotSize = cell - dotInset * 2f;
            var dotRadius = dotSize * 0.34f;
            for (var r = 0; r < activeModules; r++)
            {
                for (var c = 0; c < activeModules; c++)
                {
                    if (!matrix[minIdx + r][minIdx + c]) continue;
                    if (IsInFinder(r, c) || IsInLogoCutout(r, c)) continue;

                    var rect = new RectangleF(origin + c * cell + dotInset, origin + r * cell + dotInset, dotSize, dotSize);
                    using var path = CreateRoundedRectPath(rect, dotRadius);
                    g.FillPath(darkBrush, path);
                }
            }

            // 2. Draw crisp rounded finder eyes (dark navy outer ring + brand emerald inner core)
            DrawFinderEye(g, origin, origin, cell, darkNavy, brandEmerald);
            DrawFinderEye(g, origin + (activeModules - 7) * cell, origin, cell, darkNavy, brandEmerald);
            DrawFinderEye(g, origin, origin + (activeModules - 7) * cell, cell, darkNavy, brandEmerald);

            // 3. Draw centered ClipSync brand emblem badge (A1 ceramic layered cards)
            var badgeOuterSize = logoModules * cell;
            var badgeX = origin + logoStart * cell;
            var badgeY = origin + logoStart * cell;
            var outerRect = new RectangleF(badgeX, badgeY, badgeOuterSize, badgeOuterSize);

            using (var whiteBg = CreateRoundedRectPath(outerRect, badgeOuterSize * 0.26f))
            using (var whiteBrush = new SolidBrush(System.Drawing.Color.White))
            using (var haloPen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(209, 250, 229), Math.Max(2f, cell * 0.18f)))
            {
                g.FillPath(whiteBrush, whiteBg);
                g.DrawPath(haloPen, whiteBg);
            }

            var pad = badgeOuterSize * 0.06f;
            var badgeDrawSize = Math.Max(32, (int)Math.Ceiling(badgeOuterSize - pad * 2f));
            using (var brandBmp = ClipSyncIcon.RenderApp(badgeDrawSize))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(brandBmp, new RectangleF(badgeX + pad, badgeY + pad, badgeOuterSize - pad * 2f, badgeOuterSize - pad * 2f));
            }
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

    private static void DrawFinderEye(
        Graphics g,
        float x,
        float y,
        float cell,
        System.Drawing.Color outerColor,
        System.Drawing.Color innerColor)
    {
        var outerRect = new RectangleF(x + cell * 0.5f, y + cell * 0.5f, cell * 6f, cell * 6f);
        using (var outerPath = CreateRoundedRectPath(outerRect, cell * 1.45f))
        using (var outerPen = new System.Drawing.Pen(outerColor, cell))
        {
            g.DrawPath(outerPen, outerPath);
        }

        var coreRect = new RectangleF(x + cell * 2f, y + cell * 2f, cell * 3f, cell * 3f);
        using (var corePath = CreateRoundedRectPath(coreRect, cell * 0.85f))
        using (var coreBrush = new SolidBrush(innerColor))
        {
            g.FillPath(coreBrush, corePath);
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

    private async void OnClearHistoryClick(object sender, RoutedEventArgs e)
    {
        var keptPinned = await Task.Run(() =>
        {
            var kept = _historyDb.ClearUnpinned();
            if (kept == 0)
            {
                ImageCacheHelper.ClearAll();
            }
            else
            {
                var activeImages = _historyDb.GetAllActiveImagePaths();
                ImageCacheHelper.DeleteUnused(activeImages);
            }
            return kept;
        }).ConfigureAwait(true);

        await ReloadHistoryFromDbAsync().ConfigureAwait(true);
        ShowNotice(keptPinned == 0
            ? "已清空剪贴板历史与缓存图片"
            : $"已清空未置顶记录（保留 {keptPinned} 条置顶）");
    }

    private void OnPinHistoryItemClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { Tag: SyncHistoryItem item })
            TogglePinItem(item);
    }

    private void OnHistoryItemClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && FindAncestorOrSelf<System.Windows.Controls.Button>(dep) is not null)
            return;

        if (HistoryList.SelectedItem is SyncHistoryItem item)
        {
            HistoryRecopyRequested?.Invoke(item);
            HistoryList.SelectedItem = null;
        }
    }

    private void OnSyncKeyChanged(object sender, TextChangedEventArgs e) => UpdatePairingActions();

    private void UpdatePairingActions()
    {
        var changed = SyncKeyBox.Text.Trim() != _settings.SyncKey;
        PairingActions.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
        CopySyncKeyButton.IsEnabled = !changed && !string.IsNullOrWhiteSpace(_settings.SyncKey);
    }

    private void OnCopySyncKeyClick(object sender, RoutedEventArgs e)
    {
        CopyPairingTextRequested?.Invoke(_settings.SyncKey, "已复制配对口令");
    }

    private void OnRegenerateKeyClick(object sender, RoutedEventArgs e)
    {
        SyncKeyBox.Text = SyncCrypto.GenerateSyncKey();
    }

    private void OnCancelSyncKeyClick(object sender, RoutedEventArgs e)
    {
        SyncKeyBox.Text = _settings.SyncKey;
    }

    private void OnSaveSyncKeyClick(object sender, RoutedEventArgs e)
    {
        var key = SyncKeyBox.Text.Trim();
        if (key.Length < 8)
        {
            ShowNotice("配对口令至少需要 8 位");
            SyncKeyBox.Focus();
            return;
        }
        if (key != _settings.SyncKey)
            PairingKeySaved?.Invoke(key);
    }

    private void OnCopyGroupIdClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentGroupId)) return;
        CopyPairingTextRequested?.Invoke(_currentGroupId, "已复制组 ID，可用于中转站白名单");
    }

    private void OnCopyLanEndpointClick(object sender, RoutedEventArgs e)
    {
        var ep = LanEndpointText.Text?.Trim();
        if (string.IsNullOrWhiteSpace(ep) || ep == "-" || ep.StartsWith("未检测", StringComparison.Ordinal)) return;
        System.Windows.Clipboard.SetText(ep);
        ShowNotice($"已复制局域网直连入口：{ep}");
    }

    private void OnCopyPairingUriClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentPairingUri)) return;
        CopyPairingTextRequested?.Invoke(_currentPairingUri, "已复制配对链接");
    }

    private void OnAutoStartSettingChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _loadingSettingsForm || AutoStartCheck is null)
            return;

        AutoStartChanged?.Invoke(AutoStartCheck.IsChecked == true);
    }

    private void OnQuickPopupSettingChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _loadingSettingsForm ||
            TakeOverWinVCheck is null ||
            AlternateShortcutPanel is null ||
            TakeOverWinVHintPanel is null ||
            AltShortcutCtrlAltVBtn is null ||
            AltShortcutCtrlShiftVBtn is null)
            return;

        var takeOverWinV = TakeOverWinVCheck.IsChecked == true;
        var altShortcut = ReadSelectedAlternateShortcut();
        AlternateShortcutPanel.Visibility = takeOverWinV ? Visibility.Collapsed : Visibility.Visible;
        TakeOverWinVHintPanel.Visibility = takeOverWinV ? Visibility.Visible : Visibility.Collapsed;
        QuickPopupConfigChanged?.Invoke(takeOverWinV, altShortcut);
    }

    private void OnRelayEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (RelayConfigPanel is null) return;
        RelayConfigPanel.Visibility = RelayEnabledCheck.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateRelayUrlPreview();
    }

    private void OnRelayUrlTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        UpdateRelayUrlPreview();
    }

    private void UpdateRelayUrlPreview()
    {
        if (RelayUrlPreviewText is null || RelayUrlBox is null) return;
        var raw = RelayUrlBox.Text.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            RelayUrlPreviewText.Text = "直接填域名默认加密 wss，填 IP:端口默认 ws，自动补全 /ws";
            RelayUrlPreviewText.Foreground = new SolidColorBrush(MediaColor.FromRgb(138, 148, 166));
            return;
        }

        if (RelayUrlNormalizer.TryNormalize(raw, out var normalized, out var err))
        {
            RelayUrlPreviewText.Text = $"实际连接地址：{normalized}";
            RelayUrlPreviewText.Foreground = new SolidColorBrush(MediaColor.FromRgb(4, 120, 87));
        }
        else
        {
            RelayUrlPreviewText.Text = err ?? "中转地址格式不正确";
            RelayUrlPreviewText.Foreground = new SolidColorBrush(MediaColor.FromRgb(220, 38, 38));
        }
    }

    private void OnToggleAdvancedSettingsClick(object sender, RoutedEventArgs e)
    {
        var show = AdvancedSettingsPanel.Visibility != Visibility.Visible;
        AdvancedSettingsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        AdvancedChevronIcon.Text = show ? "\uE70E" : "\uE70D";
    }

    private void OnSaveSettingsClick(object sender, RoutedEventArgs e)
    {
        var relayEnabled = RelayEnabledCheck.IsChecked == true;
        var relayUrl = RelayUrlBox.Text.Trim();
        if (relayEnabled && !RelayUrlNormalizer.TryNormalize(relayUrl, out _, out var relayErr))
        {
            ShowNotice(relayErr ?? "已开启中转服务，请填写有效的域名或 IP:端口");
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
            SyncKey = _settings.SyncKey,
            RelayEnabled = relayEnabled,
            RelayUrl = relayUrl,
            RelayToken = RelayTokenBox.Text.Trim(),
            LanWsPort = wsPort,
            LanUdpPort = udpPort,
            FileDownloadDir = downloadDir,
            AutoStart = AutoStartCheck.IsChecked == true,
            SyncEnabled = _settings.SyncEnabled,
            HistoryRetentionHours = ReadSelectedRetentionHours(),
            TakeOverSystemWinV = TakeOverWinVCheck.IsChecked == true,
            AlternatePopupShortcut = ReadSelectedAlternateShortcut(),
            QuickPopupLeft = _settings.QuickPopupLeft,
            QuickPopupTop = _settings.QuickPopupTop,
            LastFileTargetDeviceId = string.IsNullOrWhiteSpace(_selectedFileTargetId)
                ? _settings.LastFileTargetDeviceId
                : _selectedFileTargetId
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
            var resourceInfo = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute));
            if (resourceInfo?.Stream is not null)
            {
                using var stream = resourceInfo.Stream;
                var decoder = new IconBitmapDecoder(
                    stream,
                    BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad);
                var frame = decoder.Frames
                    .OrderByDescending(f => f.PixelWidth)
                    .FirstOrDefault(f => f.PixelWidth <= 128)
                    ?? decoder.Frames.OrderByDescending(f => f.PixelWidth).FirstOrDefault();
                if (frame is not null)
                {
                    frame.Freeze();
                    return frame;
                }
            }
        }
        catch
        {
            // Fall through to GDI+ rendered fallback icon.
        }

        try
        {
            using var bmp = ClipSyncIcon.RenderApp(128);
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
