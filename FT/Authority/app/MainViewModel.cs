using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using ServerTransfer.Authority;

namespace ServerTransfer.Authority.App;

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly AuthorityCoordinator _coordinator;
    private readonly Func<string, bool> _confirm;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _busy;
    private string _statusMessage = "准备就绪";
    private PendingEnrollment? _selectedEnrollment;
    private AuthorizedDevice? _selectedDevice;
    private string _newDeviceName = "";
    private string _sshTarget;
    private string _remoteAdminPath;

    public MainViewModel(AuthorityCoordinator coordinator, Func<string, bool> confirm)
    {
        _coordinator = coordinator;
        _confirm = confirm;
        _sshTarget = coordinator.Settings.SshTarget;
        _remoteAdminPath = coordinator.Settings.RemoteAdminPath;
        RefreshCommand = new(RefreshAsync, () => !Busy);
        OpenEnrollmentCommand = new(OpenEnrollmentAsync, () => !Busy && _coordinator.HasRootKey);
        CloseEnrollmentCommand = new(CloseEnrollmentAsync, () => !Busy && _coordinator.HasRootKey);
        ApproveCommand = new(ApproveAsync, () => !Busy && SelectedEnrollment is not null && _coordinator.HasRootKey);
        RenameCommand = new(RenameAsync, () => !Busy && SelectedDevice is not null && !string.IsNullOrWhiteSpace(NewDeviceName));
        RevokeCommand = new(RevokeAsync, () => !Busy && SelectedDevice is not null && SelectedDevice.Status != "revoked");
        DeleteCommand = new(DeleteAsync, () => !Busy && SelectedDevice?.Status == "revoked");
        SaveSettingsCommand = new(SaveSettingsAsync, () => !Busy);
        InitializeRootCommand = new(InitializeRootAsync, () => !Busy && !_coordinator.HasRootKey);
        ResetRootCommand = new(ResetRootAsync, () => !Busy);
    }

    public ObservableCollection<PendingEnrollment> PendingEnrollments { get; } = [];
    public ObservableCollection<AuthorizedDevice> Devices { get; } = [];
    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand OpenEnrollmentCommand { get; }
    public AsyncCommand CloseEnrollmentCommand { get; }
    public AsyncCommand ApproveCommand { get; }
    public AsyncCommand RenameCommand { get; }
    public AsyncCommand RevokeCommand { get; }
    public AsyncCommand DeleteCommand { get; }
    public AsyncCommand SaveSettingsCommand { get; }
    public AsyncCommand InitializeRootCommand { get; }
    public AsyncCommand ResetRootCommand { get; }

    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) RaiseCommands(); } }
    public string StatusMessage { get => _statusMessage; private set => Set(ref _statusMessage, value); }
    public string RootStatus => _coordinator.HasPendingRoot
        ? "本机授权根：上次操作未完成，可点击对应按钮安全重试"
        : _coordinator.HasRootKey ? "本机授权根：已就绪" : "本机授权根：尚未初始化";
    public string SshTarget { get => _sshTarget; set => Set(ref _sshTarget, value); }
    public string RemoteAdminPath { get => _remoteAdminPath; set => Set(ref _remoteAdminPath, value); }
    public string NewDeviceName { get => _newDeviceName; set { if (Set(ref _newDeviceName, value)) RenameCommand.RaiseCanExecuteChanged(); } }
    public PendingEnrollment? SelectedEnrollment { get => _selectedEnrollment; set { if (Set(ref _selectedEnrollment, value)) ApproveCommand.RaiseCanExecuteChanged(); } }
    public AuthorizedDevice? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (!Set(ref _selectedDevice, value)) return;
            NewDeviceName = value?.DeviceName ?? "";
            RenameCommand.RaiseCanExecuteChanged();
            RevokeCommand.RaiseCanExecuteChanged();
            DeleteCommand.RaiseCanExecuteChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Task InitializeViewAsync() => RefreshAsync();

    private async Task RefreshAsync()
    {
        await RunAsync(async () =>
        {
            var pendingTask = _coordinator.ListEnrollmentsAsync(_lifetime.Token);
            var devicesTask = _coordinator.ListDevicesAsync(_lifetime.Token);
            await Task.WhenAll(pendingTask, devicesTask);
            Replace(PendingEnrollments, await pendingTask);
            Replace(Devices, await devicesTask);
        }, "列表已刷新");
    }

    private async Task ApproveAsync()
    {
        var selected = SelectedEnrollment;
        if (selected is null) return;
        if (!_confirm($"请逐项核对新设备显示的信息：\n\n设备名称：{selected.DeviceName}\n核对码：{selected.ComparisonCode}\n申请编号：{selected.EnrollmentId}\n设备 ID：{selected.DeviceId}\n公钥 SHA-256：{selected.PublicKeyFingerprint}\n\n全部一致后才批准。")) return;
        await RunAsync(async () => { await _coordinator.ApproveAsync(selected, _lifetime.Token); await ReloadListsAsync(); }, "设备已批准");
    }

    private Task OpenEnrollmentAsync() => RunAsync(
        () => _coordinator.OpenEnrollmentAsync(_lifetime.Token),
        "新设备注册已开放十分钟");

    private Task CloseEnrollmentAsync() => RunAsync(
        () => _coordinator.CloseEnrollmentAsync(_lifetime.Token),
        "新设备注册已关闭");

    private async Task RenameAsync()
    {
        var selected = SelectedDevice;
        if (selected is null) return;
        await RunAsync(async () => { await _coordinator.RenameAsync(selected, NewDeviceName, _lifetime.Token); await ReloadListsAsync(); }, "设备已改名");
    }

    private async Task RevokeAsync()
    {
        var selected = SelectedDevice;
        if (selected is null || !_confirm($"撤销设备“{selected.DeviceName}”？\n\n该设备会立即失去座位，相关传输也会被删除。")) return;
        await RunAsync(async () => { await _coordinator.RevokeAsync(selected, _lifetime.Token); await ReloadListsAsync(); }, "设备已撤销");
    }

    private async Task DeleteAsync()
    {
        var selected = SelectedDevice;
        if (selected?.Status != "revoked" || !_confirm($"永久删除设备“{selected.DeviceName}”？\n\n服务器将删除该设备的授权、申请、会话及残留传输数据，列表中也不再保留它。此操作不可恢复；再次使用需要重新申请授权。")) return;
        await RunAsync(async () =>
        {
            await _coordinator.DeleteAsync(selected, _lifetime.Token);
            Devices.Remove(selected);
            SelectedDevice = null;
            await ReloadListsAsync();
        }, "设备及服务器相关记录已永久删除");
    }

    private Task SaveSettingsAsync() => RunAsync(() =>
    {
        _coordinator.SaveConnection(SshTarget, RemoteAdminPath);
        return Task.CompletedTask;
    }, "连接设置已保存");

    private async Task InitializeRootAsync()
    {
        if (!_confirm("初始化唯一授权根？\n\n私钥会生成在当前 Windows 用户的 CNG 中，且不可导出。")) return;
        await RunAsync(async () => { _coordinator.SaveConnection(SshTarget, RemoteAdminPath); await _coordinator.InitializeAsync(_lifetime.Token); OnPropertyChanged(nameof(RootStatus)); }, "授权根已初始化");
    }

    private async Task ResetRootAsync()
    {
        if (!_confirm("通过 SSH 全量重置授权根？\n\n不需要旧授权根。全部旧设备会失效，现有任务会被删除，设备必须逐台重新授权。")) return;
        await RunAsync(async () =>
        {
            _coordinator.SaveConnection(SshTarget, RemoteAdminPath);
            await _coordinator.ResetAsync(_lifetime.Token);
            await ReloadListsAsync();
            OnPropertyChanged(nameof(RootStatus));
        }, "授权根已重置，全部旧设备授权已清除");
    }

    private async Task ReloadListsAsync()
    {
        Replace(PendingEnrollments, await _coordinator.ListEnrollmentsAsync(_lifetime.Token));
        Replace(Devices, await _coordinator.ListDevicesAsync(_lifetime.Token));
    }

    private async Task RunAsync(Func<Task> operation, string success)
    {
        Busy = true;
        StatusMessage = "正在处理…";
        try { await operation(); StatusMessage = success; }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { StatusMessage = "操作已取消"; }
        catch (AuthorityException exception) { StatusMessage = exception.Message; }
        catch (Exception exception) { StatusMessage = "操作失败：" + exception.Message; }
        finally { Busy = false; OnPropertyChanged(nameof(RootStatus)); }
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> values)
    {
        target.Clear();
        foreach (var value in values) target.Add(value);
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; OnPropertyChanged(propertyName); return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private void RaiseCommands()
    {
        RefreshCommand.RaiseCanExecuteChanged(); OpenEnrollmentCommand.RaiseCanExecuteChanged(); CloseEnrollmentCommand.RaiseCanExecuteChanged();
        ApproveCommand.RaiseCanExecuteChanged(); RenameCommand.RaiseCanExecuteChanged(); RevokeCommand.RaiseCanExecuteChanged();
        DeleteCommand.RaiseCanExecuteChanged();
        SaveSettingsCommand.RaiseCanExecuteChanged(); InitializeRootCommand.RaiseCanExecuteChanged(); ResetRootCommand.RaiseCanExecuteChanged();
    }

    public void Dispose() { _lifetime.Cancel(); _lifetime.Dispose(); }
}
