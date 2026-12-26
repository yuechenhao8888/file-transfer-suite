package com.tttlab.filetransfer.core.transport.server

import com.tttlab.filetransfer.core.Notice
import com.tttlab.filetransfer.core.NoticeCode
import com.tttlab.filetransfer.core.asNotice
import com.tttlab.filetransfer.core.identity.Base64Url
import com.tttlab.filetransfer.core.identity.CryptoCodec
import com.tttlab.filetransfer.core.identity.CryptoCodec.toHexLower
import com.tttlab.filetransfer.core.identity.EndpointHandshake
import com.tttlab.filetransfer.core.identity.IdentityKeyProvider
import com.tttlab.filetransfer.core.storage.AppSettings
import com.tttlab.filetransfer.core.storage.InboxExporter
import com.tttlab.filetransfer.core.storage.SettingsRepository
import com.tttlab.filetransfer.core.storage.SourcePlanner
import com.tttlab.filetransfer.core.storage.StagingSink
import com.tttlab.filetransfer.core.storage.TransferManifest
import com.tttlab.filetransfer.core.storage.TransferPlan
import com.tttlab.filetransfer.core.transport.ConnectionState
import com.tttlab.filetransfer.core.transport.FinalizedItem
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
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.io.File
import java.util.concurrent.ConcurrentHashMap

// Event-driven E2EE server relay transport using explicit transfer.completed termination and single-slot receive relay.
class ServerTransport(
    private val settingsRepository: SettingsRepository,
    private val identityProvider: IdentityKeyProvider,
    private val stagingBaseDir: File,
    private val exporterProvider: (AppSettings) -> InboxExporter,
    private val apiFactory: (String, String) -> ServerApi = { url, pin -> OkHttpServerApi(url, pin) },
    private val handshakeTimeoutMs: Long = DEFAULT_HANDSHAKE_TIMEOUT_MS
) : TransferTransport {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val lifecycleMutex = Mutex()
    private val apiLock = Any()
    private val transferMutex = Mutex()
    private val receiveQueueLock = Any()
    private val ownSentTransferIds = ConcurrentHashMap.newKeySet<String>()
    private val terminalEvents = ConcurrentHashMap<String, String>()
    private val transferSignals = ConcurrentHashMap<String, Channel<Unit>>()

    private val _state = MutableStateFlow(TransportSnapshot())
    private val _events = MutableSharedFlow<TransportEvent>(extraBufferCapacity = 64)

    @Volatile private var api: ServerApi? = null
    @Volatile private var activeSettings: AppSettings? = null
    @Volatile private var activeTransferId: String? = null
    @Volatile private var activeTransferJob: Job? = null
    @Volatile private var activeCancelledByServer = false
    private var pendingReceiveTransferId: String? = null
    private var receiveWorkerRunning = false
    @Volatile private var stopped = false

    override val mode: TransferMode = TransferMode.Server
    override val state: StateFlow<TransportSnapshot> = _state.asStateFlow()
    override val events: SharedFlow<TransportEvent> = _events.asSharedFlow()

    override suspend fun start() {
        withContext(Dispatchers.IO) {
            lifecycleMutex.withLock {
                val existing = synchronized(apiLock) { api }
                if (existing?.isConnected == true) return@withLock
                if (existing != null) {
                    synchronized(apiLock) {
                        if (api === existing) {
                            api = null
                            activeSettings = null
                        }
                    }
                    existing.onEvent = null
                    existing.onConnectionLost = null
                    runCatching { existing.close() }
                }
                stopped = false
                updateState(ConnectionState.Connecting, Notice(NoticeCode.STARTING_CONNECTION))
                val settings = settingsRepository.load()
                if (!settings.server.hasEndpointConfig) {
                    updateState(ConnectionState.Error, Notice(NoticeCode.SERVER_MISSING))
                    throw TransportException(Notice(NoticeCode.CONFIGURE_SERVER))
                }
                if (!settings.server.isAuthorized || !identityProvider.isAvailable(settings.identityKeyAlias)) {
                    updateState(ConnectionState.Error, Notice(NoticeCode.UNAUTHORIZED))
                    throw TransportException(Notice(NoticeCode.NEEDS_AUTHORIZATION))
                }
                StagingSink.cleanupStale(stagingBaseDir)
                val client = apiFactory(settings.server.serverUrl, settings.server.serverSpkiSha256)
                client.onEvent = ::onServerEvent
                client.onConnectionLost = { onConnectionLost(client) }
                try {
                    suspendCancellableCoroutine<Unit> { startup ->
                        startup.invokeOnCancellation { scope.launch { runCatching { client.disconnect() } } }
                        startup.resumeWith(runCatching {
                            client.connect(settings, identityProvider)
                            startup.context.ensureActive()
                            synchronized(apiLock) {
                                api = client
                                activeSettings = settings
                            }
                            client.setRole("receive")
                            startup.context.ensureActive()
                            refreshPeer()
                        })
                    }
                } catch (exception: Exception) {
                    synchronized(apiLock) {
                        if (api === client) {
                            api = null
                            activeSettings = null
                        }
                    }
                    client.onEvent = null
                    client.onConnectionLost = null
                    runCatching { client.close() }
                    updateState(ConnectionState.Error, Notice(NoticeCode.CONNECTION_FAILED))
                    throw exception
                }
            }
        }
    }

    override suspend fun stop() {
        withContext(Dispatchers.IO) {
            lifecycleMutex.withLock {
                stopped = true
                synchronized(receiveQueueLock) {
                    pendingReceiveTransferId = null
                }
                activeTransferJob?.cancel()
                val currentApi = synchronized(apiLock) {
                    val prev = api
                    api = null
                    activeSettings = null
                    prev
                }
                if (currentApi != null) {
                    currentApi.onEvent = null
                    currentApi.onConnectionLost = null
                    runCatching { currentApi.close() }
                }
                terminalEvents.clear()
                ownSentTransferIds.clear()
                transferSignals.values.forEach { it.close() }
                transferSignals.clear()
                StagingSink.cleanupStale(stagingBaseDir)
                _state.value = TransportSnapshot(ConnectionState.Disconnected, Notice(NoticeCode.DISCONNECTED))
            }
        }
    }

    override suspend fun sendFiles(plan: TransferPlan) {
        sendPlan(plan)
    }

    override suspend fun sendText(text: String) {
        sendPlan(SourcePlanner.buildText(text))
    }

    override suspend fun cancelCurrentTransfer() {
        val transferId = activeTransferId
        activeTransferJob?.cancel()
        val client = api
        if (transferId != null && client != null && client.isConnected) {
            withContext(Dispatchers.IO) {
                runCatching { client.deleteTransfer(transferId) }
            }
        }
    }

    override suspend fun respondToPairConfirmation(requestId: String, accepted: Boolean) = Unit

    fun shutdown() {
        scope.cancel()
    }

    private suspend fun sendPlan(plan: TransferPlan) {
        withContext(Dispatchers.IO) {
            val client = api ?: throw TransportException(Notice(NoticeCode.NO_SERVER))
            val settings = activeSettings ?: throw TransportException(Notice(NoticeCode.NO_SERVER))
            if (plan.manifest.version == 1 && plan.manifest.totalBytes > SourcePlanner.MAX_TRANSFER_BYTES) {
                throw TransportException(Notice(NoticeCode.SIZE_LIMIT))
            }
            if (!transferMutex.tryLock()) {
                throw TransportException(Notice(NoticeCode.BUSY))
            }
            val job = currentCoroutineContext()[Job]
            activeTransferJob = job
            activeCancelledByServer = false
            val isMessage = plan.manifest.version == 2
            val items = plan.manifest.entries
                .filter { it.type == "file" }
                .map { TransferItemInfo(it.path.substringAfterLast('/'), it.path, it.type, it.size) }
            var transferId: String? = null
            var completedOk = false
            var completionMessage = Notice(NoticeCode.TRANSFER_FAILED)
            var shouldKickReceive = false

            try {
                updateTransferState(if (isMessage) Notice(NoticeCode.SENDING_TEXT) else Notice(NoticeCode.PREPARING), true, null)
                client.setRole("send")
                val peer = waitForReceiverPeer(client, settings)
                validatePeerCertificate(peer, settings)

                val id = CryptoCodec.randomBytes(16).toHexLower()
                transferId = id
                ownSentTransferIds.add(id)
                activeTransferId = id
                terminalEvents.remove(id)
                val signal = getOrCreateSignal(id)

                if (!isMessage) {
                    _events.tryEmit(TransportEvent.TransferStarted(TransferDirection.Send, id, items, plan.sourceItemIds))
                }

                val sessionNonce = CryptoCodec.randomBytes(32)
                val noncePrefix = CryptoCodec.randomBytes(8)
                val ephemeral = CryptoCodec.newEphemeralKey()
                val myDeviceId = settings.server.deviceId!!
                val senderHandshake = CryptoCodec.createHandshake(
                    role = "sender",
                    deviceId = myDeviceId,
                    senderId = myDeviceId,
                    receiverId = peer.deviceId,
                    transferId = id,
                    ephemeralPublicKey = ephemeral.public.encoded,
                    sessionNonce = sessionNonce,
                    noncePrefix = noncePrefix,
                    certificate = settings.server.certificate!!,
                    rootSignature = settings.server.rootSignature!!,
                    identity = identityProvider,
                    identityKeyAlias = settings.identityKeyAlias!!
                )

                val totalChunks = plan.manifest.totalChunks
                val created = client.createTransfer(
                    TransferCreateRequest(
                        transferId = id,
                        receiverDeviceId = peer.deviceId,
                        totalBytes = plan.manifest.totalBytes,
                        totalChunks = totalChunks,
                        handshake = Base64Url.encode(CryptoCodec.serialize(senderHandshake))
                    )
                )
                val nowMs = System.currentTimeMillis()
                val parsedExpiryMs = runCatching { parseServerInstant(created.expiresAt).toEpochMilli() }.getOrNull()
                val handshakeDeadlineMs = if (parsedExpiryMs != null && parsedExpiryMs > nowMs) {
                    minOf(nowMs + handshakeTimeoutMs, parsedExpiryMs)
                } else {
                    nowMs + handshakeTimeoutMs
                }

                reportProgress(TransferDirection.Send, Notice(NoticeCode.AWAIT_CONFIRMATION), 0L, plan.manifest.totalBytes, 0, totalChunks)
                val transfer = waitForPeerHandshake(client, id, signal, handshakeDeadlineMs)
                val receiverHandshake = CryptoCodec.deserialize(
                    Base64Url.decode(transfer.peerHandshake!!),
                    EndpointHandshake::class.java
                )
                CryptoCodec.validateHandshake(
                    value = receiverHandshake,
                    role = "receiver",
                    expectedDeviceId = peer.deviceId,
                    senderId = myDeviceId,
                    receiverId = peer.deviceId,
                    transferId = id,
                    rootPublicKey = Base64Url.decode(settings.server.rootPublicKey!!)
                )
                if (receiverHandshake.sessionNonce != senderHandshake.sessionNonce ||
                    receiverHandshake.noncePrefix != senderHandshake.noncePrefix
                ) {
                    throw TransportException(Notice(NoticeCode.HANDSHAKE_MISMATCH))
                }

                CryptoCodec.deriveTransferKeys(ephemeral, receiverHandshake, id, myDeviceId, peer.deviceId).use { keys ->
                    val manifestDoc = ServerManifestDocument(plan.manifest.version, plan.manifest.topLevel, plan.manifest.entries)
                    val encryptedManifest = CryptoCodec.encryptBlob(
                        keys.manifest,
                        CryptoCodec.serialize(manifestDoc),
                        CryptoCodec.blobAad("manifest", id)
                    )
                    client.putManifest(id, encryptedManifest)

                    var completedBytes = 0L
                    var completedChunks = 0
                    if (isMessage) {
                        val encrypted = CryptoCodec.encryptChunk(
                            keys.content,
                            noncePrefix,
                            id,
                            myDeviceId,
                            peer.deviceId,
                            0,
                            plan.messageBytes!!,
                            totalChunks
                        )
                        client.putChunk(id, 0, encrypted)
                        completedBytes = plan.manifest.totalBytes
                        completedChunks = 1
                        reportProgress(TransferDirection.Send, Notice(NoticeCode.AWAIT_CONFIRMATION), completedBytes, plan.manifest.totalBytes, completedChunks, totalChunks)
                    } else {
                        for (file in plan.files) {
                            file.openStream().use { input ->
                                SourcePlanner.readExactChunks(input, file.entry.size) { indexOffset, plaintext ->
                                    throwIfTerminated(id)
                                    val chunkIndex = file.entry.firstChunk + indexOffset
                                    val encrypted = CryptoCodec.encryptChunk(
                                        keys.content,
                                        noncePrefix,
                                        id,
                                        myDeviceId,
                                        peer.deviceId,
                                        chunkIndex,
                                        plaintext,
                                        totalChunks
                                    )
                                    client.putChunk(id, chunkIndex, encrypted)
                                    completedBytes += plaintext.size
                                    completedChunks++
                                    reportProgress(TransferDirection.Send, Notice(NoticeCode.SENDING), completedBytes, plan.manifest.totalBytes, completedChunks, totalChunks)
                                }
                            }
                        }
                    }

                    val commitDoc = CommitDocument(2, plan.manifest.totalBytes, totalChunks)
                    val encryptedCommit = CryptoCodec.encryptBlob(
                        keys.commit,
                        CryptoCodec.serialize(commitDoc),
                        CryptoCodec.blobAad("commit", id)
                    )
                    client.putCommit(id, encryptedCommit)
                }

                reportProgress(TransferDirection.Send, Notice(NoticeCode.AWAIT_VERIFICATION), plan.manifest.totalBytes, plan.manifest.totalBytes, totalChunks, totalChunks)
                waitForCompletedTerminal(client, id, signal)

                completedOk = true
                completionMessage = if (isMessage) Notice(NoticeCode.TEXT_DELIVERED) else Notice(NoticeCode.SENT)
                reportProgress(TransferDirection.Send, completionMessage, plan.manifest.totalBytes, plan.manifest.totalBytes, totalChunks, totalChunks)
            } catch (exception: CancellationException) {
                val id = transferId
                val terminal = id?.let { terminalEvents[it] }
                if (activeCancelledByServer && terminal != null && terminal != "transfer.completed") {
                    val mapped = mapTerminalEvent(terminal)
                    completionMessage = mapped.asNotice(NoticeCode.INTERRUPTED)
                    throw mapped
                }
                completionMessage = Notice(NoticeCode.CANCELLED)
                if (id != null) runCatching { client.deleteTransfer(id) }
                throw exception
            } catch (exception: Exception) {
                completionMessage = exception.asNotice(NoticeCode.TRANSFER_FAILED)
                val id = transferId
                val isTerminalApiError = exception is ApiException && (exception.statusCode == 404 || exception.statusCode == 410)
                if (id != null && !isTerminalApiError && !terminalEvents.containsKey(id)) {
                    runCatching { client.deleteTransfer(id) }
                }
                throw exception
            } finally {
                val id = transferId
                if (id != null) {
                    terminalEvents.remove(id)
                    ownSentTransferIds.remove(id)
                    removeSignal(id)
                }
                activeTransferId = null
                activeTransferJob = null
                activeCancelledByServer = false
                transferMutex.unlock()
                if (id != null && !isMessage) {
                    _events.tryEmit(
                        TransportEvent.TransferCompleted(
                            TransferCompletedEvent(TransferDirection.Send, id, completedOk, completionMessage, emptyList(), items)
                        )
                    )
                }
                shouldKickReceive = restoreReceiveRoleIfIdle()
                if (shouldKickReceive) kickReceiveWorker()
            }
        }
    }

    private fun kickReceiveWorker() {
        if (stopped || api == null) return
        synchronized(receiveQueueLock) {
            if (receiveWorkerRunning || pendingReceiveTransferId == null) return
            receiveWorkerRunning = true
        }
        scope.launch { runReceiveLoop() }
    }

    private suspend fun runReceiveLoop() {
        while (!stopped && api != null) {
            val nextId = synchronized(receiveQueueLock) {
                val id = pendingReceiveTransferId
                pendingReceiveTransferId = null
                if (id == null) {
                    receiveWorkerRunning = false
                }
                id
            } ?: return
            val terminal = terminalEvents[nextId]
            if (terminal != null && terminal != "transfer.completed") continue
            receiveTransferCore(nextId)
        }
        synchronized(receiveQueueLock) { receiveWorkerRunning = false }
    }

    private suspend fun receiveTransferCore(transferId: String) {
        val client = api ?: return
        val settings = activeSettings ?: return
        transferMutex.lock()
        val existingTerminal = terminalEvents[transferId]
        if (stopped || api == null || (existingTerminal != null && existingTerminal != "transfer.completed")) {
            transferMutex.unlock()
            return
        }

        activeTransferId = transferId
        activeTransferJob = currentCoroutineContext()[Job]
        activeCancelledByServer = false
        val signal = getOrCreateSignal(transferId)
        var sink: StagingSink? = null
        var items: List<TransferItemInfo> = emptyList()
        var finalized: List<FinalizedItem> = emptyList()
        var receivedText: ReceivedTextEvent? = null
        var isMessage = false
        var completedOk = false
        var completionMessage = Notice(NoticeCode.RECEIVE_FAILED)

        try {
            val transfer = try {
                client.getTransfer(transferId)
            } catch (exception: ApiException) {
                if (exception.statusCode == 404 || exception.statusCode == 410) {
                    isMessage = true
                    return
                }
                throw exception
            }
            val myDeviceId = settings.server.deviceId!!
            if (!transfer.receiverDeviceId.equals(myDeviceId, ignoreCase = true)) {
                isMessage = true
                return
            }

            updateTransferState(Notice(NoticeCode.RECEIVING), true, null)
            val senderHandshake = CryptoCodec.deserialize(
                Base64Url.decode(transfer.handshake),
                EndpointHandshake::class.java
            )
            CryptoCodec.validateHandshake(
                value = senderHandshake,
                role = "sender",
                expectedDeviceId = transfer.senderDeviceId,
                senderId = transfer.senderDeviceId,
                receiverId = myDeviceId,
                transferId = transferId,
                rootPublicKey = Base64Url.decode(settings.server.rootPublicKey!!)
            )

            val noncePrefix = Base64Url.decode(senderHandshake.noncePrefix)
            val sessionNonce = Base64Url.decode(senderHandshake.sessionNonce)
            val ephemeral = CryptoCodec.newEphemeralKey()
            val responseHandshake = CryptoCodec.createHandshake(
                role = "receiver",
                deviceId = myDeviceId,
                senderId = transfer.senderDeviceId,
                receiverId = myDeviceId,
                transferId = transferId,
                ephemeralPublicKey = ephemeral.public.encoded,
                sessionNonce = sessionNonce,
                noncePrefix = noncePrefix,
                certificate = settings.server.certificate!!,
                rootSignature = settings.server.rootSignature!!,
                identity = identityProvider,
                identityKeyAlias = settings.identityKeyAlias!!
            )
            client.putPeerHandshake(transferId, CryptoCodec.serialize(responseHandshake))

            CryptoCodec.deriveTransferKeys(ephemeral, senderHandshake, transferId, transfer.senderDeviceId, myDeviceId).use { keys ->
                val encryptedManifest = pollEventDriven(transferId, signal) { client.getManifest(transferId) }
                val manifestDoc = CryptoCodec.deserialize(
                    CryptoCodec.decryptBlob(keys.manifest, encryptedManifest, CryptoCodec.blobAad("manifest", transferId)),
                    ServerManifestDocument::class.java
                )
                val manifest = TransferManifest(
                    version = manifestDoc.version,
                    topLevel = manifestDoc.topLevel,
                    entries = manifestDoc.entries,
                    totalBytes = transfer.totalBytes,
                    totalChunks = transfer.totalChunks
                )
                SourcePlanner.validateManifest(manifest)
                isMessage = manifest.version == 2

                if (isMessage) {
                    val encrypted = pollEventDriven(transferId, signal) { client.getChunk(transferId, 0) }
                    val plaintext = CryptoCodec.decryptChunk(
                        keys.content,
                        noncePrefix,
                        transferId,
                        transfer.senderDeviceId,
                        myDeviceId,
                        0,
                        encrypted,
                        Math.toIntExact(transfer.totalBytes),
                        transfer.totalChunks
                    )
                    val text = SourcePlanner.decodeStrictUtf8(plaintext)
                    val commitBytes = pollEventDriven(transferId, signal) { client.getCommit(transferId) }
                    val commit = CryptoCodec.deserialize(
                        CryptoCodec.decryptBlob(keys.commit, commitBytes, CryptoCodec.blobAad("commit", transferId)),
                        CommitDocument::class.java
                    )
                    if (commit.version != 2 || commit.totalBytes != transfer.totalBytes || commit.totalChunks != transfer.totalChunks) {
                        throw TransportException(Notice(NoticeCode.TEXT_INTEGRITY))
                    }
                    acknowledgeWithRetry(client, transferId)
                    completedOk = true
                    completionMessage = Notice(NoticeCode.RECEIVED_TEXT)
                    val senderName = _state.value.connectedPeer?.deviceName ?: transfer.senderDeviceId
                    receivedText = ReceivedTextEvent(text, System.currentTimeMillis(), senderName)
                    reportProgress(TransferDirection.Receive, completionMessage, transfer.totalBytes, transfer.totalBytes, 1, 1)
                    return
                }

                items = manifest.entries
                    .filter { it.type == "file" }
                    .map { TransferItemInfo(it.path.substringAfterLast('/'), it.path, it.type, it.size) }
                _events.tryEmit(TransportEvent.TransferStarted(TransferDirection.Receive, transferId, items))
                sink = StagingSink(stagingBaseDir, transferId)
                sink.prepareDirectories(manifest.entries)
                reportProgress(TransferDirection.Receive, Notice(NoticeCode.RECEIVING), 0L, transfer.totalBytes, 0, transfer.totalChunks)

                var completedBytes = 0L
                var completedChunks = 0
                val fileEntries = manifest.entries.filter { it.type == "file" }.sortedBy { it.firstChunk }
                for (entry in fileEntries) {
                    if (entry.chunkCount == 0) {
                        sink.createEmptyFile(entry)
                        continue
                    }
                    for (part in 0 until entry.chunkCount) {
                        currentCoroutineContext().ensureActive()
                        val index = entry.firstChunk + part
                        val expectedLen = minOf(SourcePlanner.CHUNK_SIZE.toLong(), entry.size - part.toLong() * SourcePlanner.CHUNK_SIZE).toInt()
                        val encrypted = pollEventDriven(transferId, signal) { client.getChunk(transferId, index) }
                        val plaintext = CryptoCodec.decryptChunk(
                            keys.content,
                            noncePrefix,
                            transferId,
                            transfer.senderDeviceId,
                            myDeviceId,
                            index,
                            encrypted,
                            expectedLen,
                            transfer.totalChunks
                        )
                        sink.writeFileChunk(entry, plaintext, part == 0, part == entry.chunkCount - 1)
                        completedBytes += plaintext.size
                        completedChunks++
                        reportProgress(TransferDirection.Receive, Notice(NoticeCode.RECEIVING), completedBytes, transfer.totalBytes, completedChunks, transfer.totalChunks)
                    }
                }

                val commitBytes = pollEventDriven(transferId, signal) { client.getCommit(transferId) }
                val commit = CryptoCodec.deserialize(
                    CryptoCodec.decryptBlob(keys.commit, commitBytes, CryptoCodec.blobAad("commit", transferId)),
                    CommitDocument::class.java
                )
                if (commit.version != 2 ||
                    commit.totalBytes != transfer.totalBytes ||
                    commit.totalChunks != transfer.totalChunks ||
                    completedBytes != transfer.totalBytes ||
                    completedChunks != transfer.totalChunks
                ) {
                    throw TransportException(Notice(NoticeCode.FILE_INTEGRITY))
                }

                finalized = sink.finalizeToInbox(manifest.topLevel, manifest.entries, exporterProvider(settings))
                acknowledgeWithRetry(client, transferId)
                completedOk = true
                completionMessage = Notice(NoticeCode.RECEIVED)
                reportProgress(TransferDirection.Receive, completionMessage, transfer.totalBytes, transfer.totalBytes, transfer.totalChunks, transfer.totalChunks)
            }
        } catch (_: CancellationException) {
            completionMessage = Notice(NoticeCode.RECEIVE_CANCELLED)
            sink?.abort()
            runCatching { client.deleteTransfer(transferId) }
        } catch (exception: Exception) {
            completionMessage = exception.asNotice(NoticeCode.RECEIVE_FAILED)
            sink?.abort()
            runCatching { client.deleteTransfer(transferId) }
        } finally {
            sink?.close()
            removeSignal(transferId)
            terminalEvents.remove(transferId)
            activeTransferId = null
            activeTransferJob = null
            activeCancelledByServer = false
            transferMutex.unlock()
            if (receivedText != null) {
                _events.tryEmit(TransportEvent.TextReceived(receivedText))
            }
            if (!isMessage) {
                _events.tryEmit(
                    TransportEvent.TransferCompleted(
                        TransferCompletedEvent(TransferDirection.Receive, transferId, completedOk, completionMessage, finalized, items)
                    )
                )
            }
            restoreReceiveRoleIfIdle()
        }
    }

    private suspend fun waitForReceiverPeer(client: ServerApi, settings: AppSettings): PeerResponse {
        while (true) {
            currentCoroutineContext().ensureActive()
            val peer = client.getPeer()
            if (peer != null && peer.role.equals("receive", ignoreCase = true)) {
                updatePeer(peer)
                return peer
            }
            if (peer != null &&
                peer.role.equals("send", ignoreCase = true) &&
                settings.server.deviceId!! > peer.deviceId
            ) {
                throw TransportException(Notice(NoticeCode.PEER_SENDING))
            }
            delay(500)
        }
    }

    private suspend fun waitForPeerHandshake(
        client: ServerApi,
        transferId: String,
        signal: Channel<Unit>,
        deadlineMs: Long
    ): TransferResponse {
        while (true) {
            currentCoroutineContext().ensureActive()
            throwIfTerminated(transferId)
            val transfer = client.getTransfer(transferId)
            if (!transfer.peerHandshake.isNullOrEmpty()) return transfer
            val remainingMs = deadlineMs - System.currentTimeMillis()
            if (remainingMs <= 0L) {
                throw TransportException(Notice(NoticeCode.HANDSHAKE_TIMEOUT))
            }
            waitSignalOrTimeout(signal, minOf(2_000L, remainingMs))
        }
    }

    private suspend fun waitForCompletedTerminal(client: ServerApi, transferId: String, signal: Channel<Unit>) {
        while (true) {
            currentCoroutineContext().ensureActive()
            val terminal = terminalEvents[transferId]
            if (terminal != null) {
                if (terminal == "transfer.completed") return
                throw mapTerminalEvent(terminal)
            }
            try {
                client.getTransfer(transferId)
            } catch (exception: ApiException) {
                if (exception.statusCode == 410) {
                    if (exception.code == "TRANSFER_COMPLETED") return
                    throw exception
                }
                if (exception.statusCode == 404) {
                    waitSignalOrTimeout(signal, DELAYED_COMPLETED_WAIT_MS)
                    val arrived = terminalEvents[transferId]
                    if (arrived != null) {
                        if (arrived == "transfer.completed") return
                        throw mapTerminalEvent(arrived)
                    }
                    throw ApiException("TRANSFER_NOT_FOUND", 404)
                }
                throw exception
            }
            waitSignalOrTimeout(signal, 2_000)
        }
    }

    private suspend fun <T> pollEventDriven(transferId: String, signal: Channel<Unit>, action: () -> T): T {
        while (true) {
            currentCoroutineContext().ensureActive()
            throwIfTerminated(transferId)
            try {
                return action()
            } catch (exception: ApiException) {
                if (exception.statusCode == 404 && exception.code in RETRYABLE_404_CODES) {
                    waitSignalOrTimeout(signal, 2_000)
                } else {
                    throw exception
                }
            }
        }
    }

    private suspend fun waitSignalOrTimeout(signal: Channel<Unit>, timeoutMs: Long) {
        withTimeoutOrNull(timeoutMs) { signal.receive() }
    }

    private fun onServerEvent(message: ServerEventMessage) {
        val transferId = message.data?.get("transferId")?.takeIf { it.isJsonPrimitive }?.asString
        when (message.type) {
            "seat.peer_joined", "seat.peer_left" -> {
                scope.launch { refreshPeer() }
            }
            "transfer.created" -> {
                if (!transferId.isNullOrEmpty() &&
                    api != null &&
                    !ownSentTransferIds.contains(transferId) &&
                    !transferId.equals(activeTransferId, ignoreCase = true)
                ) {
                    synchronized(receiveQueueLock) {
                        pendingReceiveTransferId = transferId
                    }
                    kickReceiveWorker()
                }
            }
            "transfer.handshake", "manifest.available", "chunk.available", "transfer.committed" -> {
                if (!transferId.isNullOrEmpty()) releaseSignal(transferId)
            }
            "transfer.completed", "transfer.deleted", "transfer.expired", "transfer.replaced" -> {
                if (!transferId.isNullOrEmpty()) {
                    terminalEvents[transferId] = message.type
                    if (message.type != "transfer.completed") {
                        synchronized(receiveQueueLock) {
                            if (transferId.equals(pendingReceiveTransferId, ignoreCase = true)) {
                                pendingReceiveTransferId = null
                            }
                        }
                    }
                    releaseSignal(transferId)
                    if (message.type != "transfer.completed" &&
                        transferId.equals(activeTransferId, ignoreCase = true)
                    ) {
                        activeCancelledByServer = true
                        activeTransferJob?.cancel()
                    }
                }
            }
        }
    }

    private fun onConnectionLost(lostClient: ServerApi) {
        if (stopped) return
        val shouldHandle = synchronized(apiLock) {
            if (api !== lostClient) return@synchronized false
            api = null
            activeSettings = null
            true
        }
        if (!shouldHandle) return
        lostClient.onEvent = null
        lostClient.onConnectionLost = null
        synchronized(receiveQueueLock) {
            pendingReceiveTransferId = null
        }
        activeTransferJob?.cancel()
        scope.launch(Dispatchers.IO) { runCatching { lostClient.close() } }
        _state.value = TransportSnapshot(ConnectionState.Error, Notice(NoticeCode.LOST))
    }

    private fun refreshPeer() {
        val client = api ?: return
        if (!client.isConnected) return
        val peer = runCatching { client.getPeer() }.getOrNull()
        synchronized(apiLock) {
            if (api !== client || !client.isConnected) return
            updatePeer(peer)
            if (!transferMutex.isLocked) {
                if (peer == null) updateState(ConnectionState.WaitingForPeer, Notice(NoticeCode.WAITING))
                else updateState(ConnectionState.Connected, Notice(NoticeCode.CONNECTED_TO, peer.deviceName))
            }
        }
    }

    private fun updatePeer(peer: PeerResponse?) {
        val next = peer?.let { PeerInfo(it.deviceId, it.deviceName) }
        _state.value = _state.value.copy(connectedPeer = next)
    }

    private fun restoreReceiveRoleIfIdle(): Boolean {
        val client = api
        if (stopped || client == null || !client.isConnected) return false
        val hasPending = synchronized(receiveQueueLock) { pendingReceiveTransferId != null }
        if (hasPending) return true
        repeat(2) {
            if (stopped || api !== client || transferMutex.isLocked) return false
            if (runCatching { client.setRole("receive") }.isSuccess) {
                refreshPeer()
                return false
            }
        }
        onConnectionLost(client)
        return false
    }

    private fun validatePeerCertificate(peer: PeerResponse, settings: AppSettings) {
        CryptoCodec.validateCertificate(
            peer.deviceId,
            Base64Url.decode(peer.certificate),
            Base64Url.decode(peer.rootSignature),
            Base64Url.decode(settings.server.rootPublicKey!!)
        )
    }

    private fun throwIfTerminated(transferId: String) {
        val terminal = terminalEvents[transferId]
        if (terminal != null && terminal != "transfer.completed") {
            throw mapTerminalEvent(terminal)
        }
    }

    private fun mapTerminalEvent(eventType: String): ApiException = when (eventType) {
        "transfer.expired" -> ApiException("TRANSFER_EXPIRED", 410)
        "transfer.replaced" -> ApiException("TRANSFER_REPLACED", 410)
        "transfer.deleted" -> ApiException("TRANSFER_DELETED", 410)
        else -> ApiException("TRANSFER_NOT_FOUND", 404)
    }

    private fun getOrCreateSignal(transferId: String): Channel<Unit> =
        transferSignals.computeIfAbsent(transferId) { Channel(Channel.CONFLATED) }

    private fun releaseSignal(transferId: String) {
        transferSignals[transferId]?.trySend(Unit)
    }

    private fun removeSignal(transferId: String) {
        transferSignals.remove(transferId)?.close()
    }

    private suspend fun acknowledgeWithRetry(client: ServerApi, transferId: String) {
        val delays = longArrayOf(50L, 100L, 200L, 400L)
        var attempt = 0
        while (true) {
            try {
                client.acknowledge(transferId)
                return
            } catch (exception: ApiException) {
                if (exception.statusCode == 409 && exception.code == "TRANSFER_INCOMPLETE" && attempt < delays.size) {
                    delay(delays[attempt])
                    attempt++
                } else {
                    throw exception
                }
            }
        }
    }

    private fun updateState(connectionState: ConnectionState, detail: Notice) {
        _state.value = _state.value.copy(
            connectionState = connectionState,
            statusDetail = detail,
            isTransferring = connectionState == ConnectionState.Transferring
        )
    }

    private fun updateTransferState(detail: Notice, transferring: Boolean, progress: TransferProgress?) {
        _state.value = _state.value.copy(
            connectionState = if (transferring) ConnectionState.Transferring else ConnectionState.Connected,
            statusDetail = detail,
            isTransferring = transferring,
            progress = progress ?: _state.value.progress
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

    companion object {
        const val DEFAULT_HANDSHAKE_TIMEOUT_MS = 45_000L
        const val DELAYED_COMPLETED_WAIT_MS = 500L
        val RETRYABLE_404_CODES = setOf("PAYLOAD_NOT_FOUND", "COMMIT_NOT_FOUND")
    }
}
