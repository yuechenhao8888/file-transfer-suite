using FT.Windows.Core;
using FT.Windows.Core.Transports;

namespace FT.Windows.Localization;

public sealed partial class Loc
{
    public string ModeName(TransferMode mode) => mode switch
    {
        TransferMode.Server => ServerMode,
        TransferMode.TrustedLan => LanMode,
        TransferMode.WifiDirect => "Wi-Fi Direct",
        _ => AppName
    };

    public string Subtitle(TransferMode mode) => mode switch
    {
        TransferMode.Server => Pick("跨网络加密传输", "Share files and text securely across networks"),
        TransferMode.TrustedLan => Pick("同一 Wi-Fi 下高速直传", "Send files and text directly over the same Wi-Fi network"),
        _ => Pick("无网络时的临时直连", "Connect nearby devices without a router")
    };

    public string Hint(NoticeCode code) => code switch
    {
        NoticeCode.MissingEndpoint => Pick("前往设置填写服务器地址与 SPKI 指纹", "Add the server address and fingerprint in Settings."),
        NoticeCode.Unauthorized => Pick("前往设置申请设备授权", "Request authorization in Settings."),
        NoticeCode.ServerOffline => Pick("请检查网络、服务器地址或证书指纹", "Check the network, address and fingerprint."),
        NoticeCode.NoWifi => Pick("请先连接家用路由器 Wi-Fi", "Connect to your home Wi-Fi first."),
        NoticeCode.UntrustedWifi => Pick("前往设置将当前 Wi-Fi 设为可信", "Trust this network in Settings."),
        NoticeCode.NoAdapter => Pick("需要可用的 Wi-Fi 适配器", "Enable or connect a Wi-Fi adapter."),
        _ => ""
    };

    public string ServerMode => Pick("服务器传输", "Server Transfer");
    public string LanMode => Pick("可信局域网", "Trusted Network");
    public string Backup => Pick("备用", "Fallback");
    public string Setup => Pick("去设置", "Settings");
    public string Enter => Pick("进入传输", "Connect");
    public string Checking => Pick("检测中…", "Checking…");
}
