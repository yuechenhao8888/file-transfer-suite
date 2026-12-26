package com.tttlab.filetransfer.core.transport.direct

import android.content.Context
import android.net.Network
import com.tttlab.filetransfer.core.Notice
import com.tttlab.filetransfer.core.NoticeCode
import com.tttlab.filetransfer.core.asNotice
import com.tttlab.filetransfer.core.platform.AndroidWifiDirectManager
import com.tttlab.filetransfer.core.platform.DirectNetworkLink
import com.tttlab.filetransfer.core.platform.WifiDirectPlatform
import com.tttlab.filetransfer.core.storage.AppSettings
import com.tttlab.filetransfer.core.storage.Crc32
import com.tttlab.filetransfer.core.storage.DirectKnownDevice
import com.tttlab.filetransfer.core.storage.InboxExporter
import com.tttlab.filetransfer.core.storage.SettingsRepository
import com.tttlab.filetransfer.core.storage.SourcePlanner
import com.tttlab.filetransfer.core.storage.StagingSink
import com.tttlab.filetransfer.core.storage.TransferManifest
import com.tttlab.filetransfer.core.storage.TransferPlan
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
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.cancel
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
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
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.random.Random

// Frozen fallback Wi-Fi Direct transport unified onto TransferTransport, 2 MiB text, and StagingSink.
class WifiDirectTransport internal constructor(
    private val settingsRepository: SettingsRepository,
    private val stagingBaseDir: File,
    private val exporterProvider: (AppSettings) -> InboxExporter,
    private val wifiFactory: () -> WifiDirectPlatform,
    private val listenPort: Int = DirectProtocol.PORT,
    private val hostDiscoveryTimeoutRangeMs: LongRange = 35_000L..46_000L,
    private val pairConfirmTimeoutMs: Long = 60_000L,
    private val retryDelayRangeMs: LongRange = 700L..2_400L
) : TransferTransport {
    constructor(
        context: Context,
        settingsRepository: SettingsRepository,
        stagingBaseDir: File,
        exporterProvider: (AppSettings) -> InboxExporter
    ) : this(
        settingsRepository = settingsRepository,
        stagingBaseDir = stagingBaseDir,
        exporterProvider = exporterProvider,
        wifiFactory = { AndroidWifiDirectManager(context.applicationContext) }
    )

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val stateMutex = Mutex()
    private val active = AtomicBoolean(false)
    private val activeSockets = Collections.synchronizedSet(mutableSetOf<Socket>())

    private val _state = MutableStateFlow(TransportSnapshot())
    private val _events = MutableSharedFlow<TransportEvent>(extraBufferCapacity = 64)

    @Volatile private var wifi: WifiDirectPlatform? = null
    @Volatile private var server: ServerSocket? = null
    @Volatile private var serverJob: Job? = null
    @Volatile private var discoveryJob: Job? = null
    @Volatile private var heartbeatJob: Job? = null
    @Volatile private var currentPair: DirectPairSession? = null
    @Volatile private var pendingPair: PendingPair? = null
    @Volatile private var pairReady: CompletableDeferred<DirectPairSession>? = null
    @Volatile private var hostSession: String? = null
    @Volatile private var incoming: ReceiveContext? = null
    @Volatile private var incomingSocket: Socket? = null
    @Volatile private var outgoingSocket: Socket? = null
    @Volatile private var outgoing = false

    override val mode: TransferMode = TransferMode.WifiDirect
    override val state: StateFlow<TransportSnapshot> = _state.asStateFlow()
    override val events: SharedFlow<TransportEvent> = _events.asSharedFlow()

    val currentListenPort: Int get() = server?.localPort ?: 0

    override suspend fun start() {
        withContext(Dispatchers.IO) {
            if (!active.compareAndSet(false, true)) return@withContext
            StagingSink.cleanupStale(stagingBaseDir)
            try {
                val platform = ensureWifi()
                platform.ensureReady()
                val socket = ServerSocket(listenPort).apply { reuseAddress = true }
                server = socket
                serverJob = scope.launch { acceptLoop(socket) }
                discoveryJob = scope.launch { discoveryLoop() }
                updateState(ConnectionState.WaitingForPeer, Notice(NoticeCode.WAITING))
            } catch (exception: TransportException) {
                active.set(false)
                runCatching { server?.close() }
                server = null
                updateState(ConnectionState.Error, exception.asNotice(NoticeCode.STARTUP_FAILED))
                throw exception
            } catch (exception: Exception) {
                active.set(false)
                runCatching { server?.close() }
                server = null
                updateState(ConnectionState.Error, Notice(NoticeCode.STARTUP_FAILED))
                throw TransportException(Notice(NoticeCode.DIRECT_START), exception)
            }
        }
    }

    override suspend fun stop() {
        withContext(Dispatchers.IO) {
            if (!active.compareAndSet(true, false)) return@withContext
            withTimeoutOrNull(1_000L) {
                runCatching { sendDisconnect() }
            }
            closeAllActiveSockets()
            runCatching { server?.close() }
            server = null
            cancelCurrentTransfer()
            currentPair = null
            pendingPair = null
            pairReady?.cancel()
            pairReady = null
            hostSession = null
            discoveryJob?.cancelAndJoin()
            heartbeatJob?.cancelAndJoin()
            serverJob?.cancelAndJoin()
            runCatching { wifi?.release() }
            StagingSink.cleanupStale(stagingBaseDir)
            _state.value = TransportSnapshot(ConnectionState.Disconnected, Notice(NoticeCode.DISCONNECTED))
        }
    }

    override suspend fun respondToPairConfirmation(requestId: String, accepted: Boolean) {
        val pending = pendingPair ?: return
        if (pending.requestId != requestId) return
        _state.value = _state.value.copy(pendingPairConfirmation = null)
        if (!accepted) {
            pendingPair = null
            pairReady?.cancel(CancellationException("PAIR_REJECTED"))
            runCatching { wifi?.release() }
            updateState(ConnectionState.WaitingForPeer, Notice(NoticeCode.WAITING))
            return
        }
        pending.localConfirmed = true
        scope.launch {
            if (sendPairConfirmation(pending) && pendingPair === pending) completePendingPair()
        }
    }

    override suspend fun sendText(text: String) {
        withContext(Dispatchers.IO) {
            val pair = currentPair ?: throw TransportException(Notice(NoticeCode.NO_PEER))
            val plan = SourcePlanner.buildText(text)
            val crc = Crc32.compute(plan.messageBytes!!)
            val tag = DirectPairAuthentication.tag("text", pair.pairId, pair.linkId, text, crc.toString())
            val payload = DirectProtocol.validateJsonFrameSize(
                DirectTextMessage(pair.pairId, pair.linkId, text, crc, tag),
                NoticeCode.LARGE_MESSAGE
            )
            withTrackedSocket(pair, CONTROL_SOCKET_TIMEOUT_MS) { socket ->
                val output = DataOutputStream(socket.getOutputStream())
                val input = DataInputStream(socket.getInputStream())
                DirectProtocol.writeFrame(output, DirectFrameType.Text, payload)
                if (!readReply(input).accepted) throw TransportException(Notice(NoticeCode.TEXT_REJECTED))
            }
        }
    }

    override suspend fun sendFiles(plan: TransferPlan) {
        withContext(Dispatchers.IO) {
            val pair = stateMutex.withLock {
                val session = currentPair ?: throw TransportException(Notice(NoticeCode.NO_PEER))
                if (outgoing || incoming != null) throw TransportException(Notice(NoticeCode.BUSY))
                outgoing = true
                session
            }
            val transferId = UUID.randomUUID().toString().replace("-", "")
            val items = plan.manifest.entries
                .filter { it.type == "file" }
                .map { TransferItemInfo(it.path.substringAfterLast('/'), it.path, it.type, it.size) }
            var completedOk = false
            var completionMessage = Notice(NoticeCode.SEND_FAILED)
            try {
                _state.value = _state.value.copy(
                    connectionState = ConnectionState.Transferring,
                    statusDetail = Notice(NoticeCode.SENDING),
                    isTransferring = true
                )
                _events.tryEmit(TransportEvent.TransferStarted(TransferDirection.Send, transferId, items, plan.sourceItemIds))
                val offerTag = DirectPairAuthentication.tag("offer", pair.pairId, pair.linkId, transferId)
                val offerPayload = DirectProtocol.validateJsonFrameSize(
                    DirectTransferOffer(pair.pairId, pair.linkId, transferId, plan.manifest, offerTag),
                    NoticeCode.LARGE_MANIFEST
                )
                withTrackedSocket(pair, TRANSFER_SOCKET_TIMEOUT_MS) { conn ->
                    outgoingSocket = conn
                    val output = DataOutputStream(conn.getOutputStream())
                    val input = DataInputStream(conn.getInputStream())
                    DirectProtocol.writeFrame(output, DirectFrameType.TransferOffer, offerPayload)
                    if (!readReply(input).accepted) throw TransportException(Notice(NoticeCode.REJECTED))
                    var completedBytes = 0L
                    var completedChunks = 0
                    reportProgress(TransferDirection.Send, Notice(NoticeCode.SENDING), 0L, plan.manifest.totalBytes, 0, plan.manifest.totalChunks)
                    for (file in plan.files) {
                        val crc = Crc32()
                        file.openStream().use { stream ->
                            SourcePlanner.readExactChunks(stream, file.entry.size) { indexOffset, data ->
                                crc.update(data)
                                DirectProtocol.writeChunk(output, file.entry.firstChunk + indexOffset, data)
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
                        DirectProtocol.writeJson(
                            output,
                            DirectFrameType.FileComplete,
                            DirectFileComplete(transferId, file.entry.path, crc.value())
                        )
                    }
                    val completeTag = DirectPairAuthentication.tag("complete", pair.pairId, pair.linkId, transferId)
                    DirectProtocol.writeJson(
                        output,
                        DirectFrameType.TransferComplete,
                        DirectTransferComplete(pair.pairId, pair.linkId, transferId, completeTag)
                    )
                    if (!readReply(input).accepted) throw TransportException(Notice(NoticeCode.FILE_INTEGRITY))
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
                outgoingSocket = null
                outgoing = false
                _events.tryEmit(
                    TransportEvent.TransferCompleted(
                        TransferCompletedEvent(TransferDirection.Send, transferId, completedOk, completionMessage, emptyList(), items)
                    )
                )
                restoreState()
            }
        }
    }

    override suspend fun cancelCurrentTransfer() {
        runCatching { outgoingSocket?.close() }
        val ctx = stateMutex.withLock {
            runCatching { incomingSocket?.close() }
            incomingSocket = null
            incoming.also { incoming = null }
        }
        if (ctx != null && ctx.finished.compareAndSet(false, true)) {
            ctx.mutex.withLock {
                ctx.sink.abort()
                ctx.sink.close()
            }
            _events.tryEmit(
                TransportEvent.TransferCompleted(
                    TransferCompletedEvent(TransferDirection.Receive, ctx.transferId, false, Notice(NoticeCode.RECEIVE_CANCELLED), emptyList(), ctx.items)
                )
            )
        }
        restoreState()
    }

    suspend fun destroy() {
        if (active.get()) stop()
        wifi?.close()
        wifi = null
        scope.cancel()
    }

    private suspend fun discoveryLoop() {
        while (active.get() && currentCoroutineContext().isActive) {
            var shouldBackoff = false
            try {
                if (currentPair != null) {
                    delay(1_000)
                    continue
                }
                val platform = ensureWifi()
                platform.release()
                pendingPair = null
                pairReady = CompletableDeferred()
                hostSession = null
                updateState(ConnectionState.WaitingForPeer, Notice(NoticeCode.WAITING))
                val link = platform.tryJoin(localToken())
                if (link != null && link.peerToken != localToken()) {
                    runJoiner(link)
                } else {
                    runHost()
                }
            } catch (_: TimeoutCancellationException) {
                if (!active.get() || !currentCoroutineContext().isActive) break
                cleanupFailedDiscoveryAttempt()
                shouldBackoff = true
            } catch (_: CancellationException) {
                if (!active.get() || !currentCoroutineContext().isActive) break
                cleanupFailedDiscoveryAttempt()
                shouldBackoff = true
            } catch (exception: Exception) {
                if (active.get()) {
                    cleanupFailedDiscoveryAttempt()
                    _events.tryEmit(TransportEvent.ErrorNotice(exception.asNotice(NoticeCode.RETRYING)))
                    shouldBackoff = true
                }
            }
            if (shouldBackoff && active.get() && currentPair == null) {
                val backoffMs = randomInRange(retryDelayRangeMs)
                if (backoffMs > 0L) delay(backoffMs)
            }
        }
    }

    private suspend fun cleanupFailedDiscoveryAttempt() {
        pendingPair = null
        pairReady?.cancel()
        pairReady = null
        hostSession = null
        _state.value = _state.value.copy(pendingPairConfirmation = null)
        if (currentPair == null) {
            runCatching { wifi?.release() }
            if (active.get()) {
                updateState(ConnectionState.WaitingForPeer, Notice(NoticeCode.WAITING))
            }
        }
    }

    private suspend fun runHost() {
        val profile = DirectPairAuthentication.discoveryProfile(localToken())
        hostSession = UUID.randomUUID().toString().replace("-", "").take(8)
        updateState(ConnectionState.WaitingForPeer, Notice(NoticeCode.WAITING))
        ensureWifi().createGroup(profile)
        val timeout = randomInRange(hostDiscoveryTimeoutRangeMs)
        val ready = pairReady ?: return
        if (withTimeoutOrNull(timeout) { ready.await() } == null && pendingPair != null) {
            withTimeout(pairConfirmTimeoutMs) { ready.await() }
        }
    }

    private suspend fun runJoiner(link: DirectNetworkLink) {
        updateState(ConnectionState.Connecting, Notice(NoticeCode.CONNECTING_NOW))
        val settings = settingsRepository.load()
        val myToken = localToken()
        val hello = DirectPairHello(
            version = 1,
            deviceId = settings.directDeviceId,
            deviceName = settings.deviceName,
            deviceToken = myToken,
            expectedPeerToken = link.peerToken,
            linkId = "",
            authenticationTag = DirectPairAuthentication.tag("hello", settings.directDeviceId, settings.deviceName, myToken, link.peerToken)
        )
        withTrackedSocket(link.network, link.hostAddress, DirectProtocol.PORT, CONTROL_SOCKET_TIMEOUT_MS) { conn ->
            val output = DataOutputStream(conn.getOutputStream())
            val input = DataInputStream(conn.getInputStream())
            DirectProtocol.writeJson(output, DirectFrameType.PairHello, hello)
            val frame = DirectProtocol.readFrame(input)
            if (frame.type != DirectFrameType.PairWelcome) throw TransportException(Notice(NoticeCode.NO_RESPONSE))
            val welcome = DirectProtocol.decode(frame.payload, DirectPairWelcome::class.java)
            if (!welcome.accepted ||
                welcome.deviceId == null ||
                welcome.deviceName == null ||
                welcome.deviceToken != link.peerToken ||
                welcome.linkId == null ||
                welcome.authenticationTag == null
            ) {
                throw TransportException(Notice(NoticeCode.DECLINED))
            }
            if (DirectPairAuthentication.deviceToken(welcome.deviceId) != welcome.deviceToken ||
                !DirectPairAuthentication.verify(
                    welcome.authenticationTag,
                    "welcome",
                    welcome.deviceId,
                    welcome.deviceName,
                    welcome.deviceToken,
                    myToken,
                    welcome.linkId
                )
            ) {
                throw TransportException(Notice(NoticeCode.HOST_IDENTITY))
            }
            beginPendingPair(createSession(welcome.deviceId, welcome.deviceName, welcome.deviceToken, link.hostAddress, welcome.linkId, link.network))
        }
        val ready = pairReady ?: return
        withTimeout(pairConfirmTimeoutMs) { ready.await() }
    }

    private suspend fun acceptLoop(serverSocket: ServerSocket) {
        while (active.get() && !serverSocket.isClosed) {
            try {
                val client = serverSocket.accept().also(DirectProtocol::configure)
                trackSocket(client, CONTROL_SOCKET_TIMEOUT_MS)
                scope.launch { handleSocket(client) }
            } catch (_: Exception) {
                if (!active.get() || serverSocket.isClosed) break
            }
        }
    }

    private suspend fun handleSocket(socket: Socket) {
        var transfer: ReceiveContext? = null
        var transferFinished = false
        try {
            socket.use { conn ->
                val input = DataInputStream(conn.getInputStream())
                val output = DataOutputStream(conn.getOutputStream())
                val first = DirectProtocol.readFrame(input)
                when (first.type) {
                    DirectFrameType.PairHello -> {
                        val welcome = handlePairHello(DirectProtocol.decode(first.payload, DirectPairHello::class.java), conn)
                        DirectProtocol.writeJson(output, DirectFrameType.PairWelcome, welcome)
                    }
                    DirectFrameType.PairConfirm -> {
                        val (accepted, confirmed) = handlePairConfirmation(DirectProtocol.decode(first.payload, DirectPairConfirmation::class.java))
                        DirectProtocol.writeJson(output, DirectFrameType.Reply, DirectProtocolReply(accepted, confirmed = confirmed))
                    }
                    DirectFrameType.Ping -> {
                        val valid = validControl(DirectProtocol.decode(first.payload, DirectPairControl::class.java))
                        DirectProtocol.writeJson(output, DirectFrameType.Reply, DirectProtocolReply(valid))
                    }
                    DirectFrameType.Disconnect -> {
                        if (validControl(DirectProtocol.decode(first.payload, DirectPairControl::class.java))) {
                            releaseLink(Notice(NoticeCode.WAITING))
                        }
                    }
                    DirectFrameType.Text -> {
                        val ok = handleText(DirectProtocol.decode(first.payload, DirectTextMessage::class.java))
                        DirectProtocol.writeJson(output, DirectFrameType.Reply, DirectProtocolReply(ok, if (ok) null else "INVALID"))
                    }
                    DirectFrameType.TransferOffer -> {
                        runCatching { conn.soTimeout = TRANSFER_SOCKET_TIMEOUT_MS }
                        val offer = DirectProtocol.decode(first.payload, DirectTransferOffer::class.java)
                        transfer = beginIncoming(offer, conn)
                        DirectProtocol.writeJson(output, DirectFrameType.Reply, DirectProtocolReply(transfer != null, if (transfer == null) "BUSY" else null))
                        val ctx = transfer ?: return
                        while (true) {
                            val frame = DirectProtocol.readFrame(input)
                            when (frame.type) {
                                DirectFrameType.Chunk -> {
                                    if (frame.payload.size < 4) return
                                    val index = ByteBuffer.wrap(frame.payload, 0, 4).order(ByteOrder.BIG_ENDIAN).int
                                    val data = frame.payload.copyOfRange(4, frame.payload.size)
                                    if (!handleChunk(ctx, index, data)) return
                                }
                                DirectFrameType.FileComplete -> {
                                    val fc = DirectProtocol.decode(frame.payload, DirectFileComplete::class.java)
                                    if (!handleFileComplete(ctx, fc)) return
                                }
                                DirectFrameType.TransferComplete -> {
                                    val complete = DirectProtocol.decode(frame.payload, DirectTransferComplete::class.java)
                                    val ok = handleTransferComplete(ctx, complete)
                                    transferFinished = true
                                    DirectProtocol.writeJson(output, DirectFrameType.Reply, DirectProtocolReply(ok, if (ok) null else "INTEGRITY"))
                                    return
                                }
                                else -> return
                            }
                        }
                    }
                    else -> Unit
                }
            }
        } catch (_: Exception) {
        } finally {
            activeSockets.remove(socket)
            if (transfer != null && !transferFinished && transfer.finished.compareAndSet(false, true)) {
                transfer.mutex.withLock {
                    transfer.sink.abort()
                    transfer.sink.close()
                }
                if (incoming === transfer) incoming = null
                if (incomingSocket === socket) incomingSocket = null
                _events.tryEmit(
                    TransportEvent.TransferCompleted(
                        TransferCompletedEvent(TransferDirection.Receive, transfer.transferId, false, Notice(NoticeCode.RECEIVE_INTERRUPTED), emptyList(), transfer.items)
                    )
                )
                restoreState()
            }
        }
    }

    private fun handlePairHello(hello: DirectPairHello, socket: Socket): DirectPairWelcome {
        val settings = settingsRepository.load()
        val myToken = localToken()
        val sessionId = hostSession
        if (sessionId == null ||
            currentPair != null ||
            pendingPair != null ||
            hello.version != 1 ||
            hello.deviceToken == myToken ||
            hello.expectedPeerToken != myToken
        ) {
            return DirectPairWelcome(false, "BUSY")
        }
        if (DirectPairAuthentication.deviceToken(hello.deviceId) != hello.deviceToken ||
            !DirectPairAuthentication.verify(
                hello.authenticationTag,
                "hello",
                hello.deviceId,
                hello.deviceName,
                hello.deviceToken,
                hello.expectedPeerToken
            )
        ) {
            return DirectPairWelcome(false, "AUTH")
        }
        val linkId = DirectPairAuthentication.discoveryLinkId(hello.deviceToken, myToken, sessionId)
        beginPendingPair(createSession(hello.deviceId, hello.deviceName, hello.deviceToken, socket.inetAddress, linkId, null))
        val tag = DirectPairAuthentication.tag("welcome", settings.directDeviceId, settings.deviceName, myToken, hello.deviceToken, linkId)
        return DirectPairWelcome(true, null, settings.directDeviceId, settings.deviceName, myToken, linkId, tag)
    }

    private fun handlePairConfirmation(confirmation: DirectPairConfirmation): Pair<Boolean, Boolean> {
        val pending = pendingPair ?: return false to false
        if (confirmation.deviceId != pending.session.peerDeviceId ||
            confirmation.linkId != pending.session.linkId ||
            !DirectPairAuthentication.verify(confirmation.authenticationTag, "confirm-pair", confirmation.deviceId, confirmation.linkId)
        ) {
            return false to false
        }
        pending.remoteConfirmed = true
        val localConfirmed = pending.localConfirmed
        completePendingPair()
        return true to localConfirmed
    }

    private fun beginPendingPair(session: DirectPairSession) {
        if (currentPair != null) return
        val settings = settingsRepository.load()
        val trusted = settings.directKnownDevices.any { it.deviceId.equals(session.peerDeviceId, ignoreCase = true) }
        val requestId = UUID.randomUUID().toString().replace("-", "")
        val pending = PendingPair(requestId, session, trusted, false)
        pendingPair = pending
        if (trusted) {
            updateState(ConnectionState.Connecting, Notice(NoticeCode.CONNECTING_NOW))
            scope.launch { sendPairConfirmation(pending) }
        } else {
            val code = DirectPairAuthentication.confirmationCode(session.linkId, settings.directDeviceId, session.peerDeviceId)
            val shortId = session.peerDeviceId.take(12).uppercase()
            _state.value = _state.value.copy(
                connectionState = ConnectionState.AwaitingPairConfirmation,
                statusDetail = Notice(NoticeCode.CONFIRM_PEER, session.peerName),
                pendingPairConfirmation = PairConfirmationRequest(
                    requestId = requestId,
                    mode = TransferMode.WifiDirect,
                    peerDeviceId = session.peerDeviceId,
                    peerDeviceName = session.peerName,
                    shortFingerprint = shortId,
                    confirmationCode = code,
                    expiresAtEpochMs = System.currentTimeMillis() + 60_000L
                )
            )
        }
    }

    private suspend fun sendPairConfirmation(pending: PendingPair): Boolean {
        val settings = settingsRepository.load()
        val tag = DirectPairAuthentication.tag("confirm-pair", settings.directDeviceId, pending.session.linkId)
        val payload = DirectPairConfirmation(settings.directDeviceId, pending.session.linkId, tag)
        repeat(30) {
            if (pendingPair !== pending || currentPair != null) return false
            try {
                withTrackedSocket(pending.session, CONTROL_SOCKET_TIMEOUT_MS) { socket ->
                    val output = DataOutputStream(socket.getOutputStream())
                    val input = DataInputStream(socket.getInputStream())
                    DirectProtocol.writeJson(output, DirectFrameType.PairConfirm, payload)
                    val reply = readReply(input)
                    if (reply.accepted) {
                        if (reply.confirmed) {
                            pending.remoteConfirmed = true
                            completePendingPair()
                        }
                        return true
                    }
                }
            } catch (_: Exception) {
            }
            delay(500)
        }
        return false
    }

    private fun completePendingPair() {
        val pending = pendingPair ?: return
        if (!pending.localConfirmed || !pending.remoteConfirmed) return
        pendingPair = null
        currentPair = pending.session
        val now = System.currentTimeMillis()
        settingsRepository.update { current ->
            val filtered = current.directKnownDevices.filterNot { it.deviceId.equals(pending.session.peerDeviceId, ignoreCase = true) }
            current.copy(directKnownDevices = filtered + DirectKnownDevice(pending.session.peerDeviceId, pending.session.peerName, now))
        }
        _state.value = TransportSnapshot(
            connectionState = ConnectionState.Connected,
            statusDetail = Notice(NoticeCode.CONNECTED_TO, pending.session.peerName),
            connectedPeer = PeerInfo(pending.session.peerDeviceId, pending.session.peerName),
            isTransferring = false
        )
        pairReady?.complete(pending.session)
        heartbeatJob?.cancel()
        heartbeatJob = scope.launch { heartbeat(pending.session) }
    }

    private suspend fun heartbeat(session: DirectPairSession) {
        var failures = 0
        while (active.get() && currentPair === session) {
            delay(2_000)
            try {
                withTrackedSocket(session, CONTROL_SOCKET_TIMEOUT_MS) { socket ->
                    val output = DataOutputStream(socket.getOutputStream())
                    val input = DataInputStream(socket.getInputStream())
                    DirectProtocol.writeJson(output, DirectFrameType.Ping, control(session))
                    failures = if (readReply(input).accepted) 0 else failures + 1
                }
            } catch (_: Exception) {
                failures++
            }
            if (failures >= 3) {
                releaseLink(Notice(NoticeCode.WAITING))
                return
            }
        }
    }

    private suspend fun beginIncoming(offer: DirectTransferOffer, socket: Socket): ReceiveContext? {
        if (!validTransfer(offer.pairId, offer.linkId, offer.transferId, offer.authenticationTag, "offer")) {
            return null
        }
        return stateMutex.withLock {
            if (incoming != null || outgoing) return@withLock null
            var sink: StagingSink? = null
            try {
                SourcePlanner.validateManifest(offer.manifest, maxTransferBytes = null)
                val createdSink = StagingSink(stagingBaseDir, offer.transferId)
                sink = createdSink
                createdSink.prepareDirectories(offer.manifest.entries)
                val items = offer.manifest.entries
                    .filter { it.type == "file" }
                    .map { TransferItemInfo(it.path.substringAfterLast('/'), it.path, it.type, it.size) }
                ReceiveContext(offer.transferId, offer.manifest, createdSink, items).also { ctx ->
                    incoming = ctx
                    incomingSocket = socket
                    sink = null
                    _state.value = _state.value.copy(
                        connectionState = ConnectionState.Transferring,
                        statusDetail = Notice(NoticeCode.RECEIVING),
                        isTransferring = true
                    )
                    _events.tryEmit(TransportEvent.TransferStarted(TransferDirection.Receive, offer.transferId, items))
                    reportProgress(TransferDirection.Receive, Notice(NoticeCode.RECEIVING), 0L, offer.manifest.totalBytes, 0, offer.manifest.totalChunks)
                }
            } catch (_: Exception) {
                runCatching { sink?.abort() }
                runCatching { sink?.close() }
                null
            }
        }
    }

    private suspend fun handleChunk(ctx: ReceiveContext, index: Int, data: ByteArray): Boolean {
        if (index != ctx.nextChunkIndex || index !in 0 until ctx.manifest.totalChunks) return false
        val entry = ctx.manifest.entries.firstOrNull {
            it.type == "file" && index >= it.firstChunk && index < it.firstChunk + it.chunkCount
        } ?: return false
        val part = index - entry.firstChunk
        val expected = minOf(SourcePlanner.CHUNK_SIZE.toLong(), entry.size - part.toLong() * SourcePlanner.CHUNK_SIZE).toInt()
        if (data.size != expected) return false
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

    private suspend fun handleFileComplete(ctx: ReceiveContext, value: DirectFileComplete): Boolean {
        if (value.transferId != ctx.transferId) return false
        val entry = ctx.manifest.entries.firstOrNull { it.type == "file" && it.path == value.path } ?: return false
        return ctx.mutex.withLock {
            if ((entry.firstChunk until entry.firstChunk + entry.chunkCount).any { !ctx.completed[it] }) return@withLock false
            if (!ctx.verifiedFiles.add(entry.path)) return@withLock false
            if (ctx.checksums.getValue(entry.path).value() != value.crc32) {
                ctx.integrityFailed = true
            }
            true
        }
    }

    private suspend fun handleTransferComplete(ctx: ReceiveContext, complete: DirectTransferComplete): Boolean {
        if (!validTransfer(complete.pairId, complete.linkId, complete.transferId, complete.authenticationTag, "complete") ||
            complete.transferId != ctx.transferId
        ) {
            return false
        }
        if (!ctx.finished.compareAndSet(false, true)) return false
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
                    incomingSocket = null
                    ctx.sink.close()
                }
            }
        } finally {
            _events.tryEmit(
                TransportEvent.TransferCompleted(
                    TransferCompletedEvent(TransferDirection.Receive, ctx.transferId, ok, message, finalized, ctx.items)
                )
            )
            restoreState()
        }
        return ok
    }

    private fun handleText(message: DirectTextMessage): Boolean {
        val pair = currentPair ?: return false
        if (message.pairId != pair.pairId ||
            message.linkId != pair.linkId ||
            !DirectPairAuthentication.verify(
                message.authenticationTag,
                "text",
                message.pairId,
                message.linkId,
                message.text,
                message.crc32.toString()
            )
        ) {
            return false
        }
        return runCatching {
            val bytes = SourcePlanner.encodeStrictUtf8(message.text)
            if (Crc32.compute(bytes) != message.crc32) return false
            _events.tryEmit(TransportEvent.TextReceived(ReceivedTextEvent(message.text, System.currentTimeMillis(), pair.peerName)))
            true
        }.getOrDefault(false)
    }

    private suspend fun releaseLink(reason: Notice) {
        currentPair = null
        pendingPair = null
        pairReady?.cancel()
        pairReady = null
        cancelCurrentTransfer()
        wifi?.release()
        _state.value = TransportSnapshot(ConnectionState.WaitingForPeer, reason, null, false)
    }

    private fun sendDisconnect() {
        val pair = currentPair ?: return
        withTrackedSocket(pair.network, pair.peerAddress, pair.peerPort, 1_000, allowStopping = true) { socket ->
            DirectProtocol.writeJson(DataOutputStream(socket.getOutputStream()), DirectFrameType.Disconnect, control(pair))
        }
    }

    private fun control(pair: DirectPairSession): DirectPairControl {
        val id = settingsRepository.load().directDeviceId
        return DirectPairControl(pair.pairId, pair.linkId, id, DirectPairAuthentication.tag("control", pair.pairId, pair.linkId, id))
    }

    private fun validControl(control: DirectPairControl): Boolean = currentPair?.let {
        control.pairId == it.pairId &&
            control.linkId == it.linkId &&
            control.deviceId == it.peerDeviceId &&
            DirectPairAuthentication.verify(control.authenticationTag, "control", control.pairId, control.linkId, control.deviceId)
    } == true

    private fun validTransfer(pairId: String, linkId: String, transferId: String, tag: String, action: String): Boolean =
        currentPair?.let {
            pairId == it.pairId &&
                linkId == it.linkId &&
                DirectPairAuthentication.verify(tag, action, pairId, linkId, transferId)
        } == true

    private fun createSession(
        peerDeviceId: String,
        peerName: String,
        peerToken: String,
        address: InetAddress,
        linkId: String,
        network: Network?
    ): DirectPairSession {
        val myId = settingsRepository.load().directDeviceId
        return DirectPairSession(
            pairId = DirectPairAuthentication.pairId(myId, peerDeviceId),
            linkId = linkId,
            peerDeviceId = peerDeviceId,
            peerName = peerName,
            peerToken = peerToken,
            peerAddress = address,
            peerPort = DirectProtocol.PORT,
            network = network
        )
    }

    private fun localToken(): String = DirectPairAuthentication.deviceToken(settingsRepository.load().directDeviceId)

    private fun ensureWifi(): WifiDirectPlatform =
        wifi ?: synchronized(this) {
            wifi ?: wifiFactory().also { wifi = it }
        }

    private fun trackSocket(socket: Socket, readTimeoutMs: Int): Socket {
        runCatching { socket.soTimeout = readTimeoutMs }
        activeSockets.add(socket)
        return socket
    }

    private inline fun <T> withTrackedSocket(pair: DirectPairSession, timeoutMs: Int, block: (Socket) -> T): T =
        withTrackedSocket(pair.network, pair.peerAddress, pair.peerPort, timeoutMs, block = block)

    private inline fun <T> withTrackedSocket(
        network: Network?, address: InetAddress, port: Int, timeoutMs: Int,
        allowStopping: Boolean = false, block: (Socket) -> T
    ): T {
        val socket = ensureWifi().createSocket(network)
        return try {
            socket.use {
                DirectProtocol.configure(it)
                trackSocket(it, timeoutMs)
                if (!allowStopping && !active.get()) throw CancellationException("已停止")
                it.connect(InetSocketAddress(address, port), timeoutMs)
                block(it)
            }
        } finally {
            activeSockets.remove(socket)
        }
    }

    private fun closeAllActiveSockets() {
        val snapshot = synchronized(activeSockets) {
            activeSockets.toList().also { activeSockets.clear() }
        }
        snapshot.forEach { runCatching { it.close() } }
    }

    private fun randomInRange(range: LongRange): Long =
        if (range.first >= range.last) range.first else Random.nextLong(range.first, range.last + 1L)

    private fun restoreState() {
        if (!active.get()) return
        val session = currentPair
        if (session != null) {
            _state.value = _state.value.copy(
                connectionState = ConnectionState.Connected,
                statusDetail = Notice(NoticeCode.CONNECTED_TO, session.peerName),
                connectedPeer = PeerInfo(session.peerDeviceId, session.peerName),
                isTransferring = false
            )
        } else {
            _state.value = _state.value.copy(
                connectionState = ConnectionState.WaitingForPeer,
                statusDetail = Notice(NoticeCode.WAITING),
                connectedPeer = null,
                isTransferring = false
            )
        }
    }

    private fun updateState(state: ConnectionState, detail: Notice) {
        _state.value = _state.value.copy(connectionState = state, statusDetail = detail)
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

    private fun readReply(input: DataInputStream): DirectProtocolReply {
        val frame = DirectProtocol.readFrame(input)
        if (frame.type != DirectFrameType.Reply) throw TransportException(Notice(NoticeCode.BAD_REPLY))
        return DirectProtocol.decode(frame.payload, DirectProtocolReply::class.java)
    }

    private data class DirectPairSession(
        val pairId: String,
        val linkId: String,
        val peerDeviceId: String,
        val peerName: String,
        val peerToken: String,
        val peerAddress: InetAddress,
        val peerPort: Int,
        val network: Network?
    )

    private data class PendingPair(
        val requestId: String,
        val session: DirectPairSession,
        var localConfirmed: Boolean,
        var remoteConfirmed: Boolean
    )

    private class ReceiveContext(
        val transferId: String,
        val manifest: TransferManifest,
        val sink: StagingSink,
        val items: List<TransferItemInfo>
    ) {
        val finished = AtomicBoolean(false)
        val completed = BooleanArray(manifest.totalChunks)
        val checksums = manifest.entries.filter { it.type == "file" }.associate { it.path to Crc32() }.toMutableMap()
        val verifiedFiles = HashSet<String>()
        val mutex = Mutex()
        var nextChunkIndex = 0
        var completedBytes = 0L
        var integrityFailed = false
    }

    companion object {
        const val CONTROL_SOCKET_TIMEOUT_MS = 10_000
        const val TRANSFER_SOCKET_TIMEOUT_MS = 60_000
    }
}
