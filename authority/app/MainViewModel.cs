using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace ServerTransfer.Authority.App;

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly AuthorityCoordinator _coordinator;
    private readonly Func<string, bool> _confirm;
    private readonly Func<string, bool>? _copyText;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _busy;
    private bool _statusIsError;
    private int _selectedTabIndex;
    private (string Zh, string En) _status = ("准备就绪", "Ready");
    private AuthorizedDevice? _selectedDevice;
    private string _newDeviceName = "";
    private string _sshTarget;
    private string _sshPortText;
    private string _remoteAdminPath;
    private string _clientServerUrl = "";
    private string _clientServerFingerprint = "";

    public MainViewModel(AuthorityCoordinator coordinator, Func<string, bool> confirm, Func<string, bool>? copyText = null)
    {
        _coordinator = coordinator;
        _confirm = confirm;
        _copyText = copyText;
        _sshTarget = coordinator.Settings.SshTarget;
        _sshPortText = coordinator.Settings.SshPort.ToString(CultureInfo.InvariantCulture);
        _remoteAdminPath = coordinator.Settings.RemoteAdminPath;
        RefreshCommand = new(RefreshAsync, () => !Busy);
        OpenEnrollmentCommand = new(OpenEnrollmentAsync, () => !Busy && _coordinator.HasRootKey);
        CloseEnrollmentCommand = new(CloseEnrollmentAsync, () => !Busy && _coordinator.HasRootKey);
        ApproveItemCommand = new(ApproveItemAsync, item => !Busy && item is not null && _coordinator.HasRootKey);
        RenameCommand = new(RenameAsync, () => !Busy && SelectedDevice is not null && !string.IsNullOrWhiteSpace(NewDeviceName));
        RevokeCommand = new(RevokeAsync, () => !Busy && SelectedDevice is not null && SelectedDevice.Status != "revoked");
        DeleteCommand = new(DeleteAsync, () => !Busy && SelectedDevice?.Status == "revoked");
        SaveSettingsCommand = new(SaveSettingsAsync, () => !Busy);
        InitializeRootCommand = new(InitializeRootAsync, () => !Busy && !_coordinator.HasRootKey);
        ResetRootCommand = new(ResetRootAsync, () => !Busy);
        GoToSettingsCommand = new(() => SelectedTabIndex = 2);
        CopyServerUrlCommand = new(() => CopyValue(ClientServerUrl, "已复制服务器地址", "Server address copied"), () => !string.IsNullOrWhiteSpace(ClientServerUrl));
        CopyFingerprintCommand = new(() => CopyValue(ClientServerFingerprint, "已复制证书指纹", "Certificate fingerprint copied"), () => !string.IsNullOrWhiteSpace(ClientServerFingerprint));
    }

    public ObservableCollection<PendingEnrollment> PendingEnrollments { get; } = [];
    public ObservableCollection<AuthorizedDevice> Devices { get; } = [];
    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand OpenEnrollmentCommand { get; }
    public AsyncCommand CloseEnrollmentCommand { get; }
    public AsyncCommand<PendingEnrollment> ApproveItemCommand { get; }
    public AsyncCommand RenameCommand { get; }
    public AsyncCommand RevokeCommand { get; }
    public AsyncCommand DeleteCommand { get; }
    public AsyncCommand SaveSettingsCommand { get; }
    public AsyncCommand InitializeRootCommand { get; }
    public AsyncCommand ResetRootCommand { get; }
    public RelayCommand GoToSettingsCommand { get; }
    public RelayCommand CopyServerUrlCommand { get; }
    public RelayCommand CopyFingerprintCommand { get; }

    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) RaiseCommands(); } }
    public bool StatusIsError { get => _statusIsError; private set => Set(ref _statusIsError, value); }
    public string StatusMessage => Loc.Current.Pick(_status.Zh, _status.En);

    private void SetStatus(string zh, string en) => Set(ref _status, (zh, en), nameof(StatusMessage));

    public void ToggleLanguage()
    {
        Loc.Current.Toggle();
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(RootStatus));
        OnPropertyChanged(nameof(ConnectionSummary));
    }

    public bool IsRootReady => _coordinator.HasRootKey;
    public bool IsRootPending => _coordinator.HasPendingRoot;
    public string RootStatus => _coordinator.HasPendingRoot
        ? Loc.Current.Pick("本机授权根：上次操作未完成，可安全重试", "Root setup was interrupted. You can safely retry.")
        : _coordinator.HasRootKey
            ? Loc.Current.Pick("本机授权根：已就绪", "Local root key is ready")
            : Loc.Current.Pick("本机授权根：尚未初始化", "Local root key is not initialized");
    public bool HasConnectionConfigured => !string.IsNullOrWhiteSpace(_coordinator.Settings.SshTarget);
    public string ConnectionSummary => !HasConnectionConfigured
        ? Loc.Current.Pick("未配置 SSH 连接", "SSH not configured")
        : _coordinator.Settings.SshPort == AuthoritySettings.DefaultSshPort
            ? _coordinator.Settings.SshTarget
            : $"{_coordinator.Settings.SshTarget}:{_coordinator.Settings.SshPort}";
    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (!Set(ref _selectedTabIndex, value)) return;
            OnPropertyChanged(nameof(IsEnrollmentsTab));
            OnPropertyChanged(nameof(IsDevicesTab));
            OnPropertyChanged(nameof(IsSettingsTab));
        }
    }
    public bool IsEnrollmentsTab { get => SelectedTabIndex == 0; set { if (value) SelectedTabIndex = 0; } }
    public bool IsDevicesTab { get => SelectedTabIndex == 1; set { if (value) SelectedTabIndex = 1; } }
    public bool IsSettingsTab { get => SelectedTabIndex == 2; set { if (value) SelectedTabIndex = 2; } }
    public int PendingCount => PendingEnrollments.Count;
    public bool HasPendingEnrollments => PendingEnrollments.Count > 0;
    public int DeviceCount => Devices.Count;
    public bool HasDevices => Devices.Count > 0;
    public bool HasSelectedDevice => SelectedDevice is not null;
    public string SshTarget { get => _sshTarget; set => Set(ref _sshTarget, value); }
    public string SshPortText { get => _sshPortText; set => Set(ref _sshPortText, value); }
    public string RemoteAdminPath { get => _remoteAdminPath; set => Set(ref _remoteAdminPath, value); }
    public string ClientServerUrl { get => _clientServerUrl; private set => Set(ref _clientServerUrl, value); }
    public string ClientServerFingerprint { get => _clientServerFingerprint; private set => Set(ref _clientServerFingerprint, value); }
    public bool HasClientConnectionInfo => !string.IsNullOrWhiteSpace(ClientServerUrl) && !string.IsNullOrWhiteSpace(ClientServerFingerprint);
    public string NewDeviceName { get => _newDeviceName; set { if (Set(ref _newDeviceName, value)) RenameCommand.RaiseCanExecuteChanged(); } }
    public AuthorizedDevice? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (!Set(ref _selectedDevice, value)) return;
            NewDeviceName = value?.DeviceName ?? "";
            OnPropertyChanged(nameof(HasSelectedDevice));
            RenameCommand.RaiseCanExecuteChanged();
            RevokeCommand.RaiseCanExecuteChanged();
            DeleteCommand.RaiseCanExecuteChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public static int ParsePort(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return AuthoritySettings.DefaultSshPort;
        if (int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535)
            return port;
        throw new AuthorityException("SSH 端口无效，请输入 1 到 65535 之间的整数。", "Enter an SSH port between 1 and 65535.");
    }

    public Task InitializeViewAsync()
    {
        if (!HasConnectionConfigured)
        {
            SelectedTabIndex = 2;
            StatusIsError = false;
            SetStatus("请先在“设置”页填写 SSH 连接地址并保存", "Enter and save an SSH address under Connection & Root Key.");
            return Task.CompletedTask;
        }
        return RefreshAsync();
    }

    private Task RefreshAsync() => RunAsync(ReloadListsAsync, "列表已刷新", "Lists refreshed");

    private async Task ApproveItemAsync(PendingEnrollment enrollment)
    {
        if (!_confirm(Loc.Current.Pick(
            $"请逐项核对新设备显示的信息：\n\n设备名称：{enrollment.DeviceName}\n核对码：{enrollment.ComparisonCodeDisplay}\n申请编号：{enrollment.EnrollmentId}\n设备 ID：{enrollment.DeviceId}\n公钥 SHA-256：{enrollment.PublicKeyFingerprint}\n\n全部一致后才批准。",
            $"Compare these details with those shown on the new device:\n\nDevice name: {enrollment.DeviceName}\nVerification code: {enrollment.ComparisonCodeDisplay}\nRequest ID: {enrollment.EnrollmentId}\nDevice ID: {enrollment.DeviceId}\nPublic key SHA-256: {enrollment.PublicKeyFingerprint}\n\nApprove only if every detail matches."))) return;
        await RunAsync(async () => { await _coordinator.ApproveAsync(enrollment, _lifetime.Token); await ReloadListsAsync(); }, "设备已批准", "Device approved");
    }

    private Task OpenEnrollmentAsync() => RunAsync(
        () => _coordinator.OpenEnrollmentAsync(_lifetime.Token),
        "新设备注册已开放十分钟", "Enrollment is open for 10 minutes");

    private Task CloseEnrollmentAsync() => RunAsync(
        () => _coordinator.CloseEnrollmentAsync(_lifetime.Token),
        "新设备注册已关闭", "Enrollment closed");

    private async Task RenameAsync()
    {
        var selected = SelectedDevice;
        if (selected is null) return;
        await RunAsync(async () => { await _coordinator.RenameAsync(selected, NewDeviceName, _lifetime.Token); await ReloadListsAsync(); }, "设备已改名", "Device renamed");
    }

    private async Task RevokeAsync()
    {
        var selected = SelectedDevice;
        if (selected is null || !_confirm(Loc.Current.Pick(
            $"撤销设备“{selected.DeviceName}”？\n\n该设备会立即失去座位，相关传输也会被删除。",
            $"Revoke access for “{selected.DeviceName}”?\n\nThe device will immediately lose its server slot. All associated transfers will be deleted."))) return;
        await RunAsync(async () => { await _coordinator.RevokeAsync(selected, _lifetime.Token); await ReloadListsAsync(); }, "设备已撤销", "Device access revoked");
    }

    private async Task DeleteAsync()
    {
        var selected = SelectedDevice;
        if (selected?.Status != "revoked" || !_confirm(Loc.Current.Pick(
            $"永久删除设备“{selected.DeviceName}”？\n\n服务器将删除该设备的授权、申请、会话及残留传输数据，列表中也不再保留它。此操作不可恢复；再次使用需要重新申请授权。",
            $"Permanently delete “{selected.DeviceName}”?\n\nThe server will delete its authorization, requests, sessions and remaining transfer data, and remove it from this list. This cannot be undone. The device must request authorization again."))) return;
        await RunAsync(async () =>
        {
            await _coordinator.DeleteAsync(selected, _lifetime.Token);
            Devices.Remove(selected);
            SelectedDevice = null;
            RaiseCollectionState();
            await ReloadListsAsync();
        }, "设备及服务器相关记录已永久删除", "Device and associated server records permanently deleted");
    }

    private Task SaveSettingsAsync() => RunAsync(() =>
    {
        SaveConnectionFromInputs();
        return Task.CompletedTask;
    }, "连接设置已保存", "Connection settings saved");

    private async Task InitializeRootAsync()
    {
        if (!_confirm(Loc.Current.Pick(
            "初始化唯一授权根？\n\n私钥会生成在当前 Windows 用户的 CNG 中，且不可导出。",
            "Initialize the sole root key?\n\nWindows CNG will generate a non-exportable private key for the current Windows user."))) return;
        await RunAsync(async () => { SaveConnectionFromInputs(); await _coordinator.InitializeAsync(_lifetime.Token); await TryLoadClientInfoAsync(); RaiseRootState(); }, "授权根已初始化", "Root key initialized");
    }

    private async Task ResetRootAsync()
    {
        if (!_confirm(Loc.Current.Pick(
            "通过 SSH 全量重置授权根？\n\n不需要旧授权根。全部旧设备会失效，现有任务会被删除，设备必须逐台重新授权。",
            "Fully reset the root key over SSH?\n\nThe old key is not required. All devices will lose access and all existing tasks will be deleted. Each device must be authorized again."))) return;
        await RunAsync(async () =>
        {
            SaveConnectionFromInputs();
            await _coordinator.ResetAsync(_lifetime.Token);
            await ReloadListsAsync();
            RaiseRootState();
        }, "授权根已重置，全部旧设备授权已清除", "Root key reset. All previous device authorizations have been cleared.");
    }

    private void SaveConnectionFromInputs()
    {
        var previousTarget = _coordinator.Settings.SshTarget;
        var previousPort = _coordinator.Settings.SshPort;
        var port = ParsePort(SshPortText);
        _coordinator.SaveConnection(SshTarget, port, RemoteAdminPath);
        SshTarget = _coordinator.Settings.SshTarget;
        SshPortText = _coordinator.Settings.SshPort.ToString(CultureInfo.InvariantCulture);
        RemoteAdminPath = _coordinator.Settings.RemoteAdminPath;
        if (!string.Equals(previousTarget, SshTarget, StringComparison.Ordinal) || previousPort != port)
            SetClientConnectionInfo(null);
        OnPropertyChanged(nameof(HasConnectionConfigured));
        OnPropertyChanged(nameof(ConnectionSummary));
    }

    private async Task ReloadListsAsync()
    {
        var pendingTask = _coordinator.ListEnrollmentsAsync(_lifetime.Token);
        var devicesTask = _coordinator.ListDevicesAsync(_lifetime.Token);
        var clientInfoTask = TryLoadClientInfoAsync();
        await Task.WhenAll(pendingTask, devicesTask, clientInfoTask);
        Replace(PendingEnrollments, await pendingTask);
        Replace(Devices, await devicesTask);
        RaiseCollectionState();
    }

    private async Task TryLoadClientInfoAsync()
    {
        try
        {
            var info = await _coordinator.GetClientConnectionInfoAsync(_lifetime.Token);
            SetClientConnectionInfo(info);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch { SetClientConnectionInfo(null); }
    }

    private void SetClientConnectionInfo(ClientConnectionInfo? info)
    {
        ClientServerUrl = info?.ServerUrl ?? "";
        ClientServerFingerprint = info?.ServerSpkiSha256 ?? "";
        OnPropertyChanged(nameof(HasClientConnectionInfo));
        CopyServerUrlCommand.RaiseCanExecuteChanged();
        CopyFingerprintCommand.RaiseCanExecuteChanged();
    }

    private void CopyValue(string value, string successZh, string successEn)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var copied = _copyText?.Invoke(value) ?? false;
        StatusIsError = !copied;
        if (copied) SetStatus(successZh, successEn);
        else SetStatus("复制失败，请手动选中复制", "Copy failed. Select and copy the text manually.");
    }

    private async Task RunAsync(Func<Task> operation, string successZh, string successEn)
    {
        Busy = true;
        StatusIsError = false;
        SetStatus("正在处理…", "Working…");
        try { await operation(); SetStatus(successZh, successEn); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { SetStatus("操作已取消", "Operation canceled"); }
        catch (AuthorityException exception) { StatusIsError = true; SetStatus(exception.Message, exception.EnglishMessage); }
        catch (Exception exception) { StatusIsError = true; SetStatus("操作失败：" + exception.Message, "Operation failed: " + exception.Message); }
        finally { Busy = false; RaiseRootState(); }
    }

    private void RaiseCollectionState()
    {
        OnPropertyChanged(nameof(PendingCount));
        OnPropertyChanged(nameof(HasPendingEnrollments));
        OnPropertyChanged(nameof(DeviceCount));
        OnPropertyChanged(nameof(HasDevices));
    }

    private void RaiseRootState()
    {
        OnPropertyChanged(nameof(IsRootReady));
        OnPropertyChanged(nameof(IsRootPending));
        OnPropertyChanged(nameof(RootStatus));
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
        ApproveItemCommand.RaiseCanExecuteChanged(); RenameCommand.RaiseCanExecuteChanged();
        RevokeCommand.RaiseCanExecuteChanged(); DeleteCommand.RaiseCanExecuteChanged();
        SaveSettingsCommand.RaiseCanExecuteChanged(); InitializeRootCommand.RaiseCanExecuteChanged(); ResetRootCommand.RaiseCanExecuteChanged();
    }

    public void Dispose() { _lifetime.Cancel(); _lifetime.Dispose(); }
}
