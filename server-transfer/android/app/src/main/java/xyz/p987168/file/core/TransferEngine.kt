package xyz.p987168.file.core

import android.content.Context
import android.net.Uri
import android.webkit.MimeTypeMap
import androidx.documentfile.provider.DocumentFile
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import java.io.InputStream
import kotlin.coroutines.coroutineContext

class TransferEngine(private val context: Context, private val api: ServerApi, private val settings: ClientSettings, private val identity: IdentityKeyStore) {
    suspend fun send(plan: SendPlan, progress: (TransferProgress) -> Unit) {
        requireAuthorized(); api.setRole("send")
        var transferId: String? = null
        try {
            val peer = waitForPeer("receive")
            CryptoCodec.validateCertificate(peer.deviceId, CryptoCodec.fromBase64Url(peer.certificate), CryptoCodec.fromBase64Url(peer.rootSignature), CryptoCodec.fromBase64Url(settings.rootPublicKey!!))
            transferId = CryptoCodec.random(16).joinToString("") { "%02x".format(it.toInt() and 0xff) }
            val sessionNonce = CryptoCodec.random(32); val noncePrefix = CryptoCodec.random(8); val ephemeral = CryptoCodec.newEphemeralKey()
            val senderHandshake = CryptoCodec.createHandshake("sender", settings.deviceId!!, settings.deviceId, peer.deviceId, transferId, ephemeral.public.encoded, sessionNonce, noncePrefix, settings, identity)
            api.createTransfer(TransferCreateRequest(transferId, peer.deviceId, plan.totalBytes, plan.totalChunks, CryptoCodec.base64Url(CryptoCodec.serialize(senderHandshake))))
            progress(TransferProgress("等待接收设备建立加密通道", 0, plan.totalBytes, 0, plan.totalChunks))
            val transfer = waitForPeerHandshake(transferId)
            val receiverHandshake = CryptoCodec.deserialize(CryptoCodec.fromBase64Url(transfer.peerHandshake!!), EndpointHandshake::class.java)
            CryptoCodec.validateHandshake(receiverHandshake, "receiver", peer.deviceId, settings.deviceId, peer.deviceId, transferId, CryptoCodec.fromBase64Url(settings.rootPublicKey))
            if (receiverHandshake.sessionNonce != senderHandshake.sessionNonce || receiverHandshake.noncePrefix != senderHandshake.noncePrefix) throw ClientException("接收设备握手与任务不一致。")
            val keys = CryptoCodec.deriveTransferKeys(ephemeral, receiverHandshake, transferId, settings.deviceId, peer.deviceId)
            api.putManifest(transferId, CryptoCodec.encryptBlob(keys.manifest, CryptoCodec.serialize(plan.manifest), CryptoCodec.blobAad("manifest", transferId)))
            var completedBytes = 0L; var completedChunks = 0
            if (plan.messageBytes != null) {
                api.putChunk(transferId, 0, CryptoCodec.encryptChunk(keys.content, noncePrefix, transferId, settings.deviceId, peer.deviceId, 0, plan.messageBytes, 1))
                completedBytes = plan.totalBytes; completedChunks = 1
                progress(TransferProgress("正在加密并发送文字", completedBytes, plan.totalBytes, 1, 1))
            } else {
                plan.files.forEach { file ->
                    context.contentResolver.openInputStream(file.uri).use { input ->
                        if (input == null) throw ClientException("无法读取源文件。")
                        repeat(file.entry.chunkCount) { offset ->
                            coroutineContext.ensureActive()
                            val length = minOf(SourcePlanner.CHUNK_SIZE.toLong(), file.entry.size - offset.toLong() * SourcePlanner.CHUNK_SIZE).toInt()
                            val plaintext = input.readExactly(length)
                            val index = file.entry.firstChunk + offset
                            api.putChunk(transferId, index, CryptoCodec.encryptChunk(keys.content, noncePrefix, transferId, settings.deviceId, peer.deviceId, index, plaintext, plan.totalChunks))
                            completedBytes += length; completedChunks++
                            progress(TransferProgress("正在加密并上传", completedBytes, plan.totalBytes, completedChunks, plan.totalChunks))
                        }
                        if (input.read() != -1) throw ClientException("发送过程中源文件发生了变化。")
                    }
                }
            }
            val commit = CommitDocument(2, plan.totalBytes, plan.totalChunks)
            api.putCommit(transferId, CryptoCodec.encryptBlob(keys.commit, CryptoCodec.serialize(commit), CryptoCodec.blobAad("commit", transferId)))
            progress(TransferProgress("等待接收设备验证", plan.totalBytes, plan.totalBytes, plan.totalChunks, plan.totalChunks))
            waitUntilDeleted(transferId)
            progress(TransferProgress("传输完成", plan.totalBytes, plan.totalBytes, plan.totalChunks, plan.totalChunks))
        } catch (e: Exception) {
            transferId?.let { runCatching { api.deleteTransfer(it) } }
            throw e
        } finally { runCatching { api.setRole("none") } }
    }

    suspend fun receive(transferId: String, progress: (TransferProgress) -> Unit): ReceiveResult {
        requireAuthorized(); api.setRole("receive")
        var sink: ReceiveSink? = null
        try {
            val transfer = api.getTransfer(transferId)
            if (transfer.receiverDeviceId != settings.deviceId) throw ClientException("传输任务不属于当前设备。")
            val sender = CryptoCodec.deserialize(CryptoCodec.fromBase64Url(transfer.handshake), EndpointHandshake::class.java)
            CryptoCodec.validateHandshake(sender, "sender", transfer.senderDeviceId, transfer.senderDeviceId, settings.deviceId!!, transferId, CryptoCodec.fromBase64Url(settings.rootPublicKey!!))
            val noncePrefix = CryptoCodec.fromBase64Url(sender.noncePrefix); val ephemeral = CryptoCodec.newEphemeralKey()
            val response = CryptoCodec.createHandshake("receiver", settings.deviceId, transfer.senderDeviceId, settings.deviceId, transferId, ephemeral.public.encoded, CryptoCodec.fromBase64Url(sender.sessionNonce), noncePrefix, settings, identity)
            api.putPeerHandshake(transferId, CryptoCodec.serialize(response))
            val keys = CryptoCodec.deriveTransferKeys(ephemeral, sender, transferId, transfer.senderDeviceId, settings.deviceId)
            val manifest = CryptoCodec.deserialize(CryptoCodec.decryptBlob(keys.manifest, poll { api.getManifest(transferId) }, CryptoCodec.blobAad("manifest", transferId)), ManifestDocument::class.java)
            SourcePlanner.validate(manifest, transfer.totalBytes, transfer.totalChunks)
            var completedBytes = 0L; var completedChunks = 0; var message: String? = null
            if (manifest.version == 2) {
                val encrypted = poll { api.getChunk(transferId, 0) }
                val bytes = CryptoCodec.decryptChunk(keys.content, noncePrefix, transferId, transfer.senderDeviceId, settings.deviceId, 0, encrypted, transfer.totalBytes.toInt(), 1)
                message = bytes.toString(Charsets.UTF_8)
                completedBytes = transfer.totalBytes; completedChunks = 1
                progress(TransferProgress("正在接收文字", completedBytes, transfer.totalBytes, 1, 1))
            } else {
                val tree = settings.inboxTreeUri?.let(Uri::parse) ?: throw ClientException("请先选择接收目录。")
                sink = ReceiveSink(context, tree, manifest)
                progress(TransferProgress("准备接收", 0, transfer.totalBytes, 0, transfer.totalChunks, manifest.entries.map { TransferListItem(it.path.substringAfterLast('/'), it.path, if (it.type == "file") it.size else null, "待接收", isDirectory = it.type == "directory") }))
                manifest.entries.filter { it.type == "file" }.sortedBy { it.firstChunk }.forEach { entry ->
                    sink.open(entry).use { output ->
                        repeat(entry.chunkCount) { offset ->
                            coroutineContext.ensureActive()
                            val index = entry.firstChunk + offset
                            val length = minOf(SourcePlanner.CHUNK_SIZE.toLong(), entry.size - offset.toLong() * SourcePlanner.CHUNK_SIZE).toInt()
                            val plaintext = CryptoCodec.decryptChunk(keys.content, noncePrefix, transferId, transfer.senderDeviceId, settings.deviceId, index, poll { api.getChunk(transferId, index) }, length, transfer.totalChunks)
                            output.write(plaintext); completedBytes += length; completedChunks++
                            progress(TransferProgress("正在下载并验证", completedBytes, transfer.totalBytes, completedChunks, transfer.totalChunks))
                        }
                    }
                }
            }
            val commit = CryptoCodec.deserialize(CryptoCodec.decryptBlob(keys.commit, poll { api.getCommit(transferId) }, CryptoCodec.blobAad("commit", transferId)), CommitDocument::class.java)
            if (commit.version != 2 || commit.totalBytes != transfer.totalBytes || commit.totalChunks != transfer.totalChunks || completedBytes != transfer.totalBytes || completedChunks != transfer.totalChunks) throw ClientException("文件完整性验证失败。")
            api.acknowledge(transferId)
            progress(TransferProgress("传输完成", transfer.totalBytes, transfer.totalBytes, transfer.totalChunks, transfer.totalChunks))
            return ReceiveResult(sink?.paths ?: emptyList(), message)
        } catch (e: Exception) {
            runCatching { api.deleteTransfer(transferId) }; sink?.deleteCreated(); throw e
        } finally { runCatching { api.setRole("none") } }
    }

    private suspend fun waitForPeer(role: String): PeerResponse { while (true) { coroutineContext.ensureActive(); api.getPeer()?.let { if (it.role == role) return it }; delay(500) } }
    private suspend fun waitForPeerHandshake(id: String): TransferResponse { while (true) { coroutineContext.ensureActive(); api.getTransfer(id).let { if (it.peerHandshake != null) return it }; delay(500) } }
    private suspend fun waitUntilDeleted(id: String) { while (true) { coroutineContext.ensureActive(); try { api.getTransfer(id) } catch (e: ApiException) { if (e.statusCode == 404) return else throw e }; delay(1000) } }
    private suspend fun <T> poll(action: () -> T): T { while (true) { coroutineContext.ensureActive(); try { return action() } catch (e: ApiException) { if (e.statusCode != 404) throw e; delay(500) } } }
    private fun requireAuthorized() { if (!settings.isAuthorized) throw ClientException("设备尚未授权。") }
    private fun InputStream.readExactly(length: Int): ByteArray { val result = ByteArray(length); var offset = 0; while (offset < length) { val read = read(result, offset, length - offset); if (read <= 0) throw ClientException("发送过程中源文件发生了变化。"); offset += read }; return result }
}

private class ReceiveSink(context: Context, treeUri: Uri, manifest: ManifestDocument) {
    private val resolver = context.contentResolver
    private val root = DocumentFile.fromTreeUri(context, treeUri) ?: throw ClientException("接收目录不可用。")
    private val createdTop = mutableListOf<DocumentFile>()
    private val documents = mutableMapOf<String, DocumentFile>()
    val paths = mutableListOf<String>()

    init {
        manifest.topLevel.forEach { top ->
            val entry = manifest.entries.first { it.path == top }
            val name = available(top)
            val document = if (entry.type == "directory") root.createDirectory(name) else root.createFile(mime(name), name)
            if (document == null) throw ClientException("无法创建接收文件。")
            createdTop += document; documents[top] = document; paths += name
        }
        manifest.entries.filter { it.type == "directory" && '/' in it.path }.sortedBy { it.path.count { c -> c == '/' } }.forEach { entry ->
            val parent = documents[entry.path.substringBeforeLast('/')] ?: throw ClientException("接收目录结构无效。")
            documents[entry.path] = parent.createDirectory(entry.path.substringAfterLast('/')) ?: throw ClientException("无法创建接收目录。")
        }
    }

    fun open(entry: ManifestEntry): java.io.OutputStream {
        val document = documents[entry.path] ?: run {
            val parentPath = entry.path.substringBeforeLast('/', "")
            val parent = if (parentPath.isEmpty()) root else documents[parentPath] ?: throw ClientException("接收目录结构无效。")
            val name = entry.path.substringAfterLast('/')
            parent.createFile(mime(name), name)?.also { documents[entry.path] = it } ?: throw ClientException("无法创建接收文件。")
        }
        return resolver.openOutputStream(document.uri, "wt") ?: throw ClientException("无法写入接收文件。")
    }

    fun deleteCreated() { createdTop.forEach { runCatching { it.delete() } } }
    private fun available(name: String): String { if (root.findFile(name) == null) return name; val base = name.substringBeforeLast('.', name); val extension = if ('.' in name) ".${name.substringAfterLast('.')}" else ""; var i = 1; while (root.findFile("$base ($i)$extension") != null) i++; return "$base ($i)$extension" }
    private fun mime(name: String) = MimeTypeMap.getSingleton().getMimeTypeFromExtension(name.substringAfterLast('.', "").lowercase()) ?: "application/octet-stream"
}
