using System.ComponentModel;
using System.Globalization;

namespace ServerTransfer.Authority.App;

public sealed class Loc : INotifyPropertyChanged
{
    public static Loc Current { get; } = new();
    private bool _chinese = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Toggle()
    {
        _chinese = !_chinese;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    public string Pick(string zh, string en) => _chinese ? zh : en;

    public string SwitchLanguage => Pick("English", "中文");
    public string Title => Pick("文件传输授权台", "FT Authority");
    public string Subtitle => Pick("离线根证书管理", "Offline Root Management");
    public string RootMissing => Pick("授权根未初始化", "Root not initialized");
    public string RootReady => Pick("授权根已就绪", "Root ready");
    public string RootPending => Pick("授权根待重试", "Root setup pending");
    public string Requests => Pick("待授权申请", "Pending Requests");
    public string Devices => Pick("已授权设备", "Authorized Devices");
    public string Settings => Pick("连接与根密钥", "Connection & Root Key");
    public string RequestHint => Pick("核对六位核对码、设备 ID 与公钥指纹一致后，再批准入网", "Verify the 6-digit code, device ID and fingerprint.");
    public string DeviceHint => Pick("管理已签发设备名称；撤销后可执行永久删除", "Rename devices or revoke access before permanently deleting a device.");
    public string SettingsHint => Pick("连接参数仅保存在本机，根私钥锁死在 Windows CNG 中不可导出", "Settings stay on this PC. Windows CNG prevents export of the root private key.");
    public string OpenEnrollment => Pick("开放注册 10 分钟", "Open for 10 min");
    public string CloseEnrollment => Pick("关闭注册", "Close Enrollment");
    public string Refresh => Pick("刷新", "Refresh");
    public string NoRequests => Pick("暂无待授权申请", "No pending requests");
    public string RequestHelp => Pick("点击右上角“开放注册 10 分钟”，在客户端发起申请后点击刷新即可看到待批准设备。", "Click “Open for 10 min”, submit a request from the client, then click Refresh to see the device here.");
    public string SetupHelp => Pick("尚未配置服务器 SSH 连接，请先前往“连接与根密钥”完成配置。", "Set up SSH under Connection & Root Key first.");
    public string GoToSettings => Pick("前往设置", "Go to Settings");
    public string Expires => Pick("有效期至 ", "Expires ");
    public string DeviceId => Pick("设备 ID", "Device ID");
    public string RequestId => Pick("申请编号", "Request ID");
    public string Fingerprint => Pick("公钥指纹", "Fingerprint");
    public string Approve => Pick("批准授权", "Approve");
    public string NoDevices => Pick("暂无已授权设备", "No authorized devices");
    public string DevicesHelp => Pick("批准新设备后，设备会在此处显示实时在线状态与授权记录。", "Approved devices appear here with their live status and authorization details.");
    public string Online => Pick("在线", "Online");
    public string Offline => Pick("离线", "Offline");
    public string Revoked => Pick("已撤销", "Revoked");
    public string Issued => Pick("授权时间", "Authorized on");
    public string SelectDevice => Pick("选择上方任意设备以改名、撤销或删除", "Select a device above to rename it, revoke its access or delete it.");
    public string DeviceName => Pick("设备名称", "Device name");
    public string SaveName => Pick("保存名称", "Save Name");
    public string Revoke => Pick("撤销设备", "Revoke Access");
    public string Delete => Pick("永久删除", "Delete Permanently");
    public string SshConnection => Pick("SSH 服务器连接", "SSH Connection");
    public string SshHelp => Pick("通过系统 OpenSSH 调用远端管理程序；所有个性化参数仅保存在当前 Windows 用户的本地配置中。", "The console uses Windows OpenSSH to run the remote admin tool. Settings are stored locally for the current Windows user.");
    public string SshTarget => Pick("SSH 地址", "SSH address");
    public string SshPort => Pick("SSH 端口（1-65535）", "SSH port (1–65535)");
    public string AdminPath => Pick("服务器管理程序路径", "Remote admin tool path");
    public string SaveSettings => Pick("保存连接设置", "Save Connection Settings");
    public string DefaultPort => Pick("默认端口 22，留空自动使用 22", "Leave blank to use port 22.");
    public string RootKey => Pick("本机授权根密钥", "Local Root Key");
    public string RootHelp => Pick("根私钥生成在当前 Windows 用户的 CNG 密钥库中且不可导出；SSH 认证由系统 ssh.exe 处理。全量重置仅需可用 SSH 连接，无需旧授权根，但会使全部旧设备失效。", "Windows CNG generates a non-exportable root private key for the current user. Windows ssh.exe handles authentication. A full reset requires only SSH access and revokes all existing devices, even without the old root key.");
    public string InitializeRoot => Pick("初始化授权根", "Initialize Root");
    public string ResetRoot => Pick("全量重置（SSH）", "Full Reset (SSH)");
    public string ClientConfig => Pick("客户端连接信息", "Client Connection Details");
    public string ClientConfigHint => Pick("在 Windows 或 Android 客户端的「设置 → 服务器」中填写以下两项", "Enter these details under Settings → Server on your Windows or Android client.");
    public string ServerUrl => Pick("服务器地址", "Server URL");
    public string ServerFingerprint => Pick("证书指纹", "Fingerprint");
    public string Copy => Pick("复制", "Copy");
    public string ClientInfoMissing => Pick("保存 SSH 连接并点击右上角「刷新」后，此处会自动显示客户端需填写的服务器地址和证书指纹。", "Save SSH settings and click Refresh to load the server URL and certificate fingerprint for clients.");
}
