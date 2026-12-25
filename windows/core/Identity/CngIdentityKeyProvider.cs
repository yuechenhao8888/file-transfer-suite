using System.Security.Cryptography;

namespace FT.Windows.Core.Identity;

// Manages a single non-exportable ECDSA P-256 device identity key in Windows CNG.
public sealed class CngIdentityKeyProvider : IIdentityKeyProvider
{
    private static readonly CngProvider Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;

    public string EnsureKey(string? existingKeyName)
    {
        if (IsAvailable(existingKeyName)) return existingKeyName!;
        var name = $"FTDeviceIdentity-{Guid.NewGuid():N}";
        var parameters = new CngKeyCreationParameters
        {
            Provider = Provider,
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.Signing
        };
        using var key = CngKey.Create(CngAlgorithm.ECDsaP256, name, parameters);
        return name;
    }

    public bool IsAvailable(string? keyName) =>
        !string.IsNullOrWhiteSpace(keyName) && CngKey.Exists(keyName, Provider, CngKeyOpenOptions.UserKey);

    public byte[] ExportPublicKey(string keyName)
    {
        using var key = Open(keyName);
        using var ecdsa = new ECDsaCng(key);
        return ecdsa.ExportSubjectPublicKeyInfo();
    }

    public byte[] Sign(string keyName, ReadOnlySpan<byte> data)
    {
        using var key = Open(keyName);
        using var ecdsa = new ECDsaCng(key);
        return ecdsa.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    public void DeleteKey(string keyName)
    {
        if (!IsAvailable(keyName)) return;
        using var key = CngKey.Open(keyName, Provider, CngKeyOpenOptions.UserKey);
        key.Delete();
    }

    private static CngKey Open(string keyName)
    {
        try { return CngKey.Open(keyName, Provider, CngKeyOpenOptions.UserKey); }
        catch (CryptographicException exception)
        {
            throw new CryptographicException("无法打开本机设备身份密钥。", exception);
        }
    }
}
