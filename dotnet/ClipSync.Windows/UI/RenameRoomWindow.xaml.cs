using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipSync.Protocol.Wire;

namespace ClipSync.Windows.UI;

/// <summary>
/// 修改当前房间名弹窗：校验重名并同步推送至房间内其他在线设备。
/// </summary>
public partial class RenameRoomWindow : Window
{
    private readonly string _currentRoomName;
    private readonly Func<string> _pickRandomName;
    private readonly Func<string, CancellationToken, Task<(bool Ok, string? AppliedName, string? ErrorMessage)>> _renameAsync;
    private CancellationTokenSource? _submitCts;
    private bool _submitting;

    public string RenamedRoomName { get; private set; }

    public RenameRoomWindow(
        string currentRoomName,
        Func<string> pickRandomName,
        Func<string, CancellationToken, Task<(bool Ok, string? AppliedName, string? ErrorMessage)>> renameAsync)
    {
        InitializeComponent();
        _currentRoomName = currentRoomName.Trim();
        _pickRandomName = pickRandomName;
        _renameAsync = renameAsync;
        RenamedRoomName = _currentRoomName;

        RoomNameBox.Text = _currentRoomName;

        Loaded += (_, _) =>
        {
            RoomNameBox.Focus();
            RoomNameBox.SelectAll();
        };
        Closed += (_, _) =>
        {
            _submitCts?.Cancel();
            _submitCts?.Dispose();
        };
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e)
    {
        if (ErrorText.Visibility == Visibility.Visible)
            ErrorText.Visibility = Visibility.Collapsed;
    }

    private void OnRandomNameClick(object sender, RoutedEventArgs e)
    {
        RoomNameBox.Text = _pickRandomName();
        RoomNameBox.Focus();
        RoomNameBox.SelectAll();
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CancelAndClose();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && !_submitting)
        {
            _ = ValidateAndSaveAsync();
            e.Handled = true;
        }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (!_submitting)
            _ = ValidateAndSaveAsync();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => CancelAndClose();

    private void CancelAndClose()
    {
        _submitCts?.Cancel();
        DialogResult = false;
        Close();
    }

    private async Task ValidateAndSaveAsync()
    {
        var raw = RoomNameBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            ShowError("请输入房间名");
            RoomNameBox.Focus();
            return;
        }

        var normalized = RoomNameGenerator.Normalize(raw);
        if (string.Equals(normalized, _currentRoomName, StringComparison.Ordinal))
        {
            DialogResult = false;
            Close();
            return;
        }

        _submitting = true;
        SetBusy(true);
        ErrorText.Visibility = Visibility.Collapsed;

        _submitCts?.Cancel();
        _submitCts?.Dispose();
        _submitCts = new CancellationTokenSource();

        try
        {
            var (ok, appliedName, err) = await _renameAsync(normalized, _submitCts.Token).ConfigureAwait(true);
            if (!IsLoaded) return;

            if (!ok)
            {
                ShowError(string.IsNullOrWhiteSpace(err) ? "修改房间名失败，请稍后重试" : err);
                RoomNameBox.Focus();
                RoomNameBox.SelectAll();
                return;
            }

            RenamedRoomName = string.IsNullOrWhiteSpace(appliedName) ? normalized : appliedName;
            DialogResult = true;
            Close();
        }
        catch (OperationCanceledException)
        {
            // Cancelled.
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowError($"修改失败：{ex.Message}");
        }
        finally
        {
            _submitting = false;
            if (IsLoaded)
                SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        RoomNameBox.IsEnabled = !busy;
        RandomNameBtn.IsEnabled = !busy;
        SaveButton.IsEnabled = !busy;
        SaveButton.Content = busy ? "同步中..." : "保存并同步";
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
