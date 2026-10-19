using System.Security.Cryptography;

namespace ServerTransfer.Windows;

public sealed class EnrollmentCoordinator(ClientSettingsStore store, IdentityKey identity)
{
    public ClientSettings Settings { get; } = store.Load();

    public void SaveGeneralSettings(string serverUrl, string pin, string deviceName, string inboxPath)
    {
        Settings.ServerUrl = serverUrl;
        Settings.ServerSpkiSha256 = pin;
        Settings.DeviceName = deviceName;
        Settings.InboxPath = inboxPath;
        store.Save(Settings);
    }

    public async Task<EnrollmentDisplay> BeginAsync(CancellationToken cancellationToken)
    {
        var keyName = identity.Ensure(Settings);
        store.Save(Settings);
        var publicKey = identity.ExportPublicKey(keyName);
        var nonce = RandomNumberGenerator.GetBytes(32);
        var proof = identity.Sign(keyName, CryptoCodec.EnrollmentMessage(Settings.DeviceName, publicKey, nonce));
        await using var api = new ServerApi(Settings);
        var created = await api.CreateEnrollmentAsync(new(Settings.DeviceName, Base64Url.Encode(publicKey), Base64Url.Encode(nonce), Base64Url.Encode(proof)), cancellationToken);
        var fingerprint = Convert.ToHexString(SHA256.HashData(publicKey)).ToLowerInvariant();
        return new(created.EnrollmentId, created.PollingCredential, created.ComparisonCode, CryptoCodec.DeviceId(publicKey), fingerprint, created.ExpiresAt);
    }

    public async Task WaitForApprovalAsync(EnrollmentDisplay enrollment, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        await using var api = new ServerApi(Settings);
        while (DateTimeOffset.UtcNow < enrollment.ExpiresAt)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = await api.GetEnrollmentAsync(enrollment.EnrollmentId, enrollment.PollingCredential, cancellationToken);
            if (status.Status == "approved")
            {
                if (status.Certificate is null || status.RootSignature is null || status.RootPublicKey is null) throw new ClientException("授权结果不完整。");
                var publicKey = identity.ExportPublicKey(Settings.IdentityKeyName!);
                var certificate = Base64Url.Decode(status.Certificate);
                var rootSignature = Base64Url.Decode(status.RootSignature);
                var root = Base64Url.Decode(status.RootPublicKey);
                var parsed = CryptoCodec.ParseCertificate(certificate);
                if (parsed.DeviceId != CryptoCodec.DeviceId(publicKey) || !parsed.PublicKey.AsSpan().SequenceEqual(publicKey) || !CryptoCodec.Verify(root, certificate, rootSignature)) throw new ClientException("授权证书验证失败。");
                Settings.DeviceId = parsed.DeviceId;
                Settings.Certificate = status.Certificate;
                Settings.RootSignature = status.RootSignature;
                Settings.RootPublicKey = status.RootPublicKey;
                store.Save(Settings);
                progress?.Report("设备授权完成");
                return;
            }
            if (status.Status == "expired") throw new ClientException("授权申请已过期，请重新申请。");
            progress?.Report("等待授权台批准…");
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
        throw new ClientException("授权申请已过期，请重新申请。");
    }
}
