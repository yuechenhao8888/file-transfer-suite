using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace TrustedLanTransfer.Windows;

public interface ILocalTransferHandler
{
    Task<PairReply> ClaimAsync(PairRequest claim, IPAddress remoteAddress, CancellationToken cancellationToken);
    Task DisconnectAsync(PairControl control);
    Task<bool> OfferAsync(TransferOffer offer, CancellationToken cancellationToken);
    Task<bool> ChunkAsync(string transferId, int index, ReadOnlyMemory<byte> data, CancellationToken cancellationToken);
    Task<bool> FileCompleteAsync(FileComplete complete, CancellationToken cancellationToken);
    Task<TransferResult?> CompleteAsync(TransferComplete complete, CancellationToken cancellationToken);
    Task<bool> TextAsync(TextMessage message, CancellationToken cancellationToken);
    Task AbortTransferAsync(string transferId);
}

public sealed class TcpTransferHost : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<TcpClient, byte> _clients = new();
    private readonly ConcurrentDictionary<string, TcpClient> _transfers = new(StringComparer.Ordinal);
    private TcpListener? _listener;
    private Task? _acceptTask;
    private CancellationTokenRegistration _externalCancellation;
    public ushort Port { get; private set; }

    public Task StartAsync(ILocalTransferHandler handler, CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        Port = checked((ushort)((IPEndPoint)listener.LocalEndpoint).Port);
        _listener = listener;
        _externalCancellation = cancellationToken.Register(_lifetime.Cancel);
        _acceptTask = AcceptLoopAsync(listener, handler, _lifetime.Token);
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(TcpListener listener, ILocalTransferHandler handler, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken);
                Configure(client);
                _clients.TryAdd(client, 0);
                _ = HandleClientAsync(client, handler, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (SocketException) when (cancellationToken.IsCancellationRequested) { break; }
        }
    }

    private async Task HandleClientAsync(TcpClient client, ILocalTransferHandler handler, CancellationToken cancellationToken)
    {
        string? activeTransfer = null;
        var transferFinished = false;
        try
        {
            var remoteAddress = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
            await using var stream = client.GetStream();
            var first = await TcpProtocol.ReadFrameAsync(stream, cancellationToken);
            if (first.Type == TcpFrameType.PairRequest)
            {
                var request = TcpProtocol.Deserialize<PairRequest>(first.Payload);
                await TcpProtocol.WriteJsonAsync(stream, TcpFrameType.PairReply, await handler.ClaimAsync(request, remoteAddress, cancellationToken), cancellationToken);
                return;
            }
            if (first.Type == TcpFrameType.Disconnect)
            {
                await handler.DisconnectAsync(TcpProtocol.Deserialize<PairControl>(first.Payload));
                return;
            }
            if (first.Type == TcpFrameType.Text)
            {
                var accepted = await handler.TextAsync(TcpProtocol.Deserialize<TextMessage>(first.Payload), cancellationToken);
                await TcpProtocol.WriteJsonAsync(stream, TcpFrameType.Reply, new ProtocolReply(accepted, accepted ? null : "INVALID"), cancellationToken);
                return;
            }
            if (first.Type != TcpFrameType.TransferOffer) return;
            var offer = TcpProtocol.Deserialize<TransferOffer>(first.Payload);
            if (!await handler.OfferAsync(offer, cancellationToken))
            {
                await TcpProtocol.WriteJsonAsync(stream, TcpFrameType.Reply, new ProtocolReply(false, "BUSY"), cancellationToken);
                return;
            }
            activeTransfer = offer.TransferId;
            if (!_transfers.TryAdd(activeTransfer, client)) return;
            await TcpProtocol.WriteJsonAsync(stream, TcpFrameType.Reply, new ProtocolReply(true), cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await TcpProtocol.ReadFrameAsync(stream, cancellationToken);
                if (frame.Type == TcpFrameType.Chunk)
                {
                    if (frame.Payload.Length < 4) return;
                    var index = BinaryPrimitives.ReadInt32BigEndian(frame.Payload);
                    if (!await handler.ChunkAsync(offer.TransferId, index, frame.Payload.AsMemory(4), cancellationToken)) return;
                    continue;
                }
                if (frame.Type == TcpFrameType.FileComplete)
                {
                    if (!await handler.FileCompleteAsync(TcpProtocol.Deserialize<FileComplete>(frame.Payload), cancellationToken)) return;
                    continue;
                }
                if (frame.Type != TcpFrameType.TransferComplete) return;
                var result = await handler.CompleteAsync(TcpProtocol.Deserialize<TransferComplete>(frame.Payload), cancellationToken);
                transferFinished = true;
                await TcpProtocol.WriteJsonAsync(stream, TcpFrameType.Reply, new ProtocolReply(result is not null, result is null ? "INTEGRITY" : null), cancellationToken);
                return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        catch (JsonException) { }
        finally
        {
            if (activeTransfer is not null) _transfers.TryRemove(activeTransfer, out _);
            if (activeTransfer is not null && !transferFinished) await handler.AbortTransferAsync(activeTransfer);
            _clients.TryRemove(client, out _);
            client.Dispose();
        }
    }

    public bool CancelTransfer(string transferId)
    {
        if (!_transfers.TryGetValue(transferId, out var client)) return false;
        client.Dispose();
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        _listener?.Stop();
        foreach (var client in _clients.Keys) client.Dispose();
        _transfers.Clear();
        if (_acceptTask is not null) { try { await _acceptTask; } catch (OperationCanceledException) { } }
        _externalCancellation.Dispose();
        _lifetime.Dispose();
    }

    private static void Configure(TcpClient client)
    {
        client.NoDelay = true;
        client.SendBufferSize = 4 * 1024 * 1024;
        client.ReceiveBufferSize = 4 * 1024 * 1024;
    }
}

internal enum TcpFrameType : byte
{
    PairRequest = 1,
    PairReply = 2,
    Disconnect = 3,
    TransferOffer = 4,
    Reply = 5,
    Chunk = 6,
    FileComplete = 7,
    TransferComplete = 8,
    Text = 9
}

internal readonly record struct TcpFrame(TcpFrameType Type, byte[] Payload);

internal static class TcpProtocol
{
    private const int MaximumFrameLength = 32 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<TcpClient> ConnectAsync(string host, ushort port, CancellationToken cancellationToken)
    {
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true, SendBufferSize = 4 * 1024 * 1024, ReceiveBufferSize = 4 * 1024 * 1024 };
        try { await client.ConnectAsync(host, port, cancellationToken); return client; }
        catch { client.Dispose(); throw; }
    }

    public static Task WriteJsonAsync<T>(Stream stream, TcpFrameType type, T value, CancellationToken cancellationToken) => WriteFrameAsync(stream, type, JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions), cancellationToken);

    public static async Task WriteChunkAsync(Stream stream, int index, byte[] data, CancellationToken cancellationToken)
    {
        var header = new byte[9];
        header[0] = (byte)TcpFrameType.Chunk;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), data.Length + 4);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(5), index);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(data, cancellationToken);
    }

    public static async Task WriteFrameAsync(Stream stream, TcpFrameType type, byte[] payload, CancellationToken cancellationToken)
    {
        if (payload.Length > MaximumFrameLength) throw new LanException("局域网数据帧过大。");
        var header = new byte[5];
        header[0] = (byte)type;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
    }

    public static async Task<TcpFrame> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
        if (length < 0 || length > MaximumFrameLength) throw new LanException("局域网数据帧无效。");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return new((TcpFrameType)header[0], payload);
    }

    public static T Deserialize<T>(byte[] payload) => JsonSerializer.Deserialize<T>(payload, JsonOptions) ?? throw new LanException("局域网控制消息无效。");
}
