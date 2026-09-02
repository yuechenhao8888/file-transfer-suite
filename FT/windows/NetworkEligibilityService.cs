using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Http;
using ServerTransfer.Windows;
using TrustedLanTransfer.Windows;

namespace FT.Windows;

public static class NetworkEligibilityService
{
    public static async Task<(bool Available, string Text)> ServerAsync(CancellationToken cancellationToken)
    {
        var settings = new ClientSettingsStore().Load();
        var identity = new IdentityKey();
        if (!settings.IsAuthorized || !identity.IsAvailable(settings.IdentityKeyName)) return (false, "未获得有效的服务器授权");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var expectedPin = Convert.FromBase64String(settings.ServerSpkiSha256);
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, certificate, _, _) => ValidatePin(certificate, expectedPin)
            };
            using var http = new HttpClient(handler) { BaseAddress = new(settings.ServerUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(5) };
            using var response = await http.GetAsync("health/live", timeout.Token);
            response.EnsureSuccessStatusCode();
            return (true, "服务器可连接，设备已授权");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (false, "已授权，但当前无法连接服务器");
        }
    }

    private static bool ValidatePin(X509Certificate2? certificate, byte[] expectedPin)
    {
        if (certificate is null) return false;
        try { using var key = certificate.GetECDsaPublicKey(); return key is not null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(key.ExportSubjectPublicKeyInfo()), expectedPin); }
        catch (CryptographicException) { return false; }
    }

    public static (bool Available, string Text) TrustedLan()
    {
        using var wifi = new WifiNetworkService();
        var current = wifi.GetCurrent();
        if (current is null) return (false, "当前没有连接 Wi-Fi");
        var trusted = new LanSettingsStore().Load().TrustedNetworks.Any(item => item.Key == current.Key);
        return trusted ? (true, $"已连接可信网络：{current.DisplayName}") : (false, $"当前网络尚未信任：{current.DisplayName}");
    }

    public static (bool Available, string Text) WifiDirect()
    {
        var result = WlanOpenHandle(2, IntPtr.Zero, out _, out var client);
        if (result != 0) return (false, "Windows Wi-Fi 服务不可用");
        try
        {
            result = WlanEnumInterfaces(client, IntPtr.Zero, out var list);
            if (result != 0 || list == IntPtr.Zero) return (false, "没有检测到 Wi-Fi 网卡");
            try { return Marshal.ReadInt32(list) > 0 ? (true, "已检测到 Wi-Fi 网卡") : (false, "没有检测到 Wi-Fi 网卡"); }
            finally { WlanFreeMemory(list); }
        }
        finally { WlanCloseHandle(client, IntPtr.Zero); }
    }

    [DllImport("wlanapi.dll")] private static extern uint WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr clientHandle);
    [DllImport("wlanapi.dll")] private static extern uint WlanCloseHandle(IntPtr clientHandle, IntPtr reserved);
    [DllImport("wlanapi.dll")] private static extern uint WlanEnumInterfaces(IntPtr clientHandle, IntPtr reserved, out IntPtr interfaceList);
    [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr memory);
}
