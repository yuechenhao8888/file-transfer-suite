using System.Text.Json;

namespace WifiDirectTransfer.Windows;

public sealed class DirectSettings
{
    public string DeviceName { get; set; } = Environment.MachineName;
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public string InboxPath { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "WifiDirectTransfer");
    public List<KnownDevice> KnownDevices { get; set; } = [];
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WifiDirectTransfer", "settings.json");
    public static Func<DirectSettings?>? LoadOverride { get; set; }
    public static Action<DirectSettings>? SaveOverride { get; set; }

    public DirectSettings Load()
    {
        try
        {
            var settings = (LoadOverride?.Invoke() ?? (File.Exists(_path) ? JsonSerializer.Deserialize<DirectSettings>(File.ReadAllText(_path), JsonOptions) : null)) ?? new();
            if (string.IsNullOrWhiteSpace(settings.DeviceName)) settings.DeviceName = Environment.MachineName;
            if (settings.DeviceId.Length != 32 || !settings.DeviceId.All(Uri.IsHexDigit)) settings.DeviceId = Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(settings.InboxPath)) settings.InboxPath = new DirectSettings().InboxPath;
            settings.InboxPath = Path.GetFullPath(settings.InboxPath);
            settings.KnownDevices = settings.KnownDevices
                .Where(item => item.DeviceId.Length == 32 && item.DeviceId.All(Uri.IsHexDigit))
                .GroupBy(item => item.DeviceId, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(item => item.LastSeen).First())
                .ToList();
            return settings;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new DirectTransferException("Wi-Fi Direct 设置文件无法读取。", exception);
        }
    }

    public void Save(DirectSettings settings)
    {
        settings.DeviceName = settings.DeviceName.Trim();
        if (settings.DeviceName.Length is < 1 or > 100 || settings.DeviceName.Any(char.IsControl)) throw new DirectTransferException("设备名称无效。");
        settings.InboxPath = Path.GetFullPath(settings.InboxPath);
        Directory.CreateDirectory(settings.InboxPath);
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
