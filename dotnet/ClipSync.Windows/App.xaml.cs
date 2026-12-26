using System.Windows;
using ClipSync.Protocol.Sync;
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
    private LoopGuard _loopGuard = null!;
    private Win32ClipboardMonitor? _clipboardMonitor;
    private HybridSyncEngine? _syncEngine;
    private MainWindow? _mainWindow;
    private TrayIconHost? _trayIcon;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, @"Local\ClipSync_Windows_SingleInstance", out var createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show("ClipSync 已在系统托盘运行中。", "ClipSync", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _settings = AppSettingsStore.LoadOrCreate();
        _settings.AutoStart = AutoStartHelper.IsEnabled() || _settings.AutoStart;
        _loopGuard = new LoopGuard(windowMs: 6_000);

        _mainWindow = new MainWindow(_settings);
        _mainWindow.ReconnectClicked += () => _syncEngine?.TriggerReconnectNow();
        _mainWindow.TogglePauseClicked += TogglePause;
        _mainWindow.SettingsSaved += OnSettingsSaved;
        _mainWindow.HistoryRecopyRequested += OnHistoryRecopyRequested;
        _mainWindow.FilesSendRequested += paths => _ = SendFilesAsync(paths);

        _trayIcon = new TrayIconHost(_settings.AutoStart);
        _trayIcon.OpenRequested += ShowMainWindow;
        _trayIcon.TogglePauseRequested += TogglePause;
        _trayIcon.ReconnectRequested += () => _syncEngine?.TriggerReconnectNow();
        _trayIcon.AutoStartToggled += enabled =>
        {
            _settings.AutoStart = enabled;
            AutoStartHelper.SetEnabled(enabled);
            AppSettingsStore.Save(_settings);
            _mainWindow.LoadSettingsIntoForm(_settings);
        };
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
        var engine = new HybridSyncEngine(settings);
        engine.StatusChanged += snapshot =>
        {
            Dispatcher.Invoke(() =>
            {
                _mainWindow?.UpdateStatus(snapshot, engine.SyncEnabled);
                _trayIcon?.UpdateStatus(snapshot, engine.SyncEnabled, _settings.AutoStart);
            });
        };
        engine.HistoryAdded += item => _mainWindow?.AddHistoryItem(item);
        engine.FileTransferAdded += item => _mainWindow?.AddFileTransferItem(item);
        engine.RemoteFileReceived += item =>
            _mainWindow?.ShowNotice($"已通过{item.TransportLabel}接收文件 {item.FileName} ({item.SizeLabel})");
        engine.RemoteClipboardArrived += (payload, transport) =>
        {
            if (_clipboardMonitor is not null)
                _ = _clipboardMonitor.ApplyRemotePayloadAsync(payload);
            _mainWindow?.ShowNotice($"已通过{transport}静默同步来自 {payload.SenderName} 的{(payload.Kind == "image" ? "图片" : "文本")}");
        };

        _syncEngine = engine;
        engine.Start();
    }

    private async void OnSettingsSaved(AppSettings updated)
    {
        _settings = updated;
        AutoStartHelper.SetEnabled(_settings.AutoStart);
        AppSettingsStore.Save(_settings);
        _mainWindow?.LoadSettingsIntoForm(_settings);

        if (_syncEngine is not null)
        {
            await _syncEngine.DisposeAsync().ConfigureAwait(true);
            _syncEngine = null;
        }

        StartSyncEngine(_settings);
    }

    private void TogglePause()
    {
        _settings.SyncEnabled = !_settings.SyncEnabled;
        AppSettingsStore.Save(_settings);
        _syncEngine?.SetSyncEnabled(_settings.SyncEnabled);
    }

    private async Task SendFilesAsync(IReadOnlyList<string> paths)
    {
        if (_syncEngine is null || paths.Count == 0) return;

        var sentCount = 0;
        foreach (var path in paths)
        {
            var err = await _syncEngine.SendFileAsync(path).ConfigureAwait(true);
            if (err is not null)
                _mainWindow?.ShowNotice(err);
            else
                sentCount++;
        }

        if (sentCount > 0)
            _mainWindow?.ShowNotice(sentCount == 1 ? "文件发送完成" : $"已完成 {sentCount} 个文件发送");
    }

    private async void OnHistoryRecopyRequested(SyncHistoryItem item)
    {
        if (_clipboardMonitor is null) return;
        await _clipboardMonitor.CopyLocalHistoryAsync(item.Kind, item.Mime, item.FullText, item.ImageFilePath).ConfigureAwait(true);
        _mainWindow?.ShowNotice("已重新复制到本机剪贴板（不重复广播）");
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
        _clipboardMonitor?.Dispose();
        if (_syncEngine is not null)
            await _syncEngine.DisposeAsync().ConfigureAwait(true);
        _trayIcon?.Dispose();
        _mainWindow?.AllowRealClose();
        _mainWindow?.Close();
        _singleInstanceMutex?.Dispose();
        Shutdown();
    }
}
