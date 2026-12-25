using System.Text.Json;
using System.Text.Json.Nodes;

namespace FT.Windows.Core.Storage;

// Handles atomic persistence and lossless migration from legacy partitioned settings.json files.
public sealed class UnifiedSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _sync = new();
    private readonly string _path;

    public UnifiedSettingsStore()
        : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileTransfer", "settings.json"))
    {
    }

    public UnifiedSettingsStore(string filePath)
    {
        _path = Path.GetFullPath(filePath);
    }

    public string FilePath => _path;

    public AppSettings Load()
    {
        lock (_sync)
        {
            if (!File.Exists(_path)) return Normalize(new AppSettings());
            try
            {
                var raw = File.ReadAllText(_path);
                var root = JsonNode.Parse(raw) as JsonObject ?? throw new JsonException("配置根节点必须是对象。");
                if (IsV2(root))
                {
                    var loaded = root.Deserialize<AppSettings>(JsonOptions) ?? new AppSettings();
                    return Normalize(loaded);
                }

                var migrated = MigrateLegacy(root);
                SaveCore(migrated);
                return migrated;
            }
            catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
            {
                throw new InvalidDataException("配置文件无法读取或已损坏。", exception);
            }
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_sync)
        {
            var normalized = Normalize(settings);
            ValidateGeneral(normalized);
            SaveCore(normalized);
        }
    }

    public void Update(Action<AppSettings> mutate)
    {
        lock (_sync)
        {
            var current = Load();
            mutate(current);
            var normalized = Normalize(current);
            ValidateGeneral(normalized);
            SaveCore(normalized);
        }
    }

    public static void ValidateGeneral(AppSettings settings)
    {
        var name = settings.DeviceName.Trim();
        if (name.Length is < 1 or > 100 || name.Any(char.IsControl))
            throw new InvalidOperationException("设备名称必须为 1 到 100 个可见字符。");
        settings.DeviceName = name;
        if (string.IsNullOrWhiteSpace(settings.InboxPath))
            throw new InvalidOperationException("请先设置收件目录。");
        settings.InboxPath = Path.GetFullPath(settings.InboxPath);
    }

    public static (string NormalizedUrl, byte[] SpkiPin) ValidateServerEndpoint(string serverUrl, string serverSpkiSha256)
    {
        var trimmedUrl = serverUrl.Trim();
        if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidOperationException("服务器地址必须是有效的 HTTPS 地址（不含查询参数或锚点）。");
        }

        byte[] pin;
        try { pin = Convert.FromBase64String(serverSpkiSha256.Trim()); }
        catch (FormatException exception)
        {
            throw new InvalidOperationException("服务器公钥固定值（SPKI SHA-256）必须是有效的 Base64。", exception);
        }
        if (pin.Length != 32)
            throw new InvalidOperationException("服务器公钥固定值（SPKI SHA-256）解码后必须为 32 字节。");
        return (trimmedUrl.TrimEnd('/'), pin);
    }

    private static bool IsV2(JsonObject root)
    {
        if (root.TryGetPropertyValue("schemaVersion", out var versionNode) && versionNode is JsonValue val && val.TryGetValue<int>(out var version))
            return version >= AppSettings.CurrentSchemaVersion;
        return false;
    }

    private static AppSettings MigrateLegacy(JsonObject root)
    {
        var result = new AppSettings { SchemaVersion = AppSettings.CurrentSchemaVersion };
        var serverNode = root["server"] as JsonObject;
        var lanNode = root["lan"] as JsonObject;
        var directNode = root["direct"] as JsonObject;

        var deviceName = GetString(serverNode, "deviceName")
            ?? GetString(lanNode, "deviceName")
            ?? GetString(directNode, "deviceName")
            ?? GetString(root, "deviceName");
        if (!string.IsNullOrWhiteSpace(deviceName)) result.DeviceName = deviceName;

        var inboxPath = GetString(serverNode, "inboxPath")
            ?? GetString(lanNode, "inboxPath")
            ?? GetString(directNode, "inboxPath")
            ?? GetString(root, "inboxPath");
        if (!string.IsNullOrWhiteSpace(inboxPath)) result.InboxPath = inboxPath;

        if (serverNode is not null)
        {
            result.IdentityKeyName = GetString(serverNode, "identityKeyName");
            result.Server.ServerUrl = GetString(serverNode, "serverUrl") ?? "";
            result.Server.ServerSpkiSha256 = GetString(serverNode, "serverSpkiSha256") ?? "";
            result.Server.DeviceId = GetString(serverNode, "deviceId");
            result.Server.Certificate = GetString(serverNode, "certificate");
            result.Server.RootSignature = GetString(serverNode, "rootSignature");
            result.Server.RootPublicKey = GetString(serverNode, "rootPublicKey");
        }

        if (lanNode is not null && lanNode["trustedNetworks"] is JsonNode networksNode)
        {
            var networks = networksNode.Deserialize<List<TrustedWifi>>(JsonOptions);
            if (networks is not null) result.TrustedNetworks = networks;
        }

        if (directNode is not null)
        {
            var directId = GetString(directNode, "deviceId");
            if (!string.IsNullOrWhiteSpace(directId)) result.DirectDeviceId = directId;
            if (directNode["knownDevices"] is JsonNode knownNode)
            {
                var known = knownNode.Deserialize<List<DirectKnownDevice>>(JsonOptions);
                if (known is not null) result.DirectKnownDevices = known;
            }
        }

        return Normalize(result);
    }

    private static string? GetString(JsonObject? obj, string name)
    {
        if (obj is null) return null;
        foreach (var pair in obj)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase) && pair.Value is JsonValue value && value.TryGetValue<string>(out var text))
                return text;
        }
        return null;
    }

    private static AppSettings Normalize(AppSettings settings)
    {
        settings.SchemaVersion = AppSettings.CurrentSchemaVersion;
        if (string.IsNullOrWhiteSpace(settings.DeviceName)) settings.DeviceName = Environment.MachineName;
        settings.DeviceName = settings.DeviceName.Trim();
        if (string.IsNullOrWhiteSpace(settings.InboxPath)) settings.InboxPath = AppSettings.DefaultInboxPath();
        settings.InboxPath = Path.GetFullPath(settings.InboxPath);
        if (string.IsNullOrWhiteSpace(settings.DirectDeviceId) || settings.DirectDeviceId.Length != 32 || !settings.DirectDeviceId.All(Uri.IsHexDigit))
            settings.DirectDeviceId = Guid.NewGuid().ToString("N");
        settings.DirectDeviceId = settings.DirectDeviceId.ToLowerInvariant();
        settings.Server ??= new ServerSettings();
        settings.Server.ServerUrl = (settings.Server.ServerUrl ?? "").Trim().TrimEnd('/');
        settings.Server.ServerSpkiSha256 = (settings.Server.ServerSpkiSha256 ?? "").Trim();
        settings.TrustedNetworks = (settings.TrustedNetworks ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item.Key))
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
        settings.TrustedLanPeers = (settings.TrustedLanPeers ?? [])
            .Where(item => item.DeviceId.Length == 32 && item.DeviceId.All(Uri.IsHexDigit) && !string.IsNullOrWhiteSpace(item.PublicKey))
            .GroupBy(item => item.DeviceId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(item => item.LastSeen).First())
            .ToList();
        settings.DirectKnownDevices = (settings.DirectKnownDevices ?? [])
            .Where(item => item.DeviceId.Length == 32 && item.DeviceId.All(Uri.IsHexDigit))
            .GroupBy(item => item.DeviceId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(item => item.LastSeen).First())
            .ToList();
        return settings;
    }

    private void SaveCore(AppSettings settings)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temporary, _path, true);
    }
}
