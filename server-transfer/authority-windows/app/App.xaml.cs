using System.Windows;

namespace ServerTransfer.Authority.App;

public partial class App : Application
{
    public App() => DispatcherUnhandledException += OnDispatcherUnhandledException;

    private static void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show("授权台发生未处理错误，操作已经停止。\n\n" + e.Exception.Message, "文件传输授权台", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
