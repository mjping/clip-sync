using System.Windows;
using ClipSync.Protocol.Sync;
using ClipSync.Protocol.Wire;
using ClipSync.Windows.Clipboard;
using ClipSync.Windows.Network;
using ClipSync.Windows.Storage;
using ClipSync.Windows.SystemIntegration;
using ClipSync.Windows.UI;

namespace ClipSync.Windows;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private AppSettings _settings = null!;
    private HistoryDatabase _historyDb = null!;
    private LoopGuard _loopGuard = null!;
    private Win32ClipboardMonitor? _clipboardMonitor;
    private HybridSyncEngine? _syncEngine;
    private MainWindow? _mainWindow;
    private QuickClipboardWindow? _quickPopup;
    private GlobalShortcutHost? _shortcutHost;
    private TrayIconHost? _trayIcon;
    private CancellationTokenSource? _outboundPairCts;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppLogger.Initialize();
        DispatcherUnhandledException += (_, args) =>
        {
            AppLogger.Error("Crash", "Unhandled WPF dispatcher exception", args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            AppLogger.Error("Crash", $"Unhandled AppDomain exception (terminating={args.IsTerminating})", args.ExceptionObject as Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLogger.Error("Crash", "Unobserved task exception", args.Exception);
        };

        _singleInstanceMutex = new Mutex(true, @"Local\ClipSync_Windows_SingleInstance", out var createdNew);
        if (!createdNew)
        {
            AppLogger.Info("App", "Second instance detected; exiting.");
            System.Windows.MessageBox.Show("ClipSync 已在系统托盘运行中。", "ClipSync", MessageBoxButton.OK, MessageBoxImage.Information);
            AppLogger.Shutdown();
            Shutdown();
            return;
        }

        _settings = AppSettingsStore.LoadOrCreate();
        var regAutoStart = AutoStartHelper.IsEnabled();
        if (_settings.AutoStart)
        {
            // Keep registry startup entry in sync with current executable path
            AutoStartHelper.SetEnabled(true);
        }
        else if (regAutoStart)
        {
            _settings.AutoStart = true;
            AppSettingsStore.Save(_settings);
        }
        _historyDb = new HistoryDatabase(AppSettingsStore.HistoryDbPath);
        var migrated = _historyDb.MigrateFromLegacyJsonIfNeeded(AppSettingsStore.LegacyHistoryJsonPath, _settings.HistoryRetentionHours);
        if (migrated > 0)
            AppLogger.Info("History", $"Migrated {migrated} history items from legacy JSON to SQLite (fts={_historyDb.FtsMode}).");
        _historyDb.PruneExpired(_settings.HistoryRetentionHours);
        ImageCacheHelper.PruneExpiredImages(_settings.HistoryRetentionHours, _historyDb.GetAllActiveImagePaths());

        _loopGuard = new LoopGuard(windowMs: 1_200);

        _mainWindow = new MainWindow(_settings, _historyDb);
        _mainWindow.ReconnectClicked += () => _syncEngine?.TriggerReconnectNow();
        _mainWindow.TogglePauseClicked += TogglePause;
        _mainWindow.SyncEnabledChanged += SetSyncEnabled;
        _mainWindow.SettingsSaved += OnSettingsSaved;
        _mainWindow.CreateRoomCompleted += OnCreateRoomCompleted;
        _mainWindow.DirectJoinRoomRequested += OnDirectJoinRoomRequested;
        _mainWindow.SwitchSavedRoomRequested += OnSwitchSavedRoomRequested;
        _mainWindow.DeleteSavedRoomRequested += OnDeleteSavedRoomRequested;
        _mainWindow.JoinLobbyRoomRequested += OnJoinLobbyRoomRequested;
        _mainWindow.UpdateRoomMetaHandler = HandleUpdateRoomMetaAsync;
        _mainWindow.CheckNewRoomNameAvailableHandler = (name, ct) =>
            _syncEngine is not null
                ? _syncEngine.CheckNewRoomNameAvailableAsync(name, _settings.SavedRooms, ct)
                : Task.FromResult((true, (string?)null));
        _mainWindow.PickRandomRoomNameHandler = () =>
            _syncEngine?.PickUniqueRandomRoomName(_settings.SavedRooms) ?? RoomNameGenerator.Generate();
        _mainWindow.RequestLanPairForRoomRequested += room =>
        {
            if (string.IsNullOrWhiteSpace(room.LanHost) || room.LanWsPort <= 0 || string.IsNullOrWhiteSpace(room.LanDeviceId)) return;
            var dev = new DiscoveredLanDevice(
                room.LanDeviceId,
                room.LanDeviceName ?? room.RoomName,
                ProtocolConstants.PlatformWindows,
                room.LanHost,
                room.LanWsPort,
                string.Empty,
                IsSameGroup: false,
                IsConnected: false,
                DateTimeOffset.UtcNow,
                room.RoomName,
                room.PublicRoomId,
                room.PeerCount);
            _ = ConnectOrPairLanDeviceAsync(dev);
        };
        _mainWindow.VerifyLobbyRoomPasswordHandler = (room, pwd, ct) =>
            _syncEngine is not null
                ? _syncEngine.VerifyLobbyRoomPasswordAsync(room, pwd, ct)
                : Task.FromResult(new RoomLobbyClient.PasswordVerifyResult(false, "同步引擎未就绪"));
        _mainWindow.FindMatchingSavedRoomHandler = room =>
            _syncEngine?.FindMatchingSavedRoom(room, _settings.SavedRooms);
        _mainWindow.CopyPairingTextRequested += CopyPairingTextLocally;
        _mainWindow.AutoStartChanged += OnAutoStartChanged;
        _mainWindow.QuickPopupConfigChanged += OnQuickPopupConfigChanged;
        _mainWindow.HistoryRecopyRequested += OnHistoryRecopyRequested;
        _mainWindow.FilesSendRequested += (paths, target) => _ = SendFilesAsync(paths, target);
        _mainWindow.FileTargetSelected += deviceId =>
        {
            if (string.Equals(_settings.LastFileTargetDeviceId, deviceId, StringComparison.Ordinal)) return;
            _settings.LastFileTargetDeviceId = deviceId;
            AppSettingsStore.Save(_settings);
        };
        _mainWindow.FileCancelRequested += transferId => _syncEngine?.CancelFileTransfer(transferId);
        _mainWindow.ScanLanDevicesRequested += () => _ = RefreshLobbyRoomsAsync();
        _mainWindow.ConnectLanDeviceRequested += device => _ = ConnectOrPairLanDeviceAsync(device);
        _mainWindow.DisconnectLanDeviceRequested += deviceId => _ = DisconnectLanDeviceAsync(deviceId);
        _mainWindow.CancelOutboundPairRequested += () => _outboundPairCts?.Cancel();

        _quickPopup = new QuickClipboardWindow(_historyDb, _settings.QuickPopupLeft, _settings.QuickPopupTop);
        _quickPopup.PasteRequested += (item, targetHwnd) => _ = PasteFromQuickPopupAsync(item, targetHwnd);
        _quickPopup.TogglePinRequested += item => _mainWindow.TogglePinItem(item);
        _quickPopup.PositionChanged += (left, top) =>
        {
            _settings.QuickPopupLeft = left;
            _settings.QuickPopupTop = top;
            AppSettingsStore.Save(_settings);
        };

        _shortcutHost = new GlobalShortcutHost(Dispatcher);
        _shortcutHost.Triggered += () =>
        {
            var label = _shortcutHost.ActiveShortcutLabel;
            if (string.IsNullOrWhiteSpace(label))
                label = AppSettings.FormatActiveShortcutLabel(_settings.TakeOverSystemWinV, _settings.AlternatePopupShortcut);
            _quickPopup?.ToggleOrShow(label);
        };
        _ = ApplyInitialShortcutAsync();

        _trayIcon = new TrayIconHost(_settings.AutoStart);
        _trayIcon.OpenRequested += ShowMainWindow;
        _trayIcon.TogglePauseRequested += TogglePause;
        _trayIcon.ReconnectRequested += () => _syncEngine?.TriggerReconnectNow();
        _trayIcon.AutoStartToggled += enabled => OnAutoStartChanged(enabled, reloadForm: true);
        _trayIcon.ExitRequested += () => _ = ShutdownCleanlyAsync();

        _clipboardMonitor = new Win32ClipboardMonitor(Dispatcher, _loopGuard);
        _clipboardMonitor.ClipboardCaptured += captured =>
        {
            if (_syncEngine is not null)
                _ = _syncEngine.PublishLocalCaptureAsync(captured);
        };
        _clipboardMonitor.ClipboardWarning += msg => _mainWindow.ShowNotice(msg);
        _clipboardMonitor.Start();

        StartSyncEngine(_settings);

        var startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
            ShowMainWindow();
    }

    private void StartSyncEngine(AppSettings settings)
    {
        var engine = new HybridSyncEngine(settings, _historyDb, HandlePairApprovalAsync, () => _settings.SavedRooms);
        engine.StatusChanged += snapshot =>
        {
            Dispatcher.Invoke(() =>
            {
                _mainWindow?.UpdateStatus(snapshot, engine.SyncEnabled);
                _trayIcon?.UpdateStatus(snapshot, engine.SyncEnabled, _settings.AutoStart);
            });
        };
        engine.DiscoveredDevicesChanged += devices => _mainWindow?.UpdateLanDevices(devices);
        engine.LobbyRoomsChanged += (rooms, notice) => _mainWindow?.UpdateLobbyRooms(rooms, notice);
        engine.RelayPublicRoomIdAssigned += pubId =>
        {
            Dispatcher.Invoke(() =>
            {
                if (_settings.UpdateCurrentRoomPublicId(pubId))
                    AppSettingsStore.Save(_settings);
            });
        };
        engine.RoomMetaSynced += (syncedName, syncedVisible) =>
        {
            Dispatcher.Invoke(() =>
            {
                if (string.Equals(_settings.RoomName, syncedName, StringComparison.Ordinal) &&
                    _settings.RoomVisibleInLobby == syncedVisible)
                    return;
                _settings.RoomName = RoomNameGenerator.Normalize(syncedName, _settings.RoomName);
                _settings.RoomVisibleInLobby = syncedVisible;
                _settings.UpsertCurrentRoomIntoSaved();
                AppSettingsStore.Save(_settings);
                _mainWindow?.LoadPairingSettings(_settings);
            });
        };
        engine.HistoryAdded += (item, replacedIds) => _mainWindow?.AddHistoryItem(item, replacedIds);
        engine.HistoryStatusUpdated += (id, transport, status, isError, isPending) =>
            _mainWindow?.ApplyHistoryStatusUpdate(id, transport, status, isError, isPending);
        engine.FileTransferAdded += item => _mainWindow?.AddFileTransferItem(item);
        engine.RemoteFileReceived += item =>
            _mainWindow?.ShowNotice($"已通过{item.TransportLabel}接收文件 {item.FileName} ({item.SizeLabel})");
        engine.RemoteClipboardArrived += (payload, transport) =>
        {
            if (_clipboardMonitor is not null)
                _ = _clipboardMonitor.ApplyRemotePayloadAsync(payload);
            _mainWindow?.ShowNotice($"已同步来自 {payload.SenderName} 的{(payload.Kind == "image" ? "图片" : "文本")}（{transport}）");
        };

        _syncEngine = engine;
        engine.Start();
        _mainWindow?.UpdateLanDevices(engine.GetDiscoveredDevicesSnapshot());
        _mainWindow?.UpdateLobbyRooms(engine.GetLobbyRoomsSnapshot(), engine.RelayLobbyNotice);
    }

    private async Task<bool> HandlePairApprovalAsync(PairApprovalRequest request, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        PairApprovalWindow? dialog = null;

        await Dispatcher.InvokeAsync(() =>
        {
            dialog = new PairApprovalWindow(request);
            dialog.Closed += (_, _) => tcs.TrySetResult(dialog.Approved);
            dialog.Show();
            dialog.Activate();
        });

        using var reg = ct.Register(() =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (dialog is { IsVisible: true })
                    dialog.Close();
            });
            tcs.TrySetCanceled(ct);
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task RefreshLobbyRoomsAsync()
    {
        if (_syncEngine is null) return;
        _mainWindow?.SetLanScanningState(true);
        try
        {
            await _syncEngine.RefreshLobbyRoomsAsync().ConfigureAwait(true);
        }
        finally
        {
            _mainWindow?.SetLanScanningState(false);
        }
    }

    private async Task ConnectOrPairLanDeviceAsync(DiscoveredLanDevice device)
    {
        if (_syncEngine is null) return;
        if (device.WsPort <= 0)
        {
            _mainWindow?.ShowNotice($"请在 {device.DeviceName} 手机端选择本电脑进行连接");
            return;
        }

        if (device.IsSameGroup)
        {
            _syncEngine.ConnectOutboundLanPeer(device.DeviceId, device.Host, device.WsPort);
            _mainWindow?.ShowNotice($"正在直连 {device.DeviceName} ({device.Endpoint})...");
            return;
        }

        _outboundPairCts?.Cancel();
        _outboundPairCts?.Dispose();
        _outboundPairCts = new CancellationTokenSource();
        var ct = _outboundPairCts.Token;

        _mainWindow?.ShowOutboundPairBanner($"正在向 {device.DeviceName} ({device.Endpoint}) 发起安全配对请求...");
        try
        {
            var secrets = await LanPairingClient.PairWithHostAsync(
                device.Host,
                device.WsPort,
                _settings.DeviceId,
                _settings.DeviceName,
                (sasCode, serverName) =>
                {
                    var formatted = sasCode.Length == 6 ? $"{sasCode[..3]} {sasCode[3..]}" : sasCode;
                    _mainWindow?.ShowOutboundPairBanner($"等待「{serverName}」确认配对 · 核对码 {formatted}");
                },
                ct).ConfigureAwait(true);

            _mainWindow?.ShowOutboundPairBanner(null);

            var incomingRelayUrl = secrets.RelayUrl?.Trim() ?? string.Empty;
            var updated = _settings.WithSyncKey(
                secrets.SyncKey,
                roomName: string.IsNullOrWhiteSpace(secrets.RoomName) ? device.RoomName : secrets.RoomName);
            updated.RelayEnabled = !string.IsNullOrWhiteSpace(incomingRelayUrl);
            updated.RelayUrl = string.IsNullOrWhiteSpace(incomingRelayUrl) ? _settings.RelayUrl : incomingRelayUrl;
            updated.RelayToken = string.IsNullOrWhiteSpace(secrets.RelayToken) ? _settings.RelayToken : secrets.RelayToken;

            _settings = updated;
            AppSettingsStore.Save(_settings);
            _mainWindow?.LoadSettingsIntoForm(_settings);

            await RestartSyncEngineAsync().ConfigureAwait(true);
            _syncEngine?.ConnectOutboundLanPeer(device.DeviceId, device.Host, device.WsPort);
            _mainWindow?.ShowNotice($"已与 {device.DeviceName} 配对成功并建立连接");
        }
        catch (OperationCanceledException)
        {
            _mainWindow?.ShowOutboundPairBanner(null);
            _mainWindow?.ShowNotice("已取消配对请求");
        }
        catch (Exception ex)
        {
            _mainWindow?.ShowOutboundPairBanner(null);
            _mainWindow?.ShowNotice($"配对失败: {ex.Message}");
        }
    }

    private async Task DisconnectLanDeviceAsync(string deviceId)
    {
        if (_syncEngine is null) return;
        await _syncEngine.DisconnectLanDeviceAsync(deviceId).ConfigureAwait(true);
        _mainWindow?.ShowNotice("已断开该局域网设备连接");
    }

    private async Task ApplyInitialShortcutAsync()
    {
        if (_shortcutHost is null) return;
        var res = await _shortcutHost.ApplyConfigurationAsync(
            _settings.TakeOverSystemWinV,
            _settings.AlternatePopupShortcut,
            allowExplorerRestart: false).ConfigureAwait(true);

        if (res.ErrorMessage is not null)
            _mainWindow?.ShowNotice(res.ErrorMessage);
    }

    private void OnAutoStartChanged(bool enabled) => OnAutoStartChanged(enabled, reloadForm: false);

    private void OnAutoStartChanged(bool enabled, bool reloadForm)
    {
        _settings.AutoStart = enabled;
        var ok = AutoStartHelper.SetEnabled(enabled);
        AppSettingsStore.Save(_settings);
        _trayIcon?.SetAutoStart(enabled);
        if (reloadForm)
            _mainWindow?.LoadSettingsIntoForm(_settings);

        _mainWindow?.ShowNotice(ok
            ? (enabled ? "已开启随 Windows 开机自启" : "已关闭随 Windows 开机自启")
            : "设置开机自启失败，请检查系统权限");
    }

    private async void OnQuickPopupConfigChanged(bool takeOverWinV, string alternateShortcut)
    {
        if (_shortcutHost is null) return;
        var normalizedAlt = AppSettings.NormalizeAlternateShortcut(alternateShortcut);

        var needsExplorerRestart =
            (takeOverWinV && !GlobalShortcutHost.IsWinVDisabledInRegistry()) ||
            (!takeOverWinV && GlobalShortcutHost.IsWinVDisabledInRegistry());

        _settings.TakeOverSystemWinV = takeOverWinV;
        _settings.AlternatePopupShortcut = normalizedAlt;
        AppSettingsStore.Save(_settings);

        _mainWindow?.SetQuickPopupControlsEnabled(false);
        if (needsExplorerRestart)
        {
            _mainWindow?.ShowNotice(takeOverWinV
                ? "正在切换为 ClipSync 接管 Win + V（任务栏会短暂刷新）..."
                : "正在恢复系统原生 Win + V（任务栏会短暂刷新）...");
        }

        try
        {
            var res = await _shortcutHost.ApplyConfigurationAsync(
                takeOverWinV,
                normalizedAlt,
                allowExplorerRestart: true,
                onExplorerRestarted: () => Dispatcher.Invoke(() => _trayIcon?.RefreshAfterExplorerRestart())).ConfigureAwait(true);

            if (res.ErrorMessage is not null)
            {
                _mainWindow?.ShowNotice(res.ErrorMessage);
            }
            else if (takeOverWinV)
            {
                _mainWindow?.ShowNotice("已接管 Win + V 快捷键");
            }
            else
            {
                var restoredNote = res.ExplorerRestarted ? "系统原生 Win + V 已恢复，" : string.Empty;
                _mainWindow?.ShowNotice($"{restoredNote}快捷浮窗快捷键已设为 {res.ActiveLabel}");
            }
        }
        finally
        {
            _mainWindow?.SetQuickPopupControlsEnabled(true);
        }
    }

    private async Task PasteFromQuickPopupAsync(SyncHistoryItem item, IntPtr targetHwnd)
    {
        if (_clipboardMonitor is null) return;
        var body = await Task.Run(() => _historyDb.GetBody(item.EventId)).ConfigureAwait(false);
        var ok = await _clipboardMonitor.CopyLocalHistoryAsync(
            item.Kind,
            item.Mime,
            body?.FullText ?? item.PreviewText,
            body?.HtmlContent,
            body?.RtfContent,
            item.ImageFilePath).ConfigureAwait(false);
        if (!ok) return;

        if (!item.IsPinned)
        {
            var now = DateTimeOffset.UtcNow;
            if (await Task.Run(() => _historyDb.TouchToTop(item.EventId, now.ToUnixTimeMilliseconds())).ConfigureAwait(false))
                _mainWindow?.PromoteHistoryItemToTop(item.EventId, now.LocalDateTime);
        }

        await GlobalShortcutHost.PasteIntoWindowAsync(targetHwnd).ConfigureAwait(false);
    }

    private async void OnSettingsSaved(AppSettings updated)
    {
        var shortcutChanged =
            updated.TakeOverSystemWinV != _settings.TakeOverSystemWinV ||
            !string.Equals(updated.AlternatePopupShortcut, _settings.AlternatePopupShortcut, StringComparison.OrdinalIgnoreCase);

        AppLogger.Info("App", $"Settings saved: device={updated.DeviceId}, lanWsPort={updated.LanWsPort}, lanUdpPort={updated.LanUdpPort}, relayEnabled={updated.RelayEnabled}, relayConfigured={!string.IsNullOrWhiteSpace(updated.EffectiveRelayUrl)}, takeOverWinV={updated.TakeOverSystemWinV}, altShortcut={updated.AlternatePopupShortcut}");
        _settings = updated;
        AutoStartHelper.SetEnabled(_settings.AutoStart);
        AppSettingsStore.Save(_settings);
        _trayIcon?.SetAutoStart(_settings.AutoStart);
        _mainWindow?.LoadSettingsIntoForm(_settings);

        if (shortcutChanged && _shortcutHost is not null)
        {
            var res = await _shortcutHost.ApplyConfigurationAsync(
                _settings.TakeOverSystemWinV,
                _settings.AlternatePopupShortcut,
                allowExplorerRestart: true,
                onExplorerRestarted: () => Dispatcher.Invoke(() => _trayIcon?.RefreshAfterExplorerRestart())).ConfigureAwait(true);
            if (res.ErrorMessage is not null)
                _mainWindow?.ShowNotice(res.ErrorMessage);
        }

        await RestartSyncEngineAsync().ConfigureAwait(true);
    }

    private async Task<HybridSyncEngine.RoomMetaUpdateResult> HandleUpdateRoomMetaAsync(
        string roomName,
        bool visibleInLobby,
        CancellationToken ct)
    {
        var normalized = RoomNameGenerator.Normalize(roomName, string.Empty);
        if (string.IsNullOrWhiteSpace(normalized))
            return new HybridSyncEngine.RoomMetaUpdateResult(false, _settings.RoomName, _settings.RoomVisibleInLobby, "房间名不能为空");

        // Prevent duplicate names inside local SavedRooms (excluding current room)
        var currentGid = string.Empty;
        try { currentGid = ClipSync.Protocol.Crypto.SyncCrypto.DeriveKeys(_settings.SyncKey).GroupId; } catch { }
        if (_settings.SavedRooms.Any(r =>
                !string.Equals(r.GroupId, currentGid, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.RoomName?.Trim(), normalized, StringComparison.OrdinalIgnoreCase)))
        {
            return new HybridSyncEngine.RoomMetaUpdateResult(
                false,
                _settings.RoomName,
                _settings.RoomVisibleInLobby,
                $"「我的房间」中已存在同名房间「{normalized}」，请换一个名称");
        }

        if (_syncEngine is not null)
        {
            var res = await _syncEngine.UpdateRoomMetaAsync(normalized, visibleInLobby, ct).ConfigureAwait(true);
            if (!res.Ok)
                return res;
            normalized = res.RoomName;
            visibleInLobby = res.VisibleInLobby;
        }

        var nameChanged = !string.Equals(_settings.RoomName, normalized, StringComparison.Ordinal);
        _settings.RoomName = normalized;
        _settings.RoomVisibleInLobby = visibleInLobby;
        _settings.UpsertCurrentRoomIntoSaved();
        AppSettingsStore.Save(_settings);
        _mainWindow?.LoadPairingSettings(_settings);
        _mainWindow?.ShowNotice(nameChanged
            ? $"房间名已改为「{_settings.RoomName}」"
            : (visibleInLobby ? $"房间「{_settings.RoomName}」已在大厅公开显示" : $"房间「{_settings.RoomName}」已设为隐藏"));
        return new HybridSyncEngine.RoomMetaUpdateResult(true, _settings.RoomName, _settings.RoomVisibleInLobby, null);
    }

    private async void OnCreateRoomCompleted(string roomName, string password, bool visibleInLobby)
    {
        _settings.UpsertCurrentRoomIntoSaved();
        _settings = _settings.WithSyncKey(password, roomName, visibleInLobby);
        AppSettingsStore.Save(_settings);
        _mainWindow?.LoadPairingSettings(_settings);
        await RestartSyncEngineAsync().ConfigureAwait(true);
        _mainWindow?.ShowNotice($"已新建并进入房间「{_settings.RoomName}」");
    }

    private async void OnDirectJoinRoomRequested(string password, bool filesOnly)
    {
        var key = password.Trim();
        if (key.Length < 8) return;

        string targetGid;
        try { targetGid = ClipSync.Protocol.Crypto.SyncCrypto.DeriveKeys(key).GroupId; }
        catch { return; }

        _settings.UpsertCurrentRoomIntoSaved();
        var existingSaved = _settings.SavedRooms.FirstOrDefault(r =>
            string.Equals(r.GroupId, targetGid, StringComparison.OrdinalIgnoreCase));
        var initialName = existingSaved is not null && !string.IsNullOrWhiteSpace(existingSaved.RoomName)
            ? existingSaved.RoomName
            : (_syncEngine?.PickUniqueRandomRoomName(_settings.SavedRooms) ?? RoomNameGenerator.Generate());
        var visible = existingSaved?.VisibleInLobby ?? true;

        _settings = _settings.WithSyncKey(key, initialName, visible);
        _settings.SyncEnabled = !filesOnly;
        AppSettingsStore.Save(_settings);
        _mainWindow?.LoadPairingSettings(_settings);
        await RestartSyncEngineAsync().ConfigureAwait(true);
        _mainWindow?.ShowNotice(filesOnly
            ? $"已进入房间「{_settings.RoomName}」（已临时关闭剪贴板，仅传文件）"
            : $"已进入房间「{_settings.RoomName}」");
    }

    private async void OnSwitchSavedRoomRequested(SavedRoom room)
    {
        if (string.IsNullOrWhiteSpace(room.SyncKey)) return;
        _settings = _settings.WithSyncKey(room.SyncKey, room.RoomName, room.VisibleInLobby);
        AppSettingsStore.Save(_settings);
        _mainWindow?.LoadPairingSettings(_settings);
        await RestartSyncEngineAsync().ConfigureAwait(true);
        _mainWindow?.ShowNotice($"已切换到房间「{_settings.RoomName}」");
    }

    private void OnDeleteSavedRoomRequested(string groupId)
    {
        if (!_settings.RemoveSavedRoom(groupId)) return;
        AppSettingsStore.Save(_settings);
        _mainWindow?.LoadPairingSettings(_settings);
        _syncEngine?.NotifySavedRoomsChanged();
        _mainWindow?.ShowNotice("已从常用房间列表移除");
    }

    private async void OnJoinLobbyRoomRequested(LobbyRoomDisplayItem room, string verifiedPassword, bool filesOnly)
    {
        _settings.UpsertCurrentRoomIntoSaved();
        string targetGid = string.Empty;
        try { targetGid = ClipSync.Protocol.Crypto.SyncCrypto.DeriveKeys(verifiedPassword).GroupId; } catch { }
        var existingSaved = string.IsNullOrWhiteSpace(targetGid)
            ? null
            : _settings.SavedRooms.FirstOrDefault(r => string.Equals(r.GroupId, targetGid, StringComparison.OrdinalIgnoreCase));
        var visible = existingSaved?.VisibleInLobby ?? true;

        _settings = _settings.WithSyncKey(verifiedPassword, room.RoomName, visibleInLobby: visible);
        if (!string.IsNullOrWhiteSpace(room.PublicRoomId))
            _settings.UpdateCurrentRoomPublicId(room.PublicRoomId);
        _settings.SyncEnabled = !filesOnly;
        AppSettingsStore.Save(_settings);
        _mainWindow?.LoadPairingSettings(_settings);
        await RestartSyncEngineAsync().ConfigureAwait(true);

        if (room.HasLan && !string.IsNullOrWhiteSpace(room.LanHost) && room.LanWsPort > 0 && !string.IsNullOrWhiteSpace(room.LanDeviceId))
            _syncEngine?.ConnectOutboundLanPeer(room.LanDeviceId, room.LanHost, room.LanWsPort);

        _mainWindow?.ShowNotice(filesOnly
            ? $"已进入房间「{room.RoomName}」（已临时关闭剪贴板，仅传文件）"
            : $"已进入房间「{room.RoomName}」");
    }

    private async Task RestartSyncEngineAsync()
    {
        if (_syncEngine is not null)
        {
            await _syncEngine.DisposeAsync().ConfigureAwait(true);
            _syncEngine = null;
        }

        StartSyncEngine(_settings);
        _ = RefreshLobbyRoomsAsync();
    }

    private void TogglePause() => SetSyncEnabled(!_settings.SyncEnabled);

    private void SetSyncEnabled(bool enabled)
    {
        if (_settings.SyncEnabled == enabled) return;
        _settings.SyncEnabled = enabled;
        AppSettingsStore.Save(_settings);
        _syncEngine?.SetSyncEnabled(enabled);
        _mainWindow?.ShowNotice(enabled
            ? "已恢复剪贴板自动同步"
            : "已临时关闭剪贴板同步（传文件不受影响）");
    }

    private async Task SendFilesAsync(IReadOnlyList<string> paths, FileTargetDevice? target)
    {
        if (_syncEngine is null || paths.Count == 0) return;

        foreach (var path in paths)
        {
            var err = await _syncEngine.SendFileAsync(path, target?.DeviceId, target?.DeviceName).ConfigureAwait(true);
            if (err is not null)
                _mainWindow?.ShowNotice(err);
        }
    }

    private async void CopyPairingTextLocally(string text, string notice)
    {
        if (_clipboardMonitor is null) return;
        var copied = await _clipboardMonitor.CopyLocalHistoryAsync(
            ProtocolConstants.KindText, ProtocolConstants.MimeTextPlain, text, null, null, null);
        _mainWindow?.ShowNotice(copied ? notice : "复制失败，请重试");
    }

    private async void OnHistoryRecopyRequested(SyncHistoryItem item)
    {
        if (_clipboardMonitor is null) return;
        var body = await Task.Run(() => _historyDb.GetBody(item.EventId)).ConfigureAwait(true);
        var ok = await _clipboardMonitor.CopyLocalHistoryAsync(
            item.Kind,
            item.Mime,
            body?.FullText ?? item.PreviewText,
            body?.HtmlContent,
            body?.RtfContent,
            item.ImageFilePath).ConfigureAwait(true);
        if (ok && !item.IsPinned)
        {
            var now = DateTimeOffset.UtcNow;
            if (await Task.Run(() => _historyDb.TouchToTop(item.EventId, now.ToUnixTimeMilliseconds())).ConfigureAwait(true))
                _mainWindow?.PromoteHistoryItemToTop(item.EventId, now.LocalDateTime);
        }
        _mainWindow?.ShowNotice("已复制到本机剪贴板");
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null) return;
        if (!_mainWindow.IsVisible) _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    private async Task ShutdownCleanlyAsync()
    {
        _shortcutHost?.Dispose();
        _quickPopup?.ForceCloseForShutdown();
        _clipboardMonitor?.Dispose();
        if (_syncEngine is not null)
            await _syncEngine.DisposeAsync().ConfigureAwait(true);
        _trayIcon?.Dispose();
        _mainWindow?.AllowRealClose();
        _mainWindow?.Close();
        _historyDb?.Dispose();
        _singleInstanceMutex?.Dispose();
        AppLogger.Shutdown();
        Shutdown();
    }
}
