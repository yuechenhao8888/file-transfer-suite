using System.Windows;

namespace WifiDirectTransfer.Windows.Prototype;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (WifiDirectHostAgent.CanHandle(e.Args)) { ShutdownMode = ShutdownMode.OnExplicitShutdown; _ = RunHostAgentAsync(e.Args); return; }
        if (FirewallAccessService.TryHandleHelper(e.Args, out var exitCode)) { Shutdown(exitCode); return; }
        new MainWindow().Show();
    }

    private async Task RunHostAgentAsync(string[] args)
    {
        var exitCode = await WifiDirectHostAgent.RunAsync(args);
        Shutdown(exitCode);
    }
}
