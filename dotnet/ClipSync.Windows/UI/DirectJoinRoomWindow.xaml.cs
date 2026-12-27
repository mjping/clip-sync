using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ClipSync.Windows.UI;

/// <summary>
/// 直接通过房间密码加入隐藏房间的弹窗（不修改当前房间密码，保留原房间在常用列表）。
/// </summary>
public partial class DirectJoinRoomWindow : Window
{
    public string RoomPassword { get; private set; } = string.Empty;
    public bool FilesOnly { get; private set; }

    public DirectJoinRoomWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => PasswordBox.Focus();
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
            DialogResult = false;
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            Submit();
            e.Handled = true;
        }
    }

    private void OnJoinClick(object sender, RoutedEventArgs e) => Submit();

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Submit()
    {
        var pwd = PasswordBox.Text.Trim();
        if (pwd.Length < 8)
        {
            ErrorText.Text = "房间密码至少需要 8 位";
            ErrorText.Visibility = Visibility.Visible;
            PasswordBox.Focus();
            return;
        }

        RoomPassword = pwd;
        FilesOnly = FilesOnlyCheck.IsChecked == true;
        DialogResult = true;
        Close();
    }
}
