using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using ServerTransfer.Windows;
using TrustedLanTransfer.Windows;
using WifiDirectTransfer.Windows;

namespace FT.Windows;

public sealed class SettingsViewModel : ViewModelBase
{
    private readonly ClientSettingsStore _serverStore = new();
    private readonly LanSettingsStore _lanStore = new();
    private readonly SettingsStore _directStore = new();
    private readonly IdentityKey _identity = new();
    private readonly Func<Task> _saved;
    private string _deviceName = "";
    private string _inboxPath = "";
    private string _serverUrl = "";
    private string _serverPin = "";
    private string _authorizationDetails = "";
    private string _currentWifi = "";
    private string _status = "";
    private bool _serverConfigurationEditing;
    private TrustedWifi? _selectedTrustedWifi;
    private KnownDevice? _selectedKnownDevice;

    public SettingsViewModel(Func<Task> saved)
    {
        _saved = saved;
        SaveCommand = new(SaveAsync, CanSave);
        RequestAuthorizationCommand = new(RequestAuthorizationAsync, CanSave);
        AddCurrentWifiCommand = new(AddCurrentWifiAsync);
        RemoveTrustedWifiCommand = new(RemoveTrustedWifiAsync, () => SelectedTrustedWifi is not null);
        RemoveKnownDeviceCommand = new(RemoveKnownDeviceAsync, () => SelectedKnownDevice is not null);
        OpenInboxCommand = new(() => { LocationService.Open(InboxPath); return Task.CompletedTask; }, () => Directory.Exists(InboxPath));
        EditServerConfigurationCommand = new(EditServerConfigurationAsync, () => !ServerConfigurationEditing);
        RestoreDefaultServerCommand = new(RestoreDefaultServerAsync, () => ServerConfigurationEditing);
        Reload();
    }

    public ObservableCollection<TrustedWifi> TrustedNetworks { get; } = [];
    public ObservableCollection<KnownDevice> KnownDevices { get; } = [];
    public AsyncCommand SaveCommand { get; }
    public AsyncCommand RequestAuthorizationCommand { get; }
    public AsyncCommand AddCurrentWifiCommand { get; }
    public AsyncCommand RemoveTrustedWifiCommand { get; }
    public AsyncCommand RemoveKnownDeviceCommand { get; }
    public AsyncCommand OpenInboxCommand { get; }
    public AsyncCommand EditServerConfigurationCommand { get; }
    public AsyncCommand RestoreDefaultServerCommand { get; }
    public string DeviceName { get => _deviceName; set { if (Set(ref _deviceName, value)) RaiseCommands(); } }
    public string InboxPath { get => _inboxPath; set { if (Set(ref _inboxPath, value)) RaiseCommands(); } }
    public string ServerUrl { get => _serverUrl; set { if (Set(ref _serverUrl, value)) RaiseCommands(); } }
    public string ServerPin { get => _serverPin; set { if (Set(ref _serverPin, value)) RaiseCommands(); } }
    public string AuthorizationDetails { get => _authorizationDetails; private set => Set(ref _authorizationDetails, value); }
    public string CurrentWifi { get => _currentWifi; private set => Set(ref _currentWifi, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public bool ServerConfigurationEditing { get => _serverConfigurationEditing; private set { if (Set(ref _serverConfigurationEditing, value)) { Changed(nameof(ServerConfigurationReadOnly)); RaiseServerConfigurationCommands(); } } }
    public bool ServerConfigurationReadOnly => !ServerConfigurationEditing;
    public TrustedWifi? SelectedTrustedWifi { get => _selectedTrustedWifi; set { if (Set(ref _selectedTrustedWifi, value)) RemoveTrustedWifiCommand.RaiseCanExecuteChanged(); } }
    public KnownDevice? SelectedKnownDevice { get => _selectedKnownDevice; set { if (Set(ref _selectedKnownDevice, value)) RemoveKnownDeviceCommand.RaiseCanExecuteChanged(); } }

    public void Reload()
    {
        var server = _serverStore.Load();
        var lan = _lanStore.Load();
        var direct = _directStore.Load();
        DeviceName = server.DeviceName;
        InboxPath = server.InboxPath;
        ServerUrl = server.ServerUrl;
        ServerPin = server.ServerSpkiSha256;
        AuthorizationDetails = server.IsAuthorized && _identity.IsAvailable(server.IdentityKeyName) ? $"已授权 · 设备 ID：{server.DeviceId}" : "尚未获得有效授权";
        RefreshWifi(lan);
        TrustedNetworks.Clear();
        foreach (var item in lan.TrustedNetworks.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)) TrustedNetworks.Add(item);
        KnownDevices.Clear();
        foreach (var item in direct.KnownDevices.OrderByDescending(item => item.LastSeen)) KnownDevices.Add(item);
        Status = "";
        ServerConfigurationEditing = false;
    }

    private async Task SaveAsync()
    {
        try
        {
            var server = _serverStore.Load();
            server.ServerUrl = ServerUrl;
            server.ServerSpkiSha256 = ServerPin;
            server.DeviceName = DeviceName;
            server.InboxPath = InboxPath;
            _serverStore.Save(server);
            var lan = _lanStore.Load();
            lan.DeviceName = DeviceName;
            lan.InboxPath = InboxPath;
            _lanStore.Save(lan);
            var direct = _directStore.Load();
            direct.DeviceName = DeviceName;
            direct.InboxPath = InboxPath;
            _directStore.Save(direct);
            DeviceName = server.DeviceName;
            InboxPath = server.InboxPath;
            Status = "设置已保存";
            ServerConfigurationEditing = false;
            OpenInboxCommand.RaiseCanExecuteChanged();
            await _saved();
        }
        catch (Exception exception) { Status = "保存失败：" + exception.Message; }
    }

    private async Task RequestAuthorizationAsync()
    {
        await SaveAsync();
        try
        {
            var enrollment = new EnrollmentCoordinator(_serverStore, _identity);
            var request = await enrollment.BeginAsync(CancellationToken.None);
            AuthorizationDetails = $"核对码：{request.ComparisonCode}\n申请编号：{request.EnrollmentId}\n设备 ID：{request.DeviceId}";
            Status = "请在管理端批准授权申请";
            var progress = new Progress<string>(value => Status = value);
            await enrollment.WaitForApprovalAsync(request, progress, CancellationToken.None);
            var settings = _serverStore.Load();
            AuthorizationDetails = $"已授权 · 设备 ID：{settings.DeviceId}";
            Status = "授权完成";
            await _saved();
        }
        catch (Exception exception) { Status = "授权失败：" + exception.Message; }
    }

    private async Task AddCurrentWifiAsync()
    {
        try
        {
            using var wifi = new WifiNetworkService();
            var current = wifi.GetCurrent() ?? throw new InvalidOperationException("当前没有连接 Wi-Fi。");
            var settings = _lanStore.Load();
            if (settings.TrustedNetworks.All(item => item.Key != current.Key)) settings.TrustedNetworks.Add(new(current.Key, current.DisplayName, current.Ssid, current.Bssid, current.Gateway, DateTimeOffset.Now));
            _lanStore.Save(settings);
            Reload();
            Status = "当前 Wi-Fi 已加入可信列表";
            await _saved();
        }
        catch (Exception exception) { Status = "无法信任当前 Wi-Fi：" + exception.Message; }
    }

    private async Task RemoveTrustedWifiAsync()
    {
        var selected = SelectedTrustedWifi;
        if (selected is null) return;
        var settings = _lanStore.Load();
        settings.TrustedNetworks.RemoveAll(item => item.Key == selected.Key);
        _lanStore.Save(settings);
        Reload();
        Status = "已删除可信 Wi-Fi";
        await _saved();
    }

    private async Task RemoveKnownDeviceAsync()
    {
        var selected = SelectedKnownDevice;
        if (selected is null) return;
        var settings = _directStore.Load();
        settings.KnownDevices.RemoveAll(item => string.Equals(item.DeviceId, selected.DeviceId, StringComparison.OrdinalIgnoreCase));
        _directStore.Save(settings);
        Reload();
        Status = "已删除 Wi-Fi Direct 可信设备";
        await _saved();
    }

    private Task EditServerConfigurationAsync()
    {
        var result = MessageBox.Show("服务器地址和公钥固定值共同决定客户端信任的服务器。只有在迁移服务器或更换 TLS 证书时才应修改。", "修改服务器信任配置", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (result == MessageBoxResult.OK) ServerConfigurationEditing = true;
        return Task.CompletedTask;
    }

    private Task RestoreDefaultServerAsync()
    {
        var defaults = new ClientSettings();
        ServerUrl = defaults.ServerUrl;
        ServerPin = defaults.ServerSpkiSha256;
        Status = "已恢复内置默认值，点击“保存全部设置”后生效";
        return Task.CompletedTask;
    }

    private void RefreshWifi(LanSettings settings)
    {
        using var wifi = new WifiNetworkService();
        var current = wifi.GetCurrent();
        CurrentWifi = current is null ? "当前没有连接 Wi-Fi" : settings.TrustedNetworks.Any(item => item.Key == current.Key) ? $"{current.DisplayName} · 已信任" : $"{current.DisplayName} · 尚未信任";
    }

    private bool CanSave() => !string.IsNullOrWhiteSpace(DeviceName) && !string.IsNullOrWhiteSpace(InboxPath) && !string.IsNullOrWhiteSpace(ServerUrl) && !string.IsNullOrWhiteSpace(ServerPin);
    private void RaiseCommands() { SaveCommand.RaiseCanExecuteChanged(); RequestAuthorizationCommand.RaiseCanExecuteChanged(); OpenInboxCommand.RaiseCanExecuteChanged(); }
    private void RaiseServerConfigurationCommands() { EditServerConfigurationCommand.RaiseCanExecuteChanged(); RestoreDefaultServerCommand.RaiseCanExecuteChanged(); }
}
