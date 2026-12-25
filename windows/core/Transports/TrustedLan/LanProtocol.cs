using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FT.Windows.Core.Storage;

namespace FT.Windows.Core.Transports.TrustedLan;

internal enum LanFrameType : byte
{
    Disconnect = 3,
    TransferOffer = 4,
    Reply = 5,
    Chunk = 6,
    FileComplete = 7,
    TransferComplete = 8,
    Text = 9,
    AuthHello = 10,
    AuthChallenge = 11,
    AuthConfirm = 12,
    AuthAccepted = 13,
    PairTrustConfirm = 14
}

internal readonly record struct LanFrame(LanFrameType Type, byte[] Payload);

internal sealed record LanDiscoveryPeer(string Host, ushort Port, string DiscoveryId, string DeviceId, string DeviceName);

internal sealed record AuthHello(
    int Version,
    string Platform,
    string DeviceId,
    string DeviceName,
    string DiscoveryId,
    ushort Port,
    string PublicKey,
    string Nonce);

internal sealed record AuthChallenge(
    bool Accepted,
    string? PairId,
    string? Platform,
    string? DeviceId,
    string? DeviceName,
    string? DiscoveryId,
    ushort Port,
    string? PublicKey,
    string? Nonce,
    string? Signature,
    string? Reason = null);

internal sealed record AuthConfirm(string PairId, string Signature);
internal sealed record AuthAccepted(bool Accepted, string? Reason = null);
internal sealed record PairTrustConfirm(string PairId, string SessionToken, bool Accepted);

internal sealed record LanTransferOffer(string PairId, string SessionToken, string TransferId, TransferManifest Manifest);
internal sealed record LanTransferComplete(string PairId, string SessionToken, string TransferId);
internal sealed record LanFileComplete(string TransferId, string Path, uint Crc32);
internal sealed record LanPairControl(string PairId, string SessionToken, string DeviceId);
internal sealed record LanTextMessage(string PairId, string SessionToken, string Text, uint Crc32);
internal sealed record LanProtocolReply(bool Accepted, string? Error = null);

// Wire framing for Trusted LAN v2 with a strict 9 MiB frame cap.
internal static class LanProtocol
{
    public const int MaxFrameLength = 9 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<TcpClient> ConnectAsync(string host, ushort port, CancellationToken cancellationToken)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        Configure(client);
        try
        {
            await client.ConnectAsync(host, port, cancellationToken);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public static void Configure(TcpClient client)
    {
        client.NoDelay = true;
        client.SendBufferSize = 4 * 1024 * 1024;
        client.ReceiveBufferSize = 4 * 1024 * 1024;
    }

    public static Task WriteJsonAsync<T>(Stream stream, LanFrameType type, T value, CancellationToken cancellationToken) =>
        WriteFrameAsync(stream, type, JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions), cancellationToken);

    public static async Task WriteChunkAsync(Stream stream, int index, byte[] data, CancellationToken cancellationToken)
    {
        if (data.Length + 4 > MaxFrameLength) throw new TransportException("局域网数据块超出单帧上限。");
        var header = new byte[9];
        header[0] = (byte)LanFrameType.Chunk;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), data.Length + 4);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(5), index);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(data, cancellationToken);
    }

    public static async Task WriteFrameAsync(Stream stream, LanFrameType type, byte[] payload, CancellationToken cancellationToken)
    {
        if (payload.Length > MaxFrameLength) throw new TransportException("局域网数据帧过大。");
        var header = new byte[5];
        header[0] = (byte)type;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
    }

    public static async Task<LanFrame> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
        if (length < 0 || length > MaxFrameLength) throw new TransportException("局域网数据帧无效或超出 9 MiB 上限。");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return new LanFrame((LanFrameType)header[0], payload);
    }

    public static T Deserialize<T>(byte[] payload) =>
        JsonSerializer.Deserialize<T>(payload, JsonOptions) ?? throw new TransportException("局域网控制消息无效。");

    public static string NormalizeIp(IPAddress address) =>
        (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
}
