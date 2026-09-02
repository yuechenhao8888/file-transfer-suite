using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using ServerTransfer.Windows;
using TrustedLanTransfer.Windows;
using WifiDirectTransfer.Windows;

namespace FT.Windows;

internal static class UnifiedSettingsStorage
{
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string PathName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileTransfer", "settings.json");

    public static void Configure()
    {
        ClientSettingsStore.LoadOverride = () => Load<ClientSettings>("server");
        ClientSettingsStore.SaveOverride = value => Save("server", value);
        LanSettingsStore.LoadOverride = () => Load<LanSettings>("lan");
        LanSettingsStore.SaveOverride = value => Save("lan", value);
        WifiDirectTransfer.Windows.SettingsStore.LoadOverride = () => Load<DirectSettings>("direct");
        WifiDirectTransfer.Windows.SettingsStore.SaveOverride = value => Save("direct", value);
    }

    private static T? Load<T>(string section)
    {
        lock (Sync)
        {
            if (!File.Exists(PathName)) return default;
            var root = JsonNode.Parse(File.ReadAllText(PathName)) as JsonObject ?? throw new JsonException();
            return root[section] is JsonNode value ? value.Deserialize<T>(JsonOptions) : default;
        }
    }

    private static void Save<T>(string section, T value)
    {
        lock (Sync)
        {
            var directory = Path.GetDirectoryName(PathName)!;
            Directory.CreateDirectory(directory);
            var root = File.Exists(PathName) ? JsonNode.Parse(File.ReadAllText(PathName)) as JsonObject ?? throw new JsonException() : new JsonObject();
            root[section] = JsonSerializer.SerializeToNode(value, JsonOptions);
            var temporary = PathName + ".tmp";
            File.WriteAllText(temporary, root.ToJsonString(JsonOptions));
            File.Move(temporary, PathName, true);
        }
    }
}
