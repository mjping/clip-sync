using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ClipSync.Windows.Storage;
using MediaColor = System.Windows.Media.Color;

namespace ClipSync.Windows.UI;

/// <summary>
/// 单条文件传输记录删除确认弹窗，支持按需勾选同时删除本地文件。
/// </summary>
public partial class DeleteFileTransferWindow : Window
{
    public bool DeleteLocalFile =>
        DeleteLocalFileCard.Visibility == Visibility.Visible &&
        DeleteLocalFileCheck.IsChecked == true;

    public DeleteFileTransferWindow(FileTransferItem item, bool canDeleteLocalFile)
    {
        InitializeComponent();

        DirText.Text = item.DirectionBadge;
        if (item.IsIncoming)
        {
            DirPill.Background = new SolidColorBrush(MediaColor.FromRgb(235, 245, 255));
            DirText.Foreground = new SolidColorBrush(MediaColor.FromRgb(29, 78, 216));
        }

        FileNameText.Text = item.FileName;
        FileMetaText.Text = $"{item.SizeLabel} · {item.SenderName} · {item.TimeLabel}";

        if (item.IsIncoming && canDeleteLocalFile)
        {
            DeleteLocalFileCard.Visibility = Visibility.Visible;
            DeleteRecordOnlyHint.Visibility = Visibility.Collapsed;
            LocalFilePathHint.Text = $"本地文件：{item.LocalFilePath}";
        }
        else
        {
            DeleteLocalFileCard.Visibility = Visibility.Collapsed;
            DeleteRecordOnlyHint.Visibility = Visibility.Visible;
            DeleteRecordOnlyHint.Text =
                !item.IsIncoming && !string.IsNullOrWhiteSpace(item.LocalFilePath) && !item.IsError && !item.IsCancelled
                    ? "仅删除此条发送记录，不会影响电脑中的原文件"
                    : "仅删除此条传输记录";
        }

        Loaded += (_, _) =>
        {
            // 破坏性删除确认框默认聚焦“取消”，防止误按回车触发删除
            CancelButton.Focus();
            Keyboard.Focus(CancelButton);
        };
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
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
            DialogResult = false;
            Close();
        }
        else if (e.Key == Key.Enter)
        {
            // 仅由当前聚焦的按钮（取消 / 删除）原生响应回车，不劫持为强制确认删除
            if (Keyboard.FocusedElement is System.Windows.Controls.Button)
                return;
            e.Handled = true;
        }
    }
}
