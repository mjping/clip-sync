using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ClipSync.Windows.Network;
using Forms = System.Windows.Forms;
using MediaColor = System.Windows.Media.Color;

namespace ClipSync.Windows.UI;

public partial class TrayMenuWindow : Window
{
    private const double ShadowMarginLeft = 14;
    private const double ShadowMarginTop = 10;
    private const double ShadowMarginRight = 14;
    private const double ShadowMarginBottom = 16;

    private bool _autoStartEnabled;
    private bool _isClosingForExit;

    public event Action? OpenRequested;
    public event Action? TogglePauseRequested;
    public event Action? ReconnectRequested;
    public event Action<bool>? AutoStartToggled;
    public event Action? ExitRequested;

    public TrayMenuWindow(bool autoStartEnabled)
    {
        InitializeComponent();
        _autoStartEnabled = autoStartEnabled;
        ApplyAutoStartVisual(autoStartEnabled);
    }

    public void UpdateStatus(SyncStatusSnapshot snapshot, bool syncEnabled, bool autoStart)
    {
        _autoStartEnabled = autoStart;
        StatusSummaryText.Text = snapshot.SummaryText;
        PauseLabelText.Text = syncEnabled ? "暂停同步" : "恢复同步";
        PauseIconText.Text = syncEnabled ? "\uE769" : "\uE768";
        ApplyAutoStartVisual(autoStart);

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
    }

    public void ShowAtCursor()
    {
        var cursor = Forms.Control.MousePosition;
        var screen = Forms.Screen.FromPoint(cursor);
        var work = screen.WorkingArea;

        // Show once off-screen to get exact DPI and measured size without flicker
        if (!IsLoaded)
        {
            Opacity = 0;
            Left = -10_000;
            Top = -10_000;
            Show();
            UpdateLayout();
        }
        else
        {
            Opacity = 0;
            Show();
            UpdateLayout();
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        var cursorX = cursor.X / scaleX;
        var cursorY = cursor.Y / scaleY;
        var workLeft = work.Left / scaleX;
        var workTop = work.Top / scaleY;
        var workRight = work.Right / scaleX;
        var workBottom = work.Bottom / scaleY;

        var menuW = ActualWidth;
        var menuH = ActualHeight;

        // Open neatly above cursor (typical bottom taskbar) or below if near top edge
        var cardWidth = menuW - ShadowMarginLeft - ShadowMarginRight;
        var cardHeight = menuH - ShadowMarginTop - ShadowMarginBottom;

        var targetLeft = cursorX - cardWidth / 2.0 - ShadowMarginLeft;
        var targetTop = cursorY - cardHeight - ShadowMarginTop - 8;

        if (targetTop + ShadowMarginTop < workTop)
            targetTop = cursorY - ShadowMarginTop + 8;

        if (targetLeft + menuW - ShadowMarginRight > workRight - 6)
            targetLeft = workRight - 6 - (menuW - ShadowMarginRight);
        if (targetLeft + ShadowMarginLeft < workLeft + 6)
            targetLeft = workLeft + 6 - ShadowMarginLeft;

        if (targetTop + menuH - ShadowMarginBottom > workBottom - 6)
            targetTop = workBottom - 6 - (menuH - ShadowMarginBottom);

        Left = targetLeft;
        Top = targetTop;
        Opacity = 1;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            _ = SetForegroundWindow(hwnd);
        Activate();
    }

    public void SetAutoStart(bool enabled)
    {
        _autoStartEnabled = enabled;
        ApplyAutoStartVisual(enabled);
    }

    public void ForceCloseForShutdown()
    {
        _isClosingForExit = true;
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_isClosingForExit)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void ApplyAutoStartVisual(bool enabled)
    {
        AutoStartBadge.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HideMenu()
    {
        if (!_isClosingForExit && IsVisible)
            Hide();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e) => HideMenu();

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            HideMenu();
            e.Handled = true;
        }
    }

    private void OnOpenClick(object sender, RoutedEventArgs e)
    {
        HideMenu();
        OpenRequested?.Invoke();
    }

    private void OnTogglePauseClick(object sender, RoutedEventArgs e)
    {
        HideMenu();
        TogglePauseRequested?.Invoke();
    }

    private void OnReconnectClick(object sender, RoutedEventArgs e)
    {
        HideMenu();
        ReconnectRequested?.Invoke();
    }

    private void OnAutoStartClick(object sender, RoutedEventArgs e)
    {
        var next = !_autoStartEnabled;
        _autoStartEnabled = next;
        ApplyAutoStartVisual(next);
        HideMenu();
        AutoStartToggled?.Invoke(next);
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        HideMenu();
        ExitRequested?.Invoke();
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
