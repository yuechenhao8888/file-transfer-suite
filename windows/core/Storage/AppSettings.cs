namespace FT.Windows.Core.Storage;

public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string DeviceName { get; set; } = Environment.MachineName;
    public string InboxPath { get; set; } = DefaultInboxPath();
    public string? IdentityKeyName { get; set; }
    public string DirectDeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public ServerSettings Server { get; set; } = new();
    public List<TrustedWifi> TrustedNetworks { get; set; } = [];
    public List<TrustedLanPeer> TrustedLanPeers { get; set; } = [];
    public List<DirectKnownDevice> DirectKnownDevices { get; set; } = [];

    public static string DefaultInboxPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "FileTransfer");
}

public sealed class ServerSettings
{
    public string ServerUrl { get; set; } = "";
    public string ServerSpkiSha256 { get; set; } = "";
    public string? DeviceId { get; set; }
    public string? Certificate { get; set; }
    public string? RootSignature { get; set; }
    public string? RootPublicKey { get; set; }

    public bool HasEndpointConfig =>
        !string.IsNullOrWhiteSpace(ServerUrl) && !string.IsNullOrWhiteSpace(ServerSpkiSha256);

    public bool IsAuthorized =>
        HasEndpointConfig &&
        !string.IsNullOrWhiteSpace(DeviceId) &&
        !string.IsNullOrWhiteSpace(Certificate) &&
        !string.IsNullOrWhiteSpace(RootSignature) &&
        !string.IsNullOrWhiteSpace(RootPublicKey);
}

public sealed record TrustedWifi(
    string Key,
    string Name,
    string Ssid,
    string Bssid,
    string Gateway,
    DateTimeOffset AddedAt);

public sealed record TrustedLanPeer(
    string DeviceId,
    string DeviceName,
    string PublicKey,
    DateTimeOffset AddedAt,
    DateTimeOffset LastSeen);

public sealed record DirectKnownDevice(
    string DeviceId,
    string DeviceName,
    DateTimeOffset LastSeen);

public sealed record WifiSnapshot(
    string Key,
    string ProfileName,
    string Ssid,
    string Bssid,
    string Gateway,
    Guid AdapterId)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Ssid) ? ProfileName : Ssid;
    public string Details => $"网关 {Gateway}  ·  接入点 {Bssid}";
}
