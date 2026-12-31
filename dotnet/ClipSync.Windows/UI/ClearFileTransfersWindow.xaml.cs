using System.Windows;
using System.Windows.Input;

namespace ClipSync.Windows.UI;

/// <summary>
/// 清空已完成文件传输记录的二次确认弹窗，支持按需勾选同时将本机已收到的文件移入回收站（默认不勾选）。
/// </summary>
public partial class ClearFileTransfersWindow : Window
{
    public bool DeleteLocalFiles =>
        DeleteLocalFilesCard.Visibility == Visibility.Visible &&
        DeleteLocalFilesCheck.IsChecked == true;

    public ClearFileTransfersWindow(int finishedCount, int inProgressCount, int deletableReceivedFileCount)
    {
        InitializeComponent();

        SubtitleText.Text = inProgressCount > 0
            ? $"将清空本机 {finishedCount} 条已完成记录（保留 {inProgressCount} 个传输中任务）"
            : $"将清空本机 {finishedCount} 条已完成的文件传输记录";

        if (deletableReceivedFileCount > 0)
        {
            DeleteLocalFilesCard.Visibility = Visibility.Visible;
            ClearRecordOnlyHint.Visibility = Visibility.Collapsed;
            DeleteLocalFilesCheck.Content = $"同时删除本机已收到的 {deletableReceivedFileCount} 个文件（移入回收站）";
        }
        else
        {
            DeleteLocalFilesCard.Visibility = Visibility.Collapsed;
            ClearRecordOnlyHint.Visibility = Visibility.Visible;
        }

        Loaded += (_, _) =>
        {
            // 破坏性清空确认框默认聚焦“取消”，防止误按回车触发清空
            CancelButton.Focus();
            Keyboard.Focus(CancelButton);
        };
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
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
            if (Keyboard.FocusedElement is System.Windows.Controls.Button)
                return;
            e.Handled = true;
        }
    }
}
