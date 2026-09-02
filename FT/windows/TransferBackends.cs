using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows.Input;
using ServerVm = ServerTransfer.Windows.Prototype.MainViewModel;
using LanVm = TrustedLanTransfer.Windows.Prototype.MainViewModel;
using DirectVm = WifiDirectTransfer.Windows.Prototype.MainViewModel;

namespace FT.Windows;

internal interface ITransferBackend : IAsyncDisposable
{
    INotifyPropertyChanged Properties { get; }
    INotifyCollectionChanged ItemChanges { get; }
    string Status { get; }
    string NetworkStatus { get; }
    string RemoteEndpointText { get; }
    string SpeedText { get; }
    string MessageText { get; set; }
    double Progress { get; }
    bool Busy { get; }
    bool CanEditSelection { get; }
    ICommand SendCommand { get; }
    ICommand SendMessageCommand { get; }
    ICommand CancelCommand { get; }
    Task StartAsync();
    void AddSelections(IEnumerable<string> paths);
    void ClearSelections();
    IEnumerable<UnifiedTransferItem> GetItems(string inboxPath);
}

internal static class TransferBackendFactory
{
    public static ITransferBackend Create(TransferMode mode) => mode switch
    {
        TransferMode.Server => new ServerTransferBackend(),
        TransferMode.TrustedLan => new LanTransferBackend(),
        _ => new DirectTransferBackend()
    };
}

internal sealed class ServerTransferBackend : ITransferBackend
{
    private readonly ServerVm _viewModel = new();
    public INotifyPropertyChanged Properties => _viewModel;
    public INotifyCollectionChanged ItemChanges => _viewModel.TransferItems;
    public string Status => _viewModel.Busy || TransferStatus.IsImportant(_viewModel.Status) ? _viewModel.Status : _viewModel.Connected ? "连接成功" : _viewModel.Status;
    public string NetworkStatus => _viewModel.Connected ? "服务器已连接" : "正在连接服务器";
    public string RemoteEndpointText
    {
        get
        {
            var separator = _viewModel.PeerStatus.IndexOf('、');
            return separator >= 0 ? $"对端：{_viewModel.PeerStatus[(separator + 1)..]}" : "对端：未连接";
        }
    }
    public string SpeedText => _viewModel.SpeedText;
    public string MessageText { get => _viewModel.MessageText; set => _viewModel.MessageText = value; }
    public double Progress => _viewModel.Progress;
    public bool Busy => _viewModel.Busy;
    public bool CanEditSelection => _viewModel.CanEditSelection;
    public ICommand SendCommand => _viewModel.SendCommand;
    public ICommand SendMessageCommand => _viewModel.SendMessageCommand;
    public ICommand CancelCommand => _viewModel.CancelCommand;
    public Task StartAsync() => _viewModel.StartAsync();
    public void AddSelections(IEnumerable<string> paths) => _viewModel.AddSelections(paths);
    public void ClearSelections() => _viewModel.ClearSelections();
    public IEnumerable<UnifiedTransferItem> GetItems(string inboxPath) => _viewModel.TransferItems.Select(item => new UnifiedTransferItem(item.Name, item.SourcePath ?? Path.Combine(inboxPath, item.Path.Replace('/', Path.DirectorySeparatorChar)), item.SizeText, item.StatusText));
    public ValueTask DisposeAsync() => _viewModel.DisposeAsync();
}

internal sealed class LanTransferBackend : ITransferBackend
{
    private readonly LanVm _viewModel = new();
    public INotifyPropertyChanged Properties => _viewModel;
    public INotifyCollectionChanged ItemChanges => _viewModel.TransferItems;
    public string Status
    {
        get
        {
            if (_viewModel.Busy || TransferStatus.IsImportant(_viewModel.Status) && _viewModel.Status != "可以发送文件或文字") return _viewModel.Status;
            if (_viewModel.PeerStatus.StartsWith("已连接：", StringComparison.Ordinal)) return "连接成功";
            if (_viewModel.Status.StartsWith("正在启动局域网服务", StringComparison.Ordinal) || _viewModel.Status.StartsWith("已连接可信 Wi-Fi", StringComparison.Ordinal) || _viewModel.Status == "可以发送文件或文字") return "";
            return _viewModel.Status;
        }
    }
    public string NetworkStatus => _viewModel.NetworkStatus;
    public string RemoteEndpointText => _viewModel.PeerStatus.StartsWith("已连接：", StringComparison.Ordinal) ? $"对端：{_viewModel.PeerStatus[4..]}" : _viewModel.NetworkStatus.Contains("已信任", StringComparison.Ordinal) ? "对端：正在发现" : "对端：未连接";
    public string SpeedText => _viewModel.SpeedText;
    public string MessageText { get => _viewModel.MessageText; set => _viewModel.MessageText = value; }
    public double Progress => _viewModel.Progress;
    public bool Busy => _viewModel.Busy;
    public bool CanEditSelection => _viewModel.CanEditSelection;
    public ICommand SendCommand => _viewModel.SendCommand;
    public ICommand SendMessageCommand => _viewModel.SendMessageCommand;
    public ICommand CancelCommand => _viewModel.CancelCommand;
    public Task StartAsync() => _viewModel.StartAsync();
    public void AddSelections(IEnumerable<string> paths) => _viewModel.AddSelections(paths);
    public void ClearSelections() => _viewModel.ClearSelections();
    public IEnumerable<UnifiedTransferItem> GetItems(string inboxPath) => _viewModel.TransferItems.Select(item => new UnifiedTransferItem(item.Name, item.SourcePath ?? Path.Combine(inboxPath, item.Name), item.Size, item.State));
    public ValueTask DisposeAsync() => _viewModel.DisposeAsync();
}

internal sealed class DirectTransferBackend : ITransferBackend
{
    private readonly DirectVm _viewModel = new();
    public INotifyPropertyChanged Properties => _viewModel;
    public INotifyCollectionChanged ItemChanges => _viewModel.TransferItems;
    public string Status
    {
        get
        {
            if (_viewModel.Busy || TransferStatus.IsImportant(_viewModel.Status) && _viewModel.Status != "可以发送文件或文字") return _viewModel.Status;
            if (_viewModel.PeerStatus.StartsWith("已连接：", StringComparison.Ordinal)) return "连接成功";
            return _viewModel.NetworkStatus;
        }
    }
    public string NetworkStatus => _viewModel.NetworkStatus;
    public string RemoteEndpointText => _viewModel.PeerStatus.StartsWith("已连接：", StringComparison.Ordinal) ? $"对端：{_viewModel.PeerStatus[4..]}" : !_viewModel.NetworkStatus.Contains("失败", StringComparison.Ordinal) ? "对端：正在发现" : "对端：未连接";
    public string SpeedText => _viewModel.SpeedText;
    public string MessageText { get => _viewModel.MessageText; set => _viewModel.MessageText = value; }
    public double Progress => _viewModel.Progress;
    public bool Busy => _viewModel.Busy;
    public bool CanEditSelection => _viewModel.CanEditSelection;
    public ICommand SendCommand => _viewModel.SendCommand;
    public ICommand SendMessageCommand => _viewModel.SendMessageCommand;
    public ICommand CancelCommand => _viewModel.CancelCommand;
    public Task StartAsync() => _viewModel.StartAsync();
    public void AddSelections(IEnumerable<string> paths) => _viewModel.AddSelections(paths);
    public void ClearSelections() => _viewModel.ClearSelections();
    public IEnumerable<UnifiedTransferItem> GetItems(string inboxPath) => _viewModel.TransferItems.Select(item => new UnifiedTransferItem(item.Name, item.SourcePath ?? Path.Combine(inboxPath, item.Name), item.Size, item.State));
    public ValueTask DisposeAsync() => _viewModel.DisposeAsync();
}

internal static class TransferStatus
{
    public static bool IsImportant(string status) =>
        status.Contains("发送", StringComparison.Ordinal) || status.Contains("接收", StringComparison.Ordinal) || status.Contains("上传", StringComparison.Ordinal) || status.Contains("下载", StringComparison.Ordinal) ||
        status.Contains("完成", StringComparison.Ordinal) || status.Contains("取消", StringComparison.Ordinal) || status.Contains("失败", StringComparison.Ordinal) || status.Contains("错误", StringComparison.Ordinal) ||
        status.Contains("无法", StringComparison.Ordinal) || status.Contains("未能", StringComparison.Ordinal) || status.Contains("没有", StringComparison.Ordinal) || status.Contains("中断", StringComparison.Ordinal) ||
        status.Contains("断开", StringComparison.Ordinal) || status.Contains("拒绝", StringComparison.Ordinal) || status.Contains("校验", StringComparison.Ordinal) || status.Contains("CRC", StringComparison.Ordinal) ||
        status.Contains("防火墙", StringComparison.Ordinal);
}
