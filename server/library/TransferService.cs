using System.Collections.Concurrent;

namespace ServerTransfer.Server;

public sealed class TransferService(StateStore store, ServerOptions options, EventHub events, SeatManager seats)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _activeUploads = new(StringComparer.Ordinal);
    private long _transferGeneration;
    private readonly List<TerminalRecord> _terminals = [];
    private sealed record TerminalRecord(string TransferId, string SenderDeviceId, string ReceiverDeviceId, string EventType, DateTimeOffset EndedAt);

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
            var generation = seats.GetTransferGeneration(sender, receiver);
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
            _transferGeneration = generation;
            _terminals.RemoveAll(item => item.TransferId == record.TransferId);
            events.PublishMany(new[] { record.SenderDeviceId, record.ReceiverDeviceId }, "transfer.created", new { transferId = record.TransferId, expiresAt = record.ExpiresAt });
            return ToResponse(record);
        }
        finally { _gate.Release(); }
    }

    public async Task<TransferResponse> GetForParticipantAsync(SessionContext session, string transferId, CancellationToken cancellationToken)
    {
        ValidateTransferId(transferId);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            PruneTerminals();
            var terminal = _terminals.Find(item => string.Equals(item.TransferId, transferId, StringComparison.OrdinalIgnoreCase));
            if (terminal is not null)
            {
                if (session.DeviceId != terminal.SenderDeviceId && session.DeviceId != terminal.ReceiverDeviceId)
                    throw ProtocolException.NotFound("TRANSFER_NOT_FOUND");
                throw new ProtocolException(terminal.EventType switch
                {
                    "transfer.completed" => "TRANSFER_COMPLETED",
                    "transfer.expired" => "TRANSFER_EXPIRED",
                    "transfer.replaced" => "TRANSFER_REPLACED",
                    _ => "TRANSFER_DELETED"
                }, 410);
            }
            var transfer = await RequireLockedAsync(transferId, cancellationToken);
            if (session.DeviceId != transfer.SenderDeviceId && session.DeviceId != transfer.ReceiverDeviceId)
                throw ProtocolException.Forbidden();
            return ToResponse(transfer);
        }
        finally { _gate.Release(); }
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
        await StoreBlobAsync(session, transfer, "manifest.bin", source, ServerOptions.MaxManifestBytes, "has_manifest", true, "manifest.available", null, cancellationToken);
    }

    public async Task<Stream> OpenManifestAsync(SessionContext session, string transferId, CancellationToken cancellationToken)
    {
        var transfer = await RequireAsync(session, transferId, cancellationToken); RequireReceiver(session, transfer);
        return OpenBlob(transfer.TransferId, "manifest.bin");
    }

    public async Task PutChunkAsync(SessionContext session, string transferId, int index, Stream source, CancellationToken cancellationToken)
    {
        var initial = await RequireAsync(session, transferId, cancellationToken);
        RequireSender(session, initial);
        if (index < 0 || index >= initial.TotalChunks) throw ProtocolException.BadRequest("INVALID_CHUNK_INDEX");
        EnsureStorage(initial.StoredBytes, 0);
        var (temporary, size) = await WriteTempFileAsync(source, ServerOptions.MaxChunkBytes, cancellationToken);
        try
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                var current = await RequireLockedAsync(initial.TransferId, cancellationToken);
                RequireSender(session, current);
                if (index < 0 || index >= current.TotalChunks) throw ProtocolException.BadRequest("INVALID_CHUNK_INDEX");
                var path = Path.Combine(TaskDirectory(current.TransferId), $"chunk-{index:D10}.bin");
                var oldSize = File.Exists(path) ? new FileInfo(path).Length : 0;
                EnsureStorage(current.StoredBytes - oldSize + size, 0);
                File.Move(temporary, path, true);
                await store.UpsertChunkAsync(current.TransferId, index, size, cancellationToken);
                events.Publish(current.ReceiverDeviceId, "chunk.available", new { transferId = current.TransferId, index });
            }
            finally { _gate.Release(); }
        }
        finally
        {
            _activeUploads.TryRemove(temporary, out _);
            TryDeleteFile(temporary);
        }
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
        await StoreBlobAsync(
            session,
            transfer,
            "commit.bin",
            source,
            ServerOptions.MaxCommitBytes,
            "has_commit",
            true,
            "transfer.committed",
            async (lockedTransfer, ct) =>
            {
                var lockedIndexes = await store.GetChunkIndexesAsync(lockedTransfer.TransferId, ct);
                if (!lockedTransfer.HasManifest || lockedIndexes.Count != lockedTransfer.TotalChunks)
                    throw ProtocolException.Conflict("TRANSFER_INCOMPLETE");
            },
            cancellationToken);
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
        await DeleteAsync(session, transferId, "transfer.completed", cancellationToken);
    }

    public async Task DeleteAsync(SessionContext session, string transferId, string eventType, CancellationToken cancellationToken)
    {
        var transfer = await RequireAsync(session, transferId, cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var current = await RequireLockedAsync(transfer.TransferId, cancellationToken);
            if (session.DeviceId != current.SenderDeviceId && session.DeviceId != current.ReceiverDeviceId) throw ProtocolException.Forbidden();
            await DeleteCoreAsync(current, eventType, cancellationToken);
        }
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
            PruneTerminals();
            var transfer = await store.GetTransferAsync(cancellationToken);
            if (transfer is not null && transfer.ExpiresAt <= DateTimeOffset.UtcNow)
                await DeleteCoreAsync(transfer, "transfer.expired", cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public Task DeleteAllAsync(CancellationToken cancellationToken) => DeleteVacatedAsync(long.MaxValue, cancellationToken);

    internal async Task DeleteVacatedAsync(long generation, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_transferGeneration > generation) return;
            var transfer = await store.GetTransferAsync(cancellationToken);
            if (transfer is not null) await DeleteCoreAsync(transfer, "transfer.deleted", cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public void CleanupOrphanUploads(bool ignoreAge = false)
    {
        var directory = UploadsDirectory();
        if (!Directory.Exists(directory)) return;
        var cutoff = DateTime.UtcNow.AddMinutes(-10);
        foreach (var file in Directory.EnumerateFiles(directory, "*.upload"))
        {
            if (_activeUploads.ContainsKey(file)) continue;
            try
            {
                if (ignoreAge || File.GetLastWriteTimeUtc(file) < cutoff)
                    File.Delete(file);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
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

    private async Task<TransferRecord> RequireLockedAsync(string transferId, CancellationToken cancellationToken)
    {
        var current = await store.GetTransferAsync(cancellationToken);
        if (current is null || !string.Equals(current.TransferId, transferId, StringComparison.OrdinalIgnoreCase))
            throw ProtocolException.NotFound("TRANSFER_NOT_FOUND");
        if (current.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            await DeleteCoreAsync(current, "transfer.expired", cancellationToken);
            throw new ProtocolException("TRANSFER_EXPIRED", 410);
        }
        return current;
    }

    private async Task StoreBlobAsync(
        SessionContext session,
        TransferRecord initial,
        string fileName,
        Stream source,
        int maxBytes,
        string stateField,
        bool senderOnly,
        string? eventType,
        Func<TransferRecord, CancellationToken, Task>? validateLocked,
        CancellationToken cancellationToken)
    {
        EnsureStorage(initial.StoredBytes, 0);
        var (temporary, size) = await WriteTempFileAsync(source, maxBytes, cancellationToken);
        try
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                var current = await RequireLockedAsync(initial.TransferId, cancellationToken);
                if (senderOnly) RequireSender(session, current);
                if (validateLocked is not null) await validateLocked(current, cancellationToken);
                var path = BlobPath(current.TransferId, fileName);
                var oldSize = File.Exists(path) ? new FileInfo(path).Length : 0;
                EnsureStorage(current.StoredBytes - oldSize + size, 0);
                File.Move(temporary, path, true);
                await store.SetBlobStateAsync(current.TransferId, stateField, size - oldSize, cancellationToken);
                if (eventType is not null)
                    events.Publish(current.ReceiverDeviceId, eventType, new { transferId = current.TransferId });
            }
            finally { _gate.Release(); }
        }
        finally
        {
            _activeUploads.TryRemove(temporary, out _);
            TryDeleteFile(temporary);
        }
    }

    private async Task<(string TemporaryPath, long Written)> WriteTempFileAsync(Stream source, int maximumBytes, CancellationToken cancellationToken)
    {
        var uploadsDirectory = UploadsDirectory();
        Directory.CreateDirectory(uploadsDirectory);
        var temporary = Path.Combine(uploadsDirectory, Guid.NewGuid().ToString("N") + ".upload");
        _activeUploads[temporary] = 0;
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
            return (temporary, written);
        }
        catch
        {
            _activeUploads.TryRemove(temporary, out _);
            TryDeleteFile(temporary);
            throw;
        }
    }

    private void EnsureStorage(long projectedStoredBytes, long additionalDiskBytes)
    {
        if (projectedStoredBytes > ServerOptions.MaxStoredBytes) throw ProtocolException.InsufficientStorage();
        var root = Path.GetPathRoot(Path.GetFullPath(options.DataDirectory))!;
        var drive = new DriveInfo(root);
        if (drive.AvailableFreeSpace - additionalDiskBytes < ServerOptions.RequiredFreeBytes) throw ProtocolException.InsufficientStorage();
    }

    private async Task DeleteCoreAsync(TransferRecord transfer, string eventType, CancellationToken cancellationToken)
    {
        var directory = TaskDirectory(transfer.TransferId);
        await DeleteDirectoryAsync(directory, cancellationToken);
        if (Directory.Exists(directory)) throw new ProtocolException("DELETE_FAILED", 500);
        await store.DeleteTransferStateAsync(transfer.TransferId, cancellationToken);
        PruneTerminals();
        if (_terminals.Count == 64) _terminals.RemoveAt(0);
        _terminals.Add(new(transfer.TransferId, transfer.SenderDeviceId, transfer.ReceiverDeviceId, eventType, DateTimeOffset.UtcNow));
        events.PublishMany(new[] { transfer.SenderDeviceId, transfer.ReceiverDeviceId }, eventType, new { transferId = transfer.TransferId });
    }

    private void PruneTerminals()
    {
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-60);
        _terminals.RemoveAll(item => item.EndedAt <= cutoff);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void RequireSender(SessionContext session, TransferRecord transfer) { if (session.DeviceId != transfer.SenderDeviceId || session.Role != DeviceRole.Send) throw ProtocolException.Forbidden(); }
    private static void RequireReceiver(SessionContext session, TransferRecord transfer) { if (session.DeviceId != transfer.ReceiverDeviceId || session.Role != DeviceRole.Receive) throw ProtocolException.Forbidden(); }
    private static void ValidateTransferId(string value) { if (value.Length != 32 || !value.All(Uri.IsHexDigit)) throw ProtocolException.BadRequest("INVALID_TRANSFER_ID"); }
    private string UploadsDirectory() => Path.Combine(options.DataDirectory, ".uploads");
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
