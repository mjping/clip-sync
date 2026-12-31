using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ClipSync.Protocol.Wire;
using ClipSync.Windows.Storage;
using ClipSync.Windows.SystemIntegration;
using Forms = System.Windows.Forms;
using MediaColor = System.Windows.Media.Color;

namespace ClipSync.Windows.UI;

public partial class QuickClipboardWindow : Window
{
    private const int PopupPageLimit = 60;
    private const double ShadowMarginLeft = 14;
    private const double ShadowMarginTop = 10;
    private const double ShadowMarginRight = 14;
    private const double ShadowMarginBottom = 16;

    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMButtonDown = 0x0207;
    private const int WmXButtonDown = 0x020B;

    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExAppWindow = 0x00040000L;
    private const uint EventSystemForeground = 0x0003;
    private const uint EventSystemSwitchStart = 0x0014;
    private const uint WinEventOutOfContext = 0x0000;

    private static readonly string[] FilterOrder = ["all", ProtocolConstants.KindText, ProtocolConstants.KindImage];

    private static readonly SolidColorBrush ActivePillBg = CreateFrozenBrush(230, 248, 243);     // #E6F8F3
    private static readonly SolidColorBrush ActivePillBorder = CreateFrozenBrush(167, 232, 212); // #A7E8D4
    private static readonly SolidColorBrush ActivePillFg = CreateFrozenBrush(4, 120, 87);        // #047857
    private static readonly SolidColorBrush InactivePillBg = System.Windows.Media.Brushes.Transparent;
    private static readonly SolidColorBrush InactivePillBorder = System.Windows.Media.Brushes.Transparent;
    private static readonly SolidColorBrush InactivePillFg = CreateFrozenBrush(100, 116, 139);   // #64748B

    private readonly HistoryDatabase _historyDb;
    private readonly ObservableCollection<SyncHistoryItem> _results = [];
    private readonly DispatcherTimer _searchDebounceTimer;
    private CancellationTokenSource? _queryCts;
    private IntPtr _previousForegroundHwnd;
    private IntPtr _popupHwnd;
    private IntPtr _mouseHook;
    private LowLevelMouseProc? _mouseHookProc;
    private IntPtr _foregroundHook;
    private IntPtr _switchStartHook;
    private WinEventDelegate? _winEventProc;
    private volatile bool _hasCardRect;
    private int _cardLeft;
    private int _cardTop;
    private int _cardRight;
    private int _cardBottom;
    private double? _savedLeft;
    private double? _savedTop;
    private string _kindFilter = "all";
    private string _currentQuery = string.Empty;
    private bool _hasMore;
    private int _totalCount;
    private bool _isLoadingMore;
    private bool _isClosingForExit;
    private bool _suppressDeactivate;
    private bool _isModalDialogOpen;
    private bool _handlingPinClick;

    public event Action<SyncHistoryItem, IntPtr>? PasteRequested;
    public event Action<SyncHistoryItem>? TogglePinRequested;
    public event Action<SyncHistoryItem>? DeleteRequested;
    public event Action<double?, double?>? PositionChanged;

    public QuickClipboardWindow(HistoryDatabase historyDb, double? savedLeft = null, double? savedTop = null)
    {
        InitializeComponent();
        _historyDb = historyDb;
        _savedLeft = savedLeft;
        _savedTop = savedTop;
        QuickList.ItemsSource = _results;
        ApplyFilterPillVisuals();

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            _currentQuery = SearchBox.Text.Trim();
            _ = QueryResultsAsync(_currentQuery, _kindFilter, preserveEventId: null);
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyToolWindowStyle();
    }

    private void ApplyToolWindowStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var exStyle = GetWindowLongPtrCompat(hwnd, GwlExStyle).ToInt64();
        var updated = (exStyle | WsExToolWindow) & ~WsExAppWindow;
        if (updated != exStyle)
            _ = SetWindowLongPtrCompat(hwnd, GwlExStyle, new IntPtr(updated));
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(MediaColor.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public void ToggleOrShow(string shortcutLabel)
    {
        if (_isModalDialogOpen)
        {
            // 模态确认框展示期间禁止隐藏 Owner，避免弹窗被遮盖导致浮窗假死
            foreach (Window owned in OwnedWindows)
            {
                if (owned.IsVisible)
                {
                    owned.Activate();
                    break;
                }
            }
            return;
        }

        if (IsVisible)
        {
            HidePopupInternal(restoreFocus: true);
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
            ResetQueryCts();
            _searchDebounceTimer.Stop();
            _isLoadingMore = false;
            _kindFilter = "all";
            _currentQuery = string.Empty;
            ApplyFilterPillVisuals();

            SearchBox.Text = string.Empty;
            SearchPlaceholder.Visibility = Visibility.Visible;
            ClearSearchBtn.Visibility = Visibility.Collapsed;

            // Load initial top page synchronously so popup opens with instant content & accurate height
            var initial = _historyDb.QueryPage(null, _kindFilter, PopupPageLimit, 0);
            ApplyQueryResult(initial, preserveEventId: null);

            ShowAtFixedPosition();

            _popupHwnd = new WindowInteropHelper(this).Handle;
            ApplyToolWindowStyle();
            GlobalShortcutHost.ForceFocusPopup(_popupHwnd, _previousForegroundHwnd);
            Activate();
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);

            ScrollQuickListToTop();
            UpdatePopupHitRect();
            StartOutsideClickWatch();
        }
        finally
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (IsVisible && _popupHwnd != IntPtr.Zero && GlobalShortcutHost.CaptureForegroundWindow() != _popupHwnd)
                {
                    GlobalShortcutHost.ForceFocusPopup(_popupHwnd, _previousForegroundHwnd);
                    Activate();
                    SearchBox.Focus();
                    Keyboard.Focus(SearchBox);
                }
                _suppressDeactivate = false;
                if (IsVisible)
                {
                    UpdatePopupHitRect();
                    StartForegroundWatch();
                }
            });
        }
    }

    public void ForceCloseForShutdown()
    {
        StopOutsideClickWatch();
        ResetQueryCts();
        _searchDebounceTimer.Stop();
        _isClosingForExit = true;
        foreach (Window owned in OwnedWindows.Cast<Window>().ToArray())
        {
            try { owned.Close(); } catch { }
        }
        Close();
    }

    private void ResetQueryCts()
    {
        var old = _queryCts;
        _queryCts = null;
        try { old?.Cancel(); } catch { }
        try { old?.Dispose(); } catch { }
    }

    private async Task QueryResultsAsync(string query, string kindFilter, string? preserveEventId, int limit = PopupPageLimit)
    {
        _queryCts?.Cancel();
        _queryCts?.Dispose();
        var cts = new CancellationTokenSource();
        _queryCts = cts;
        var ct = cts.Token;
        _isLoadingMore = false;

        try
        {
            var page = await Task.Run(
                () => _historyDb.QueryPage(query, kindFilter, limit, 0, ct),
                ct).ConfigureAwait(true);

            if (ct.IsCancellationRequested ||
                !string.Equals(query, _currentQuery, StringComparison.Ordinal) ||
                !string.Equals(kindFilter, _kindFilter, StringComparison.Ordinal))
                return;

            ApplyQueryResult(page, preserveEventId);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by next keystroke or filter change.
        }
        catch (Exception ex)
        {
            AppLogger.Warn("QuickPopup", $"Failed querying SQLite: {ex.Message}", ex);
        }
    }

    private async Task LoadMoreResultsAsync(bool selectNextAfterLoad = false)
    {
        if (_isLoadingMore || !_hasMore || !IsVisible) return;

        var cts = _queryCts;
        var ct = cts?.Token ?? CancellationToken.None;
        var query = _currentQuery;
        var kind = _kindFilter;
        var offset = _results.Count;

        _isLoadingMore = true;
        try
        {
            var page = await Task.Run(
                () => _historyDb.QueryPage(query, kind, PopupPageLimit, offset, ct),
                ct).ConfigureAwait(true);

            if (ct.IsCancellationRequested ||
                !IsVisible ||
                !string.Equals(query, _currentQuery, StringComparison.Ordinal) ||
                !string.Equals(kind, _kindFilter, StringComparison.Ordinal))
                return;

            var existingIds = _results.Select(i => i.EventId).ToHashSet(StringComparer.Ordinal);
            var addedCount = 0;
            foreach (var row in page.Items)
            {
                if (existingIds.Add(row.EventId))
                {
                    _results.Add(SyncHistoryItem.FromRow(row));
                    addedCount++;
                }
            }

            _hasMore = page.HasMore && addedCount > 0;
            _totalCount = page.TotalCount;
            UpdateCountHint();

            if (selectNextAfterLoad && addedCount > 0 && offset < _results.Count)
            {
                QuickList.SelectedIndex = offset;
                QuickList.ScrollIntoView(_results[offset]);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled by newer query or popup close.
        }
        catch (Exception ex)
        {
            AppLogger.Warn("QuickPopup", $"Failed loading next popup page: {ex.Message}", ex);
        }
        finally
        {
            _isLoadingMore = false;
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

        _hasMore = page.HasMore;
        _totalCount = page.TotalCount;
        UpdateCountHint();

        var count = _results.Count;
        QuickList.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyStatePanel.Visibility = count > 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyStateText.Text = !string.IsNullOrWhiteSpace(_currentQuery)
            ? "未找到匹配的剪贴板内容"
            : _kindFilter switch
            {
                ProtocolConstants.KindImage => "暂无图片剪贴板记录",
                ProtocolConstants.KindText => "暂无文本剪贴板记录",
                _ => "暂无可粘贴的剪贴板记录"
            };

        if (count == 0)
        {
            QuickList.SelectedIndex = -1;
        }
        else
        {
            var target = preserved ?? _results[0];
            QuickList.SelectedItem = target;
            if (preserved is null)
                ScrollQuickListToTop();
            QuickList.ScrollIntoView(target);
        }

        if (IsVisible)
            Dispatcher.BeginInvoke(DispatcherPriority.Render, UpdatePopupHitRect);
    }

    private void UpdateCountHint()
    {
        var loaded = _results.Count;
        var unfiltered = string.IsNullOrWhiteSpace(_currentQuery) && _kindFilter == "all";
        if (_hasMore)
        {
            CountHintText.Text = unfiltered
                ? $"{loaded} / {_totalCount} 条"
                : $"{loaded}+ 条";
        }
        else
        {
            CountHintText.Text = $"{loaded} 条";
        }
    }

    private void ShowAtFixedPosition()
    {
        if (!IsLoaded)
        {
            // Realize HWND once off-screen to get exact DPI and rendered size without flicker
            Opacity = 0;
            Left = -10_000;
            Top = -10_000;
            Show();
            UpdateLayout();
        }
        else
        {
            // Measure while still hidden so we only call Show() ONCE on 2nd+ open
            Measure(new System.Windows.Size(Width, MaxHeight));
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        var winW = ActualWidth > 0 ? ActualWidth : Width;
        var measuredH = DesiredSize.Height > 0 ? Math.Min(DesiredSize.Height, MaxHeight) : 0;
        var winH = IsLoaded && IsVisible && ActualHeight > 0
            ? ActualHeight
            : (measuredH > 0 ? measuredH : (ActualHeight > 0 ? ActualHeight : 380));

        double targetLeft;
        double targetTop;

        if (_savedLeft.HasValue && _savedTop.HasValue &&
            TryClampSavedPosition(_savedLeft.Value, _savedTop.Value, winW, winH, scaleX, scaleY, out targetLeft, out targetTop))
        {
            // Keep user's remembered custom drag position (clamped to its monitor)
        }
        else
        {
            var screen = ResolveActiveScreen();
            (targetLeft, targetTop) = ComputeDefaultCenteredPosition(screen.WorkingArea, winW, winH, scaleX, scaleY);
        }

        Left = targetLeft;
        Top = targetTop;
        Opacity = 1;

        if (!IsVisible)
            Show();
        UpdateLayout();

        // Keep top edge anchored if height expands, only clamping bottom if it overflows working area
        var finalH = ActualHeight > 0 ? ActualHeight : winH;
        var currentScreen = ResolveScreenForWindow(Left, Top, winW, finalH, scaleX, scaleY);
        var workBottom = currentScreen.WorkingArea.Bottom / scaleY;
        var workTop = currentScreen.WorkingArea.Top / scaleY;
        if (Top + finalH - ShadowMarginBottom > workBottom - 8)
            Top = Math.Max(workTop + 8 - ShadowMarginTop, workBottom - 8 - (finalH - ShadowMarginBottom));
    }

    private Forms.Screen ResolveActiveScreen()
    {
        if (_previousForegroundHwnd != IntPtr.Zero)
        {
            try
            {
                return Forms.Screen.FromHandle(_previousForegroundHwnd);
            }
            catch
            {
                // Fall back to primary screen below.
            }
        }
        return Forms.Screen.PrimaryScreen ?? Forms.Screen.FromPoint(Forms.Control.MousePosition);
    }

    private static Forms.Screen ResolveScreenForWindow(
        double left,
        double top,
        double winW,
        double winH,
        double scaleX,
        double scaleY)
    {
        var centerPt = new System.Drawing.Point(
            (int)Math.Round((left + winW / 2.0) * scaleX),
            (int)Math.Round((top + Math.Min(winH, 240) / 2.0) * scaleY));
        return Forms.Screen.FromPoint(centerPt);
    }

    private static bool TryClampSavedPosition(
        double savedLeft,
        double savedTop,
        double winW,
        double winH,
        double scaleX,
        double scaleY,
        out double clampedLeft,
        out double clampedTop)
    {
        clampedLeft = savedLeft;
        clampedTop = savedTop;

        var centerPt = new System.Drawing.Point(
            (int)Math.Round((savedLeft + winW / 2.0) * scaleX),
            (int)Math.Round((savedTop + Math.Min(winH, 240) / 2.0) * scaleY));

        Forms.Screen? owner = null;
        foreach (var screen in Forms.Screen.AllScreens)
        {
            if (screen.Bounds.Contains(centerPt))
            {
                owner = screen;
                break;
            }
        }
        if (owner is null) return false;

        var work = owner.WorkingArea;
        var workLeft = work.Left / scaleX;
        var workTop = work.Top / scaleY;
        var workRight = work.Right / scaleX;
        var workBottom = work.Bottom / scaleY;

        var minLeft = workLeft + 8 - ShadowMarginLeft;
        var maxLeft = Math.Max(minLeft, workRight - 8 - (winW - ShadowMarginRight));
        var minTop = workTop + 8 - ShadowMarginTop;
        var maxTop = Math.Max(minTop, workBottom - 8 - (winH - ShadowMarginBottom));

        clampedLeft = Math.Clamp(savedLeft, minLeft, maxLeft);
        clampedTop = Math.Clamp(savedTop, minTop, maxTop);
        return true;
    }

    private (double Left, double Top) ComputeDefaultCenteredPosition(
        System.Drawing.Rectangle workArea,
        double winW,
        double winH,
        double scaleX,
        double scaleY)
    {
        var workLeft = workArea.Left / scaleX;
        var workTop = workArea.Top / scaleY;
        var workWidth = workArea.Width / scaleX;
        var workHeight = workArea.Height / scaleY;
        var workBottom = workArea.Bottom / scaleY;

        var cardW = winW - ShadowMarginLeft - ShadowMarginRight;
        var targetLeft = workLeft + (workWidth - cardW) / 2.0 - ShadowMarginLeft;

        // Upper-middle anchor (Raycast / PowerToys style) so search box stays steady while list resizes
        var desiredTopOffset = Math.Max(36, workHeight * 0.16);
        var targetTop = workTop + desiredTopOffset - ShadowMarginTop;

        var maxAllowedHeight = Math.Max(winH, Math.Min(MaxHeight, workHeight - 24));
        var maxTopForFullPopup = workBottom - 12 - (maxAllowedHeight - ShadowMarginBottom);
        if (targetTop > maxTopForFullPopup)
            targetTop = Math.Max(workTop + 12 - ShadowMarginTop, maxTopForFullPopup);

        return (targetLeft, targetTop);
    }

    private void OnDragBarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && HasAncestorInteractive(dep))
            return;

        if (e.ClickCount == 2)
        {
            e.Handled = true;
            _savedLeft = null;
            _savedTop = null;
            PositionChanged?.Invoke(null, null);

            var dpi = VisualTreeHelper.GetDpi(this);
            var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
            var winW = ActualWidth > 0 ? ActualWidth : Width;
            var winH = ActualHeight > 0 ? ActualHeight : 380;
            var screen = ResolveScreenForWindow(Left, Top, winW, winH, scaleX, scaleY);
            var (centeredLeft, centeredTop) = ComputeDefaultCenteredPosition(screen.WorkingArea, winW, winH, scaleX, scaleY);
            Left = centeredLeft;
            Top = centeredTop;
            UpdatePopupHitRect();
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
            return;
        }

        if (e.ButtonState != MouseButtonState.Pressed)
            return;

        e.Handled = true;
        _suppressDeactivate = true;
        try
        {
            DragMove();
        }
        catch
        {
            // Ignore transient DragMove interruption if mouse released mid-drag.
        }
        finally
        {
            _suppressDeactivate = false;
        }

        _savedLeft = Left;
        _savedTop = Top;
        PositionChanged?.Invoke(_savedLeft, _savedTop);
        UpdatePopupHitRect();
        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
    }

    private static bool HasAncestorInteractive(DependencyObject source)
    {
        var cur = source;
        while (cur is not null)
        {
            if (cur is System.Windows.Controls.Button or System.Windows.Controls.TextBox)
                return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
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

    private void OnFilterAllClick(object sender, RoutedEventArgs e) => SetKindFilter("all");
    private void OnFilterTextClick(object sender, RoutedEventArgs e) => SetKindFilter(ProtocolConstants.KindText);
    private void OnFilterImageClick(object sender, RoutedEventArgs e) => SetKindFilter(ProtocolConstants.KindImage);

    private void CycleKindFilter(int delta)
    {
        var currentIdx = Array.IndexOf(FilterOrder, _kindFilter);
        if (currentIdx < 0) currentIdx = 0;
        var nextIdx = (currentIdx + delta + FilterOrder.Length) % FilterOrder.Length;
        SetKindFilter(FilterOrder[nextIdx]);
    }

    private void SetKindFilter(string kind)
    {
        if (string.Equals(_kindFilter, kind, StringComparison.Ordinal))
        {
            SearchBox.Focus();
            return;
        }

        _kindFilter = kind;
        ApplyFilterPillVisuals();
        _searchDebounceTimer.Stop();
        _currentQuery = SearchBox.Text.Trim();
        _ = QueryResultsAsync(_currentQuery, _kindFilter, preserveEventId: null);
        SearchBox.Focus();
    }

    private void ApplyFilterPillVisuals()
    {
        ApplyPillStyle(FilterAllBtn, _kindFilter == "all");
        ApplyPillStyle(FilterTextBtn, _kindFilter == ProtocolConstants.KindText);
        ApplyPillStyle(FilterImageBtn, _kindFilter == ProtocolConstants.KindImage);
    }

    private static void ApplyPillStyle(System.Windows.Controls.Button btn, bool active)
    {
        btn.Background = active ? ActivePillBg : InactivePillBg;
        btn.BorderBrush = active ? ActivePillBorder : InactivePillBorder;
        btn.Foreground = active ? ActivePillFg : InactivePillFg;
        btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void OnQuickListScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_hasMore || _isLoadingMore || !IsVisible) return;
        if (e.ExtentHeight <= 0) return;

        var remaining = e.ExtentHeight - (e.VerticalOffset + e.ViewportHeight);
        if (remaining < 160)
            _ = LoadMoreResultsAsync(selectNextAfterLoad: false);
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            e.Handled = true;
            HidePopupInternal(restoreFocus: true);
            return;
        }

        if (key == Key.Tab && (mods & ModifierKeys.Alt) == ModifierKeys.Alt)
        {
            HidePopupInternal(restoreFocus: false);
            return;
        }

        if (key == Key.Tab && (mods == ModifierKeys.None || mods == ModifierKeys.Shift))
        {
            CycleKindFilter(mods == ModifierKeys.Shift ? -1 : 1);
            e.Handled = true;
            return;
        }

        if (mods == ModifierKeys.Alt && (key == Key.Left || key == Key.Right))
        {
            CycleKindFilter(key == Key.Left ? -1 : 1);
            e.Handled = true;
            return;
        }

        if (mods == ModifierKeys.Control && (key == Key.Home || key == Key.Up))
        {
            JumpToTop();
            e.Handled = true;
            return;
        }

        if (key == Key.Down && mods == ModifierKeys.None)
        {
            MoveSelection(1);
            e.Handled = true;
            return;
        }

        if (key == Key.Up && mods == ModifierKeys.None)
        {
            MoveSelection(-1);
            e.Handled = true;
            return;
        }

        if (key == Key.PageDown)
        {
            MoveSelection(5);
            e.Handled = true;
            return;
        }

        if (key == Key.PageUp)
        {
            MoveSelection(-5);
            e.Handled = true;
            return;
        }

        if (key == Key.Enter)
        {
            var selected = QuickList.SelectedItem as SyncHistoryItem;
            if (selected is null && _results.Count > 0)
                selected = _results[0];

            e.Handled = true;
            if (selected is not null)
                CommitPaste(selected);
            else
                HidePopupInternal(restoreFocus: true);
            return;
        }

        if (key == Key.P && (mods & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (QuickList.SelectedItem is SyncHistoryItem { CanPin: true } item)
            {
                e.Handled = true;
                TogglePinRequested?.Invoke(item);
                var keepCount = Math.Clamp(_results.Count, PopupPageLimit, 300);
                _ = QueryResultsAsync(_currentQuery, _kindFilter, preserveEventId: item.EventId, limit: keepCount);
            }
            return;
        }

        if (key == Key.Delete && (mods & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (QuickList.SelectedItem is SyncHistoryItem delItem)
            {
                e.Handled = true;
                RequestDeleteFromPopup(delItem);
            }
        }
    }

    private void JumpToTop()
    {
        if (_results.Count == 0) return;
        QuickList.SelectedIndex = 0;
        ScrollQuickListToTop();
        QuickList.ScrollIntoView(_results[0]);
    }

    private void ScrollQuickListToTop()
    {
        FindVisualChild<ScrollViewer>(QuickList)?.ScrollToTop();
    }

    private void MoveSelection(int delta)
    {
        var count = _results.Count;
        if (count == 0) return;

        var idx = QuickList.SelectedIndex;
        if (idx < 0)
        {
            idx = 0;
        }
        else if (delta > 0 && idx >= count - 1 && _hasMore)
        {
            _ = LoadMoreResultsAsync(selectNextAfterLoad: true);
            return;
        }
        else
        {
            idx = Math.Clamp(idx + delta, 0, count - 1);
        }

        QuickList.SelectedIndex = idx;
        if (QuickList.SelectedItem is not null)
            QuickList.ScrollIntoView(QuickList.SelectedItem);

        if (delta > 0 && _hasMore && !_isLoadingMore && idx >= count - 8)
            _ = LoadMoreResultsAsync(selectNextAfterLoad: false);
    }

    private void OnQuickPinButtonMouseUp(object sender, MouseButtonEventArgs e)
    {
        _handlingPinClick = true;
    }

    private void OnQuickDeleteButtonMouseUp(object sender, MouseButtonEventArgs e)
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
            var keepCount = Math.Clamp(_results.Count, PopupPageLimit, 300);
            _ = QueryResultsAsync(_currentQuery, _kindFilter, preserveEventId: item.EventId, limit: keepCount);
            SearchBox.Focus();
        }
    }

    private void OnQuickDeleteClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _handlingPinClick = false;
        if (sender is FrameworkElement { Tag: SyncHistoryItem item })
        {
            RequestDeleteFromPopup(item);
        }
    }

    private void RequestDeleteFromPopup(SyncHistoryItem item)
    {
        if (_isModalDialogOpen) return;
        if (item.IsPinned)
        {
            _isModalDialogOpen = true;
            _suppressDeactivate = true;
            StopOutsideClickWatch();
            try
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
                {
                    if (IsVisible)
                    {
                        Activate();
                        SearchBox.Focus();
                        Keyboard.Focus(SearchBox);
                    }
                    return;
                }
            }
            finally
            {
                _isModalDialogOpen = false;
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    _suppressDeactivate = false;
                    if (IsVisible)
                    {
                        UpdatePopupHitRect();
                        StartOutsideClickWatch();
                        StartForegroundWatch();
                        SearchBox.Focus();
                        Keyboard.Focus(SearchBox);
                    }
                });
            }
        }

        DeleteRequested?.Invoke(item);
        if (IsVisible)
            SearchBox.Focus();
    }

    public void RemoveItemByEventId(string eventId)
    {
        if (string.IsNullOrWhiteSpace(eventId)) return;
        Dispatcher.Invoke(() =>
        {
            var idx = -1;
            for (var i = 0; i < _results.Count; i++)
            {
                if (string.Equals(_results[i].EventId, eventId, StringComparison.Ordinal))
                {
                    idx = i;
                    break;
                }
            }

            if (idx < 0) return;
            var wasSelected = QuickList.SelectedIndex == idx;
            _results.RemoveAt(idx);
            _totalCount = Math.Max(0, _totalCount - 1);
            UpdateCountHint();

            var count = _results.Count;
            QuickList.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyStatePanel.Visibility = count > 0 ? Visibility.Collapsed : Visibility.Visible;
            if (count == 0)
            {
                QuickList.SelectedIndex = -1;
            }
            else if (wasSelected || QuickList.SelectedIndex < 0)
            {
                var nextIdx = Math.Clamp(idx, 0, count - 1);
                QuickList.SelectedIndex = nextIdx;
                QuickList.ScrollIntoView(_results[nextIdx]);
            }

            if (IsVisible)
                Dispatcher.BeginInvoke(DispatcherPriority.Render, UpdatePopupHitRect);
        });
    }

    /// <summary>
    /// 批量清空或同步移除剪贴板历史后，若快捷浮窗当前可见则立即刷新列表。
    /// </summary>
    public void ReloadIfVisible()
    {
        Dispatcher.Invoke(() =>
        {
            if (IsVisible)
                _ = QueryResultsAsync(_currentQuery, _kindFilter, preserveEventId: null);
        });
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

    private static T? FindVisualChild<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private void CommitPaste(SyncHistoryItem item)
    {
        var targetHwnd = _previousForegroundHwnd;
        HidePopupInternal(restoreFocus: false);
        PasteRequested?.Invoke(item, targetHwnd);
    }

    private void HidePopupInternal(bool restoreFocus)
    {
        if (_isModalDialogOpen && !_isClosingForExit) return;

        StopOutsideClickWatch();
        _hasCardRect = false;
        ResetQueryCts();
        _searchDebounceTimer.Stop();
        _isLoadingMore = false;

        var targetHwnd = _previousForegroundHwnd;
        _suppressDeactivate = true;
        try
        {
            if (IsVisible)
                Hide();
        }
        finally
        {
            _suppressDeactivate = false;
        }

        if (restoreFocus && targetHwnd != IntPtr.Zero)
        {
            GlobalShortcutHost.ForceFocusPopup(targetHwnd, IntPtr.Zero);
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_suppressDeactivate || _isModalDialogOpen || !IsVisible) return;
        HidePopupInternal(restoreFocus: false);
    }

    private void OnWindowIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            StopOutsideClickWatch();
            _hasCardRect = false;
        }
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsVisible)
            UpdatePopupHitRect();
    }

    private void OnWindowLocationChanged(object? sender, EventArgs e)
    {
        if (IsVisible)
            UpdatePopupHitRect();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_isClosingForExit)
        {
            e.Cancel = true;
            HidePopupInternal(restoreFocus: false);
        }
        else
        {
            StopOutsideClickWatch();
        }
    }

    private void UpdatePopupHitRect()
    {
        if (!IsVisible || RootCard is null || RootCard.ActualWidth <= 0 || RootCard.ActualHeight <= 0)
        {
            _hasCardRect = false;
            return;
        }

        try
        {
            var tl = RootCard.PointToScreen(new System.Windows.Point(0, 0));
            var br = RootCard.PointToScreen(new System.Windows.Point(RootCard.ActualWidth, RootCard.ActualHeight));
            _cardLeft = (int)Math.Floor(tl.X);
            _cardTop = (int)Math.Floor(tl.Y);
            _cardRight = (int)Math.Ceiling(br.X);
            _cardBottom = (int)Math.Ceiling(br.Y);
            _hasCardRect = _cardRight > _cardLeft && _cardBottom > _cardTop;
        }
        catch
        {
            _hasCardRect = false;
        }
    }

    private void StartOutsideClickWatch()
    {
        if (_mouseHook != IntPtr.Zero) return;
        _mouseHookProc ??= MouseHookCallback;
        var hMod = GetModuleHandle(null);
        _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseHookProc, hMod, 0);
        if (_mouseHook == IntPtr.Zero)
            AppLogger.Warn("QuickPopup", $"Failed installing outside-click watch hook (err={Marshal.GetLastWin32Error()}).");
    }

    private void StartForegroundWatch()
    {
        _winEventProc ??= WinEventCallback;
        if (_foregroundHook == IntPtr.Zero)
        {
            _foregroundHook = SetWinEventHook(
                EventSystemForeground, EventSystemForeground,
                IntPtr.Zero, _winEventProc, 0, 0, WinEventOutOfContext);
        }
        if (_switchStartHook == IntPtr.Zero)
        {
            _switchStartHook = SetWinEventHook(
                EventSystemSwitchStart, EventSystemSwitchStart,
                IntPtr.Zero, _winEventProc, 0, 0, WinEventOutOfContext);
        }
    }

    private void StopOutsideClickWatch()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            _ = UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        if (_foregroundHook != IntPtr.Zero)
        {
            _ = UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }
        if (_switchStartHook != IntPtr.Zero)
        {
            _ = UnhookWinEvent(_switchStartHook);
            _switchStartHook = IntPtr.Zero;
        }
    }

    private void WinEventCallback(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (!IsVisible || _suppressDeactivate) return;

        if (eventType == EventSystemSwitchStart ||
            (eventType == EventSystemForeground && hwnd != IntPtr.Zero && hwnd != _popupHwnd))
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
            {
                if (IsVisible && !_suppressDeactivate)
                    HidePopupInternal(restoreFocus: false);
            });
        }
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = wParam.ToInt32();
            if (msg is WmLButtonDown or WmRButtonDown or WmMButtonDown or WmXButtonDown)
            {
                if (IsCursorOutsidePopup())
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
                    {
                        if (IsVisible && !_suppressDeactivate)
                            HidePopupInternal(restoreFocus: false);
                    });
                }
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private bool IsCursorOutsidePopup()
    {
        if (!GetCursorPos(out var pt))
            return false;

        if (_hasCardRect)
            return pt.X < _cardLeft || pt.X > _cardRight || pt.Y < _cardTop || pt.Y > _cardBottom;

        if (_popupHwnd != IntPtr.Zero && GetWindowRect(_popupHwnd, out var rect))
            return pt.X < rect.Left || pt.X > rect.Right || pt.Y < rect.Top || pt.Y > rect.Bottom;

        return false;
    }

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private static IntPtr GetWindowLongPtrCompat(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);

    private static IntPtr SetWindowLongPtrCompat(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : SetWindowLong32(hWnd, nIndex, dwNewLong);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
}
