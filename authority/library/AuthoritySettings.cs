using System.Text.Json;

namespace ServerTransfer.Authority;

public sealed class AuthoritySettings
{
    public const int DefaultSshPort = 22;
    public string SshTarget { get; set; } = "";
    public int SshPort { get; set; } = DefaultSshPort;
    public string RemoteAdminPath { get; set; } = "/opt/file-transfer/server-transfer-admin";
    public string? RootKeyName { get; set; }
    public string? PendingRootKeyName { get; set; }
}

public sealed class AuthoritySettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _settingsPath;

    public AuthoritySettingsStore(string? settingsPath = null)
    {
        if (string.IsNullOrWhiteSpace(settingsPath))
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ServerTransferAuthority");
            _settingsPath = Path.Combine(directory, "settings.json");
        }
        else
        {
            _settingsPath = settingsPath;
        }
    }

    public AuthoritySettings Load()
    {
        if (!File.Exists(_settingsPath)) return new AuthoritySettings();
        try { return JsonSerializer.Deserialize<AuthoritySettings>(File.ReadAllText(_settingsPath), JsonOptions) ?? new AuthoritySettings(); }
        catch (JsonException exception) { throw new AuthorityException("授权台设置文件已损坏。", "The authority settings file is corrupted.", exception); }
    }

    public void Save(AuthoritySettings settings)
    {
        ValidateConnection(settings.SshTarget, settings.SshPort, settings.RemoteAdminPath);
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        var temporary = _settingsPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temporary, _settingsPath, true);
    }

    public static void ValidateConnection(string target, int port, string remotePath)
    {
        if (string.IsNullOrWhiteSpace(target))
            throw new AuthorityException("请填写 SSH 地址，格式为 user@host。", "Enter an SSH address in user@host format.");
        if (target.StartsWith('-'))
            throw new AuthorityException("SSH 地址不能以 '-' 开头，请使用 user@host 格式。", "The SSH address cannot start with '-'. Use user@host.");
        if (target.Any(character => !(char.IsLetterOrDigit(character) || character is '@' or '.' or ':' or '-' or '_' or '[' or ']')))
            throw new AuthorityException("SSH 地址格式无效，请使用 user@host。", "Invalid SSH address. Use user@host.");
        if (port is < 1 or > 65535)
            throw new AuthorityException("SSH 端口无效，请输入 1 到 65535 之间的整数。", "Enter an SSH port between 1 and 65535.");
        if (string.IsNullOrWhiteSpace(remotePath) || remotePath[0] != '/' || remotePath.Any(character => !(char.IsLetterOrDigit(character) || character is '/' or '.' or '-' or '_')))
            throw new AuthorityException("服务器管理程序路径格式无效。", "Invalid path to the remote admin tool.");
    }
}
