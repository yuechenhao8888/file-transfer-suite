package com.tttlab.filetransfer.core.transport.server

import com.tttlab.filetransfer.core.identity.Base64Url
import com.tttlab.filetransfer.core.identity.CryptoCodec
import com.tttlab.filetransfer.core.identity.IdentityKeyProvider
import com.tttlab.filetransfer.core.storage.SettingsRepository
import com.tttlab.filetransfer.core.storage.SettingsValidator
import com.tttlab.filetransfer.core.transport.TransportException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext
import java.time.Instant

class ServerEnrollmentClient(
    private val settingsRepository: SettingsRepository,
    private val identityProvider: IdentityKeyProvider,
    private val apiFactory: (String, String) -> ServerApi = { url, pin -> OkHttpServerApi(url, pin) }
) {
    suspend fun begin(serverUrl: String, serverSpkiSha256: String, deviceName: String): EnrollmentDisplay =
        withContext(Dispatchers.IO) {
            val (normalizedUrl, _) = SettingsValidator.validateServerEndpoint(serverUrl, serverSpkiSha256)
            val normalizedName = SettingsValidator.validateDeviceName(deviceName)
            val current = settingsRepository.load()
            val alias = identityProvider.ensureKey(current.identityKeyAlias)
            settingsRepository.update {
                it.copy(
                    deviceName = normalizedName,
                    identityKeyAlias = alias,
                    server = it.server.copy(
                        serverUrl = normalizedUrl,
                        serverSpkiSha256 = serverSpkiSha256.trim()
                    )
                )
            }
            val publicKey = identityProvider.exportPublicKey(alias)
            val nonce = CryptoCodec.randomBytes(32)
            val proof = identityProvider.sign(alias, CryptoCodec.enrollmentMessage(normalizedName, publicKey, nonce))
            apiFactory(normalizedUrl, serverSpkiSha256.trim()).use { api ->
                val created = api.createEnrollment(
                    EnrollmentCreateRequest(
                        deviceName = normalizedName,
                        identityPublicKey = Base64Url.encode(publicKey),
                        nonce = Base64Url.encode(nonce),
                        proof = Base64Url.encode(proof)
                    )
                )
                EnrollmentDisplay(
                    enrollmentId = created.enrollmentId,
                    pollingCredential = created.pollingCredential,
                    comparisonCode = created.comparisonCode,
                    deviceId = CryptoCodec.deviceId(publicKey),
                    publicKeyFingerprint = CryptoCodec.publicKeyFingerprint(publicKey),
                    expiresAt = parseServerInstant(created.expiresAt)
                )
            }
        }

    suspend fun waitForApproval(enrollment: EnrollmentDisplay, onStatus: (String) -> Unit) =
        withContext(Dispatchers.IO) {
            val settings = settingsRepository.load()
            apiFactory(settings.server.serverUrl, settings.server.serverSpkiSha256).use { api ->
                while (Instant.now().isBefore(enrollment.expiresAt)) {
                    val status = api.getEnrollment(enrollment.enrollmentId, enrollment.pollingCredential)
                    if (status.status.equals("approved", ignoreCase = true)) {
                        val certStr = status.certificate
                        val sigStr = status.rootSignature
                        val rootStr = status.rootPublicKey
                        if (certStr.isNullOrBlank() || sigStr.isNullOrBlank() || rootStr.isNullOrBlank()) {
                            throw TransportException("授权返回的证书信息不完整。")
                        }
                        val alias = settings.identityKeyAlias ?: throw TransportException("本机身份密钥缺失。")
                        val publicKey = identityProvider.exportPublicKey(alias)
                        val cert = Base64Url.decode(certStr)
                        val rootSig = Base64Url.decode(sigStr)
                        val rootPub = Base64Url.decode(rootStr)
                        val parsed = CryptoCodec.parseCertificate(cert)
                        if (parsed.deviceId != CryptoCodec.deviceId(publicKey) ||
                            !parsed.publicKey.contentEquals(publicKey) ||
                            !CryptoCodec.verify(rootPub, cert, rootSig)
                        ) {
                            throw TransportException("授权证书验签失败。")
                        }
                        settingsRepository.update {
                            it.copy(
                                server = it.server.copy(
                                    deviceId = parsed.deviceId,
                                    certificate = certStr,
                                    rootSignature = sigStr,
                                    rootPublicKey = rootStr
                                )
                            )
                        }
                        onStatus("设备授权已完成")
                        return@withContext
                    }
                    if (status.status.equals("expired", ignoreCase = true)) {
                        throw TransportException("授权申请已过期，请重新申请。")
                    }
                    onStatus("正在等待授权批准…")
                    delay(2_000)
                }
                throw TransportException("授权申请已过期，请重新申请。")
            }
        }
}
