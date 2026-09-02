using System.Windows;

namespace TrustedLanTransfer.Windows.Prototype;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (FirewallAccessService.TryHandleHelper(e.Args, out var exitCode)) { Shutdown(exitCode); return; }
        new MainWindow().Show();
    }
}
