using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace ServerTransfer.Authority;

public sealed class CngAuthority
{
    private static readonly CngProvider Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
    private static readonly byte[] CertificateDomain = Encoding.UTF8.GetBytes("file-transfer/certificate/v1\0");

    public bool Exists(string? keyName) => !string.IsNullOrWhiteSpace(keyName) && CngKey.Exists(keyName, Provider, CngKeyOpenOptions.UserKey);

    public string CreateStagedKey()
    {
        var name = $"ServerTransferAuthority-{Guid.NewGuid():N}";
        var parameters = new CngKeyCreationParameters
        {
            Provider = Provider,
            KeyCreationOptions = CngKeyCreationOptions.None,
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.Signing
        };
        using var key = CngKey.Create(CngAlgorithm.ECDsaP256, name, parameters);
        return name;
    }

    public byte[] ExportPublicKey(string keyName)
    {
        using var key = Open(keyName);
        using var ecdsa = new ECDsaCng(key);
        return ecdsa.ExportSubjectPublicKeyInfo();
    }

    public SignedDeviceCertificate SignDevice(string keyName, PendingEnrollment enrollment)
    {
        var publicKey = Base64Url.Decode(enrollment.IdentityPublicKey);
        ValidateP256(publicKey);
        var expectedDeviceId = Convert.ToHexString(SHA256.HashData(publicKey).AsSpan(0, 16)).ToLowerInvariant();
        if (!string.Equals(expectedDeviceId, enrollment.DeviceId, StringComparison.Ordinal))
            throw new AuthorityException("待授权设备的身份信息不一致。", "The requesting device's identity details do not match.");

        var issuedAt = DateTimeOffset.UtcNow;
        var serialBytes = RandomNumberGenerator.GetBytes(8);
        serialBytes[0] &= 0x7f;
        var serial = BinaryPrimitives.ReadUInt64BigEndian(serialBytes);
        if (serial == 0) serial = 1;
        var certificate = EncodeCertificate(serial, Convert.FromHexString(enrollment.DeviceId), issuedAt, publicKey);

        using var key = Open(keyName);
        using var ecdsa = new ECDsaCng(key);
        var signature = ecdsa.SignData(certificate, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new(certificate, signature, serial, issuedAt);
    }

    public void Delete(string? keyName)
    {
        if (!Exists(keyName)) return;
        using var key = Open(keyName!);
        key.Delete();
    }

    private static CngKey Open(string keyName)
    {
        try { return CngKey.Open(keyName, Provider, CngKeyOpenOptions.UserKey); }
        catch (CryptographicException exception) { throw new AuthorityException("无法打开授权根密钥。", "Cannot open the root key.", exception); }
    }

    private static byte[] EncodeCertificate(ulong serial, byte[] deviceId, DateTimeOffset issuedAt, byte[] publicKey)
    {
        var result = new byte[CertificateDomain.Length + 2 + 8 + 16 + 8 + 4 + publicKey.Length];
        var offset = 0;
        CertificateDomain.CopyTo(result, offset); offset += CertificateDomain.Length;
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(offset, 2), 1); offset += 2;
        BinaryPrimitives.WriteUInt64BigEndian(result.AsSpan(offset, 8), serial); offset += 8;
        deviceId.CopyTo(result, offset); offset += 16;
        BinaryPrimitives.WriteInt64BigEndian(result.AsSpan(offset, 8), issuedAt.ToUnixTimeSeconds()); offset += 8;
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(offset, 4), checked((uint)publicKey.Length)); offset += 4;
        publicKey.CopyTo(result, offset);
        return result;
    }

    private static void ValidateP256(byte[] publicKey)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(publicKey, out var read);
            if (read != publicKey.Length || ecdsa.KeySize != 256) throw new CryptographicException();
        }
        catch (CryptographicException exception) { throw new AuthorityException("待授权设备公钥无效。", "The requesting device's public key is invalid.", exception); }
    }
}
