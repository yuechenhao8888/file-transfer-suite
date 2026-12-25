using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FT.Windows.Core.Identity;
using FT.Windows.Core.Storage;
using FT.Windows.Core.Transports;

namespace FT.Windows.Core.Platform;

public sealed record ModeAvailability(TransferMode Mode, bool Available, string StatusText, string? ActionHint = null);

public sealed class ModeEligibilityService(
    UnifiedSettingsStore settingsStore,
    IIdentityKeyProvider identityProvider,
    IWifiNetworkProvider wifiProvider)
{
    public async Task<ModeAvailability> CheckServerAsync(CancellationToken cancellationToken)
    {
        var settings = settingsStore.Load();
        if (!settings.Server.HasEndpointConfig)
            return new(TransferMode.Server, false, "未配置服务器地址或证书指纹", "前往设置填写服务器地址与 SPKI 指纹");
        if (!settings.Server.IsAuthorized || !identityProvider.IsAvailable(settings.IdentityKeyName))
            return new(TransferMode.Server, false, "尚未获得有效的服务器设备授权", "前往设置申请设备授权");

        try
        {
            var (url, pin) = UnifiedSettingsStore.ValidateServerEndpoint(settings.Server.ServerUrl, settings.Server.ServerSpkiSha256);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, certificate, _, _) => ValidatePin(certificate, pin)
            };
            using var http = new HttpClient(handler) { BaseAddress = new Uri(url + "/"), Timeout = TimeSpan.FromSeconds(5) };
            using var response = await http.GetAsync("health/live", timeout.Token);
            response.EnsureSuccessStatusCode();
            return new(TransferMode.Server, true, "服务器已就绪，设备已授权");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new(TransferMode.Server, false, "已授权，但当前无法连接服务器", "请检查网络、服务器地址或证书指纹");
        }
    }

    public ModeAvailability CheckTrustedLan()
    {
        var current = wifiProvider.GetCurrent();
        if (current is null)
            return new(TransferMode.TrustedLan, false, "当前未连接 Wi-Fi", "请先连接家用路由器 Wi-Fi");
        var settings = settingsStore.Load();
        var isTrusted = settings.TrustedNetworks.Any(item => string.Equals(item.Key, current.Key, StringComparison.Ordinal));
        return isTrusted
            ? new(TransferMode.TrustedLan, true, $"已连接可信 Wi-Fi：{current.DisplayName}")
            : new(TransferMode.TrustedLan, false, $"当前 Wi-Fi 尚未加入可信列表：{current.DisplayName}", "前往设置将当前 Wi-Fi 设为可信");
    }

    public ModeAvailability CheckWifiDirect()
    {
        var hasAdapter = wifiProvider.HasWifiAdapter();
        return hasAdapter
            ? new(TransferMode.WifiDirect, true, "已检测到无线网卡")
            : new(TransferMode.WifiDirect, false, "未检测到可用无线网卡", "需要可用的 Wi-Fi 适配器");
    }

    private static bool ValidatePin(X509Certificate2? certificate, byte[] expectedPin)
    {
        if (certificate is null) return false;
        try
        {
            using var key = certificate.GetECDsaPublicKey();
            return key is not null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(key.ExportSubjectPublicKeyInfo()), expectedPin);
        }
        catch (CryptographicException) { return false; }
    }
}
