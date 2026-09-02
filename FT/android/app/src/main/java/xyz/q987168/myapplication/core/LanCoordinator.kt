package xyz.q987168.myapplication.core

import android.content.Context
import android.net.ConnectivityManager
import android.net.Uri
import android.net.wifi.WifiManager
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.EOFException
import java.io.InputStream
import java.net.DatagramPacket
import java.net.InetAddress
import java.net.Inet4Address
import java.net.InetSocketAddress
import java.net.MulticastSocket
import java.net.NetworkInterface
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketException
import java.time.Instant
import java.util.Collections
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean
import java.util.zip.CRC32

class LanCoordinator(private val context: Context, private val settings: () -> LanSettings) {
    var onStatus: (String) -> Unit = {}
    var onPair: (PairSession?) -> Unit = {}
    var onIncoming: (List<LanEntry>) -> Unit = {}
    var onProgress: (TransferProgress) -> Unit = {}
    var onCompleted: (List<String>) -> Unit = {}
    var onText: (String) -> Unit = {}

    private val connectivity = context.getSystemService(ConnectivityManager::class.java)
    private val wifi = context.applicationContext.getSystemService(WifiManager::class.java)
    private val stateLock = Any()
    private val pairing = AtomicBoolean(false)
    private val incoming = AtomicBoolean(false)
    private val clients = Collections.synchronizedSet(mutableSetOf<Socket>())
    private val transferSockets = Collections.synchronizedSet(mutableSetOf<Socket>())
    private var scope: CoroutineScope? = null
    private var server: ServerSocket? = null
    private var udp: MulticastSocket? = null
    private var multicastLock: WifiManager.MulticastLock? = null
    private var discoveryId: String? = null
    private var servicePort = 0
    @Volatile private var pair: PairSession? = null
    @Volatile private var lastHeartbeat = 0L

    val running get() = scope != null
    val currentPair get() = pair

    fun start() {
        synchronized(stateLock) {
            if (scope != null) return
            val activeNetwork = connectivity.activeNetwork ?: throw LanException("当前 Wi-Fi 网络不可用。")
            val capabilities = connectivity.getNetworkCapabilities(activeNetwork)
            if (capabilities?.hasTransport(android.net.NetworkCapabilities.TRANSPORT_WIFI) != true) throw LanException("当前未连接 Wi-Fi。")
            val interfaceName = connectivity.getLinkProperties(activeNetwork)?.interfaceName ?: throw LanException("无法读取当前 Wi-Fi 网卡。")
            val networkInterface = NetworkInterface.getByName(interfaceName) ?: throw LanException("无法打开当前 Wi-Fi 网卡。")
            val nextScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
            val nextServer = ServerSocket().apply { reuseAddress = true; receiveBufferSize = 4 * 1024 * 1024; bind(InetSocketAddress(0)) }
            val lock = wifi.createMulticastLock("trusted-lan-discovery").apply { setReferenceCounted(false); acquire() }
            val nextUdp = try {
                MulticastSocket(null).apply {
                    reuseAddress = true
                    broadcast = true
                    activeNetwork.bindSocket(this)
                    bind(InetSocketAddress(DISCOVERY_PORT))
                    this.networkInterface = networkInterface
                    timeToLive = 1
                    joinGroup(InetSocketAddress(MULTICAST, DISCOVERY_PORT), networkInterface)
                }
            } catch (exception: Exception) {
                runCatching { nextServer.close() }
                runCatching { lock.release() }
                throw LanException("无法启动局域网发现：${exception.message ?: "网络错误"}", exception)
            }
            scope = nextScope
            server = nextServer
            udp = nextUdp
            multicastLock = lock
            servicePort = nextServer.localPort
            discoveryId = UUID.randomUUID().toString().replace("-", "").take(16)
            pair = null
            lastHeartbeat = System.currentTimeMillis()
            nextScope.launch { acceptLoop(nextServer) }
            nextScope.launch { receiveBeacons(nextUdp) }
            nextScope.launch { announceLoop(nextUdp) }
            nextScope.launch { heartbeatLoop() }
        }
        onPair(null)
        onStatus("正在通过局域网发现设备")
    }

    fun stop(reason: String) {
        val previousPair = pair
        if (previousPair != null) runCatching {
            connect(previousPair.peerHost, previousPair.peerPort, 1000).use { socket ->
                TcpProtocol.writeJson(DataOutputStream(socket.getOutputStream()), TcpFrameType.DISCONNECT, PairControl(previousPair.pairId, settings().deviceId))
            }
        }
        synchronized(stateLock) {
            scope?.cancel()
            scope = null
            runCatching { udp?.close() }
            runCatching { server?.close() }
            clients.toList().forEach { runCatching { it.close() } }
            transferSockets.toList().forEach { runCatching { it.close() } }
            clients.clear()
            transferSockets.clear()
            runCatching { multicastLock?.release() }
            udp = null
            server = null
            multicastLock = null
            discoveryId = null
            pair = null
            pairing.set(false)
            incoming.set(false)
        }
        onPair(null)
        onStatus(reason)
    }

    fun cancelTransfers() { transferSockets.toList().forEach { runCatching { it.close() } } }

    suspend fun sendFiles(plan: SendPlan, report: (TransferProgress) -> Unit) {
        val session = pair ?: throw LanException("尚未连接另一台设备。")
        val transferId = UUID.randomUUID().toString().replace("-", "")
        connect(session.peerHost, session.peerPort).use { socket ->
            transferSockets += socket
            try {
                val input = DataInputStream(socket.getInputStream())
                val output = DataOutputStream(socket.getOutputStream())
                TcpProtocol.writeJson(output, TcpFrameType.TRANSFER_OFFER, TransferOffer(session.pairId, transferId, plan.manifest))
                if (!readReply(input).accepted) throw LanException("对端当前无法接收文件。")
                var completedBytes = 0L
                var completedChunks = 0
                report(TransferProgress("正在发送", 0, plan.manifest.totalBytes, 0, plan.manifest.totalChunks))
                plan.files.forEach { file ->
                    val crc = CRC32()
                    context.contentResolver.openInputStream(file.uri).use { source ->
                        if (source == null) throw LanException("无法读取源文件。")
                        repeat(file.entry.chunkCount) { offset ->
                            currentCoroutineContext().ensureActive()
                            val length = minOf(SourcePlanner.CHUNK_SIZE.toLong(), file.entry.size - offset.toLong() * SourcePlanner.CHUNK_SIZE).toInt()
                            val bytes = source.readExactly(length)
                            crc.update(bytes)
                            TcpProtocol.writeChunk(output, file.entry.firstChunk + offset, bytes)
                            completedBytes += length
                            completedChunks++
                            report(TransferProgress("正在发送", completedBytes, plan.manifest.totalBytes, completedChunks, plan.manifest.totalChunks))
                        }
                        if (source.read() != -1) throw LanException("发送过程中源文件发生了变化。")
                    }
                    TcpProtocol.writeJson(output, TcpFrameType.FILE_COMPLETE, FileComplete(transferId, file.entry.path, crc.value))
                }
                TcpProtocol.writeJson(output, TcpFrameType.TRANSFER_COMPLETE, TransferComplete(session.pairId, transferId))
                if (!readReply(input).accepted) throw LanException("文件完整性校验失败。")
                report(TransferProgress("传输完成", plan.manifest.totalBytes, plan.manifest.totalBytes, plan.manifest.totalChunks, plan.manifest.totalChunks))
            } finally { transferSockets -= socket }
        }
    }

    suspend fun sendText(text: String) {
        val session = pair ?: throw LanException("尚未连接另一台设备。")
        if (text.isBlank()) throw LanException("请输入要发送的文字。")
        val bytes = text.toByteArray(Charsets.UTF_8)
        if (bytes.size > SourcePlanner.MAX_MESSAGE_BYTES) throw LanException("文字消息不能超过 64 KiB。")
        val crc = CRC32().apply { update(bytes) }
        connect(session.peerHost, session.peerPort).use { socket ->
            transferSockets += socket
            try {
                val input = DataInputStream(socket.getInputStream())
                TcpProtocol.writeJson(DataOutputStream(socket.getOutputStream()), TcpFrameType.TEXT, TextMessage(session.pairId, text, crc.value))
                if (!readReply(input).accepted) throw LanException("对端未能接收文字。")
            } finally { transferSockets -= socket }
        }
    }

    private suspend fun acceptLoop(listener: ServerSocket) {
        while (currentCoroutineContext().isActive) {
            try {
                val socket = listener.accept()
                TcpProtocol.configure(socket)
                clients += socket
                scope?.launch { handle(socket) }
            } catch (_: SocketException) { break }
        }
    }

    private fun handle(socket: Socket) {
        socket.use {
            try {
                val input = DataInputStream(socket.getInputStream())
                val output = DataOutputStream(socket.getOutputStream())
                val first = TcpProtocol.readFrame(input)
                when (first.type) {
                    TcpFrameType.PAIR_REQUEST -> TcpProtocol.writeJson(output, TcpFrameType.PAIR_REPLY, claim(TcpProtocol.decode(first, PairRequest::class.java), socket.inetAddress.hostAddress.orEmpty()))
                    TcpFrameType.DISCONNECT -> disconnect(TcpProtocol.decode(first, PairControl::class.java))
                    TcpFrameType.TEXT -> {
                        val message = TcpProtocol.decode(first, TextMessage::class.java)
                        val bytes = message.text.toByteArray(Charsets.UTF_8)
                        val crc = CRC32().apply { update(bytes) }
                        val accepted = pair?.pairId == message.pairId && bytes.size in 1..SourcePlanner.MAX_MESSAGE_BYTES && crc.value == message.crc32
                        if (accepted) onText(message.text)
                        TcpProtocol.writeJson(output, TcpFrameType.REPLY, ProtocolReply(accepted, if (accepted) null else "INVALID"))
                    }
                    TcpFrameType.TRANSFER_OFFER -> receiveTransfer(input, output, TcpProtocol.decode(first, TransferOffer::class.java), socket)
                }
            } catch (_: EOFException) { }
            catch (_: SocketException) { }
            catch (exception: Exception) { onStatus(exception.message ?: "局域网连接失败") }
            finally { clients -= socket; transferSockets -= socket }
        }
    }

    private fun receiveTransfer(input: DataInputStream, output: DataOutputStream, offer: TransferOffer, socket: Socket) {
        if (pair?.pairId != offer.pairId || !incoming.compareAndSet(false, true)) {
            TcpProtocol.writeJson(output, TcpFrameType.REPLY, ProtocolReply(false, "BUSY"))
            return
        }
        transferSockets += socket
        var sink: ReceiveSink? = null
        var completed = false
        var currentOutput: java.io.OutputStream? = null
        var currentPath: String? = null
        try {
            SourcePlanner.validate(offer.manifest)
            val tree = settings().inboxTreeUri?.let(Uri::parse) ?: throw LanException("请先选择接收目录。")
            sink = ReceiveSink(context, tree, offer.manifest)
            onIncoming(offer.manifest.entries)
            onProgress(TransferProgress("正在接收", 0, offer.manifest.totalBytes, 0, offer.manifest.totalChunks))
            TcpProtocol.writeJson(output, TcpFrameType.REPLY, ProtocolReply(true))
            val checksums = offer.manifest.entries.filter { it.type == "file" }.associate { it.path to CRC32() }
            val verified = hashSetOf<String>()
            var nextChunk = 0
            var completedBytes = 0L
            var integrityFailed = false
            while (true) {
                val frame = TcpProtocol.readFrame(input)
                when (frame.type) {
                    TcpFrameType.CHUNK -> {
                        if (frame.payload.size < 4) throw LanException("文件分块无效。")
                        val index = java.nio.ByteBuffer.wrap(frame.payload, 0, 4).int
                        if (index != nextChunk) throw LanException("文件分块顺序无效。")
                        val entry = offer.manifest.entries.firstOrNull { it.type == "file" && index >= it.firstChunk && index < it.firstChunk + it.chunkCount } ?: throw LanException("文件分块无效。")
                        val offset = index - entry.firstChunk
                        val expected = minOf(SourcePlanner.CHUNK_SIZE.toLong(), entry.size - offset.toLong() * SourcePlanner.CHUNK_SIZE).toInt()
                        if (frame.payload.size - 4 != expected) throw LanException("文件分块长度无效。")
                        if (currentPath != entry.path) {
                            currentOutput?.close()
                            if (offset != 0) throw LanException("文件分块顺序无效。")
                            currentOutput = sink.open(entry)
                            currentPath = entry.path
                        }
                        currentOutput!!.write(frame.payload, 4, expected)
                        checksums.getValue(entry.path).update(frame.payload, 4, expected)
                        nextChunk++
                        completedBytes += expected
                        onProgress(TransferProgress("正在接收", completedBytes, offer.manifest.totalBytes, nextChunk, offer.manifest.totalChunks))
                    }
                    TcpFrameType.FILE_COMPLETE -> {
                        val file = TcpProtocol.decode(frame, FileComplete::class.java)
                        val entry = offer.manifest.entries.firstOrNull { it.type == "file" && it.path == file.path } ?: throw LanException("文件校验信息无效。")
                        if ((entry.firstChunk until entry.firstChunk + entry.chunkCount).any { it >= nextChunk } || !verified.add(entry.path)) throw LanException("文件校验顺序无效。")
                        if (currentPath == entry.path) { currentOutput?.close(); currentOutput = null; currentPath = null }
                        if (checksums.getValue(entry.path).value != file.crc32) integrityFailed = true
                    }
                    TcpFrameType.TRANSFER_COMPLETE -> {
                        val finish = TcpProtocol.decode(frame, TransferComplete::class.java)
                        currentOutput?.close(); currentOutput = null
                        val fileCount = offer.manifest.entries.count { it.type == "file" }
                        val accepted = finish.pairId == offer.pairId && finish.transferId == offer.transferId && nextChunk == offer.manifest.totalChunks && verified.size == fileCount && !integrityFailed
                        if (accepted) { completed = true; onProgress(TransferProgress("接收完成", offer.manifest.totalBytes, offer.manifest.totalBytes, offer.manifest.totalChunks, offer.manifest.totalChunks)); onCompleted(sink.paths) }
                        TcpProtocol.writeJson(output, TcpFrameType.REPLY, ProtocolReply(accepted, if (accepted) null else "INTEGRITY"))
                        return
                    }
                    else -> throw LanException("文件传输协议无效。")
                }
            }
        } finally {
            runCatching { currentOutput?.close() }
            if (!completed) { sink?.deleteCreated(); onStatus("接收已中断") }
            transferSockets -= socket
            incoming.set(false)
        }
    }

    private suspend fun receiveBeacons(socket: MulticastSocket) {
        val buffer = ByteArray(2048)
        while (currentCoroutineContext().isActive) {
            try {
                val packet = DatagramPacket(buffer, buffer.size)
                socket.receive(packet)
                val beacon = TcpProtocol.gson.fromJson(String(packet.data, packet.offset, packet.length, Charsets.UTF_8), Beacon::class.java) ?: continue
                val localId = discoveryId ?: continue
                val localSettings = settings()
                if (beacon.magic != MAGIC || beacon.discoveryId == localId || beacon.discoveryId.length != 16 || beacon.deviceId.length != 32 || beacon.deviceId == localSettings.deviceId || beacon.deviceName.isBlank() || beacon.servicePort !in 1..65535) continue
                val peer = DiscoveryPeer(packet.address.hostAddress.orEmpty(), beacon.servicePort, beacon.discoveryId, beacon.deviceId, beacon.deviceName)
                val active = pair
                if (active != null) {
                    if (active.peerDeviceId == peer.deviceId && active.peerDiscoveryId == peer.discoveryId) lastHeartbeat = System.currentTimeMillis()
                    continue
                }
                if (localId >= peer.discoveryId || !pairing.compareAndSet(false, true)) continue
                scope?.launch {
                    try { initiate(peer) }
                    catch (_: Exception) { }
                    finally { pairing.set(false) }
                }
            } catch (_: SocketException) { break }
        }
    }

    private suspend fun announceLoop(socket: MulticastSocket) {
        while (currentCoroutineContext().isActive) {
            val local = settings()
            val beacon = Beacon(MAGIC, discoveryId ?: return, local.deviceId, local.deviceName, servicePort)
            val bytes = TcpProtocol.gson.toJson(beacon).toByteArray(Charsets.UTF_8)
            discoveryTargets().forEach { target -> runCatching { socket.send(DatagramPacket(bytes, bytes.size, target, DISCOVERY_PORT)) } }
            delay(1000)
        }
    }

    private fun discoveryTargets(): List<InetAddress> {
        val targets = mutableListOf(MULTICAST, InetAddress.getByName("255.255.255.255"))
        directedBroadcast()?.let(targets::add)
        return targets.distinctBy { it.hostAddress }
    }

    private fun directedBroadcast(): InetAddress? {
        val network = connectivity.activeNetwork ?: return null
        val address = connectivity.getLinkProperties(network)?.linkAddresses?.firstOrNull { it.address is Inet4Address } ?: return null
        val bytes = address.address.address.copyOf()
        for (bit in address.prefixLength.coerceIn(0, 32) until 32) {
            val index = bit / 8
            bytes[index] = ((bytes[index].toInt() and 0xff) or (1 shl (7 - bit % 8))).toByte()
        }
        return InetAddress.getByAddress(bytes)
    }

    private suspend fun heartbeatLoop() {
        while (currentCoroutineContext().isActive) {
            delay(2000)
            if (pair != null && System.currentTimeMillis() - lastHeartbeat > 5000) releasePair("连接已断开，正在重新发现")
        }
    }

    private fun initiate(peer: DiscoveryPeer) {
        connect(peer.host, peer.port).use { socket ->
            val input = DataInputStream(socket.getInputStream())
            val output = DataOutputStream(socket.getOutputStream())
            TcpProtocol.writeJson(output, TcpFrameType.PAIR_REQUEST, localRequest())
            val frame = TcpProtocol.readFrame(input)
            if (frame.type != TcpFrameType.PAIR_REPLY) return
            val reply = TcpProtocol.decode(frame, PairReply::class.java)
            val remote = reply.peer ?: return
            if (!reply.accepted || !valid(remote) || remote.deviceId != peer.deviceId || remote.discoveryId != peer.discoveryId || remote.port != peer.port) return
            val session = setPair(remote, peer.host) ?: return
            if (session.pairId != reply.pairId) releasePair("配对信息无效，正在重新发现")
        }
    }

    private fun claim(request: PairRequest, host: String): PairReply {
        if (!valid(request)) return PairReply(false, reason = "INVALID")
        val session = setPair(request, host) ?: return PairReply(false, reason = "BUSY")
        return PairReply(true, session.pairId, peer = localRequest())
    }

    private fun setPair(request: PairRequest, host: String): PairSession? {
        synchronized(stateLock) {
            val existing = pair
            if (existing != null) return if (existing.peerDeviceId == request.deviceId && existing.peerDiscoveryId == request.discoveryId) existing else null
            val local = discoveryId ?: return null
            val id = if (local < request.discoveryId) "$local-${request.discoveryId}" else "${request.discoveryId}-$local"
            val session = PairSession(id, request.deviceId, request.deviceName, request.discoveryId, host, request.port)
            pair = session
            lastHeartbeat = System.currentTimeMillis()
            onPair(session)
            return session
        }
    }

    private fun disconnect(control: PairControl) { val active = pair; if (active != null && active.pairId == control.pairId && active.peerDeviceId == control.deviceId) releasePair("对端已断开，正在重新发现") }
    private fun releasePair(status: String) { synchronized(stateLock) { pair = null }; cancelTransfers(); onPair(null); onStatus(status) }
    private fun localRequest(): PairRequest { val value = settings(); return PairRequest(1, "android", value.deviceId, value.deviceName, discoveryId ?: throw LanException("发现服务尚未启动。"), servicePort) }
    private fun valid(value: PairRequest): Boolean { val local = settings(); return value.version == 1 && value.platform in setOf("windows", "android") && value.deviceId.length == 32 && value.deviceId.all(Char::isLetterOrDigit) && value.deviceId != local.deviceId && value.discoveryId.length == 16 && value.discoveryId.all(Char::isLetterOrDigit) && value.deviceName.isNotBlank() && value.deviceName.length <= 100 && value.port in 1..65535 }

    private fun connect(host: String, port: Int, timeout: Int = 3000): Socket {
        val socket = Socket()
        TcpProtocol.configure(socket)
        connectivity.activeNetwork?.bindSocket(socket)
        socket.connect(InetSocketAddress(host, port), timeout)
        return socket
    }

    private fun readReply(input: DataInputStream): ProtocolReply { val frame = TcpProtocol.readFrame(input); if (frame.type != TcpFrameType.REPLY) throw LanException("对端返回了无效响应。"); return TcpProtocol.decode(frame, ProtocolReply::class.java) }
    private fun InputStream.readExactly(length: Int): ByteArray { val result = ByteArray(length); var offset = 0; while (offset < length) { val read = read(result, offset, length - offset); if (read <= 0) throw LanException("发送过程中源文件发生了变化。"); offset += read }; return result }

    companion object {
        private const val DISCOVERY_PORT = 49735
        private const val MAGIC = "trusted-lan/v1"
        private val MULTICAST: InetAddress = InetAddress.getByName("239.255.77.77")
    }
}
