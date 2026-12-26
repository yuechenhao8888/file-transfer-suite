using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using FT.Windows.Core.Identity;
using FT.Windows.Core.Platform;
using FT.Windows.Core.Storage;

namespace FT.Windows.Core.Transports.TrustedLan;

// Pure offline Trusted LAN v2 transport with mutual ECDSA P-256 auth and TOFU 6-digit confirmation.
public sealed class TrustedLanTransport(
    UnifiedSettingsStore settingsStore,
    IIdentityKeyProvider identityProvider,
    IWifiNetworkProvider wifiProvider,
    TrustedLanOptions? options = null) : ITransferTransport
{
    private readonly TrustedLanOptions _options = options ?? new TrustedLanOptions();
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly SemaphoreSlim _networkGate = new(1, 1);
    private readonly object _changeLock = new();
    private CancellationTokenSource? _pendingChange;
    private readonly ConcurrentDictionary<TcpClient, byte> _clients = new();
    private readonly ConcurrentDictionary<string, TcpClient> _activeTransferSockets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _ignoredDiscoveryIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pendingConfirmations = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();

    private TcpListener? _listener;
    private LanDiscoveryService? _discovery;
    private Task? _acceptTask;
    private Task? _heartbeatTask;
    private CancellationTokenSource? _networkCts;
    private WifiSnapshot? _activeWifi;
    private AppSettings? _settings;
    private string? _identityKeyName;
    private byte[]? _localPublicKey;
    private string? _localDeviceId;
    private string? _discoveryId;
    private ushort _listenPort;
    private LanPairSession? _pair;
    private ReceiveContext? _incoming;
    private CancellationTokenSource? _outgoingCts;
    private string? _outgoingTransferId;
    private DateTimeOffset _lastPeerHeartbeat;
    private int _pairing;
    private bool _started;
    private bool _disposed;

    public TransferMode Mode => TransferMode.TrustedLan;
    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    public Notice StatusDetail { get; private set; } = NoticeCode.NotStarted;
    public PeerInfo? ConnectedPeer => _pair is { } p ? new PeerInfo(p.PeerDeviceId, p.PeerName, CryptoCodec.FormatShortFingerprint(CryptoCodec.PublicKeyFingerprint(p.PeerPublicKey))) : null;
    public bool IsTransferring => _incoming is not null || _outgoingCts is not null;
    public ushort ListenPort => _listenPort;

    public event Action<ConnectionState, Notice>? ConnectionStateChanged;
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
        var settings = settingsStore.Load();
        var keyName = identityProvider.EnsureKey(settings.IdentityKeyName);
        if (!string.Equals(settings.IdentityKeyName, keyName, StringComparison.Ordinal))
            settingsStore.Update(current => current.IdentityKeyName = keyName);
        settings = settingsStore.Load();
        _settings = settings;
        _identityKeyName = keyName;
        _localPublicKey = identityProvider.ExportPublicKey(keyName);
        _localDeviceId = CryptoCodec.DeviceId(_localPublicKey);

        await Task.Run(() => StagingSink.CleanupStale(settings.InboxPath), cancellationToken);
        await _networkGate.WaitAsync(cancellationToken);
        try
        {
            if (!_started || _disposed) return;
            wifiProvider.Changed += OnNetworkChanged;
            await EvaluateNetworkAsync(cancellationToken);
        }
        finally { _networkGate.Release(); }
    }

    public async Task StopAsync()
    {
        if (!_started) return;
        lock (_changeLock)
        {
            _started = false;
            _pendingChange?.Cancel();
        }
        await _networkGate.WaitAsync();
        try
        {
            wifiProvider.Changed -= OnNetworkChanged;
            CancelPendingConfirmations();
            await CancelCurrentTransferAsync();
            await StopNetworkAsync();
            SetState(ConnectionState.Disconnected, NoticeCode.LanStopped);
        }
        finally { _networkGate.Release(); }
    }

    public Task RespondToPairConfirmationAsync(string requestId, bool accepted)
    {
        if (_pendingConfirmations.TryGetValue(requestId, out var tcs))
            tcs.TrySetResult(accepted);
        return Task.CompletedTask;
    }

    public async Task SendTextAsync(string text, CancellationToken cancellationToken)
    {
        var pair = _pair ?? throw new TransportException(NoticeCode.NoLanPeer);
        var plan = FilePlanner.BuildText(text);
        var crc = Crc32.Compute(plan.MessageBytes!);
        using var client = await LanProtocol.ConnectAsync(pair.PeerIp, pair.PeerPort, cancellationToken);
        await using var stream = client.GetStream();
        await LanProtocol.WriteJsonAsync(stream, LanFrameType.Text, new LanTextMessage(pair.PairId, pair.SessionToken, text, crc), cancellationToken);
        var reply = await ReadReplyAsync(stream, cancellationToken);
        if (!reply.Accepted) throw new TransportException(NoticeCode.LanTextRejected);
    }

    public async Task SendFilesAsync(IReadOnlyList<string> selectedPaths, CancellationToken cancellationToken)
    {
        var pair = _pair ?? throw new TransportException(NoticeCode.NoLanPeer);
        if (_outgoingCts is not null || _incoming is not null)
            throw new TransportException(NoticeCode.Busy);

        var plan = FilePlanner.BuildFiles(selectedPaths, Mode);
        var transferId = Guid.NewGuid().ToString("N");
        var items = plan.Manifest.Entries
            .Where(item => item.Type == "file")
            .Select(item => new TransferItemInfo(Path.GetFileName(item.Path), item.Path, item.Type, item.Size))
            .ToArray();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        _outgoingCts = linked;
        _outgoingTransferId = transferId;
        var completedOk = false;
        Notice completionMessage = NoticeCode.SendFailed;
        try
        {
            SetState(ConnectionState.Transferring, NoticeCode.SendingFiles);
            TransferStarted?.Invoke(TransferDirection.Send, transferId, items);
            using var client = await LanProtocol.ConnectAsync(pair.PeerIp, pair.PeerPort, linked.Token);
            _activeTransferSockets[transferId] = client;
            await using var stream = client.GetStream();
            await LanProtocol.WriteJsonAsync(stream, LanFrameType.TransferOffer, new LanTransferOffer(pair.PairId, pair.SessionToken, transferId, plan.Manifest), linked.Token);
            var offerReply = await ReadReplyAsync(stream, linked.Token);
            if (!offerReply.Accepted) throw new TransportException(new Notice(NoticeCode.LanFilesRejected, offerReply.Error ?? "BUSY"));

            long completedBytes = 0;
            var completedChunks = 0;
            ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Send, NoticeCode.Sending, 0, plan.Manifest.TotalBytes, 0, plan.Manifest.TotalChunks));
            foreach (var file in plan.Files)
            {
                var crc = new Crc32();
                await using var input = new FileStream(file.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, FilePlanner.ChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                foreach (var chunk in plan.Chunks.Where(item => ReferenceEquals(item.File, file)))
                {
                    var buffer = new byte[chunk.Length];
                    await input.ReadExactlyAsync(buffer, linked.Token);
                    crc.Append(buffer);
                    await LanProtocol.WriteChunkAsync(stream, chunk.Index, buffer, linked.Token);
                    completedBytes += buffer.Length;
                    completedChunks++;
                    ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Send, NoticeCode.Sending, completedBytes, plan.Manifest.TotalBytes, completedChunks, plan.Manifest.TotalChunks));
                }
                FilePlanner.VerifySourceUnchanged(input, file.Entry.Size);
                await LanProtocol.WriteJsonAsync(stream, LanFrameType.FileComplete, new LanFileComplete(transferId, file.Entry.Path, crc.GetCurrent()), linked.Token);
            }
            await LanProtocol.WriteJsonAsync(stream, LanFrameType.TransferComplete, new LanTransferComplete(pair.PairId, pair.SessionToken, transferId), linked.Token);
            var completeReply = await ReadReplyAsync(stream, linked.Token);
            if (!completeReply.Accepted) throw new TransportException(NoticeCode.PeerCrcFailed);
            completedOk = true;
            completionMessage = NoticeCode.Sent;
            ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Send, completionMessage, plan.Manifest.TotalBytes, plan.Manifest.TotalBytes, plan.Manifest.TotalChunks, plan.Manifest.TotalChunks));
        }
        catch (OperationCanceledException)
        {
            completionMessage = NoticeCode.SendCancelled;
            throw;
        }
        catch (Exception exception)
        {
            completionMessage = Notice.FromError(exception);
            throw;
        }
        finally
        {
            _activeTransferSockets.TryRemove(transferId, out _);
            _outgoingCts = null;
            _outgoingTransferId = null;
            TransferCompleted?.Invoke(new TransferCompletedEvent(TransferDirection.Send, transferId, completedOk, completionMessage, [], items));
            UpdateConnectedState();
        }
    }

    public async Task CancelCurrentTransferAsync()
    {
        var outgoingId = _outgoingTransferId;
        var outgoingCts = _outgoingCts;
        if (outgoingCts is not null)
        {
            outgoingCts.Cancel();
            if (outgoingId is not null && _activeTransferSockets.TryGetValue(outgoingId, out var socket))
                socket.Dispose();
        }

        var incoming = _incoming;
        if (incoming is not null)
        {
            if (_activeTransferSockets.TryGetValue(incoming.TransferId, out var socket))
                socket.Dispose();
            await AbortIncomingAsync(incoming.TransferId, NoticeCode.ReceiveCancelled);
        }
    }

    private async Task EvaluateNetworkAsync(CancellationToken cancellationToken)
    {
        if (_disposed || !_started) return;
        if (_options.SkipWifiTrustCheck)
        {
            if (_listener is not null) return;
            await StartNetworkAsync(null, cancellationToken);
            return;
        }

        var current = wifiProvider.GetCurrent();
        if (current is not null && _activeWifi?.Key == current.Key && _listener is not null) return;
        await StopNetworkAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (current is null)
        {
            SetState(ConnectionState.Error, NoticeCode.NoWifi);
            return;
        }
        var settings = settingsStore.Load();
        if (settings.TrustedNetworks.All(item => !string.Equals(item.Key, current.Key, StringComparison.Ordinal)))
        {
            SetState(ConnectionState.Error, new Notice(NoticeCode.UntrustedWifi, current.DisplayName));
            return;
        }
        await StartNetworkAsync(current, cancellationToken);
    }

    private async Task StartNetworkAsync(WifiSnapshot? wifi, CancellationToken cancellationToken)
    {
        if (!_options.SkipFirewallCheck && !await FirewallAccessService.EnsureAsync(cancellationToken))
        {
            SetState(ConnectionState.Error, NoticeCode.FirewallPrivate);
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var listener = new TcpListener(_options.BindAddress, 0);
        var discoveryId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var discovery = new LanDiscoveryService(_options);
        discovery.PeerFound += OnPeerFound;
        ushort listenPort;
        try
        {
            listener.Start();
            listenPort = checked((ushort)((IPEndPoint)listener.LocalEndpoint).Port);
            await discovery.StartAsync(discoveryId, _localDeviceId!, _settings!.DeviceName, listenPort);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch
        {
            listener.Stop();
            discovery.PeerFound -= OnPeerFound;
            await discovery.DisposeAsync();
            throw;
        }

        var networkCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _activeWifi = wifi;
        _networkCts = networkCts;
        _listener = listener;
        _listenPort = listenPort;
        _discovery = discovery;
        _discoveryId = discoveryId;
        _acceptTask = AcceptLoopAsync(listener, networkCts.Token);
        _heartbeatTask = HeartbeatLoopAsync(networkCts.Token);
        SetState(ConnectionState.WaitingForPeer, wifi is null ? NoticeCode.Discovering : new Notice(NoticeCode.DiscoveringOn, wifi.DisplayName));
    }

    private async Task StopNetworkAsync()
    {
        var pair = _pair;
        if (pair is not null)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                using var client = await LanProtocol.ConnectAsync(pair.PeerIp, pair.PeerPort, timeout.Token);
                await using var stream = client.GetStream();
                await LanProtocol.WriteJsonAsync(stream, LanFrameType.Disconnect, new LanPairControl(pair.PairId, pair.SessionToken, _localDeviceId!), timeout.Token);
            }
            catch { }
        }

        _networkCts?.Cancel();
        _listener?.Stop();
        foreach (var client in _clients.Keys) client.Dispose();
        _clients.Clear();
        _activeTransferSockets.Clear();

        if (_discovery is not null)
        {
            _discovery.PeerFound -= OnPeerFound;
            await _discovery.DisposeAsync();
            _discovery = null;
        }
        if (_acceptTask is not null)
        {
            try { await _acceptTask; } catch { }
            _acceptTask = null;
        }
        if (_heartbeatTask is not null)
        {
            try { await _heartbeatTask; } catch { }
            _heartbeatTask = null;
        }
        _networkCts?.Dispose();
        _networkCts = null;
        _listener = null;
        _discoveryId = null;
        _activeWifi = null;
        await ReleasePairAsync(NoticeCode.DisconnectedLan);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken);
                LanProtocol.Configure(client);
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
            var remoteIp = LanProtocol.NormalizeIp(((IPEndPoint)client.Client.RemoteEndPoint!).Address);
            await using var stream = client.GetStream();
            var first = await LanProtocol.ReadFrameAsync(stream, cancellationToken);
            switch (first.Type)
            {
                case LanFrameType.AuthHello:
                    await HandleResponderAuthAsync(stream, LanProtocol.Deserialize<AuthHello>(first.Payload), remoteIp, cancellationToken);
                    return;
                case LanFrameType.Disconnect:
                    await HandleDisconnectAsync(LanProtocol.Deserialize<LanPairControl>(first.Payload), remoteIp);
                    return;
                case LanFrameType.Text:
                    var textMsg = LanProtocol.Deserialize<LanTextMessage>(first.Payload);
                    var accepted = HandleText(textMsg, remoteIp);
                    await LanProtocol.WriteJsonAsync(stream, LanFrameType.Reply, new LanProtocolReply(accepted, accepted ? null : "UNAUTHORIZED"), cancellationToken);
                    return;
                case LanFrameType.TransferOffer:
                    var offer = LanProtocol.Deserialize<LanTransferOffer>(first.Payload);
                    if (!await HandleOfferAsync(offer, remoteIp, cancellationToken))
                    {
                        await LanProtocol.WriteJsonAsync(stream, LanFrameType.Reply, new LanProtocolReply(false, "BUSY_OR_UNAUTHORIZED"), cancellationToken);
                        return;
                    }
                    activeTransferId = offer.TransferId;
                    _activeTransferSockets[activeTransferId] = client;
                    await LanProtocol.WriteJsonAsync(stream, LanFrameType.Reply, new LanProtocolReply(true), cancellationToken);
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        var frame = await LanProtocol.ReadFrameAsync(stream, cancellationToken);
                        if (frame.Type == LanFrameType.Chunk)
                        {
                            if (frame.Payload.Length < 4) return;
                            var index = BinaryPrimitives.ReadInt32BigEndian(frame.Payload);
                            if (!await HandleChunkAsync(offer.TransferId, index, frame.Payload.AsMemory(4), cancellationToken)) return;
                            continue;
                        }
                        if (frame.Type == LanFrameType.FileComplete)
                        {
                            if (!await HandleFileCompleteAsync(LanProtocol.Deserialize<LanFileComplete>(frame.Payload), cancellationToken)) return;
                            continue;
                        }
                        if (frame.Type != LanFrameType.TransferComplete) return;
                        var ok = await HandleTransferCompleteAsync(LanProtocol.Deserialize<LanTransferComplete>(frame.Payload), remoteIp, cancellationToken);
                        transferFinished = true;
                        await LanProtocol.WriteJsonAsync(stream, LanFrameType.Reply, new LanProtocolReply(ok, ok ? null : "INTEGRITY"), cancellationToken);
                        return;
                    }
                    return;
            }
        }
        catch { }
        finally
        {
            if (activeTransferId is not null) _activeTransferSockets.TryRemove(activeTransferId, out _);
            if (activeTransferId is not null && !transferFinished) await AbortIncomingAsync(activeTransferId, NoticeCode.ReceiveInterrupted);
            _clients.TryRemove(client, out _);
            client.Dispose();
        }
    }

    private async void OnPeerFound(LanDiscoveryPeer peer)
    {
        if (_disposed || !_started || string.Equals(peer.DeviceId, _localDeviceId, StringComparison.OrdinalIgnoreCase)) return;
        PruneIgnoredPeers();
        if (_ignoredDiscoveryIds.ContainsKey(peer.DiscoveryId)) return;

        var current = _pair;
        if (current is not null)
        {
            if (string.Equals(current.PeerDeviceId, peer.DeviceId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(current.PeerDiscoveryId, peer.DiscoveryId, StringComparison.OrdinalIgnoreCase))
            {
                _lastPeerHeartbeat = DateTimeOffset.UtcNow;
            }
            return;
        }

        if (_discoveryId is null ||
            string.CompareOrdinal(_discoveryId, peer.DiscoveryId) >= 0 ||
            Interlocked.CompareExchange(ref _pairing, 1, 0) != 0)
        {
            return;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_networkCts?.Token ?? _lifetime.Token);
            timeout.CancelAfter(_options.PairConfirmationTimeout + TimeSpan.FromSeconds(15));
            await RunInitiatorAuthAsync(peer, timeout.Token);
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _pairing, 0);
        }
    }

    private async Task RunInitiatorAuthAsync(LanDiscoveryPeer peer, CancellationToken cancellationToken)
    {
        var nonceA = RandomNumberGenerator.GetBytes(32);
        var myPublicKey = _localPublicKey!;
        var myDeviceId = _localDeviceId!;
        var myDiscoveryId = _discoveryId!;
        var myName = settingsStore.Load().DeviceName;

        using var client = await LanProtocol.ConnectAsync(peer.Host, peer.Port, cancellationToken);
        await using var stream = client.GetStream();

        var hello = new AuthHello(2, "windows", myDeviceId, myName, myDiscoveryId, _listenPort, Base64Url.Encode(myPublicKey), Base64Url.Encode(nonceA));
        await LanProtocol.WriteJsonAsync(stream, LanFrameType.AuthHello, hello, cancellationToken);

        var challengeFrame = await LanProtocol.ReadFrameAsync(stream, cancellationToken);
        if (challengeFrame.Type != LanFrameType.AuthChallenge) return;
        var challenge = LanProtocol.Deserialize<AuthChallenge>(challengeFrame.Payload);
        if (!challenge.Accepted ||
            challenge.PairId is null ||
            challenge.DeviceId is null ||
            challenge.DeviceName is null ||
            challenge.DiscoveryId is null ||
            challenge.PublicKey is null ||
            challenge.Nonce is null ||
            challenge.Signature is null)
        {
            return;
        }

        if (!string.Equals(challenge.DeviceId, peer.DeviceId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(challenge.DiscoveryId, peer.DiscoveryId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var peerPublicKey = Base64Url.Decode(challenge.PublicKey);
        if (!ValidPublicKeyForDevice(peerPublicKey, challenge.DeviceId, myDeviceId)) return;
        var nonceB = Base64Url.Decode(challenge.Nonce);
        if (nonceB.Length != 32) return;
        var expectedPairId = ComputePairId(myDiscoveryId, challenge.DiscoveryId);
        if (!string.Equals(challenge.PairId, expectedPairId, StringComparison.Ordinal)) return;

        var responderSignInput = CryptoCodec.LanSignInput("responder", expectedPairId, challenge.DeviceId, myDeviceId, nonceA, nonceB);
        if (!CryptoCodec.Verify(peerPublicKey, responderSignInput, Base64Url.Decode(challenge.Signature))) return;

        var initiatorSignInput = CryptoCodec.LanSignInput("initiator", expectedPairId, myDeviceId, challenge.DeviceId, nonceB, nonceA);
        var signatureA = identityProvider.Sign(_identityKeyName!, initiatorSignInput);
        await LanProtocol.WriteJsonAsync(stream, LanFrameType.AuthConfirm, new AuthConfirm(expectedPairId, Base64Url.Encode(signatureA)), cancellationToken);

        var acceptedFrame = await LanProtocol.ReadFrameAsync(stream, cancellationToken);
        if (acceptedFrame.Type != LanFrameType.AuthAccepted) return;
        var accepted = LanProtocol.Deserialize<AuthAccepted>(acceptedFrame.Payload);
        if (!accepted.Accepted) return;

        var sessionToken = CryptoCodec.LanSessionToken(expectedPairId, nonceA, nonceB);
        var localTrustTask = EvaluateTrustAsync(expectedPairId, challenge.DeviceId, challenge.DeviceName, challenge.DiscoveryId, peerPublicKey, nonceA, nonceB, cancellationToken);
        var remoteTrustTask = ReadTrustConfirmAsync(stream, expectedPairId, sessionToken, cancellationToken);

        var localTrusted = await localTrustTask;
        await LanProtocol.WriteJsonAsync(stream, LanFrameType.PairTrustConfirm, new PairTrustConfirm(expectedPairId, sessionToken, localTrusted), cancellationToken);
        var remoteTrusted = await remoteTrustTask;

        if (!localTrusted || !remoteTrusted)
        {
            if (!localTrusted) _ignoredDiscoveryIds[challenge.DiscoveryId] = DateTimeOffset.UtcNow + _options.IgnoreDuration;
            UpdateConnectedState();
            return;
        }

        await EstablishPairAsync(new LanPairSession(
            expectedPairId,
            sessionToken,
            challenge.DeviceId,
            challenge.DeviceName,
            challenge.DiscoveryId,
            peerPublicKey,
            peer.Host,
            challenge.Port));
    }

    private async Task HandleResponderAuthAsync(NetworkStream stream, AuthHello hello, string remoteIp, CancellationToken cancellationToken)
    {
        if (hello.Version != 2 ||
            hello.Platform is not ("windows" or "android") ||
            string.IsNullOrWhiteSpace(hello.DeviceName) ||
            hello.DeviceName.Length > 100 ||
            hello.DiscoveryId.Length != 16 ||
            !hello.DiscoveryId.All(Uri.IsHexDigit) ||
            hello.Port == 0 ||
            _pair is not null ||
            _ignoredDiscoveryIds.TryGetValue(hello.DiscoveryId, out var ignoreUntil) && ignoreUntil > DateTimeOffset.UtcNow)
        {
            await LanProtocol.WriteJsonAsync(stream, LanFrameType.AuthChallenge, new AuthChallenge(false, null, null, null, null, null, 0, null, null, null, "BUSY_OR_INVALID"), cancellationToken);
            return;
        }

        var peerPublicKey = Base64Url.Decode(hello.PublicKey);
        var myDeviceId = _localDeviceId!;
        if (!ValidPublicKeyForDevice(peerPublicKey, hello.DeviceId, myDeviceId))
        {
            await LanProtocol.WriteJsonAsync(stream, LanFrameType.AuthChallenge, new AuthChallenge(false, null, null, null, null, null, 0, null, null, null, "INVALID_KEY"), cancellationToken);
            return;
        }

        var nonceA = Base64Url.Decode(hello.Nonce);
        if (nonceA.Length != 32)
        {
            await LanProtocol.WriteJsonAsync(stream, LanFrameType.AuthChallenge, new AuthChallenge(false, null, null, null, null, null, 0, null, null, null, "INVALID_NONCE"), cancellationToken);
            return;
        }

        var myDiscoveryId = _discoveryId!;
        var myPublicKey = _localPublicKey!;
        var myName = settingsStore.Load().DeviceName;
        var pairId = ComputePairId(hello.DiscoveryId, myDiscoveryId);
        var nonceB = RandomNumberGenerator.GetBytes(32);
        var responderSignInput = CryptoCodec.LanSignInput("responder", pairId, myDeviceId, hello.DeviceId, nonceA, nonceB);
        var signatureB = identityProvider.Sign(_identityKeyName!, responderSignInput);

        await LanProtocol.WriteJsonAsync(
            stream,
            LanFrameType.AuthChallenge,
            new AuthChallenge(true, pairId, "windows", myDeviceId, myName, myDiscoveryId, _listenPort, Base64Url.Encode(myPublicKey), Base64Url.Encode(nonceB), Base64Url.Encode(signatureB)),
            cancellationToken);

        var confirmFrame = await LanProtocol.ReadFrameAsync(stream, cancellationToken);
        if (confirmFrame.Type != LanFrameType.AuthConfirm) return;
        var confirm = LanProtocol.Deserialize<AuthConfirm>(confirmFrame.Payload);
        var initiatorSignInput = CryptoCodec.LanSignInput("initiator", pairId, hello.DeviceId, myDeviceId, nonceB, nonceA);
        if (!string.Equals(confirm.PairId, pairId, StringComparison.Ordinal) ||
            !CryptoCodec.Verify(peerPublicKey, initiatorSignInput, Base64Url.Decode(confirm.Signature)))
        {
            await LanProtocol.WriteJsonAsync(stream, LanFrameType.AuthAccepted, new AuthAccepted(false, "INVALID_SIGNATURE"), cancellationToken);
            return;
        }

        await LanProtocol.WriteJsonAsync(stream, LanFrameType.AuthAccepted, new AuthAccepted(true), cancellationToken);

        var sessionToken = CryptoCodec.LanSessionToken(pairId, nonceA, nonceB);
        var localTrustTask = EvaluateTrustAsync(pairId, hello.DeviceId, hello.DeviceName, hello.DiscoveryId, peerPublicKey, nonceA, nonceB, cancellationToken);
        var remoteTrustTask = ReadTrustConfirmAsync(stream, pairId, sessionToken, cancellationToken);

        var localTrusted = await localTrustTask;
        await LanProtocol.WriteJsonAsync(stream, LanFrameType.PairTrustConfirm, new PairTrustConfirm(pairId, sessionToken, localTrusted), cancellationToken);
        var remoteTrusted = await remoteTrustTask;

        if (!localTrusted || !remoteTrusted)
        {
            if (!localTrusted) _ignoredDiscoveryIds[hello.DiscoveryId] = DateTimeOffset.UtcNow + _options.IgnoreDuration;
            UpdateConnectedState();
            return;
        }

        await EstablishPairAsync(new LanPairSession(
            pairId,
            sessionToken,
            hello.DeviceId,
            hello.DeviceName,
            hello.DiscoveryId,
            peerPublicKey,
            remoteIp,
            hello.Port));
    }

    private async Task<bool> EvaluateTrustAsync(
        string pairId,
        string peerDeviceId,
        string peerDeviceName,
        string peerDiscoveryId,
        byte[] peerPublicKey,
        byte[] nonceA,
        byte[] nonceB,
        CancellationToken cancellationToken)
    {
        var peerPubB64 = Base64Url.Encode(peerPublicKey);
        var settings = settingsStore.Load();
        var trusted = settings.TrustedLanPeers.Any(item =>
            string.Equals(item.DeviceId, peerDeviceId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(item.PublicKey, peerPubB64, StringComparison.Ordinal));
        if (trusted) return true;

        var code = CryptoCodec.LanConfirmationCode(pairId, _localPublicKey!, peerPublicKey, nonceA, nonceB);
        var shortFp = CryptoCodec.FormatShortFingerprint(CryptoCodec.PublicKeyFingerprint(peerPublicKey));
        var requestId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingConfirmations[requestId] = tcs;

        var request = new PairConfirmationRequest(
            requestId,
            TransferMode.TrustedLan,
            peerDeviceId,
            peerDeviceName,
            shortFp,
            code,
            DateTimeOffset.Now + _options.PairConfirmationTimeout);

        SetState(ConnectionState.AwaitingPairConfirmation, new Notice(NoticeCode.ConfirmNew, peerDeviceName));
        PairConfirmationRequired?.Invoke(request);

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_options.PairConfirmationTimeout);
            using var reg = timeout.Token.Register(() => tcs.TrySetResult(false));
            return await tcs.Task;
        }
        finally
        {
            _pendingConfirmations.TryRemove(requestId, out _);
            PairConfirmationCleared?.Invoke(requestId);
        }
    }

    private static async Task<bool> ReadTrustConfirmAsync(Stream stream, string pairId, string sessionToken, CancellationToken cancellationToken)
    {
        try
        {
            var frame = await LanProtocol.ReadFrameAsync(stream, cancellationToken);
            if (frame.Type != LanFrameType.PairTrustConfirm) return false;
            var confirm = LanProtocol.Deserialize<PairTrustConfirm>(frame.Payload);
            return confirm.Accepted &&
                   string.Equals(confirm.PairId, pairId, StringComparison.Ordinal) &&
                   CryptoCodec.FixedTimeEqualsAscii(confirm.SessionToken, sessionToken);
        }
        catch { return false; }
    }

    private async Task EstablishPairAsync(LanPairSession session)
    {
        await _stateGate.WaitAsync();
        try
        {
            if (_pair is not null) return;
            _pair = session;
            _lastPeerHeartbeat = DateTimeOffset.UtcNow;
            var pubB64 = Base64Url.Encode(session.PeerPublicKey);
            settingsStore.Update(current =>
            {
                var existing = current.TrustedLanPeers.FirstOrDefault(item => string.Equals(item.DeviceId, session.PeerDeviceId, StringComparison.OrdinalIgnoreCase));
                var addedAt = existing?.AddedAt ?? DateTimeOffset.Now;
                current.TrustedLanPeers.RemoveAll(item => string.Equals(item.DeviceId, session.PeerDeviceId, StringComparison.OrdinalIgnoreCase));
                current.TrustedLanPeers.Add(new TrustedLanPeer(session.PeerDeviceId, session.PeerName, pubB64, addedAt, DateTimeOffset.Now));
            });
            PeerChanged?.Invoke(ConnectedPeer);
            SetState(ConnectionState.Connected, new Notice(NoticeCode.LanConnected, session.PeerName));
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private async Task HandleDisconnectAsync(LanPairControl control, string remoteIp)
    {
        if (MatchesPair(control.PairId, control.SessionToken, remoteIp) &&
            string.Equals(control.DeviceId, _pair!.PeerDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            await ReleasePairAsync(NoticeCode.PeerDisconnected);
        }
    }

    private bool HandleText(LanTextMessage message, string remoteIp)
    {
        if (!MatchesPair(message.PairId, message.SessionToken, remoteIp)) return false;
        try
        {
            var bytes = FilePlanner.StrictUtf8.GetBytes(message.Text);
            if (bytes.Length is < 1 or > FilePlanner.MaxMessageBytes) return false;
            if (Crc32.Compute(bytes) != message.Crc32) return false;
            TextReceived?.Invoke(new ReceivedTextEvent(message.Text, DateTimeOffset.Now, _pair!.PeerName));
            return true;
        }
        catch { return false; }
    }

    private async Task<bool> HandleOfferAsync(LanTransferOffer offer, string remoteIp, CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken);
        StagingSink? sink = null;
        try
        {
            if (!MatchesPair(offer.PairId, offer.SessionToken, remoteIp) || _incoming is not null || _outgoingCts is not null)
                return false;
            FilePlanner.ValidateManifest(offer.Manifest, Mode);
            sink = new StagingSink(_settings!.InboxPath, offer.TransferId);
            sink.PreallocateFiles(offer.Manifest.Entries);
            var items = offer.Manifest.Entries
                .Where(item => item.Type == "file")
                .Select(item => new TransferItemInfo(Path.GetFileName(item.Path), item.Path, item.Type, item.Size))
                .ToArray();
            _incoming = new ReceiveContext(offer.TransferId, offer.Manifest, sink, items);
            sink = null;
            SetState(ConnectionState.Transferring, NoticeCode.ReceivingFiles);
            TransferStarted?.Invoke(TransferDirection.Receive, offer.TransferId, items);
            ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Receive, NoticeCode.Receiving, 0, offer.Manifest.TotalBytes, 0, offer.Manifest.TotalChunks));
            return true;
        }
        catch
        {
            sink?.Dispose();
            return false;
        }
        finally
        {
            _stateGate.Release();
        }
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
            ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Receive, NoticeCode.Receiving, context.CompletedBytes, context.Manifest.TotalBytes, context.CompletedCount, context.Manifest.TotalChunks));
            return true;
        }
        finally
        {
            context.Gate.Release();
        }
    }

    private async Task<bool> HandleFileCompleteAsync(LanFileComplete complete, CancellationToken cancellationToken)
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
            if (context.Checksums[entry.Path].GetCurrent() != complete.Crc32)
                context.IntegrityFailed = true;
            return true;
        }
        finally
        {
            context.Gate.Release();
        }
    }

    private async Task<bool> HandleTransferCompleteAsync(LanTransferComplete complete, string remoteIp, CancellationToken cancellationToken)
    {
        var context = _incoming;
        if (!MatchesPair(complete.PairId, complete.SessionToken, remoteIp) || context is null || context.TransferId != complete.TransferId)
            return false;

        await context.Gate.WaitAsync(cancellationToken);
        var ok = false;
        Notice message = NoticeCode.CrcFailed;
        var finalized = (IReadOnlyList<FinalizedItem>)[];
        try
        {
            var fileCount = context.Manifest.Entries.Count(item => item.Type == "file");
            if (!context.IntegrityFailed && context.CompletedCount == context.Manifest.TotalChunks && context.VerifiedFiles.Count == fileCount)
            {
                finalized = context.Sink.FinalizeToInbox(context.Manifest.TopLevel);
                ok = true;
                message = NoticeCode.Received;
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
            message = Notice.FromError(exception);
            return false;
        }
        finally
        {
            _incoming = null;
            context.Gate.Release();
            context.Dispose();
            TransferCompleted?.Invoke(new TransferCompletedEvent(TransferDirection.Receive, context.TransferId, ok, message, finalized, context.Items));
            UpdateConnectedState();
        }
    }

    private async Task AbortIncomingAsync(string transferId, Notice reason)
    {
        await _stateGate.WaitAsync();
        ReceiveContext? context;
        try
        {
            if (_incoming is null || _incoming.TransferId != transferId) return;
            context = _incoming;
            _incoming = null;
        }
        finally
        {
            _stateGate.Release();
        }

        await context.Gate.WaitAsync();
        try { context.Sink.Abort(); }
        finally
        {
            context.Gate.Release();
            context.Dispose();
        }
        TransferCompleted?.Invoke(new TransferCompletedEvent(TransferDirection.Receive, transferId, false, reason, [], context.Items));
        UpdateConnectedState();
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                if (_pair is not null && DateTimeOffset.UtcNow - _lastPeerHeartbeat > TimeSpan.FromSeconds(5))
                    await ReleasePairAsync(NoticeCode.SearchingAgain);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
        }
    }

    private async Task ReleasePairAsync(Notice detail)
    {
        await _stateGate.WaitAsync();
        var hadPair = _pair is not null;
        _pair = null;
        var incoming = _incoming;
        _incoming = null;
        _stateGate.Release();

        if (incoming is not null)
        {
            await incoming.Gate.WaitAsync();
            try { incoming.Sink.Abort(); }
            finally { incoming.Gate.Release(); incoming.Dispose(); }
            TransferCompleted?.Invoke(new TransferCompletedEvent(TransferDirection.Receive, incoming.TransferId, false, NoticeCode.Lost, [], incoming.Items));
        }

        if (hadPair) PeerChanged?.Invoke(null);
        if (_listener is not null) SetState(ConnectionState.WaitingForPeer, detail);
    }

    private void UpdateConnectedState()
    {
        if (!_started) return;
        if (_pair is { } p) SetState(ConnectionState.Connected, new Notice(NoticeCode.LanConnected, p.PeerName));
        else if (_listener is not null) SetState(ConnectionState.WaitingForPeer, NoticeCode.SearchingLan);
    }

    private bool MatchesPair(string pairId, string sessionToken, string remoteIp) =>
        _pair is { } p &&
        string.Equals(p.PairId, pairId, StringComparison.Ordinal) &&
        CryptoCodec.FixedTimeEqualsAscii(p.SessionToken, sessionToken) &&
        string.Equals(p.PeerIp, remoteIp, StringComparison.Ordinal);

    private static bool ValidPublicKeyForDevice(byte[] publicKey, string claimedDeviceId, string localDeviceId)
    {
        try
        {
            var computed = CryptoCodec.DeviceId(publicKey);
            return string.Equals(computed, claimedDeviceId, StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(computed, localDeviceId, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private void PruneIgnoredPeers()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _ignoredDiscoveryIds)
        {
            if (pair.Value <= now) _ignoredDiscoveryIds.TryRemove(pair.Key, out _);
        }
    }

    private void CancelPendingConfirmations()
    {
        foreach (var pair in _pendingConfirmations)
        {
            pair.Value.TrySetResult(false);
            PairConfirmationCleared?.Invoke(pair.Key);
        }
        _pendingConfirmations.Clear();
    }

    private async void OnNetworkChanged()
    {
        CancellationTokenSource change;
        lock (_changeLock)
        {
            if (!_started || _disposed) return;
            _pendingChange?.Cancel();
            _pendingChange = change = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        }
        try
        {
            await Task.Delay(500, change.Token);
            await _networkGate.WaitAsync(change.Token);
            try { await EvaluateNetworkAsync(change.Token); }
            finally { _networkGate.Release(); }
        }
        catch (OperationCanceledException) when (change.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!change.IsCancellationRequested) SetState(ConnectionState.Error, Notice.FromError(exception));
        }
        finally
        {
            lock (_changeLock)
            {
                if (_pendingChange == change) _pendingChange = null;
                change.Dispose();
            }
        }
    }

    private static string ComputePairId(string first, string second) =>
        string.CompareOrdinal(first, second) < 0 ? $"{first}-{second}" : $"{second}-{first}";

    private static async Task<LanProtocolReply> ReadReplyAsync(Stream stream, CancellationToken cancellationToken)
    {
        var frame = await LanProtocol.ReadFrameAsync(stream, cancellationToken);
        if (frame.Type != LanFrameType.Reply) throw new TransportException(NoticeCode.InvalidReply);
        return LanProtocol.Deserialize<LanProtocolReply>(frame.Payload);
    }

    private void SetState(ConnectionState state, Notice detail)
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
        _networkGate.Dispose();
        _stateGate.Dispose();
        _lifetime.Dispose();
    }

    private sealed record LanPairSession(
        string PairId,
        string SessionToken,
        string PeerDeviceId,
        string PeerName,
        string PeerDiscoveryId,
        byte[] PeerPublicKey,
        string PeerIp,
        ushort PeerPort);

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
