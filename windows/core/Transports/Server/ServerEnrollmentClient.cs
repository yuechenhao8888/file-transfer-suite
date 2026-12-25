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

    public async Task WaitForApprovalAsync(EnrollmentDisplay enrollment, IProgress<string>? progress, CancellationToken cancellationToken)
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
                    throw new TransportException("授权台返回的证书信息不完整。");
                var keyName = settings.IdentityKeyName ?? throw new TransportException("本机设备密钥缺失。");
                var publicKey = identityProvider.ExportPublicKey(keyName);
                var certificate = Base64Url.Decode(status.Certificate);
                var rootSignature = Base64Url.Decode(status.RootSignature);
                var rootPublicKey = Base64Url.Decode(status.RootPublicKey);
                var parsed = CryptoCodec.ParseCertificate(certificate);
                if (parsed.DeviceId != CryptoCodec.DeviceId(publicKey) ||
                    !parsed.PublicKey.AsSpan().SequenceEqual(publicKey) ||
                    !CryptoCodec.Verify(rootPublicKey, certificate, rootSignature))
                {
                    throw new TransportException("授权证书验签失败。");
                }
                settingsStore.Update(current =>
                {
                    current.Server.DeviceId = parsed.DeviceId;
                    current.Server.Certificate = status.Certificate;
                    current.Server.RootSignature = status.RootSignature;
                    current.Server.RootPublicKey = status.RootPublicKey;
                });
                progress?.Report("设备授权已完成");
                return;
            }
            if (string.Equals(status.Status, "expired", StringComparison.OrdinalIgnoreCase))
                throw new TransportException("授权申请已过期，请重新发起申请。");
            progress?.Report("正在等待授权台批准…");
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
        throw new TransportException("授权申请已过期，请重新发起申请。");
    }
}
