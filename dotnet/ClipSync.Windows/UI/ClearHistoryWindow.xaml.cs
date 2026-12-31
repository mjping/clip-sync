using System.Windows;
using System.Windows.Input;

namespace ClipSync.Windows.UI;

/// <summary>
/// 清空未置顶剪贴板历史的二次确认弹窗，支持勾选同时定向移除同房间在线设备的对应未置顶记录。
/// </summary>
public partial class ClearHistoryWindow : Window
{
    public bool SyncToPeers => SyncPeersCheck.IsChecked == true;

    public ClearHistoryWindow(int unpinnedCount, int pinnedCount)
    {
        InitializeComponent();

        SubtitleText.Text = pinnedCount > 0
            ? $"将清空本机 {unpinnedCount} 条未置顶记录（保留 {pinnedCount} 条已置顶）"
            : $"将清空本机 {unpinnedCount} 条剪贴板记录及关联缓存图片";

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
