using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Windows;
using ServerTransfer.Windows;

namespace ServerTransfer.Windows.Prototype;

public sealed record TransferListItemView(string Name, string Path, string SizeText, string StatusText, string? SourcePath);

public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly ClientSettingsStore _store = new();
    private readonly IdentityKey _identity = new();
    private readonly EnrollmentCoordinator _enrollment;
    private readonly CancellationTokenSource _lifetime = new();
    private ServerApi? _api;
    private CancellationTokenSource? _operation;
    private TaskCompletionSource? _transferStopped;
    private Task? _reconnectTask;
    private bool _busy;
    private bool _connected;
    private bool _transferActive;
    private bool _disposed;
    private bool _incomingFileListActive;
    private string? _connectedDeviceName;
    private string? _pendingIncomingTransferId;
    private string _status = "正在启动…";
    private string _peerStatus = "未连接";
    private string _speedText = "0 B/s";
    private string _messageText = "";
    private double _progress;

    public MainViewModel()
    {
        _store.DeleteLegacyTransferState();
        _enrollment = new(_store, _identity);
        SendCommand = new(SendAsync, () => !Busy && Connected && TransferItems.Count > 0 && TransferItems.All(item => item.SourcePath is not null) && _pendingIncomingTransferId is null);
        SendMessageCommand = new(SendMessageAsync, () => !Busy && Connected && !string.IsNullOrWhiteSpace(MessageText) && _pendingIncomingTransferId is null);
        CancelCommand = new(CancelAsync, () => TransferActive);
    }

    public ObservableCollection<TransferListItemView> TransferItems { get; } = [];
    public AsyncCommand SendCommand { get; }
    public AsyncCommand SendMessageCommand { get; }
    public AsyncCommand CancelCommand { get; }
    public string PeerStatus { get => _peerStatus; private set => Set(ref _peerStatus, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string SpeedText { get => _speedText; private set => Set(ref _speedText, value); }
    public string MessageText { get => _messageText; set { if (Set(ref _messageText, value)) SendMessageCommand.RaiseCanExecuteChanged(); } }
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public bool CanEditSelection => !Busy;
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) { OnPropertyChanged(nameof(CanEditSelection)); RaiseCommands(); } } }
    public bool Connected
    {
        get => _connected;
        private set
        {
            if (!Set(ref _connected, value)) return;
            RaiseCommands();
        }
    }
    public bool TransferActive { get => _transferActive; private set { if (Set(ref _transferActive, value)) RaiseCommands(); } }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool HasUsableAuthorization => _enrollment.Settings.IsAuthorized && _identity.IsAvailable(_enrollment.Settings.IdentityKeyName);

    public async Task StartAsync()
    {
        if (HasUsableAuthorization)
        {
            await RunGeneralAsync(ConnectCoreAsync, preserveStatus: true);
            if (!Connected) StartReconnectLoop();
        }
        else
        {
            Status = "请先完成设备授权";
            PeerStatus = "等待授权";
        }
    }

    public void AddSelections(IEnumerable<string> paths)
    {
        if (Busy) return;
        if (TransferItems.Count > 0 && TransferItems.All(item => item.StatusText is "已上传" or "已接收"))
            TransferItems.Clear();
        foreach (var path in paths.Select(Path.GetFullPath))
        {
            if (TransferItems.Any(item => string.Equals(item.SourcePath, path, StringComparison.OrdinalIgnoreCase))) continue;
            if (File.Exists(path))
            {
                var file = new FileInfo(path);
                TransferItems.Add(new(file.Name, file.FullName, FormatSize(file.Length), "待上传", file.FullName));
            }
            else if (Directory.Exists(path))
            {
                var directory = new DirectoryInfo(path);
                TransferItems.Add(new(directory.Name, directory.FullName, "文件夹", "待上传", directory.FullName));
            }
        }
        RaiseCommands();
    }

    public void ClearSelections()
    {
        if (Busy) return;
        TransferItems.Clear();
        RaiseCommands();
    }

    private async Task ConnectCoreAsync(CancellationToken cancellationToken)
    {
        await CloseConnectionAsync();
        Status = "正在连接服务器…";
        var api = new ServerApi(_enrollment.Settings);
        api.EventReceived += OnServerEvent;
        api.ConnectionLost += OnConnectionLost;
        try
        {
            var session = await api.ConnectAsync(_enrollment.Settings, _identity, cancellationToken);
            await api.SetRoleAsync("receive", cancellationToken);
            _api = api;
            _connectedDeviceName = session.DeviceName;
            Connected = true;
            Status = "连接成功";
            PeerStatus = $"已连接设备：{session.DeviceName}";
            await RefreshPeerAsync(cancellationToken);
        }
        catch
        {
            api.EventReceived -= OnServerEvent;
            api.ConnectionLost -= OnConnectionLost;
            await api.DisposeAsync();
            StartReconnectLoop();
            throw;
        }
    }

    private async Task CloseConnectionAsync()
    {
        var api = _api;
        _api = null;
        _connectedDeviceName = null;
        Connected = false;
        if (api is not null)
        {
            api.EventReceived -= OnServerEvent;
            api.ConnectionLost -= OnConnectionLost;
            await api.DisposeAsync();
        }
        PeerStatus = "未连接";
    }

    private async Task SendAsync()
    {
        var paths = TransferItems.Select(item => item.SourcePath!).ToArray();
        SetTransferItemStatus("正在上传", outgoingOnly: true);
        var succeeded = await RunTransferAsync(async (progress, token) =>
        {
            var plan = FilePlanBuilder.Build(paths);
            var engine = new TransferEngine(_api!, _enrollment.Settings, _identity);
            await engine.SendAsync(plan, progress, token);
            Status = "传输完成";
            Progress = 100;
        });
        SetTransferItemStatus(succeeded ? "已上传" : "待上传", outgoingOnly: true);
    }

    private async Task SendMessageAsync()
    {
        var message = MessageText;
        var succeeded = await RunTransferAsync(async (progress, token) =>
        {
            var engine = new TransferEngine(_api!, _enrollment.Settings, _identity);
            await engine.SendAsync(FilePlanBuilder.BuildMessage(message), progress, token);
            Status = "文字已发送";
            Progress = 100;
        });
        if (succeeded && MessageText == message) MessageText = "";
    }

    private Task CancelAsync()
    {
        if (_operation is not null)
        {
            Status = "正在取消传输…";
            _operation.Cancel();
        }
        return Task.CompletedTask;
    }

    private async void OnServerEvent(ServerEventMessage message)
    {
        if (_disposed || Application.Current is null) return;
        try { await Application.Current.Dispatcher.InvokeAsync(() => HandleServerEventAsync(message)).Task.Unwrap(); }
        catch (OperationCanceledException) when (_disposed) { }
    }

    private async void OnConnectionLost()
    {
        if (_disposed || Application.Current is null) return;
        try
        {
            await Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                if (_disposed) return;
                Connected = false;
                _connectedDeviceName = null;
                PeerStatus = "未连接";
                Status = "连接已断开，正在重连…";
                _operation?.Cancel();
                var api = _api;
                _api = null;
                if (api is not null)
                {
                    api.EventReceived -= OnServerEvent;
                    api.ConnectionLost -= OnConnectionLost;
                    await api.DisposeAsync();
                }
                StartReconnectLoop();
            }).Task.Unwrap();
        }
        catch (OperationCanceledException) when (_disposed) { }
    }

    private void StartReconnectLoop()
    {
        if (_disposed || !HasUsableAuthorization || Connected || _reconnectTask is { IsCompleted: false }) return;
        _reconnectTask = ReconnectLoopAsync();
    }

    private async Task ReconnectLoopAsync()
    {
        try
        {
            while (!_disposed && !Connected)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), _lifetime.Token);
                if (Busy) continue;
                await RunGeneralAsync(ConnectCoreAsync, preserveStatus: true);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private async Task HandleServerEventAsync(ServerEventMessage message)
    {
        if (_disposed) return;
        if (message.Type is "seat.peer_joined" or "seat.peer_left" or "seat.role_conflict")
            await RefreshPeerAsync(_lifetime.Token);

        if (message.Type == "transfer.created" && message.Data.TryGetProperty("transferId", out var idElement))
        {
            var id = idElement.GetString();
            if (string.IsNullOrWhiteSpace(id)) return;
            TransferResponse transfer;
            try { transfer = await _api!.GetTransferAsync(id, _lifetime.Token); }
            catch (ApiException exception) when (exception.StatusCode == 404) { return; }
            if (transfer.SenderDeviceId == _enrollment.Settings.DeviceId || transfer.ReceiverDeviceId != _enrollment.Settings.DeviceId) return;
            if (Busy)
            {
                _pendingIncomingTransferId = id;
                RaiseCommands();
            }
            else
            {
                await ReceiveIncomingAsync(id);
            }
        }

        if (message.Type == "server.full") Status = "服务器正在使用中";
        if (message.Type == "transfer.expired") Status = "传输已超时";
        if (message.Type == "transfer.replaced") Status = "传输失败";
    }

    private async Task ReceiveIncomingAsync(string transferId)
    {
        _incomingFileListActive = false;
        var succeeded = await RunTransferAsync(async (progress, token) =>
        {
            var engine = new TransferEngine(_api!, _enrollment.Settings, _identity);
            var result = await engine.ReceiveAsync(transferId, progress, token);
            if (result.Message is not null)
            {
                MessageText = result.Message;
                Status = "已接收文字";
            }
            else
            {
                Status = "接收完成";
            }
            Progress = 100;
        });
        if (_incomingFileListActive && succeeded) SetTransferItemStatus("已接收");
        else if (_incomingFileListActive)
        {
            TransferItems.Clear();
            RaiseCommands();
        }
    }

    private async Task RefreshPeerAsync(CancellationToken cancellationToken)
    {
        if (_api is null || !Connected) return;
        try
        {
            var peer = await _api.GetPeerAsync(cancellationToken);
            var localName = _connectedDeviceName ?? throw new ClientException("服务器未返回本机设备名称。");
            PeerStatus = peer is null
                ? $"已连接设备：{localName}"
                : $"已连接设备：{localName}、{peer.DeviceName}";
        }
        catch (ClientException) { PeerStatus = "无法读取对端状态"; }
    }

    private async Task<bool> RunTransferAsync(Func<IProgress<TransferProgress>, CancellationToken, Task> operation)
    {
        if (Busy || !Connected) return false;
        Busy = true;
        TransferActive = true;
        Progress = 0;
        SpeedText = "0 B/s";
        _operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _transferStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var speed = new TransferRateTracker();
        var succeeded = false;
        var progress = new Progress<TransferProgress>(value =>
        {
            Status = value.Stage;
            Progress = value.TotalBytes == 0
                ? (value.CompletedChunks == value.TotalChunks ? 100 : 0)
                : Math.Clamp(value.CompletedBytes * 100d / value.TotalBytes, 0, 100);
            SpeedText = speed.Update(value.CompletedBytes);
            if (value.Items is not null) ShowIncomingItems(value.Items);
            else if (value.Stage == "正在下载并验证") SetTransferItemStatus("正在接收");
        });

        try
        {
            await operation(progress, _operation.Token);
            succeeded = true;
        }
        catch (OperationCanceledException) { Status = "传输已取消"; SpeedText = "0 B/s"; }
        catch (ClientException exception) { Status = exception.Message; SpeedText = "0 B/s"; }
        catch (HttpRequestException) { Status = "无法连接服务器"; SpeedText = "0 B/s"; }
        catch (Exception exception) { Status = "传输失败：" + exception.Message; SpeedText = "0 B/s"; }
        finally
        {
            _operation.Dispose();
            _operation = null;
            TransferActive = false;
            Busy = false;
            await RestoreReceiveRoleAsync();
            _transferStopped.TrySetResult();
            _transferStopped = null;
        }

        if (_pendingIncomingTransferId is not null && Connected && !Busy)
        {
            var pending = _pendingIncomingTransferId;
            _pendingIncomingTransferId = null;
            RaiseCommands();
            await ReceiveIncomingAsync(pending);
        }
        return succeeded;
    }

    private void ShowIncomingItems(IReadOnlyList<TransferDisplayItem> items)
    {
        _incomingFileListActive = true;
        TransferItems.Clear();
        foreach (var item in items)
            TransferItems.Add(new(Path.GetFileName(item.Path.TrimEnd('/')), item.Path, item.Type == "directory" ? "文件夹" : FormatSize(item.Size), "待接收", null));
        RaiseCommands();
    }

    private void SetTransferItemStatus(string status, bool outgoingOnly = false)
    {
        for (var index = 0; index < TransferItems.Count; index++)
        {
            if (outgoingOnly && TransferItems[index].SourcePath is null) continue;
            TransferItems[index] = TransferItems[index] with { StatusText = status };
        }
    }

    private async Task RestoreReceiveRoleAsync()
    {
        if (_disposed || _api is null || !Connected) return;
        try
        {
            await _api.SetRoleAsync("receive", _lifetime.Token);
            await RefreshPeerAsync(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (ClientException) { Status = "无法恢复自动接收状态"; }
        catch (HttpRequestException) { Status = "无法连接服务器"; }
    }

    private async Task RunGeneralAsync(Func<CancellationToken, Task> operation, bool preserveStatus = false)
    {
        if (Busy) return;
        Busy = true;
        Progress = 0;
        if (!preserveStatus) Status = "正在处理…";
        _operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        try
        {
            await operation(_operation.Token);
            if (!preserveStatus) Status = "操作完成";
        }
        catch (OperationCanceledException) { Status = "操作已取消"; }
        catch (ClientException exception) { Status = exception.Message; }
        catch (HttpRequestException) { Status = "无法连接服务器"; }
        catch (Exception exception) { Status = "操作失败：" + exception.Message; }
        finally
        {
            _operation.Dispose();
            _operation = null;
            Busy = false;
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024 * 1024):0.00} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024d * 1024):0.0} MB";
        if (bytes >= 1024L) return $"{bytes / 1024d:0.0} KB";
        return $"{bytes} B";
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));

    private void RaiseCommands()
    {
        SendCommand.RaiseCanExecuteChanged();
        SendMessageCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _operation?.Cancel();
        if (_transferStopped is not null) await _transferStopped.Task;
        if (_reconnectTask is not null)
        {
            try { await _reconnectTask; }
            catch (OperationCanceledException) { }
        }
        await CloseConnectionAsync();
        _lifetime.Dispose();
    }

    private sealed class TransferRateTracker
    {
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private long _lastBytes;
        private double _lastSeconds;
        private double _smoothedBytesPerSecond;

        public string Update(long completedBytes)
        {
            var seconds = _stopwatch.Elapsed.TotalSeconds;
            var elapsed = seconds - _lastSeconds;
            if (completedBytes < _lastBytes)
            {
                _lastBytes = completedBytes;
                _lastSeconds = seconds;
                _smoothedBytesPerSecond = 0;
            }
            else if (elapsed >= 0.2)
            {
                var current = (completedBytes - _lastBytes) / elapsed;
                _smoothedBytesPerSecond = _smoothedBytesPerSecond == 0 ? current : _smoothedBytesPerSecond * 0.65 + current * 0.35;
                _lastBytes = completedBytes;
                _lastSeconds = seconds;
            }
            return FormatRate(_smoothedBytesPerSecond);
        }

        private static string FormatRate(double bytesPerSecond)
        {
            if (bytesPerSecond >= 1024d * 1024 * 1024) return $"{bytesPerSecond / (1024d * 1024 * 1024):0.00} GB/s";
            if (bytesPerSecond >= 1024d * 1024) return $"{bytesPerSecond / (1024d * 1024):0.0} MB/s";
            if (bytesPerSecond >= 1024d) return $"{bytesPerSecond / 1024d:0.0} KB/s";
            return $"{bytesPerSecond:0} B/s";
        }
    }
}
