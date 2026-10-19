using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;

namespace WifiDirectTransfer.Windows.Prototype;

public sealed record TransferItemView(string Name, string Path, string Size, string State, string? SourcePath);

public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly DirectCoordinator _coordinator = new();
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _operation;
    private string _status = "正在启动 Wi-Fi Direct 服务…";
    private string _networkStatus = "正在启动 Wi-Fi 自动发现";
    private string _peerStatus = "未连接设备";
    private string _deviceName;
    private string _inboxPath;
    private string _messageText = "";
    private string _speedText = "0 B/s";
    private double _progress;
    private bool _busy;
    private KnownDevice? _selectedKnownDevice;
    private IReadOnlyList<string> _completedPaths = [];
    private readonly Stopwatch _speedWatch = Stopwatch.StartNew();
    private long _lastBytes;
    private double _lastSeconds;
    private double _rate;

    public MainViewModel()
    {
        _inboxPath = _coordinator.InboxPath;
        _deviceName = _coordinator.DeviceName;
        SendCommand = new(SendAsync, () => !Busy && _coordinator.CurrentPair is not null && TransferItems.Any(item => item.SourcePath is not null && item.State == "待发送"));
        SendMessageCommand = new(SendMessageAsync, () => !Busy && _coordinator.CurrentPair is not null && !string.IsNullOrWhiteSpace(MessageText));
        CancelCommand = new(CancelAsync, () => Busy);
        SaveSettingsCommand = new(SaveSettingsAsync, () => !Busy && !string.IsNullOrWhiteSpace(InboxPath) && !string.IsNullOrWhiteSpace(DeviceName));
        RemoveDeviceCommand = new(RemoveDeviceAsync, () => !Busy && SelectedKnownDevice is not null);
        OpenInboxCommand = new(OpenInboxAsync, () => Directory.Exists(InboxPath));
        OpenResultCommand = new(OpenResultAsync, () => _completedPaths.Count > 0);
        _coordinator.StatusChanged += value => Ui(() => Status = value);
        _coordinator.NetworkStatusChanged += value => Ui(() => NetworkStatus = value);
        _coordinator.PairChanged += pair => Ui(() => { PeerStatus = pair is null ? "未连接设备" : $"已连接：{pair.PeerName}"; RefreshKnownDevices(); RaiseCommands(); });
        _coordinator.IncomingOffered += info => Ui(() => ShowIncoming(info));
        _coordinator.TransferProgressChanged += value => Ui(() => UpdateProgress(value));
        _coordinator.IncomingCompleted += result => Ui(() => { _completedPaths = result.Paths; Status = "接收完成"; OpenResultCommand.RaiseCanExecuteChanged(); });
        _coordinator.TextReceived += value => Ui(() => { MessageText = value; Status = "已接收文字"; Progress = 100; });
        _coordinator.IncomingTransferStateChanged += active => Ui(() => { Busy = active; if (active) ResetSpeed(); });
        _coordinator.PairConfirmationRequired += (name, code) => Application.Current?.Dispatcher.InvokeAsync(() => _ = ShowPairConfirmationAsync(name, code));
        RefreshKnownDevices();
    }

    public ObservableCollection<TransferItemView> TransferItems { get; } = [];
    public ObservableCollection<KnownDevice> KnownDevices { get; } = [];
    public AsyncCommand SendCommand { get; }
    public AsyncCommand SendMessageCommand { get; }
    public AsyncCommand CancelCommand { get; }
    public AsyncCommand SaveSettingsCommand { get; }
    public AsyncCommand RemoveDeviceCommand { get; }
    public AsyncCommand OpenInboxCommand { get; }
    public AsyncCommand OpenResultCommand { get; }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string NetworkStatus { get => _networkStatus; private set => Set(ref _networkStatus, value); }
    public string PeerStatus { get => _peerStatus; private set => Set(ref _peerStatus, value); }
    public string DeviceName { get => _deviceName; set { if (Set(ref _deviceName, value)) RaiseCommands(); } }
    public string InboxPath { get => _inboxPath; set { if (Set(ref _inboxPath, value)) RaiseCommands(); } }
    public string MessageText { get => _messageText; set { if (Set(ref _messageText, value)) SendMessageCommand.RaiseCanExecuteChanged(); } }
    public string SpeedText { get => _speedText; private set => Set(ref _speedText, value); }
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) RaiseCommands(); } }
    public bool CanEditSelection => !Busy;
    public KnownDevice? SelectedKnownDevice { get => _selectedKnownDevice; set { if (Set(ref _selectedKnownDevice, value)) RemoveDeviceCommand.RaiseCanExecuteChanged(); } }
    public event PropertyChangedEventHandler? PropertyChanged;

    public async Task StartAsync()
    {
        try { await _coordinator.StartAsync(); }
        catch (Exception exception) { Status = exception.Message; NetworkStatus = "无线服务启动失败"; }
    }

    public void AddSelections(IEnumerable<string> paths)
    {
        if (Busy) return;
        if (TransferItems.Any(item => item.SourcePath is null || item.State != "待发送")) TransferItems.Clear();
        foreach (var path in paths.Select(Path.GetFullPath))
        {
            if (TransferItems.Any(item => string.Equals(item.SourcePath, path, StringComparison.OrdinalIgnoreCase))) continue;
            if (File.Exists(path)) { var file = new FileInfo(path); TransferItems.Add(new(file.Name, file.DirectoryName ?? file.FullName, FormatSize(file.Length), "待发送", file.FullName)); }
            else if (Directory.Exists(path)) { var directory = new DirectoryInfo(path); TransferItems.Add(new(directory.Name, directory.Parent?.FullName ?? directory.FullName, "文件夹", "待发送", directory.FullName)); }
        }
        RaiseCommands();
    }

    public void ClearSelections() { if (!Busy) { TransferItems.Clear(); RaiseCommands(); } }

    private async Task SendAsync()
    {
        var paths = TransferItems.Where(item => item.SourcePath is not null && item.State == "待发送").Select(item => item.SourcePath!).ToArray();
        await RunAsync(async token =>
        {
            SetOutgoingState("发送中"); ResetSpeed();
            await _coordinator.SendAsync(paths, new Progress<TransferProgress>(UpdateProgress), token);
            SetOutgoingState("已发送"); Status = "传输完成";
        }, "传输失败");
    }

    private async Task SendMessageAsync()
    {
        var message = MessageText;
        await RunAsync(async token =>
        {
            await _coordinator.SendTextAsync(message, token);
            Status = "文字已发送"; Progress = 100;
            if (MessageText == message) MessageText = "";
        }, "文字发送失败");
    }

    private async Task CancelAsync()
    {
        if (_operation is not null) _operation.Cancel();
        else await _coordinator.CancelIncomingTransferAsync();
    }

    private async Task SaveSettingsAsync()
    {
        await RunAsync(async _ =>
        {
            await _coordinator.SaveSettingsAsync(DeviceName, InboxPath);
            DeviceName = _coordinator.DeviceName; InboxPath = _coordinator.InboxPath;
            RefreshKnownDevices(); OpenInboxCommand.RaiseCanExecuteChanged();
        }, "保存设置失败");
    }

    private async Task RemoveDeviceAsync()
    {
        var selected = SelectedKnownDevice;
        if (selected is null) return;
        await RunAsync(async _ => { await _coordinator.RemoveKnownDeviceAsync(selected.DeviceId); SelectedKnownDevice = null; RefreshKnownDevices(); Status = "已删除设备"; }, "删除设备失败");
    }

    private async Task ShowPairConfirmationAsync(string deviceName, string code)
    {
        if (_lifetime.IsCancellationRequested) return;
        var result = MessageBox.Show($"设备：{deviceName}\n\n请确认另一台电脑显示的数字也是：\n\n{code}", "确认首次配对", MessageBoxButton.OKCancel, MessageBoxImage.Information);
        if (_lifetime.IsCancellationRequested) return;
        if (result != MessageBoxResult.OK) { _coordinator.CancelPendingPair(code); return; }
        try { await _coordinator.ConfirmPendingPairAsync(code); Status = _coordinator.CurrentPair is null ? "本机已确认，正在等待对端" : "可以发送文件或文字"; }
        catch (Exception exception) { Status = "确认配对失败：" + exception.Message; }
    }

    private Task OpenInboxAsync() { if (Directory.Exists(InboxPath)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{InboxPath}\"") { UseShellExecute = true }); return Task.CompletedTask; }

    private Task OpenResultAsync()
    {
        if (_completedPaths.Count == 1 && File.Exists(_completedPaths[0])) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_completedPaths[0]}\"") { UseShellExecute = true });
        else if (_completedPaths.Count == 1 && Directory.Exists(_completedPaths[0])) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_completedPaths[0]}\"") { UseShellExecute = true });
        else return OpenInboxAsync();
        return Task.CompletedTask;
    }

    private async Task RunAsync(Func<CancellationToken, Task> action, string failure)
    {
        if (Busy) return;
        Busy = true; _operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        try { await action(_operation.Token); }
        catch (OperationCanceledException) { Status = "操作已取消"; SetOutgoingState("待发送"); }
        catch (Exception exception) { Status = failure + "：" + exception.Message; SetOutgoingState("待发送"); }
        finally { _operation.Dispose(); _operation = null; Busy = false; }
    }

    private void ShowIncoming(IncomingTransferInfo info)
    {
        TransferItems.Clear();
        foreach (var entry in info.Entries.Where(item => item.Path.Count(character => character == '/') == 0))
            TransferItems.Add(new(Path.GetFileName(entry.Path), "来自已连接设备", entry.Type == "directory" ? "文件夹" : FormatSize(entry.Size), "接收中", null));
        RaiseCommands();
    }

    private void UpdateProgress(TransferProgress value)
    {
        Status = value.Stage;
        Progress = value.TotalBytes == 0 ? (value.CompletedChunks == value.TotalChunks ? 100 : 0) : Math.Clamp(value.CompletedBytes * 100d / value.TotalBytes, 0, 100);
        SpeedText = UpdateSpeed(value.CompletedBytes);
        if (value.Stage == "接收完成") for (var index = 0; index < TransferItems.Count; index++) TransferItems[index] = TransferItems[index] with { State = "已接收" };
    }

    private void RefreshKnownDevices()
    {
        KnownDevices.Clear();
        foreach (var item in _coordinator.KnownDevices.OrderByDescending(item => item.LastSeen)) KnownDevices.Add(item);
    }

    private void SetOutgoingState(string state)
    {
        for (var index = 0; index < TransferItems.Count; index++) if (TransferItems[index].SourcePath is not null) TransferItems[index] = TransferItems[index] with { State = state };
    }

    private void ResetSpeed() { _speedWatch.Restart(); _lastBytes = 0; _lastSeconds = 0; _rate = 0; SpeedText = "0 B/s"; Progress = 0; }

    private string UpdateSpeed(long bytes)
    {
        var seconds = _speedWatch.Elapsed.TotalSeconds; var elapsed = seconds - _lastSeconds;
        if (elapsed >= 0.2) { var current = (bytes - _lastBytes) / elapsed; _rate = _rate == 0 ? current : _rate * 0.65 + current * 0.35; _lastBytes = bytes; _lastSeconds = seconds; }
        return _rate >= 1024 * 1024 * 1024 ? $"{_rate / (1024 * 1024 * 1024):0.00} GB/s" : _rate >= 1024 * 1024 ? $"{_rate / (1024 * 1024):0.0} MB/s" : _rate >= 1024 ? $"{_rate / 1024:0.0} KB/s" : $"{_rate:0} B/s";
    }

    private static string FormatSize(long bytes) => bytes >= 1024L * 1024 * 1024 ? $"{bytes / (1024d * 1024 * 1024):0.00} GB" : bytes >= 1024L * 1024 ? $"{bytes / (1024d * 1024):0.0} MB" : bytes >= 1024 ? $"{bytes / 1024d:0.0} KB" : $"{bytes} B";
    private void Ui(Action action) { var dispatcher = Application.Current?.Dispatcher; if (dispatcher is null || dispatcher.CheckAccess()) action(); else dispatcher.Invoke(action); }
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null) { if (EqualityComparer<T>.Default.Equals(field, value)) return false; field = value; PropertyChanged?.Invoke(this, new(name)); return true; }
    private void RaiseCommands() { PropertyChanged?.Invoke(this, new(nameof(CanEditSelection))); SendCommand.RaiseCanExecuteChanged(); SendMessageCommand.RaiseCanExecuteChanged(); CancelCommand.RaiseCanExecuteChanged(); SaveSettingsCommand.RaiseCanExecuteChanged(); RemoveDeviceCommand.RaiseCanExecuteChanged(); OpenInboxCommand.RaiseCanExecuteChanged(); OpenResultCommand.RaiseCanExecuteChanged(); }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel(); _operation?.Cancel(); await _coordinator.DisposeAsync(); _lifetime.Dispose();
    }
}
