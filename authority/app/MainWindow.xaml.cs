using System.ComponentModel;
using System.Windows;

namespace ServerTransfer.Authority.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        var coordinator = new AuthorityCoordinator(new AuthoritySettingsStore(), new CngAuthority(), new SshAdminClient());
        _viewModel = new MainViewModel(coordinator, Confirm);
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

    private void OnClosing(object? sender, CancelEventArgs e) => _viewModel.Dispose();
}
