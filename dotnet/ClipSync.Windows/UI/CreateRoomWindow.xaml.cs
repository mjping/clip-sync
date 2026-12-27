using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Wire;

namespace ClipSync.Windows.UI;

/// <summary>
/// 新建房间弹窗：支持随机/自定义房间名与密码，创建前校验同中转内房间名唯一。
/// </summary>
public partial class CreateRoomWindow : Window
{
    private readonly Func<string> _pickRandomName;
    private readonly Func<string, CancellationToken, Task<(bool Available, string? ErrorMessage)>> _checkNameAvailableAsync;
    private CancellationTokenSource? _checkCts;
    private bool _checking;

    public string CreatedRoomName { get; private set; } = string.Empty;
    public string CreatedPassword { get; private set; } = string.Empty;
    public bool CreatedVisibleInLobby { get; private set; } = true;

    public CreateRoomWindow(
        Func<string> pickRandomName,
        Func<string, CancellationToken, Task<(bool Available, string? ErrorMessage)>> checkNameAvailableAsync)
    {
        InitializeComponent();
        _pickRandomName = pickRandomName;
        _checkNameAvailableAsync = checkNameAvailableAsync;

        RoomNameBox.Text = _pickRandomName();
        PasswordBox.Text = SyncCrypto.GenerateSyncKey();

        Loaded += (_, _) =>
        {
            RoomNameBox.Focus();
            RoomNameBox.SelectAll();
        };
        Closed += (_, _) =>
        {
            _checkCts?.Cancel();
            _checkCts?.Dispose();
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
    }

    private void OnRandomPasswordClick(object sender, RoutedEventArgs e)
    {
        PasswordBox.Text = SyncCrypto.GenerateSyncKey();
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CancelAndClose();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && !_checking)
        {
            _ = ValidateAndCreateAsync();
            e.Handled = true;
        }
    }

    private void OnCreateClick(object sender, RoutedEventArgs e)
    {
        if (!_checking)
            _ = ValidateAndCreateAsync();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => CancelAndClose();

    private void CancelAndClose()
    {
        _checkCts?.Cancel();
        DialogResult = false;
        Close();
    }

    private async Task ValidateAndCreateAsync()
    {
        var name = RoomNameGenerator.Normalize(RoomNameBox.Text, string.Empty);
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowError("请输入房间名");
            RoomNameBox.Focus();
            return;
        }

        var pwd = PasswordBox.Text.Trim();
        if (pwd.Length < 8)
        {
            ShowError("房间密码至少需要 8 位");
            PasswordBox.Focus();
            return;
        }

        _checking = true;
        SetBusy(true);
        ErrorText.Visibility = Visibility.Collapsed;

        _checkCts?.Cancel();
        _checkCts?.Dispose();
        _checkCts = new CancellationTokenSource();

        try
        {
            var (available, err) = await _checkNameAvailableAsync(name, _checkCts.Token).ConfigureAwait(true);
            if (!IsLoaded) return;

            if (!available)
            {
                ShowError(err ?? $"房间名「{name}」已被占用，请换一个名称");
                RoomNameBox.Focus();
                RoomNameBox.SelectAll();
                return;
            }

            CreatedRoomName = name;
            CreatedPassword = pwd;
            CreatedVisibleInLobby = VisibleCheck.IsChecked == true;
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
                ShowError($"校验失败：{ex.Message}");
        }
        finally
        {
            _checking = false;
            if (IsLoaded)
                SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        RoomNameBox.IsEnabled = !busy;
        PasswordBox.IsEnabled = !busy;
        RandomNameBtn.IsEnabled = !busy;
        RandomPasswordBtn.IsEnabled = !busy;
        VisibleCheck.IsEnabled = !busy;
        CreateButton.IsEnabled = !busy;
        CreateButton.Content = busy ? "检查名称中..." : "创建并进入";
    }

    private void ShowError(string msg)
    {
        ErrorText.Text = msg;
        ErrorText.Visibility = Visibility.Visible;
    }
}
