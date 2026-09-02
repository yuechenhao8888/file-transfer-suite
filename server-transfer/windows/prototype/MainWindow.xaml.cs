using Microsoft.Win32;
using System.ComponentModel;
using System.Windows;

namespace ServerTransfer.Windows.Prototype;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private bool _started;
    private bool _closing;
    private bool _allowClose;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_started) return;
        _started = true;
        await _viewModel.StartAsync();
    }

    private void SelectFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Multiselect = true, CheckFileExists = true, Title = "选择要发送的文件" };
        if (dialog.ShowDialog(this) == true) _viewModel.AddSelections(dialog.FileNames);
    }

    private void SelectFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Multiselect = true, Title = "选择要发送的文件夹" };
        if (dialog.ShowDialog(this) == true) _viewModel.AddSelections(dialog.FolderNames);
    }

    private void SelectInbox_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Multiselect = false, Title = "选择固定收件目录" };
        if (dialog.ShowDialog(this) == true) _viewModel.InboxPath = dialog.FolderName;
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => _viewModel.ClearSelections();

    private void TransferList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void TransferList_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) _viewModel.AddSelections(paths);
        e.Handled = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_allowClose)
        {
            base.OnClosing(e);
            return;
        }
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        Dispatcher.BeginInvoke(new Action(CloseAfterCleanupAsync));
    }

    private async void CloseAfterCleanupAsync()
    {
        try
        {
            await _viewModel.DisposeAsync();
        }
        catch
        {
        }
        _allowClose = true;
        Close();
    }
}
