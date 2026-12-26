using System.Security.Cryptography;
using FT.Windows.Core.Identity;
using FT.Windows.Core.Storage;

namespace FT.Windows.Core.Transports.Server;

public sealed class ServerEnrollmentClient(UnifiedSettingsStore settingsStore, IIdentityKeyProvider identityProvider)
{
    public async Task<EnrollmentDisplay> BeginAsync(string serverUrl, string serverSpkiSha256, string deviceName, CancellationToken cancellationToken)
    {
        var (normalizedUrl, _) = UnifiedSettingsStore.ValidateServerEndpoint(serverUrl, serverSpkiSha256);
        string keyName = "";
        var normalizedName = deviceName.Trim();
        settingsStore.Update(settings =>
        {
            settings.DeviceName = normalizedName;
            settings.Server.ServerUrl = normalizedUrl;
            settings.Server.ServerSpkiSha256 = serverSpkiSha256.Trim();
            keyName = identityProvider.EnsureKey(settings.IdentityKeyName);
            settings.IdentityKeyName = keyName;
        });

        var publicKey = identityProvider.ExportPublicKey(keyName);
        var nonce = RandomNumberGenerator.GetBytes(32);
        var proof = identityProvider.Sign(keyName, CryptoCodec.EnrollmentMessage(normalizedName, publicKey, nonce));
        await using var api = new ServerApiClient(normalizedUrl, serverSpkiSha256.Trim());
        var created = await api.CreateEnrollmentAsync(
            new EnrollmentCreateRequest(normalizedName, Base64Url.Encode(publicKey), Base64Url.Encode(nonce), Base64Url.Encode(proof)),
            cancellationToken);
        return new EnrollmentDisplay(
            created.EnrollmentId,
            created.PollingCredential,
            created.ComparisonCode,
            CryptoCodec.DeviceId(publicKey),
            CryptoCodec.PublicKeyFingerprint(publicKey),
            created.ExpiresAt);
    }

    public async Task WaitForApprovalAsync(EnrollmentDisplay enrollment, IProgress<Notice>? progress, CancellationToken cancellationToken)
    {
        var settings = settingsStore.Load();
        await using var api = new ServerApiClient(settings.Server.ServerUrl, settings.Server.ServerSpkiSha256);
        while (DateTimeOffset.UtcNow < enrollment.ExpiresAt)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = await api.GetEnrollmentAsync(enrollment.EnrollmentId, enrollment.PollingCredential, cancellationToken);
            if (string.Equals(status.Status, "approved", StringComparison.OrdinalIgnoreCase))
            {
                if (status.Certificate is null || status.RootSignature is null || status.RootPublicKey is null)
                    throw new TransportException(NoticeCode.IncompleteCertificate);
                var keyName = settings.IdentityKeyName ?? throw new TransportException(NoticeCode.MissingKey);
                var publicKey = identityProvider.ExportPublicKey(keyName);
                var certificate = Base64Url.Decode(status.Certificate);
                var rootSignature = Base64Url.Decode(status.RootSignature);
                var rootPublicKey = Base64Url.Decode(status.RootPublicKey);
                var parsed = CryptoCodec.ParseCertificate(certificate);
                if (parsed.DeviceId != CryptoCodec.DeviceId(publicKey) ||
                    !parsed.PublicKey.AsSpan().SequenceEqual(publicKey) ||
                    !CryptoCodec.Verify(rootPublicKey, certificate, rootSignature))
                {
                    throw new TransportException(NoticeCode.InvalidSignature);
                }
                settingsStore.Update(current =>
                {
                    current.Server.DeviceId = parsed.DeviceId;
                    current.Server.Certificate = status.Certificate;
                    current.Server.RootSignature = status.RootSignature;
                    current.Server.RootPublicKey = status.RootPublicKey;
                });
                progress?.Report(NoticeCode.Authorized);
                return;
            }
            if (string.Equals(status.Status, "expired", StringComparison.OrdinalIgnoreCase))
                throw new TransportException(NoticeCode.RequestExpired);
            progress?.Report(NoticeCode.AwaitingApproval);
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
        throw new TransportException(NoticeCode.RequestExpired);
    }
}
