using System.Text.Json;

namespace ServerTransfer.Authority;

public sealed class AuthoritySettings
{
    public string SshTarget { get; set; } = "ubuntu@92.5.64.232";
    public string RemoteAdminPath { get; set; } = "/opt/file-transfer/server-transfer-admin";
    public string? RootKeyName { get; set; }
    public string? PendingRootKeyName { get; set; }
}

public sealed class AuthoritySettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _settingsPath;

    public AuthoritySettingsStore()
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ServerTransferAuthority");
        _settingsPath = Path.Combine(directory, "settings.json");
    }

    public AuthoritySettings Load()
    {
        if (!File.Exists(_settingsPath)) return new AuthoritySettings();
        try { return JsonSerializer.Deserialize<AuthoritySettings>(File.ReadAllText(_settingsPath), JsonOptions) ?? new AuthoritySettings(); }
        catch (JsonException exception) { throw new AuthorityException("授权台设置文件已损坏。", exception); }
    }

    public void Save(AuthoritySettings settings)
    {
        ValidateConnection(settings.SshTarget, settings.RemoteAdminPath);
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        var temporary = _settingsPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temporary, _settingsPath, true);
    }

    public static void ValidateConnection(string target, string remotePath)
    {
        if (string.IsNullOrWhiteSpace(target) || target.Any(character => !(char.IsLetterOrDigit(character) || character is '@' or '.' or ':' or '-' or '_' or '[' or ']')))
            throw new AuthorityException("SSH 地址格式无效。请使用 user@host。 ");
        if (string.IsNullOrWhiteSpace(remotePath) || remotePath[0] != '/' || remotePath.Any(character => !(char.IsLetterOrDigit(character) || character is '/' or '.' or '-' or '_')))
            throw new AuthorityException("服务器管理程序路径格式无效。");
    }
}
