package xyz.a987168.file

import android.util.Base64
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request
import xyz.p987168.file.core.ClientSettings
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLContext
import javax.net.ssl.X509TrustManager

data class ModeAvailability(val available: Boolean, val text: String)

suspend fun checkServerAvailability(settings: ClientSettings, authorized: Boolean): ModeAvailability = withContext(Dispatchers.IO) {
    if (!authorized) return@withContext ModeAvailability(false, "未获得有效的服务器授权")
    runCatching {
        val trust = EligibilityTrustManager(settings.serverSpkiSha256)
        val ssl = SSLContext.getInstance("TLS").apply { init(null, arrayOf(trust), null) }
        val client = OkHttpClient.Builder()
            .sslSocketFactory(ssl.socketFactory, trust)
            .connectTimeout(5, TimeUnit.SECONDS)
            .readTimeout(5, TimeUnit.SECONDS)
            .writeTimeout(5, TimeUnit.SECONDS)
            .callTimeout(5, TimeUnit.SECONDS)
            .build()
        try {
            client.newCall(Request.Builder().url(settings.serverUrl.trimEnd('/') + "/health/live").get().build()).execute().use {
                if (!it.isSuccessful) error("HTTP ${it.code}")
            }
        } finally {
            client.dispatcher.executorService.shutdown()
            client.connectionPool.evictAll()
        }
    }.fold(
        onSuccess = { ModeAvailability(true, "服务器可连接，设备已授权") },
        onFailure = { ModeAvailability(false, "已授权，但当前无法连接服务器") }
    )
}

private class EligibilityTrustManager(pin: String) : X509TrustManager {
    private val expected = Base64.decode(pin, Base64.DEFAULT).also { require(it.size == 32) }

    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        val certificate = chain?.firstOrNull() ?: throw CertificateException("服务器没有提供证书。")
        val actual = MessageDigest.getInstance("SHA-256").digest(certificate.publicKey.encoded)
        if (!MessageDigest.isEqual(actual, expected)) throw CertificateException("服务器证书指纹不匹配。")
        certificate.checkValidity()
    }

    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) = throw CertificateException("不接受客户端证书。")
    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
}
