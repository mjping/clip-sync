using ClipSync.Windows.SystemIntegration;
using Velopack;

namespace ClipSync.Windows;

/// <summary>
/// 自定义 WPF 入口：优先执行 Velopack 安装/升级/卸载钩子，再启动主应用。
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build()
            .OnBeforeUpdateFastCallback(_ => AndroidAdbActivator.StopManagedAdbProcessesForMaintenance())
            .OnBeforeUninstallFastCallback(_ =>
            {
                AndroidAdbActivator.StopManagedAdbProcessesForMaintenance();
                GlobalShortcutHost.RestoreSystemWinVOnUninstall();
                AutoStartHelper.SetEnabled(false);
            })
            .Run();

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
