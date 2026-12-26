using System.Collections.ObjectModel;
using System.Windows.Input;
using FT.Windows.Core.Identity;
using FT.Windows.Core.Platform;
using FT.Windows.Core.Storage;
using FT.Windows.Core.Transports.Server;
using FT.Windows.Infrastructure;

namespace FT.Windows.ViewModels;

public sealed class TrustedLanPeerItemViewModel(TrustedLanPeer peer)
{
    public TrustedLanPeer Model { get; } = peer;
    public string DeviceId => Model.DeviceId;
    public string DeviceName => Model.DeviceName;
    public string ShortFingerprint
    {
        get
        {
            try { return CryptoCodec.FormatShortFingerprint(CryptoCodec.PublicKeyFingerprint(Base64Url.Decode(Model.PublicKey))); }
            catch { return "未知指纹"; }
        }
    }
    public string LastSeenText => Model.LastSeen.ToString("yyyy-MM-dd HH:mm");
}

public sealed class SettingsViewModel : ObservableObject
{
    private readonly UnifiedSettingsStore _settingsStore;
    private readonly IIdentityKeyProvider _identityProvider;
    private readonly IWifiNetworkProvider _wifiProvider;
    private readonly ServerEnrollmentClient _enrollmentClient;
    private CancellationTokenSource? _enrollmentCts;

    private string _deviceName = "";
    private string _inboxPath = "";
    private string _serverUrl = "";
    private string _serverSpkiSha256 = "";
    private string _statusMessage = "";
    private string _currentWifiText = "正在检测当前 Wi-Fi…";
    private bool _hasCurrentWifi;
    private bool _isCurrentWifiTrusted;
    private bool _isServerAuthorized;
    private bool _isEnrolling;
    private string _enrollmentComparisonCode = "";
    private string _enrollmentId = "";
    private string _enrollmentDeviceId = "";
    private string _enrollmentFingerprint = "";
    private string _enrollmentStatus = "";

    public SettingsViewModel(
        UnifiedSettingsStore settingsStore,
        IIdentityKeyProvider identityProvider,
        IWifiNetworkProvider wifiProvider)
    {
        _settingsStore = settingsStore;
        _identityProvider = identityProvider;
        _wifiProvider = wifiProvider;
        _enrollmentClient = new ServerEnrollmentClient(settingsStore, identityProvider);

        SaveCommand = new RelayCommand(SaveAll);
        OpenInboxCommand = new RelayCommand(() => LocationService.RevealInExplorer(InboxPath));
        RequestAuthorizationCommand = new AsyncRelayCommand(StartEnrollmentAsync, () => !IsEnrolling);
        CancelAuthorizationCommand = new RelayCommand(CancelEnrollment, () => IsEnrolling);
        TrustCurrentWifiCommand = new RelayCommand(TrustCurrentWifi, () => HasCurrentWifi && !IsCurrentWifiTrusted);
        RemoveTrustedWifiCommand = new RelayCommand<TrustedWifi>(RemoveTrustedWifi);
        RemoveTrustedLanPeerCommand = new RelayCommand<TrustedLanPeerItemViewModel>(RemoveTrustedLanPeer);
        RemoveDirectKnownDeviceCommand = new RelayCommand<DirectKnownDevice>(RemoveDirectKnownDevice);

        Reload();
    }

    public ObservableCollection<TrustedWifi> TrustedNetworks { get; } = [];
    public ObservableCollection<TrustedLanPeerItemViewModel> TrustedLanPeers { get; } = [];
    public ObservableCollection<DirectKnownDevice> DirectKnownDevices { get; } = [];

    public ICommand SaveCommand { get; }
    public ICommand OpenInboxCommand { get; }
    public ICommand RequestAuthorizationCommand { get; }
    public ICommand CancelAuthorizationCommand { get; }
    public ICommand TrustCurrentWifiCommand { get; }
    public ICommand RemoveTrustedWifiCommand { get; }
    public ICommand RemoveTrustedLanPeerCommand { get; }
    public ICommand RemoveDirectKnownDeviceCommand { get; }

    public string DeviceName { get => _deviceName; set => SetProperty(ref _deviceName, value); }
    public string InboxPath { get => _inboxPath; set => SetProperty(ref _inboxPath, value); }
    public string ServerUrl { get => _serverUrl; set => SetProperty(ref _serverUrl, value); }
    public string ServerSpkiSha256 { get => _serverSpkiSha256; set => SetProperty(ref _serverSpkiSha256, value); }
    public string StatusMessage { get => _statusMessage; set => SetProperty(ref _statusMessage, value); }
    public string CurrentWifiText { get => _currentWifiText; private set => SetProperty(ref _currentWifiText, value); }
    public bool HasCurrentWifi { get => _hasCurrentWifi; private set => SetProperty(ref _hasCurrentWifi, value); }
    public bool IsCurrentWifiTrusted
    {
        get => _isCurrentWifiTrusted;
        private set
        {
            if (SetProperty(ref _isCurrentWifiTrusted, value))
                OnPropertyChanged(nameof(TrustCurrentWifiButtonText));
        }
    }
    public string TrustCurrentWifiButtonText => IsCurrentWifiTrusted ? "当前网络已信任" : "信任当前 Wi-Fi";
    public bool IsServerAuthorized
    {
        get => _isServerAuthorized;
        private set
        {
            if (SetProperty(ref _isServerAuthorized, value))
                OnPropertyChanged(nameof(ServerAuthBadge));
        }
    }
    public string ServerAuthBadge => IsServerAuthorized ? "已授权" : "未授权";
    public bool IsEnrolling { get => _isEnrolling; private set => SetProperty(ref _isEnrolling, value); }
    public string EnrollmentComparisonCode { get => _enrollmentComparisonCode; private set => SetProperty(ref _enrollmentComparisonCode, value); }
    public string EnrollmentId { get => _enrollmentId; private set => SetProperty(ref _enrollmentId, value); }
    public string EnrollmentDeviceId { get => _enrollmentDeviceId; private set => SetProperty(ref _enrollmentDeviceId, value); }
    public string EnrollmentFingerprint { get => _enrollmentFingerprint; private set => SetProperty(ref _enrollmentFingerprint, value); }
    public string EnrollmentStatus { get => _enrollmentStatus; private set => SetProperty(ref _enrollmentStatus, value); }
    public bool HasTrustedNetworks => TrustedNetworks.Count > 0;
    public bool HasTrustedLanPeers => TrustedLanPeers.Count > 0;
    public bool HasDirectKnownDevices => DirectKnownDevices.Count > 0;

    public void Reload()
    {
        var settings = _settingsStore.Load();
        DeviceName = settings.DeviceName;
        InboxPath = settings.InboxPath;
        ServerUrl = settings.Server.ServerUrl;
        ServerSpkiSha256 = settings.Server.ServerSpkiSha256;
        IsServerAuthorized = settings.Server.IsAuthorized && _identityProvider.IsAvailable(settings.IdentityKeyName);

        RefreshTrustedNetworks(settings);
        RefreshTrustedLanPeers(settings);
        RefreshDirectKnownDevices(settings);
    }

    private void RefreshTrustedNetworks(AppSettings settings)
    {
        TrustedNetworks.Clear();
        foreach (var item in settings.TrustedNetworks) TrustedNetworks.Add(item);
        OnPropertyChanged(nameof(HasTrustedNetworks));
        RefreshCurrentWifi();
    }

    private void RefreshTrustedLanPeers(AppSettings settings)
    {
        TrustedLanPeers.Clear();
        foreach (var peer in settings.TrustedLanPeers) TrustedLanPeers.Add(new TrustedLanPeerItemViewModel(peer));
        OnPropertyChanged(nameof(HasTrustedLanPeers));
    }

    private void RefreshDirectKnownDevices(AppSettings settings)
    {
        DirectKnownDevices.Clear();
        foreach (var dev in settings.DirectKnownDevices) DirectKnownDevices.Add(dev);
        OnPropertyChanged(nameof(HasDirectKnownDevices));
    }

    public void RefreshCurrentWifi()
    {
        var wifi = _wifiProvider.GetCurrent();
        HasCurrentWifi = wifi is not null;
        IsCurrentWifiTrusted = wifi is not null && TrustedNetworks.Any(item => string.Equals(item.Key, wifi.Key, StringComparison.Ordinal));
        CurrentWifiText = wifi is null
            ? "当前未连接 Wi-Fi"
            : $"{wifi.DisplayName}  ·  {wifi.Details}";
        CommandManager.InvalidateRequerySuggested();
    }

    private void SaveAll()
    {
        try
        {
            var normalizedUrl = "";
            var normalizedPin = "";
            if (!string.IsNullOrWhiteSpace(ServerUrl) || !string.IsNullOrWhiteSpace(ServerSpkiSha256))
            {
                var (url, _) = UnifiedSettingsStore.ValidateServerEndpoint(ServerUrl, ServerSpkiSha256);
                normalizedUrl = url;
                normalizedPin = ServerSpkiSha256.Trim();
            }

            _settingsStore.Update(settings =>
            {
                settings.DeviceName = DeviceName;
                settings.InboxPath = InboxPath;
                var endpointChanged = !string.Equals(settings.Server.ServerUrl, normalizedUrl, StringComparison.OrdinalIgnoreCase) ||
                                      !string.Equals(settings.Server.ServerSpkiSha256, normalizedPin, StringComparison.Ordinal);
                settings.Server.ServerUrl = normalizedUrl;
                settings.Server.ServerSpkiSha256 = normalizedPin;
                if (endpointChanged && !settings.Server.HasEndpointConfig)
                {
                    settings.Server.DeviceId = null;
                    settings.Server.Certificate = null;
                    settings.Server.RootSignature = null;
                    settings.Server.RootPublicKey = null;
                }
            });
            Reload();
            StatusMessage = "设置已保存";
        }
        catch (Exception exception)
        {
            StatusMessage = exception.Message;
        }
    }

    private async Task StartEnrollmentAsync()
    {
        CancelEnrollment();
        _enrollmentCts = new CancellationTokenSource();
        IsEnrolling = true;
        EnrollmentStatus = "正在提交授权申请…";
        try
        {
            var display = await _enrollmentClient.BeginAsync(ServerUrl, ServerSpkiSha256, DeviceName, _enrollmentCts.Token);
            EnrollmentComparisonCode = display.ComparisonCode;
            EnrollmentId = display.EnrollmentId;
            EnrollmentDeviceId = display.DeviceId;
            EnrollmentFingerprint = CryptoCodec.FormatShortFingerprint(display.PublicKeyFingerprint);
            EnrollmentStatus = "请在授权台核对上方 6 位码并点击批准…";

            var progress = new Progress<string>(msg => EnrollmentStatus = msg);
            await _enrollmentClient.WaitForApprovalAsync(display, progress, _enrollmentCts.Token);
            IsServerAuthorized = true;
            StatusMessage = "服务器设备授权已完成";
        }
        catch (OperationCanceledException)
        {
            EnrollmentStatus = "已取消授权申请";
        }
        catch (Exception exception)
        {
            EnrollmentStatus = exception.Message;
            StatusMessage = exception.Message;
        }
        finally
        {
            IsEnrolling = false;
            _enrollmentCts?.Dispose();
            _enrollmentCts = null;
        }
    }

    private void CancelEnrollment()
    {
        _enrollmentCts?.Cancel();
    }

    private void TrustCurrentWifi()
    {
        var wifi = _wifiProvider.GetCurrent();
        if (wifi is null)
        {
            StatusMessage = "当前未连接 Wi-Fi";
            return;
        }
        _settingsStore.Update(settings =>
        {
            if (settings.TrustedNetworks.All(item => !string.Equals(item.Key, wifi.Key, StringComparison.Ordinal)))
                settings.TrustedNetworks.Add(new TrustedWifi(wifi.Key, wifi.DisplayName, wifi.Ssid, wifi.Bssid, wifi.Gateway, DateTimeOffset.Now));
        });
        RefreshTrustedNetworks(_settingsStore.Load());
        StatusMessage = $"已信任 Wi-Fi：{wifi.DisplayName}";
    }

    private void RemoveTrustedWifi(TrustedWifi? wifi)
    {
        if (wifi is null) return;
        _settingsStore.Update(settings => settings.TrustedNetworks.RemoveAll(item => string.Equals(item.Key, wifi.Key, StringComparison.Ordinal)));
        RefreshTrustedNetworks(_settingsStore.Load());
        StatusMessage = $"已移除可信 Wi-Fi：{wifi.Name}";
    }

    private void RemoveTrustedLanPeer(TrustedLanPeerItemViewModel? peer)
    {
        if (peer is null) return;
        _settingsStore.Update(settings => settings.TrustedLanPeers.RemoveAll(item => string.Equals(item.DeviceId, peer.DeviceId, StringComparison.OrdinalIgnoreCase)));
        RefreshTrustedLanPeers(_settingsStore.Load());
        StatusMessage = $"已撤销局域网设备信任：{peer.DeviceName}";
    }

    private void RemoveDirectKnownDevice(DirectKnownDevice? device)
    {
        if (device is null) return;
        _settingsStore.Update(settings => settings.DirectKnownDevices.RemoveAll(item => string.Equals(item.DeviceId, device.DeviceId, StringComparison.OrdinalIgnoreCase)));
        RefreshDirectKnownDevices(_settingsStore.Load());
        StatusMessage = $"已删除 Wi-Fi Direct 设备：{device.DeviceName}";
    }
}
