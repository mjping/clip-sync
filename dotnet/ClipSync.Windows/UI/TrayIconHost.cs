using System.Drawing;
using ClipSync.Windows.Network;
using Forms = System.Windows.Forms;

namespace ClipSync.Windows.UI;

public sealed class TrayIconHost : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly TrayMenuWindow _menuWindow;
    private readonly Dictionary<(TrayStatusLevel, int, bool), Icon> _iconCache = new();
    private TrayStatusLevel _lastLevel = TrayStatusLevel.Idle;
    private string _lastSummary = "初始化中";
    private int _unreadFileCount;

    public event Action? OpenRequested;
    public event Action? FileNotificationClicked;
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
            Icon = GetOrCreateIcon(TrayStatusLevel.Idle, hasUnreadBadge: false),
            Visible = true
        };

        _notifyIcon.BalloonTipClicked += (_, _) => FileNotificationClicked?.Invoke();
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
        _lastLevel = snapshot.Level;
        _lastSummary = snapshot.SummaryText;
        RefreshTrayVisual();
        _menuWindow.UpdateStatus(snapshot, syncEnabled, autoStart);
    }

    /// <summary>
    /// 更新托盘未读新文件计数，未读数大于 0 时在托盘图标右上角绘制红色提示点并在悬浮文案中标注数量。
    /// </summary>
    public void SetUnreadFileCount(int count)
    {
        var clamped = Math.Max(0, count);
        if (_unreadFileCount == clamped) return;
        _unreadFileCount = clamped;
        RefreshTrayVisual();
    }

    /// <summary>
    /// 弹出系统右下角收文件气泡/通知提示，点击后可直接打开主窗口并跳转到「传文件」页。
    /// </summary>
    public void ShowFileReceivedNotification(string fileName, string senderName, string sizeLabel, string transportLabel)
    {
        var safeFile = string.IsNullOrWhiteSpace(fileName) ? "新文件" : fileName;
        var safeSender = string.IsNullOrWhiteSpace(senderName) ? "其他设备" : senderName;
        var body = $"{safeSender} 发来 {safeFile}（{sizeLabel} · {transportLabel}）\n点击查看文件传输记录";
        if (body.Length > 240)
            body = body[..237] + "...";
        _notifyIcon.ShowBalloonTip(5000, "ClipSync 收到新文件", body, Forms.ToolTipIcon.Info);
    }

    private void RefreshTrayVisual()
    {
        _notifyIcon.Icon = GetOrCreateIcon(_lastLevel, hasUnreadBadge: _unreadFileCount > 0);
        var tip = _unreadFileCount > 0
            ? $"ClipSync - {_lastSummary}（{_unreadFileCount}个新文件）"
            : $"ClipSync - {_lastSummary}";
        _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;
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

    private Icon GetOrCreateIcon(TrayStatusLevel level, bool hasUnreadBadge)
    {
        var size = Forms.SystemInformation.SmallIconSize.Width;
        var key = (level, size, hasUnreadBadge);
        if (_iconCache.TryGetValue(key, out var cached))
            return cached;

        using var bitmap = ClipSyncIcon.RenderTray(size, level, hasUnreadBadge);
        var handle = bitmap.GetHicon();
        try
        {
            var icon = (Icon)Icon.FromHandle(handle).Clone();
            _iconCache[key] = icon;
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
