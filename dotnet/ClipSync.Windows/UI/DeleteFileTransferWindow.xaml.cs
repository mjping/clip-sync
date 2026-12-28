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

    public DeleteFileTransferWindow(FileTransferItem item, bool localFileExists)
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

        if (localFileExists)
        {
            DeleteLocalFileCard.Visibility = Visibility.Visible;
            var prefix = item.IsIncoming ? "本地文件：" : "原文件：";
            LocalFilePathHint.Text = $"{prefix}{item.LocalFilePath}";
        }
        else
        {
            DeleteLocalFileCard.Visibility = Visibility.Collapsed;
        }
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
            e.Handled = true;
            DialogResult = true;
            Close();
        }
    }
}
