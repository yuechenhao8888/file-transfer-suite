using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ServerTransfer.Windows;

public static class CryptoCodec
{
    private static readonly byte[] EnrollmentDomain = Encoding.UTF8.GetBytes("file-transfer/enrollment/v1\0");
    private static readonly byte[] SessionDomain = Encoding.UTF8.GetBytes("file-transfer/session/v1\0");
    private static readonly byte[] CertificateDomain = Encoding.UTF8.GetBytes("file-transfer/certificate/v1\0");
    private static readonly byte[] HandshakeDomain = Encoding.UTF8.GetBytes("file-transfer/ephemeral/v1\0");
    private static readonly byte[] MasterDomain = Encoding.UTF8.GetBytes("file-transfer/master/v1\0");

    public static byte[] EnrollmentMessage(string deviceName, byte[] publicKey, byte[] nonce) => Join(EnrollmentDomain, Field(Encoding.UTF8.GetBytes(deviceName.Trim())), Field(publicKey), Field(nonce));

    public static byte[] SessionMessage(string deviceId, byte[] sessionId, byte[] challenge, DateTimeOffset serverTime)
    {
        var version = new byte[2]; BinaryPrimitives.WriteUInt16BigEndian(version, 1);
        var time = new byte[8]; BinaryPrimitives.WriteInt64BigEndian(time, serverTime.ToUnixTimeSeconds());
        return Join(SessionDomain, version, Convert.FromHexString(deviceId), sessionId, challenge, time);
    }

    public static string DeviceId(byte[] publicKey) => Convert.ToHexString(SHA256.HashData(publicKey).AsSpan(0, 16)).ToLowerInvariant();

    public static ParsedDeviceCertificate ParseCertificate(byte[] certificate)
    {
        var offset = 0;
        Require(certificate, ref offset, CertificateDomain);
        var version = ReadU16(certificate, ref offset);
        if (version != 1) throw new ClientException("设备证书版本不受支持。");
        var serial = ReadU64(certificate, ref offset);
        var deviceId = Convert.ToHexString(Read(certificate, ref offset, 16)).ToLowerInvariant();
        var issued = ReadI64(certificate, ref offset);
        var publicKey = ReadField(certificate, ref offset);
        if (offset != certificate.Length || DeviceId(publicKey) != deviceId) throw new ClientException("设备证书无效。");
        ValidateP256(publicKey);
        return new(version, serial, deviceId, DateTimeOffset.FromUnixTimeSeconds(issued), publicKey);
    }

    public static void ValidateCertificate(string expectedDeviceId, byte[] certificate, byte[] rootSignature, byte[] rootPublicKey)
    {
        var parsed = ParseCertificate(certificate);
        if (parsed.DeviceId != expectedDeviceId || !Verify(rootPublicKey, certificate, rootSignature)) throw new ClientException("对端设备证书验证失败。");
    }

    public static EndpointHandshake CreateHandshake(string role, string deviceId, string senderId, string receiverId, string transferId, byte[] ephemeralPublicKey, byte[] sessionNonce, byte[] noncePrefix, string certificate, string rootSignature, IdentityKey identity, string identityKeyName)
    {
        var message = HandshakeMessage(role, ephemeralPublicKey, senderId, receiverId, transferId, sessionNonce, noncePrefix);
        return new(1, role, deviceId, Base64Url.Encode(ephemeralPublicKey), Base64Url.Encode(sessionNonce), Base64Url.Encode(noncePrefix), certificate, rootSignature, Base64Url.Encode(identity.Sign(identityKeyName, message)));
    }

    public static void ValidateHandshake(EndpointHandshake value, string role, string expectedDeviceId, string senderId, string receiverId, string transferId, byte[] rootPublicKey)
    {
        if (value.Version != 1 || value.Role != role || value.DeviceId != expectedDeviceId) throw new ClientException("传输握手无效。");
        var certificate = Base64Url.Decode(value.Certificate);
        var rootSignature = Base64Url.Decode(value.RootSignature);
        ValidateCertificate(expectedDeviceId, certificate, rootSignature, rootPublicKey);
        var parsed = ParseCertificate(certificate);
        var ephemeral = Base64Url.Decode(value.EphemeralPublicKey);
        ValidateP256(ephemeral);
        var message = HandshakeMessage(role, ephemeral, senderId, receiverId, transferId, Base64Url.Decode(value.SessionNonce), Base64Url.Decode(value.NoncePrefix));
        if (!Verify(parsed.PublicKey, message, Base64Url.Decode(value.Signature))) throw new ClientException("传输握手签名无效。");
    }

    public static TransferKeys DeriveTransferKeys(ECDiffieHellman local, EndpointHandshake peer, string transferId, string senderId, string receiverId)
    {
        using var remote = ECDiffieHellman.Create();
        remote.ImportSubjectPublicKeyInfo(Base64Url.Decode(peer.EphemeralPublicKey), out var read);
        if (read != Base64Url.Decode(peer.EphemeralPublicKey).Length || remote.KeySize != 256) throw new ClientException("对端临时密钥无效。");
        var secret = local.DeriveRawSecretAgreement(remote.PublicKey);
        var salt = SHA256.HashData(Join(MasterDomain, Convert.FromHexString(transferId), Convert.FromHexString(senderId), Convert.FromHexString(receiverId), Base64Url.Decode(peer.SessionNonce)));
        var master = Hkdf(secret, salt, Encoding.UTF8.GetBytes("master"), 32);
        CryptographicOperations.ZeroMemory(secret);
        var keys = new TransferKeys(Hkdf(master, [], Encoding.UTF8.GetBytes("manifest"), 32), Hkdf(master, [], Encoding.UTF8.GetBytes("content"), 32), Hkdf(master, [], Encoding.UTF8.GetBytes("commit"), 32));
        CryptographicOperations.ZeroMemory(master);
        return keys;
    }

    public static byte[] EncryptBlob(byte[] key, byte[] plaintext, byte[] aad)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var output = new byte[12 + plaintext.Length + 16];
        nonce.CopyTo(output, 0);
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plaintext, output.AsSpan(12, plaintext.Length), output.AsSpan(12 + plaintext.Length, 16), aad);
        return output;
    }

    public static byte[] DecryptBlob(byte[] key, byte[] ciphertext, byte[] aad)
    {
        if (ciphertext.Length < 28) throw new ClientException("加密数据无效。");
        var plaintext = new byte[ciphertext.Length - 28];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(ciphertext.AsSpan(0, 12), ciphertext.AsSpan(12, plaintext.Length), ciphertext.AsSpan(12 + plaintext.Length, 16), plaintext, aad);
            return plaintext;
        }
        catch (CryptographicException exception) { throw new ClientException("文件完整性验证失败。", exception); }
    }

    public static byte[] EncryptChunk(byte[] key, byte[] noncePrefix, string transferId, string senderId, string receiverId, int index, byte[] plaintext, int totalChunks)
    {
        var nonce = ChunkNonce(noncePrefix, index);
        var output = new byte[plaintext.Length + 16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length, 16), ChunkAad(transferId, senderId, receiverId, index, plaintext.Length, totalChunks));
        return output;
    }

    public static byte[] DecryptChunk(byte[] key, byte[] noncePrefix, string transferId, string senderId, string receiverId, int index, byte[] ciphertext, int plaintextLength, int totalChunks)
    {
        if (ciphertext.Length != plaintextLength + 16) throw new ClientException("文件分块长度无效。");
        var plaintext = new byte[plaintextLength];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(ChunkNonce(noncePrefix, index), ciphertext.AsSpan(0, plaintextLength), ciphertext.AsSpan(plaintextLength, 16), plaintext, ChunkAad(transferId, senderId, receiverId, index, plaintextLength, totalChunks));
            return plaintext;
        }
        catch (CryptographicException exception) { throw new ClientException("文件完整性验证失败。", exception); }
    }

    public static byte[] BlobAad(string label, string transferId) => Join(Encoding.UTF8.GetBytes($"file-transfer/{label}/v1\0"), Convert.FromHexString(transferId));
    public static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
    public static T Deserialize<T>(byte[] value) => JsonSerializer.Deserialize<T>(value, JsonOptions) ?? throw new ClientException("加密数据格式无效。");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static bool Verify(byte[] publicKey, byte[] data, byte[] signature)
    {
        try { using var ecdsa = ECDsa.Create(); ecdsa.ImportSubjectPublicKeyInfo(publicKey, out var read); return read == publicKey.Length && ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation); }
        catch (CryptographicException) { return false; }
    }

    private static byte[] HandshakeMessage(string role, byte[] ephemeral, string senderId, string receiverId, string transferId, byte[] nonce, byte[] noncePrefix)
    {
        if (nonce.Length != 32 || noncePrefix.Length != 8 || role is not ("sender" or "receiver")) throw new ClientException("传输握手无效。");
        return Join(HandshakeDomain, [(byte)(role == "sender" ? 1 : 2)], Field(ephemeral), Convert.FromHexString(senderId), Convert.FromHexString(receiverId), Convert.FromHexString(transferId), nonce, noncePrefix);
    }

    private static byte[] ChunkNonce(byte[] prefix, int index) { if (prefix.Length != 8 || index < 0) throw new ClientException("分块参数无效。"); var nonce = new byte[12]; prefix.CopyTo(nonce, 0); BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(8), (uint)index); return nonce; }
    private static byte[] ChunkAad(string transferId, string senderId, string receiverId, int index, int length, int count) { var result = new byte[2 + 16 * 3 + 12]; BinaryPrimitives.WriteUInt16BigEndian(result, 1); Convert.FromHexString(transferId).CopyTo(result, 2); Convert.FromHexString(senderId).CopyTo(result, 18); Convert.FromHexString(receiverId).CopyTo(result, 34); BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(50), (uint)index); BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(54), (uint)length); BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(58), (uint)count); return result; }
    private static byte[] Hkdf(byte[] ikm, byte[] salt, byte[] info, int length) { var actualSalt = salt.Length == 0 ? new byte[32] : salt; using var extract = new HMACSHA256(actualSalt); var prk = extract.ComputeHash(ikm); var output = new byte[length]; var previous = Array.Empty<byte>(); var offset = 0; byte counter = 1; while (offset < length) { using var expand = new HMACSHA256(prk); var input = Join(previous, info, [counter++]); previous = expand.ComputeHash(input); var take = Math.Min(previous.Length, length - offset); previous.AsSpan(0, take).CopyTo(output.AsSpan(offset)); offset += take; } CryptographicOperations.ZeroMemory(prk); return output; }
    private static byte[] Field(byte[] value) { var result = new byte[4 + value.Length]; BinaryPrimitives.WriteUInt32BigEndian(result, (uint)value.Length); value.CopyTo(result, 4); return result; }
    private static byte[] Join(params byte[][] values) { var result = new byte[values.Sum(x => x.Length)]; var offset = 0; foreach (var value in values) { value.CopyTo(result, offset); offset += value.Length; } return result; }
    private static void ValidateP256(byte[] key) { try { using var ecdsa = ECDsa.Create(); ecdsa.ImportSubjectPublicKeyInfo(key, out var read); if (read != key.Length || ecdsa.KeySize != 256) throw new CryptographicException(); } catch (CryptographicException exception) { throw new ClientException("公钥格式无效。", exception); } }
    private static byte[] Read(byte[] data, ref int offset, int count) { if (count < 0 || offset > data.Length - count) throw new ClientException("设备证书无效。"); var result = data.AsSpan(offset, count).ToArray(); offset += count; return result; }
    private static void Require(byte[] data, ref int offset, byte[] expected) { if (!Read(data, ref offset, expected.Length).AsSpan().SequenceEqual(expected)) throw new ClientException("设备证书无效。"); }
    private static ushort ReadU16(byte[] data, ref int offset) => BinaryPrimitives.ReadUInt16BigEndian(Read(data, ref offset, 2));
    private static ulong ReadU64(byte[] data, ref int offset) => BinaryPrimitives.ReadUInt64BigEndian(Read(data, ref offset, 8));
    private static long ReadI64(byte[] data, ref int offset) => BinaryPrimitives.ReadInt64BigEndian(Read(data, ref offset, 8));
    private static byte[] ReadField(byte[] data, ref int offset) { var count = BinaryPrimitives.ReadUInt32BigEndian(Read(data, ref offset, 4)); if (count > int.MaxValue) throw new ClientException("设备证书无效。"); return Read(data, ref offset, (int)count); }
}

public sealed class TransferKeys(byte[] manifest, byte[] content, byte[] commit) : IDisposable
{
    public byte[] Manifest { get; } = manifest;
    public byte[] Content { get; } = content;
    public byte[] Commit { get; } = commit;
    public void Dispose() { CryptographicOperations.ZeroMemory(Manifest); CryptographicOperations.ZeroMemory(Content); CryptographicOperations.ZeroMemory(Commit); }
}
