package xyz.p987168.file.core

import com.google.gson.Gson
import android.util.Base64
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLContext
import javax.net.ssl.X509TrustManager

class ServerApi(private val settings: ClientSettings, private val identity: IdentityKeyStore) : AutoCloseable {
    private val gson = Gson()
    private val jsonType = "application/json; charset=utf-8".toMediaType()
    private val bytesType = "application/octet-stream".toMediaType()
    private val base = settings.serverUrl.trimEnd('/') + "/"
    private val trustManager = PinnedTrustManager(settings.serverSpkiSha256)
    private val sslContext = SSLContext.getInstance("TLS").apply { init(null, arrayOf(trustManager), null) }
    private val client = OkHttpClient.Builder()
        .sslSocketFactory(sslContext.socketFactory, trustManager)
        .connectTimeout(15, TimeUnit.SECONDS).readTimeout(45, TimeUnit.SECONDS).writeTimeout(45, TimeUnit.SECONDS).build()
    private val heartbeat = Executors.newSingleThreadScheduledExecutor()
    @Volatile private var token: String? = null
    @Volatile private var socket: WebSocket? = null
    @Volatile private var closing = false

    var onEvent: ((ServerEventMessage) -> Unit)? = null
    var onConnectionLost: (() -> Unit)? = null

    fun createEnrollment(request: EnrollmentCreateRequest): EnrollmentCreatedResponse = post("api/v1/enrollments", request, EnrollmentCreatedResponse::class.java)
    fun getEnrollment(id: String, credential: String): EnrollmentStatusResponse = get("api/v1/enrollments/${safe(id)}", EnrollmentStatusResponse::class.java, "Enrollment $credential")

    fun connect(): SessionResponse {
        if (!settings.isAuthorized || !identity.available(settings.identityKeyAlias)) throw ClientException("设备尚未授权。")
        val challenge = post("api/v1/sessions/challenge", ChallengeRequest(settings.deviceId!!), ChallengeResponse::class.java)
        val message = CryptoCodec.sessionMessage(settings.deviceId, hex(challenge.sessionId), CryptoCodec.fromBase64Url(challenge.challenge), parseServerInstant(challenge.serverTime).epochSecond)
        val session = post("api/v1/sessions", SessionCreateRequest(settings.deviceId, challenge.sessionId, settings.certificate!!, settings.rootSignature!!, CryptoCodec.base64Url(identity.sign(settings.identityKeyAlias!!, message))), SessionResponse::class.java)
        token = session.accessToken
        startEvents()
        return session
    }

    fun abortActiveCalls() {
        closing = true
        socket?.cancel(); socket = null
        client.dispatcher.cancelAll()
    }

    fun disconnect() {
        closing = true
        socket?.cancel(); socket = null
        client.dispatcher.cancelAll()
        token?.let { runCatching { execute(Request.Builder().url(url("api/v1/sessions/current")).delete().header("Authorization", "Bearer $it").build()).close() } }
        token = null
    }

    fun getPeer(): PeerResponse? {
        val response = execute(authorized("api/v1/sessions/peer").get().build())
        response.use { if (it.code == 204) return null; ensureSuccess(it); return gson.fromJson(it.body!!.charStream(), PeerResponse::class.java) }
    }

    fun setRole(role: String) { putJson("api/v1/sessions/role", RoleRequest(role)) }
    fun createTransfer(request: TransferCreateRequest): TransferResponse = postAuthorized("api/v1/transfers", request, TransferResponse::class.java)
    fun getTransfer(id: String): TransferResponse = getAuthorized("api/v1/transfers/${safe(id)}", TransferResponse::class.java)
    fun putPeerHandshake(id: String, data: ByteArray) = putJson("api/v1/transfers/${safe(id)}/handshake", HandshakeRequest(CryptoCodec.base64Url(data)))
    fun putManifest(id: String, data: ByteArray) = putBytes("api/v1/transfers/${safe(id)}/manifest", data)
    fun getManifest(id: String): ByteArray = getBytes("api/v1/transfers/${safe(id)}/manifest")
    fun putChunk(id: String, index: Int, data: ByteArray) = putBytes("api/v1/transfers/${safe(id)}/chunks/$index", data)
    fun getChunk(id: String, index: Int): ByteArray = getBytes("api/v1/transfers/${safe(id)}/chunks/$index")
    fun putCommit(id: String, data: ByteArray) = postNoResult("api/v1/transfers/${safe(id)}/commit", CommitRequest(CryptoCodec.base64Url(data)))
    fun getCommit(id: String): ByteArray = CryptoCodec.fromBase64Url(getAuthorized("api/v1/transfers/${safe(id)}/commit", CommitRequest::class.java).data)
    fun acknowledge(id: String) = postNoResult("api/v1/transfers/${safe(id)}/ack", AckRequest(true))
    fun deleteTransfer(id: String) { execute(authorized("api/v1/transfers/${safe(id)}").delete().build()).use(::ensureSuccess) }

    private fun startEvents() {
        closing = false
        val request = authorized("api/v1/events").build()
        socket = client.newWebSocket(request, object : WebSocketListener() {
            override fun onMessage(webSocket: WebSocket, text: String) { runCatching { gson.fromJson(text, ServerEventMessage::class.java) }.getOrNull()?.let { onEvent?.invoke(it) } }
            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) { if (!closing) onConnectionLost?.invoke() }
            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) { if (!closing) onConnectionLost?.invoke() }
        })
        heartbeat.scheduleAtFixedRate({ socket?.send("{\"type\":\"heartbeat\"}") }, 5, 5, TimeUnit.SECONDS)
    }

    private fun <T> post(path: String, value: Any, type: Class<T>): T = parse(execute(Request.Builder().url(url(path)).post(gson.toJson(value).toRequestBody(jsonType)).build()), type)
    private fun <T> postAuthorized(path: String, value: Any, type: Class<T>): T = parse(execute(authorized(path).post(gson.toJson(value).toRequestBody(jsonType)).build()), type)
    private fun <T> get(path: String, type: Class<T>, authorization: String): T = parse(execute(Request.Builder().url(url(path)).get().header("Authorization", authorization).build()), type)
    private fun <T> getAuthorized(path: String, type: Class<T>): T = parse(execute(authorized(path).get().build()), type)
    private fun putJson(path: String, value: Any) { execute(authorized(path).put(gson.toJson(value).toRequestBody(jsonType)).build()).use(::ensureSuccess) }
    private fun postNoResult(path: String, value: Any) { execute(authorized(path).post(gson.toJson(value).toRequestBody(jsonType)).build()).use(::ensureSuccess) }
    private fun putBytes(path: String, value: ByteArray) { execute(authorized(path).put(value.toRequestBody(bytesType)).build()).use(::ensureSuccess) }
    private fun getBytes(path: String): ByteArray = execute(authorized(path).get().build()).use { ensureSuccess(it); it.body!!.bytes() }
    private fun authorized(path: String): Request.Builder = Request.Builder().url(url(path)).header("Authorization", "Bearer ${token ?: throw ClientException("尚未连接服务器。")}")
    private fun execute(request: Request): Response = try { client.newCall(request).execute() } catch (e: Exception) { throw ClientException("无法连接服务器。", e) }
    private fun <T> parse(response: Response, type: Class<T>): T = response.use { ensureSuccess(it); try { gson.fromJson(it.body!!.charStream(), type) } catch (e: Exception) { throw ClientException("服务器返回的数据无效。", e) } }
    private fun ensureSuccess(response: Response) { if (!response.isSuccessful) { val code = runCatching { gson.fromJson(response.body?.charStream(), ErrorResponse::class.java)?.code }.getOrNull() ?: "TRANSFER_FAILED"; throw ApiException(code, response.code) } }
    private fun url(path: String) = base + path
    private fun safe(value: String) = value.takeIf { it.isNotEmpty() && it.all { c -> c.isLetterOrDigit() || c == '-' || c == '_' } } ?: throw ClientException("标识符无效。")
    private fun hex(value: String): ByteArray = try { ByteArray(value.length / 2) { value.substring(it * 2, it * 2 + 2).toInt(16).toByte() } } catch (e: Exception) { throw ClientException("标识符无效。", e) }

    override fun close() { disconnect(); heartbeat.shutdownNow(); client.dispatcher.executorService.shutdown(); client.connectionPool.evictAll() }
}

private class PinnedTrustManager(pinBase64: String) : X509TrustManager {
    private val expected = try { Base64.decode(pinBase64, Base64.DEFAULT) } catch (e: Exception) { throw ClientException("服务器证书指纹无效。", e) }

    init { if (expected.size != 32) throw ClientException("服务器证书指纹无效。") }

    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        val certificate = chain?.firstOrNull() ?: throw CertificateException("服务器没有提供证书。")
        val actual = MessageDigest.getInstance("SHA-256").digest(certificate.publicKey.encoded)
        if (!MessageDigest.isEqual(actual, expected)) throw CertificateException("服务器证书指纹不匹配。")
        certificate.checkValidity()
    }

    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) = throw CertificateException("不接受客户端证书。")
    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
}
