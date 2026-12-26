using FT.Windows.Core.Storage;

namespace FT.Windows.Localization;

public sealed partial class Loc
{
    public string Wifi(WifiSnapshot? wifi)
    {
        if (wifi is null) return Pick("当前未连接 Wi-Fi", "Not connected to Wi-Fi");
        return $"{wifi.DisplayName}  ·  {NetworkDetails(wifi.Gateway, wifi.Bssid)}";
    }

    public string NetworkDetails(string gateway, string bssid) =>
        Pick($"网关 {NetworkValue(gateway)} · 接入点 {NetworkValue(bssid)}", $"Gateway: {NetworkValue(gateway)} · Access point: {NetworkValue(bssid)}");

    private string NetworkValue(string value) => string.IsNullOrEmpty(value) || value == "未知" ? Pick("未知", "Unknown") : value;
    public string WifiTrusted(string name) => Pick($"已信任 Wi-Fi：{name}", $"Added {name} to trusted networks");
    public string WifiRemoved(string name) => Pick($"已移除可信 Wi-Fi：{name}", $"Removed {name} from trusted networks");
    public string PeerRemoved(string name) => Pick($"已撤销局域网设备信任：{name}", $"No longer trusting {name}");
    public string DeviceRemoved(string name) => Pick($"已删除 Wi-Fi Direct 设备：{name}", $"Removed {name} from known Wi-Fi Direct devices");
    public string SaveAll => Pick("保存全部设置", "Save All Settings");
    public string General => Pick("通用设置", "General");
    public string DeviceName => Pick("设备名称", "Device name");
    public string DevicePlaceholder => Pick("输入此设备的显示名称", "Enter a name for this device");
    public string Inbox => Pick("收件目录", "Inbox folder");
    public string Browse => Pick("选择目录", "Browse…");
    public string Open => Pick("打开", "Open");
    public string ChooseInbox => Pick("选择统一收件目录", "Choose an Inbox Folder");
    public string Server => Pick("服务器", "Server");
    public string ServerUrl => Pick("服务器地址（HTTPS）", "Server address (HTTPS)");
    public string ServerPin => Pick("服务器证书公钥指纹（SPKI SHA-256 Base64）", "Server public key fingerprint (SPKI SHA-256, Base64)");
    public string PinHint => Pick("32 字节 Base64 公钥指纹", "Enter the 32-byte fingerprint encoded in Base64");
    public string Request => Pick("申请设备授权", "Request Authorization");
    public string Renew => Pick("重新申请授权", "Request Authorization Again");
    public string CancelRequest => Pick("取消申请", "Cancel Request");
    public string CodeLabel => Pick("6 位核对码", "Verification code");
    public string Networks => Pick("已信任 Wi-Fi", "Trusted Wi-Fi Networks");
    public string NoNetworks => Pick("暂无可信 Wi-Fi", "No trusted Wi-Fi networks yet");
    public string Remove => Pick("移除", "Remove");
    public string Devices => Pick("已信任设备", "Trusted Devices");
    public string NoDevices => Pick("暂无已信任设备", "No trusted devices yet");
    public string Fingerprint => Pick(" · 指纹 ", " · Fingerprint: ");
    public string LastSeen => Pick(" · 最近连接：", " · Last connected: ");
    public string DeviceId => Pick("ID：", "ID: ");
    public string Revoke => Pick("撤销信任", "Stop Trusting");
    public string Known => Pick("Wi-Fi Direct 已知设备", "Known Wi-Fi Direct Devices");
    public string NoKnown => Pick("暂无已知设备", "No known devices yet");
    public string Forget => Pick("删除", "Forget");
    public string Saved => Pick("设置已保存", "Settings saved");
    public string Submitting => Pick("正在提交授权申请…", "Submitting request…");
    public string CheckCode => Pick("请在授权台核对上方 6 位码并点击批准…", "Check the code in FT Authority, then click Approve.");
    public string Approved => Pick("服务器设备授权已完成", "Device authorized");
    public string RequestCancelled => Pick("已取消授权申请", "Request cancelled");
    public string RequestId => Pick("申请编号：", "Request ID: ");
    public string EnrollmentDeviceId => Pick("设备 ID：", "Device ID: ");
    public string PublicKey => Pick("公钥指纹：", "Public key fingerprint: ");
}
