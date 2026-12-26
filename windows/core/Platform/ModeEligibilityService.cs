using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FT.Windows.Core.Identity;
using FT.Windows.Core.Storage;
using FT.Windows.Core.Transports;

namespace FT.Windows.Core.Platform;

public sealed record ModeAvailability(TransferMode Mode, bool Available, Notice Status);

public sealed class ModeEligibilityService(
    UnifiedSettingsStore settingsStore,
    IIdentityKeyProvider identityProvider,
    IWifiNetworkProvider wifiProvider)
{
    public async Task<ModeAvailability> CheckServerAsync(CancellationToken cancellationToken)
    {
        var settings = settingsStore.Load();
        if (!settings.Server.HasEndpointConfig)
            return new(TransferMode.Server, false, NoticeCode.MissingEndpoint);
        if (!settings.Server.IsAuthorized || !identityProvider.IsAvailable(settings.IdentityKeyName))
            return new(TransferMode.Server, false, NoticeCode.Unauthorized);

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
            return new(TransferMode.Server, true, NoticeCode.ServerReady);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new(TransferMode.Server, false, NoticeCode.ServerOffline);
        }
    }

    public ModeAvailability CheckTrustedLan()
    {
        var current = wifiProvider.GetCurrent();
        if (current is null)
            return new(TransferMode.TrustedLan, false, NoticeCode.NoWifi);
        var settings = settingsStore.Load();
        var isTrusted = settings.TrustedNetworks.Any(item => string.Equals(item.Key, current.Key, StringComparison.Ordinal));
        return isTrusted
            ? new(TransferMode.TrustedLan, true, new Notice(NoticeCode.TrustedWifi, current.DisplayName))
            : new(TransferMode.TrustedLan, false, new Notice(NoticeCode.UntrustedWifi, current.DisplayName));
    }

    public ModeAvailability CheckWifiDirect()
    {
        var hasAdapter = wifiProvider.HasWifiAdapter();
        return hasAdapter
            ? new(TransferMode.WifiDirect, true, NoticeCode.AdapterFound)
            : new(TransferMode.WifiDirect, false, NoticeCode.NoAdapter);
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
