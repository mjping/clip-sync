using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ClipSync.Windows.Storage;
using ClipSync.Windows.SystemIntegration;
using Forms = System.Windows.Forms;

namespace ClipSync.Windows.UI;

public partial class QuickClipboardWindow : Window
{
    private const int PopupPageLimit = 60;
    private const double ShadowMarginLeft = 14;
    private const double ShadowMarginTop = 10;
    private const double ShadowMarginRight = 14;
    private const double ShadowMarginBottom = 16;

    private readonly HistoryDatabase _historyDb;
    private readonly ObservableCollection<SyncHistoryItem> _results = [];
    private readonly DispatcherTimer _searchDebounceTimer;
    private CancellationTokenSource? _queryCts;
    private IntPtr _previousForegroundHwnd;
    private bool _isClosingForExit;
    private bool _suppressDeactivate;
    private bool _handlingPinClick;

    public event Action<SyncHistoryItem, IntPtr>? PasteRequested;
    public event Action<SyncHistoryItem>? TogglePinRequested;

    public QuickClipboardWindow(HistoryDatabase historyDb)
    {
        InitializeComponent();
        _historyDb = historyDb;
        QuickList.ItemsSource = _results;

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            _ = QueryResultsAsync(SearchBox.Text.Trim(), preserveEventId: null);
        };
    }

    public void ToggleOrShow(string shortcutLabel)
    {
        if (IsVisible)
        {
            HideAndRestoreFocus(restoreFocus: true);
            return;
        }

        _previousForegroundHwnd = GlobalShortcutHost.CaptureForegroundWindow();
        var ownHwnd = new WindowInteropHelper(this).Handle;
        if (_previousForegroundHwnd == ownHwnd)
            _previousForegroundHwnd = IntPtr.Zero;

        ShortcutBadgeText.Text = shortcutLabel;

        _suppressDeactivate = true;
        try
        {
            _searchDebounceTimer.Stop();
            SearchBox.Text = string.Empty;
            SearchPlaceholder.Visibility = Visibility.Visible;
            ClearSearchBtn.Visibility = Visibility.Collapsed;

            // Load initial top items immediately so popup opens with instant content & accurate height
            var initial = _historyDb.QueryPage(null, "all", PopupPageLimit, 0);
            ApplyQueryResult(initial, preserveEventId: null);

            PositionNearCaretOrCursor();

            Opacity = 1;
            Show();
            UpdateLayout();

            var popupHwnd = new WindowInteropHelper(this).Handle;
            GlobalShortcutHost.ForceFocusPopup(popupHwnd, _previousForegroundHwnd);
            Activate();
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
        }
        finally
        {
            Dispatcher.BeginInvoke(() => _suppressDeactivate = false);
        }
    }

    public void ForceCloseForShutdown()
    {
        _queryCts?.Cancel();
        _searchDebounceTimer.Stop();
        _isClosingForExit = true;
        Close();
    }

    private async Task QueryResultsAsync(string query, string? preserveEventId)
    {
        _queryCts?.Cancel();
        _queryCts?.Dispose();
        var cts = new CancellationTokenSource();
        _queryCts = cts;
        var ct = cts.Token;

        try
        {
            var page = await Task.Run(
                () => _historyDb.QueryPage(query, "all", PopupPageLimit, 0, ct),
                ct).ConfigureAwait(true);

            if (ct.IsCancellationRequested) return;
            ApplyQueryResult(page, preserveEventId);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by next keystroke.
        }
        catch (Exception ex)
        {
            AppLogger.Warn("QuickPopup", $"Failed querying SQLite: {ex.Message}", ex);
        }
    }

    private void ApplyQueryResult(HistoryPageResult page, string? preserveEventId)
    {
        _results.Clear();
        SyncHistoryItem? preserved = null;
        foreach (var row in page.Items)
        {
            var item = SyncHistoryItem.FromRow(row);
            _results.Add(item);
            if (preserveEventId is not null && string.Equals(item.EventId, preserveEventId, StringComparison.Ordinal))
                preserved = item;
        }

        var count = _results.Count;
        CountHintText.Text = page.HasMore ? $"{count}+ / 共 {page.TotalCount} 条" : $"{count} 条";
        QuickList.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyStatePanel.Visibility = count > 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyStateText.Text = string.IsNullOrWhiteSpace(SearchBox.Text)
            ? "暂无可粘贴的剪贴板记录"
            : "未找到匹配的剪贴板内容";

        if (count == 0)
        {
            QuickList.SelectedIndex = -1;
            return;
        }

        var target = preserved ?? _results[0];
        QuickList.SelectedItem = target;
        QuickList.ScrollIntoView(target);
    }

    private void PositionNearCaretOrCursor()
    {
        int anchorScreenX;
        int anchorScreenY;
        var hasCaret = GlobalShortcutHost.TryGetCaretScreenPoint(_previousForegroundHwnd, out anchorScreenX, out anchorScreenY);

        var cursor = Forms.Control.MousePosition;
        if (!hasCaret)
        {
            anchorScreenX = cursor.X;
            anchorScreenY = cursor.Y;
        }

        var anchorPt = new System.Drawing.Point(anchorScreenX, anchorScreenY);
        var screen = Forms.Screen.FromPoint(anchorPt);
        var work = screen.WorkingArea;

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

        var anchorX = anchorScreenX / scaleX;
        var anchorY = anchorScreenY / scaleY;
        var workLeft = work.Left / scaleX;
        var workTop = work.Top / scaleY;
        var workRight = work.Right / scaleX;
        var workBottom = work.Bottom / scaleY;

        var winW = ActualWidth > 0 ? ActualWidth : Width;
        var winH = ActualHeight > 0 ? ActualHeight : 360;

        var targetLeft = anchorX - ShadowMarginLeft + (hasCaret ? 4 : -winW / 2.0 + ShadowMarginLeft);
        var targetTop = anchorY - ShadowMarginTop + (hasCaret ? 10 : 14);

        if (targetTop + winH - ShadowMarginBottom > workBottom - 8)
            targetTop = anchorY - winH + ShadowMarginBottom - 10;

        if (targetLeft + winW - ShadowMarginRight > workRight - 8)
            targetLeft = workRight - 8 - (winW - ShadowMarginRight);
        if (targetLeft + ShadowMarginLeft < workLeft + 8)
            targetLeft = workLeft + 8 - ShadowMarginLeft;

        if (targetTop + winH - ShadowMarginBottom > workBottom - 8)
            targetTop = workBottom - 8 - (winH - ShadowMarginBottom);
        if (targetTop + ShadowMarginTop < workTop + 8)
            targetTop = workTop + 8 - ShadowMarginTop;

        Left = targetLeft;
        Top = targetTop;
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        var empty = string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        if (!IsVisible) return;

        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HideAndRestoreFocus(restoreFocus: true);
            return;
        }

        if (e.Key == Key.Down)
        {
            MoveSelection(1);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Up)
        {
            MoveSelection(-1);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.PageDown)
        {
            MoveSelection(5);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.PageUp)
        {
            MoveSelection(-5);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            var selected = QuickList.SelectedItem as SyncHistoryItem;
            if (selected is null && _results.Count > 0)
                selected = _results[0];

            e.Handled = true;
            if (selected is not null)
                CommitPaste(selected);
            else
                HideAndRestoreFocus(restoreFocus: true);
            return;
        }

        if (e.Key == Key.P && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (QuickList.SelectedItem is SyncHistoryItem { CanPin: true } item)
            {
                e.Handled = true;
                TogglePinRequested?.Invoke(item);
                _ = QueryResultsAsync(SearchBox.Text.Trim(), preserveEventId: item.EventId);
            }
        }
    }

    private void MoveSelection(int delta)
    {
        var count = _results.Count;
        if (count == 0) return;

        var idx = QuickList.SelectedIndex;
        if (idx < 0)
            idx = 0;
        else
            idx = Math.Clamp(idx + delta, 0, count - 1);

        QuickList.SelectedIndex = idx;
        if (QuickList.SelectedItem is not null)
            QuickList.ScrollIntoView(QuickList.SelectedItem);
    }

    private void OnQuickPinButtonMouseUp(object sender, MouseButtonEventArgs e)
    {
        _handlingPinClick = true;
    }

    private void OnQuickPinClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _handlingPinClick = false;
        if (sender is FrameworkElement { Tag: SyncHistoryItem item })
        {
            TogglePinRequested?.Invoke(item);
            _ = QueryResultsAsync(SearchBox.Text.Trim(), preserveEventId: item.EventId);
            SearchBox.Focus();
        }
    }

    private void OnQuickListItemClick(object sender, MouseButtonEventArgs e)
    {
        if (_handlingPinClick)
        {
            _handlingPinClick = false;
            return;
        }

        if (e.OriginalSource is DependencyObject dep && HasAncestorButton(dep))
            return;

        SyncHistoryItem? clicked = null;
        if (e.OriginalSource is DependencyObject src)
        {
            var container = ItemsControl.ContainerFromElement(QuickList, src) as ListBoxItem;
            clicked = container?.DataContext as SyncHistoryItem;
        }
        clicked ??= QuickList.SelectedItem as SyncHistoryItem;

        if (clicked is not null)
        {
            e.Handled = true;
            CommitPaste(clicked);
        }
    }

    private static bool HasAncestorButton(DependencyObject source)
    {
        var cur = source;
        while (cur is not null)
        {
            if (cur is System.Windows.Controls.Button) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void CommitPaste(SyncHistoryItem item)
    {
        var targetHwnd = _previousForegroundHwnd;
        _suppressDeactivate = true;
        Hide();
        _suppressDeactivate = false;
        PasteRequested?.Invoke(item, targetHwnd);
    }

    private void HideAndRestoreFocus(bool restoreFocus)
    {
        var targetHwnd = _previousForegroundHwnd;
        _suppressDeactivate = true;
        Hide();
        _suppressDeactivate = false;

        if (restoreFocus && targetHwnd != IntPtr.Zero)
        {
            GlobalShortcutHost.ForceFocusPopup(targetHwnd, IntPtr.Zero);
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_suppressDeactivate || !IsVisible) return;
        Hide();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_isClosingForExit)
        {
            e.Cancel = true;
            Hide();
        }
    }
}
