using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FT.Windows.Core.Storage;

namespace FT.Windows.Core.Transports.WifiDirect;

internal enum DirectFrameType : byte
{
    PairHello = 1,
    PairWelcome = 2,
    Ping = 3,
    Disconnect = 4,
    TransferOffer = 5,
    Reply = 6,
    Chunk = 7,
    FileComplete = 8,
    TransferComplete = 9,
    Text = 10,
    PairConfirm = 11
}

internal readonly record struct DirectFrame(DirectFrameType Type, byte[] Payload);
internal sealed record DirectPairHello(int Version, string DeviceId, string DeviceName, string DeviceToken, string ExpectedPeerToken, string LinkId, string AuthenticationTag);
internal sealed record DirectPairWelcome(bool Accepted, string? Error, string? DeviceId, string? DeviceName, string? DeviceToken, string? LinkId, string? AuthenticationTag);
internal sealed record DirectPairConfirmation(string DeviceId, string LinkId, string AuthenticationTag);
internal sealed record DirectTransferOffer(string PairId, string LinkId, string TransferId, TransferManifest Manifest, string AuthenticationTag);
internal sealed record DirectTransferComplete(string PairId, string LinkId, string TransferId, string AuthenticationTag);
internal sealed record DirectFileComplete(string TransferId, string Path, uint Crc32);
internal sealed record DirectPairControl(string PairId, string LinkId, string DeviceId, string AuthenticationTag);
internal sealed record DirectTextMessage(string PairId, string LinkId, string Text, uint Crc32, string AuthenticationTag);
internal sealed record DirectProtocolReply(bool Accepted, string? Error = null, bool Confirmed = false);

internal static class DirectProtocol
{
    public const ushort Port = 45873;
    public const int MaxFrameLength = 13 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<TcpClient> ConnectAsync(IPAddress address, ushort port, CancellationToken cancellationToken)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        Configure(client);
        try { await client.ConnectAsync(address, port, cancellationToken); return client; }
        catch { client.Dispose(); throw; }
    }

    public static void Configure(TcpClient client)
    {
        client.NoDelay = true;
        client.SendBufferSize = 4 * 1024 * 1024;
        client.ReceiveBufferSize = 4 * 1024 * 1024;
    }

    public static Task WriteJsonAsync<T>(Stream stream, DirectFrameType type, T value, CancellationToken cancellationToken) =>
        WriteFrameAsync(stream, type, JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions), cancellationToken);

    public static async Task WriteChunkAsync(Stream stream, int index, byte[] data, CancellationToken cancellationToken)
    {
        if (data.Length + 4 > MaxFrameLength) throw new TransportException(NoticeCode.DirectChunk);
        var header = new byte[9];
        header[0] = (byte)DirectFrameType.Chunk;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), data.Length + 4);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(5), index);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(data, cancellationToken);
    }

    public static async Task WriteFrameAsync(Stream stream, DirectFrameType type, byte[] payload, CancellationToken cancellationToken)
    {
        if (payload.Length > MaxFrameLength) throw new TransportException(NoticeCode.DirectLarge);
        var header = new byte[5];
        header[0] = (byte)type;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
    }

    public static async Task<DirectFrame> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
        if (length < 0 || length > MaxFrameLength) throw new TransportException(NoticeCode.DirectFrame);
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return new((DirectFrameType)header[0], payload);
    }

    public static T Deserialize<T>(byte[] payload) =>
        JsonSerializer.Deserialize<T>(payload, JsonOptions) ?? throw new TransportException(NoticeCode.DirectMessage);
}
