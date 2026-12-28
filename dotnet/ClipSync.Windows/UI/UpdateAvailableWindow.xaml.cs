using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ClipSync.Windows.SystemIntegration;
using MediaColor = System.Windows.Media.Color;

namespace ClipSync.Windows.UI;

/// <summary>
/// 定制化的新版本提醒与在线升级弹窗，匹配 ClipSync 浅色陶瓷视觉风格，
/// 支持展示版本对比、更新内容、实时差量下载进度以及一键重启更新。
/// </summary>
public partial class UpdateAvailableWindow : Window
{
    public event Action? PrimaryActionRequested;

    public string TargetVersion { get; private set; } = string.Empty;

    public UpdateAvailableWindow(AppUpdateCheckResult check, bool alreadyDownloaded = false)
    {
        InitializeComponent();
        ApplyCheckResult(check, alreadyDownloaded);
    }

    public void ApplyCheckResult(AppUpdateCheckResult check, bool alreadyDownloaded)
    {
        TargetVersion = check.TargetVersion ?? string.Empty;
        CurrentVersionText.Text = $"v{check.CurrentVersion}";
        TargetVersionText.Text = $"v{TargetVersion}";
        ReleaseNotesText.Text = check.ReleaseNotes?.Trim() ?? string.Empty;
        ReleaseNotesPanel.Visibility = ReleaseNotesText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ReleaseNotesScroll.ScrollToTop();

        var source = string.IsNullOrWhiteSpace(check.SourceLabel) ? "在线源" : check.SourceLabel;
        if (check.IsInstalledMode)
        {
            var modeText = check.IsDeltaAvailable ? "差量更新" : "自动更新";
            SubtitleText.Text = $"已通过{source}检测到新版本";
            ModeBadge.Background = new SolidColorBrush(MediaColor.FromRgb(0xD1, 0xFA, 0xE5));
            ModeBadgeText.Foreground = new SolidColorBrush(MediaColor.FromRgb(0x04, 0x78, 0x57));
            ModeBadgeText.Text = modeText;
            FootHintText.Text = check.IsDeltaAvailable
                ? "将通过差量包快速升级并重启，自动保留配置与历史记录"
                : "升级后自动重启，完整保留本地房间、密码与历史记录";
        }
        else
        {
            SubtitleText.Text = $"已通过{source}检测到新版本（当前为便携版）";
            ModeBadge.Background = new SolidColorBrush(MediaColor.FromRgb(0xF1, 0xF5, 0xF9));
            ModeBadgeText.Foreground = new SolidColorBrush(MediaColor.FromRgb(0x47, 0x55, 0x69));
            ModeBadgeText.Text = "便携版";
            FootHintText.Text = "下载并运行安装版后即可开启后续差量自动更新，数据完全保留";
        }

        ErrorBanner.Visibility = Visibility.Collapsed;

        if (alreadyDownloaded && check.IsInstalledMode)
        {
            SetReadyToRestart(TargetVersion);
        }
        else
        {
            ProgressPanel.Visibility = Visibility.Collapsed;
            SecondaryButton.Content = "稍后再说";
            PrimaryButton.IsEnabled = true;
            PrimaryButton.Content = check.IsInstalledMode ? "立即更新" : "下载安装版";
        }
    }

    public void SetDownloading(string statusText, int percent)
    {
        Dispatcher.Invoke(() =>
        {
            var clamped = Math.Clamp(percent, 0, 100);
            ErrorBanner.Visibility = Visibility.Collapsed;
            ProgressPanel.Visibility = Visibility.Visible;
            ProgressStatusText.Text = statusText;
            ProgressPercentText.Text = $"{clamped}%";
            DownloadProgressBar.Value = clamped;
            PrimaryButton.IsEnabled = false;
            PrimaryButton.Content = $"下载中 {clamped}%";
            SecondaryButton.Content = "后台下载";
        });
    }

    public void SetReadyToRestart(string targetVersion)
    {
        Dispatcher.Invoke(() =>
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
            ProgressPanel.Visibility = Visibility.Visible;
            ProgressStatusText.Text = $"v{targetVersion} 已下载并校验完成，可立即重启应用";
            ProgressPercentText.Text = "100%";
            DownloadProgressBar.Value = 100;
            PrimaryButton.IsEnabled = true;
            PrimaryButton.Content = "重启并更新";
            SecondaryButton.Content = "稍后重启";
        });
    }

    public void SetApplyingRestart()
    {
        Dispatcher.Invoke(() =>
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
            ProgressPanel.Visibility = Visibility.Visible;
            ProgressStatusText.Text = "正在退出并应用新版本...";
            ProgressPercentText.Text = "100%";
            DownloadProgressBar.Value = 100;
            PrimaryButton.IsEnabled = false;
            PrimaryButton.Content = "正在重启...";
            SecondaryButton.IsEnabled = false;
        });
    }

    public void SetError(string message, bool isInstalledMode)
    {
        Dispatcher.Invoke(() =>
        {
            ProgressPanel.Visibility = Visibility.Collapsed;
            ErrorBanner.Visibility = Visibility.Visible;
            ErrorBannerText.Text = message;
            PrimaryButton.IsEnabled = true;
            PrimaryButton.Content = isInstalledMode ? "重试下载" : "下载安装版";
            SecondaryButton.IsEnabled = true;
            SecondaryButton.Content = "稍后再说";
        });
    }

    private void OnHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void OnWindowKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SecondaryButton.IsEnabled)
            Close();
    }

    private void OnPrimaryClick(object sender, RoutedEventArgs e) => PrimaryActionRequested?.Invoke();

    private void OnSecondaryClick(object sender, RoutedEventArgs e) => Close();
}
