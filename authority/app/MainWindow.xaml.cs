using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;

namespace ServerTransfer.Authority.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        var coordinator = new AuthorityCoordinator(new AuthoritySettingsStore(), new CngAuthority(), new SshAdminClient());
        _viewModel = new MainViewModel(coordinator, Confirm, TryCopyText);
        DataContext = _viewModel;
        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        await _viewModel.InitializeViewAsync();
    }

    private void ToggleLanguage(object sender, RoutedEventArgs e) => _viewModel.ToggleLanguage();

    private static bool Confirm(string message) =>
        MessageBox.Show(message, Loc.Current.Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private static bool TryCopyText(string text)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch (ExternalException)
            {
                Thread.Sleep(20);
            }
        }
        try
        {
            Clipboard.SetDataObject(text, true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e) => _viewModel.Dispose();
}
