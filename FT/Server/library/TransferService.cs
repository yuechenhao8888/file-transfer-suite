namespace ServerTransfer.Server;

public sealed class TransferService(StateStore store, ServerOptions options, EventHub events, SeatManager seats)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<TransferResponse> CreateAsync(SessionContext sender, TransferCreateRequest request, CancellationToken cancellationToken)
    {
        if (sender.Role != DeviceRole.Send) throw ProtocolException.Conflict("ROLE_MISMATCH");
        ValidateTransferId(request.TransferId);
        AuthenticationService.ValidateDeviceId(request.ReceiverDeviceId);
        if (request.TotalBytes < 0 || request.TotalBytes > ServerOptions.MaxTransferBytes) throw ProtocolException.TooLarge("TRANSFER_TOO_LARGE");
        if (request.TotalChunks < 0 || (request.TotalBytes > 0 && request.TotalChunks == 0)) throw ProtocolException.BadRequest("INVALID_CHUNK_COUNT");
        var handshake = Base64Url.Decode(request.Handshake);
        if (handshake.Length is < 1 or > 65536) throw ProtocolException.BadRequest("INVALID_HANDSHAKE");
        var receiver = await seats.GetPeerAsync(sender.DeviceId, cancellationToken);
        if (receiver is null || receiver.DeviceId != request.ReceiverDeviceId || receiver.Role != DeviceRole.Receive)
            throw ProtocolException.Conflict("ROLE_MISMATCH");

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var old = await store.GetTransferAsync(cancellationToken);
            if (old is not null)
            {
                await DeleteCoreAsync(old, "transfer.replaced", cancellationToken);
            }
            var now = DateTimeOffset.UtcNow;
            var record = new TransferRecord(request.TransferId.ToLowerInvariant(), sender.DeviceId, request.ReceiverDeviceId.ToLowerInvariant(), request.TotalBytes, request.TotalChunks, handshake, null, now, now + options.TransferLifetime, "active", false, false, 0);
            Directory.CreateDirectory(TaskDirectory(record.TransferId));
            try { await store.InsertTransferAsync(record, cancellationToken); }
            catch
            {
                try { await DeleteDirectoryAsync(TaskDirectory(record.TransferId), CancellationToken.None); }
                catch (ProtocolException) { }
                throw;
            }
            events.PublishMany(new[] { record.SenderDeviceId, record.ReceiverDeviceId }, "transfer.created", new { transferId = record.TransferId, expiresAt = record.ExpiresAt });
            return ToResponse(record);
        }
        finally { _gate.Release(); }
    }

    public async Task<TransferResponse> GetForParticipantAsync(SessionContext session, string transferId, CancellationToken cancellationToken)
    {
        var transfer = await RequireAsync(session, transferId, cancellationToken);
        return ToResponse(transfer);
    }

    public async Task PutPeerHandshakeAsync(SessionContext session, string transferId, byte[] handshake, CancellationToken cancellationToken)
    {
        var transfer = await RequireAsync(session, transferId, cancellationToken);
        RequireReceiver(session, transfer);
        if (handshake.Length is < 1 or > 65536) throw ProtocolException.BadRequest("INVALID_HANDSHAKE");
        await _gate.WaitAsync(cancellationToken);
        try { await store.SetPeerHandshakeAsync(transfer.TransferId, handshake, cancellationToken); }
        finally { _gate.Release(); }
        events.Publish(transfer.SenderDeviceId, "transfer.handshake", new { transferId = transfer.TransferId });
    }

    public async Task PutManifestAsync(SessionContext session, string transferId, Stream source, CancellationToken cancellationToken)
    {
        var transfer = await RequireAsync(session, transferId, cancellationToken);
        RequireSender(session, transfer);
        await StoreBlobAsync(transfer, "manifest.bin", source, ServerOptions.MaxManifestBytes, "has_manifest", cancellationToken);
    }

    public async Task<Stream> OpenManifestAsync(SessionContext session, string transferId, CancellationToken cancellationToken)
    {
        var transfer = await RequireAsync(session, transferId, cancellationToken); RequireReceiver(session, transfer);
        return OpenBlob(transfer.TransferId, "manifest.bin");
    }

    public async Task PutChunkAsync(SessionContext session, string transferId, int index, Stream source, CancellationToken cancellationToken)
    {
        var transfer = await RequireAsync(session, transferId, cancellationToken); RequireSender(session, transfer);
        if (index < 0 || index >= transfer.TotalChunks) throw ProtocolException.BadRequest("INVALID_CHUNK_INDEX");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var path = Path.Combine(TaskDirectory(transfer.TransferId), $"chunk-{index:D10}.bin");
            var oldSize = File.Exists(path) ? new FileInfo(path).Length : 0;
            var size = await WriteAtomicAsync(path, source, ServerOptions.MaxChunkBytes, transfer.StoredBytes - oldSize, cancellationToken);
            await store.UpsertChunkAsync(transfer.TransferId, index, size, cancellationToken);
            events.Publish(transfer.ReceiverDeviceId, "chunk.available", new { transferId = transfer.TransferId, index });
        }
        finally { _gate.Release(); }
    }

    public async Task<Stream> OpenChunkAsync(SessionContext session, string transferId, int index, CancellationToken cancellationToken)
    {
        var transfer = await RequireAsync(session, transferId, cancellationToken); RequireReceiver(session, transfer);
        if (index < 0 || index >= transfer.TotalChunks) throw ProtocolException.BadRequest("INVALID_CHUNK_INDEX");
        return OpenBlob(transfer.TransferId, $"chunk-{index:D10}.bin");
    }

    public async Task PutCommitAsync(SessionContext session, string transferId, byte[] data, CancellationToken cancellationToken)
    {
        var transfer = await RequireAsync(session, transferId, cancellationToken); RequireSender(session, transfer);
        var indexes = await store.GetChunkIndexesAsync(transfer.TransferId, cancellationToken);
        if (!transfer.HasManifest || indexes.Count != transfer.TotalChunks) throw ProtocolException.Conflict("TRANSFER_INCOMPLETE");
        await using var source = new MemoryStream(data, false);
        await StoreBlobAsync(transfer, "commit.bin", source, ServerOptions.MaxCommitBytes, "has_commit", cancellationToken);
        events.Publish(transfer.ReceiverDeviceId, "transfer.committed", new { transferId = transfer.TransferId });
    }

    public async Task<byte[]> GetCommitAsync(SessionContext session, string transferId, CancellationToken cancellationToken)
    {
        var transfer = await RequireAsync(session, transferId, cancellationToken); RequireReceiver(session, transfer);
        var path = BlobPath(transfer.TransferId, "commit.bin");
        if (!File.Exists(path)) throw ProtocolException.NotFound("COMMIT_NOT_FOUND");
        return await File.ReadAllBytesAsync(path, cancellationToken);
    }

    public async Task AckAsync(SessionContext session, string transferId, bool verified, CancellationToken cancellationToken)
    {
        var transfer = await RequireAsync(session, transferId, cancellationToken); RequireReceiver(session, transfer);
        if (!verified || !transfer.HasCommit) throw ProtocolException.Conflict("TRANSFER_INCOMPLETE");
        await DeleteAsync(session, transferId, "transfer.deleted", cancellationToken);
    }

    public async Task DeleteAsync(SessionContext session, string transferId, string eventType, CancellationToken cancellationToken)
    {
        var transfer = await RequireAsync(session, transferId, cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try { await DeleteCoreAsync(transfer, eventType, cancellationToken); }
        finally { _gate.Release(); }
    }

    public async Task DeleteForDeviceAsync(string deviceId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var transfer = await store.GetTransferAsync(cancellationToken);
            if (transfer is not null && (transfer.SenderDeviceId == deviceId || transfer.ReceiverDeviceId == deviceId))
                await DeleteCoreAsync(transfer, "transfer.deleted", cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task ExpireAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var transfer = await store.GetTransferAsync(cancellationToken);
            if (transfer is not null && transfer.ExpiresAt <= DateTimeOffset.UtcNow)
                await DeleteCoreAsync(transfer, "transfer.expired", cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteAllAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try { var transfer = await store.GetTransferAsync(cancellationToken); if (transfer is not null) await DeleteCoreAsync(transfer, "transfer.deleted", cancellationToken); }
        finally { _gate.Release(); }
    }

    private async Task<TransferRecord> RequireAsync(SessionContext session, string transferId, CancellationToken cancellationToken)
    {
        ValidateTransferId(transferId);
        var transfer = await store.GetTransferAsync(cancellationToken);
        if (transfer is null || !string.Equals(transfer.TransferId, transferId, StringComparison.OrdinalIgnoreCase)) throw ProtocolException.NotFound("TRANSFER_NOT_FOUND");
        if (transfer.ExpiresAt <= DateTimeOffset.UtcNow) { await ExpireAsync(cancellationToken); throw new ProtocolException("TRANSFER_EXPIRED", 410); }
        if (session.DeviceId != transfer.SenderDeviceId && session.DeviceId != transfer.ReceiverDeviceId) throw ProtocolException.Forbidden();
        return transfer;
    }

    private async Task StoreBlobAsync(TransferRecord transfer, string fileName, Stream source, int maxBytes, string stateField, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var path = BlobPath(transfer.TransferId, fileName);
            var oldSize = File.Exists(path) ? new FileInfo(path).Length : 0;
            var size = await WriteAtomicAsync(path, source, maxBytes, transfer.StoredBytes - oldSize, cancellationToken);
            await store.SetBlobStateAsync(transfer.TransferId, stateField, size - oldSize, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    private async Task<long> WriteAtomicAsync(string destination, Stream source, int maximumBytes, long currentlyStored, CancellationToken cancellationToken)
    {
        EnsureStorage(currentlyStored, 0);
        var temporary = destination + ".upload-" + Guid.NewGuid().ToString("N");
        long written = 0;
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                var buffer = new byte[131072];
                while (true)
                {
                    var read = await source.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;
                    written += read;
                    if (written > maximumBytes) throw ProtocolException.TooLarge("PAYLOAD_TOO_LARGE");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
                await output.FlushAsync(cancellationToken);
            }
            EnsureStorage(currentlyStored, written);
            File.Move(temporary, destination, true);
            return written;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private void EnsureStorage(long currentlyStored, long incoming)
    {
        if (currentlyStored + incoming > ServerOptions.MaxStoredBytes) throw ProtocolException.InsufficientStorage();
        var root = Path.GetPathRoot(Path.GetFullPath(options.DataDirectory))!;
        var drive = new DriveInfo(root);
        if (drive.AvailableFreeSpace - incoming < ServerOptions.RequiredFreeBytes) throw ProtocolException.InsufficientStorage();
    }

    private async Task DeleteCoreAsync(TransferRecord transfer, string eventType, CancellationToken cancellationToken)
    {
        var directory = TaskDirectory(transfer.TransferId);
        await DeleteDirectoryAsync(directory, cancellationToken);
        if (Directory.Exists(directory)) throw new ProtocolException("DELETE_FAILED", 500);
        await store.DeleteTransferStateAsync(transfer.TransferId, cancellationToken);
        events.PublishMany(new[] { transfer.SenderDeviceId, transfer.ReceiverDeviceId }, eventType, new { transferId = transfer.TransferId });
    }

    private static void RequireSender(SessionContext session, TransferRecord transfer) { if (session.DeviceId != transfer.SenderDeviceId || session.Role != DeviceRole.Send) throw ProtocolException.Forbidden(); }
    private static void RequireReceiver(SessionContext session, TransferRecord transfer) { if (session.DeviceId != transfer.ReceiverDeviceId || session.Role != DeviceRole.Receive) throw ProtocolException.Forbidden(); }
    private static void ValidateTransferId(string value) { if (value.Length != 32 || !value.All(Uri.IsHexDigit)) throw ProtocolException.BadRequest("INVALID_TRANSFER_ID"); }
    private string TaskDirectory(string transferId) => Path.Combine(options.DataDirectory, transferId.ToLowerInvariant());
    private string BlobPath(string transferId, string name) => Path.Combine(TaskDirectory(transferId), name);
    private Stream OpenBlob(string transferId, string name) { var path = BlobPath(transferId, name); if (!File.Exists(path)) throw ProtocolException.NotFound("PAYLOAD_NOT_FOUND"); return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 131072, FileOptions.Asynchronous | FileOptions.SequentialScan); }

    private static async Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(path)) return;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { Directory.Delete(path, true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (IOException) when (attempt < 2) { await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt + 1)), cancellationToken); }
            catch (UnauthorizedAccessException) when (attempt < 2) { await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt + 1)), cancellationToken); }
            catch (IOException) { throw new ProtocolException("DELETE_FAILED", 500); }
            catch (UnauthorizedAccessException) { throw new ProtocolException("DELETE_FAILED", 500); }
        }
    }
    private static TransferResponse ToResponse(TransferRecord t) => new(t.TransferId, t.SenderDeviceId, t.ReceiverDeviceId, t.TotalBytes, t.TotalChunks, t.CreatedAt, t.ExpiresAt, Base64Url.Encode(t.Handshake), t.PeerHandshake is null ? null : Base64Url.Encode(t.PeerHandshake), t.State);
}
