using System.Windows;
using System.Windows.Threading;
using FT.Windows.Core.Platform;

namespace FT.Windows;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (FirewallAccessService.TryHandleHelper(e.Args, out var exitCode))
        {
            Shutdown(exitCode);
            return;
        }
        DispatcherUnhandledException += OnUnhandledException;
        new MainWindow().Show();
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show($"程序遇到异常：\n\n{e.Exception.Message}", "文件传输", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
        Shutdown(1);
    }
}
