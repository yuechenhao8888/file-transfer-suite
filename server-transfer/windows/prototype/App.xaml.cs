using System.Windows;
using System.Windows.Threading;

namespace ServerTransfer.Windows.Prototype;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += ShowUnhandledException;
        base.OnStartup(e);
    }

    private void ShowUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        ShowFatalError(e.Exception);
    }

    private void ShowFatalError(Exception exception)
    {
        MessageBox.Show($"程序遇到无法恢复的错误：\n\n{exception.Message}", "文件传输", MessageBoxButton.OK, MessageBoxImage.Error);
        Shutdown(1);
    }
}
