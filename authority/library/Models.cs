using System.Security.Cryptography;

namespace ServerTransfer.Authority;

public sealed record PendingEnrollment(
    string EnrollmentId,
    string ComparisonCode,
    string DeviceId,
    string DeviceName,
    string IdentityPublicKey,
    DateTimeOffset ExpiresAt)
{
    public string ComparisonCodeDisplay => ComparisonCode.Length == 6 ? $"{ComparisonCode[..3]} {ComparisonCode[3..]}" : ComparisonCode;
    public string ExpiresText => ExpiresAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string PublicKeyFingerprint
    {
        get
        {
            var hex = Convert.ToHexString(SHA256.HashData(Base64Url.Decode(IdentityPublicKey)));
            return string.Join(":", Enumerable.Range(0, hex.Length / 4).Select(index => hex.Substring(index * 4, 4)));
        }
    }
}

public sealed record AuthorizedDevice(
    string DeviceId,
    string Status,
    string DeviceName,
    DateTimeOffset IssuedAt)
{
    public string IssuedText => IssuedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
}

public sealed record SignedDeviceCertificate(byte[] Certificate, byte[] RootSignature, ulong Serial, DateTimeOffset IssuedAt);

public sealed record SshResult(string StandardOutput, string StandardError, int ExitCode);

public sealed record ClientConnectionInfo(string ServerUrl, string ServerSpkiSha256);

public sealed class AuthorityException(string message, string englishMessage, Exception? innerException = null) : Exception(message, innerException)
{
    public string EnglishMessage { get; } = englishMessage;
}
