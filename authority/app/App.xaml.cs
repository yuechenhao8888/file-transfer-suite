using System.Windows;

namespace ServerTransfer.Authority.App;

public partial class App : Application
{
    public App() => DispatcherUnhandledException += OnDispatcherUnhandledException;

    private static void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        var loc = Loc.Current;
        var detail = e.Exception is AuthorityException error ? loc.Pick(error.Message, error.EnglishMessage) : e.Exception.Message;
        MessageBox.Show(loc.Pick("授权台发生未处理错误，操作已经停止。", "An unexpected error stopped the operation.") + "\n\n" + detail,
            loc.Title, MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
