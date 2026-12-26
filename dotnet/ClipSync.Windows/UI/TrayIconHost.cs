using System.Drawing;
using System.Drawing.Drawing2D;
using ClipSync.Windows.Network;
using Forms = System.Windows.Forms;

namespace ClipSync.Windows.UI;

public sealed class TrayIconHost : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly TrayMenuWindow _menuWindow;
    private readonly Dictionary<TrayStatusLevel, Icon> _iconCache = new();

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
        if (_iconCache.TryGetValue(level, out var cached))
            return cached;

        var color = level switch
        {
            TrayStatusLevel.LanDirect => Color.FromArgb(16, 185, 129),   // Emerald green
            TrayStatusLevel.RelayOnline => Color.FromArgb(37, 99, 235),  // Blue
            TrayStatusLevel.Connecting => Color.FromArgb(245, 158, 11),  // Amber
            TrayStatusLevel.Error => Color.FromArgb(239, 68, 68),        // Red
            TrayStatusLevel.Paused => Color.FromArgb(148, 163, 184),     // Slate gray
            _ => Color.FromArgb(100, 116, 139)                           // Muted slate
        };

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(color);
            g.FillEllipse(bgBrush, 2, 2, 28, 28);

            using var pen = new Pen(Color.White, 2.4f);
            g.DrawRectangle(pen, 10, 9, 12, 15);
            using var clipBrush = new SolidBrush(Color.White);
            g.FillRectangle(clipBrush, 13, 6, 6, 4);
        }

        var hIcon = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(hIcon).Clone();
        DestroyIcon(hIcon);
        _iconCache[level] = icon;
        return icon;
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
