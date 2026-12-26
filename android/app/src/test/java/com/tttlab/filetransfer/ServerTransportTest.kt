package com.tttlab.filetransfer

import com.google.gson.JsonObject
import com.tttlab.filetransfer.core.Notice
import com.tttlab.filetransfer.core.NoticeCode
import com.tttlab.filetransfer.core.identity.Base64Url
import com.tttlab.filetransfer.core.identity.CryptoCodec
import com.tttlab.filetransfer.core.identity.IdentityKeyProvider
import com.tttlab.filetransfer.core.storage.AppSettings
import com.tttlab.filetransfer.core.storage.FileInboxExporter
import com.tttlab.filetransfer.core.storage.InMemorySettingsRepository
import com.tttlab.filetransfer.core.storage.ServerSettings
import com.tttlab.filetransfer.core.transport.ConnectionState
import com.tttlab.filetransfer.core.transport.TransportEvent
import com.tttlab.filetransfer.core.transport.TransportException
import com.tttlab.filetransfer.core.transport.server.ApiException
import com.tttlab.filetransfer.core.transport.server.EnrollmentCreateRequest
import com.tttlab.filetransfer.core.transport.server.EnrollmentCreatedResponse
import com.tttlab.filetransfer.core.transport.server.EnrollmentStatusResponse
import com.tttlab.filetransfer.core.transport.server.OkHttpServerApi
import com.tttlab.filetransfer.core.transport.server.PeerResponse
import com.tttlab.filetransfer.core.transport.server.ServerApi
import com.tttlab.filetransfer.core.transport.server.ServerEventMessage
import com.tttlab.filetransfer.core.transport.server.ServerTransport
import com.tttlab.filetransfer.core.transport.server.SessionResponse
import com.tttlab.filetransfer.core.transport.server.TransferCreateRequest
import com.tttlab.filetransfer.core.transport.server.TransferResponse
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import okhttp3.OkHttpClient
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test
import java.io.BufferedReader
import java.io.File
import java.io.InputStreamReader
import java.net.ServerSocket
import java.nio.charset.StandardCharsets
import java.nio.file.Files
import java.security.MessageDigest
import java.time.Instant
import java.util.Base64
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import kotlin.concurrent.thread

private class FakeRelayState(val rootPublicKeyB64: String) {
    val peers = ConcurrentHashMap<String, PeerResponse>()
    val apis = ConcurrentHashMap<String, FakeServerApi>()
    val transfers = ConcurrentHashMap<String, TransferResponse>()
    val manifests = ConcurrentHashMap<String, ByteArray>()
    val chunks = ConcurrentHashMap<String, ByteArray>()
    val commits = ConcurrentHashMap<String, ByteArray>()
    val manifestHits = ConcurrentHashMap<String, AtomicInteger>()
    val deletedTransferIds = ConcurrentHashMap.newKeySet<String>()
    @Volatile var injectPayloadNotFoundOnce = false
    @Volatile var suppressCompletedEvent = false
    @Volatile var suppressPeerHandshake = false
    @Volatile var delayedCompletedMs: Long? = null
    @Volatile var terminalHttpOverride: Pair<Int, String>? = null
    @Volatile var failNextSetRole = false

    fun emitToAll(type: String, transferId: String) {
        val data = JsonObject().apply { addProperty("transferId", transferId) }
        val event = ServerEventMessage(type, Instant.now().toString(), data)
        apis.values.forEach { it.onEvent?.invoke(event) }
    }
}

private class FakeServerApi(
    private val relay: FakeRelayState,
    private val selfDeviceId: String,
    private val selfPeer: PeerResponse
) : ServerApi {
    override var onEvent: ((ServerEventMessage) -> Unit)? = null
    override var onConnectionLost: (() -> Unit)? = null
    override var isConnected: Boolean = false

    override fun createEnrollment(request: EnrollmentCreateRequest): EnrollmentCreatedResponse = error("unused")
    override fun getEnrollment(id: String, credential: String): EnrollmentStatusResponse = error("unused")

    override fun connect(settings: AppSettings, identity: IdentityKeyProvider): SessionResponse {
        isConnected = true
        relay.peers[selfDeviceId] = selfPeer
        relay.apis[selfDeviceId] = this
        return SessionResponse("tok-$selfDeviceId", selfDeviceId, selfPeer.deviceName)
    }

    override fun disconnect() {
        isConnected = false
        relay.peers.remove(selfDeviceId)
        relay.apis.remove(selfDeviceId)
    }

    override fun getPeer(): PeerResponse? = relay.peers.entries.firstOrNull { it.key != selfDeviceId }?.value

    override fun setRole(role: String) {
        if (relay.failNextSetRole) {
            relay.failNextSetRole = false
            throw TransportException(Notice(NoticeCode.DETAIL, "setRole failed"))
        }
        relay.peers[selfDeviceId] = selfPeer.copy(role = role)
    }

    override fun createTransfer(request: TransferCreateRequest): TransferResponse {
        val now = Instant.now().toString()
        val expires = Instant.now().plusSeconds(60).toString()
        val resp = TransferResponse(request.transferId, selfDeviceId, request.receiverDeviceId, request.totalBytes, request.totalChunks, now, expires, request.handshake, null, "created")
        relay.transfers[request.transferId] = resp
        if (!relay.suppressPeerHandshake) {
            relay.emitToAll("transfer.created", request.transferId)
        }
        return resp
    }

    override fun getTransfer(id: String): TransferResponse {
        relay.transfers[id]?.let { return it }
        relay.terminalHttpOverride?.let { (status, code) ->
            throw ApiException(code, status)
        }
        throw ApiException("TRANSFER_NOT_FOUND", 404)
    }

    override fun putPeerHandshake(id: String, handshake: ByteArray) {
        val cur = relay.transfers[id] ?: throw ApiException("TRANSFER_NOT_FOUND", 404)
        relay.transfers[id] = cur.copy(peerHandshake = Base64Url.encode(handshake))
        relay.emitToAll("transfer.handshake", id)
    }

    override fun putManifest(id: String, data: ByteArray) {
        relay.manifests[id] = data
        relay.emitToAll("manifest.available", id)
    }

    override fun getManifest(id: String): ByteArray {
        val count = relay.manifestHits.computeIfAbsent(id) { AtomicInteger(0) }.incrementAndGet()
        if (relay.injectPayloadNotFoundOnce && count == 1) {
            relay.injectPayloadNotFoundOnce = false
            throw ApiException("PAYLOAD_NOT_FOUND", 404)
        }
        return relay.manifests[id] ?: throw ApiException("PAYLOAD_NOT_FOUND", 404)
    }

    override fun putChunk(id: String, index: Int, data: ByteArray) {
        relay.chunks["$id:$index"] = data
        relay.emitToAll("chunk.available", id)
    }

    override fun getChunk(id: String, index: Int): ByteArray =
        relay.chunks["$id:$index"] ?: throw ApiException("PAYLOAD_NOT_FOUND", 404)

    override fun putCommit(id: String, data: ByteArray) {
        relay.commits[id] = data
        relay.emitToAll("transfer.committed", id)
    }

    override fun getCommit(id: String): ByteArray =
        relay.commits[id] ?: throw ApiException("COMMIT_NOT_FOUND", 404)

    override fun acknowledge(id: String) {
        relay.transfers.remove(id)
        val delayMs = relay.delayedCompletedMs
        if (delayMs != null) {
            thread(isDaemon = true) {
                Thread.sleep(delayMs)
                relay.emitToAll("transfer.completed", id)
            }
            return
        }
        if (!relay.suppressCompletedEvent) {
            relay.emitToAll("transfer.completed", id)
        }
    }

    override fun deleteTransfer(id: String) {
        relay.deletedTransferIds.add(id)
        relay.transfers.remove(id)
        relay.emitToAll("transfer.deleted", id)
    }

    override fun close() {
        disconnect()
    }
}

class ServerTransportTest {
    private data class ServerFixture(
        val tempRoot: File,
        val keyProvider: TestIdentityKeyProvider,
        val relay: FakeRelayState,
        val aId: String,
        val bId: String,
        val peerA: PeerResponse,
        val peerB: PeerResponse,
        val settingsA: InMemorySettingsRepository,
        val settingsB: InMemorySettingsRepository
    )

    private fun createFixture(): ServerFixture {
        val tempRoot = Files.createTempDirectory("ft-srv-test-").toFile()
        val keyProvider = TestIdentityKeyProvider()
        val rootAlias = keyProvider.ensureKey("root")
        val rootPubB64 = Base64Url.encode(keyProvider.exportPublicKey(rootAlias))
        val aAlias = keyProvider.ensureKey("devA")
        val bAlias = keyProvider.ensureKey("devB")
        val aId = CryptoCodec.deviceId(keyProvider.exportPublicKey(aAlias))
        val bId = CryptoCodec.deviceId(keyProvider.exportPublicKey(bAlias))
        val (aCert, aSig) = keyProvider.generateCertificate(keyProvider.exportPublicKey(aAlias), rootAlias, 1L)
        val (bCert, bSig) = keyProvider.generateCertificate(keyProvider.exportPublicKey(bAlias), rootAlias, 2L)
        val relay = FakeRelayState(rootPubB64)
        val peerA = PeerResponse(aId, "A", "receive", Base64Url.encode(aCert), Base64Url.encode(aSig))
        val peerB = PeerResponse(bId, "B", "receive", Base64Url.encode(bCert), Base64Url.encode(bSig))
        val settingsA = InMemorySettingsRepository(
            AppSettings(deviceName = "A", identityKeyAlias = aAlias, server = ServerSettings("https://example.invalid", "A".repeat(43) + "=", aId, Base64Url.encode(aCert), Base64Url.encode(aSig), rootPubB64))
        )
        val settingsB = InMemorySettingsRepository(
            AppSettings(deviceName = "B", identityKeyAlias = bAlias, server = ServerSettings("https://example.invalid", "A".repeat(43) + "=", bId, Base64Url.encode(bCert), Base64Url.encode(bSig), rootPubB64))
        )
        return ServerFixture(tempRoot, keyProvider, relay, aId, bId, peerA, peerB, settingsA, settingsB)
    }

    @Test
    fun consecutiveTransfersAndTerminalStatusMapping(): Unit = runBlocking {
        val f = createFixture()
        f.relay.injectPayloadNotFoundOnce = true
        val transportA = ServerTransport(f.settingsA, f.keyProvider, File(f.tempRoot, "sA"), { FileInboxExporter(File(f.tempRoot, "iA")) }, { _, _ -> FakeServerApi(f.relay, f.aId, f.peerA) })
        val transportB = ServerTransport(f.settingsB, f.keyProvider, File(f.tempRoot, "sB"), { FileInboxExporter(File(f.tempRoot, "iB")) }, { _, _ -> FakeServerApi(f.relay, f.bId, f.peerB) })

        try {
            transportA.start()
            transportB.start()

            val receivedTexts = kotlinx.coroutines.channels.Channel<String>(kotlinx.coroutines.channels.Channel.UNLIMITED)
            val collector = async(kotlinx.coroutines.Dispatchers.Default) {
                transportB.events.collect { ev ->
                    if (ev is TransportEvent.TextReceived) receivedTexts.trySend(ev.event.text)
                }
            }
            delay(50)
            transportA.sendText("first message")
            assertEquals("first message", withTimeout(8_000) { receivedTexts.receive() })

            transportA.sendText("second message\r\nline2")
            assertEquals("second message\r\nline2", withTimeout(8_000) { receivedTexts.receive() })
            collector.cancel()

            f.relay.suppressCompletedEvent = true
            f.relay.terminalHttpOverride = 410 to "TRANSFER_COMPLETED"
            transportA.sendText("completed via 410")

            for (code in listOf("TRANSFER_DELETED", "TRANSFER_EXPIRED", "TRANSFER_REPLACED")) {
                f.relay.terminalHttpOverride = 410 to code
                try {
                    transportA.sendText("fail $code")
                    fail("Expected failure for 410 $code")
                } catch (ex: ApiException) {
                    assertEquals(410, ex.statusCode)
                    assertEquals(code, ex.code)
                }
            }

            f.relay.terminalHttpOverride = 404 to "TRANSFER_NOT_FOUND"
            try {
                transportA.sendText("fail 404")
                fail("Expected sender to fail on plain 404 without transfer.completed")
            } catch (ex: ApiException) {
                assertEquals(404, ex.statusCode)
                assertEquals("TRANSFER_NOT_FOUND", ex.code)
            }

            f.relay.delayedCompletedMs = 100L
            transportA.sendText("succeed delayed ws completed")
        } finally {
            transportA.stop()
            transportB.stop()
            transportA.shutdown()
            transportB.shutdown()
            f.tempRoot.deleteRecursively()
        }
    }

    @Test
    fun reconnectsAfterConnectionLostAndSetRoleFailureAndTimesOutHandshake(): Unit = runBlocking {
        val f = createFixture()
        val createdApis = AtomicInteger(0)
        val transportA = ServerTransport(
            f.settingsA,
            f.keyProvider,
            File(f.tempRoot, "sA"),
            { FileInboxExporter(File(f.tempRoot, "iA")) },
            { _, _ ->
                createdApis.incrementAndGet()
                FakeServerApi(f.relay, f.aId, f.peerA)
            },
            handshakeTimeoutMs = 300L
        )
        val transportB = ServerTransport(
            f.settingsB,
            f.keyProvider,
            File(f.tempRoot, "sB"),
            { FileInboxExporter(File(f.tempRoot, "iB")) },
            { _, _ -> FakeServerApi(f.relay, f.bId, f.peerB) }
        )

        try {
            f.relay.failNextSetRole = true
            try {
                transportA.start()
                fail("Expected setRole failure on first start")
            } catch (_: TransportException) {
                assertEquals(ConnectionState.Error, transportA.state.value.connectionState)
            }
            transportA.start()
            assertEquals(2, createdApis.get())

            val activeApi = f.relay.apis.getValue(f.aId)
            activeApi.onConnectionLost?.invoke()
            withTimeout(2_000) { transportA.state.first { it.connectionState == ConnectionState.Error } }
            transportA.start()
            assertEquals(3, createdApis.get())

            transportB.start()
            f.relay.suppressPeerHandshake = true
            try {
                withTimeout(3_000) { transportA.sendText("handshake timeout") }
                fail("Expected handshake timeout")
            } catch (ex: TransportException) {
                assertEquals(NoticeCode.HANDSHAKE_TIMEOUT, ex.notice.code)
                assertTrue(f.relay.deletedTransferIds.isNotEmpty())
            }
        } finally {
            transportA.stop()
            transportB.stop()
            transportA.shutdown()
            transportB.shutdown()
            f.tempRoot.deleteRecursively()
        }
    }

    @Test
    fun okHttpServerApiWaitsForWebSocketOpenAndCleansUpOnFailure(): Unit {
        val f = createFixture()
        val wsOpenSent = AtomicBoolean(false)
        val deleteReceived = AtomicBoolean(false)
        val server = ServerSocket(0)
        val worker = thread(isDaemon = true) {
            while (!server.isClosed) {
                val sock = runCatching { server.accept() }.getOrNull() ?: break
                thread(isDaemon = true) {
                    runCatching {
                        sock.use { conn ->
                            val reader = BufferedReader(InputStreamReader(conn.getInputStream(), StandardCharsets.UTF_8))
                            val requestLine = reader.readLine() ?: return@use
                            val headers = HashMap<String, String>()
                            while (true) {
                                val line = reader.readLine() ?: break
                                if (line.isEmpty()) break
                                val idx = line.indexOf(':')
                                if (idx > 0) headers[line.substring(0, idx).trim().lowercase()] = line.substring(idx + 1).trim()
                            }
                            val out = conn.getOutputStream()
                            when {
                                requestLine.startsWith("POST /api/v1/sessions/challenge ") -> {
                                    val body = """{"sessionId":"${"00".repeat(16)}","challenge":"${Base64Url.encode(ByteArray(32) { 1 })}","serverTime":"2026-01-01T00:00:00Z","expiresAt":"2026-01-01T00:01:00Z"}"""
                                    writeHttp(out, "200 OK", "application/json", body)
                                }
                                requestLine.startsWith("POST /api/v1/sessions ") -> {
                                    val body = """{"accessToken":"tok-ws","deviceId":"${f.aId}","deviceName":"A"}"""
                                    writeHttp(out, "200 OK", "application/json", body)
                                }
                                requestLine.startsWith("GET /api/v1/events ") -> {
                                    Thread.sleep(250)
                                    val key = headers["sec-websocket-key"].orEmpty()
                                    val accept = Base64.getEncoder().encodeToString(
                                        MessageDigest.getInstance("SHA-1").digest((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").toByteArray(StandardCharsets.UTF_8))
                                    )
                                    wsOpenSent.set(true)
                                    out.write("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: $accept\r\n\r\n".toByteArray(StandardCharsets.UTF_8))
                                    out.flush()
                                    Thread.sleep(600)
                                }
                                requestLine.startsWith("DELETE /api/v1/sessions/current ") -> {
                                    deleteReceived.set(true)
                                    writeHttp(out, "204 No Content", "text/plain", "")
                                }
                            }
                        }
                    }
                }
            }
        }
        val api = OkHttpServerApi("http://127.0.0.1:${server.localPort}", OkHttpClient(), wsOpenTimeoutMs = 3_000L)
        try {
            api.connect(f.settingsA.load(), f.keyProvider)
            assertTrue("connect() must wait for WebSocket onOpen", wsOpenSent.get())
            api.close()
            assertTrue(deleteReceived.get())
        } finally {
            runCatching { api.close() }
            runCatching { server.close() }
            worker.join(1_000)
        }

        val failingServer = ServerSocket(0)
        val failDelete = AtomicBoolean(false)
        val failWorker = thread(isDaemon = true) {
            while (!failingServer.isClosed) {
                val sock = runCatching { failingServer.accept() }.getOrNull() ?: break
                thread(isDaemon = true) {
                    runCatching {
                        sock.use { conn ->
                            val reader = BufferedReader(InputStreamReader(conn.getInputStream(), StandardCharsets.UTF_8))
                            val requestLine = reader.readLine() ?: return@use
                            while (true) {
                                val line = reader.readLine() ?: break
                                if (line.isEmpty()) break
                            }
                            val out = conn.getOutputStream()
                            when {
                                requestLine.startsWith("POST /api/v1/sessions/challenge ") -> {
                                    val body = """{"sessionId":"${"01".repeat(16)}","challenge":"${Base64Url.encode(ByteArray(32) { 2 })}","serverTime":"2026-01-01T00:00:00Z","expiresAt":"2026-01-01T00:01:00Z"}"""
                                    writeHttp(out, "200 OK", "application/json", body)
                                }
                                requestLine.startsWith("POST /api/v1/sessions ") -> {
                                    val body = """{"accessToken":"tok-fail","deviceId":"${f.aId}","deviceName":"A"}"""
                                    writeHttp(out, "200 OK", "application/json", body)
                                }
                                requestLine.startsWith("GET /api/v1/events ") -> {
                                    writeHttp(out, "500 Internal Server Error", "application/json", """{"code":"WS_FAIL"}""")
                                }
                                requestLine.startsWith("DELETE /api/v1/sessions/current ") -> {
                                    failDelete.set(true)
                                    writeHttp(out, "204 No Content", "text/plain", "")
                                }
                            }
                        }
                    }
                }
            }
        }
        val failingApi = OkHttpServerApi("http://127.0.0.1:${failingServer.localPort}", OkHttpClient(), wsOpenTimeoutMs = 2_000L)
        try {
            try {
                failingApi.connect(f.settingsA.load(), f.keyProvider)
                fail("Expected connect() failure when WebSocket upgrade fails")
            } catch (_: TransportException) {
                assertFalse(failingApi.isConnected)
                assertTrue(failDelete.get())
            }
        } finally {
            runCatching { failingApi.close() }
            runCatching { failingServer.close() }
            failWorker.join(1_000)
            f.tempRoot.deleteRecursively()
        }
    }

    private fun writeHttp(out: java.io.OutputStream, status: String, contentType: String, body: String) {
        val bytes = body.toByteArray(StandardCharsets.UTF_8)
        val header = "HTTP/1.1 $status\r\nContent-Type: $contentType\r\nContent-Length: ${bytes.size}\r\nConnection: close\r\n\r\n"
        out.write(header.toByteArray(StandardCharsets.UTF_8))
        if (bytes.isNotEmpty()) out.write(bytes)
        out.flush()
    }
}

