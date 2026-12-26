using System.Collections.ObjectModel;
using System.Windows.Input;
using FT.Windows.Core.Identity;
using FT.Windows.Core.Platform;
using FT.Windows.Core.Storage;
using FT.Windows.Core.Transports.Server;
using FT.Windows.Core;
using FT.Windows.Infrastructure;
using FT.Windows.Localization;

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
            catch { return "—"; }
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
    private Func<Loc, string>? _status;
    private WifiSnapshot? _currentWifi;
    private bool _hasCurrentWifi;
    private bool _isCurrentWifiTrusted;
    private bool _isServerAuthorized;
    private bool _isEnrolling;
    private string _enrollmentComparisonCode = "";
    private string _enrollmentId = "";
    private string _enrollmentDeviceId = "";
    private string _enrollmentFingerprint = "";
    private Func<Loc, string>? _enrollment;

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
    public string StatusMessage => _status?.Invoke(Loc.Current) ?? "";
    public string EnrollmentStatus => _enrollment?.Invoke(Loc.Current) ?? "";
    private void SetStatus(Func<Loc, string> message) => SetProperty(ref _status, message, nameof(StatusMessage));
    private void SetEnrollment(Func<Loc, string> message) => SetProperty(ref _enrollment, message, nameof(EnrollmentStatus));

    public void RefreshLanguage()
    {
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(EnrollmentStatus));
        OnPropertyChanged(nameof(CurrentWifiText));
        OnPropertyChanged(nameof(TrustCurrentWifiButtonText));
        OnPropertyChanged(nameof(ServerAuthBadge));
    }

    public string CurrentWifiText => Loc.Current.Wifi(_currentWifi);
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
    public string TrustCurrentWifiButtonText => IsCurrentWifiTrusted ? Loc.Current.Pick("当前网络已信任", "Network Trusted") : Loc.Current.Pick("信任当前 Wi-Fi", "Trust This Network");
    public bool IsServerAuthorized
    {
        get => _isServerAuthorized;
        private set
        {
            if (SetProperty(ref _isServerAuthorized, value))
                OnPropertyChanged(nameof(ServerAuthBadge));
        }
    }
    public string ServerAuthBadge => IsServerAuthorized ? Loc.Current.Pick("已授权", "Authorized") : Loc.Current.Pick("未授权", "Not authorized");
    public bool IsEnrolling { get => _isEnrolling; private set => SetProperty(ref _isEnrolling, value); }
    public string EnrollmentComparisonCode { get => _enrollmentComparisonCode; private set => SetProperty(ref _enrollmentComparisonCode, value); }
    public string EnrollmentId { get => _enrollmentId; private set => SetProperty(ref _enrollmentId, value); }
    public string EnrollmentDeviceId { get => _enrollmentDeviceId; private set => SetProperty(ref _enrollmentDeviceId, value); }
    public string EnrollmentFingerprint { get => _enrollmentFingerprint; private set => SetProperty(ref _enrollmentFingerprint, value); }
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
        SetProperty(ref _currentWifi, wifi, nameof(CurrentWifiText));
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
            SetStatus(loc => loc.Saved);
        }
        catch (Exception exception)
        {
            var error = Notice.FromError(exception);
            SetStatus(loc => loc.Describe(error));
        }
    }

    private async Task StartEnrollmentAsync()
    {
        CancelEnrollment();
        _enrollmentCts = new CancellationTokenSource();
        IsEnrolling = true;
        SetEnrollment(loc => loc.Submitting);
        try
        {
            var display = await _enrollmentClient.BeginAsync(ServerUrl, ServerSpkiSha256, DeviceName, _enrollmentCts.Token);
            EnrollmentComparisonCode = display.ComparisonCode;
            EnrollmentId = display.EnrollmentId;
            EnrollmentDeviceId = display.DeviceId;
            EnrollmentFingerprint = CryptoCodec.FormatShortFingerprint(display.PublicKeyFingerprint);
            SetEnrollment(loc => loc.CheckCode);

            var request = _enrollmentCts;
            var progress = new Progress<Notice>(notice =>
            {
                if (_enrollmentCts == request && !request.IsCancellationRequested)
                    SetEnrollment(loc => loc.Describe(notice));
            });
            await _enrollmentClient.WaitForApprovalAsync(display, progress, _enrollmentCts.Token);
            SetEnrollment(loc => loc.Describe(NoticeCode.Authorized));
            IsServerAuthorized = true;
            SetStatus(loc => loc.Approved);
        }
        catch (OperationCanceledException)
        {
            SetEnrollment(loc => loc.RequestCancelled);
        }
        catch (Exception exception)
        {
            var error = Notice.FromError(exception);
            SetEnrollment(loc => loc.Describe(error));
            SetStatus(loc => loc.Describe(error));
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
            SetStatus(loc => loc.Describe(NoticeCode.NoWifi));
            return;
        }
        _settingsStore.Update(settings =>
        {
            if (settings.TrustedNetworks.All(item => !string.Equals(item.Key, wifi.Key, StringComparison.Ordinal)))
                settings.TrustedNetworks.Add(new TrustedWifi(wifi.Key, wifi.DisplayName, wifi.Ssid, wifi.Bssid, wifi.Gateway, DateTimeOffset.Now));
        });
        RefreshTrustedNetworks(_settingsStore.Load());
        var name = wifi.DisplayName;
        SetStatus(loc => loc.WifiTrusted(name));
    }

    private void RemoveTrustedWifi(TrustedWifi? wifi)
    {
        if (wifi is null) return;
        _settingsStore.Update(settings => settings.TrustedNetworks.RemoveAll(item => string.Equals(item.Key, wifi.Key, StringComparison.Ordinal)));
        RefreshTrustedNetworks(_settingsStore.Load());
        var name = wifi.Name;
        SetStatus(loc => loc.WifiRemoved(name));
    }

    private void RemoveTrustedLanPeer(TrustedLanPeerItemViewModel? peer)
    {
        if (peer is null) return;
        _settingsStore.Update(settings => settings.TrustedLanPeers.RemoveAll(item => string.Equals(item.DeviceId, peer.DeviceId, StringComparison.OrdinalIgnoreCase)));
        RefreshTrustedLanPeers(_settingsStore.Load());
        var name = peer.DeviceName;
        SetStatus(loc => loc.PeerRemoved(name));
    }

    private void RemoveDirectKnownDevice(DirectKnownDevice? device)
    {
        if (device is null) return;
        _settingsStore.Update(settings => settings.DirectKnownDevices.RemoveAll(item => string.Equals(item.DeviceId, device.DeviceId, StringComparison.OrdinalIgnoreCase)));
        RefreshDirectKnownDevices(_settingsStore.Load());
        var name = device.DeviceName;
        SetStatus(loc => loc.DeviceRemoved(name));
    }
}
