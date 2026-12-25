using System.Drawing;
using System.Drawing.Drawing2D;
using ClipSync.Windows.Network;
using Forms = System.Windows.Forms;

namespace ClipSync.Windows.UI;

public sealed class TrayIconHost : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ToolStripMenuItem _pauseMenuItem;
    private readonly Forms.ToolStripMenuItem _autoStartMenuItem;
    private readonly Dictionary<TrayStatusLevel, Icon> _iconCache = new();

    public event Action? OpenRequested;
    public event Action? TogglePauseRequested;
    public event Action? ReconnectRequested;
    public event Action<bool>? AutoStartToggled;
    public event Action? ExitRequested;

    public TrayIconHost(bool autoStartEnabled)
    {
        var menu = new Forms.ContextMenuStrip();

        var openItem = new Forms.ToolStripMenuItem("打开 ClipSync");
        openItem.Click += (_, _) => OpenRequested?.Invoke();
        openItem.Font = new Font(openItem.Font, FontStyle.Bold);

        _pauseMenuItem = new Forms.ToolStripMenuItem("暂停同步");
        _pauseMenuItem.Click += (_, _) => TogglePauseRequested?.Invoke();

        var reconnectItem = new Forms.ToolStripMenuItem("立即重连");
        reconnectItem.Click += (_, _) => ReconnectRequested?.Invoke();

        _autoStartMenuItem = new Forms.ToolStripMenuItem("开机自启")
        {
            CheckOnClick = true,
            Checked = autoStartEnabled
        };
        _autoStartMenuItem.Click += (_, _) => AutoStartToggled?.Invoke(_autoStartMenuItem.Checked);

        var exitItem = new Forms.ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(openItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_pauseMenuItem);
        menu.Items.Add(reconnectItem);
        menu.Items.Add(_autoStartMenuItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Text = "ClipSync - 初始化中",
            Icon = GetOrCreateIcon(TrayStatusLevel.Idle),
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                OpenRequested?.Invoke();
        };
    }

    public void UpdateStatus(SyncStatusSnapshot snapshot, bool syncEnabled, bool autoStart)
    {
        _notifyIcon.Icon = GetOrCreateIcon(snapshot.Level);
        var tip = $"ClipSync - {snapshot.SummaryText}";
        _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;
        _pauseMenuItem.Text = syncEnabled ? "暂停同步" : "恢复同步";
        _autoStartMenuItem.Checked = autoStart;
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
        foreach (var icon in _iconCache.Values)
            icon.Dispose();
        _iconCache.Clear();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
    private static extern bool DestroyIcon(IntPtr handle);
}
