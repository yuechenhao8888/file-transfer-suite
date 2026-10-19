using System.Windows;
using System.Windows.Threading;
using DirectFirewall = WifiDirectTransfer.Windows.FirewallAccessService;
using LanFirewall = TrustedLanTransfer.Windows.FirewallAccessService;

namespace FT.Windows;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        UnifiedSettingsStorage.Configure();
        if (DirectFirewall.TryHandleHelper(e.Args, out var directExit)) { Shutdown(directExit); return; }
        if (LanFirewall.TryHandleHelper(e.Args, out var lanExit)) { Shutdown(lanExit); return; }
        DispatcherUnhandledException += OnUnhandledException;
        new MainWindow().Show();
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show($"程序遇到无法恢复的错误：\n\n{e.Exception.Message}", "文件传输", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
        Shutdown(1);
    }
}
