package xyz.v987168.myapplication.core

import android.content.Context
import android.net.Uri
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.withTimeoutOrNull
import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.ServerSocket
import java.net.Socket
import java.time.Instant
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean
import java.util.zip.CRC32
import kotlin.random.Random

class DirectCoordinator(
    context: Context,
    private val settings: () -> DirectSettings,
    private val saveKnownDevice: (KnownDevice) -> Unit
) {
    private val app = context.applicationContext
    private val wifi = AndroidWifiDirectManager(app)
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val active = AtomicBoolean(false)
    private var server: ServerSocket? = null
    private var serverJob: Job? = null
    private var discoveryJob: Job? = null
    private var heartbeatJob: Job? = null
    private var currentPair: PairSession? = null
    private var pendingPair: PendingPair? = null
    private var pairReady: CompletableDeferred<PairSession>? = null
    private var hostSession: String? = null
    private var incoming: IncomingSession? = null
    private var incomingSocket: Socket? = null
    private var outgoingSocket: Socket? = null
    private var outgoing = false

    var onStatus: (String) -> Unit = {}
    var onNetworkStatus: (String) -> Unit = {}
    var onPair: (PairSession?) -> Unit = {}
    var onPairPrompt: (PairPrompt?) -> Unit = {}
    var onIncoming: (List<DirectEntry>) -> Unit = {}
    var onProgress: (TransferProgress) -> Unit = {}
    var onCompleted: (TransferResult) -> Unit = {}
    var onText: (String) -> Unit = {}
    var onIncomingActive: (Boolean) -> Unit = {}

    fun pair() = currentPair

    suspend fun start() {
        if (!active.compareAndSet(false, true)) return
        try {
            server = ServerSocket(DirectProtocol.PORT).also { it.reuseAddress = true }
            serverJob = scope.launch { acceptLoop(it = server!!) }
            discoveryJob = scope.launch { discoveryLoop() }
            onNetworkStatus("等待自动组网")
        } catch (exception: Exception) {
            active.set(false)
            throw DirectException("无法启动 Wi-Fi Direct 服务。", exception)
        }
    }

    suspend fun stop(reason: String) {
        if (!active.compareAndSet(true, false)) return
        cancelTransfers()
        discoveryJob?.cancelAndJoin()
        heartbeatJob?.cancelAndJoin()
        runCatching { sendDisconnect() }
        currentPair = null
        pendingPair = null
        pairReady?.cancel()
        pairReady = null
        hostSession = null
        wifi.release()
        server?.close()
        server = null
        serverJob?.cancelAndJoin()
        onPairPrompt(null)
        onPair(null)
        onNetworkStatus("已断开")
        onStatus(reason)
    }

    suspend fun destroy() {
        if (active.get()) stop("已关闭")
        wifi.close()
    }

    fun cancelTransfers() {
        runCatching { outgoingSocket?.close() }
        runCatching { incomingSocket?.close() }
        outgoingSocket = null
        incomingSocket = null
        outgoing = false
        incoming?.cancel()
        incoming = null
        onIncomingActive(false)
    }

    suspend fun confirmPendingPair() {
        val pending = pendingPair ?: throw DirectException("当前没有等待确认的设备。")
        pending.localConfirmed = true
        sendPairConfirmation(pending)
        completePendingPair()
    }

    suspend fun sendText(text: String) {
        val pair = currentPair ?: throw DirectException("尚未连接另一台设备。")
        val bytes = text.toByteArray(Charsets.UTF_8)
        if (text.isBlank() || bytes.size > SourcePlanner.MAX_MESSAGE_BYTES) throw DirectException("文字内容必须为 1 到 64 KiB。")
        val crc = CRC32().also { it.update(bytes) }.value
        val message = TextMessage(pair.pairId, pair.linkId, text, crc, PairAuthentication.tag("text", pair.pairId, pair.linkId, text, crc.toString()))
        socket(pair).use { socket ->
            val output = DataOutputStream(socket.getOutputStream())
            val input = DataInputStream(socket.getInputStream())
            DirectProtocol.writeJson(output, FrameType.TEXT, message)
            if (!reply(input).accepted) throw DirectException("对端未能接收文字。")
        }
    }

    suspend fun sendFiles(plan: SendPlan, progress: (TransferProgress) -> Unit) {
        val pair = currentPair ?: throw DirectException("尚未连接另一台设备。")
        if (outgoing || incoming != null) throw DirectException("当前已有传输任务。")
        outgoing = true
        val transferId = UUID.randomUUID().toString().replace("-", "")
        try {
            val socket = socket(pair)
            outgoingSocket = socket
            socket.use {
                val output = DataOutputStream(it.getOutputStream())
                val input = DataInputStream(it.getInputStream())
                val offer = TransferOffer(pair.pairId, pair.linkId, transferId, plan.manifest, PairAuthentication.tag("offer", pair.pairId, pair.linkId, transferId))
                DirectProtocol.writeJson(output, FrameType.TRANSFER_OFFER, offer)
                if (!reply(input).accepted) throw DirectException("对端当前无法接收文件。")
                val buffer = ByteArray(SourcePlanner.CHUNK_SIZE)
                var completedBytes = 0L
                var completedChunks = 0
                plan.files.forEach { file ->
                    val crc = CRC32()
                    app.contentResolver.openInputStream(file.uri).use { source ->
                        if (source == null) throw DirectException("无法读取所选文件。")
                        var remaining = file.entry.size
                        var index = file.entry.firstChunk
                        while (remaining > 0) {
                            val expected = minOf(buffer.size.toLong(), remaining).toInt()
                            var read = 0
                            while (read < expected) {
                                val count = source.read(buffer, read, expected - read)
                                if (count < 0) throw DirectException("读取文件时提前结束。")
                                read += count
                            }
                            crc.update(buffer, 0, expected)
                            DirectProtocol.writeChunk(output, index, buffer, expected)
                            remaining -= expected
                            index++
                            completedBytes += expected
                            completedChunks++
                            progress(TransferProgress("正在发送", completedBytes, plan.manifest.totalBytes, completedChunks, plan.manifest.totalChunks))
                        }
                    }
                    DirectProtocol.writeJson(output, FrameType.FILE_COMPLETE, FileComplete(transferId, file.entry.path, crc.value))
                }
                val complete = TransferComplete(pair.pairId, pair.linkId, transferId, PairAuthentication.tag("complete", pair.pairId, pair.linkId, transferId))
                DirectProtocol.writeJson(output, FrameType.TRANSFER_COMPLETE, complete)
                if (!reply(input).accepted) throw DirectException("文件 CRC32 完整性校验失败。")
                progress(TransferProgress("传输完成", plan.manifest.totalBytes, plan.manifest.totalBytes, plan.manifest.totalChunks, plan.manifest.totalChunks))
            }
        } finally {
            outgoingSocket = null
            outgoing = false
        }
    }

    private suspend fun discoveryLoop() {
        while (active.get() && scope.isActive) {
            try {
                if (currentPair != null) { delay(1000); continue }
                wifi.release()
                pendingPair = null
                pairReady = CompletableDeferred()
                hostSession = null
                onNetworkStatus("正在寻找附近设备")
                val link = wifi.tryJoin(localToken())
                if (link != null && link.peerToken != localToken()) runJoiner(link) else runHost()
            } catch (exception: Exception) {
                if (active.get()) onStatus("自动组网暂未成功：${exception.message ?: "未知错误"}")
            }
            if (active.get() && currentPair == null) delay(Random.nextLong(700, 2600))
        }
    }

    private suspend fun runHost() {
        val token = localToken()
        val profile = PairAuthentication.discoveryProfile(token)
        hostSession = UUID.randomUUID().toString().replace("-", "").take(8)
        onNetworkStatus("未发现设备，正在创建临时 Wi-Fi")
        wifi.createGroup(profile)
        onNetworkStatus("正在等待设备加入：${profile.ssid}")
        val timeout = Random.nextLong(35_000, 46_000)
        if (withTimeoutOrNull(timeout) { pairReady?.await() } == null && pendingPair != null) withTimeout(60_000) { pairReady?.await() }
    }

    private suspend fun runJoiner(link: NetworkLink) {
        onNetworkStatus("正在连接：DIRECT-FT-${link.peerToken}")
        val localToken = localToken()
        val hello = PairHello(1, settings().deviceId, settings().deviceName, localToken, link.peerToken, "", PairAuthentication.tag("hello", settings().deviceId, settings().deviceName, localToken, link.peerToken))
        wifi.socket(link.network, link.hostAddress, DirectProtocol.PORT).use { socket ->
            val output = DataOutputStream(socket.getOutputStream())
            val input = DataInputStream(socket.getInputStream())
            DirectProtocol.writeJson(output, FrameType.PAIR_HELLO, hello)
            val frame = DirectProtocol.readFrame(input)
            if (frame.type != FrameType.PAIR_WELCOME) throw DirectException("建网端没有返回配对结果。")
            val welcome = DirectProtocol.decode(frame, PairWelcome::class.java)
            if (!welcome.accepted || welcome.deviceId == null || welcome.deviceName == null || welcome.deviceToken != link.peerToken || welcome.linkId == null || welcome.authenticationTag == null) throw DirectException("建网端拒绝了配对。")
            if (PairAuthentication.deviceToken(welcome.deviceId) != welcome.deviceToken || !PairAuthentication.verify(welcome.authenticationTag, "welcome", welcome.deviceId, welcome.deviceName, welcome.deviceToken, localToken, welcome.linkId)) throw DirectException("建网端身份验证失败。")
            beginPendingPair(createSession(welcome.deviceId, welcome.deviceName, welcome.deviceToken, link.hostAddress, welcome.linkId, link.network))
        }
        withTimeout(60_000) { pairReady?.await() }
    }

    private suspend fun acceptLoop(it: ServerSocket) {
        while (active.get()) {
            try {
                val socket = it.accept().also(DirectProtocol::configure)
                scope.launch { handleSocket(socket) }
            } catch (_: Exception) { if (!active.get()) break }
        }
    }

    private suspend fun handleSocket(socket: Socket) {
        var transfer: IncomingSession? = null
        var transferFinished = false
        try {
            socket.use {
                val input = DataInputStream(it.getInputStream())
                val output = DataOutputStream(it.getOutputStream())
                val first = DirectProtocol.readFrame(input)
                when (first.type) {
                    FrameType.PAIR_HELLO -> DirectProtocol.writeJson(output, FrameType.PAIR_WELCOME, handlePairHello(DirectProtocol.decode(first, PairHello::class.java), it))
                    FrameType.PAIR_CONFIRM -> {
                        val result = handlePairConfirmation(DirectProtocol.decode(first, PairConfirmation::class.java))
                        DirectProtocol.writeJson(output, FrameType.REPLY, ProtocolReply(result.accepted, confirmed = result.localConfirmed))
                    }
                    FrameType.PING -> DirectProtocol.writeJson(output, FrameType.REPLY, ProtocolReply(validControl(DirectProtocol.decode(first, PairControl::class.java))))
                    FrameType.DISCONNECT -> if (validControl(DirectProtocol.decode(first, PairControl::class.java))) releaseLink("对端已断开")
                    FrameType.TEXT -> {
                        val accepted = handleText(DirectProtocol.decode(first, TextMessage::class.java))
                        DirectProtocol.writeJson(output, FrameType.REPLY, ProtocolReply(accepted, if (accepted) null else "INVALID"))
                    }
                    FrameType.TRANSFER_OFFER -> {
                        val offer = DirectProtocol.decode(first, TransferOffer::class.java)
                        transfer = beginIncoming(offer, it)
                        DirectProtocol.writeJson(output, FrameType.REPLY, ProtocolReply(transfer != null, if (transfer == null) "BUSY" else null))
                        val session = transfer ?: return
                        while (true) {
                            val frame = DirectProtocol.readFrame(input)
                            when (frame.type) {
                                FrameType.CHUNK -> {
                                    if (frame.payload.size < 4) throw DirectException("分块帧无效。")
                                    val index = java.nio.ByteBuffer.wrap(frame.payload, 0, 4).int
                                    val progress = session.writeChunk(index, frame.payload.copyOfRange(4, frame.payload.size))
                                    onProgress(progress)
                                }
                                FrameType.FILE_COMPLETE -> session.fileComplete(DirectProtocol.decode(frame, FileComplete::class.java))
                                FrameType.TRANSFER_COMPLETE -> {
                                    val complete = DirectProtocol.decode(frame, TransferComplete::class.java)
                                    if (!validTransfer(complete.pairId, complete.linkId, complete.transferId, complete.authenticationTag, "complete")) throw DirectException("传输完成认证失败。")
                                    val result = session.complete()
                                    transferFinished = true
                                    incoming = null
                                    incomingSocket = null
                                    onProgress(TransferProgress("接收完成", session.offer.manifest.totalBytes, session.offer.manifest.totalBytes, session.offer.manifest.totalChunks, session.offer.manifest.totalChunks))
                                    onCompleted(result)
                                    onIncomingActive(false)
                                    DirectProtocol.writeJson(output, FrameType.REPLY, ProtocolReply(true))
                                    return
                                }
                                else -> throw DirectException("传输帧无效。")
                            }
                        }
                    }
                }
            }
        } catch (_: Exception) {
        } finally {
            if (transfer != null && !transferFinished) {
                transfer.cancel()
                if (incoming === transfer) incoming = null
                if (incomingSocket === socket) incomingSocket = null
                onIncomingActive(false)
                onStatus("接收已中断")
            }
        }
    }

    private fun handlePairHello(hello: PairHello, socket: Socket): PairWelcome {
        val localToken = localToken()
        val sessionId = hostSession
        if (sessionId == null || currentPair != null || pendingPair != null || hello.version != 1 || hello.deviceToken == localToken || hello.expectedPeerToken != localToken) return PairWelcome(false, "BUSY")
        if (PairAuthentication.deviceToken(hello.deviceId) != hello.deviceToken || !PairAuthentication.verify(hello.authenticationTag, "hello", hello.deviceId, hello.deviceName, hello.deviceToken, hello.expectedPeerToken)) return PairWelcome(false, "AUTH")
        val linkId = PairAuthentication.discoveryLinkId(hello.deviceToken, localToken, sessionId)
        beginPendingPair(createSession(hello.deviceId, hello.deviceName, hello.deviceToken, socket.inetAddress, linkId, null))
        return PairWelcome(true, deviceId = settings().deviceId, deviceName = settings().deviceName, deviceToken = localToken, linkId = linkId, authenticationTag = PairAuthentication.tag("welcome", settings().deviceId, settings().deviceName, localToken, hello.deviceToken, linkId))
    }

    private fun handlePairConfirmation(value: PairConfirmation): PairConfirmationResult {
        val pending = pendingPair ?: return PairConfirmationResult(false, false)
        if (value.deviceId != pending.session.peerDeviceId || value.linkId != pending.session.linkId || !PairAuthentication.verify(value.authenticationTag, "confirm-pair", value.deviceId, value.linkId)) return PairConfirmationResult(false, false)
        pending.remoteConfirmed = true
        val local = pending.localConfirmed
        completePendingPair()
        return PairConfirmationResult(true, local)
    }

    private fun beginPendingPair(session: PairSession) {
        if (currentPair != null) return
        val trusted = settings().knownDevices.any { it.deviceId.equals(session.peerDeviceId, true) }
        pendingPair = PendingPair(session, trusted, false)
        onNetworkStatus(if (trusted) "正在恢复可信设备连接" else "等待双方确认配对")
        if (trusted) scope.launch { sendPairConfirmation(pendingPair ?: return@launch) }
        else onPairPrompt(PairPrompt(session.peerName, PairAuthentication.confirmationCode(session.linkId, settings().deviceId, session.peerDeviceId)))
    }

    private suspend fun sendPairConfirmation(pending: PendingPair) {
        val value = PairConfirmation(settings().deviceId, pending.session.linkId, PairAuthentication.tag("confirm-pair", settings().deviceId, pending.session.linkId))
        repeat(30) {
            if (pendingPair !== pending || currentPair != null) return
            try {
                socket(pending.session).use { socket ->
                    val output = DataOutputStream(socket.getOutputStream())
                    val input = DataInputStream(socket.getInputStream())
                    DirectProtocol.writeJson(output, FrameType.PAIR_CONFIRM, value)
                    val response = reply(input)
                    if (response.accepted) {
                        if (response.confirmed) { pending.remoteConfirmed = true; completePendingPair() }
                        return
                    }
                }
            } catch (_: Exception) { }
            delay(500)
        }
    }

    private fun completePendingPair() {
        val pending = pendingPair ?: return
        if (!pending.localConfirmed || !pending.remoteConfirmed) return
        pendingPair = null
        currentPair = pending.session
        saveKnownDevice(KnownDevice(pending.session.peerDeviceId, pending.session.peerName, Instant.now().toString()))
        onPairPrompt(null)
        onPair(pending.session)
        onNetworkStatus("Wi-Fi Direct 已连接")
        onStatus("可以发送文件或文字")
        pairReady?.complete(pending.session)
        heartbeatJob?.cancel()
        heartbeatJob = scope.launch { heartbeat(pending.session) }
    }

    private suspend fun heartbeat(session: PairSession) {
        var failures = 0
        while (active.get() && currentPair === session) {
            delay(2000)
            try {
                socket(session).use { socket ->
                    val output = DataOutputStream(socket.getOutputStream())
                    val input = DataInputStream(socket.getInputStream())
                    DirectProtocol.writeJson(output, FrameType.PING, control(session))
                    failures = if (reply(input).accepted) 0 else failures + 1
                }
            } catch (_: Exception) { failures++ }
            if (failures >= 3) { releaseLink("对端连接已断开"); return }
        }
    }

    private fun beginIncoming(offer: TransferOffer, socket: Socket): IncomingSession? {
        val inbox = settings().inboxTreeUri ?: return null
        if (incoming != null || outgoing || !validTransfer(offer.pairId, offer.linkId, offer.transferId, offer.authenticationTag, "offer")) return null
        return runCatching {
            IncomingSession(app, Uri.parse(inbox), offer).also {
                incoming = it
                incomingSocket = socket
                onIncomingActive(true)
                onIncoming(offer.manifest.entries)
                onProgress(TransferProgress("正在接收", 0, offer.manifest.totalBytes, 0, offer.manifest.totalChunks))
            }
        }.getOrNull()
    }

    private fun handleText(message: TextMessage): Boolean {
        val pair = currentPair ?: return false
        if (message.pairId != pair.pairId || message.linkId != pair.linkId || !PairAuthentication.verify(message.authenticationTag, "text", message.pairId, message.linkId, message.text, message.crc32.toString())) return false
        val bytes = message.text.toByteArray(Charsets.UTF_8)
        if (bytes.isEmpty() || bytes.size > SourcePlanner.MAX_MESSAGE_BYTES || CRC32().also { it.update(bytes) }.value != message.crc32) return false
        onText(message.text)
        return true
    }

    private suspend fun releaseLink(reason: String) {
        currentPair = null
        pendingPair = null
        pairReady?.cancel()
        pairReady = null
        cancelTransfers()
        wifi.release()
        onPairPrompt(null)
        onPair(null)
        onNetworkStatus("等待重新组网")
        onStatus(reason)
    }

    private fun sendDisconnect() {
        val pair = currentPair ?: return
        socket(pair).use { socket -> DirectProtocol.writeJson(DataOutputStream(socket.getOutputStream()), FrameType.DISCONNECT, control(pair)) }
    }

    private fun control(pair: PairSession) = PairControl(pair.pairId, pair.linkId, settings().deviceId, PairAuthentication.tag("control", pair.pairId, pair.linkId, settings().deviceId))
    private fun validControl(value: PairControl): Boolean = currentPair?.let { value.pairId == it.pairId && value.linkId == it.linkId && value.deviceId == it.peerDeviceId && PairAuthentication.verify(value.authenticationTag, "control", value.pairId, value.linkId, value.deviceId) } == true
    private fun validTransfer(pairId: String, linkId: String, transferId: String, tag: String, action: String): Boolean = currentPair?.let { pairId == it.pairId && linkId == it.linkId && PairAuthentication.verify(tag, action, pairId, linkId, transferId) } == true
    private fun createSession(deviceId: String, name: String, token: String, address: java.net.InetAddress, linkId: String, network: android.net.Network?) = PairSession(PairAuthentication.pairId(settings().deviceId, deviceId), linkId, deviceId, name, token, address, DirectProtocol.PORT, network)
    private fun localToken() = PairAuthentication.deviceToken(settings().deviceId)
    private fun socket(pair: PairSession) = wifi.socket(pair.network, pair.peerAddress, pair.peerPort)
    private fun reply(input: DataInputStream): ProtocolReply {
        val frame = DirectProtocol.readFrame(input)
        if (frame.type != FrameType.REPLY) throw DirectException("对端返回了无效响应。")
        return DirectProtocol.decode(frame, ProtocolReply::class.java)
    }

    private data class PendingPair(val session: PairSession, var localConfirmed: Boolean, var remoteConfirmed: Boolean)
}
