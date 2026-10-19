using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace WifiDirectTransfer.Windows;

public interface IDirectTransferHandler
{
    Task<PairWelcome> PairAsync(PairHello hello, IPAddress remoteAddress, CancellationToken cancellationToken);
    Task<PairConfirmationResult> ConfirmPairAsync(PairConfirmation confirmation);
    Task<bool> PingAsync(PairControl control);
    Task DisconnectAsync(PairControl control);
    Task<bool> OfferAsync(TransferOffer offer, CancellationToken cancellationToken);
    Task<bool> ChunkAsync(string transferId, int index, ReadOnlyMemory<byte> data, CancellationToken cancellationToken);
    Task<bool> FileCompleteAsync(FileComplete complete, CancellationToken cancellationToken);
    Task<TransferResult?> CompleteAsync(TransferComplete complete, CancellationToken cancellationToken);
    Task<bool> TextAsync(TextMessage message, CancellationToken cancellationToken);
    Task AbortTransferAsync(string transferId);
}

public sealed class TransferServer : IAsyncDisposable
{
    public const ushort Port = 45873;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<TcpClient, byte> _clients = new();
    private TcpListener? _listener;
    private Task? _acceptTask;

    public Task StartAsync(IDirectTransferHandler handler)
    {
        var listener = new TcpListener(IPAddress.Any, Port);
        listener.Start();
        _listener = listener;
        _acceptTask = AcceptLoopAsync(listener, handler, _lifetime.Token);
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(TcpListener listener, IDirectTransferHandler handler, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken);
                DirectProtocol.Configure(client);
                _clients.TryAdd(client, 0);
                _ = HandleClientAsync(client, handler, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (SocketException) when (cancellationToken.IsCancellationRequested) { break; }
        }
    }

    private async Task HandleClientAsync(TcpClient client, IDirectTransferHandler handler, CancellationToken cancellationToken)
    {
        string? activeTransfer = null;
        var transferFinished = false;
        try
        {
            var remoteAddress = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
            await using var stream = client.GetStream();
            var first = await DirectProtocol.ReadFrameAsync(stream, cancellationToken);
            if (first.Type == DirectFrameType.PairHello)
            {
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.PairWelcome, await handler.PairAsync(DirectProtocol.Deserialize<PairHello>(first.Payload), remoteAddress, cancellationToken), cancellationToken);
                return;
            }
            if (first.Type == DirectFrameType.PairConfirm)
            {
                var result = await handler.ConfirmPairAsync(DirectProtocol.Deserialize<PairConfirmation>(first.Payload));
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Reply, new ProtocolReply(result.Accepted, null, result.LocalConfirmed), cancellationToken);
                return;
            }
            if (first.Type == DirectFrameType.Ping)
            {
                var accepted = await handler.PingAsync(DirectProtocol.Deserialize<PairControl>(first.Payload));
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Reply, new ProtocolReply(accepted), cancellationToken);
                return;
            }
            if (first.Type == DirectFrameType.Disconnect)
            {
                await handler.DisconnectAsync(DirectProtocol.Deserialize<PairControl>(first.Payload));
                return;
            }
            if (first.Type == DirectFrameType.Text)
            {
                var accepted = await handler.TextAsync(DirectProtocol.Deserialize<TextMessage>(first.Payload), cancellationToken);
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Reply, new ProtocolReply(accepted, accepted ? null : "INVALID"), cancellationToken);
                return;
            }
            if (first.Type != DirectFrameType.TransferOffer) return;
            var offer = DirectProtocol.Deserialize<TransferOffer>(first.Payload);
            if (!await handler.OfferAsync(offer, cancellationToken))
            {
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Reply, new ProtocolReply(false, "BUSY"), cancellationToken);
                return;
            }
            activeTransfer = offer.TransferId;
            await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Reply, new ProtocolReply(true), cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await DirectProtocol.ReadFrameAsync(stream, cancellationToken);
                if (frame.Type == DirectFrameType.Chunk)
                {
                    if (frame.Payload.Length < 4) return;
                    var index = BinaryPrimitives.ReadInt32BigEndian(frame.Payload);
                    if (!await handler.ChunkAsync(offer.TransferId, index, frame.Payload.AsMemory(4), cancellationToken)) return;
                    continue;
                }
                if (frame.Type == DirectFrameType.FileComplete)
                {
                    if (!await handler.FileCompleteAsync(DirectProtocol.Deserialize<FileComplete>(frame.Payload), cancellationToken)) return;
                    continue;
                }
                if (frame.Type != DirectFrameType.TransferComplete) return;
                var result = await handler.CompleteAsync(DirectProtocol.Deserialize<TransferComplete>(frame.Payload), cancellationToken);
                transferFinished = true;
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Reply, new ProtocolReply(result is not null, result is null ? "INTEGRITY" : null), cancellationToken);
                return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (JsonException) { }
        finally
        {
            if (activeTransfer is not null && !transferFinished) await handler.AbortTransferAsync(activeTransfer);
            _clients.TryRemove(client, out _);
            client.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        _listener?.Stop();
        foreach (var client in _clients.Keys) client.Dispose();
        if (_acceptTask is not null) { try { await _acceptTask; } catch (OperationCanceledException) { } }
        _lifetime.Dispose();
    }
}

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

internal static class DirectProtocol
{
    private const int MaximumFrameLength = 16 * 1024 * 1024;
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

    public static Task WriteJsonAsync<T>(Stream stream, DirectFrameType type, T value, CancellationToken cancellationToken) => WriteFrameAsync(stream, type, JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions), cancellationToken);

    public static async Task WriteChunkAsync(Stream stream, int index, byte[] data, CancellationToken cancellationToken)
    {
        var header = new byte[9];
        header[0] = (byte)DirectFrameType.Chunk;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), data.Length + 4);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(5), index);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(data, cancellationToken);
    }

    public static async Task WriteFrameAsync(Stream stream, DirectFrameType type, byte[] payload, CancellationToken cancellationToken)
    {
        if (payload.Length > MaximumFrameLength) throw new DirectTransferException("Wi-Fi Direct 数据帧过大。");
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
        if (length < 0 || length > MaximumFrameLength) throw new DirectTransferException("Wi-Fi Direct 数据帧无效。");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return new((DirectFrameType)header[0], payload);
    }

    public static T Deserialize<T>(byte[] payload) => JsonSerializer.Deserialize<T>(payload, JsonOptions) ?? throw new DirectTransferException("Wi-Fi Direct 控制消息无效。");
}
