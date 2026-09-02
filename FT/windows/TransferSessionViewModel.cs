using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows.Input;

namespace FT.Windows;

public sealed record UnifiedTransferItem(string Name, string LocationPath, string Size, string State);

public sealed class TransferSessionViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly ITransferBackend _backend;
    private readonly string _inboxPath;
    private readonly string _deviceName;

    public TransferSessionViewModel(TransferMode mode)
    {
        ModeTitle = mode switch { TransferMode.Server => "服务器传输", TransferMode.TrustedLan => "可信局域网传输", _ => "Wi-Fi Direct 传输" };
        var settings = new ServerTransfer.Windows.ClientSettingsStore().Load();
        _inboxPath = settings.InboxPath;
        _deviceName = settings.DeviceName;
        _backend = TransferBackendFactory.Create(mode);
        OpenInboxCommand = new AsyncCommand(() => { LocationService.Open(_inboxPath); return Task.CompletedTask; }, () => Directory.Exists(_inboxPath));
        _backend.Properties.PropertyChanged += OnBackendPropertyChanged;
        _backend.ItemChanges.CollectionChanged += OnItemsChanged;
        RefreshItems();
    }

    public ObservableCollection<UnifiedTransferItem> Items { get; } = [];
    public string ModeTitle { get; }
    public string Status => _backend.Status;
    public string NetworkStatus => _backend.NetworkStatus;
    public string LocalEndpointText => $"本机：{_deviceName}";
    public string RemoteEndpointText => _backend.RemoteEndpointText;
    public string SpeedText => _backend.SpeedText;
    public double Progress => _backend.Progress;
    public bool Busy => _backend.Busy;
    public bool CanEditSelection => _backend.CanEditSelection;
    public string MessageText { get => _backend.MessageText; set { _backend.MessageText = value; Changed(); } }
    public ICommand SendCommand => _backend.SendCommand;
    public ICommand SendMessageCommand => _backend.SendMessageCommand;
    public ICommand CancelCommand => _backend.CancelCommand;
    public ICommand OpenInboxCommand { get; }

    public Task StartAsync() => _backend.StartAsync();

    public void AddSelections(IEnumerable<string> paths)
    {
        if (Items.Any(item => item.State is "已发送" or "已上传" or "已接收" or "接收完成")) _backend.ClearSelections();
        _backend.AddSelections(paths);
        RefreshItems();
    }

    public void ClearSelections()
    {
        _backend.ClearSelections();
        RefreshItems();
    }

    private void OnBackendPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        Changed(nameof(Status));
        Changed(nameof(NetworkStatus));
        Changed(nameof(LocalEndpointText));
        Changed(nameof(RemoteEndpointText));
        Changed(nameof(SpeedText));
        Changed(nameof(Progress));
        Changed(nameof(Busy));
        Changed(nameof(CanEditSelection));
        Changed(nameof(MessageText));
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshItems();

    private void RefreshItems()
    {
        Items.Clear();
        foreach (var item in _backend.GetItems(_inboxPath)) Items.Add(item);
    }

    public async ValueTask DisposeAsync()
    {
        _backend.Properties.PropertyChanged -= OnBackendPropertyChanged;
        _backend.ItemChanges.CollectionChanged -= OnItemsChanged;
        await _backend.DisposeAsync();
    }
}
