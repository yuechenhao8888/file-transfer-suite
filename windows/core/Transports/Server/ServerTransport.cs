using System.Collections.Concurrent;
using System.Security.Cryptography;
using FT.Windows.Core.Identity;
using FT.Windows.Core.Storage;

namespace FT.Windows.Core.Transports.Server;

// Event-driven E2EE server relay transport using explicit transfer.completed terminal confirmation.
public sealed class ServerTransport(UnifiedSettingsStore settingsStore, IIdentityKeyProvider identityProvider) : ITransferTransport
{
    private readonly SemaphoreSlim _transferGate = new(1, 1);
    private readonly object _receiveQueueSync = new();
    private readonly ConcurrentDictionary<string, byte> _ownSentTransferIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _terminalEvents = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _transferSignals = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifetime = new();

    private ServerApiClient? _api;
    private AppSettings? _settings;
    private CancellationTokenSource? _activeTransferCts;
    private string? _activeTransferId;
    private string? _pendingReceiveTransferId;
    private bool _receiveWorkerRunning;
    private bool _disposed;

    public TransferMode Mode => TransferMode.Server;
    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    public Notice StatusDetail { get; private set; } = NoticeCode.Disconnected;
    public PeerInfo? ConnectedPeer { get; private set; }
    public bool IsTransferring => _activeTransferCts is not null;

    public event Action<ConnectionState, Notice>? ConnectionStateChanged;
    public event Action<PeerInfo?>? PeerChanged;
    public event Action<TransferProgress>? ProgressChanged;
    public event Action<TransferDirection, string, IReadOnlyList<TransferItemInfo>>? TransferStarted;
    public event Action<TransferCompletedEvent>? TransferCompleted;
    public event Action<ReceivedTextEvent>? TextReceived;
    public event Action<PairConfirmationRequest>? PairConfirmationRequired { add { } remove { } }
    public event Action<string>? PairConfirmationCleared { add { } remove { } }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_api is not null) return;
        SetState(ConnectionState.Connecting, NoticeCode.ConnectingServer);
        var settings = settingsStore.Load();
        if (!settings.Server.HasEndpointConfig)
            throw new TransportException(NoticeCode.NoEndpoint);
        if (!settings.Server.IsAuthorized || !identityProvider.IsAvailable(settings.IdentityKeyName))
            throw new TransportException(NoticeCode.ServerUnauthorized);

        await Task.Run(() => StagingSink.CleanupStale(settings.InboxPath), cancellationToken);
        var api = new ServerApiClient(settings.Server.ServerUrl, settings.Server.ServerSpkiSha256);
        api.EventReceived += OnServerEvent;
        api.ConnectionLost += OnConnectionLost;
        try
        {
            await api.ConnectAsync(settings, identityProvider, cancellationToken);
            _api = api;
            _settings = settings;
            await api.SetRoleAsync("receive", cancellationToken);
            await RefreshPeerAsync(cancellationToken);
        }
        catch
        {
            api.EventReceived -= OnServerEvent;
            api.ConnectionLost -= OnConnectionLost;
            await api.DisposeAsync();
            SetState(ConnectionState.Error, NoticeCode.ServerConnectionFailed);
            throw;
        }
    }

    public async Task StopAsync()
    {
        lock (_receiveQueueSync) _pendingReceiveTransferId = null;
        CancelActiveLocal();
        var api = _api;
        _api = null;
        if (api is not null)
        {
            api.EventReceived -= OnServerEvent;
            api.ConnectionLost -= OnConnectionLost;
            await api.DisposeAsync();
        }
        ConnectedPeer = null;
        PeerChanged?.Invoke(null);
        SetState(ConnectionState.Disconnected, NoticeCode.ServerDisconnected);
    }

    public Task SendFilesAsync(IReadOnlyList<string> selectedPaths, CancellationToken cancellationToken)
    {
        var plan = FilePlanner.BuildFiles(selectedPaths);
        return SendPlanAsync(plan, cancellationToken);
    }

    public Task SendTextAsync(string text, CancellationToken cancellationToken)
    {
        var plan = FilePlanner.BuildText(text);
        return SendPlanAsync(plan, cancellationToken);
    }

    public async Task CancelCurrentTransferAsync()
    {
        var transferId = _activeTransferId;
        var cts = _activeTransferCts;
        cts?.Cancel();
        if (transferId is not null && _api is { IsConnected: true } api)
        {
            try { await api.DeleteTransferAsync(transferId, CancellationToken.None); }
            catch { }
        }
    }

    public Task RespondToPairConfirmationAsync(string requestId, bool accepted) => Task.CompletedTask;

    private async Task SendPlanAsync(TransferPlan plan, CancellationToken cancellationToken)
    {
        var api = _api ?? throw new TransportException(NoticeCode.NoServer);
        var settings = _settings ?? throw new TransportException(NoticeCode.NoServer);
        if (!await _transferGate.WaitAsync(0, cancellationToken))
            throw new TransportException(NoticeCode.Busy);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        _activeTransferCts = linked;
        string? transferId = null;
        var items = plan.Manifest.Entries
            .Where(item => item.Type == "file")
            .Select(item => new TransferItemInfo(Path.GetFileName(item.Path), item.Path, item.Type, item.Size))
            .ToArray();
        var isMessage = plan.Manifest.Version == 2;
        var completedOk = false;
        Notice completionMessage = NoticeCode.TransferFailed;
        try
        {
            SetState(ConnectionState.Transferring, isMessage ? NoticeCode.PreparingText : NoticeCode.PreparingFiles);
            await api.SetRoleAsync("send", linked.Token);
            var peer = await WaitForReceiverPeerAsync(api, settings, linked.Token);
            ValidatePeerCertificate(peer, settings);

            transferId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            _ownSentTransferIds[transferId] = 0;
            _activeTransferId = transferId;
            _terminalEvents.TryRemove(transferId, out _);
            var signal = GetOrCreateSignal(transferId);

            if (!isMessage) TransferStarted?.Invoke(TransferDirection.Send, transferId, items);

            var sessionNonce = RandomNumberGenerator.GetBytes(32);
            var noncePrefix = RandomNumberGenerator.GetBytes(8);
            using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var senderHandshake = CryptoCodec.CreateHandshake(
                "sender",
                settings.Server.DeviceId!,
                settings.Server.DeviceId!,
                peer.DeviceId,
                transferId,
                ephemeral.ExportSubjectPublicKeyInfo(),
                sessionNonce,
                noncePrefix,
                settings.Server.Certificate!,
                settings.Server.RootSignature!,
                identityProvider,
                settings.IdentityKeyName!);

            var totalChunks = plan.Manifest.TotalChunks;
            await api.CreateTransferAsync(
                new TransferCreateRequest(
                    transferId,
                    peer.DeviceId,
                    plan.Manifest.TotalBytes,
                    totalChunks,
                    Base64Url.Encode(CryptoCodec.Serialize(senderHandshake))),
                linked.Token);

            ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Send, NoticeCode.WaitingForChannel, 0, plan.Manifest.TotalBytes, 0, totalChunks));
            var transfer = await WaitForPeerHandshakeAsync(api, transferId, signal, linked.Token);
            var receiverHandshake = CryptoCodec.Deserialize<EndpointHandshake>(Base64Url.Decode(transfer.PeerHandshake!));
            CryptoCodec.ValidateHandshake(
                receiverHandshake,
                "receiver",
                peer.DeviceId,
                settings.Server.DeviceId!,
                peer.DeviceId,
                transferId,
                Base64Url.Decode(settings.Server.RootPublicKey!));
            if (receiverHandshake.SessionNonce != senderHandshake.SessionNonce || receiverHandshake.NoncePrefix != senderHandshake.NoncePrefix)
                throw new TransportException(NoticeCode.HandshakeMismatch);

            using var keys = CryptoCodec.DeriveTransferKeys(ephemeral, receiverHandshake, transferId, settings.Server.DeviceId!, peer.DeviceId);
            var manifestDoc = new ServerManifestDocument(plan.Manifest.Version, plan.Manifest.TopLevel, plan.Manifest.Entries);
            var encryptedManifest = CryptoCodec.EncryptBlob(keys.Manifest, CryptoCodec.Serialize(manifestDoc), CryptoCodec.BlobAad("manifest", transferId));
            await api.PutManifestAsync(transferId, encryptedManifest, linked.Token);

            long completedBytes = 0;
            var completedChunks = 0;
            if (isMessage)
            {
                var encrypted = CryptoCodec.EncryptChunk(
                    keys.Content,
                    noncePrefix,
                    transferId,
                    settings.Server.DeviceId!,
                    peer.DeviceId,
                    0,
                    plan.MessageBytes!,
                    totalChunks);
                await api.PutChunkAsync(transferId, 0, encrypted, linked.Token);
                completedBytes = plan.Manifest.TotalBytes;
                completedChunks = 1;
                ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Send, NoticeCode.TextUploaded, completedBytes, plan.Manifest.TotalBytes, completedChunks, totalChunks));
            }
            else
            {
                foreach (var file in plan.Files)
                {
                    await using var input = new FileStream(file.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    foreach (var chunk in plan.Chunks.Where(item => ReferenceEquals(item.File, file)))
                    {
                        ThrowIfTerminated(transferId);
                        var plaintext = new byte[chunk.Length];
                        await input.ReadExactlyAsync(plaintext, linked.Token);
                        var encrypted = CryptoCodec.EncryptChunk(
                            keys.Content,
                            noncePrefix,
                            transferId,
                            settings.Server.DeviceId!,
                            peer.DeviceId,
                            chunk.Index,
                            plaintext,
                            totalChunks);
                        await api.PutChunkAsync(transferId, chunk.Index, encrypted, linked.Token);
                        completedBytes += plaintext.Length;
                        completedChunks++;
                        ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Send, NoticeCode.Uploading, completedBytes, plan.Manifest.TotalBytes, completedChunks, totalChunks));
                    }
                    FilePlanner.VerifySourceUnchanged(input, file.Entry.Size);
                }
            }

            var commit = new CommitDocument(2, plan.Manifest.TotalBytes, totalChunks);
            await api.PutCommitAsync(
                transferId,
                CryptoCodec.EncryptBlob(keys.Commit, CryptoCodec.Serialize(commit), CryptoCodec.BlobAad("commit", transferId)),
                linked.Token);

            ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Send, NoticeCode.WaitingForVerification, plan.Manifest.TotalBytes, plan.Manifest.TotalBytes, totalChunks, totalChunks));
            await WaitForCompletedTerminalAsync(api.GetTransferAsync, transferId, signal, linked.Token);

            completedOk = true;
            completionMessage = isMessage ? NoticeCode.TextDelivered : NoticeCode.Sent;
            ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Send, completionMessage, plan.Manifest.TotalBytes, plan.Manifest.TotalBytes, totalChunks, totalChunks));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && transferId is not null && _terminalEvents.TryGetValue(transferId, out var terminal) && terminal != "transfer.completed")
        {
            var mapped = MapTerminalEvent(terminal);
            completionMessage = mapped.Notice;
            throw mapped;
        }
        catch (OperationCanceledException)
        {
            completionMessage = NoticeCode.TransferCancelled;
            if (transferId is not null) await TryDeleteTransferAsync(api, transferId);
            throw;
        }
        catch (Exception exception)
        {
            completionMessage = Notice.FromError(exception);
            if (transferId is not null && !_terminalEvents.ContainsKey(transferId))
                await TryDeleteTransferAsync(api, transferId);
            throw;
        }
        finally
        {
            if (transferId is not null)
            {
                _terminalEvents.TryRemove(transferId, out _);
                _ownSentTransferIds.TryRemove(transferId, out _);
                RemoveSignal(transferId);
            }
            _activeTransferId = null;
            _activeTransferCts = null;
            _transferGate.Release();
            if (transferId is not null && !isMessage)
                TransferCompleted?.Invoke(new TransferCompletedEvent(TransferDirection.Send, transferId, completedOk, completionMessage, [], items));
            await RestoreReceiveRoleIfIdleAsync();
            KickReceiveWorker();
        }
    }

    private void KickReceiveWorker()
    {
        if (_disposed || _api is null) return;
        lock (_receiveQueueSync)
        {
            if (_receiveWorkerRunning || _pendingReceiveTransferId is null) return;
            _receiveWorkerRunning = true;
        }
        _ = Task.Run(RunReceiveLoopAsync);
    }

    private async Task RunReceiveLoopAsync()
    {
        while (!_disposed && _api is not null)
        {
            string? nextTransferId;
            lock (_receiveQueueSync)
            {
                nextTransferId = _pendingReceiveTransferId;
                _pendingReceiveTransferId = null;
                if (nextTransferId is null)
                {
                    _receiveWorkerRunning = false;
                    return;
                }
            }
            if (_terminalEvents.TryGetValue(nextTransferId, out var terminal) && terminal != "transfer.completed")
                continue;
            await ReceiveTransferCoreAsync(nextTransferId);
        }
        lock (_receiveQueueSync) _receiveWorkerRunning = false;
    }

    private async Task ReceiveTransferCoreAsync(string transferId)
    {
        var api = _api;
        var settings = _settings;
        if (api is null || settings is null) return;

        try { await _transferGate.WaitAsync(_lifetime.Token); }
        catch (OperationCanceledException) { return; }

        if (_disposed || _api is null || (_terminalEvents.TryGetValue(transferId, out var alreadyTerminal) && alreadyTerminal != "transfer.completed"))
        {
            _transferGate.Release();
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _activeTransferCts = linked;
        _activeTransferId = transferId;
        var signal = GetOrCreateSignal(transferId);
        StagingSink? sink = null;
        var items = Array.Empty<TransferItemInfo>();
        var finalized = (IReadOnlyList<FinalizedItem>)[];
        ReceivedTextEvent? receivedTextEvent = null;
        var isMessage = false;
        var completedOk = false;
        Notice completionMessage = NoticeCode.ReceiveFailed;
        try
        {
            TransferResponse transfer;
            try { transfer = await api.GetTransferAsync(transferId, linked.Token); }
            catch (ApiException ex) when (ex.StatusCode is 404 or 410)
            {
                isMessage = true;
                return;
            }
            if (!string.Equals(transfer.ReceiverDeviceId, settings.Server.DeviceId, StringComparison.OrdinalIgnoreCase))
            {
                isMessage = true;
                return;
            }
            SetState(ConnectionState.Transferring, NoticeCode.ReceivingData);

            var senderHandshake = CryptoCodec.Deserialize<EndpointHandshake>(Base64Url.Decode(transfer.Handshake));
            CryptoCodec.ValidateHandshake(
                senderHandshake,
                "sender",
                transfer.SenderDeviceId,
                transfer.SenderDeviceId,
                settings.Server.DeviceId!,
                transferId,
                Base64Url.Decode(settings.Server.RootPublicKey!));

            var noncePrefix = Base64Url.Decode(senderHandshake.NoncePrefix);
            var sessionNonce = Base64Url.Decode(senderHandshake.SessionNonce);
            using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var responseHandshake = CryptoCodec.CreateHandshake(
                "receiver",
                settings.Server.DeviceId!,
                transfer.SenderDeviceId,
                settings.Server.DeviceId!,
                transferId,
                ephemeral.ExportSubjectPublicKeyInfo(),
                sessionNonce,
                noncePrefix,
                settings.Server.Certificate!,
                settings.Server.RootSignature!,
                identityProvider,
                settings.IdentityKeyName!);
            await api.PutPeerHandshakeAsync(transferId, CryptoCodec.Serialize(responseHandshake), linked.Token);
            using var keys = CryptoCodec.DeriveTransferKeys(ephemeral, senderHandshake, transferId, transfer.SenderDeviceId, settings.Server.DeviceId!);

            var encryptedManifest = await PollEventDrivenAsync(transferId, signal, ct => api.GetManifestAsync(transferId, ct), linked.Token);
            var manifestDoc = CryptoCodec.Deserialize<ServerManifestDocument>(
                CryptoCodec.DecryptBlob(keys.Manifest, encryptedManifest, CryptoCodec.BlobAad("manifest", transferId)));
            var manifest = new TransferManifest(manifestDoc.Version, manifestDoc.TopLevel, manifestDoc.Entries, transfer.TotalBytes, transfer.TotalChunks);
            FilePlanner.ValidateManifest(manifest);

            isMessage = manifest.Version == 2;
            if (isMessage)
            {
                var encrypted = await PollEventDrivenAsync(transferId, signal, ct => api.GetChunkAsync(transferId, 0, ct), linked.Token);
                var plaintext = CryptoCodec.DecryptChunk(
                    keys.Content,
                    noncePrefix,
                    transferId,
                    transfer.SenderDeviceId,
                    settings.Server.DeviceId!,
                    0,
                    encrypted,
                    checked((int)transfer.TotalBytes),
                    transfer.TotalChunks);
                var text = FilePlanner.DecodeStrictUtf8(plaintext);
                var encryptedCommit = await PollEventDrivenAsync(transferId, signal, ct => api.GetCommitAsync(transferId, ct), linked.Token);
                var commit = CryptoCodec.Deserialize<CommitDocument>(CryptoCodec.DecryptBlob(keys.Commit, encryptedCommit, CryptoCodec.BlobAad("commit", transferId)));
                if (commit.Version != 2 || commit.TotalBytes != transfer.TotalBytes || commit.TotalChunks != transfer.TotalChunks)
                    throw new TransportException(NoticeCode.TextIntegrity);
                await AcknowledgeWithSyncRetryAsync(api, transferId, linked.Token);
                completedOk = true;
                completionMessage = NoticeCode.ReceivedText;
                receivedTextEvent = new ReceivedTextEvent(text, DateTimeOffset.Now, ConnectedPeer?.DeviceName ?? transfer.SenderDeviceId);
                ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Receive, completionMessage, transfer.TotalBytes, transfer.TotalBytes, 1, 1));
                return;
            }

            items = manifest.Entries
                .Where(item => item.Type == "file")
                .Select(item => new TransferItemInfo(Path.GetFileName(item.Path), item.Path, item.Type, item.Size))
                .ToArray();
            TransferStarted?.Invoke(TransferDirection.Receive, transferId, items);
            sink = new StagingSink(settings.InboxPath, transferId);
            sink.PrepareDirectories(manifest.Entries);
            ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Receive, NoticeCode.PreparingDownload, 0, transfer.TotalBytes, 0, transfer.TotalChunks));

            long completedBytes = 0;
            var completedChunks = 0;
            foreach (var entry in manifest.Entries.Where(item => item.Type == "file").OrderBy(item => item.FirstChunk))
            {
                if (entry.ChunkCount == 0)
                {
                    sink.CreateEmptyFile(entry);
                    continue;
                }
                for (var part = 0; part < entry.ChunkCount; part++)
                {
                    var index = entry.FirstChunk + part;
                    var length = (int)Math.Min(FilePlanner.ChunkSize, entry.Size - (long)part * FilePlanner.ChunkSize);
                    var encrypted = await PollEventDrivenAsync(transferId, signal, ct => api.GetChunkAsync(transferId, index, ct), linked.Token);
                    var plaintext = CryptoCodec.DecryptChunk(
                        keys.Content,
                        noncePrefix,
                        transferId,
                        transfer.SenderDeviceId,
                        settings.Server.DeviceId!,
                        index,
                        encrypted,
                        length,
                        transfer.TotalChunks);
                    await sink.WriteFileChunkAsync(entry, plaintext, part == 0, part == entry.ChunkCount - 1, linked.Token);
                    completedBytes += plaintext.Length;
                    completedChunks++;
                    ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Receive, NoticeCode.Downloading, completedBytes, transfer.TotalBytes, completedChunks, transfer.TotalChunks));
                }
            }

            var fileCommitBytes = await PollEventDrivenAsync(transferId, signal, ct => api.GetCommitAsync(transferId, ct), linked.Token);
            var fileCommit = CryptoCodec.Deserialize<CommitDocument>(CryptoCodec.DecryptBlob(keys.Commit, fileCommitBytes, CryptoCodec.BlobAad("commit", transferId)));
            if (fileCommit.Version != 2 || fileCommit.TotalBytes != transfer.TotalBytes || fileCommit.TotalChunks != transfer.TotalChunks || completedBytes != transfer.TotalBytes || completedChunks != transfer.TotalChunks)
                throw new TransportException(NoticeCode.FileIntegrity);

            finalized = sink.FinalizeToInbox(manifest.TopLevel);
            await AcknowledgeWithSyncRetryAsync(api, transferId, linked.Token);
            completedOk = true;
            completionMessage = NoticeCode.Received;
            ProgressChanged?.Invoke(new TransferProgress(TransferDirection.Receive, completionMessage, transfer.TotalBytes, transfer.TotalBytes, transfer.TotalChunks, transfer.TotalChunks));
        }
        catch (OperationCanceledException)
        {
            completionMessage = NoticeCode.ReceiveCancelled;
            sink?.Abort();
            await TryDeleteTransferAsync(api, transferId);
        }
        catch (Exception exception)
        {
            completionMessage = Notice.FromError(exception);
            sink?.Abort();
            await TryDeleteTransferAsync(api, transferId);
        }
        finally
        {
            sink?.Dispose();
            RemoveSignal(transferId);
            _terminalEvents.TryRemove(transferId, out _);
            _activeTransferId = null;
            _activeTransferCts = null;
            _transferGate.Release();
            if (receivedTextEvent is not null)
                TextReceived?.Invoke(receivedTextEvent);
            if (!isMessage)
                TransferCompleted?.Invoke(new TransferCompletedEvent(TransferDirection.Receive, transferId, completedOk, completionMessage, finalized, items));
            await RestoreReceiveRoleIfIdleAsync();
        }
    }

    private async Task<PeerResponse> WaitForReceiverPeerAsync(ServerApiClient api, AppSettings settings, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var peer = await api.GetPeerAsync(cancellationToken);
            if (peer is not null && string.Equals(peer.Role, "receive", StringComparison.OrdinalIgnoreCase))
            {
                UpdatePeer(peer);
                return peer;
            }
            if (peer is not null && string.Equals(peer.Role, "send", StringComparison.OrdinalIgnoreCase) &&
                string.CompareOrdinal(settings.Server.DeviceId, peer.DeviceId) > 0)
            {
                throw new TransportException(NoticeCode.SendConflict);
            }
            await Task.Delay(500, cancellationToken);
        }
    }

    private async Task<TransferResponse> WaitForPeerHandshakeAsync(ServerApiClient api, string transferId, SemaphoreSlim signal, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfTerminated(transferId);
            var transfer = await api.GetTransferAsync(transferId, cancellationToken);
            if (!string.IsNullOrEmpty(transfer.PeerHandshake)) return transfer;
            await WaitSignalOrTimeoutAsync(signal, TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    internal async Task WaitForCompletedTerminalAsync(Func<string, CancellationToken, Task<TransferResponse>> getTransfer, string transferId, SemaphoreSlim signal, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_terminalEvents.TryGetValue(transferId, out var terminal))
            {
                if (terminal == "transfer.completed") return;
                throw MapTerminalEvent(terminal);
            }
            try
            {
                await getTransfer(transferId, cancellationToken);
            }
            catch (ApiException exception) when (exception.StatusCode == 410 && exception.Code == "TRANSFER_COMPLETED")
            {
                return;
            }
            catch (ApiException exception) when (exception.StatusCode == 404)
            {
                await Task.Delay(300, cancellationToken);
                if (_terminalEvents.TryGetValue(transferId, out var arrived))
                {
                    if (arrived == "transfer.completed") return;
                    throw MapTerminalEvent(arrived);
                }
                throw;
            }
            await WaitSignalOrTimeoutAsync(signal, TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    private async Task<T> PollEventDrivenAsync<T>(string transferId, SemaphoreSlim signal, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfTerminated(transferId);
            try
            {
                return await action(cancellationToken);
            }
            catch (ApiException exception) when (exception.StatusCode == 404 && exception.Code is "PAYLOAD_NOT_FOUND" or "COMMIT_NOT_FOUND")
            {
                await WaitSignalOrTimeoutAsync(signal, TimeSpan.FromSeconds(2), cancellationToken);
            }
        }
    }

    private static async Task WaitSignalOrTimeoutAsync(SemaphoreSlim signal, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try { await signal.WaitAsync(timeout, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
    }

    private void OnServerEvent(ServerEventMessage message)
    {
        var transferId = ExtractTransferId(message);
        switch (message.Type)
        {
            case "seat.peer_joined":
            case "seat.peer_left":
                _ = Task.Run(() => RefreshPeerAsync(_lifetime.Token));
                break;
            case "transfer.created":
                if (transferId is not null &&
                    _api is not null &&
                    !_ownSentTransferIds.ContainsKey(transferId) &&
                    !string.Equals(_activeTransferId, transferId, StringComparison.OrdinalIgnoreCase))
                {
                    lock (_receiveQueueSync)
                        _pendingReceiveTransferId = transferId;
                    KickReceiveWorker();
                }
                break;
            case "transfer.handshake":
            case "manifest.available":
            case "chunk.available":
            case "transfer.committed":
                if (transferId is not null) ReleaseSignal(transferId);
                break;
            case "transfer.completed":
            case "transfer.deleted":
            case "transfer.expired":
            case "transfer.replaced":
                if (transferId is not null)
                {
                    _terminalEvents[transferId] = message.Type;
                    if (message.Type != "transfer.completed")
                    {
                        lock (_receiveQueueSync)
                        {
                            if (string.Equals(_pendingReceiveTransferId, transferId, StringComparison.OrdinalIgnoreCase))
                                _pendingReceiveTransferId = null;
                        }
                    }
                    ReleaseSignal(transferId);
                    if (message.Type != "transfer.completed" &&
                        string.Equals(_activeTransferId, transferId, StringComparison.OrdinalIgnoreCase))
                    {
                        _activeTransferCts?.Cancel();
                    }
                }
                break;
        }
    }

    private void OnConnectionLost()
    {
        _activeTransferCts?.Cancel();
        ConnectedPeer = null;
        PeerChanged?.Invoke(null);
        SetState(ConnectionState.Error, NoticeCode.ServerLost);
    }

    private async Task RefreshPeerAsync(CancellationToken cancellationToken)
    {
        var api = _api;
        if (api is null || !api.IsConnected) return;
        try
        {
            var peer = await api.GetPeerAsync(cancellationToken);
            UpdatePeer(peer);
            if (!IsTransferring)
            {
                if (peer is null) SetState(ConnectionState.WaitingForPeer, NoticeCode.ServerWaiting);
                else SetState(ConnectionState.Connected, new Notice(NoticeCode.ServerPeer, peer.DeviceName));
            }
        }
        catch { }
    }

    private void UpdatePeer(PeerResponse? peer)
    {
        var next = peer is null ? null : new PeerInfo(peer.DeviceId, peer.DeviceName);
        if (Equals(ConnectedPeer, next)) return;
        ConnectedPeer = next;
        PeerChanged?.Invoke(next);
    }

    private async Task RestoreReceiveRoleIfIdleAsync()
    {
        if (_disposed || _api is not { IsConnected: true } api) return;
        lock (_receiveQueueSync)
        {
            if (_pendingReceiveTransferId is not null) return;
        }
        try
        {
            await api.SetRoleAsync("receive", CancellationToken.None);
            await RefreshPeerAsync(CancellationToken.None);
        }
        catch { }
    }

    private void ValidatePeerCertificate(PeerResponse peer, AppSettings settings) =>
        CryptoCodec.ValidateCertificate(
            peer.DeviceId,
            Base64Url.Decode(peer.Certificate),
            Base64Url.Decode(peer.RootSignature),
            Base64Url.Decode(settings.Server.RootPublicKey!));

    private void ThrowIfTerminated(string transferId)
    {
        if (_terminalEvents.TryGetValue(transferId, out var terminal) && terminal != "transfer.completed")
            throw MapTerminalEvent(terminal);
    }

    private static ApiException MapTerminalEvent(string eventType) => eventType switch
    {
        "transfer.expired" => new ApiException("TRANSFER_EXPIRED", 410),
        "transfer.replaced" => new ApiException("TRANSFER_REPLACED", 409),
        _ => new ApiException("TRANSFER_NOT_FOUND", 404)
    };

    private SemaphoreSlim GetOrCreateSignal(string transferId) =>
        _transferSignals.GetOrAdd(transferId, _ => new SemaphoreSlim(0, 1));

    private void ReleaseSignal(string transferId)
    {
        if (_transferSignals.TryGetValue(transferId, out var signal) && signal.CurrentCount == 0)
        {
            try { signal.Release(); } catch (SemaphoreFullException) { }
        }
    }

    private void RemoveSignal(string transferId)
    {
        if (string.IsNullOrEmpty(transferId)) return;
        if (_transferSignals.TryRemove(transferId, out var signal)) signal.Dispose();
    }

    private static string? ExtractTransferId(ServerEventMessage message) =>
        message.Data.ValueKind == System.Text.Json.JsonValueKind.Object &&
        message.Data.TryGetProperty("transferId", out var property) &&
        property.ValueKind == System.Text.Json.JsonValueKind.String
            ? property.GetString()
            : null;

    private static async Task AcknowledgeWithSyncRetryAsync(ServerApiClient api, string transferId, CancellationToken cancellationToken)
    {
        int[] delaysMs = [50, 100, 200, 400];
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await api.AcknowledgeAsync(transferId, cancellationToken);
                return;
            }
            catch (ApiException ex) when (ex.StatusCode == 409 && ex.Code == "TRANSFER_INCOMPLETE" && attempt < delaysMs.Length)
            {
                await Task.Delay(delaysMs[attempt], cancellationToken);
            }
        }
    }

    private static async Task TryDeleteTransferAsync(ServerApiClient api, string transferId)
    {
        try { await api.DeleteTransferAsync(transferId, CancellationToken.None); }
        catch { }
    }

    private void CancelActiveLocal()
    {
        try { _activeTransferCts?.Cancel(); } catch { }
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
        foreach (var signal in _transferSignals.Values) signal.Dispose();
        _transferSignals.Clear();
        _transferGate.Dispose();
        _lifetime.Dispose();
    }
}
