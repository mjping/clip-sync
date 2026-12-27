using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ClipSync.Windows.Network;
using MediaColor = System.Windows.Media.Color;

namespace ClipSync.Windows.UI;

/// <summary>
/// 点击房间大厅中他人房间后的密码校验与进入弹窗（验密通过前不中断原房间连接）。
/// </summary>
public partial class JoinRoomWindow : Window
{
    private readonly LobbyRoomDisplayItem _room;
    private readonly Func<LobbyRoomDisplayItem, string, CancellationToken, Task<RoomLobbyClient.PasswordVerifyResult>> _verifyAsync;
    private CancellationTokenSource? _verifyCts;
    private bool _verifying;

    public string VerifiedPassword { get; private set; } = string.Empty;
    public bool FilesOnly { get; private set; }
    public bool RequestedLanPairing { get; private set; }

    public JoinRoomWindow(
        LobbyRoomDisplayItem room,
        Func<LobbyRoomDisplayItem, string, CancellationToken, Task<RoomLobbyClient.PasswordVerifyResult>> verifyAsync,
        string? initialError = null)
    {
        InitializeComponent();
        _room = room;
        _verifyAsync = verifyAsync;

        RoomTitleText.Text = room.RoomName;
        SourceBadgeText.Text = room.SourceBadgeText;
        if (!room.HasLan)
        {
            SourcePill.Background = new SolidColorBrush(MediaColor.FromRgb(219, 234, 254));
            SourceBadgeText.Foreground = new SolidColorBrush(MediaColor.FromRgb(29, 78, 216));
        }

        RoomMetaText.Text = $"{Math.Max(1, room.PeerCount)} 台在线 · 输入该房间的密码即可加入";
        RequestPairButton.Visibility = room.CanRequestLanPair ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(initialError))
            ShowError(initialError);

        Loaded += (_, _) =>
        {
            PasswordBox.Focus();
            PasswordBox.SelectAll();
        };
        Closed += (_, _) =>
        {
            _verifyCts?.Cancel();
            _verifyCts?.Dispose();
        };
    }

    private void OnPasswordChanged(object sender, TextChangedEventArgs e)
    {
        if (ErrorText.Visibility == Visibility.Visible)
            ErrorText.Visibility = Visibility.Collapsed;
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CancelAndClose();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && !_verifying)
        {
            _ = VerifyAndJoinAsync();
            e.Handled = true;
        }
    }

    private void OnJoinClick(object sender, RoutedEventArgs e)
    {
        if (!_verifying)
            _ = VerifyAndJoinAsync();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => CancelAndClose();

    private void OnRequestPairClick(object sender, RoutedEventArgs e)
    {
        _verifyCts?.Cancel();
        RequestedLanPairing = true;
        DialogResult = true;
        Close();
    }

    private void CancelAndClose()
    {
        _verifyCts?.Cancel();
        DialogResult = false;
        Close();
    }

    private async Task VerifyAndJoinAsync()
    {
        var pwd = PasswordBox.Text.Trim();
        if (pwd.Length < 8)
        {
            ShowError("房间密码至少需要 8 位");
            PasswordBox.Focus();
            return;
        }

        _verifying = true;
        SetBusy(true);
        ErrorText.Visibility = Visibility.Collapsed;

        _verifyCts?.Cancel();
        _verifyCts?.Dispose();
        _verifyCts = new CancellationTokenSource();

        try
        {
            var res = await _verifyAsync(_room, pwd, _verifyCts.Token).ConfigureAwait(true);
            if (!IsLoaded) return;

            if (res.Success)
            {
                VerifiedPassword = pwd;
                FilesOnly = FilesOnlyCheck.IsChecked == true;
                DialogResult = true;
                Close();
                return;
            }

            ShowError(res.ErrorMessage ?? "房间密码错误");
            PasswordBox.Focus();
            PasswordBox.SelectAll();
        }
        catch (OperationCanceledException)
        {
            // User closed or cancelled.
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowError($"校验失败：{ex.Message}");
        }
        finally
        {
            _verifying = false;
            if (IsLoaded)
                SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        PasswordBox.IsEnabled = !busy;
        FilesOnlyCheck.IsEnabled = !busy;
        JoinButton.IsEnabled = !busy;
        JoinButton.Content = busy ? "验证密码中..." : "进入房间";
        RequestPairButton.IsEnabled = !busy;
    }

    private void ShowError(string msg)
    {
        ErrorText.Text = msg;
        ErrorText.Visibility = Visibility.Visible;
    }
}
