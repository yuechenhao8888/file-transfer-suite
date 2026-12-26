using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using FT.Windows.Core.Platform;
using FT.Windows.Core.Storage;

namespace FT.Windows.Core.Transports.WifiDirect;

// Frozen fallback Wi-Fi Direct transport adapted onto unified ITransferTransport and staging primitives.
public sealed class WifiDirectTransport(UnifiedSettingsStore settingsStore) : ITransferTransport
{
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly ConcurrentDictionary<TcpClient, byte> _clients = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _ignoredPeers = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();

    private TcpListener? _listener;
    private Task? _acceptTask;
    private DirectHostProcess? _wifiHost;
    private NativeWifiDirectClient? _wifiClient;
    private CancellationTokenSource? _discoveryCts;
    private CancellationTokenSource? _linkCts;
    private Task? _electionTask;
    private Task? _heartbeatTask;
    private TaskCompletionSource<DirectPairSession>? _pairReady;
    private PendingPair? _pendingPair;
    private DirectPairSession? _pair;
    private ReceiveContext? _incoming;
    private CancellationTokenSource? _outgoingCts;
    private TcpClient? _outgoingClient;
    private AppSettings? _settings;
    private string? _hostSession;
    private int _outgoing;
    private bool _started;
    private bool _disposed;

    public TransferMode Mode => TransferMode.WifiDirect;
    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    public string StatusDetail { get; private set; } = "未启动";
    public PeerInfo? ConnectedPeer => _pair is { } p ? new PeerInfo(p.PeerDeviceId, p.PeerName) : null;
    public bool IsTransferring => _incoming is not null || Volatile.Read(ref _outgoing) != 0;

    public event Action<ConnectionState, string>? ConnectionStateChanged;
    public event Action<PeerInfo?>? PeerChanged;
    public event Action<TransferProgress>? ProgressChanged;
    public event Action<TransferDirection, string, IReadOnlyList<TransferItemInfo>>? TransferStarted;
    public event Action<TransferCompletedEvent>? TransferCompleted;
    public event Action<ReceivedTextEvent>? TextReceived;
    public event Action<PairConfirmationRequest>? PairConfirmationRequired;
    public event Action<string>? PairConfirmationCleared;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_started) return;
        _started = true;
        _settings = settingsStore.Load();
        await Task.Run(() => StagingSink.CleanupStale(_settings.InboxPath), cancellationToken);
        if (!await FirewallAccessService.EnsureAsync(cancellationToken, wifiDirect: true))
            throw new TransportException("Windows 防火墙未允许本软件接收连接。");

        var listener = new TcpListener(IPAddress.Any, DirectProtocol.Port);
        listener.Start();
        _listener = listener;
        _acceptTask = AcceptLoopAsync(listener, _lifetime.Token);
        _discoveryCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _electionTask = DiscoveryLoopAsync(_discoveryCts.Token);
        SetState(ConnectionState.WaitingForPeer, "Wi-Fi Direct 自动发现已启动（应急备用）");
    }

    public async Task StopAsync()
    {
        if (!_started) return;
        _started = false;
        _discoveryCts?.Cancel();
        await ReleaseLinkAsync("已停止 Wi-Fi Direct");
        if (_heartbeatTask is { } heartbeat)
        {
            await heartbeat;
            _heartbeatTask = null;
        }
        _listener?.Stop();
        foreach (var client in _clients.Keys) client.Dispose();
        _clients.Clear();
        if (_acceptTask is not null) { try { await _acceptTask; } catch { } _acceptTask = null; }
        if (_electionTask is not null) { try { await _electionTask; } catch { } _electionTask = null; }
        _discoveryCts?.Dispose();
        _discoveryCts = null;
        _listener = null;
        SetState(ConnectionState.Disconnected, "已断开 Wi-Fi Direct");
    }

    public async Task RespondToPairConfirmationAsync(string requestId, bool accepted)
    {
        var pending = _pendingPair;
        if (pending is null || !string.Equals(pending.RequestId, requestId, StringComparison.Ordinal)) return;
        PairConfirmationCleared?.Invoke(requestId);
        if (!accepted)
        {
            _ignoredPeers[pending.Session.PeerToken] = DateTimeOffset.UtcNow.AddSeconds(30);
            _pendingPair = null;
            _pairReady?.TrySetCanceled();
            _linkCts?.Cancel();
            SetState(ConnectionState.WaitingForPeer, "已拒绝首次配对");
            return;
        }
        pending.LocalConfirmed = true;
        await SendPairConfirmationAsync(pending, _linkCts?.Token ?? _lifetime.Token);
        CompletePendingPair();
    }

    public async Task SendTextAsync(string text, CancellationToken cancellationToken)
    {
        var pair = _pair ?? throw new TransportException("尚未连接另一台设备。");
        var plan = FilePlanner.BuildText(text);
        var crc = Crc32.Compute(plan.MessageBytes!);
        var tag = DirectPairAuthentication.Tag(DirectPairAuthentication.SharedSecret, "text", pair.PairId, pair.LinkId, text, crc.ToString());
        using var client = await DirectProtocol.ConnectAsync(pair.PeerAddress, pair.PeerPort, cancellationToken);
        await using var stream = client.GetStream();
        await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Text, new DirectTextMessage(pair.PairId, pair.LinkId, text, crc, tag), cancellationToken);
        var reply = await ReadReplyAsync(stream, cancellationToken);
        if (!reply.Accepted) throw new TransportException("对端未能接收文字。");
    }

    public async Task SendFilesAsync(IReadOnlyList<string> selectedPaths, CancellationToken cancellationToken)
    {
        var pair = _pair ?? throw new TransportException("尚未连接另一台设备。");
        var transferId = Guid.NewGuid().ToString("N");
        TransferItemInfo[]? items = null;
        var completedOk = false;
        var completionMessage = "发送失败";
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _stateGate.WaitAsync(cancellationToken);
        try
        {
            if (_outgoing != 0 || _incoming is not null)
                throw new TransportException("当前已有传输任务正在进行。");
            Volatile.Write(ref _outgoing, 1);
            _outgoingCts = linked;
        }
        finally { _stateGate.Release(); }

        try
        {
            var plan = FilePlanner.BuildFiles(selectedPaths, Mode);
            items = plan.Manifest.Entries
                .Where(item => item.Type == "file")
                .Select(item => new TransferItemInfo(Path.GetFileName(item.Path), item.Path, item.Type, item.Size))
                .ToArray();
            SetState(ConnectionState.Transferring, "正在发送文件…");
            TransferStarted?.Invoke(TransferDirection.Send, transferId, items);
            using var client = await DirectProtocol.ConnectAsync(pair.PeerAddress, pair.PeerPort, linked.Token);
            _outgoingClient = client;
            await using var stream = client.GetStream();
            var offerTag = DirectPairAuthentication.Tag(DirectPairAuthentication.SharedSecret, "offer", pair.PairId, pair.LinkId, transferId);
            await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.TransferOffer, new DirectTransferOffer(pair.PairId, pair.LinkId, transferId, plan.Manifest, offerTag), linked.Token);
            var offerReply = await ReadReplyAsync(stream, linked.Token);
            if (!offerReply.Accepted) throw new TransportException("对端当前无法接收文件。");

            long completed = 0;
            var completedChunks = 0;
            ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Send, "正在发送…", 0, plan.Manifest.TotalBytes, 0, plan.Manifest.TotalChunks));
            foreach (var file in plan.Files)
            {
                var crc = new Crc32();
                await using var input = new FileStream(file.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, FilePlanner.ChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                foreach (var chunk in plan.Chunks.Where(item => ReferenceEquals(item.File, file)))
                {
                    var data = new byte[chunk.Length];
                    await input.ReadExactlyAsync(data, linked.Token);
                    crc.Append(data);
                    await DirectProtocol.WriteChunkAsync(stream, chunk.Index, data, linked.Token);
                    completed += data.Length;
                    completedChunks++;
                    ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Send, "正在发送…", completed, plan.Manifest.TotalBytes, completedChunks, plan.Manifest.TotalChunks));
                }
                FilePlanner.VerifySourceUnchanged(input, file.Entry.Size);
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.FileComplete, new DirectFileComplete(transferId, file.Entry.Path, crc.GetCurrent()), linked.Token);
            }
            var completeTag = DirectPairAuthentication.Tag(DirectPairAuthentication.SharedSecret, "complete", pair.PairId, pair.LinkId, transferId);
            await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.TransferComplete, new DirectTransferComplete(pair.PairId, pair.LinkId, transferId, completeTag), linked.Token);
            var completeReply = await ReadReplyAsync(stream, linked.Token);
            if (!completeReply.Accepted) throw new TransportException("文件 CRC32 完整性校验失败。");
            completedOk = true;
            completionMessage = "发送完成";
            ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Send, completionMessage, plan.Manifest.TotalBytes, plan.Manifest.TotalBytes, plan.Manifest.TotalChunks, plan.Manifest.TotalChunks));
        }
        catch (OperationCanceledException)
        {
            completionMessage = "发送已取消";
            throw;
        }
        catch (Exception exception)
        {
            completionMessage = exception.Message;
            throw;
        }
        finally
        {
            _outgoingClient = null;
            _outgoingCts = null;
            Interlocked.Exchange(ref _outgoing, 0);
            if (items is not null) TransferCompleted?.Invoke(new TransferCompletedEvent(TransferDirection.Send, transferId, completedOk, completionMessage, [], items));
            RestoreState();
        }
    }

    public async Task CancelCurrentTransferAsync()
    {
        var outgoingCts = _outgoingCts;
        var outgoingClient = _outgoingClient;
        if (outgoingCts is not null)
        {
            outgoingCts.Cancel();
            try { outgoingClient?.Dispose(); } catch { }
        }
        var transferId = _incoming?.TransferId;
        if (transferId is not null)
            await AbortTransferAsync(transferId, "接收已取消");
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken);
                DirectProtocol.Configure(client);
                _clients.TryAdd(client, 0);
                _ = Task.Run(() => HandleClientAsync(client, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (SocketException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) { break; }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        string? activeTransferId = null;
        var transferFinished = false;
        try
        {
            var remoteAddress = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
            await using var stream = client.GetStream();
            var first = await DirectProtocol.ReadFrameAsync(stream, cancellationToken);
            if (first.Type == DirectFrameType.PairHello)
            {
                var welcome = HandlePairHello(DirectProtocol.Deserialize<DirectPairHello>(first.Payload), remoteAddress);
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.PairWelcome, welcome, cancellationToken);
                return;
            }
            if (first.Type == DirectFrameType.PairConfirm)
            {
                var (accepted, confirmed) = HandlePairConfirm(DirectProtocol.Deserialize<DirectPairConfirmation>(first.Payload));
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Reply, new DirectProtocolReply(accepted, null, confirmed), cancellationToken);
                return;
            }
            if (first.Type == DirectFrameType.Ping)
            {
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Reply, new DirectProtocolReply(ValidControl(DirectProtocol.Deserialize<DirectPairControl>(first.Payload))), cancellationToken);
                return;
            }
            if (first.Type == DirectFrameType.Disconnect)
            {
                if (ValidControl(DirectProtocol.Deserialize<DirectPairControl>(first.Payload)))
                    await ReleaseLinkAsync("对端已断开");
                return;
            }
            if (first.Type == DirectFrameType.Text)
            {
                var accepted = HandleText(DirectProtocol.Deserialize<DirectTextMessage>(first.Payload));
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Reply, new DirectProtocolReply(accepted, accepted ? null : "INVALID"), cancellationToken);
                return;
            }
            if (first.Type != DirectFrameType.TransferOffer) return;
            var offer = DirectProtocol.Deserialize<DirectTransferOffer>(first.Payload);
            if (!await HandleOfferAsync(offer, cancellationToken))
            {
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Reply, new DirectProtocolReply(false, "BUSY"), cancellationToken);
                return;
            }
            activeTransferId = offer.TransferId;
            await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Reply, new DirectProtocolReply(true), cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await DirectProtocol.ReadFrameAsync(stream, cancellationToken);
                if (frame.Type == DirectFrameType.Chunk)
                {
                    if (frame.Payload.Length < 4) return;
                    var index = BinaryPrimitives.ReadInt32BigEndian(frame.Payload);
                    if (!await HandleChunkAsync(offer.TransferId, index, frame.Payload.AsMemory(4), cancellationToken)) return;
                    continue;
                }
                if (frame.Type == DirectFrameType.FileComplete)
                {
                    if (!await HandleFileCompleteAsync(DirectProtocol.Deserialize<DirectFileComplete>(frame.Payload), cancellationToken)) return;
                    continue;
                }
                if (frame.Type != DirectFrameType.TransferComplete) return;
                var ok = await HandleCompleteAsync(DirectProtocol.Deserialize<DirectTransferComplete>(frame.Payload), cancellationToken);
                transferFinished = true;
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Reply, new DirectProtocolReply(ok, ok ? null : "INTEGRITY"), cancellationToken);
                return;
            }
        }
        catch { }
        finally
        {
            if (activeTransferId is not null && !transferFinished)
                await AbortTransferAsync(activeTransferId, "接收已中断");
            _clients.TryRemove(client, out _);
            client.Dispose();
        }
    }

    private DirectPairWelcome HandlePairHello(DirectPairHello hello, IPAddress remoteAddress)
    {
        var settings = _settings!;
        if (_wifiHost is null || _hostSession is null || _pair is not null || _pendingPair is not null ||
            hello.Version != 1 || hello.DeviceToken == LocalToken() || hello.ExpectedPeerToken != LocalToken())
            return new(false, "BUSY", null, null, null, null, null);
        if (DirectPairAuthentication.DeviceToken(hello.DeviceId) != hello.DeviceToken)
            return new(false, "INVALID", null, null, null, null, null);
        if (!DirectPairAuthentication.Verify(DirectPairAuthentication.SharedSecret, hello.AuthenticationTag, "hello", hello.DeviceId, hello.DeviceName, hello.DeviceToken, hello.ExpectedPeerToken))
            return new(false, "AUTH", null, null, null, null, null);
        var linkId = DirectPairAuthentication.DiscoveryLinkId(hello.DeviceToken, LocalToken(), _hostSession);
        BeginPendingPair(CreateSession(hello.DeviceId, hello.DeviceName, hello.DeviceToken, remoteAddress, linkId));
        var tag = DirectPairAuthentication.Tag(DirectPairAuthentication.SharedSecret, "welcome", settings.DirectDeviceId, settings.DeviceName, LocalToken(), hello.DeviceToken, linkId);
        return new(true, null, settings.DirectDeviceId, settings.DeviceName, LocalToken(), linkId, tag);
    }

    private (bool Accepted, bool LocalConfirmed) HandlePairConfirm(DirectPairConfirmation confirmation)
    {
        var pending = _pendingPair;
        if (pending is null ||
            confirmation.DeviceId != pending.Session.PeerDeviceId ||
            confirmation.LinkId != pending.Session.LinkId ||
            !DirectPairAuthentication.Verify(DirectPairAuthentication.SharedSecret, confirmation.AuthenticationTag, "confirm-pair", confirmation.DeviceId, confirmation.LinkId))
            return (false, false);
        pending.RemoteConfirmed = true;
        var localConfirmed = pending.LocalConfirmed;
        CompletePendingPair();
        return (true, localConfirmed);
    }

    private bool HandleText(DirectTextMessage message)
    {
        var pair = _pair;
        if (pair is null || message.PairId != pair.PairId || message.LinkId != pair.LinkId ||
            !DirectPairAuthentication.Verify(DirectPairAuthentication.SharedSecret, message.AuthenticationTag, "text", message.PairId, message.LinkId, message.Text, message.Crc32.ToString()))
            return false;
        try
        {
            var bytes = FilePlanner.StrictUtf8.GetBytes(message.Text);
            if (bytes.Length is < 1 or > FilePlanner.MaxMessageBytes || Crc32.Compute(bytes) != message.Crc32) return false;
            TextReceived?.Invoke(new ReceivedTextEvent(message.Text, DateTimeOffset.Now, pair.PeerName));
            return true;
        }
        catch { return false; }
    }

    private async Task<bool> HandleOfferAsync(DirectTransferOffer offer, CancellationToken cancellationToken)
    {
        if (!ValidTransfer(offer.PairId, offer.LinkId, offer.TransferId, offer.AuthenticationTag, "offer"))
            return false;
        await _stateGate.WaitAsync(cancellationToken);
        StagingSink? sink = null;
        try
        {
            if (_incoming is not null || _outgoing != 0) return false;
            FilePlanner.ValidateManifest(offer.Manifest, Mode);
            sink = new StagingSink(_settings!.InboxPath, offer.TransferId);
            sink.PreallocateFiles(offer.Manifest.Entries);
            var items = offer.Manifest.Entries
                .Where(item => item.Type == "file")
                .Select(item => new TransferItemInfo(Path.GetFileName(item.Path), item.Path, item.Type, item.Size))
                .ToArray();
            _incoming = new ReceiveContext(offer.TransferId, offer.Manifest, sink, items);
            sink = null;
            SetState(ConnectionState.Transferring, "正在接收文件…");
            TransferStarted?.Invoke(TransferDirection.Receive, offer.TransferId, items);
            ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Receive, "正在接收…", 0, offer.Manifest.TotalBytes, 0, offer.Manifest.TotalChunks));
            return true;
        }
        catch
        {
            sink?.Dispose();
            return false;
        }
        finally { _stateGate.Release(); }
    }

    private async Task<bool> HandleChunkAsync(string transferId, int index, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var context = _incoming;
        if (context is null || context.TransferId != transferId || index != context.NextChunkIndex || index < 0 || index >= context.Manifest.TotalChunks)
            return false;
        var entry = context.Manifest.Entries.FirstOrDefault(item => item.Type == "file" && index >= item.FirstChunk && index < item.FirstChunk + item.ChunkCount);
        if (entry is null) return false;
        var part = index - entry.FirstChunk;
        var expectedLength = (int)Math.Min(FilePlanner.ChunkSize, entry.Size - (long)part * FilePlanner.ChunkSize);
        if (data.Length != expectedLength) return false;
        await context.Gate.WaitAsync(cancellationToken);
        try
        {
            await context.Sink.WriteFileChunkAsync(entry, data, part == 0, part == entry.ChunkCount - 1, cancellationToken);
            context.Checksums[entry.Path].Append(data.Span);
            context.Completed[index] = true;
            context.NextChunkIndex++;
            context.CompletedBytes += data.Length;
            ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Receive, "正在接收…", context.CompletedBytes, context.Manifest.TotalBytes, context.CompletedCount, context.Manifest.TotalChunks));
            return true;
        }
        finally { context.Gate.Release(); }
    }

    private async Task<bool> HandleFileCompleteAsync(DirectFileComplete complete, CancellationToken cancellationToken)
    {
        var context = _incoming;
        if (context is null || context.TransferId != complete.TransferId) return false;
        var entry = context.Manifest.Entries.FirstOrDefault(item => item.Type == "file" && item.Path == complete.Path);
        if (entry is null) return false;
        await context.Gate.WaitAsync(cancellationToken);
        try
        {
            for (var index = entry.FirstChunk; index < entry.FirstChunk + entry.ChunkCount; index++)
                if (!context.Completed[index]) return false;
            if (!context.VerifiedFiles.Add(entry.Path)) return false;
            if (context.Checksums[entry.Path].GetCurrent() != complete.Crc32) context.IntegrityFailed = true;
            return true;
        }
        finally { context.Gate.Release(); }
    }

    private async Task<bool> HandleCompleteAsync(DirectTransferComplete complete, CancellationToken cancellationToken)
    {
        var context = _incoming;
        if (!ValidTransfer(complete.PairId, complete.LinkId, complete.TransferId, complete.AuthenticationTag, "complete") || context is null || context.TransferId != complete.TransferId)
            return false;
        await context.Gate.WaitAsync(cancellationToken);
        var ok = false;
        var message = "文件 CRC32 完整性校验失败";
        var finalized = (IReadOnlyList<FinalizedItem>)[];
        try
        {
            var fileCount = context.Manifest.Entries.Count(item => item.Type == "file");
            if (!context.IntegrityFailed && context.CompletedCount == context.Manifest.TotalChunks && context.VerifiedFiles.Count == fileCount)
            {
                finalized = context.Sink.FinalizeToInbox(context.Manifest.TopLevel);
                ok = true;
                message = "接收完成";
                ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Receive, message, context.Manifest.TotalBytes, context.Manifest.TotalBytes, context.Manifest.TotalChunks, context.Manifest.TotalChunks));
            }
            else
            {
                context.Sink.Abort();
            }
            return ok;
        }
        catch (Exception exception)
        {
            message = exception.Message;
            return false;
        }
        finally
        {
            _incoming = null;
            context.Gate.Release();
            context.Dispose();
            TransferCompleted?.Invoke(new TransferCompletedEvent(TransferDirection.Receive, context.TransferId, ok, message, finalized, context.Items));
            RestoreState();
        }
    }

    private async Task AbortTransferAsync(string transferId, string reason)
    {
        await _stateGate.WaitAsync();
        ReceiveContext? context;
        try
        {
            if (_incoming is null || _incoming.TransferId != transferId) return;
            context = _incoming;
            _incoming = null;
        }
        finally { _stateGate.Release(); }
        await context.Gate.WaitAsync();
        try { context.Sink.Abort(); }
        finally { context.Gate.Release(); context.Dispose(); }
        TransferCompleted?.Invoke(new TransferCompletedEvent(TransferDirection.Receive, transferId, false, reason, [], context.Items));
        RestoreState();
    }

    private async Task DiscoveryLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (_pair is not null || _heartbeatTask is { IsCompleted: false }) { await Task.Delay(1000, cancellationToken); continue; }
                await CleanupWifiAsync();
                await NativeWifiDirectClient.RemoveDiscoveryProfilesAsync();
                _pendingPair = null;
                _hostSession = null;
                _linkCts?.Cancel();
                _linkCts?.Dispose();
                _linkCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                SetState(ConnectionState.WaitingForPeer, "正在扫描附近的 Wi-Fi Direct 设备…");
                var peer = await NativeWifiDirectClient.FindDiscoveryPeerAsync(LocalToken(), _linkCts.Token);
                foreach (var expired in _ignoredPeers.Where(item => item.Value <= DateTimeOffset.UtcNow).Select(item => item.Key).ToArray())
                    _ignoredPeers.TryRemove(expired, out _);
                if (peer is not null && !_ignoredPeers.ContainsKey(peer.Token))
                {
                    var confirmed = await NativeWifiDirectClient.FindDiscoveryPeerAsync(LocalToken(), _linkCts.Token);
                    if (confirmed?.Token == peer.Token)
                    {
                        try { await RunJoinerAsync(confirmed, _linkCts.Token); }
                        catch { _ignoredPeers[peer.Token] = DateTimeOffset.UtcNow.AddSeconds(30); throw; }
                    }
                    else await RunHostAsync(_linkCts.Token);
                }
                else await RunHostAsync(_linkCts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
            catch (Exception exception) { SetState(ConnectionState.WaitingForPeer, $"自动发现重试中：{exception.Message}"); }
            if (_pair is null) await Task.Delay(Random.Shared.Next(700, 2200), cancellationToken);
        }
    }

    private async Task RunHostAsync(CancellationToken cancellationToken)
    {
        _hostSession = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var profile = DirectPairAuthentication.DiscoveryProfile(LocalToken());
        var host = new DirectHostProcess();
        _wifiHost = host;
        SetState(ConnectionState.WaitingForPeer, "正在创建临时 Wi-Fi Direct 热点…");
        await host.StartAsync(profile, cancellationToken);
        _pairReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SetState(ConnectionState.WaitingForPeer, $"正在等待设备加入：{profile.Ssid}");
        var finished = await Task.WhenAny(_pairReady.Task, Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(12, 23)), cancellationToken));
        if (finished == _pairReady.Task) await _pairReady.Task;
        else if (_pendingPair is not null) await _pairReady.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
    }

    private async Task RunJoinerAsync(DirectDiscoveryPeer peer, CancellationToken cancellationToken)
    {
        var settings = _settings!;
        var client = new NativeWifiDirectClient();
        _wifiClient = client;
        SetState(ConnectionState.Connecting, $"正在加入临时网络：{peer.Profile.Ssid}");
        var hostAddress = await client.ConnectAsync(peer.Profile, cancellationToken);
        var hello = new DirectPairHello(1, settings.DirectDeviceId, settings.DeviceName, LocalToken(), peer.Token, "", DirectPairAuthentication.Tag(DirectPairAuthentication.SharedSecret, "hello", settings.DirectDeviceId, settings.DeviceName, LocalToken(), peer.Token));
        using var connection = await DirectProtocol.ConnectAsync(hostAddress, DirectProtocol.Port, cancellationToken);
        await using var stream = connection.GetStream();
        await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.PairHello, hello, cancellationToken);
        var frame = await DirectProtocol.ReadFrameAsync(stream, cancellationToken);
        if (frame.Type != DirectFrameType.PairWelcome) throw new TransportException("建网端未返回配对结果。");
        var welcome = DirectProtocol.Deserialize<DirectPairWelcome>(frame.Payload);
        if (!welcome.Accepted || welcome.DeviceId is null || welcome.DeviceName is null || welcome.DeviceToken != peer.Token || welcome.LinkId is null || welcome.AuthenticationTag is null)
            throw new TransportException("建网端拒绝了配对。");
        if (DirectPairAuthentication.DeviceToken(welcome.DeviceId) != welcome.DeviceToken ||
            !DirectPairAuthentication.Verify(DirectPairAuthentication.SharedSecret, welcome.AuthenticationTag, "welcome", welcome.DeviceId, welcome.DeviceName, welcome.DeviceToken, LocalToken(), welcome.LinkId))
            throw new TransportException("建网端身份校验失败。");
        _pairReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginPendingPair(CreateSession(welcome.DeviceId, welcome.DeviceName, welcome.DeviceToken, hostAddress, welcome.LinkId));
        await _pairReady.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
    }

    private void BeginPendingPair(DirectPairSession session)
    {
        if (_pair is not null) return;
        var settings = settingsStore.Load();
        var trusted = settings.DirectKnownDevices.Any(item => string.Equals(item.DeviceId, session.PeerDeviceId, StringComparison.OrdinalIgnoreCase));
        var requestId = Guid.NewGuid().ToString("N");
        var pending = new PendingPair(requestId, session) { LocalConfirmed = trusted };
        _pendingPair = pending;
        if (trusted)
        {
            SetState(ConnectionState.Connecting, "正在恢复已知设备连接…");
            _ = SendPairConfirmationAsync(pending, _linkCts?.Token ?? _lifetime.Token);
        }
        else
        {
            var code = DirectPairAuthentication.ConfirmationCode(session.LinkId, settings.DirectDeviceId, session.PeerDeviceId);
            var shortId = session.PeerDeviceId[..12].ToUpperInvariant();
            SetState(ConnectionState.AwaitingPairConfirmation, $"等待确认设备：{session.PeerName}");
            PairConfirmationRequired?.Invoke(new PairConfirmationRequest(requestId, TransferMode.WifiDirect, session.PeerDeviceId, session.PeerName, shortId, code, DateTimeOffset.Now.AddSeconds(60)));
        }
    }

    private async Task SendPairConfirmationAsync(PendingPair pending, CancellationToken cancellationToken)
    {
        var settings = _settings!;
        var confirmation = new DirectPairConfirmation(settings.DirectDeviceId, pending.Session.LinkId, DirectPairAuthentication.Tag(DirectPairAuthentication.SharedSecret, "confirm-pair", settings.DirectDeviceId, pending.Session.LinkId));
        for (var attempt = 0; attempt < 30 && ReferenceEquals(_pendingPair, pending) && _pair is null; attempt++)
        {
            try
            {
                using var client = await DirectProtocol.ConnectAsync(pending.Session.PeerAddress, pending.Session.PeerPort, cancellationToken);
                await using var stream = client.GetStream();
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.PairConfirm, confirmation, cancellationToken);
                var reply = await ReadReplyAsync(stream, cancellationToken);
                if (reply.Accepted)
                {
                    if (reply.Confirmed) { pending.RemoteConfirmed = true; CompletePendingPair(); }
                    return;
                }
            }
            catch when (!cancellationToken.IsCancellationRequested) { }
            await Task.Delay(500, cancellationToken);
        }
    }

    private void CompletePendingPair()
    {
        var pending = _pendingPair;
        if (pending is not { LocalConfirmed: true, RemoteConfirmed: true }) return;
        _pendingPair = null;
        PairConfirmationCleared?.Invoke(pending.RequestId);
        if (_pair is not null) return;
        _pair = pending.Session;
        settingsStore.Update(current =>
        {
            current.DirectKnownDevices.RemoveAll(item => string.Equals(item.DeviceId, pending.Session.PeerDeviceId, StringComparison.OrdinalIgnoreCase));
            current.DirectKnownDevices.Add(new DirectKnownDevice(pending.Session.PeerDeviceId, pending.Session.PeerName, DateTimeOffset.Now));
        });
        _pairReady?.TrySetResult(pending.Session);
        PeerChanged?.Invoke(ConnectedPeer);
        SetState(ConnectionState.Connected, $"Wi-Fi Direct 已连接：{pending.Session.PeerName}");
        _heartbeatTask = HeartbeatLoopAsync(pending.Session, _linkCts?.Token ?? _lifetime.Token);
    }

    private async Task HeartbeatLoopAsync(DirectPairSession session, CancellationToken cancellationToken)
    {
        var failures = 0;
        while (!cancellationToken.IsCancellationRequested && ReferenceEquals(_pair, session))
        {
            try
            {
                await Task.Delay(2000, cancellationToken);
                using var client = await DirectProtocol.ConnectAsync(session.PeerAddress, session.PeerPort, cancellationToken);
                await using var stream = client.GetStream();
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Ping, Control(session), cancellationToken);
                var reply = await ReadReplyAsync(stream, cancellationToken);
                failures = reply.Accepted ? 0 : failures + 1;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch { failures++; }
            if (failures >= 3 && ReferenceEquals(_pair, session)) { await ReleaseLinkAsync("对端连接已断开"); break; }
        }
    }

    private async Task ReleaseLinkAsync(string status)
    {
        var pair = _pair;
        _pair = null;
        _linkCts?.Cancel();
        if (pair is not null)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                using var client = await DirectProtocol.ConnectAsync(pair.PeerAddress, pair.PeerPort, timeout.Token);
                await using var stream = client.GetStream();
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Disconnect, Control(pair), timeout.Token);
            }
            catch { }
        }
        await CleanupWifiAsync();
        if (_pendingPair is { } pending) PairConfirmationCleared?.Invoke(pending.RequestId);
        _pendingPair = null;
        _hostSession = null;
        PeerChanged?.Invoke(null);
        SetState(ConnectionState.WaitingForPeer, status);
    }

    private async Task CleanupWifiAsync()
    {
        if (_wifiClient is not null) { await _wifiClient.DisposeAsync(); _wifiClient = null; }
        if (_wifiHost is not null) { await _wifiHost.DisposeAsync(); _wifiHost = null; }
    }

    private DirectPairSession CreateSession(string peerDeviceId, string peerName, string peerToken, IPAddress address, string linkId) =>
        new(DirectPairAuthentication.PairId(DirectPairAuthentication.SharedSecret, _settings!.DirectDeviceId, peerDeviceId), linkId, peerDeviceId, peerName, peerToken, address, DirectProtocol.Port);

    private DirectPairControl Control(DirectPairSession pair) =>
        new(pair.PairId, pair.LinkId, _settings!.DirectDeviceId, DirectPairAuthentication.Tag(DirectPairAuthentication.SharedSecret, "control", pair.PairId, pair.LinkId, _settings.DirectDeviceId));

    private bool ValidControl(DirectPairControl control) =>
        _pair is { } p && control.PairId == p.PairId && control.LinkId == p.LinkId && control.DeviceId == p.PeerDeviceId &&
        DirectPairAuthentication.Verify(DirectPairAuthentication.SharedSecret, control.AuthenticationTag, "control", control.PairId, control.LinkId, control.DeviceId);

    private bool ValidTransfer(string pairId, string linkId, string transferId, string tag, string action) =>
        _pair is { } p && pairId == p.PairId && linkId == p.LinkId &&
        DirectPairAuthentication.Verify(DirectPairAuthentication.SharedSecret, tag, action, pairId, linkId, transferId);

    private string LocalToken() => DirectPairAuthentication.DeviceToken(_settings!.DirectDeviceId);

    private void RestoreState()
    {
        if (!_started) return;
        if (_pair is { } p) SetState(ConnectionState.Connected, $"Wi-Fi Direct 已连接：{p.PeerName}");
        else SetState(ConnectionState.WaitingForPeer, "正在扫描附近的 Wi-Fi Direct 设备…");
    }

    private static async Task<DirectProtocolReply> ReadReplyAsync(Stream stream, CancellationToken cancellationToken)
    {
        var frame = await DirectProtocol.ReadFrameAsync(stream, cancellationToken);
        if (frame.Type != DirectFrameType.Reply) throw new TransportException("对端返回了无效响应。");
        return DirectProtocol.Deserialize<DirectProtocolReply>(frame.Payload);
    }

    private void SetState(ConnectionState state, string detail)
    {
        State = state;
        StatusDetail = detail;
        ConnectionStateChanged?.Invoke(state, detail);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        await StopAsync();
        _linkCts?.Dispose();
        _stateGate.Dispose();
        _lifetime.Dispose();
    }

    private sealed record DirectPairSession(string PairId, string LinkId, string PeerDeviceId, string PeerName, string PeerToken, IPAddress PeerAddress, ushort PeerPort);

    private sealed class PendingPair(string requestId, DirectPairSession session)
    {
        public string RequestId { get; } = requestId;
        public DirectPairSession Session { get; } = session;
        public bool LocalConfirmed { get; set; }
        public bool RemoteConfirmed { get; set; }
    }

    private sealed class ReceiveContext : IDisposable
    {
        public ReceiveContext(string transferId, TransferManifest manifest, StagingSink sink, IReadOnlyList<TransferItemInfo> items)
        {
            TransferId = transferId;
            Manifest = manifest;
            Sink = sink;
            Items = items;
            Completed = new BitArray(manifest.TotalChunks);
            Checksums = manifest.Entries.Where(item => item.Type == "file").ToDictionary(item => item.Path, _ => new Crc32(), StringComparer.Ordinal);
        }

        public string TransferId { get; }
        public TransferManifest Manifest { get; }
        public StagingSink Sink { get; }
        public IReadOnlyList<TransferItemInfo> Items { get; }
        public BitArray Completed { get; }
        public Dictionary<string, Crc32> Checksums { get; }
        public HashSet<string> VerifiedFiles { get; } = new(StringComparer.Ordinal);
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public long CompletedBytes { get; set; }
        public bool IntegrityFailed { get; set; }
        public int NextChunkIndex { get; set; }
        public int CompletedCount
        {
            get
            {
                var count = 0;
                foreach (bool flag in Completed) if (flag) count++;
                return count;
            }
        }

        public void Dispose()
        {
            Sink.Dispose();
            Gate.Dispose();
        }
    }
}
