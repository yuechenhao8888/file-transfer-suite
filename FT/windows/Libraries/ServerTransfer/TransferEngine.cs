using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ServerTransfer.Windows;

public sealed class TransferEngine(ServerApi api, ClientSettings settings, IdentityKey identity)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public async Task<IReadOnlyList<string>> SendAsync(SendPlan plan, IProgress<TransferProgress>? progress, CancellationToken cancellationToken)
    {
        RequireAuthorized();
        await api.SetRoleAsync("send", cancellationToken);
        string? transferId = null;
        var totalChunks = plan.MessageBytes is null ? plan.Chunks.Count : 1;
        try
        {
            var peer = await WaitForPeerAsync("receive", cancellationToken);
            ValidatePeer(peer);
            transferId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var sessionNonce = RandomNumberGenerator.GetBytes(32);
            var noncePrefix = RandomNumberGenerator.GetBytes(8);
            using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var senderHandshake = CryptoCodec.CreateHandshake("sender", settings.DeviceId!, settings.DeviceId!, peer.DeviceId, transferId, ephemeral.ExportSubjectPublicKeyInfo(), sessionNonce, noncePrefix, settings.Certificate!, settings.RootSignature!, identity, settings.IdentityKeyName!);
            await api.CreateTransferAsync(new(transferId, peer.DeviceId, plan.TotalBytes, totalChunks, Base64Url.Encode(CryptoCodec.Serialize(senderHandshake))), cancellationToken);

            progress?.Report(new("等待接收设备建立加密通道", 0, plan.TotalBytes, 0, totalChunks));
            var transfer = await WaitForPeerHandshakeAsync(transferId, cancellationToken);
            var receiverHandshake = CryptoCodec.Deserialize<EndpointHandshake>(Base64Url.Decode(transfer.PeerHandshake!));
            CryptoCodec.ValidateHandshake(receiverHandshake, "receiver", peer.DeviceId, settings.DeviceId!, peer.DeviceId, transferId, Base64Url.Decode(settings.RootPublicKey!));
            if (receiverHandshake.SessionNonce != senderHandshake.SessionNonce || receiverHandshake.NoncePrefix != senderHandshake.NoncePrefix) throw new ClientException("接收设备握手与任务不一致。");
            using var keys = CryptoCodec.DeriveTransferKeys(ephemeral, receiverHandshake, transferId, settings.DeviceId!, peer.DeviceId);
            var encryptedManifest = CryptoCodec.EncryptBlob(keys.Manifest, plan.ManifestBytes, CryptoCodec.BlobAad("manifest", transferId));
            await api.PutManifestAsync(transferId, encryptedManifest, cancellationToken);
            var isMessage = plan.Manifest.Version == 2;
            long completedBytes = 0; var completedChunks = 0;
            if (isMessage)
            {
                var encrypted = CryptoCodec.EncryptChunk(keys.Content, noncePrefix, transferId, settings.DeviceId!, peer.DeviceId, 0, plan.MessageBytes!, totalChunks);
                await api.PutChunkAsync(transferId, 0, encrypted, cancellationToken);
                completedBytes = plan.TotalBytes;
                completedChunks = 1;
                progress?.Report(new("正在加密并发送文字", completedBytes, plan.TotalBytes, completedChunks, totalChunks));
            }
            foreach (var file in plan.Files)
            {
                await using var input = new FileStream(file.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
                foreach (var chunk in plan.Chunks.Where(item => ReferenceEquals(item.File, file)))
                {
                    var plaintext = new byte[chunk.Length];
                    await input.ReadExactlyAsync(plaintext, cancellationToken);
                    var encrypted = CryptoCodec.EncryptChunk(keys.Content, noncePrefix, transferId, settings.DeviceId!, peer.DeviceId, chunk.Index, plaintext, totalChunks);
                    await api.PutChunkAsync(transferId, chunk.Index, encrypted, cancellationToken);
                    completedBytes += plaintext.Length; completedChunks++;
                    progress?.Report(new("正在加密并上传", completedBytes, plan.TotalBytes, completedChunks, totalChunks));
                }
                if (input.Position != input.Length || input.Length != file.Entry.Size) throw new ClientException("发送过程中源文件发生了变化。");
            }
            var commit = new CommitDocument(2, plan.TotalBytes, totalChunks);
            await api.PutCommitAsync(transferId, CryptoCodec.EncryptBlob(keys.Commit, CryptoCodec.Serialize(commit), CryptoCodec.BlobAad("commit", transferId)), cancellationToken);
            progress?.Report(new("等待接收设备验证", plan.TotalBytes, plan.TotalBytes, totalChunks, totalChunks));
            await WaitUntilDeletedAsync(transferId, cancellationToken);
            progress?.Report(new("传输完成", plan.TotalBytes, plan.TotalBytes, totalChunks, totalChunks));
            return [];
        }
        catch (OperationCanceledException)
        {
            if (transferId is not null) await TryDeleteAsync(transferId);
            throw;
        }
        catch
        {
            if (transferId is not null) await TryDeleteAsync(transferId);
            throw;
        }
        finally { await TryClearRoleAsync(); }
    }

    public async Task<TransferReceiveResult> ReceiveAsync(string transferId, IProgress<TransferProgress>? progress, CancellationToken cancellationToken)
    {
        RequireAuthorized();
        await api.SetRoleAsync("receive", cancellationToken);
        string? temporary = null;
        try
        {
            var transfer = await api.GetTransferAsync(transferId, cancellationToken);
            if (transfer.ReceiverDeviceId != settings.DeviceId) throw new ClientException("传输任务不属于当前设备。");
            var senderHandshake = CryptoCodec.Deserialize<EndpointHandshake>(Base64Url.Decode(transfer.Handshake));
            CryptoCodec.ValidateHandshake(senderHandshake, "sender", transfer.SenderDeviceId, transfer.SenderDeviceId, settings.DeviceId!, transferId, Base64Url.Decode(settings.RootPublicKey!));
            var noncePrefix = Base64Url.Decode(senderHandshake.NoncePrefix);
            var sessionNonce = Base64Url.Decode(senderHandshake.SessionNonce);
            using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var response = CryptoCodec.CreateHandshake("receiver", settings.DeviceId!, transfer.SenderDeviceId, settings.DeviceId!, transferId, ephemeral.ExportSubjectPublicKeyInfo(), sessionNonce, noncePrefix, settings.Certificate!, settings.RootSignature!, identity, settings.IdentityKeyName!);
            await api.PutPeerHandshakeAsync(transferId, CryptoCodec.Serialize(response), cancellationToken);
            using var keys = CryptoCodec.DeriveTransferKeys(ephemeral, senderHandshake, transferId, transfer.SenderDeviceId, settings.DeviceId!);

            var encryptedManifest = await PollAsync(transferId, token => api.GetManifestAsync(transferId, token), cancellationToken);
            var manifestBytes = CryptoCodec.DecryptBlob(keys.Manifest, encryptedManifest, CryptoCodec.BlobAad("manifest", transferId));
            var manifest = CryptoCodec.Deserialize<ManifestDocument>(manifestBytes);
            FilePlanBuilder.ValidateReceivedManifest(manifest, transfer.TotalBytes, transfer.TotalChunks);
            var isMessage = manifest.Version == 2;
            string? receivedMessage = null;
            if (isMessage)
            {
                var encrypted = await PollAsync(transferId, token => api.GetChunkAsync(transferId, 0, token), cancellationToken);
                var plaintext = CryptoCodec.DecryptChunk(keys.Content, noncePrefix, transferId, transfer.SenderDeviceId, settings.DeviceId!, 0, encrypted, checked((int)transfer.TotalBytes), transfer.TotalChunks);
                try { receivedMessage = new UTF8Encoding(false, true).GetString(plaintext); }
                catch (DecoderFallbackException exception) { throw new ClientException("文字消息编码无效。", exception); }
                progress?.Report(new("正在接收文字", transfer.TotalBytes, transfer.TotalBytes, 1, 1));
            }
            else
            {
                if (string.IsNullOrWhiteSpace(settings.InboxPath)) throw new ClientException("请先设置固定收件目录。");
                Directory.CreateDirectory(settings.InboxPath);
                temporary = Path.Combine(settings.InboxPath, $".file-transfer-{transferId}.part");
                progress?.Report(new("准备接收", 0, transfer.TotalBytes, 0, transfer.TotalChunks, DisplayItems(manifest)));
                if (Directory.Exists(temporary)) Directory.Delete(temporary, true);
                Directory.CreateDirectory(temporary);
                foreach (var directory in manifest.Entries.Where(item => item.Type == "directory").OrderBy(item => item.Path.Count(character => character == '/')))
                    Directory.CreateDirectory(FilePlanBuilder.SafeDestination(temporary, directory.Path));
            }

            long completedBytes = isMessage ? transfer.TotalBytes : 0; var completedChunks = isMessage ? 1 : 0;
            foreach (var entry in manifest.Entries.Where(item => item.Type == "file").OrderBy(item => item.FirstChunk))
            {
                var destination = FilePlanBuilder.SafeDestination(temporary!, entry.Path); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    for (var offset = 0; offset < entry.ChunkCount; offset++)
                    {
                        var index = entry.FirstChunk + offset;
                        var length = (int)Math.Min(FilePlanBuilder.ChunkSize, entry.Size - (long)offset * FilePlanBuilder.ChunkSize);
                        var encrypted = await PollAsync(transferId, token => api.GetChunkAsync(transferId, index, token), cancellationToken);
                        var plaintext = CryptoCodec.DecryptChunk(keys.Content, noncePrefix, transferId, transfer.SenderDeviceId, settings.DeviceId!, index, encrypted, length, transfer.TotalChunks);
                        await output.WriteAsync(plaintext, cancellationToken);
                        completedBytes += plaintext.Length; completedChunks++;
                        progress?.Report(new("正在下载并验证", completedBytes, transfer.TotalBytes, completedChunks, transfer.TotalChunks));
                    }
                    await output.FlushAsync(cancellationToken);
                }
                File.SetLastWriteTimeUtc(destination, entry.LastModified.UtcDateTime);
            }

            var encryptedCommit = await PollAsync(transferId, token => api.GetCommitAsync(transferId, token), cancellationToken);
            var commit = CryptoCodec.Deserialize<CommitDocument>(CryptoCodec.DecryptBlob(keys.Commit, encryptedCommit, CryptoCodec.BlobAad("commit", transferId)));
            if (commit.Version != 2 || commit.TotalBytes != transfer.TotalBytes || commit.TotalChunks != transfer.TotalChunks || completedBytes != transfer.TotalBytes || completedChunks != transfer.TotalChunks)
                throw new ClientException("文件完整性验证失败。");

            var completed = isMessage ? [] : FinalizeReceive(temporary!, settings.InboxPath, manifest.TopLevel);
            await api.AcknowledgeAsync(transferId, cancellationToken);
            if (temporary is not null && Directory.Exists(temporary)) Directory.Delete(temporary, true);
            progress?.Report(new("传输完成", transfer.TotalBytes, transfer.TotalBytes, transfer.TotalChunks, transfer.TotalChunks));
            return new(completed, receivedMessage);
        }
        catch (OperationCanceledException)
        {
            await TryDeleteAsync(transferId);
            if (temporary is not null && Directory.Exists(temporary)) { try { Directory.Delete(temporary, true); } catch { } }
            throw;
        }
        catch
        {
            await TryDeleteAsync(transferId);
            if (temporary is not null && Directory.Exists(temporary)) { try { Directory.Delete(temporary, true); } catch { } }
            throw;
        }
        finally { await TryClearRoleAsync(); }
    }

    private void RequireAuthorized() { if (!settings.IsAuthorized) throw new ClientException("设备尚未授权。"); }
    private void ValidatePeer(PeerResponse peer) => CryptoCodec.ValidateCertificate(peer.DeviceId, Base64Url.Decode(peer.Certificate), Base64Url.Decode(peer.RootSignature), Base64Url.Decode(settings.RootPublicKey!));

    private async Task<PeerResponse> WaitForPeerAsync(string role, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var peer = await api.GetPeerAsync(cancellationToken);
            if (peer is not null && peer.Role == role) return peer;
            if (peer is not null && peer.Role == "send" && string.CompareOrdinal(settings.DeviceId, peer.DeviceId) > 0)
            {
                await api.SetRoleAsync("receive", cancellationToken);
                throw new ClientException("对方正在发送，已切换为接收");
            }
            await Task.Delay(500, cancellationToken);
        }
    }

    private async Task<TransferResponse> WaitForPeerHandshakeAsync(string id, CancellationToken cancellationToken)
    {
        while (true) { var transfer = await api.GetTransferAsync(id, cancellationToken); if (transfer.PeerHandshake is not null) return transfer; await Task.Delay(500, cancellationToken); }
    }

    private async Task WaitUntilDeletedAsync(string id, CancellationToken cancellationToken)
    {
        while (true)
        {
            try { await api.GetTransferAsync(id, cancellationToken); }
            catch (ApiException exception) when (exception.StatusCode == 404) { return; }
            await Task.Delay(1000, cancellationToken);
        }
    }

    private async Task<T> PollAsync<T>(string transferId, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var sync = new object();
        var listening = true;
        string? terminalCode = null;
        void OnEvent(ServerEventMessage message)
        {
            var code = message.Type switch { "transfer.deleted" => "TRANSFER_NOT_FOUND", "transfer.expired" => "TRANSFER_EXPIRED", "transfer.replaced" => "TRANSFER_REPLACED", _ => null };
            if (code is null || !message.Data.TryGetProperty("transferId", out var id) || id.GetString() != transferId) return;
            lock (sync)
            {
                if (!listening) return;
                terminalCode = code;
                waiting.Cancel();
            }
        }
        api.EventReceived += OnEvent;
        try
        {
            while (true)
            {
                waiting.Token.ThrowIfCancellationRequested();
                try { return await action(waiting.Token); }
                catch (ApiException exception) when (exception.StatusCode == 404 && exception.Code is "PAYLOAD_NOT_FOUND" or "COMMIT_NOT_FOUND")
                {
                    await Task.Delay(500, waiting.Token);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && terminalCode is not null)
        {
            throw new ApiException(terminalCode, terminalCode == "TRANSFER_EXPIRED" ? 410 : terminalCode == "TRANSFER_REPLACED" ? 409 : 404);
        }
        finally
        {
            lock (sync) listening = false;
            api.EventReceived -= OnEvent;
        }
    }

    private static IReadOnlyList<string> FinalizeReceive(string temporary, string inbox, IReadOnlyList<string> topLevel)
    {
        var result = new List<string>();
        foreach (var name in topLevel)
        {
            var source = FilePlanBuilder.SafeDestination(temporary, name);
            if (!File.Exists(source) && !Directory.Exists(source)) throw new ClientException("接收内容不完整。");
            var destination = AvailableDestination(inbox, name, Directory.Exists(source));
            if (Directory.Exists(source)) Directory.Move(source, destination); else File.Move(source, destination);
            result.Add(destination);
        }
        return result;
    }

    private static IReadOnlyList<TransferDisplayItem> DisplayItems(ManifestDocument manifest) =>
        manifest.Entries.Select(entry => new TransferDisplayItem(entry.Path, entry.Type, entry.Size)).ToArray();

    private static string AvailableDestination(string inbox, string name, bool directory)
    {
        var candidate = Path.Combine(inbox, name); if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        var baseName = directory ? name : Path.GetFileNameWithoutExtension(name); var extension = directory ? "" : Path.GetExtension(name);
        for (var i = 1; ; i++) { candidate = Path.Combine(inbox, $"{baseName} ({i}){extension}"); if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate; }
    }

    private async Task TryDeleteAsync(string id) { try { await api.DeleteTransferAsync(id, CancellationToken.None); } catch { } }
    private async Task TryClearRoleAsync() { try { if (api.IsConnected) await api.SetRoleAsync("none", CancellationToken.None); } catch { } }
}
