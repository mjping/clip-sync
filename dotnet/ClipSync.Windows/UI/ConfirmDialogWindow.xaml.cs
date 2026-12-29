using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MediaColor = System.Windows.Media.Color;

namespace ClipSync.Windows.UI;

/// <summary>
/// 陶瓷风通用确认/提示弹窗视觉语义。
/// </summary>
public enum ConfirmDialogTone
{
    Info,
    Warning,
    Danger
}

/// <summary>
/// 与 ClipSync 浅色陶瓷风保持一致的通用模态确认与单按钮提示弹窗，替代原生 MessageBox。
/// </summary>
public partial class ConfirmDialogWindow : Window
{
    private readonly bool _singleButton;

    public ConfirmDialogWindow(
        string title,
        string message,
        string? subtitle = null,
        string confirmText = "确定",
        string? cancelText = "取消",
        ConfirmDialogTone tone = ConfirmDialogTone.Info)
    {
        InitializeComponent();

        _singleButton = string.IsNullOrEmpty(cancelText);
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            SubtitleText.Text = subtitle;
            SubtitleText.Visibility = Visibility.Visible;
        }

        switch (tone)
        {
            case ConfirmDialogTone.Danger:
                IconBadge.Background = new SolidColorBrush(MediaColor.FromRgb(254, 242, 242));
                IconGlyph.Foreground = new SolidColorBrush(MediaColor.FromRgb(220, 38, 38));
                IconGlyph.Text = "\uE74D";
                ConfirmPrimaryButton.Visibility = Visibility.Collapsed;
                ConfirmDangerButton.Visibility = Visibility.Visible;
                ConfirmDangerButton.Content = confirmText;
                break;

            case ConfirmDialogTone.Warning:
                IconBadge.Background = new SolidColorBrush(MediaColor.FromRgb(254, 243, 199));
                IconGlyph.Foreground = new SolidColorBrush(MediaColor.FromRgb(180, 83, 9));
                IconGlyph.Text = "\uE7BA";
                ConfirmPrimaryButton.Visibility = Visibility.Visible;
                ConfirmDangerButton.Visibility = Visibility.Collapsed;
                ConfirmPrimaryButton.Content = confirmText;
                break;

            default:
                IconBadge.Background = new SolidColorBrush(MediaColor.FromRgb(230, 248, 243));
                IconGlyph.Foreground = new SolidColorBrush(MediaColor.FromRgb(0, 179, 134));
                IconGlyph.Text = "\uE946";
                ConfirmPrimaryButton.Visibility = Visibility.Visible;
                ConfirmDangerButton.Visibility = Visibility.Collapsed;
                ConfirmPrimaryButton.Content = confirmText;
                break;
        }

        if (_singleButton)
        {
            CancelButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            CancelButton.Content = cancelText;
            CancelButton.Visibility = Visibility.Visible;
        }
    }

    public static bool Confirm(
        Window? owner,
        string title,
        string message,
        string? subtitle = null,
        string confirmText = "确定",
        string cancelText = "取消",
        ConfirmDialogTone tone = ConfirmDialogTone.Info)
    {
        var dialog = new ConfirmDialogWindow(title, message, subtitle, confirmText, cancelText, tone);
        ApplyOwnerOrCenterScreen(dialog, owner);
        return dialog.ShowDialog() == true;
    }

    public static void ShowInfo(
        Window? owner,
        string title,
        string message,
        string? subtitle = null,
        string okText = "我知道了")
    {
        var dialog = new ConfirmDialogWindow(title, message, subtitle, confirmText: okText, cancelText: null, tone: ConfirmDialogTone.Info);
        ApplyOwnerOrCenterScreen(dialog, owner);
        dialog.ShowDialog();
    }

    private static void ApplyOwnerOrCenterScreen(ConfirmDialogWindow dialog, Window? owner)
    {
        if (owner is not null && owner.IsLoaded && owner.IsVisible)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            dialog.ShowInTaskbar = false;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.Topmost = true;
            dialog.ShowInTaskbar = true;
        }
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = !_singleButton && false;
            Close();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            DialogResult = true;
            Close();
        }
    }
}
