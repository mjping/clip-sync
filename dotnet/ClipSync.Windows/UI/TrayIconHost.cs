using System.Drawing;
using ClipSync.Windows.Network;
using Forms = System.Windows.Forms;

namespace ClipSync.Windows.UI;

public sealed class TrayIconHost : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly TrayMenuWindow _menuWindow;
    private readonly Dictionary<(TrayStatusLevel, int), Icon> _iconCache = new();

    public event Action? OpenRequested;
    public event Action? TogglePauseRequested;
    public event Action? ReconnectRequested;
    public event Action<bool>? AutoStartToggled;
    public event Action? ExitRequested;

    public TrayIconHost(bool autoStartEnabled)
    {
        _menuWindow = new TrayMenuWindow(autoStartEnabled);
        _menuWindow.OpenRequested += () => OpenRequested?.Invoke();
        _menuWindow.TogglePauseRequested += () => TogglePauseRequested?.Invoke();
        _menuWindow.ReconnectRequested += () => ReconnectRequested?.Invoke();
        _menuWindow.AutoStartToggled += enabled => AutoStartToggled?.Invoke(enabled);
        _menuWindow.ExitRequested += () => ExitRequested?.Invoke();

        _notifyIcon = new Forms.NotifyIcon
        {
            Text = "ClipSync - 初始化中",
            Icon = GetOrCreateIcon(TrayStatusLevel.Idle),
            Visible = true
        };

        _notifyIcon.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                OpenRequested?.Invoke();
            }
            else if (e.Button == Forms.MouseButtons.Right)
            {
                System.Windows.Application.Current?.Dispatcher.Invoke(() => _menuWindow.ShowAtCursor());
            }
        };
    }

    public void UpdateStatus(SyncStatusSnapshot snapshot, bool syncEnabled, bool autoStart)
    {
        _notifyIcon.Icon = GetOrCreateIcon(snapshot.Level);
        var tip = $"ClipSync - {snapshot.SummaryText}";
        _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;
        _menuWindow.UpdateStatus(snapshot, syncEnabled, autoStart);
    }

    public void SetAutoStart(bool enabled)
    {
        _menuWindow.SetAutoStart(enabled);
    }

    public void RefreshAfterExplorerRestart()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Visible = true;
    }

    private Icon GetOrCreateIcon(TrayStatusLevel level)
    {
        var size = Forms.SystemInformation.SmallIconSize.Width;
        if (_iconCache.TryGetValue((level, size), out var cached))
            return cached;

        using var bitmap = ClipSyncIcon.RenderTray(size, level);
        var handle = bitmap.GetHicon();
        try
        {
            var icon = (Icon)Icon.FromHandle(handle).Clone();
            _iconCache[(level, size)] = icon;
            return icon;
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menuWindow.ForceCloseForShutdown();
        foreach (var icon in _iconCache.Values)
            icon.Dispose();
        _iconCache.Clear();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
    private static extern bool DestroyIcon(IntPtr handle);
}
