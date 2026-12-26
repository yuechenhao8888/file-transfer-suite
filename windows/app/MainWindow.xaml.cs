using System.ComponentModel;
using System.Windows.Input;
using System.Windows;
using FT.Windows.Localization;
using FT.Windows.ViewModels;
using Microsoft.Win32;

namespace FT.Windows;

public partial class MainWindow : Window
{
    private const string AccentHex = "#1D63ED";
    private static readonly Version AppVersion = typeof(MainWindow).Assembly.GetName().Version ?? new Version(2, 0);

    private readonly MainViewModel _viewModel = new();
    private bool _allowClose;
    private bool _isClosing;
    private bool _isAboutOpen;

    public MainWindow()
    {
        InitializeComponent();
        UpdateTitle();
        DataContext = _viewModel;
    }

    private void UpdateTitle() => Title = $"{Loc.Current.AppName} {AboutDialog.FormatVersion(AppVersion)}";

    private void ToggleLanguage_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ToggleLanguage();
        UpdateTitle();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.InitializeAsync();
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_isClosing) return;
        _isClosing = true;
        IsEnabled = false;
        try { await _viewModel.DisposeAsync(); }
        finally
        {
            _allowClose = true;
            _ = Dispatcher.BeginInvoke(Close);
        }
    }

    private void ShowAbout_Click(object sender, RoutedEventArgs e)
    {
        if (_isAboutOpen) return;
        _isAboutOpen = true;
        try
        {
            AboutDialog.Show(this, Loc.Current.AppName, AppVersion, Loc.Current.Summary, licensesText: null, accentHex: AccentHex);
        }
        finally
        {
            _isAboutOpen = false;
        }
    }

    private void SelectInbox_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = Loc.Current.ChooseInbox,
            InitialDirectory = _viewModel.Settings.InboxPath
        };
        if (dialog.ShowDialog(this) == true)
            _viewModel.Settings.InboxPath = dialog.FolderName;
    }

    private void SelectFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.Current.ChooseFiles,
            Multiselect = true
        };
        if (dialog.ShowDialog(this) == true)
            _viewModel.ActiveTransfer?.AddPaths(dialog.FileNames);
    }

    private void SelectFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = Loc.Current.ChooseFolder,
            Multiselect = true
        };
        if (dialog.ShowDialog(this) == true)
            _viewModel.ActiveTransfer?.AddPaths(dialog.FolderNames);
    }

    private void DropZone_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && _viewModel.ActiveTransfer?.CanEditQueue == true
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void DropZone_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            _viewModel.ActiveTransfer?.AddPaths(paths);
        e.Handled = true;
    }

    private void MessageBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            var command = _viewModel.ActiveTransfer?.SendTextCommand;
            if (command?.CanExecute(null) == true)
            {
                command.Execute(null);
                e.Handled = true;
            }
        }
    }
}
