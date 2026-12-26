using System.Windows;
using ClipSync.Windows.Network;

namespace ClipSync.Windows.UI;

public partial class PairApprovalWindow : Window
{
    public bool Approved { get; private set; }

    public PairApprovalWindow(PairApprovalRequest request)
    {
        InitializeComponent();
        var platformName = request.Platform.Equals("android", StringComparison.OrdinalIgnoreCase) ? "Android" : "Windows";
        PeerSubtitleText.Text = $"{request.DeviceName} ({platformName}) · {request.RemoteIp}";
        SasCodeText.Text = request.SasCode.Length == 6
            ? $"{request.SasCode[..3]} {request.SasCode[3..]}"
            : request.SasCode;
    }

    private void OnApproveClick(object sender, RoutedEventArgs e)
    {
        Approved = true;
        Close();
    }

    private void OnRejectClick(object sender, RoutedEventArgs e)
    {
        Approved = false;
        Close();
    }
}
