package com.tttlab.filetransfer.core.transport.server

import com.google.gson.GsonBuilder
import com.tttlab.filetransfer.core.Notice
import com.tttlab.filetransfer.core.NoticeCode
import com.tttlab.filetransfer.core.identity.Base64Url
import com.tttlab.filetransfer.core.identity.CryptoCodec
import com.tttlab.filetransfer.core.identity.IdentityKeyProvider
import com.tttlab.filetransfer.core.storage.AppSettings
import com.tttlab.filetransfer.core.storage.SettingsValidator
import com.tttlab.filetransfer.core.transport.TransportException
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import java.io.Closeable
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ExecutionException
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit
import java.util.concurrent.TimeoutException
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.SSLContext
import javax.net.ssl.X509TrustManager

interface ServerApi : Closeable {
    var onEvent: ((ServerEventMessage) -> Unit)?
    var onConnectionLost: (() -> Unit)?
    val isConnected: Boolean

    fun createEnrollment(request: EnrollmentCreateRequest): EnrollmentCreatedResponse
    fun getEnrollment(id: String, credential: String): EnrollmentStatusResponse
    fun connect(settings: AppSettings, identity: IdentityKeyProvider): SessionResponse
    fun disconnect()
    fun getPeer(): PeerResponse?
    fun setRole(role: String)
    fun createTransfer(request: TransferCreateRequest): TransferResponse
    fun getTransfer(id: String): TransferResponse
    fun putPeerHandshake(id: String, handshake: ByteArray)
    fun putManifest(id: String, data: ByteArray)
    fun getManifest(id: String): ByteArray
    fun putChunk(id: String, index: Int, data: ByteArray)
    fun getChunk(id: String, index: Int): ByteArray
    fun putCommit(id: String, data: ByteArray)
    fun getCommit(id: String): ByteArray
    fun acknowledge(id: String)
    fun deleteTransfer(id: String)
}

// OkHttp relay client enforcing SPKI SHA-256 certificate pinning and WebSocket event streaming.
class OkHttpServerApi private constructor(
    baseUrl: String,
    private val client: OkHttpClient,
    private val wsOpenTimeoutMs: Long
) : ServerApi {
    private val gson = GsonBuilder().disableHtmlEscaping().create()
    private val jsonType = "application/json; charset=utf-8".toMediaType()
    private val bytesType = "application/octet-stream".toMediaType()
    private val baseUrl: String = if (baseUrl.endsWith("/")) baseUrl else "$baseUrl/"
    private val heartbeatExecutor = Executors.newSingleThreadScheduledExecutor()

    @Volatile private var heartbeatFuture: ScheduledFuture<*>? = null
    @Volatile private var accessToken: String? = null
    @Volatile private var socket: WebSocket? = null
    @Volatile private var closing = false

    override var onEvent: ((ServerEventMessage) -> Unit)? = null
    override var onConnectionLost: (() -> Unit)? = null
    override val isConnected: Boolean get() = accessToken != null

    constructor(serverUrl: String, serverSpkiSha256: String) : this(
        baseUrl = SettingsValidator.validateServerEndpoint(serverUrl, serverSpkiSha256).first + "/",
        client = createPinnedClient(SettingsValidator.validateServerEndpoint(serverUrl, serverSpkiSha256).second),
        wsOpenTimeoutMs = DEFAULT_WS_OPEN_TIMEOUT_MS
    )

    internal constructor(
        baseUrl: String,
        client: OkHttpClient,
        wsOpenTimeoutMs: Long = DEFAULT_WS_OPEN_TIMEOUT_MS,
        testMarker: Boolean = true
    ) : this(baseUrl, client, wsOpenTimeoutMs)

    override fun createEnrollment(request: EnrollmentCreateRequest): EnrollmentCreatedResponse =
        postJson("api/v1/enrollments", request, null, EnrollmentCreatedResponse::class.java)

    override fun getEnrollment(id: String, credential: String): EnrollmentStatusResponse {
        val req = Request.Builder()
            .url(url("api/v1/enrollments/${safeSegment(id)}"))
            .header("Authorization", "Enrollment $credential")
            .get()
            .build()
        return execute(req).use { parseResponse(it, EnrollmentStatusResponse::class.java) }
    }

    override fun connect(settings: AppSettings, identity: IdentityKeyProvider): SessionResponse {
        val alias = settings.identityKeyAlias
        val deviceId = settings.server.deviceId
        if (!settings.server.isAuthorized || alias.isNullOrBlank() || deviceId.isNullOrBlank()) {
            throw TransportException(Notice(NoticeCode.NEEDS_AUTHORIZATION))
        }
        val challenge = postJson("api/v1/sessions/challenge", ChallengeRequest(deviceId), null, ChallengeResponse::class.java)
        val message = CryptoCodec.sessionMessage(
            deviceId,
            CryptoCodec.hexToBytes(challenge.sessionId),
            Base64Url.decode(challenge.challenge),
            parseServerInstant(challenge.serverTime).epochSecond
        )
        val signature = identity.sign(alias, message)
        val session = postJson(
            "api/v1/sessions",
            SessionCreateRequest(
                deviceId = deviceId,
                sessionId = challenge.sessionId,
                certificate = settings.server.certificate!!,
                rootSignature = settings.server.rootSignature!!,
                signature = Base64Url.encode(signature)
            ),
            null,
            SessionResponse::class.java
        )
        accessToken = session.accessToken
        startEvents()
        return session
    }

    override fun disconnect() {
        closing = true
        heartbeatFuture?.cancel(true)
        heartbeatFuture = null
        socket?.cancel()
        socket = null
        val token = accessToken
        accessToken = null
        client.dispatcher.cancelAll()
        if (token != null) {
            runCatching {
                val req = Request.Builder()
                    .url(url("api/v1/sessions/current"))
                    .header("Authorization", "Bearer $token")
                    .delete()
                    .build()
                client.newCall(req).execute().close()
            }
        }
    }

    override fun getPeer(): PeerResponse? = executeWithRetry {
        authorized("api/v1/sessions/peer").get().build()
    }.use { response ->
        if (response.code == 204) return@use null
        ensureSuccess(response)
        parseJson(response, PeerResponse::class.java)
    }

    override fun setRole(role: String) {
        executeWithRetry {
            authorized("api/v1/sessions/role").put(gson.toJson(RoleRequest(role)).toRequestBody(jsonType)).build()
        }.use(::ensureSuccess)
    }

    override fun createTransfer(request: TransferCreateRequest): TransferResponse =
        postJson("api/v1/transfers", request, requireToken(), TransferResponse::class.java)

    override fun getTransfer(id: String): TransferResponse =
        executeWithRetry {
            authorized("api/v1/transfers/${safeSegment(id)}").get().build()
        }.use { parseResponse(it, TransferResponse::class.java) }

    override fun putPeerHandshake(id: String, handshake: ByteArray) {
        executeWithRetry {
            authorized("api/v1/transfers/${safeSegment(id)}/handshake")
                .put(gson.toJson(HandshakeRequest(Base64Url.encode(handshake))).toRequestBody(jsonType))
                .build()
        }.use(::ensureSuccess)
    }

    override fun putManifest(id: String, data: ByteArray) =
        putBytes("api/v1/transfers/${safeSegment(id)}/manifest", data)

    override fun getManifest(id: String): ByteArray =
        getBytes("api/v1/transfers/${safeSegment(id)}/manifest")

    override fun putChunk(id: String, index: Int, data: ByteArray) =
        putBytes("api/v1/transfers/${safeSegment(id)}/chunks/$index", data)

    override fun getChunk(id: String, index: Int): ByteArray =
        getBytes("api/v1/transfers/${safeSegment(id)}/chunks/$index")

    override fun putCommit(id: String, data: ByteArray) {
        executeWithRetry {
            authorized("api/v1/transfers/${safeSegment(id)}/commit")
                .post(gson.toJson(CommitRequest(Base64Url.encode(data))).toRequestBody(jsonType))
                .build()
        }.use(::ensureSuccess)
    }

    override fun getCommit(id: String): ByteArray {
        val commit = executeWithRetry {
            authorized("api/v1/transfers/${safeSegment(id)}/commit").get().build()
        }.use { parseResponse(it, CommitRequest::class.java) }
        return Base64Url.decode(commit.data)
    }

    override fun acknowledge(id: String) {
        executeWithRetry {
            authorized("api/v1/transfers/${safeSegment(id)}/ack")
                .post(gson.toJson(AckRequest(true)).toRequestBody(jsonType))
                .build()
        }.use(::ensureSuccess)
    }

    override fun deleteTransfer(id: String) {
        executeWithRetry {
            authorized("api/v1/transfers/${safeSegment(id)}").delete().build()
        }.use(::ensureSuccess)
    }

    override fun close() {
        disconnect()
        heartbeatExecutor.shutdownNow()
        client.dispatcher.executorService.shutdown()
        client.connectionPool.evictAll()
    }

    private fun startEvents() {
        closing = false
        val opened = AtomicBoolean(false)
        val openSignal = CompletableFuture<Unit>()
        val lost = AtomicBoolean(false)
        fun notifyLost() {
            if (closing || !lost.compareAndSet(false, true)) return
            accessToken = null
            heartbeatFuture?.cancel(false)
            onConnectionLost?.invoke()
        }
        val req = authorized("api/v1/events").build()
        val ws = client.newWebSocket(req, object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                opened.set(true)
                openSignal.complete(Unit)
            }

            override fun onMessage(webSocket: WebSocket, text: String) {
                val parsed = runCatching { gson.fromJson(text, ServerEventMessage::class.java) }.getOrNull()
                if (parsed != null) onEvent?.invoke(parsed)
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                if (!opened.get()) {
                    openSignal.completeExceptionally(TransportException(Notice(NoticeCode.EVENT_CONNECTION), t))
                    return
                }
                notifyLost()
            }

            override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                webSocket.close(1000, null)
                notifyLost()
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                if (!opened.get()) {
                    openSignal.completeExceptionally(TransportException(Notice(NoticeCode.EVENTS_CLOSED)))
                    return
                }
                notifyLost()
            }
        })
        socket = ws
        try {
            openSignal.get(wsOpenTimeoutMs, TimeUnit.MILLISECONDS)
        } catch (exception: TimeoutException) {
            runCatching { disconnect() }
            throw TransportException(Notice(NoticeCode.EVENTS_TIMEOUT), exception)
        } catch (exception: ExecutionException) {
            runCatching { disconnect() }
            val cause = exception.cause
            if (cause is TransportException) throw cause
            throw TransportException(Notice(NoticeCode.EVENT_CONNECTION), cause ?: exception)
        } catch (exception: Exception) {
            runCatching { disconnect() }
            if (exception is InterruptedException) Thread.currentThread().interrupt()
            throw TransportException(Notice(NoticeCode.EVENT_CONNECTION), exception)
        }
        heartbeatFuture?.cancel(true)
        heartbeatFuture = heartbeatExecutor.scheduleAtFixedRate({
            val sent = runCatching { socket?.send("{\"type\":\"heartbeat\"}") == true }.getOrDefault(false)
            if (!closing && !sent) notifyLost()
        }, 5, 5, TimeUnit.SECONDS)
    }

    private fun <T> postJson(path: String, value: Any, token: String?, type: Class<T>): T {
        val body = gson.toJson(value)
        return executeWithRetry {
            val builder = Request.Builder().url(url(path)).post(body.toRequestBody(jsonType))
            if (token != null) builder.header("Authorization", "Bearer $token")
            builder.build()
        }.use { parseResponse(it, type) }
    }

    private fun putBytes(path: String, value: ByteArray) {
        executeWithRetry {
            authorized(path).put(value.toRequestBody(bytesType)).build()
        }.use(::ensureSuccess)
    }

    private fun getBytes(path: String): ByteArray =
        executeWithRetry {
            authorized(path).get().build()
        }.use { response ->
            ensureSuccess(response)
            response.body?.bytes() ?: throw TransportException(Notice(NoticeCode.EMPTY_RESPONSE))
        }

    private fun authorized(path: String): Request.Builder =
        Request.Builder().url(url(path)).header("Authorization", "Bearer ${requireToken()}")

    private fun requireToken(): String = accessToken ?: throw TransportException(Notice(NoticeCode.SERVER_DISCONNECTED))

    private fun execute(request: Request): Response = try {
        client.newCall(request).execute()
    } catch (exception: Exception) {
        throw TransportException(Notice(NoticeCode.SERVER_UNREACHABLE), exception)
    }

    private fun executeWithRetry(factory: () -> Request): Response {
        val delays = longArrayOf(300L, 700L, 1400L, 2200L)
        var attempt = 0
        while (true) {
            val response = execute(factory())
            if (response.code != 429 || attempt >= delays.size) return response
            response.close()
            Thread.sleep(delays[attempt])
            attempt++
        }
    }

    private fun <T> parseResponse(response: Response, type: Class<T>): T {
        ensureSuccess(response)
        return parseJson(response, type)
    }

    private fun <T> parseJson(response: Response, type: Class<T>): T = try {
        val body = response.body?.string() ?: throw IllegalStateException("Empty body")
        gson.fromJson(body, type) ?: throw IllegalStateException("Null JSON")
    } catch (exception: Exception) {
        throw TransportException(Notice(NoticeCode.RESPONSE_INVALID), exception)
    }

    private fun ensureSuccess(response: Response) {
        if (response.isSuccessful) return
        val code = runCatching {
            gson.fromJson(response.body?.string(), ErrorResponse::class.java)?.code
        }.getOrNull() ?: "TRANSFER_FAILED"
        throw ApiException(code, response.code)
    }

    private fun url(path: String): String = baseUrl + path

    private fun safeSegment(value: String): String =
        value.takeIf { it.isNotEmpty() && it.all { c -> c.isLetterOrDigit() || c == '-' || c == '_' } }
            ?: throw TransportException(Notice(NoticeCode.REQUEST_INVALID))

    private class PinnedTrustManager(private val expectedPin: ByteArray) : X509TrustManager {
        override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
            val cert = chain?.firstOrNull() ?: throw CertificateException("服务器未提供证书。")
            val actual = MessageDigest.getInstance("SHA-256").digest(cert.publicKey.encoded)
            if (!MessageDigest.isEqual(actual, expectedPin)) {
                throw CertificateException("服务器证书指纹不匹配。")
            }
            cert.checkValidity()
        }

        override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
            throw CertificateException("不接受客户端证书。")
        }

        override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
    }

    companion object {
        const val DEFAULT_WS_OPEN_TIMEOUT_MS = 10_000L

        private fun createPinnedClient(pin: ByteArray): OkHttpClient {
            val trustManager = PinnedTrustManager(pin)
            val sslContext = SSLContext.getInstance("TLS").apply {
                init(null, arrayOf(trustManager), null)
            }
            return OkHttpClient.Builder()
                .sslSocketFactory(sslContext.socketFactory, trustManager)
                .hostnameVerifier { _, _ -> true }
                .connectTimeout(15, TimeUnit.SECONDS)
                .readTimeout(45, TimeUnit.SECONDS)
                .writeTimeout(45, TimeUnit.SECONDS)
                .build()
        }
    }
}
