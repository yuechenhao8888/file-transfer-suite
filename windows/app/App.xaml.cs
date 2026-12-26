using System.Windows.Threading;
using System.Windows;
using FT.Windows.Core.Platform;
using FT.Windows.Core;
using FT.Windows.Localization;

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
        _ = Loc.Current;
        DispatcherUnhandledException += OnUnhandledException;
        new MainWindow().Show();
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var loc = Loc.Current;
        MessageBox.Show($"{loc.Unexpected}\n\n{loc.Describe(Notice.FromError(e.Exception))}", loc.AppName, MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
        Shutdown(1);
    }
}
