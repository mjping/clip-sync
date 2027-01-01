using System.Windows;
using ClipSync.Protocol.Crypto;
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
    private readonly AppUpdateService _updateService = new();
    private readonly AndroidAdbActivator _androidAdbActivator = new();
    private bool _androidUsbActivating;
    private AppUpdateCheckResult? _pendingUpdate;
    private UpdateAvailableWindow? _updateDialog;
    private string? _startupPromptedVersion;
    private bool _updateDownloaded;
    private bool _updateBusy;
    private bool _isSwitchingRoom;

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
            ConfirmDialogWindow.ShowInfo(
                owner: null,
                title: "ClipSync 已在运行中",
                subtitle: "单实例保护提示",
                message: "ClipSync 已在系统托盘运行中，请点击右下角托盘图标打开主窗口。",
                okText: "我知道了");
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

        _loopGuard = new LoopGuard(windowMs: 1_500);

        _mainWindow = new MainWindow(_settings, _historyDb);
        _mainWindow.ReconnectClicked += () =>
        {
            if (!GuardNotSwitchingRoom()) return;
            _syncEngine?.TriggerReconnectNow();
        };
        _mainWindow.TogglePauseClicked += TogglePause;
        _mainWindow.SyncEnabledChanged += SetSyncEnabled;
        _mainWindow.SettingsSaved += OnSettingsSaved;
        _mainWindow.RetentionHoursChanged += hours =>
        {
            _settings.HistoryRetentionHours = hours;
            AppSettingsStore.Save(_settings);
        };
        _mainWindow.DownloadDirectorySelected += directory =>
        {
            _settings.FileDownloadDir = directory;
            AppSettingsStore.Save(_settings);
        };
        _mainWindow.RelayEnabledChanged += OnRelayEnabledChanged;
        _mainWindow.P2pEnabledChanged += OnP2pEnabledChanged;
        _mainWindow.CreateRoomCompleted += OnCreateRoomCompleted;
        _mainWindow.DirectJoinRoomRequested += OnDirectJoinRoomRequested;
        _mainWindow.SwitchSavedRoomRequested += OnSwitchSavedRoomRequested;
        _mainWindow.DeleteSavedRoomRequested += OnDeleteSavedRoomRequested;
        _mainWindow.JoinLobbyRoomRequested += OnJoinLobbyRoomRequested;
        _mainWindow.CheckNewRoomNameAvailableHandler = (name, ct) =>
            _syncEngine is not null
                ? _syncEngine.CheckNewRoomNameAvailableAsync(name, _settings.SavedRooms, ct)
                : Task.FromResult((true, (string?)null));
        _mainWindow.ClearHistoryHandler = async (syncToPeers, ct) =>
        {
            (int DeletedCount, int KeptPinnedCount, bool Broadcasted) res;
            if (_syncEngine is not null)
            {
                res = await _syncEngine.ClearUnpinnedHistoryAsync(syncToPeers, ct).ConfigureAwait(true);
            }
            else
            {
                res = await Task.Run(() =>
                {
                    var cleared = _historyDb.ClearUnpinnedWithIds();
                    if (cleared.KeptPinnedCount == 0)
                        ImageCacheHelper.ClearAll();
                    else
                        ImageCacheHelper.DeleteUnused(_historyDb.GetAllActiveImagePaths());
                    return (cleared.DeletedEventIds.Count, cleared.KeptPinnedCount, false);
                }, ct).ConfigureAwait(true);
            }
            _quickPopup?.ReloadIfVisible();
            return res;
        };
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
        _mainWindow.HistoryDeleteRequested += item => _ = DeleteHistoryItemAsync(item);
        _mainWindow.FilesSendRequested += (paths, target) => _ = SendFilesAsync(paths, target);
        _mainWindow.FileTargetSelected += deviceId =>
        {
            if (string.Equals(_settings.LastFileTargetDeviceId, deviceId, StringComparison.Ordinal)) return;
            _settings.LastFileTargetDeviceId = deviceId;
            AppSettingsStore.Save(_settings);
        };
        _mainWindow.FilePauseRequested += transferId => _syncEngine?.PauseFileTransfer(transferId);
        _mainWindow.FileResumeRequested += item => _ = ResumeFileTransferAsync(item);
        _mainWindow.FileCancelRequested += item =>
        {
            if (_syncEngine is not null)
            {
                _syncEngine.CancelFileTransfer(item.EventId, item);
            }
            else if (item.IsPaused || item.CanResume)
            {
                if (!string.IsNullOrWhiteSpace(item.ResumeKey))
                    FileSaveHelper.DeleteResumeArtifacts(_settings.FileDownloadDir, item.ResumeKey);
                item.MarkCancelled("已取消");
            }
        };
        _mainWindow.FilePartialCleanupRequested += (resumeKey, uiEventId) =>
        {
            if (_syncEngine is not null)
                _syncEngine.DeletePartialForFileTransfer(resumeKey, uiEventId);
            else if (!string.IsNullOrWhiteSpace(resumeKey))
                FileSaveHelper.DeleteResumeArtifacts(_settings.FileDownloadDir, resumeKey);
        };
        _mainWindow.ScanLanDevicesRequested += () => _ = RefreshLobbyRoomsAsync();
        _mainWindow.ConnectLanDeviceRequested += device => _ = ConnectOrPairLanDeviceAsync(device);
        _mainWindow.DisconnectLanDeviceRequested += deviceId => _ = DisconnectLanDeviceAsync(deviceId);
        _mainWindow.CancelOutboundPairRequested += () => _outboundPairCts?.Cancel();
        _mainWindow.UpdateActionClicked += () => _ = HandleUpdateActionAsync();
        _mainWindow.AutoCheckUpdatesChanged += OnAutoCheckUpdatesChanged;
        _mainWindow.AndroidUsbActivateClicked += () => _ = HandleAndroidUsbActivateAsync();
        _mainWindow.UnreadFilesCountChanged += count => _trayIcon?.SetUnreadFileCount(count);
        RefreshIdleUpdateUi();

        _quickPopup = new QuickClipboardWindow(_historyDb, _settings.QuickPopupLeft, _settings.QuickPopupTop);
        _quickPopup.PasteRequested += (item, targetHwnd) => _ = PasteFromQuickPopupAsync(item, targetHwnd);
        _quickPopup.TogglePinRequested += item => _mainWindow.TogglePinItem(item);
        _quickPopup.DeleteRequested += item => _ = DeleteHistoryItemAsync(item);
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
        _trayIcon.FileNotificationClicked += ShowMainWindowAndOpenFiles;
        _trayIcon.TogglePauseRequested += TogglePause;
        _trayIcon.ReconnectRequested += () =>
        {
            if (!GuardNotSwitchingRoom()) return;
            _syncEngine?.TriggerReconnectNow();
        };
        _trayIcon.AutoStartToggled += enabled => OnAutoStartChanged(enabled, reloadForm: true);
        _trayIcon.ExitRequested += () => _ = ShutdownCleanlyAsync();

        _clipboardMonitor = new Win32ClipboardMonitor(Dispatcher, _loopGuard);
        _clipboardMonitor.ClipboardCaptured += captured =>
        {
            if (!_isSwitchingRoom && _syncEngine is not null)
                _ = _syncEngine.PublishLocalCaptureAsync(captured);
        };
        _clipboardMonitor.ClipboardWarning += msg => _mainWindow.ShowNotice(msg);
        _clipboardMonitor.Start();

        StartSyncEngine(_settings);
        _ = RunStartupSilentUpdateCheckAsync();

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
        engine.StartupNotice += notice => _mainWindow?.ShowNotice(notice);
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
        engine.HistoryDeleted += (eventId, isRemote) =>
        {
            _mainWindow?.RemoveHistoryItemFromUi(eventId);
            _quickPopup?.RemoveItemByEventId(eventId);
            if (isRemote)
                _mainWindow?.ShowNotice("已同步移除 1 条被其他设备删除的记录");
        };
        engine.HistoryBatchDeleted += (deletedCount, isRemote) =>
        {
            _mainWindow?.ReloadHistoryFromOutside();
            _quickPopup?.ReloadIfVisible();
            if (isRemote && deletedCount > 0)
                _mainWindow?.ShowNotice($"已同步移除 {deletedCount} 条被其他设备清空的记录");
        };
        engine.FileTransferAdded += item => _mainWindow?.AddFileTransferItem(item);
        engine.RemoteFileReceived += item =>
        {
            Dispatcher.Invoke(() =>
            {
                var viewingFiles = _mainWindow?.IsActivelyViewingFilesTab == true;
                _mainWindow?.NotifyIncomingFileReceived(item);
                if (!viewingFiles)
                {
                    _trayIcon?.ShowFileReceivedNotification(
                        item.FileName,
                        item.SenderName,
                        item.SizeLabel,
                        item.TransportLabel);
                }
            });
        };
        engine.RemoteClipboardArrived += (payload, transport) => _ = ApplyRemoteClipboardAsync(payload, transport);

        _syncEngine = engine;
        engine.Start();
        _mainWindow?.UpdateLanDevices(engine.GetDiscoveredDevicesSnapshot());
        _mainWindow?.UpdateLobbyRooms(engine.GetLobbyRoomsSnapshot(), engine.RelayLobbyNotice);
    }

    private async Task ApplyRemoteClipboardAsync(ClipboardPayload payload, string transport)
    {
        try
        {
            if (_clipboardMonitor is null)
            {
                AppLogger.Warn("Clipboard", $"Skipped applying remote payload {payload.EventId}: clipboard monitor unavailable.");
                return;
            }

            var applied = await _clipboardMonitor.ApplyRemotePayloadAsync(payload).ConfigureAwait(true);
            if (applied)
            {
                _mainWindow?.ShowNotice($"已同步来自 {payload.SenderName} 的{(payload.Kind == "image" ? "图片" : "文本")}（{transport}）");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Clipboard", $"ApplyRemoteClipboardAsync failed for event={payload.EventId}: {ex.Message}", ex);
            _mainWindow?.ShowNotice("写入 Windows 剪贴板失败，可在历史记录中点击重新复制");
        }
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
        if (!GuardNotSwitchingRoom()) return;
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
                roomName: string.IsNullOrWhiteSpace(secrets.RoomName) ? device.RoomName : secrets.RoomName,
                visibleInLobby: secrets.RoomVisible);
            updated.RelayEnabled = !string.IsNullOrWhiteSpace(incomingRelayUrl);
            updated.RelayUrl = string.IsNullOrWhiteSpace(incomingRelayUrl) ? _settings.RelayUrl : incomingRelayUrl;
            updated.RelayToken = string.IsNullOrWhiteSpace(secrets.RelayToken) ? _settings.RelayToken : secrets.RelayToken;

            await RunExclusiveRoomSwitchAsync($"正在接入房间「{updated.RoomName}」...", async () =>
            {
                _settings = updated;
                AppSettingsStore.Save(_settings);
                _mainWindow?.LoadSettingsIntoForm(_settings);
                await RestartSyncEngineAsync().ConfigureAwait(true);
                _syncEngine?.ConnectOutboundLanPeer(device.DeviceId, device.Host, device.WsPort);
            }).ConfigureAwait(true);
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
        if (!GuardNotSwitchingRoom()) return;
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
            _mainWindow?.SetAutoStartChecked(enabled);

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
        catch (Exception ex)
        {
            AppLogger.Error("Shortcut", "Failed applying quick popup shortcut configuration", ex);
            _mainWindow?.ShowNotice($"快捷键设置失败：{ex.Message}");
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

    private void InvalidatePendingUpdateIfNotReady()
    {
        if (_updateBusy || _updateDownloaded || _pendingUpdate is null) return;
        _pendingUpdate = null;
        _updateDialog?.Close();
        RefreshIdleUpdateUi();
    }

    private async void OnRelayEnabledChanged(bool enabled)
    {
        try
        {
            await RunExclusiveRoomSwitchAsync("正在切换中转连接...", async () =>
            {
                _settings.RelayEnabled = enabled;
                AppSettingsStore.Save(_settings);
                InvalidatePendingUpdateIfNotReady();
                if (_syncEngine is not null)
                    await _syncEngine.ApplyRelaySwitchAsync();
            }, waitForInitialConnect: false);
        }
        catch (Exception ex)
        {
            AppLogger.Error("App", "Unhandled error toggling relay", ex);
            _mainWindow?.ShowNotice($"切换中转失败：{ex.Message}");
        }
    }

    private async void OnP2pEnabledChanged(bool enabled)
    {
        if (_settings.P2pEnabled == enabled) return;
        try
        {
            var ran = await RunExclusiveRoomSwitchAsync("正在应用 P2P 设置...", async () =>
            {
                _settings.P2pEnabled = enabled;
                AppSettingsStore.Save(_settings);
                if (_syncEngine is not null)
                    await _syncEngine.ApplyP2pSwitchAsync(enabled);
            }, waitForInitialConnect: false);
            if (ran)
                _mainWindow?.ShowNotice(enabled ? "已开启优先 P2P 文件直连" : "已关闭 P2P 文件直连（将走中转传输）");
            else
                _mainWindow?.LoadSettingsIntoForm(_settings);
        }
        catch (Exception ex)
        {
            AppLogger.Error("App", "Unhandled error toggling P2P", ex);
            _mainWindow?.ShowNotice($"切换 P2P 设置失败：{ex.Message}");
        }
    }

    private async void OnSettingsSaved(AppSettings updated)
    {
        if (!GuardNotSwitchingRoom("正在切换房间，请稍后再保存设置")) return;

        try
        {
            var relayChanged = _settings.RelayEnabled != updated.RelayEnabled ||
                               !string.Equals(_settings.RelayUrl, updated.RelayUrl, StringComparison.Ordinal) ||
                               !string.Equals(_settings.RelayToken, updated.RelayToken, StringComparison.Ordinal);

            var saved = await RunExclusiveRoomSwitchAsync("正在应用设置并重新连接...", async () =>
            {
                AppSettingsStore.Save(updated);
                _settings = updated;
                if (relayChanged)
                    InvalidatePendingUpdateIfNotReady();
                _mainWindow?.LoadSettingsIntoForm(_settings);
                await RestartSyncEngineAsync().ConfigureAwait(true);
            }).ConfigureAwait(true);
            if (saved) _mainWindow?.ShowNotice("设置已保存并重新连接");
        }
        catch (Exception ex)
        {
            AppLogger.Error("App", "Unhandled error saving settings", ex);
            _mainWindow?.ShowNotice($"保存设置失败：{ex.Message}");
        }
    }

    private async void OnCreateRoomCompleted(string roomName, string password, bool visibleInLobby)
    {
        try
        {
            var ok = await RunExclusiveRoomSwitchAsync($"正在创建并进入房间「{roomName}」...", async () =>
            {
                _settings.UpsertCurrentRoomIntoSaved();
                _settings = _settings.WithSyncKey(password, roomName, visibleInLobby);
                AppSettingsStore.Save(_settings);
                _mainWindow?.LoadPairingSettings(_settings);
                await RestartSyncEngineAsync().ConfigureAwait(true);
            }).ConfigureAwait(true);
            if (ok)
                _mainWindow?.ShowNotice($"已新建并进入房间「{_settings.RoomName}」");
        }
        catch (Exception ex)
        {
            AppLogger.Error("App", "Unhandled error creating room", ex);
            _mainWindow?.ShowNotice($"创建房间失败：{ex.Message}");
        }
    }

    private async void OnDirectJoinRoomRequested(string password, bool filesOnly)
    {
        var key = password.Trim();
        if (key.Length < 8) return;

        string targetGid;
        try { targetGid = ClipSync.Protocol.Crypto.SyncCrypto.DeriveKeys(key).GroupId; }
        catch { return; }

        try
        {
            var ok = await RunExclusiveRoomSwitchAsync("正在切换并连接目标房间...", async () =>
            {
                _settings.UpsertCurrentRoomIntoSaved();
                var existingSaved = _settings.SavedRooms.FirstOrDefault(r =>
                    string.Equals(r.GroupId, targetGid, StringComparison.OrdinalIgnoreCase));
                var initialName = existingSaved is not null && !string.IsNullOrWhiteSpace(existingSaved.RoomName)
                    ? existingSaved.RoomName
                    : (_syncEngine?.PickUniqueRandomRoomName(_settings.SavedRooms) ?? RoomNameGenerator.Generate());
                var visible = existingSaved?.VisibleInLobby ?? false;

                _settings = _settings.WithSyncKey(key, initialName, visible);
                _settings.SyncEnabled = !filesOnly;
                AppSettingsStore.Save(_settings);
                _mainWindow?.LoadPairingSettings(_settings);
                await RestartSyncEngineAsync().ConfigureAwait(true);
            }).ConfigureAwait(true);

            if (ok)
            {
                _mainWindow?.ShowNotice(filesOnly
                    ? $"已进入房间「{_settings.RoomName}」（已临时关闭剪贴板，仅传文件）"
                    : $"已进入房间「{_settings.RoomName}」");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("App", "Unhandled error joining room directly", ex);
            _mainWindow?.ShowNotice($"进入房间失败：{ex.Message}");
        }
    }

    private async void OnSwitchSavedRoomRequested(SavedRoom room)
    {
        if (string.IsNullOrWhiteSpace(room.SyncKey)) return;
        var label = string.IsNullOrWhiteSpace(room.RoomName) ? "目标房间" : room.RoomName;
        try
        {
            var ok = await RunExclusiveRoomSwitchAsync($"正在切换到房间「{label}」...", async () =>
            {
                _settings = _settings.WithSyncKey(room.SyncKey, room.RoomName, room.VisibleInLobby);
                AppSettingsStore.Save(_settings);
                _mainWindow?.LoadPairingSettings(_settings);
                await RestartSyncEngineAsync().ConfigureAwait(true);
            }).ConfigureAwait(true);
            if (ok)
                _mainWindow?.ShowNotice($"已切换到房间「{_settings.RoomName}」");
        }
        catch (Exception ex)
        {
            AppLogger.Error("App", "Unhandled error switching saved room", ex);
            _mainWindow?.ShowNotice($"切换房间失败：{ex.Message}");
        }
    }

    private void OnDeleteSavedRoomRequested(string groupId)
    {
        if (!GuardNotSwitchingRoom()) return;
        if (!_settings.RemoveSavedRoom(groupId)) return;
        AppSettingsStore.Save(_settings);
        _mainWindow?.LoadPairingSettings(_settings);
        _syncEngine?.NotifySavedRoomsChanged();
        _mainWindow?.ShowNotice("已从常用房间列表移除");
    }

    private async void OnJoinLobbyRoomRequested(LobbyRoomDisplayItem room, string verifiedPassword, bool filesOnly)
    {
        try
        {
            var ok = await RunExclusiveRoomSwitchAsync($"正在进入房间「{room.RoomName}」...", async () =>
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
            }).ConfigureAwait(true);

            if (ok)
            {
                _mainWindow?.ShowNotice(filesOnly
                    ? $"已进入房间「{_settings.RoomName}」（已临时关闭剪贴板，仅传文件）"
                    : $"已进入房间「{_settings.RoomName}」");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("App", "Unhandled error joining lobby room", ex);
            _mainWindow?.ShowNotice($"进入房间失败：{ex.Message}");
        }
    }

    private bool GuardNotSwitchingRoom(string? notice = null)
    {
        if (!_isSwitchingRoom) return true;
        _mainWindow?.ShowNotice(notice ?? "正在切换房间，请稍候...");
        return false;
    }

    private async Task<bool> RunExclusiveRoomSwitchAsync(string statusText, Func<Task> switchAction, bool waitForInitialConnect = true)
    {
        if (_isSwitchingRoom)
        {
            _mainWindow?.ShowNotice("正在切换房间，请稍候...");
            return false;
        }

        _isSwitchingRoom = true;
        _outboundPairCts?.Cancel();
        _mainWindow?.SetRoomSwitchingState(true, statusText);
        try
        {
            await switchAction().ConfigureAwait(true);
            if (waitForInitialConnect && _syncEngine is not null)
                await _syncEngine.WaitForInitialConnectSettledAsync(4_000).ConfigureAwait(true);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("App", $"Room/settings operation failed: {ex.Message}", ex);
            _mainWindow?.ShowNotice($"操作失败：{ex.Message}");
            return false;
        }
        finally
        {
            _isSwitchingRoom = false;
            _mainWindow?.SetRoomSwitchingState(false, null);
        }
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
        if (!GuardNotSwitchingRoom()) return;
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
        if (!GuardNotSwitchingRoom("正在切换房间，请稍后再发送文件")) return;
        if (_syncEngine is null || paths.Count == 0) return;

        foreach (var path in paths)
        {
            var err = await _syncEngine.SendFileAsync(path, target?.DeviceId, target?.DeviceName).ConfigureAwait(true);
            if (err is not null)
                _mainWindow?.ShowNotice(err);
        }
    }

    private async Task ResumeFileTransferAsync(FileTransferItem item)
    {
        if (!GuardNotSwitchingRoom("正在切换房间，请稍后再继续传输")) return;
        if (_syncEngine is null) return;

        var err = await _syncEngine.ResumeFileTransferAsync(item).ConfigureAwait(true);
        if (err is not null)
            _mainWindow?.ShowNotice(err);
    }

    private async void CopyPairingTextLocally(string text, string notice)
    {
        if (_clipboardMonitor is null) return;
        try
        {
            var copied = await _clipboardMonitor.CopyLocalHistoryAsync(
                ProtocolConstants.KindText, ProtocolConstants.MimeTextPlain, text, null, null, null);
            _mainWindow?.ShowNotice(copied ? notice : "复制失败，请重试");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("App", $"CopyPairingTextLocally failed: {ex.Message}", ex);
            _mainWindow?.ShowNotice("复制失败，请重试");
        }
    }

    private async void OnHistoryRecopyRequested(SyncHistoryItem item)
    {
        if (_clipboardMonitor is null) return;
        try
        {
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
            _mainWindow?.ShowNotice(ok ? "已复制到本机剪贴板" : "复制失败，剪贴板正被占用或缓存文件已失效");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("App", $"OnHistoryRecopyRequested failed: {ex.Message}", ex);
            _mainWindow?.ShowNotice("复制失败，请重试");
        }
    }

    private async Task DeleteHistoryItemAsync(SyncHistoryItem item)
    {
        if (string.IsNullOrWhiteSpace(item.EventId)) return;

        bool broadcasted = false;
        if (_syncEngine is not null)
        {
            (_, broadcasted) = await _syncEngine.DeleteHistoryItemAndBroadcastAsync(item.EventId).ConfigureAwait(true);
        }
        else
        {
            var res = await Task.Run(() => _historyDb.DeleteByEventId(item.EventId)).ConfigureAwait(true);
            if (res.Deleted && !res.ImageStillReferenced && !string.IsNullOrWhiteSpace(res.ImageFilePath))
            {
                try { if (System.IO.File.Exists(res.ImageFilePath)) System.IO.File.Delete(res.ImageFilePath); } catch { }
            }
        }

        _mainWindow?.RemoveHistoryItemFromUi(item.EventId);
        _quickPopup?.RemoveItemByEventId(item.EventId);
        _mainWindow?.ShowNotice(broadcasted ? "已删除记录并同步至当前房间在线设备" : "已删除记录");
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null) return;
        if (!_mainWindow.IsVisible) _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    private void ShowMainWindowAndOpenFiles()
    {
        Dispatcher.Invoke(() =>
        {
            ShowMainWindow();
            _mainWindow?.OpenFilesTab();
        });
    }

    private void OnAutoCheckUpdatesChanged(bool enabled)
    {
        if (_settings.AutoCheckUpdatesOnStartup == enabled) return;
        _settings.AutoCheckUpdatesOnStartup = enabled;
        AppSettingsStore.Save(_settings);
        _mainWindow?.ShowNotice(enabled ? "已开启启动自动检查更新" : "已关闭启动自动检查更新");
    }

    private void RefreshIdleUpdateUi()
    {
        var installed = _updateService.IsInstalledMode;
        _mainWindow?.UpdateAppUpdateUi(
            AppUpdateService.CurrentVersion,
            installed,
            installed
                ? "支持自动差量更新，优先经中转站缓存加速下载"
                : "便携版可自动检测新版本；改用安装版可开启一键差量自动更新",
            "检查更新",
            buttonEnabled: true);
    }

    private async Task RunStartupSilentUpdateCheckAsync()
    {
        try
        {
            if (!_settings.AutoCheckUpdatesOnStartup) return;
            await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            if (!_settings.AutoCheckUpdatesOnStartup) return;

            var res = await _updateService.CheckForUpdatesAsync(
                _settings.EffectiveRelayUrl,
                _settings.EffectiveRelayToken).ConfigureAwait(false);
            if (!res.Success || !res.HasUpdate) return;

            await Dispatcher.InvokeAsync(() =>
            {
                if (_updateBusy || _updateDownloaded) return;
                _pendingUpdate = res;
                var status = FormatUpdateAvailableStatus(res);
                _mainWindow?.UpdateAppUpdateUi(
                    res.CurrentVersion,
                    res.IsInstalledMode,
                    status,
                    res.IsInstalledMode ? "下载更新" : "下载安装版",
                    buttonEnabled: true,
                    usePrimaryAccent: true);
                _mainWindow?.ShowNotice($"发现新版本 v{res.TargetVersion}，可在弹窗或「设置 → 软件更新」中升级");

                if (!string.IsNullOrWhiteSpace(res.TargetVersion) &&
                    !string.Equals(_startupPromptedVersion, res.TargetVersion, StringComparison.OrdinalIgnoreCase))
                {
                    _startupPromptedVersion = res.TargetVersion;
                    ShowUpdateAvailableDialog(res);
                }
            });
        }
        catch
        {
            // Silent check ignores transient offline errors.
        }
    }

    private void ShowUpdateAvailableDialog(AppUpdateCheckResult check)
    {
        Dispatcher.Invoke(() =>
        {
            if (_updateDialog is not null)
            {
                _updateDialog.ApplyCheckResult(check, _updateDownloaded);
                if (!_updateDialog.IsVisible) _updateDialog.Show();
                if (_updateDialog.WindowState == WindowState.Minimized)
                    _updateDialog.WindowState = WindowState.Normal;
                _updateDialog.Activate();
                return;
            }

            var dlg = new UpdateAvailableWindow(check, _updateDownloaded);
            if (_mainWindow is { IsVisible: true, WindowState: not WindowState.Minimized })
            {
                dlg.Owner = _mainWindow;
                dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                dlg.Topmost = true;
            }

            dlg.PrimaryActionRequested += () => _ = HandleUpdateDialogPrimaryActionAsync();
            dlg.Closed += (_, _) =>
            {
                if (ReferenceEquals(_updateDialog, dlg))
                    _updateDialog = null;
            };
            _updateDialog = dlg;
            dlg.Show();
            dlg.Activate();
        });
    }

    private async Task HandleUpdateDialogPrimaryActionAsync()
    {
        if (_updateBusy) return;
        if (_pendingUpdate is null || !_pendingUpdate.HasUpdate) return;

        if (_updateDownloaded && _pendingUpdate.IsInstalledMode)
        {
            await ApplyDownloadedUpdateAndRestartAsync(_pendingUpdate).ConfigureAwait(true);
            return;
        }

        if (!_pendingUpdate.IsInstalledMode)
        {
            OpenPortableUpdateDownload(_pendingUpdate);
            _updateDialog?.Close();
            return;
        }

        await DownloadPendingUpdateAsync(_pendingUpdate).ConfigureAwait(true);
    }

    private void OpenPortableUpdateDownload(AppUpdateCheckResult pending)
    {
        var url = string.IsNullOrWhiteSpace(pending.DownloadUrl)
            ? AppUpdateService.ReleasesPageUrl
            : pending.DownloadUrl;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            _mainWindow?.ShowNotice($"已在浏览器打开 v{pending.TargetVersion} 下载链接");
        }
        catch (Exception ex)
        {
            _mainWindow?.ShowNotice($"无法打开下载链接：{ex.Message}");
        }
    }

    private async Task DownloadPendingUpdateAsync(AppUpdateCheckResult readyToDownload)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        try
        {
            var deltaHint = readyToDownload.IsDeltaAvailable ? "差量" : "完整";
            var initStatus = $"正在通过{readyToDownload.SourceLabel}下载 v{readyToDownload.TargetVersion}（{deltaHint}包）...";
            _mainWindow?.UpdateAppUpdateUi(
                readyToDownload.CurrentVersion,
                true,
                initStatus,
                "下载中...",
                buttonEnabled: false,
                progressPercent: 0);
            _updateDialog?.SetDownloading(initStatus, 0);

            await _updateService.DownloadVelopackUpdateAsync(
                readyToDownload,
                p =>
                {
                    var progressText = $"正在通过{readyToDownload.SourceLabel}下载 v{readyToDownload.TargetVersion}（{deltaHint}包）...";
                    _mainWindow?.UpdateAppUpdateUi(
                        readyToDownload.CurrentVersion,
                        true,
                        $"正在通过{readyToDownload.SourceLabel}下载 v{readyToDownload.TargetVersion}（{p}%）...",
                        "下载中...",
                        buttonEnabled: false,
                        progressPercent: p);
                    _updateDialog?.SetDownloading(progressText, p);
                },
                onSourceFallback: fallbackSource =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        var fbText = $"中转下载失败，正在回退至 {fallbackSource} 下载 v{readyToDownload.TargetVersion}...";
                        _mainWindow?.UpdateAppUpdateUi(
                            readyToDownload.CurrentVersion,
                            true,
                            fbText,
                            "下载中...",
                            buttonEnabled: false,
                            progressPercent: 0);
                        _updateDialog?.SetDownloading(fbText, 0);
                    });
                }).ConfigureAwait(true);

            _updateDownloaded = true;
            _mainWindow?.UpdateAppUpdateUi(
                readyToDownload.CurrentVersion,
                true,
                $"v{readyToDownload.TargetVersion} 已下载并校验完成，点击右侧立即重启生效",
                "重启并更新",
                buttonEnabled: true,
                usePrimaryAccent: true);
            _updateDialog?.SetReadyToRestart(readyToDownload.TargetVersion ?? string.Empty);
            _mainWindow?.ShowNotice($"新版本 v{readyToDownload.TargetVersion} 已就绪，点击「重启并更新」即可升级");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Update", $"Velopack download failed: {ex.Message}");
            var friendly = AppUpdateService.FormatFriendlyError(ex);
            _mainWindow?.UpdateAppUpdateUi(
                readyToDownload.CurrentVersion,
                true,
                $"下载失败：{friendly}",
                "重试下载",
                buttonEnabled: true,
                usePrimaryAccent: true);
            _updateDialog?.SetError($"下载失败：{friendly}", isInstalledMode: true);
            _mainWindow?.ShowNotice($"更新下载失败：{friendly}");
        }
        finally
        {
            _updateBusy = false;
        }
    }

    private async Task HandleUpdateActionAsync()
    {
        if (_updateBusy) return;

        // 1. Already downloaded (Velopack installed mode) -> release mutex & restart into new version
        if (_updateDownloaded && _pendingUpdate is { IsInstalledMode: true })
        {
            await ApplyDownloadedUpdateAndRestartAsync(_pendingUpdate).ConfigureAwait(true);
            return;
        }

        // 2. Portable mode with known new version -> open Setup installer download URL
        if (_pendingUpdate is { HasUpdate: true, IsInstalledMode: false })
        {
            OpenPortableUpdateDownload(_pendingUpdate);
            return;
        }

        // 3. Installed mode with known new version -> download via Velopack
        if (_pendingUpdate is { HasUpdate: true, IsInstalledMode: true } readyToDownload)
        {
            await DownloadPendingUpdateAsync(readyToDownload).ConfigureAwait(true);
            return;
        }

        // 4. Otherwise perform check for updates
        _updateBusy = true;
        var installed = _updateService.IsInstalledMode;
        _mainWindow?.UpdateAppUpdateUi(
            AppUpdateService.CurrentVersion,
            installed,
            "正在检查新版本...",
            "检查中...",
            buttonEnabled: false);

        try
        {
            var res = await _updateService.CheckForUpdatesAsync(
                _settings.EffectiveRelayUrl,
                _settings.EffectiveRelayToken).ConfigureAwait(true);
            if (!res.Success)
            {
                _pendingUpdate = null;
                _mainWindow?.UpdateAppUpdateUi(
                    res.CurrentVersion,
                    res.IsInstalledMode,
                    res.ErrorMessage ?? "检查更新失败，请稍后重试",
                    "重新检查",
                    buttonEnabled: true);
                _mainWindow?.ShowNotice(res.ErrorMessage ?? "检查更新失败");
                return;
            }

            if (!res.HasUpdate)
            {
                _pendingUpdate = null;
                _mainWindow?.UpdateAppUpdateUi(
                    res.CurrentVersion,
                    res.IsInstalledMode,
                    $"当前已是最新版本（通过{res.SourceLabel}检查）",
                    "检查更新",
                    buttonEnabled: true);
                _mainWindow?.ShowNotice($"当前 v{res.CurrentVersion} 已是最新版本");
                return;
            }

            _pendingUpdate = res;
            var status = FormatUpdateAvailableStatus(res);
            _mainWindow?.UpdateAppUpdateUi(
                res.CurrentVersion,
                res.IsInstalledMode,
                status,
                res.IsInstalledMode ? "下载更新" : "下载安装版",
                buttonEnabled: true,
                usePrimaryAccent: true);
            _mainWindow?.ShowNotice($"发现新版本 v{res.TargetVersion}");
            ShowUpdateAvailableDialog(res);
        }
        finally
        {
            _updateBusy = false;
        }
    }

    private static string FormatUpdateAvailableStatus(AppUpdateCheckResult res)
    {
        var source = string.IsNullOrWhiteSpace(res.SourceLabel) ? null : res.SourceLabel.Trim();
        var delta = res.IsInstalledMode && res.IsDeltaAvailable ? "差量更新" : null;
        var meta = (source, delta) switch
        {
            (not null, not null) => $"（{source} · {delta}）",
            (not null, null) => $"（{source}）",
            (null, not null) => $"（{delta}）",
            _ => string.Empty
        };
        return $"发现新版本 v{res.TargetVersion}{meta}";
    }

    private async Task ApplyDownloadedUpdateAndRestartAsync(AppUpdateCheckResult update)
    {
        _updateBusy = true;
        _mainWindow?.UpdateAppUpdateUi(
            update.CurrentVersion,
            true,
            $"正在重启并应用 v{update.TargetVersion}...",
            "更新中...",
            buttonEnabled: false);
        _updateDialog?.SetApplyingRestart();

        try
        {
            _shortcutHost?.Dispose();
            _quickPopup?.ForceCloseForShutdown();
            _updateDialog?.Close();
            _clipboardMonitor?.Dispose();
            _androidAdbActivator.StopOwnedAdbServerIfRunning();
            if (_syncEngine is not null)
                await _syncEngine.DisposeAsync().ConfigureAwait(true);
            _trayIcon?.Dispose();
            _historyDb?.Dispose();
            // Release single-instance mutex BEFORE Velopack spawns the updated process
            try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
            AppLogger.Shutdown();

            _updateService.ApplyUpdatesAndRestart(update);
        }
        catch (Exception ex)
        {
            _updateBusy = false;
            _mainWindow?.ShowNotice($"应用更新失败：{ex.Message}");
        }
    }

    private async Task HandleAndroidUsbActivateAsync()
    {
        if (_androidUsbActivating || _mainWindow is null) return;
        _androidUsbActivating = true;
        _mainWindow.UpdateAndroidUsbUi(
            statusText: "正在准备 USB 一键激活...",
            buttonText: "激活中...",
            buttonEnabled: false,
            isSuccess: null,
            progressPercent: -1);

        try
        {
            var progress = new Progress<AdbActivationProgress>(p =>
            {
                _mainWindow?.UpdateAndroidUsbUi(
                    statusText: p.Message,
                    buttonText: p.DownloadPercent.HasValue ? $"下载中 {p.DownloadPercent}%" : "激活中...",
                    buttonEnabled: false,
                    isSuccess: null,
                    progressPercent: p.DownloadPercent ?? -1);
            });

            var result = await _androidAdbActivator.ActivateConnectedDevicesAsync(progress);
            var statusMsg = string.IsNullOrWhiteSpace(result.Detail)
                ? result.Summary
                : $"{result.Summary}：{result.Detail}";

            _mainWindow.UpdateAndroidUsbUi(
                statusText: statusMsg,
                buttonText: result.Success ? "再次激活" : "重试激活",
                buttonEnabled: true,
                isSuccess: result.Success,
                progressPercent: null);
            _mainWindow.ShowNotice(result.Summary);
        }
        finally
        {
            _androidUsbActivating = false;
        }
    }

    private async Task ShutdownCleanlyAsync()
    {
        _shortcutHost?.Dispose();
        _quickPopup?.ForceCloseForShutdown();
        _updateDialog?.Close();
        _clipboardMonitor?.Dispose();
        _androidAdbActivator.StopOwnedAdbServerIfRunning();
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

    protected override void OnExit(ExitEventArgs e)
    {
        _androidAdbActivator.StopOwnedAdbServerIfRunning();
        base.OnExit(e);
    }
}
