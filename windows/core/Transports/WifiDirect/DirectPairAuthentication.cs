using System.Security.Cryptography;
using System.Text;

namespace FT.Windows.Core.Transports.WifiDirect;

internal sealed record DirectWifiProfile(string ProfileName, string Ssid, string Password);

internal static class DirectPairAuthentication
{
    public const string SharedSecret = "B7C4F8A19D53E6027B91C6F04E8A352DD9174C2A6F03B8E159D47C62A05E93F1";

    public static string DeviceToken(string deviceId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(deviceId)).AsSpan(0, 6)).ToLowerInvariant();

    public static DirectWifiProfile DiscoveryProfile(string hostToken)
    {
        var password = Convert.ToHexString(Auth(SharedSecret, "discovery-network"))[..63];
        return new($"WifiDirectFileTransfer-{hostToken}", $"DIRECT-FT-{hostToken}", password);
    }

    public static string DiscoveryLinkId(string joinerToken, string hostToken, string hostSession) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"discovery-link|{joinerToken}|{hostToken}|{hostSession}")).AsSpan(0, 16)).ToLowerInvariant();

    public static string ConfirmationCode(string linkId, string firstDeviceId, string secondDeviceId)
    {
        var devices = new[] { firstDeviceId, secondDeviceId }.Order(StringComparer.Ordinal).ToArray();
        var number = BitConverter.ToUInt32(Auth(SharedSecret, "confirm", linkId, devices[0], devices[1]), 0) % 1_000_000;
        return number.ToString("D6");
    }

    public static string PairId(string pairingCode, string firstDeviceId, string secondDeviceId)
    {
        var devices = new[] { firstDeviceId, secondDeviceId }.Order(StringComparer.Ordinal).ToArray();
        return Convert.ToHexString(Auth(pairingCode, "pair", devices[0], devices[1]).AsSpan(0, 16)).ToLowerInvariant();
    }

    public static string Tag(string pairingCode, params string[] values) =>
        Convert.ToHexString(Auth(pairingCode, values).AsSpan(0, 16)).ToLowerInvariant();

    public static bool Verify(string pairingCode, string tag, params string[] values)
    {
        try { return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(tag), Auth(pairingCode, values).AsSpan(0, 16)); }
        catch (FormatException) { return false; }
    }

    public static byte[] Auth(string pairingCode, params string[] values)
    {
        using var hmac = new HMACSHA256(SHA256.HashData(Encoding.UTF8.GetBytes(pairingCode.Trim().ToUpperInvariant())));
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(string.Join('\0', values)));
    }
}
