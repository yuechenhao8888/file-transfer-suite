using System.Text.Json;

namespace TrustedLanTransfer.Windows;

public sealed class LanSettings
{
    public string DeviceName { get; set; } = Environment.MachineName;
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public string InboxPath { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "TrustedLanTransfer");
    public List<TrustedWifi> TrustedNetworks { get; set; } = [];
}

public sealed class LanSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrustedLanTransfer", "settings.json");
    public static Func<LanSettings?>? LoadOverride { get; set; }
    public static Action<LanSettings>? SaveOverride { get; set; }

    public LanSettings Load()
    {
        try
        {
            var settings = (LoadOverride?.Invoke() ?? (File.Exists(_path) ? JsonSerializer.Deserialize<LanSettings>(File.ReadAllText(_path), JsonOptions) : null)) ?? new();
            if (string.IsNullOrWhiteSpace(settings.DeviceName)) settings.DeviceName = Environment.MachineName;
            if (settings.DeviceId.Length != 32 || !settings.DeviceId.All(Uri.IsHexDigit)) settings.DeviceId = Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(settings.InboxPath)) settings.InboxPath = new LanSettings().InboxPath;
            settings.InboxPath = Path.GetFullPath(settings.InboxPath);
            settings.TrustedNetworks = settings.TrustedNetworks.GroupBy(item => item.Key, StringComparer.Ordinal).Select(group => group.First()).ToList();
            return settings;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new LanException("局域网设置文件无法读取。", exception);
        }
    }

    public void Save(LanSettings settings)
    {
        settings.DeviceName = settings.DeviceName.Trim();
        if (settings.DeviceName.Length is < 1 or > 100 || settings.DeviceName.Any(char.IsControl)) throw new LanException("设备名称无效。");
        settings.InboxPath = Path.GetFullPath(settings.InboxPath);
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
}
