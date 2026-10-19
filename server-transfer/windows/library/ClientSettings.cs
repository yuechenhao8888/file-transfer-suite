using System.Text.Json;

namespace ServerTransfer.Windows;

public sealed class ClientSettings
{
    public string ServerUrl { get; set; } = "https://file.987168.xyz:8443";
    public string ServerSpkiSha256 { get; set; } = "Z12AWjorihtpWcOR2WwayOXSQkeTzHykNAMvU0LgbWA=";
    public string DeviceName { get; set; } = Environment.MachineName;
    public string InboxPath { get; set; } = DefaultInboxPath();
    public string? IdentityKeyName { get; set; }
    public string? DeviceId { get; set; }
    public string? Certificate { get; set; }
    public string? RootSignature { get; set; }
    public string? RootPublicKey { get; set; }
    public bool IsAuthorized => IdentityKeyName is not null && DeviceId is not null && Certificate is not null && RootSignature is not null && RootPublicKey is not null;

    public static string DefaultInboxPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "ServerTransfer");
}

public sealed class ClientSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path;
    public static Func<ClientSettings?>? LoadOverride { get; set; }
    public static Action<ClientSettings>? SaveOverride { get; set; }

    public ClientSettingsStore()
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ServerTransferClient");
        _path = Path.Combine(directory, "settings.json");
    }

    public ClientSettings Load()
    {
        try
        {
            var settings = LoadOverride?.Invoke() ?? (File.Exists(_path) ? JsonSerializer.Deserialize<ClientSettings>(File.ReadAllText(_path), JsonOptions) : null) ?? new ClientSettings();
            if (string.IsNullOrWhiteSpace(settings.InboxPath)) settings.InboxPath = ClientSettings.DefaultInboxPath();
            return settings;
        }
        catch (JsonException exception) { throw new ClientException("客户端设置文件已损坏。", exception); }
    }

    public void Save(ClientSettings settings)
    {
        Validate(settings);
        if (SaveOverride is not null)
        {
            SaveOverride(settings);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temporary, _path, true);
    }

    public static void Validate(ClientSettings settings)
    {
        if (!Uri.TryCreate(settings.ServerUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ClientException("服务器地址必须是 HTTPS 地址。");
        settings.ServerUrl = settings.ServerUrl.TrimEnd('/');
        if (settings.DeviceName.Trim().Length is < 1 or > 100 || settings.DeviceName.Any(char.IsControl)) throw new ClientException("设备名称无效。");
        settings.DeviceName = settings.DeviceName.Trim();
        if (!string.IsNullOrWhiteSpace(settings.InboxPath)) settings.InboxPath = Path.GetFullPath(settings.InboxPath);
        var pin = Convert.FromBase64String(settings.ServerSpkiSha256);
        if (pin.Length != 32) throw new ClientException("服务器证书指纹无效。");
    }
}
