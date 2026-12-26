package com.tttlab.filetransfer.core.transport.lan

import com.tttlab.filetransfer.core.Notice
import com.tttlab.filetransfer.core.NoticeCode
import com.tttlab.filetransfer.core.asNotice
import com.tttlab.filetransfer.core.identity.Base64Url
import com.tttlab.filetransfer.core.identity.CryptoCodec
import com.tttlab.filetransfer.core.identity.CryptoCodec.toHexLower
import com.tttlab.filetransfer.core.identity.IdentityKeyProvider
import com.tttlab.filetransfer.core.platform.WifiNetworkProvider
import com.tttlab.filetransfer.core.platform.WifiSnapshot
import com.tttlab.filetransfer.core.storage.AppSettings
import com.tttlab.filetransfer.core.storage.Crc32
import com.tttlab.filetransfer.core.storage.InboxExporter
import com.tttlab.filetransfer.core.storage.SettingsRepository
import com.tttlab.filetransfer.core.storage.SourcePlanner
import com.tttlab.filetransfer.core.storage.StagingSink
import com.tttlab.filetransfer.core.storage.TransferManifest
import com.tttlab.filetransfer.core.storage.TransferPlan
import com.tttlab.filetransfer.core.storage.TrustedLanPeer
import com.tttlab.filetransfer.core.transport.ConnectionState
import com.tttlab.filetransfer.core.transport.FinalizedItem
import com.tttlab.filetransfer.core.transport.PairConfirmationRequest
import com.tttlab.filetransfer.core.transport.PeerInfo
import com.tttlab.filetransfer.core.transport.ReceivedTextEvent
import com.tttlab.filetransfer.core.transport.TransferCompletedEvent
import com.tttlab.filetransfer.core.transport.TransferDirection
import com.tttlab.filetransfer.core.transport.TransferItemInfo
import com.tttlab.filetransfer.core.transport.TransferMode
import com.tttlab.filetransfer.core.transport.TransferProgress
import com.tttlab.filetransfer.core.transport.TransferTransport
import com.tttlab.filetransfer.core.transport.TransportEvent
import com.tttlab.filetransfer.core.transport.TransportException
import com.tttlab.filetransfer.core.transport.TransportSnapshot
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.File
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.Collections
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean

// Pure offline Trusted LAN v2 transport with mutual ECDSA P-256 auth and TOFU 6-digit confirmation.
class TrustedLanTransport(
    private val settingsRepository: SettingsRepository,
    private val identityProvider: IdentityKeyProvider,
    private val wifiProvider: WifiNetworkProvider?,
    private val stagingBaseDir: File,
    private val exporterProvider: (AppSettings) -> InboxExporter,
    private val multicastBinder: LanMulticastBinder? = null,
    private val options: TrustedLanOptions = TrustedLanOptions()
) : TransferTransport {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val lifecycleMutex = Mutex()
    private val reevaluateLock = Any()
    private val stateMutex = Mutex()
    private val clients = Collections.synchronizedSet(mutableSetOf<Socket>())
    private val transferSockets = ConcurrentHashMap<String, Socket>()
    private val ignoredDiscoveryIds = ConcurrentHashMap<String, Long>()
    private val pendingConfirmations = ConcurrentHashMap<String, CompletableDeferred<Boolean>>()
    private val pairing = AtomicBoolean(false)

    private val _state = MutableStateFlow(TransportSnapshot())
    private val _events = MutableSharedFlow<TransportEvent>(extraBufferCapacity = 64)

    @Volatile private var started = false
    @Volatile private var listener: ServerSocket? = null
    @Volatile private var discovery: LanDiscoveryService? = null
    @Volatile private var acceptJob: Job? = null
    @Volatile private var heartbeatJob: Job? = null
    @Volatile private var networkReevaluateJob: Job? = null
    @Volatile private var networkSubscription: AutoCloseable? = null
    @Volatile private var activeWifi: WifiSnapshot? = null
    @Volatile private var identityAlias: String = ""
    @Volatile private var localPublicKey: ByteArray = ByteArray(0)
    @Volatile private var localDeviceId: String = ""
    @Volatile private var discoveryId: String? = null
    @Volatile private var listenPort: Int = 0
    @Volatile private var pair: LanPairSession? = null
    @Volatile private var incoming: ReceiveContext? = null
    @Volatile private var outgoingJob: Job? = null
    @Volatile private var outgoingTransferId: String? = null
    @Volatile private var lastPeerHeartbeatMs: Long = 0L

    override val mode: TransferMode = TransferMode.TrustedLan
    override val state: StateFlow<TransportSnapshot> = _state.asStateFlow()
    override val events: SharedFlow<TransportEvent> = _events.asSharedFlow()

    val currentListenPort: Int get() = listenPort

    override suspend fun start() {
        withContext(Dispatchers.IO) {
            lifecycleMutex.withLock {
                if (started) {
                    if (listener == null) {
                        evaluateNetworkLocked()
                    }
                    return@withLock
                }
                started = true
                try {
                    val current = settingsRepository.load()
                    val alias = identityProvider.ensureKey(current.identityKeyAlias)
                    if (current.identityKeyAlias != alias) {
                        settingsRepository.update { it.copy(identityKeyAlias = alias) }
                    }
                    identityAlias = alias
                    localPublicKey = identityProvider.exportPublicKey(alias)
                    localDeviceId = CryptoCodec.deviceId(localPublicKey)
                    StagingSink.cleanupStale(stagingBaseDir)
                    networkSubscription = wifiProvider?.observeChanges {
                        scheduleNetworkReevaluate()
                    }
                    evaluateNetworkLocked()
                } catch (exception: Exception) {
                    started = false
                    synchronized(reevaluateLock) {
                        networkReevaluateJob?.cancel()
                        networkReevaluateJob = null
                    }
                    runCatching { networkSubscription?.close() }
                    networkSubscription = null
                    runCatching { stopNetworkLocked() }
                    updateState(ConnectionState.Error, exception.asNotice(NoticeCode.STARTUP_FAILED), false)
                    throw exception
                }
            }
        }
    }

    override suspend fun stop() {
        withContext(Dispatchers.IO) {
            lifecycleMutex.withLock {
                synchronized(reevaluateLock) {
                    networkReevaluateJob?.cancel()
                    networkReevaluateJob = null
                }
                if (!started && listener == null && networkSubscription == null) return@withLock
                started = false
                runCatching { networkSubscription?.close() }
                networkSubscription = null
                cancelPendingConfirmations()
                cancelCurrentTransfer()
                stopNetworkLocked()
                StagingSink.cleanupStale(stagingBaseDir)
                _state.value = TransportSnapshot(ConnectionState.Disconnected, Notice(NoticeCode.DISCONNECTED))
            }
        }
    }

    override suspend fun respondToPairConfirmation(requestId: String, accepted: Boolean) {
        pendingConfirmations[requestId]?.complete(accepted)
    }

    override suspend fun sendText(text: String) {
        withContext(Dispatchers.IO) {
            val session = pair ?: throw TransportException(Notice(NoticeCode.NO_PEER))
            val plan = SourcePlanner.buildText(text)
            val crc = Crc32.compute(plan.messageBytes!!)
            val payload = LanProtocol.validateJsonFrameSize(
                LanTextMessage(session.pairId, session.sessionToken, text, crc),
                NoticeCode.LARGE_MESSAGE
            )
            withControlSocket(session.peerIp, session.peerPort) { socket ->
                val output = DataOutputStream(socket.getOutputStream())
                val input = DataInputStream(socket.getInputStream())
                LanProtocol.writeFrame(output, LanFrameType.Text, payload)
                val reply = readReply(input)
                if (!reply.accepted) throw TransportException(Notice(NoticeCode.TEXT_REJECTED))
            }
        }
    }

    override suspend fun sendFiles(plan: TransferPlan) {
        withContext(Dispatchers.IO) {
            val transferId = UUID.randomUUID().toString().replace("-", "")
            val items = plan.manifest.entries
                .filter { it.type == "file" }
                .map { TransferItemInfo(it.path.substringAfterLast('/'), it.path, it.type, it.size) }
            val job = coroutineContext[Job]
            val session = stateMutex.withLock {
                val current = pair ?: throw TransportException(Notice(NoticeCode.NO_PEER))
                if (outgoingJob != null || incoming != null) throw TransportException(Notice(NoticeCode.BUSY))
                outgoingJob = job
                outgoingTransferId = transferId
                current
            }
            var completedOk = false
            var completionMessage = Notice(NoticeCode.SEND_FAILED)
            try {
                updateState(ConnectionState.Transferring, Notice(NoticeCode.SENDING), true)
                _events.tryEmit(TransportEvent.TransferStarted(TransferDirection.Send, transferId, items, plan.sourceItemIds))
                LanProtocol.connect(session.peerIp, session.peerPort).use { socket ->
                    transferSockets[transferId] = socket
                    val output = DataOutputStream(socket.getOutputStream())
                    val input = DataInputStream(socket.getInputStream())
                    val offerPayload = LanProtocol.validateJsonFrameSize(
                        LanTransferOffer(session.pairId, session.sessionToken, transferId, plan.manifest),
                        NoticeCode.LARGE_MANIFEST
                    )
                    LanProtocol.writeFrame(output, LanFrameType.TransferOffer, offerPayload)
                    val offerReply = readReply(input)
                    if (!offerReply.accepted) {
                        throw TransportException(Notice(NoticeCode.REJECTED_REASON, offerReply.error ?: "BUSY"))
                    }
                    var completedBytes = 0L
                    var completedChunks = 0
                    reportProgress(TransferDirection.Send, Notice(NoticeCode.SENDING), 0L, plan.manifest.totalBytes, 0, plan.manifest.totalChunks)
                    for (file in plan.files) {
                        val crc = Crc32()
                        file.openStream().use { stream ->
                            SourcePlanner.readExactChunks(stream, file.entry.size) { indexOffset, data ->
                                crc.update(data)
                                LanProtocol.writeChunk(output, file.entry.firstChunk + indexOffset, data)
                                completedBytes += data.size
                                completedChunks++
                                reportProgress(
                                    TransferDirection.Send,
                                    Notice(NoticeCode.SENDING),
                                    completedBytes,
                                    plan.manifest.totalBytes,
                                    completedChunks,
                                    plan.manifest.totalChunks
                                )
                            }
                        }
                        LanProtocol.writeJson(output, LanFrameType.FileComplete, LanFileComplete(transferId, file.entry.path, crc.value()))
                    }
                    LanProtocol.writeJson(
                        output,
                        LanFrameType.TransferComplete,
                        LanTransferComplete(session.pairId, session.sessionToken, transferId)
                    )
                    val reply = readReply(input)
                    if (!reply.accepted) throw TransportException(Notice(NoticeCode.PEER_INTEGRITY))
                    completedOk = true
                    completionMessage = Notice(NoticeCode.SENT)
                    reportProgress(
                        TransferDirection.Send,
                        completionMessage,
                        plan.manifest.totalBytes,
                        plan.manifest.totalBytes,
                        plan.manifest.totalChunks,
                        plan.manifest.totalChunks
                    )
                }
            } catch (exception: CancellationException) {
                completionMessage = Notice(NoticeCode.SEND_CANCELLED)
                throw exception
            } catch (exception: Exception) {
                completionMessage = exception.asNotice(NoticeCode.SEND_FAILED)
                throw exception
            } finally {
                transferSockets.remove(transferId)
                outgoingTransferId = null
                outgoingJob = null
                _events.tryEmit(
                    TransportEvent.TransferCompleted(
                        TransferCompletedEvent(TransferDirection.Send, transferId, completedOk, completionMessage, emptyList(), items)
                    )
                )
                updateConnectedState()
            }
        }
    }

    override suspend fun cancelCurrentTransfer() {
        val outId = outgoingTransferId
        outgoingJob?.cancel()
        if (outId != null) {
            runCatching { transferSockets.remove(outId)?.close() }
        }
        val activeIncoming = incoming
        if (activeIncoming != null) {
            runCatching { transferSockets.remove(activeIncoming.transferId)?.close() }
            abortIncoming(activeIncoming.transferId, Notice(NoticeCode.RECEIVE_CANCELLED))
        }
    }

    fun shutdown() {
        scope.cancel()
    }

    private fun scheduleNetworkReevaluate() {
        synchronized(reevaluateLock) {
            if (!started) return
            networkReevaluateJob?.cancel()
            networkReevaluateJob = scope.launch {
                if (options.networkChangeDebounceMs > 0L) {
                    delay(options.networkChangeDebounceMs)
                }
                lifecycleMutex.withLock {
                    if (!started) return@withLock
                    runCatching { evaluateNetworkLocked() }
                }
            }
        }
    }

    private suspend fun evaluateNetworkLocked() {
        if (!started) return
        if (options.skipWifiTrustCheck) {
            if (listener != null) return
            startNetworkLocked(null)
            return
        }
        val current = wifiProvider?.current()
        if (current != null && activeWifi?.key == current.key && listener != null) return
        stopNetworkLocked()
        if (current == null) {
            updateState(ConnectionState.Error, Notice(NoticeCode.NO_WIFI), false)
            return
        }
        val settings = settingsRepository.load()
        if (settings.trustedNetworks.none { it.key == current.key }) {
            updateState(ConnectionState.Error, Notice(NoticeCode.UNTRUSTED_WIFI), false)
            return
        }
        startNetworkLocked(current)
    }

    private suspend fun startNetworkLocked(wifi: WifiSnapshot?) {
        val server = ServerSocket().apply {
            reuseAddress = true
            receiveBufferSize = 4 * 1024 * 1024
            if (options.bindLoopbackOnly) {
                bind(InetSocketAddress(InetAddress.getLoopbackAddress(), 0))
            } else {
                bind(InetSocketAddress(0))
            }
        }
        val port = server.localPort
        val myDiscoveryId = CryptoCodec.randomBytes(8).toHexLower()
        val settings = settingsRepository.load()
        val disc = LanDiscoveryService(options, multicastBinder, ::onPeerFound)
        try {
            disc.start(scope, myDiscoveryId, localDeviceId, settings.deviceName, port)
        } catch (exception: Exception) {
            runCatching { server.close() }
            updateState(ConnectionState.Error, exception.asNotice(NoticeCode.LAN_FAILED), false)
            throw TransportException(exception.asNotice(NoticeCode.LAN_DISCOVERY), exception)
        }
        activeWifi = wifi
        listener = server
        listenPort = port
        discoveryId = myDiscoveryId
        discovery = disc
        acceptJob = scope.launch(Dispatchers.IO) { acceptLoop(server) }
        heartbeatJob = scope.launch(Dispatchers.IO) { heartbeatLoop() }
        updateState(ConnectionState.WaitingForPeer, Notice(NoticeCode.WAITING), false)
    }

    private suspend fun stopNetworkLocked() {
        val currentPair = pair
        if (currentPair != null) {
            runCatching {
                LanProtocol.connect(currentPair.peerIp, currentPair.peerPort, 1_000).use { socket ->
                    val output = DataOutputStream(socket.getOutputStream())
                    LanProtocol.writeJson(
                        output,
                        LanFrameType.Disconnect,
                        LanPairControl(currentPair.pairId, currentPair.sessionToken, localDeviceId)
                    )
                }
            }
        }
        discovery?.close()
        discovery = null
        heartbeatJob?.cancel()
        heartbeatJob = null
        runCatching { listener?.close() }
        listener = null
        acceptJob?.cancel()
        acceptJob = null
        synchronized(clients) { clients.toList().also { clients.clear() } }
            .forEach { runCatching { it.close() } }
        transferSockets.values.forEach { runCatching { it.close() } }
        transferSockets.clear()
        discoveryId = null
        activeWifi = null
        releasePair(Notice(NoticeCode.DISCONNECTED))
    }

    private suspend fun acceptLoop(server: ServerSocket) {
        while (!server.isClosed && started) {
            try {
                val client = server.accept()
                LanProtocol.configure(client)
                clients.add(client)
                scope.launch(Dispatchers.IO) { handleClient(client) }
            } catch (_: Exception) {
                if (server.isClosed) break
            }
        }
    }

    private suspend fun handleClient(client: Socket) {
        var activeTransferId: String? = null
        var transferFinished = false
        try {
            val remoteIp = LanProtocol.normalizeIp(client.inetAddress)
            val input = DataInputStream(client.getInputStream())
            val output = DataOutputStream(client.getOutputStream())
            val first = LanProtocol.readFrame(input)
            when (first.type) {
                LanFrameType.AuthHello -> {
                    handleResponderAuth(input, output, LanProtocol.decode(first.payload, AuthHello::class.java), remoteIp)
                }
                LanFrameType.Disconnect -> {
                    val control = LanProtocol.decode(first.payload, LanPairControl::class.java)
                    if (matchesPair(control.pairId, control.sessionToken, remoteIp) &&
                        control.deviceId.equals(pair?.peerDeviceId, ignoreCase = true)
                    ) {
                        releasePair(Notice(NoticeCode.PEER_LEFT))
                    }
                }
                LanFrameType.Text -> {
                    val msg = LanProtocol.decode(first.payload, LanTextMessage::class.java)
                    val ok = handleText(msg, remoteIp)
                    LanProtocol.writeJson(output, LanFrameType.Reply, LanProtocolReply(ok, if (ok) null else "UNAUTHORIZED"))
                }
                LanFrameType.TransferOffer -> {
                    val offer = LanProtocol.decode(first.payload, LanTransferOffer::class.java)
                    if (!handleOffer(offer, remoteIp)) {
                        LanProtocol.writeJson(output, LanFrameType.Reply, LanProtocolReply(false, "BUSY_OR_UNAUTHORIZED"))
                        return
                    }
                    activeTransferId = offer.transferId
                    transferSockets[activeTransferId] = client
                    LanProtocol.writeJson(output, LanFrameType.Reply, LanProtocolReply(true))
                    while (true) {
                        val frame = LanProtocol.readFrame(input)
                        when (frame.type) {
                            LanFrameType.Chunk -> {
                                if (frame.payload.size < 4) return
                                val index = ByteBuffer.wrap(frame.payload, 0, 4).order(ByteOrder.BIG_ENDIAN).int
                                val data = frame.payload.copyOfRange(4, frame.payload.size)
                                if (!handleChunk(offer.transferId, index, data)) return
                            }
                            LanFrameType.FileComplete -> {
                                val fileComplete = LanProtocol.decode(frame.payload, LanFileComplete::class.java)
                                if (!handleFileComplete(fileComplete)) return
                            }
                            LanFrameType.TransferComplete -> {
                                val complete = LanProtocol.decode(frame.payload, LanTransferComplete::class.java)
                                val ok = handleTransferComplete(complete, remoteIp)
                                transferFinished = true
                                LanProtocol.writeJson(output, LanFrameType.Reply, LanProtocolReply(ok, if (ok) null else "INTEGRITY"))
                                return
                            }
                            else -> return
                        }
                    }
                }
                else -> Unit
            }
        } catch (_: Exception) {
        } finally {
            if (activeTransferId != null) transferSockets.remove(activeTransferId)
            if (activeTransferId != null && !transferFinished) {
                abortIncoming(activeTransferId, Notice(NoticeCode.RECEIVE_INTERRUPTED))
            }
            clients.remove(client)
            runCatching { client.close() }
        }
    }

    private fun onPeerFound(peer: LanDiscoveryPeer) {
        if (!started || peer.deviceId.equals(localDeviceId, ignoreCase = true)) return
        pruneIgnoredPeers()
        if (ignoredDiscoveryIds.containsKey(peer.discoveryId)) return
        val current = pair
        if (current != null) {
            if (current.peerDeviceId.equals(peer.deviceId, ignoreCase = true) &&
                current.peerDiscoveryId.equals(peer.discoveryId, ignoreCase = true)
            ) {
                lastPeerHeartbeatMs = System.currentTimeMillis()
            }
            return
        }
        val myDisc = discoveryId ?: return
        if (myDisc >= peer.discoveryId) return
        if (!pairing.compareAndSet(false, true)) return
        scope.launch(Dispatchers.IO) {
            try {
                withTimeoutOrNull(options.pairConfirmationTimeoutMs + 15_000L) {
                    runInitiatorAuth(peer)
                }
            } catch (_: Exception) {
            } finally {
                pairing.set(false)
            }
        }
    }

    private inline fun withControlSocket(host: String, port: Int, block: (Socket) -> Unit) {
        Socket().use { socket ->
            clients.add(socket)
            try {
                if (!started || listener == null) throw CancellationException("已停止")
                socket.soTimeout = 10_000
                LanProtocol.connect(host, port, socket = socket)
                block(socket)
            } finally {
                clients.remove(socket)
            }
        }
    }

    private suspend fun runInitiatorAuth(peer: LanDiscoveryPeer) {
        val myDisc = discoveryId ?: return
        val nonceA = CryptoCodec.randomBytes(32)
        val myName = settingsRepository.load().deviceName
        withControlSocket(peer.host, peer.port) { socket ->
            val input = DataInputStream(socket.getInputStream())
            val output = DataOutputStream(socket.getOutputStream())
            val hello = AuthHello(
                version = 2,
                platform = "android",
                deviceId = localDeviceId,
                deviceName = myName,
                discoveryId = myDisc,
                port = listenPort,
                publicKey = Base64Url.encode(localPublicKey),
                nonce = Base64Url.encode(nonceA)
            )
            LanProtocol.writeJson(output, LanFrameType.AuthHello, hello)

            val challengeFrame = LanProtocol.readFrame(input)
            if (challengeFrame.type != LanFrameType.AuthChallenge) return
            val challenge = LanProtocol.decode(challengeFrame.payload, AuthChallenge::class.java)
            val pairId = challenge.pairId ?: return
            val deviceId = challenge.deviceId ?: return
            val deviceName = challenge.deviceName ?: return
            val discId = challenge.discoveryId ?: return
            val pubStr = challenge.publicKey ?: return
            val nonceStr = challenge.nonce ?: return
            val sigStr = challenge.signature ?: return
            if (!challenge.accepted) return
            if (!deviceId.equals(peer.deviceId, ignoreCase = true) || !discId.equals(peer.discoveryId, ignoreCase = true)) return

            val peerPublicKey = Base64Url.decode(pubStr)
            if (!isValidPublicKeyForDevice(peerPublicKey, deviceId, localDeviceId)) return
            val nonceB = Base64Url.decode(nonceStr)
            if (nonceB.size != 32) return
            val expectedPairId = computePairId(myDisc, discId)
            if (pairId != expectedPairId) return

            val responderInput = CryptoCodec.lanSignInput("responder", expectedPairId, deviceId, localDeviceId, nonceA, nonceB)
            if (!CryptoCodec.verify(peerPublicKey, responderInput, Base64Url.decode(sigStr))) return

            val initiatorInput = CryptoCodec.lanSignInput("initiator", expectedPairId, localDeviceId, deviceId, nonceB, nonceA)
            val sigA = identityProvider.sign(identityAlias, initiatorInput)
            LanProtocol.writeJson(output, LanFrameType.AuthConfirm, AuthConfirm(expectedPairId, Base64Url.encode(sigA)))

            val acceptedFrame = LanProtocol.readFrame(input)
            if (acceptedFrame.type != LanFrameType.AuthAccepted) return
            if (!LanProtocol.decode(acceptedFrame.payload, AuthAccepted::class.java).accepted) return

            val sessionToken = CryptoCodec.lanSessionToken(expectedPairId, nonceA, nonceB)
            socket.soTimeout = (options.pairConfirmationTimeoutMs + 15_000L).toInt()
            val remoteTrustDeferred = scope.async(Dispatchers.IO) {
                readTrustConfirm(input, expectedPairId, sessionToken)
            }
            val localTrusted = evaluateTrust(expectedPairId, deviceId, deviceName, peerPublicKey, nonceA, nonceB)
            LanProtocol.writeJson(output, LanFrameType.PairTrustConfirm, PairTrustConfirm(expectedPairId, sessionToken, localTrusted))
            val remoteTrusted = remoteTrustDeferred.await()
            if (!localTrusted || !remoteTrusted) {
                if (!localTrusted) {
                    ignoredDiscoveryIds[discId] = System.currentTimeMillis() + options.ignoreDurationMs
                }
                updateConnectedState()
                return
            }

            establishPair(
                LanPairSession(
                    pairId = expectedPairId,
                    sessionToken = sessionToken,
                    peerDeviceId = deviceId,
                    peerName = deviceName,
                    peerDiscoveryId = discId,
                    peerPublicKey = peerPublicKey,
                    peerIp = peer.host,
                    peerPort = challenge.port
                )
            )
        }
    }

    private suspend fun handleResponderAuth(
        input: DataInputStream,
        output: DataOutputStream,
        hello: AuthHello,
        remoteIp: String
    ) {
        val ignoredUntil = ignoredDiscoveryIds[hello.discoveryId]
        if (hello.version != 2 ||
            hello.platform !in setOf("windows", "android") ||
            hello.deviceName.isBlank() ||
            hello.deviceName.length > 100 ||
            hello.discoveryId.length != 16 ||
            !hello.discoveryId.all { it in '0'..'9' || it in 'a'..'f' || it in 'A'..'F' } ||
            hello.port <= 0 ||
            hello.port > 65535 ||
            pair != null ||
            (ignoredUntil != null && ignoredUntil > System.currentTimeMillis())
        ) {
            LanProtocol.writeJson(output, LanFrameType.AuthChallenge, AuthChallenge(accepted = false, reason = "BUSY_OR_INVALID"))
            return
        }
        val peerPublicKey = runCatching { Base64Url.decode(hello.publicKey) }.getOrNull()
        if (peerPublicKey == null || !isValidPublicKeyForDevice(peerPublicKey, hello.deviceId, localDeviceId)) {
            LanProtocol.writeJson(output, LanFrameType.AuthChallenge, AuthChallenge(accepted = false, reason = "INVALID_KEY"))
            return
        }
        val nonceA = runCatching { Base64Url.decode(hello.nonce) }.getOrNull()
        if (nonceA == null || nonceA.size != 32) {
            LanProtocol.writeJson(output, LanFrameType.AuthChallenge, AuthChallenge(accepted = false, reason = "INVALID_NONCE"))
            return
        }

        val myDisc = discoveryId ?: return
        val pairId = computePairId(hello.discoveryId, myDisc)
        val nonceB = CryptoCodec.randomBytes(32)
        val responderInput = CryptoCodec.lanSignInput("responder", pairId, localDeviceId, hello.deviceId, nonceA, nonceB)
        val sigB = identityProvider.sign(identityAlias, responderInput)
        val myName = settingsRepository.load().deviceName
        LanProtocol.writeJson(
            output,
            LanFrameType.AuthChallenge,
            AuthChallenge(
                accepted = true,
                pairId = pairId,
                platform = "android",
                deviceId = localDeviceId,
                deviceName = myName,
                discoveryId = myDisc,
                port = listenPort,
                publicKey = Base64Url.encode(localPublicKey),
                nonce = Base64Url.encode(nonceB),
                signature = Base64Url.encode(sigB)
            )
        )

        val confirmFrame = LanProtocol.readFrame(input)
        if (confirmFrame.type != LanFrameType.AuthConfirm) return
        val confirm = LanProtocol.decode(confirmFrame.payload, AuthConfirm::class.java)
        val initiatorInput = CryptoCodec.lanSignInput("initiator", pairId, hello.deviceId, localDeviceId, nonceB, nonceA)
        val sigA = runCatching { Base64Url.decode(confirm.signature) }.getOrNull()
        if (confirm.pairId != pairId || sigA == null || !CryptoCodec.verify(peerPublicKey, initiatorInput, sigA)) {
            LanProtocol.writeJson(output, LanFrameType.AuthAccepted, AuthAccepted(false, "INVALID_SIGNATURE"))
            return
        }
        LanProtocol.writeJson(output, LanFrameType.AuthAccepted, AuthAccepted(true))

        val sessionToken = CryptoCodec.lanSessionToken(pairId, nonceA, nonceB)
        val remoteTrustDeferred = scope.async(Dispatchers.IO) {
            readTrustConfirm(input, pairId, sessionToken)
        }
        val localTrusted = evaluateTrust(pairId, hello.deviceId, hello.deviceName, peerPublicKey, nonceA, nonceB)
        LanProtocol.writeJson(output, LanFrameType.PairTrustConfirm, PairTrustConfirm(pairId, sessionToken, localTrusted))
        val remoteTrusted = remoteTrustDeferred.await()
        if (!localTrusted || !remoteTrusted) {
            if (!localTrusted) {
                ignoredDiscoveryIds[hello.discoveryId] = System.currentTimeMillis() + options.ignoreDurationMs
            }
            updateConnectedState()
            return
        }

        establishPair(
            LanPairSession(
                pairId = pairId,
                sessionToken = sessionToken,
                peerDeviceId = hello.deviceId,
                peerName = hello.deviceName,
                peerDiscoveryId = hello.discoveryId,
                peerPublicKey = peerPublicKey,
                peerIp = remoteIp,
                peerPort = hello.port
            )
        )
    }

    private suspend fun evaluateTrust(
        pairId: String,
        peerDeviceId: String,
        peerDeviceName: String,
        peerPublicKey: ByteArray,
        nonceA: ByteArray,
        nonceB: ByteArray
    ): Boolean {
        val pubB64 = Base64Url.encode(peerPublicKey)
        val settings = settingsRepository.load()
        val trusted = settings.trustedLanPeers.any {
            it.deviceId.equals(peerDeviceId, ignoreCase = true) && it.publicKey == pubB64
        }
        if (trusted) return true

        val code = CryptoCodec.lanConfirmationCode(pairId, localPublicKey, peerPublicKey, nonceA, nonceB)
        val shortFp = CryptoCodec.formatShortFingerprint(CryptoCodec.publicKeyFingerprint(peerPublicKey))
        val requestId = UUID.randomUUID().toString().replace("-", "")
        val deferred = CompletableDeferred<Boolean>()
        pendingConfirmations[requestId] = deferred
        val req = PairConfirmationRequest(
            requestId = requestId,
            mode = TransferMode.TrustedLan,
            peerDeviceId = peerDeviceId,
            peerDeviceName = peerDeviceName,
            shortFingerprint = shortFp,
            confirmationCode = code,
            expiresAtEpochMs = System.currentTimeMillis() + options.pairConfirmationTimeoutMs
        )
        _state.value = _state.value.copy(
            connectionState = ConnectionState.AwaitingPairConfirmation,
            statusDetail = Notice(NoticeCode.CONFIRM_PEER, peerDeviceName),
            pendingPairConfirmation = req
        )
        return try {
            withTimeoutOrNull(options.pairConfirmationTimeoutMs) { deferred.await() } ?: false
        } finally {
            pendingConfirmations.remove(requestId)
            if (_state.value.pendingPairConfirmation?.requestId == requestId) {
                _state.value = _state.value.copy(pendingPairConfirmation = null)
            }
        }
    }

    private fun readTrustConfirm(input: DataInputStream, pairId: String, sessionToken: String): Boolean = runCatching {
        val frame = LanProtocol.readFrame(input)
        if (frame.type != LanFrameType.PairTrustConfirm) return false
        val confirm = LanProtocol.decode(frame.payload, PairTrustConfirm::class.java)
        confirm.accepted &&
            confirm.pairId == pairId &&
            CryptoCodec.fixedTimeEqualsAscii(confirm.sessionToken, sessionToken)
    }.getOrDefault(false)

    private suspend fun establishPair(session: LanPairSession) {
        stateMutex.withLock {
            if (pair != null) return
            pair = session
            lastPeerHeartbeatMs = System.currentTimeMillis()
            val pubB64 = Base64Url.encode(session.peerPublicKey)
            val now = System.currentTimeMillis()
            settingsRepository.update { current ->
                val existing = current.trustedLanPeers.firstOrNull { it.deviceId.equals(session.peerDeviceId, ignoreCase = true) }
                val addedAt = existing?.addedAtEpochMs ?: now
                val filtered = current.trustedLanPeers.filterNot { it.deviceId.equals(session.peerDeviceId, ignoreCase = true) }
                current.copy(
                    trustedLanPeers = filtered + TrustedLanPeer(session.peerDeviceId, session.peerName, pubB64, addedAt, now)
                )
            }
            val shortFp = CryptoCodec.formatShortFingerprint(CryptoCodec.publicKeyFingerprint(session.peerPublicKey))
            _state.value = TransportSnapshot(
                connectionState = ConnectionState.Connected,
                statusDetail = Notice(NoticeCode.CONNECTED_TO, session.peerName),
                connectedPeer = PeerInfo(session.peerDeviceId, session.peerName, shortFp),
                isTransferring = false
            )
        }
    }

    private fun handleText(message: LanTextMessage, remoteIp: String): Boolean {
        if (!matchesPair(message.pairId, message.sessionToken, remoteIp)) return false
        return runCatching {
            val bytes = SourcePlanner.encodeStrictUtf8(message.text)
            if (Crc32.compute(bytes) != message.crc32) return false
            val senderName = pair?.peerName.orEmpty()
            _events.tryEmit(TransportEvent.TextReceived(ReceivedTextEvent(message.text, System.currentTimeMillis(), senderName)))
            true
        }.getOrDefault(false)
    }

    private suspend fun handleOffer(offer: LanTransferOffer, remoteIp: String): Boolean {
        return stateMutex.withLock {
            if (!matchesPair(offer.pairId, offer.sessionToken, remoteIp) || incoming != null || outgoingJob != null) {
                return@withLock false
            }
            var sink: StagingSink? = null
            try {
                SourcePlanner.validateManifest(offer.manifest, maxTransferBytes = null)
                val createdSink = StagingSink(stagingBaseDir, offer.transferId)
                sink = createdSink
                createdSink.prepareDirectories(offer.manifest.entries)
                val items = offer.manifest.entries
                    .filter { it.type == "file" }
                    .map { TransferItemInfo(it.path.substringAfterLast('/'), it.path, it.type, it.size) }
                incoming = ReceiveContext(offer.transferId, offer.manifest, createdSink, items)
                sink = null
                updateState(ConnectionState.Transferring, Notice(NoticeCode.RECEIVING), true)
                _events.tryEmit(TransportEvent.TransferStarted(TransferDirection.Receive, offer.transferId, items))
                reportProgress(TransferDirection.Receive, Notice(NoticeCode.RECEIVING), 0L, offer.manifest.totalBytes, 0, offer.manifest.totalChunks)
                true
            } catch (_: Exception) {
                runCatching { sink?.abort() }
                runCatching { sink?.close() }
                false
            }
        }
    }

    private suspend fun handleChunk(transferId: String, index: Int, data: ByteArray): Boolean {
        val ctx = incoming ?: return false
        if (ctx.transferId != transferId || index != ctx.nextChunkIndex || index !in 0 until ctx.manifest.totalChunks) {
            return false
        }
        val entry = ctx.manifest.entries.firstOrNull {
            it.type == "file" && index >= it.firstChunk && index < it.firstChunk + it.chunkCount
        } ?: return false
        val part = index - entry.firstChunk
        val expectedLen = minOf(SourcePlanner.CHUNK_SIZE.toLong(), entry.size - part.toLong() * SourcePlanner.CHUNK_SIZE).toInt()
        if (data.size != expectedLen) return false
        return ctx.mutex.withLock {
            ctx.sink.writeFileChunk(entry, data, part == 0, part == entry.chunkCount - 1)
            ctx.checksums.getValue(entry.path).update(data)
            ctx.completed[index] = true
            ctx.nextChunkIndex++
            ctx.completedBytes += data.size
            reportProgress(
                TransferDirection.Receive,
                Notice(NoticeCode.RECEIVING),
                ctx.completedBytes,
                ctx.manifest.totalBytes,
                ctx.nextChunkIndex,
                ctx.manifest.totalChunks
            )
            true
        }
    }

    private suspend fun handleFileComplete(complete: LanFileComplete): Boolean {
        val ctx = incoming ?: return false
        if (ctx.transferId != complete.transferId) return false
        val entry = ctx.manifest.entries.firstOrNull { it.type == "file" && it.path == complete.path } ?: return false
        return ctx.mutex.withLock {
            if ((entry.firstChunk until entry.firstChunk + entry.chunkCount).any { !ctx.completed[it] }) return@withLock false
            if (!ctx.verifiedFiles.add(entry.path)) return@withLock false
            if (ctx.checksums.getValue(entry.path).value() != complete.crc32) {
                ctx.integrityFailed = true
            }
            true
        }
    }

    private suspend fun handleTransferComplete(complete: LanTransferComplete, remoteIp: String): Boolean {
        val ctx = incoming ?: return false
        if (!matchesPair(complete.pairId, complete.sessionToken, remoteIp) || ctx.transferId != complete.transferId) {
            return false
        }
        var ok = false
        var message = Notice(NoticeCode.VERIFICATION_FAILED)
        var finalized: List<FinalizedItem> = emptyList()
        try {
            ctx.mutex.withLock {
                try {
                    val fileEntries = ctx.manifest.entries.filter { it.type == "file" }
                    fileEntries.filter { it.chunkCount == 0 }.forEach { ctx.sink.createEmptyFile(it) }
                    if (!ctx.integrityFailed &&
                        ctx.completed.count { it } == ctx.manifest.totalChunks &&
                        ctx.verifiedFiles.size == fileEntries.size
                    ) {
                        val settings = settingsRepository.load()
                        finalized = ctx.sink.finalizeToInbox(ctx.manifest.topLevel, ctx.manifest.entries, exporterProvider(settings))
                        ok = true
                        message = Notice(NoticeCode.RECEIVED)
                        reportProgress(
                            TransferDirection.Receive,
                            message,
                            ctx.manifest.totalBytes,
                            ctx.manifest.totalBytes,
                            ctx.manifest.totalChunks,
                            ctx.manifest.totalChunks
                        )
                    } else {
                        ctx.sink.abort()
                    }
                } catch (exception: Exception) {
                    ok = false
                    message = exception.asNotice(NoticeCode.SAVE_FAILED)
                    ctx.sink.abort()
                } finally {
                    if (incoming === ctx) incoming = null
                    ctx.sink.close()
                }
            }
        } finally {
            _events.tryEmit(
                TransportEvent.TransferCompleted(
                    TransferCompletedEvent(TransferDirection.Receive, ctx.transferId, ok, message, finalized, ctx.items)
                )
            )
            updateConnectedState()
        }
        return ok
    }

    private suspend fun abortIncoming(transferId: String, reason: Notice) {
        val ctx = stateMutex.withLock {
            val current = incoming
            if (current == null || current.transferId != transferId) return
            incoming = null
            current
        }
        ctx.mutex.withLock {
            ctx.sink.abort()
            ctx.sink.close()
        }
        _events.tryEmit(
            TransportEvent.TransferCompleted(
                TransferCompletedEvent(TransferDirection.Receive, transferId, false, reason, emptyList(), ctx.items)
            )
        )
        updateConnectedState()
    }

    private suspend fun heartbeatLoop() {
        while (started && listener != null) {
            delay(2_000)
            if (pair != null && System.currentTimeMillis() - lastPeerHeartbeatMs > 5_000L) {
                releasePair(Notice(NoticeCode.WAITING))
            }
        }
    }

    private suspend fun releasePair(detail: Notice) {
        val activeIncoming = stateMutex.withLock {
            pair = null
            val inc = incoming
            incoming = null
            inc
        }
        if (activeIncoming != null) {
            activeIncoming.mutex.withLock {
                activeIncoming.sink.abort()
                activeIncoming.sink.close()
            }
            _events.tryEmit(
                TransportEvent.TransferCompleted(
                    TransferCompletedEvent(TransferDirection.Receive, activeIncoming.transferId, false, Notice(NoticeCode.CONNECTION_LOST), emptyList(), activeIncoming.items)
                )
            )
        }
        if (listener != null) {
            _state.value = TransportSnapshot(ConnectionState.WaitingForPeer, detail, null, false)
        }
    }

    private fun updateConnectedState() {
        if (!started) return
        val session = pair
        if (session != null) {
            val shortFp = CryptoCodec.formatShortFingerprint(CryptoCodec.publicKeyFingerprint(session.peerPublicKey))
            _state.value = _state.value.copy(
                connectionState = ConnectionState.Connected,
                statusDetail = Notice(NoticeCode.CONNECTED_TO, session.peerName),
                connectedPeer = PeerInfo(session.peerDeviceId, session.peerName, shortFp),
                isTransferring = false
            )
        } else if (listener != null) {
            _state.value = _state.value.copy(
                connectionState = ConnectionState.WaitingForPeer,
                statusDetail = Notice(NoticeCode.WAITING),
                connectedPeer = null,
                isTransferring = false
            )
        }
    }

    private fun matchesPair(pairId: String, sessionToken: String, remoteIp: String): Boolean {
        val current = pair ?: return false
        return current.pairId == pairId &&
            CryptoCodec.fixedTimeEqualsAscii(current.sessionToken, sessionToken) &&
            current.peerIp == remoteIp
    }

    private fun isValidPublicKeyForDevice(publicKey: ByteArray, claimedDeviceId: String, selfDeviceId: String): Boolean =
        runCatching {
            val computed = CryptoCodec.deviceId(publicKey)
            computed.equals(claimedDeviceId, ignoreCase = true) && !computed.equals(selfDeviceId, ignoreCase = true)
        }.getOrDefault(false)

    private fun pruneIgnoredPeers() {
        val now = System.currentTimeMillis()
        ignoredDiscoveryIds.entries.removeIf { it.value <= now }
    }

    private fun cancelPendingConfirmations() {
        pendingConfirmations.values.forEach { it.complete(false) }
        pendingConfirmations.clear()
        _state.value = _state.value.copy(pendingPairConfirmation = null)
    }

    private fun updateState(connectionState: ConnectionState, detail: Notice, transferring: Boolean) {
        _state.value = _state.value.copy(
            connectionState = connectionState,
            statusDetail = detail,
            isTransferring = transferring
        )
    }

    private fun reportProgress(
        direction: TransferDirection,
        stage: Notice,
        completedBytes: Long,
        totalBytes: Long,
        completedChunks: Int,
        totalChunks: Int
    ) {
        _state.value = _state.value.copy(
            progress = TransferProgress(direction, stage, completedBytes, totalBytes, completedChunks, totalChunks)
        )
    }

    private fun readReply(input: DataInputStream): LanProtocolReply {
        val frame = LanProtocol.readFrame(input)
        if (frame.type != LanFrameType.Reply) throw TransportException(Notice(NoticeCode.BAD_REPLY))
        return LanProtocol.decode(frame.payload, LanProtocolReply::class.java)
    }

    private fun computePairId(first: String, second: String): String =
        if (first < second) "$first-$second" else "$second-$first"

    private data class LanPairSession(
        val pairId: String,
        val sessionToken: String,
        val peerDeviceId: String,
        val peerName: String,
        val peerDiscoveryId: String,
        val peerPublicKey: ByteArray,
        val peerIp: String,
        val peerPort: Int
    )

    private class ReceiveContext(
        val transferId: String,
        val manifest: TransferManifest,
        val sink: StagingSink,
        val items: List<TransferItemInfo>
    ) {
        val completed = BooleanArray(manifest.totalChunks)
        val checksums = manifest.entries.filter { it.type == "file" }.associate { it.path to Crc32() }.toMutableMap()
        val verifiedFiles = HashSet<String>()
        val mutex = Mutex()
        var nextChunkIndex = 0
        var completedBytes = 0L
        var integrityFailed = false
    }
}
