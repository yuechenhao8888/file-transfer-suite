using System.Security.Cryptography;

namespace ServerTransfer.Windows;

public sealed class IdentityKey
{
    private static readonly CngProvider Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;

    public string Ensure(ClientSettings settings)
    {
        if (IsAvailable(settings.IdentityKeyName)) return settings.IdentityKeyName!;
        var name = $"ServerTransferDevice-{Guid.NewGuid():N}";
        var parameters = new CngKeyCreationParameters
        {
            Provider = Provider,
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.Signing
        };
        using var key = CngKey.Create(CngAlgorithm.ECDsaP256, name, parameters);
        settings.IdentityKeyName = name;
        return name;
    }

    public byte[] ExportPublicKey(string name)
    {
        using var key = Open(name);
        using var ecdsa = new ECDsaCng(key);
        return ecdsa.ExportSubjectPublicKeyInfo();
    }

    public byte[] Sign(string name, ReadOnlySpan<byte> data)
    {
        using var key = Open(name);
        using var ecdsa = new ECDsaCng(key);
        return ecdsa.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    public bool IsAvailable(string? name) => !string.IsNullOrWhiteSpace(name) && CngKey.Exists(name, Provider, CngKeyOpenOptions.UserKey);
    private static CngKey Open(string name)
    {
        try { return CngKey.Open(name, Provider, CngKeyOpenOptions.UserKey); }
        catch (CryptographicException exception) { throw new ClientException("无法打开本机设备身份密钥。", exception); }
    }
}
