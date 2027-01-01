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
using ClipSync.Windows.SystemIntegration;
using QRCoder;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;

namespace ClipSync.Windows.UI;

public partial class MainWindow : Window
{
    private const int HistoryPageSize = 100;
    private const int MaxFileItems = FileTransferHistoryStore.DefaultMaxItems;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpRound = 2;

    private readonly HistoryDatabase _historyDb;
    private readonly ObservableCollection<SyncHistoryItem> _history = [];
    private readonly ObservableCollection<FileTransferItem> _files = [];
    private readonly ObservableCollection<DiscoveredLanDevice> _lanDevices = [];
    private readonly ObservableCollection<LobbyRoomDisplayItem> _lobbyRooms = [];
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
    private bool _isClosed;
    private bool _loadingSettingsForm;
    private bool _autoJoiningLobbyRoom;
    private bool _engineRoomSwitching;
    private bool _isLanScanning;
    private string? _engineSwitchBannerText;
    private string? _autoJoinBannerText;
    private int _unreadReceivedFileCount;
    private bool _wasOnFilesTab;

    private bool IsRoomBusy => _engineRoomSwitching || _autoJoiningLobbyRoom;
    public bool IsActivelyViewingFilesTab => IsVisible && WindowState != WindowState.Minimized && IsActive && NavFiles.IsChecked == true;

    public event Action? ReconnectClicked;
    public event Action? TogglePauseClicked;
    public event Action<bool>? SyncEnabledChanged;
    public event Action<AppSettings>? SettingsSaved;
    public event Action<int>? RetentionHoursChanged;
    public event Action<string>? DownloadDirectorySelected;
    public event Action<bool>? RelayEnabledChanged;
    public event Action<bool>? P2pEnabledChanged;
    public event Action<string, string, bool>? CreateRoomCompleted;
    public event Action<string, bool>? DirectJoinRoomRequested;
    public event Action<SavedRoom>? SwitchSavedRoomRequested;
    public event Action<string>? DeleteSavedRoomRequested;
    public event Action<LobbyRoomDisplayItem, string, bool>? JoinLobbyRoomRequested;
    public event Action<LobbyRoomDisplayItem>? RequestLanPairForRoomRequested;
    public event Action<string, string>? CopyPairingTextRequested;
    public event Action<bool>? AutoStartChanged;
    public event Action<bool, string>? QuickPopupConfigChanged;
    public event Action<SyncHistoryItem>? HistoryRecopyRequested;
    public event Action<SyncHistoryItem>? HistoryDeleteRequested;
    public event Action<IReadOnlyList<string>, FileTargetDevice?>? FilesSendRequested;
    public event Action<string>? FileTargetSelected;
    public event Action<string>? FilePauseRequested;
    public event Action<FileTransferItem>? FileResumeRequested;
    public event Action<FileTransferItem>? FileCancelRequested;
    public event Action<string?, string>? FilePartialCleanupRequested;
    public event Action? ScanLanDevicesRequested;
    public event Action<DiscoveredLanDevice>? ConnectLanDeviceRequested;
    public event Action<string>? DisconnectLanDeviceRequested;
    public event Action? CancelOutboundPairRequested;
    public event Action? UpdateActionClicked;
    public event Action<bool>? AutoCheckUpdatesChanged;
    public event Action? AndroidUsbActivateClicked;
    public event Action<int>? UnreadFilesCountChanged;

    public Func<LobbyRoomDisplayItem, string, CancellationToken, Task<RoomLobbyClient.PasswordVerifyResult>>? VerifyLobbyRoomPasswordHandler { get; set; }
    public Func<LobbyRoomDisplayItem, SavedRoom?>? FindMatchingSavedRoomHandler { get; set; }
    public Func<string, CancellationToken, Task<(bool Available, string? ErrorMessage)>>? CheckNewRoomNameAvailableHandler { get; set; }
    public Func<bool, CancellationToken, Task<(int DeletedCount, int KeptPinnedCount, bool Broadcasted)>>? ClearHistoryHandler { get; set; }
    public Func<string>? PickRandomRoomNameHandler { get; set; }

    public MainWindow(AppSettings initialSettings, HistoryDatabase historyDb)
    {
        InitializeComponent();
        ProjectRepoIconButton.ToolTip = $"打开 GitHub 开源项目（{AppUpdateService.RepositoryUrl}）";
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
        LobbyRoomsList.ItemsSource = _lobbyRooms;
        RelayPeersList.ItemsSource = _relayPeers;

        AddHandler(ContextMenuOpeningEvent, new ContextMenuEventHandler(OnAnyContextMenuOpening), true);
        LoadSettingsIntoForm(initialSettings);
        foreach (var field in new[] { DeviceNameBox, RelayUrlBox, RelayTokenBox, CustomStunServersBox, LanWsPortBox, LanUdpPortBox, FileDownloadDirBox })
            field.TextChanged += (_, _) => RefreshSettingsSaveButton();
        foreach (var persistedFile in FileTransferHistoryStore.Load(downloadDir: initialSettings.FileDownloadDir))
        {
            _files.Add(persistedFile);
        }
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

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (NavFiles.IsChecked == true && _unreadReceivedFileCount > 0)
            ClearUnreadFilesBadge();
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
                ? "等待设备连接"
                : snapshot.DetailText;

            PauseButtonLabel.Text = syncEnabled ? "暂停" : "恢复";
            PauseButtonIcon.Text = syncEnabled ? "\uE769" : "\uE768";
            ClipboardPausedBanner.Visibility = syncEnabled ? Visibility.Collapsed : Visibility.Visible;

            var prevLoading = _loadingSettingsForm;
            _loadingSettingsForm = true;
            RoomClipboardSyncCheck.IsChecked = syncEnabled;
            _loadingSettingsForm = prevLoading;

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

    public void AddHistoryItem(SyncHistoryItem item, IReadOnlyList<string>? replacedEventIds = null)
    {
        Dispatcher.Invoke(() =>
        {
            var removedCount = 0;
            if (replacedEventIds is { Count: > 0 })
            {
                var replacedSet = new HashSet<string>(replacedEventIds, StringComparer.Ordinal);
                for (var i = _history.Count - 1; i >= 0; i--)
                {
                    if (replacedSet.Contains(_history[i].EventId))
                    {
                        _history.RemoveAt(i);
                        removedCount++;
                    }
                }
                _totalHistoryCount = Math.Max(0, _totalHistoryCount - replacedEventIds.Count) + 1;
            }
            else
            {
                _totalHistoryCount++;
            }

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

    public void PromoteHistoryItemToTop(string eventId, DateTime newLocalTime)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var isFiltering = !string.IsNullOrWhiteSpace(_historySearchQuery) || _historyKindFilter != "all";
            if (isFiltering)
            {
                _ = ReloadHistoryFromDbAsync();
                return;
            }

            var existingIdx = -1;
            for (var i = 0; i < _history.Count; i++)
            {
                if (string.Equals(_history[i].EventId, eventId, StringComparison.Ordinal))
                {
                    existingIdx = i;
                    break;
                }
            }

            if (existingIdx < 0)
            {
                _ = ReloadHistoryFromDbAsync();
                return;
            }

            var old = _history[existingIdx];
            if (old.IsPinned) return;

            var promoted = new SyncHistoryItem(
                old.EventId,
                newLocalTime,
                old.IsIncoming,
                old.Kind,
                old.Mime,
                old.SenderName,
                old.PreviewText,
                old.ImageFilePath,
                old.ByteSize,
                old.TransportLabel,
                old.StatusLabel,
                old.IsError,
                old.IsPendingBackfill,
                old.HasHtml,
                old.HasRtf,
                old.IsPinned,
                old.PinnedAtUnixMs);

            _history.RemoveAt(existingIdx);
            var insertIdx = 0;
            while (insertIdx < _history.Count && _history[insertIdx].IsPinned)
                insertIdx++;
            _history.Insert(insertIdx, promoted);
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

    public void RemoveHistoryItemFromUi(string eventId)
    {
        if (string.IsNullOrWhiteSpace(eventId)) return;
        Dispatcher.Invoke(() =>
        {
            var removed = false;
            for (var i = _history.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_history[i].EventId, eventId, StringComparison.Ordinal))
                {
                    _history.RemoveAt(i);
                    removed = true;
                }
            }

            if (removed)
            {
                _totalHistoryCount = Math.Max(0, _totalHistoryCount - 1);
                UpdateHistoryEmptyState();
            }
            else if (!string.IsNullOrWhiteSpace(_historySearchQuery) || _historyKindFilter != "all")
            {
                _ = ReloadHistoryFromDbAsync();
            }
        });
    }

    public void ReloadHistoryFromOutside()
    {
        Dispatcher.Invoke(() => _ = ReloadHistoryFromDbAsync());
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
            for (var i = _files.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_files[i].EventId, item.EventId, StringComparison.Ordinal))
                {
                    _files[i].TerminalStateChanged -= OnFileTransferTerminalStateChanged;
                    _files.RemoveAt(i);
                }
            }

            item.TerminalStateChanged += OnFileTransferTerminalStateChanged;
            _files.Insert(0, item);

            while (_files.Count > MaxFileItems)
            {
                var dropIdx = -1;
                for (var i = _files.Count - 1; i >= 0; i--)
                {
                    if (!_files[i].IsInProgress && !_files[i].IsPaused)
                    {
                        dropIdx = i;
                        break;
                    }
                }
                if (dropIdx < 0) dropIdx = _files.Count - 1;
                _files[dropIdx].TerminalStateChanged -= OnFileTransferTerminalStateChanged;
                _files.RemoveAt(dropIdx);
            }

            PersistFileTransfers();
        });
    }

    private void OnFileTransferTerminalStateChanged(FileTransferItem item)
    {
        PersistFileTransfers();
    }

    private void PersistFileTransfers()
    {
        FileTransferHistoryStore.Save(_files);
    }

    public void NotifyIncomingFileReceived(FileTransferItem item)
    {
        Dispatcher.Invoke(() =>
        {
            item.IsUnread = true;
            ShowNotice($"已通过{item.TransportLabel}接收文件 {item.FileName} ({item.SizeLabel})");
            if (!IsActivelyViewingFilesTab)
            {
                _unreadReceivedFileCount++;
                UpdateUnreadFilesIndicator();
            }
        });
    }

    public void OpenFilesTab()
    {
        Dispatcher.Invoke(() =>
        {
            NavFiles.IsChecked = true;
            ClearUnreadFilesBadge();
        });
    }

    private void ClearUnreadFilesBadge()
    {
        if (_unreadReceivedFileCount == 0) return;
        _unreadReceivedFileCount = 0;
        UpdateUnreadFilesIndicator();
    }

    private void UpdateUnreadFilesIndicator()
    {
        if (_unreadReceivedFileCount > 0)
        {
            UnreadFilesText.Text = _unreadReceivedFileCount > 99 ? "+99" : $"+{_unreadReceivedFileCount}";
            UnreadFilesBadge.Visibility = Visibility.Visible;
        }
        else
        {
            UnreadFilesBadge.Visibility = Visibility.Collapsed;
        }
        UnreadFilesCountChanged?.Invoke(_unreadReceivedFileCount);
    }

    public void ShowNotice(string text)
    {
        Dispatcher.Invoke(() => FooterNoticeText.Text = $"{DateTime.Now:HH:mm:ss} · {text}");
    }

    public void UpdateLanDevices(IReadOnlyList<DiscoveredLanDevice> devices)
    {
        Dispatcher.Invoke(() =>
        {
            var sameRoomOnly = devices.Where(d => d.IsConnected || d.IsSameGroup).ToList();
            _lanDevices.Clear();
            foreach (var d in sameRoomOnly)
                _lanDevices.Add(d);

            LanDevicesCountText.Text = $"{_lanDevices.Count} 台";
            var hasDevices = _lanDevices.Count > 0;
            LanDevicesCard.Visibility = hasDevices ? Visibility.Visible : Visibility.Collapsed;
            LanDevicesList.Visibility = hasDevices ? Visibility.Visible : Visibility.Collapsed;
            EmptyLanDevicesState.Visibility = Visibility.Collapsed;
        });
    }

    public void UpdateLobbyRooms(IReadOnlyList<LobbyRoomDisplayItem> rooms, string? relayNotice)
    {
        Dispatcher.Invoke(() =>
        {
            _lobbyRooms.Clear();
            foreach (var r in rooms)
                _lobbyRooms.Add(r);

            LobbyRoomsCountText.Text = $"{_lobbyRooms.Count} 个";
            var hasRooms = _lobbyRooms.Count > 0;
            LobbyRoomsList.Visibility = hasRooms ? Visibility.Visible : Visibility.Collapsed;
            EmptyLobbyRoomsState.Visibility = hasRooms ? Visibility.Collapsed : Visibility.Visible;

            if (!string.IsNullOrWhiteSpace(relayNotice))
            {
                LobbyRelayNoticeText.Text = relayNotice;
                LobbyRelayNoticeBanner.Visibility = Visibility.Visible;
            }
            else
            {
                LobbyRelayNoticeBanner.Visibility = Visibility.Collapsed;
            }
        });
    }

    public void SetLanScanningState(bool scanning)
    {
        Dispatcher.Invoke(() =>
        {
            _isLanScanning = scanning;
            ScanLanButton.IsEnabled = !scanning && !IsRoomBusy;
            ScanLanButtonLabel.Text = scanning ? "刷新中..." : "刷新大厅";
        });
    }

    public void SetRoomSwitchingState(bool switching, string? message = null)
    {
        Dispatcher.Invoke(() =>
        {
            _engineRoomSwitching = switching;
            _engineSwitchBannerText = switching ? (message ?? "正在切换房间，请稍候...") : null;
            ApplyRoomBusyUiState();
        });
    }

    private void ApplyRoomBusyUiState()
    {
        var busy = IsRoomBusy;
        var bannerText = _engineSwitchBannerText ?? _autoJoinBannerText;
        if (busy)
        {
            RoomSwitchingBannerText.Text = string.IsNullOrWhiteSpace(bannerText) ? "正在切换房间，请稍候..." : bannerText;
            RoomSwitchingBanner.Visibility = Visibility.Visible;
        }
        else
        {
            RoomSwitchingBanner.Visibility = Visibility.Collapsed;
        }

        DirectJoinRoomButton.IsEnabled = !busy;
        CreateNewRoomButton.IsEnabled = !busy;
        CopySyncKeyButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(_settings.SyncKey);
        RoomClipboardSyncCheck.IsEnabled = !busy;
        SavedRoomsPanel.IsEnabled = !busy;
        SavedRoomsPanel.Opacity = busy ? 0.55 : 1.0;
        LobbyRoomsList.IsEnabled = !busy;
        LobbyRoomsList.Opacity = busy ? 0.6 : 1.0;
        LanDevicesList.IsEnabled = !busy;
        LanDevicesList.Opacity = busy ? 0.6 : 1.0;
        ScanLanButton.IsEnabled = !busy && !_isLanScanning;
        SelectFilesButton.IsEnabled = !busy;
        SaveSettingsButton.IsEnabled = !busy;
        RelayEnabledCheck.IsEnabled = !busy;
        PauseButton.IsEnabled = !busy;
        ReconnectButton.IsEnabled = !busy;
    }

    private bool GuardNotRoomBusy(string? notice = null)
    {
        if (!IsRoomBusy) return true;
        ShowNotice(notice ?? "正在切换房间，请稍候...");
        return false;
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
        var prevLoading = _loadingSettingsForm;
        _loadingSettingsForm = true;
        try
        {
            if (keyChanged || string.IsNullOrWhiteSpace(SyncKeyBox.Text))
                SyncKeyBox.Text = settings.SyncKey;
            RoomNameText.Text = string.IsNullOrWhiteSpace(settings.RoomName) ? "未命名房间" : settings.RoomName;
            if (settings.RoomVisibleInLobby)
            {
                RoomVisibilityBadge.Background = new SolidColorBrush(MediaColor.FromRgb(0xE6, 0xF8, 0xF3));
                RoomVisibilityText.Foreground = new SolidColorBrush(MediaColor.FromRgb(0x04, 0x78, 0x57));
                RoomVisibilityText.Text = "大厅公开";
                RoomMetaHintText.Text = "其他设备可在大厅看到房间名（仍需密码进入）· 房间属性创建后不可修改";
            }
            else
            {
                RoomVisibilityBadge.Background = new SolidColorBrush(MediaColor.FromRgb(0xE8, 0xED, 0xF5));
                RoomVisibilityText.Foreground = new SolidColorBrush(MediaColor.FromRgb(0x47, 0x55, 0x69));
                RoomVisibilityText.Text = "隐藏房间";
                RoomMetaHintText.Text = "仅可扫码或密码进房 · 房间属性创建后不可修改";
            }
            RoomClipboardSyncCheck.IsChecked = settings.SyncEnabled;
            ClipboardPausedBanner.Visibility = settings.SyncEnabled ? Visibility.Collapsed : Visibility.Visible;
            CopySyncKeyButton.IsEnabled = !IsRoomBusy && !string.IsNullOrWhiteSpace(settings.SyncKey);
        }
        finally
        {
            _loadingSettingsForm = prevLoading;
        }
        RebuildSavedRoomsPanel();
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
                P2pEnabledCheck.IsChecked = settings.P2pEnabled;
                CustomStunServersBox.Text = settings.CustomStunServers;
                LanWsPortBox.Text = settings.LanWsPort.ToString();
                LanUdpPortBox.Text = settings.LanUdpPort.ToString();
                FileDownloadDirBox.Text = settings.FileDownloadDir;
                AutoStartCheck.IsChecked = settings.AutoStart;
                AutoCheckUpdatesCheck.IsChecked = settings.AutoCheckUpdatesOnStartup;
                ApplyRetentionSelection(settings.HistoryRetentionHours);
                ApplyQuickPopupSelection(settings.TakeOverSystemWinV, settings.AlternatePopupShortcut);

                FileDirHintText.Text = $"保存至 {settings.FileDownloadDir}";

                _ = PruneExpiredHistoryAsync();
                UpdateHistoryEmptyState();
            }
            finally
            {
                _loadingSettingsForm = false;
            }
            RefreshSettingsSaveButton();
        });
    }

    public void SetAutoStartChecked(bool enabled)
    {
        _loadingSettingsForm = true;
        try { AutoStartCheck.IsChecked = enabled; }
        finally { _loadingSettingsForm = false; }
    }

    public void UpdateAppUpdateUi(
        string currentVersion,
        bool isInstalledMode,
        string statusText,
        string buttonText,
        bool buttonEnabled,
        bool usePrimaryAccent = false,
        int? progressPercent = null)
    {
        Dispatcher.Invoke(() =>
        {
            AppVersionText.Text = $"v{currentVersion}";
            if (isInstalledMode)
            {
                AppInstallModeBadge.Background = new SolidColorBrush(MediaColor.FromRgb(0xE6, 0xF8, 0xF3));
                AppInstallModeText.Foreground = new SolidColorBrush(MediaColor.FromRgb(0x04, 0x78, 0x57));
                AppInstallModeText.Text = "安装版 · 差量更新";
            }
            else
            {
                AppInstallModeBadge.Background = new SolidColorBrush(MediaColor.FromRgb(0xF1, 0xF5, 0xF9));
                AppInstallModeText.Foreground = new SolidColorBrush(MediaColor.FromRgb(0x47, 0x55, 0x69));
                AppInstallModeText.Text = "便携版";
            }
            UpdateStatusText.Text = statusText;
            UpdateActionButton.Content = buttonText;
            UpdateActionButton.IsEnabled = buttonEnabled;
            UpdateActionButton.Style = (Style)FindResource(usePrimaryAccent ? "PrimaryButton" : "PillButton");
            UpdateActionButton.Height = 32;
            UpdateActionButton.FontSize = 12;
            UpdateActionButton.Padding = new Thickness(13, 0, 13, 0);

            if (progressPercent.HasValue)
            {
                UpdateProgressBar.Visibility = Visibility.Visible;
                UpdateProgressBar.Value = Math.Clamp(progressPercent.Value, 0, 100);
            }
            else
            {
                UpdateProgressBar.Visibility = Visibility.Collapsed;
            }
        });
    }

    private void OnUpdateActionClick(object sender, RoutedEventArgs e) => UpdateActionClicked?.Invoke();

    private void OnAndroidUsbActivateClick(object sender, RoutedEventArgs e) => AndroidUsbActivateClicked?.Invoke();

    public void UpdateAndroidUsbUi(
        string statusText,
        string buttonText,
        bool buttonEnabled,
        bool? isSuccess = null,
        int? progressPercent = null)
    {
        Dispatcher.Invoke(() =>
        {
            AndroidUsbStatusText.Text = statusText;
            AndroidUsbStatusText.Foreground = isSuccess switch
            {
                true => new SolidColorBrush(MediaColor.FromRgb(0x04, 0x78, 0x57)),
                false => new SolidColorBrush(MediaColor.FromRgb(0xDC, 0x26, 0x26)),
                null => (MediaBrush)FindResource("TextMutedBrush")
            };
            AndroidUsbActivateButton.Content = buttonText;
            AndroidUsbActivateButton.IsEnabled = buttonEnabled;
            if (progressPercent.HasValue)
            {
                AndroidUsbProgressBar.Visibility = Visibility.Visible;
                AndroidUsbProgressBar.IsIndeterminate = progressPercent.Value < 0;
                if (progressPercent.Value >= 0)
                    AndroidUsbProgressBar.Value = Math.Clamp(progressPercent.Value, 0, 100);
            }
            else
            {
                AndroidUsbProgressBar.Visibility = Visibility.Collapsed;
            }
        });
    }

    private void OnAutoCheckUpdatesChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingSettingsForm) return;
        var enabled = AutoCheckUpdatesCheck.IsChecked == true;
        AutoCheckUpdatesChanged?.Invoke(enabled);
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

    private void OnRetentionChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _loadingSettingsForm) return;
        var hours = ReadSelectedRetentionHours();
        if (hours == _settings.HistoryRetentionHours) return;
        RetentionHoursChanged?.Invoke(hours);
        UpdateHistoryEmptyState();
        _ = PruneExpiredHistoryAsync();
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
            HistorySubheaderText.Text = $"匹配 {loadedCount}{moreHint} / 共 {totalCount} 条";
            EmptyHistoryIcon.Text = "\uE721";
            EmptyHistoryTitle.Text = "未找到匹配记录";
            EmptyHistorySubtitle.Text = "试试更换关键词或切换类型筛选";
        }
        else
        {
            var retentionLabel = AppSettings.FormatRetentionLabel(_settings.HistoryRetentionHours);
            var pagedNote = _hasMoreHistory ? $"（已加载 {loadedCount}）" : string.Empty;
            HistorySubheaderText.Text = totalCount > 0
                ? $"共 {totalCount} 条{pagedNote} · 保留 {retentionLabel}"
                : $"保留 {retentionLabel}";
            EmptyHistoryIcon.Text = "\uE77F";
            EmptyHistoryTitle.Text = "暂无剪贴板记录";
            EmptyHistorySubtitle.Text = "复制文本或图片后会自动同步到这里";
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
        RefreshSettingsSaveButton();

        PageTitleText.Text = NavClipboard.IsChecked == true
            ? "剪贴板"
            : NavFiles.IsChecked == true
                ? "传文件"
                : NavPairing.IsChecked == true
                    ? "房间"
                    : "设置";

        var onFilesNow = NavFiles.IsChecked == true;
        if (onFilesNow)
        {
            ClearUnreadFilesBadge();
        }
        else if (_wasOnFilesTab)
        {
            foreach (var file in _files)
                file.IsUnread = false;
        }
        _wasOnFilesTab = onFilesNow;

        if (NavPairing.IsChecked == true && !IsRoomBusy)
            ScanLanDevicesRequested?.Invoke();
    }

    private void OnScanLanDevicesClick(object sender, RoutedEventArgs e)
    {
        if (!GuardNotRoomBusy()) return;
        ScanLanDevicesRequested?.Invoke();
    }

    private void OnConnectLanDeviceClick(object sender, RoutedEventArgs e)
    {
        if (!GuardNotRoomBusy()) return;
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
        if (!GuardNotRoomBusy("正在切换房间，请稍后再发送文件")) return;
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
        if (!IsRoomBusy && e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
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
        if (!GuardNotRoomBusy("正在切换房间，请稍后再发送文件"))
        {
            e.Handled = true;
            return;
        }
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is not string[] dropped || dropped.Length == 0) return;

        var pathsCopy = dropped.ToArray();
        NavFiles.IsChecked = true;
        e.Handled = true;
        // 延迟到 OLE Drop 回调返回后再弹出目标设备选择模态框，避免阻塞资源管理器等拖放源进程
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (_allowClose || !IsLoaded) return;
            if (!GuardNotRoomBusy("正在切换房间，请稍后再发送文件")) return;
            DispatchFilesToSend(pathsCopy, promptWhenMultipleTargets: true);
        });
    }

    private void OnFileDropDragEnter(object sender, System.Windows.DragEventArgs e)
    {
        if (IsRoomBusy || !e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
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
        if (!GuardNotRoomBusy("正在切换房间，请稍后再发送文件"))
        {
            e.Handled = true;
            return;
        }
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] dropped && dropped.Length > 0)
        {
            var pathsCopy = dropped.ToArray();
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
            {
                if (_allowClose || !IsLoaded) return;
                if (!GuardNotRoomBusy("正在切换房间，请稍后再发送文件")) return;
                DispatchFilesToSend(pathsCopy, promptWhenMultipleTargets: true);
            });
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
                ? $"当前将经局域网发给 {only.DeviceName}"
                : $"当前将经中转发给 {only.DeviceName}";
            return;
        }

        if (_onlineFileTargets.Count == 0)
        {
            FileTargetSelectorCard.Visibility = Visibility.Collapsed;
            FileDropSubtitleText.Text = "支持多选，优先局域网直连，跨网自动中转";
            return;
        }

        FileTargetSelectorCard.Visibility = Visibility.Visible;
        FileDropSubtitleText.Text = "选择下方目标设备发送";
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
                ? $"将发送 {Path.GetFileName(filesOnly[0])}"
                : $"将发送 {filesOnly.Count} 个文件";
            var picker = new FileTargetPickerWindow(_onlineFileTargets, _selectedFileTargetId, summary);
            if (IsLoaded && IsVisible)
            {
                picker.Owner = this;
                picker.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                picker.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                picker.Topmost = true;
                picker.ShowInTaskbar = true;
            }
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
            ? $"正在发送{targetHint}{Path.GetFileName(filesOnly[0])}..."
            : $"正在发送{targetHint}{filesOnly.Count} 个文件...");
        FilesSendRequested?.Invoke(filesOnly, target);
    }

    private async void OnClearFilesClick(object sender, RoutedEventArgs e)
    {
        var finishedItems = _files.Where(f => !f.IsInProgress && !f.IsPaused).ToList();
        var inProgressItems = _files.Where(f => f.IsInProgress || f.IsPaused).ToList();
        if (finishedItems.Count == 0)
        {
            ShowNotice(inProgressItems.Count > 0
                ? "当前暂无可清空的已完成记录（进行中或已暂停的传输不受影响）"
                : "文件传输记录已经是空的");
            return;
        }

        var inProgressPaths = inProgressItems
            .Where(f => !string.IsNullOrWhiteSpace(f.LocalFilePath))
            .Select(f => f.LocalFilePath.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 仅统计已收到且存在、且未被进行中任务引用的本地文件（绝不删除发出的原文件）
        var candidatePaths = finishedItems
            .Where(f => f.IsIncoming && !f.IsError && !f.IsCancelled && !string.IsNullOrWhiteSpace(f.LocalFilePath))
            .Select(f => f.LocalFilePath.Trim())
            .Where(p => !inProgressPaths.Contains(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var existingReceivedPaths = await Task.Run(() =>
            candidatePaths.Where(File.Exists).ToList()).ConfigureAwait(true);

        var dialog = new ClearFileTransfersWindow(
            finishedItems.Count,
            inProgressItems.Count,
            existingReceivedPaths.Count)
        {
            Owner = this
        };
        if (dialog.ShowDialog() != true)
            return;

        var deleteLocalFiles = dialog.DeleteLocalFiles && existingReceivedPaths.Count > 0;
        var removedCount = 0;
        var removedFinishedItems = new List<FileTransferItem>();
        for (var i = _files.Count - 1; i >= 0; i--)
        {
            if (!_files[i].IsInProgress && !_files[i].IsPaused)
            {
                var item = _files[i];
                item.TerminalStateChanged -= OnFileTransferTerminalStateChanged;
                _files.RemoveAt(i);
                removedFinishedItems.Add(item);
                if (!string.IsNullOrWhiteSpace(item.ResumeKey))
                    FilePartialCleanupRequested?.Invoke(item.ResumeKey, item.EventId);
                removedCount++;
            }
        }

        if (removedCount > 0)
            PersistFileTransfers();
        ClearUnreadFilesBadge();

        if (!deleteLocalFiles)
        {
            ShowNotice($"已清空 {removedCount} 条已完成的文件记录");
            return;
        }

        // 重新基于实际移除项和当前仍在列表中的进行中项计算要删除的已收到文件路径，避免弹窗等待期间新状态变化导致误删
        var stillInProgressPaths = _files
            .Where(f => !string.IsNullOrWhiteSpace(f.LocalFilePath))
            .Select(f => f.LocalFilePath.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var targetDeletePaths = removedFinishedItems
            .Where(f => f.IsIncoming && !f.IsError && !f.IsCancelled && !string.IsNullOrWhiteSpace(f.LocalFilePath))
            .Select(f => f.LocalFilePath.Trim())
            .Where(p => !stillInProgressPaths.Contains(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var (deletedFiles, failedFiles) = await Task.Run(() =>
        {
            var deleted = 0;
            var failed = 0;
            foreach (var path in targetDeletePaths)
            {
                if (!File.Exists(path)) continue;
                try
                {
                    try
                    {
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                            path,
                            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    }
                    catch
                    {
                        if (File.Exists(path))
                            File.Delete(path);
                    }
                    deleted++;
                }
                catch (Exception ex)
                {
                    failed++;
                    AppLogger.Warn("FileHistory", $"Failed to delete local file '{path}' during clear: {ex.Message}", ex);
                }
            }
            return (deleted, failed);
        }).ConfigureAwait(true);

        if (failedFiles > 0)
        {
            ShowNotice(deletedFiles > 0
                ? $"已清空 {removedCount} 条记录，移入回收站 {deletedFiles} 个文件，{failedFiles} 个删除失败"
                : $"已清空 {removedCount} 条记录，但 {failedFiles} 个本地文件删除失败");
        }
        else if (deletedFiles > 0)
        {
            ShowNotice($"已清空 {removedCount} 条记录，并将 {deletedFiles} 个已收到文件移入回收站");
        }
        else
        {
            ShowNotice($"已清空 {removedCount} 条已完成的文件记录");
        }
    }

    private void OnPauseFileTransferClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { Tag: FileTransferItem item }) return;
        FilePauseRequested?.Invoke(item.EventId);
        ShowNotice($"正在暂停传输 {item.FileName}...");
    }

    private void OnResumeFileTransferClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { Tag: FileTransferItem item }) return;
        FileResumeRequested?.Invoke(item);
        ShowNotice($"正在继续传输 {item.FileName}...");
    }

    private void OnCancelFileTransferClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FileTransferItem item }) return;
        FileCancelRequested?.Invoke(item);
        ShowNotice($"正在取消传输 {item.FileName}...");
    }

    private void OnDeleteFileTransferItemClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { Tag: FileTransferItem item }) return;
        if (item.IsInProgress || item.IsPaused) return;

        var canDeleteLocalFile =
            item.IsIncoming &&
            !item.IsError &&
            !item.IsCancelled &&
            !string.IsNullOrWhiteSpace(item.LocalFilePath) &&
            File.Exists(item.LocalFilePath);
        var dialog = new DeleteFileTransferWindow(item, canDeleteLocalFile) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        var deleteLocalFile = dialog.DeleteLocalFile && canDeleteLocalFile;

        item.TerminalStateChanged -= OnFileTransferTerminalStateChanged;
        if (!_files.Remove(item)) return;
        if (!string.IsNullOrWhiteSpace(item.ResumeKey))
            FilePartialCleanupRequested?.Invoke(item.ResumeKey, item.EventId);

        if (item.IsUnread && _unreadReceivedFileCount > 0)
        {
            _unreadReceivedFileCount--;
            UpdateUnreadFilesIndicator();
        }

        PersistFileTransfers();

        if (deleteLocalFile)
        {
            try
            {
                try
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                        item.LocalFilePath,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                }
                catch
                {
                    if (File.Exists(item.LocalFilePath))
                        File.Delete(item.LocalFilePath);
                }

                ShowNotice($"已删除传输记录并移除本地文件：{item.FileName}");
            }
            catch (Exception ex)
            {
                AppLogger.Warn("FileHistory", $"Failed to delete local file '{item.LocalFilePath}': {ex.Message}", ex);
                ShowNotice($"已删除传输记录，但本地文件删除失败：{ex.Message}");
            }
        }
        else
        {
            ShowNotice($"已删除传输记录：{item.FileName}");
        }
    }

    private void OnOpenFileClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FileTransferItem item }) return;
        item.IsUnread = false;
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
        item.IsUnread = false;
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
            DownloadDirectorySelected?.Invoke(dlg.FolderName);
            FileDownloadDirBox.Text = dlg.FolderName;
            FileDirHintText.Text = $"保存至 {dlg.FolderName}";
            RefreshSettingsSaveButton();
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
            var nextUri = PairingUri.Encode(_settings.SyncKey, _settings.EffectiveRelayUrl, _settings.EffectiveRelayToken, lanEndpoint, _settings.RoomName, _settings.RoomVisibleInLobby);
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

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        base.OnClosed(e);
    }

    private void OnReconnectClick(object sender, RoutedEventArgs e)
    {
        if (!GuardNotRoomBusy()) return;
        ReconnectClicked?.Invoke();
    }

    private void OnTogglePauseClick(object sender, RoutedEventArgs e)
    {
        if (!GuardNotRoomBusy()) return;
        TogglePauseClicked?.Invoke();
    }

    private void OnResumeClipboardSyncClick(object sender, RoutedEventArgs e)
    {
        if (!GuardNotRoomBusy()) return;
        SyncEnabledChanged?.Invoke(true);
    }

    private void OnRoomClipboardSyncChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _loadingSettingsForm || RoomClipboardSyncCheck is null) return;
        if (!GuardNotRoomBusy())
        {
            var prev = _loadingSettingsForm;
            _loadingSettingsForm = true;
            RoomClipboardSyncCheck.IsChecked = _settings.SyncEnabled;
            _loadingSettingsForm = prev;
            return;
        }
        SyncEnabledChanged?.Invoke(RoomClipboardSyncCheck.IsChecked == true);
    }

    private void OnCreateNewRoomClick(object sender, RoutedEventArgs e)
    {
        if (!GuardNotRoomBusy()) return;
        var pickName = PickRandomRoomNameHandler ?? RoomNameGenerator.Generate;
        var checkName = CheckNewRoomNameAvailableHandler ?? ((_, _) => Task.FromResult((true, (string?)null)));
        var dialog = new CreateRoomWindow(pickName, checkName) { Owner = this };
        if (dialog.ShowDialog() == true)
            CreateRoomCompleted?.Invoke(dialog.CreatedRoomName, dialog.CreatedPassword, dialog.CreatedVisibleInLobby);
    }

    private void OnDirectJoinRoomClick(object sender, RoutedEventArgs e)
    {
        if (!GuardNotRoomBusy()) return;
        var dialog = new DirectJoinRoomWindow { Owner = this };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.RoomPassword))
            DirectJoinRoomRequested?.Invoke(dialog.RoomPassword, dialog.FilesOnly);
    }

    private async void OnLobbyRoomActionClick(object sender, RoutedEventArgs e)
    {
        if (!GuardNotRoomBusy()) return;
        if (sender is not FrameworkElement { Tag: LobbyRoomDisplayItem room }) return;

        try
        {
            if (room.CanDirectConnectLan && !string.IsNullOrWhiteSpace(room.LanHost) && room.LanWsPort > 0 && !string.IsNullOrWhiteSpace(room.LanDeviceId))
            {
                ConnectLanDeviceRequested?.Invoke(new DiscoveredLanDevice(
                    room.LanDeviceId,
                    room.LanDeviceName ?? room.RoomName,
                    ProtocolConstants.PlatformWindows,
                    room.LanHost,
                    room.LanWsPort,
                    _currentGroupId,
                    IsSameGroup: true,
                    IsConnected: false,
                    DateTimeOffset.UtcNow,
                    room.RoomName,
                    room.PublicRoomId,
                    room.PeerCount));
                return;
            }

            if (VerifyLobbyRoomPasswordHandler is null) return;

            // If this lobby room is already saved locally, silently verify the remembered password and enter directly.
            var remembered = FindMatchingSavedRoomHandler?.Invoke(room);
            string? fallbackError = null;
            if (remembered is not null && !string.IsNullOrWhiteSpace(remembered.SyncKey))
            {
                if (IsRoomBusy) return;
                _autoJoiningLobbyRoom = true;
                _autoJoinBannerText = $"正在验证并进入房间「{room.RoomName}」...";
                ApplyRoomBusyUiState();
                ShowNotice($"正在直接进入已记住的房间「{room.RoomName}」...");
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(13));
                    var verify = await VerifyLobbyRoomPasswordHandler(room, remembered.SyncKey, cts.Token).ConfigureAwait(true);
                    if (_isClosed || _allowClose || !IsLoaded)
                        return;

                    if (verify.Success)
                    {
                        JoinLobbyRoomRequested?.Invoke(room, remembered.SyncKey, false);
                        return;
                    }

                    var err = verify.ErrorMessage ?? "房间密码错误";
                    if (err.Contains("密码错误", StringComparison.Ordinal) || err.Contains("不匹配", StringComparison.Ordinal))
                    {
                        fallbackError = "本地记住的密码已不匹配，请输入新密码";
                    }
                    else if (err.Contains("已关闭", StringComparison.Ordinal) || err.Contains("无人在线", StringComparison.Ordinal))
                    {
                        // This is a room already saved in "我的房间" whose last peer just left — re-enter it directly.
                        SwitchSavedRoomRequested?.Invoke(remembered);
                        return;
                    }
                    else
                    {
                        ShowNotice($"直接进入「{room.RoomName}」失败：{err}");
                        return;
                    }
                }
                catch (Exception ex)
                {
                    if (!_isClosed && !_allowClose)
                        ShowNotice($"直接进入「{room.RoomName}」失败：{ex.Message}");
                    return;
                }
                finally
                {
                    _autoJoiningLobbyRoom = false;
                    _autoJoinBannerText = null;
                    if (!_isClosed && !_allowClose)
                        ApplyRoomBusyUiState();
                }
            }

            if (_isClosed || _allowClose || !IsLoaded || !IsVisible)
                return;

            var dialog = new JoinRoomWindow(room, VerifyLobbyRoomPasswordHandler, fallbackError) { Owner = this };
            if (dialog.ShowDialog() != true) return;

            if (dialog.RequestedLanPairing)
            {
                RequestLanPairForRoomRequested?.Invoke(room);
                return;
            }

            if (!string.IsNullOrWhiteSpace(dialog.VerifiedPassword))
                JoinLobbyRoomRequested?.Invoke(room, dialog.VerifiedPassword, dialog.FilesOnly);
        }
        catch (Exception ex)
        {
            AppLogger.Error("MainWindow", $"OnLobbyRoomActionClick failed: {ex.Message}", ex);
            if (!_isClosed && !_allowClose)
                ShowNotice($"进入房间失败：{ex.Message}");
        }
    }

    private void RebuildSavedRoomsPanel()
    {
        if (SavedRoomsPanel is null || SavedRoomsSection is null) return;
        SavedRoomsPanel.Children.Clear();
        var rooms = _settings.SavedRooms ?? [];
        if (rooms.Count < 2)
        {
            SavedRoomsSection.Visibility = Visibility.Collapsed;
            return;
        }

        SavedRoomsSection.Visibility = Visibility.Visible;
        var currentGid = string.Empty;
        try { currentGid = SyncCrypto.DeriveKeys(_settings.SyncKey).GroupId; } catch { }

        foreach (var saved in rooms)
        {
            var isCurrent = !string.IsNullOrWhiteSpace(currentGid) &&
                            string.Equals(saved.GroupId, currentGid, StringComparison.OrdinalIgnoreCase);

            var row = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (isCurrent)
            {
                row.Children.Add(new TextBlock
                {
                    Text = "\uE73E",
                    FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 10,
                    Foreground = new SolidColorBrush(MediaColor.FromRgb(4, 120, 87)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 5, 0)
                });
            }

            row.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(saved.RoomName) ? "未命名房间" : saved.RoomName,
                FontSize = 12,
                FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Medium,
                Foreground = new SolidColorBrush(isCurrent
                    ? MediaColor.FromRgb(4, 120, 87)
                    : MediaColor.FromRgb(30, 41, 59)),
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 140,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            if (!isCurrent)
            {
                var delBtn = new System.Windows.Controls.Button
                {
                    Content = "\uE711",
                    FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 8.5,
                    Foreground = new SolidColorBrush(MediaColor.FromRgb(148, 163, 184)),
                    Background = System.Windows.Media.Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(4, 0, 0, 0),
                    Margin = new Thickness(4, 0, 0, 0),
                    Cursor = System.Windows.Input.Cursors.Hand,
                    ToolTip = "从常用房间移除",
                    FocusVisualStyle = null
                };
                var delTpl = new ControlTemplate(typeof(System.Windows.Controls.Button));
                delTpl.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));
                delBtn.Template = delTpl;
                var gidToDelete = saved.GroupId;
                delBtn.Click += (_, args) =>
                {
                    args.Handled = true;
                    if (!GuardNotRoomBusy()) return;
                    DeleteSavedRoomRequested?.Invoke(gidToDelete);
                };
                row.Children.Add(delBtn);
            }

            var chipBorder = new Border
            {
                Background = new SolidColorBrush(isCurrent
                    ? MediaColor.FromRgb(230, 248, 243)
                    : MediaColor.FromRgb(248, 250, 252)),
                BorderBrush = new SolidColorBrush(isCurrent
                    ? MediaColor.FromRgb(0, 179, 134)
                    : MediaColor.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(isCurrent ? 1.2 : 1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 5, isCurrent ? 10 : 8, 5),
                Child = row
            };

            var chipBtn = new System.Windows.Controls.Button
            {
                Content = chipBorder,
                Margin = new Thickness(0, 2, 6, 4),
                Padding = new Thickness(0),
                Background = System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = isCurrent ? System.Windows.Input.Cursors.Arrow : System.Windows.Input.Cursors.Hand,
                FocusVisualStyle = null
            };
            var chipTpl = new ControlTemplate(typeof(System.Windows.Controls.Button));
            chipTpl.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));
            chipBtn.Template = chipTpl;
            if (!isCurrent)
            {
                var targetRoom = saved;
                chipBtn.Click += (_, _) =>
                {
                    if (!GuardNotRoomBusy()) return;
                    SwitchSavedRoomRequested?.Invoke(targetRoom);
                };
            }
            SavedRoomsPanel.Children.Add(chipBtn);
        }
    }

    private async void OnClearHistoryClick(object sender, RoutedEventArgs e)
    {
        var (unpinnedCount, totalCount) = await Task.Run(() =>
            (_historyDb.GetUnpinnedCount(), _historyDb.GetTotalCount())).ConfigureAwait(true);
        if (unpinnedCount <= 0)
        {
            ShowNotice(totalCount > 0
                ? $"当前没有可清空的未置顶记录（共有 {totalCount} 条置顶）"
                : "剪贴板历史已经是空的");
            return;
        }

        var pinnedCount = Math.Max(0, totalCount - unpinnedCount);
        var dialog = new ClearHistoryWindow(unpinnedCount, pinnedCount) { Owner = this };
        if (dialog.ShowDialog() != true)
            return;

        var syncToPeers = dialog.SyncToPeers;
        int keptPinned;
        bool broadcasted = false;
        if (ClearHistoryHandler is not null)
        {
            (_, keptPinned, broadcasted) = await ClearHistoryHandler(syncToPeers, CancellationToken.None).ConfigureAwait(true);
        }
        else
        {
            keptPinned = await Task.Run(() =>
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
        }

        await ReloadHistoryFromDbAsync().ConfigureAwait(true);
        if (broadcasted)
        {
            ShowNotice(keptPinned == 0
                ? "已清空剪贴板历史并同步移除同房在线设备对应记录"
                : $"已清空未置顶记录并同步至同房在线设备（保留 {keptPinned} 条置顶）");
        }
        else
        {
            ShowNotice(keptPinned == 0
                ? "已清空剪贴板历史与缓存图片"
                : $"已清空未置顶记录（保留 {keptPinned} 条置顶）");
        }
    }

    private void OnPinHistoryItemClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { Tag: SyncHistoryItem item })
            TogglePinItem(item);
    }

    private void OnDeleteHistoryItemClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { Tag: SyncHistoryItem item }) return;

        if (item.IsPinned)
        {
            var confirmed = ConfirmDialogWindow.Confirm(
                owner: this,
                title: "确认删除置顶记录",
                subtitle: "该记录已置顶，请确认是否删除",
                message: "删除后将同时从当前房间内其他在线设备移除，无法撤销。",
                confirmText: "删除",
                cancelText: "取消",
                tone: ConfirmDialogTone.Danger);
            if (!confirmed)
                return;
        }

        HistoryDeleteRequested?.Invoke(item);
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

    private void OnCopySyncKeyClick(object sender, RoutedEventArgs e)
    {
        if (!GuardNotRoomBusy()) return;
        if (string.IsNullOrWhiteSpace(_settings.SyncKey)) return;
        CopyPairingTextRequested?.Invoke(_settings.SyncKey, "已复制房间密码");
    }

    private void OnCopyGroupIdClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentGroupId)) return;
        CopyPairingTextRequested?.Invoke(_currentGroupId, "已复制组 ID");
    }

    private void OnCopyLanEndpointClick(object sender, RoutedEventArgs e)
    {
        var ep = LanEndpointText.Text?.Trim();
        if (string.IsNullOrWhiteSpace(ep) || ep == "-" || ep.StartsWith("未检测", StringComparison.Ordinal)) return;
        CopyPairingTextRequested?.Invoke(ep, $"已复制局域网直连入口：{ep}");
    }

    private void OnOpenProjectRepoClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(AppUpdateService.RepositoryUrl) { UseShellExecute = true });
            ShowNotice("已在浏览器中打开 GitHub 开源项目");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MainWindow", $"Failed to open repository URL: {ex.Message}", ex);
            ShowNotice($"打开浏览器失败，请手动访问：{AppUpdateService.RepositoryUrl}");
        }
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
            AltShortcutCtrlAltVBtn is null ||
            AltShortcutCtrlShiftVBtn is null)
            return;

        var takeOverWinV = TakeOverWinVCheck.IsChecked == true;
        var altShortcut = ReadSelectedAlternateShortcut();
        AlternateShortcutPanel.Visibility = takeOverWinV ? Visibility.Collapsed : Visibility.Visible;
        QuickPopupConfigChanged?.Invoke(takeOverWinV, altShortcut);
    }

    private void OnRelayEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (RelayConfigPanel is null) return;
        var enabled = RelayEnabledCheck.IsChecked == true;
        RelayConfigPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        UpdateRelayUrlPreview();
        if (!IsInitialized || _loadingSettingsForm) return;
        if (enabled != _settings.RelayEnabled)
            RelayEnabledChanged?.Invoke(enabled);
        RefreshSettingsSaveButton();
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
            RelayUrlPreviewText.Text = "填写域名或 IP:端口后，点右上角「保存」连接";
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

    private void OnToggleRelaySettingsClick(object sender, RoutedEventArgs e)
    {
        SetRelaySettingsExpanded(RelayBodyPanel.Visibility != Visibility.Visible);
    }

    private void SetRelaySettingsExpanded(bool expanded)
    {
        if (RelayBodyPanel is null || RelayChevronIcon is null) return;
        RelayBodyPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        RelayChevronIcon.Text = expanded ? "\uE70E" : "\uE70D";
    }

    private void OnToggleAdvancedSettingsClick(object sender, RoutedEventArgs e)
    {
        var show = AdvancedSettingsPanel.Visibility != Visibility.Visible;
        AdvancedSettingsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        AdvancedChevronIcon.Text = show ? "\uE70E" : "\uE70D";
    }

    private void OnP2pSettingChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _loadingSettingsForm || P2pEnabledCheck is null) return;
        var enabled = P2pEnabledCheck.IsChecked == true;
        if (enabled != _settings.P2pEnabled)
            P2pEnabledChanged?.Invoke(enabled);
        RefreshSettingsSaveButton();
    }

    private bool RelayInputsChanged => _settings.RelayEnabled &&
        (RelayUrlBox.Text.Trim() != _settings.RelayUrl ||
         RelayTokenBox.Text.Trim() != _settings.RelayToken);

    private void RefreshSettingsSaveButton()
    {
        if (!IsInitialized || _loadingSettingsForm) return;
        var changed = NavSettings.IsChecked == true &&
            (DeviceNameBox.Text.Trim() != _settings.DeviceName ||
             FileDownloadDirBox.Text.Trim() != _settings.FileDownloadDir ||
             LanWsPortBox.Text.Trim() != _settings.LanWsPort.ToString() ||
             LanUdpPortBox.Text.Trim() != _settings.LanUdpPort.ToString() ||
             CustomStunServersBox.Text.Trim() != _settings.CustomStunServers ||
             RelayInputsChanged);
        SaveSettingsButton.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSaveSettingsClick(object sender, RoutedEventArgs e)
    {
        if (!GuardNotRoomBusy("正在切换房间，请稍后再保存设置")) return;
        var relayUrl = RelayUrlBox.Text.Trim();
        if (RelayInputsChanged && !RelayUrlNormalizer.TryNormalize(relayUrl, out _, out var relayErr))
        {
            SetRelaySettingsExpanded(true);
            RelayUrlBox.Focus();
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

        var updated = _settings.Clone();
        updated.DeviceName = string.IsNullOrWhiteSpace(DeviceNameBox.Text) ? Environment.MachineName : DeviceNameBox.Text.Trim();
        if (updated.RelayEnabled)
        {
            updated.RelayUrl = relayUrl;
            updated.RelayToken = RelayTokenBox.Text.Trim();
        }
        updated.CustomStunServers = CustomStunServersBox.Text.Trim();
        updated.LanWsPort = wsPort;
        updated.LanUdpPort = udpPort;
        updated.FileDownloadDir = downloadDir;
        SettingsSaved?.Invoke(updated);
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
