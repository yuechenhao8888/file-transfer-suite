using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace ServerTransfer.Server;

public sealed record ParsedCertificate(ushort Version, ulong Serial, string DeviceId, DateTimeOffset IssuedAt, byte[] PublicKey);

public static class SecurityCodec
{
    private static readonly byte[] EnrollmentDomain = Encoding.UTF8.GetBytes("file-transfer/enrollment/v1\0");
    private static readonly byte[] CertificateDomain = Encoding.UTF8.GetBytes("file-transfer/certificate/v1\0");
    private static readonly byte[] SessionDomain = Encoding.UTF8.GetBytes("file-transfer/session/v1\0");

    public static string DeviceId(byte[] publicKey)
    {
        ValidateP256PublicKey(publicKey);
        return Convert.ToHexString(SHA256.HashData(publicKey).AsSpan(0, 16)).ToLowerInvariant();
    }

    public static byte[] EnrollmentMessage(string deviceName, byte[] publicKey, byte[] nonce)
    {
        ValidateDeviceName(deviceName);
        if (nonce.Length != 32)
            throw ProtocolException.BadRequest("INVALID_NONCE");
        ValidateP256PublicKey(publicKey);
        return Join(EnrollmentDomain, Field(Encoding.UTF8.GetBytes(deviceName.Trim())), Field(publicKey), Field(nonce));
    }

    public static string ValidateDeviceName(string deviceName)
    {
        var normalized = deviceName.Trim();
        if (normalized.Length is < 1 or > 100 || normalized.Any(char.IsControl))
            throw ProtocolException.BadRequest("INVALID_DEVICE_NAME");
        return normalized;
    }

    public static byte[] SessionMessage(string deviceId, byte[] sessionId, byte[] challenge, DateTimeOffset serverTime)
    {
        var id = Convert.FromHexString(deviceId);
        if (id.Length != 16 || sessionId.Length != 16 || challenge.Length != 32)
            throw ProtocolException.BadRequest("INVALID_SESSION_PROOF");
        Span<byte> version = stackalloc byte[2];
        Span<byte> timestamp = stackalloc byte[8];
        BinaryPrimitives.WriteUInt16BigEndian(version, 1);
        BinaryPrimitives.WriteInt64BigEndian(timestamp, serverTime.ToUnixTimeSeconds());
        return Join(SessionDomain, version.ToArray(), id, sessionId, challenge, timestamp.ToArray());
    }

    public static ParsedCertificate ParseCertificate(byte[] certificate)
    {
        var offset = 0;
        Require(certificate, ref offset, CertificateDomain);
        var version = ReadUInt16(certificate, ref offset);
        var serial = ReadUInt64(certificate, ref offset);
        var deviceIdBytes = ReadFixed(certificate, ref offset, 16);
        var issuedAt = ReadInt64(certificate, ref offset);
        var publicKey = ReadField(certificate, ref offset, 512);
        if (offset != certificate.Length || version != 1)
            throw ProtocolException.BadRequest("INVALID_CERTIFICATE");
        ValidateP256PublicKey(publicKey);
        var deviceId = Convert.ToHexString(deviceIdBytes).ToLowerInvariant();
        if (!CryptographicOperations.FixedTimeEquals(deviceIdBytes, SHA256.HashData(publicKey).AsSpan(0, 16)))
            throw ProtocolException.BadRequest("INVALID_CERTIFICATE");
        return new ParsedCertificate(version, serial, deviceId, DateTimeOffset.FromUnixTimeSeconds(issuedAt), publicKey);
    }

    public static bool Verify(byte[] publicKey, byte[] message, byte[] signature)
    {
        if (signature.Length != 64) return false;
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(publicKey, out var read);
            return read == publicKey.Length && ecdsa.VerifyData(message, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException) { return false; }
    }

    public static void ValidateP256PublicKey(byte[] publicKey)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(publicKey, out var read);
            if (read != publicKey.Length || ecdsa.KeySize != 256)
                throw new CryptographicException();
        }
        catch (CryptographicException) { throw ProtocolException.BadRequest("INVALID_PUBLIC_KEY"); }
    }

    public static byte[] RandomBytes(int length) => RandomNumberGenerator.GetBytes(length);
    public static byte[] TokenHash(string token) => SHA256.HashData(Base64Url.Decode(token));

    private static byte[] Field(byte[] value)
    {
        var result = new byte[4 + value.Length];
        BinaryPrimitives.WriteUInt32BigEndian(result, checked((uint)value.Length));
        value.CopyTo(result, 4);
        return result;
    }

    private static byte[] Join(params byte[][] values)
    {
        var length = values.Sum(value => value.Length);
        var result = new byte[length];
        var offset = 0;
        foreach (var value in values) { value.CopyTo(result, offset); offset += value.Length; }
        return result;
    }

    private static void Require(byte[] source, ref int offset, byte[] expected)
    {
        var actual = ReadFixed(source, ref offset, expected.Length);
        if (!actual.AsSpan().SequenceEqual(expected)) throw ProtocolException.BadRequest("INVALID_CERTIFICATE");
    }

    private static ushort ReadUInt16(byte[] source, ref int offset) => BinaryPrimitives.ReadUInt16BigEndian(ReadFixed(source, ref offset, 2));
    private static ulong ReadUInt64(byte[] source, ref int offset) => BinaryPrimitives.ReadUInt64BigEndian(ReadFixed(source, ref offset, 8));
    private static long ReadInt64(byte[] source, ref int offset) => BinaryPrimitives.ReadInt64BigEndian(ReadFixed(source, ref offset, 8));

    private static byte[] ReadField(byte[] source, ref int offset, int maximum)
    {
        var length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(ReadFixed(source, ref offset, 4)));
        if (length < 1 || length > maximum) throw ProtocolException.BadRequest("INVALID_CERTIFICATE");
        return ReadFixed(source, ref offset, length);
    }

    private static byte[] ReadFixed(byte[] source, ref int offset, int length)
    {
        if (length < 0 || offset < 0 || source.Length - offset < length)
            throw ProtocolException.BadRequest("INVALID_CERTIFICATE");
        var result = source.AsSpan(offset, length).ToArray();
        offset += length;
        return result;
    }
}
