package xyz.p987168.file.core

import android.net.Uri
import com.google.gson.JsonObject
import java.time.Instant
import java.time.OffsetDateTime

fun parseServerInstant(value: String): Instant = OffsetDateTime.parse(value).toInstant()

data class ClientSettings(
    val serverUrl: String = "https://file.987168.xyz:8443",
    val serverSpkiSha256: String = "Z12AWjorihtpWcOR2WwayOXSQkeTzHykNAMvU0LgbWA=",
    val deviceName: String,
    val inboxTreeUri: String? = null,
    val identityKeyAlias: String? = null,
    val deviceId: String? = null,
    val certificate: String? = null,
    val rootSignature: String? = null,
    val rootPublicKey: String? = null,
) {
    val isAuthorized: Boolean get() = identityKeyAlias != null && deviceId != null && certificate != null && rootSignature != null && rootPublicKey != null
}

data class EnrollmentCreateRequest(val deviceName: String, val identityPublicKey: String, val nonce: String, val proof: String)
data class EnrollmentCreatedResponse(val enrollmentId: String, val pollingCredential: String, val expiresAt: String, val comparisonCode: String)
data class EnrollmentStatusResponse(val status: String, val certificate: String?, val rootSignature: String?, val rootPublicKey: String?)
data class ChallengeRequest(val deviceId: String)
data class ChallengeResponse(val sessionId: String, val challenge: String, val serverTime: String, val expiresAt: String)
data class SessionCreateRequest(val deviceId: String, val sessionId: String, val certificate: String, val rootSignature: String, val signature: String)
data class SessionResponse(val accessToken: String, val deviceId: String, val deviceName: String)
data class RoleRequest(val role: String)
data class PeerResponse(val deviceId: String, val deviceName: String, val role: String, val certificate: String, val rootSignature: String)
data class TransferCreateRequest(val transferId: String, val receiverDeviceId: String, val totalBytes: Long, val totalChunks: Int, val handshake: String)
data class HandshakeRequest(val handshake: String)
data class TransferResponse(val transferId: String, val senderDeviceId: String, val receiverDeviceId: String, val totalBytes: Long, val totalChunks: Int, val createdAt: String, val expiresAt: String, val handshake: String, val peerHandshake: String?, val state: String)
data class CommitRequest(val data: String)
data class AckRequest(val verified: Boolean)
data class ErrorResponse(val code: String)
data class ServerEventMessage(val type: String, val occurredAt: String, val data: JsonObject)

data class EndpointHandshake(val version: Int, val role: String, val deviceId: String, val ephemeralPublicKey: String, val sessionNonce: String, val noncePrefix: String, val certificate: String, val rootSignature: String, val signature: String)
data class ManifestDocument(val version: Int, val topLevel: List<String>, val entries: List<ManifestEntry>)
data class ManifestEntry(val path: String, val type: String, val size: Long, val firstChunk: Int, val chunkCount: Int, val lastModified: String)
data class CommitDocument(val version: Int, val totalBytes: Long, val totalChunks: Int)
data class ParsedDeviceCertificate(val version: Int, val serial: Long, val deviceId: String, val issuedAtSeconds: Long, val publicKey: ByteArray)
data class TransferKeys(val manifest: ByteArray, val content: ByteArray, val commit: ByteArray)

data class SelectedSource(val uri: Uri, val name: String, val relativePath: String, val size: Long, val modifiedAtMillis: Long, val isDirectory: Boolean)
data class PlannedFile(val entry: ManifestEntry, val uri: Uri)
data class SendPlan(val manifest: ManifestDocument, val files: List<PlannedFile>, val totalBytes: Long, val totalChunks: Int, val messageBytes: ByteArray? = null)
data class ReceiveResult(val paths: List<String> = emptyList(), val message: String? = null)
data class TransferProgress(val stage: String, val completedBytes: Long, val totalBytes: Long, val completedChunks: Int, val totalChunks: Int, val items: List<TransferListItem>? = null)

data class TransferListItem(val name: String, val path: String, val size: Long?, val status: String, val uri: Uri? = null, val isDirectory: Boolean = false)

open class ClientException(message: String, cause: Throwable? = null) : Exception(message, cause)
class ApiException(val code: String, val statusCode: Int) : ClientException(
    when (code) {
        "SERVER_FULL" -> "服务器正在使用中"
        "TRANSFER_TOO_LARGE", "PAYLOAD_TOO_LARGE" -> "任务超过20GB"
        "INSUFFICIENT_STORAGE" -> "服务器空间不足"
        "TRANSFER_EXPIRED" -> "传输已超时"
        "UNAUTHORIZED", "FORBIDDEN", "AUTHORITY_NOT_INITIALIZED", "ENROLLMENT_CLOSED" -> "授权失败"
        "RATE_LIMITED" -> "请求过于频繁"
        else -> "传输失败"
    }
)
