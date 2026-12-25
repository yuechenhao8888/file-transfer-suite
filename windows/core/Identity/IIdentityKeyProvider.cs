namespace FT.Windows.Core.Identity;

public interface IIdentityKeyProvider
{
    string EnsureKey(string? existingKeyName);
    bool IsAvailable(string? keyName);
    byte[] ExportPublicKey(string keyName);
    byte[] Sign(string keyName, ReadOnlySpan<byte> data);
    void DeleteKey(string keyName);
}
