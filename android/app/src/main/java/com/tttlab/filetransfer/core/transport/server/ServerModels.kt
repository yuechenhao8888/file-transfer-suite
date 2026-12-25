package com.tttlab.filetransfer.core.transport.server

import com.tttlab.filetransfer.core.storage.ManifestEntry
import com.tttlab.filetransfer.core.transport.TransportException
import com.google.gson.JsonObject
import java.time.Instant
import java.time.OffsetDateTime

fun parseServerInstant(value: String): Instant = OffsetDateTime.parse(value).toInstant()

data class EnrollmentCreateRequest(
    val deviceName: String,
    val identityPublicKey: String,
    val nonce: String,
    val proof: String
)

data class EnrollmentCreatedResponse(
    val enrollmentId: String,
    val pollingCredential: String,
    val expiresAt: String,
    val comparisonCode: String
)

data class EnrollmentStatusResponse(
    val status: String,
    val certificate: String?,
    val rootSignature: String?,
    val rootPublicKey: String?
)

data class ChallengeRequest(val deviceId: String)

data class ChallengeResponse(
    val sessionId: String,
    val challenge: String,
    val serverTime: String,
    val expiresAt: String
)

data class SessionCreateRequest(
    val deviceId: String,
    val sessionId: String,
    val certificate: String,
    val rootSignature: String,
    val signature: String
)

data class SessionResponse(
    val accessToken: String,
    val deviceId: String,
    val deviceName: String
)

data class RoleRequest(val role: String)

data class PeerResponse(
    val deviceId: String,
    val deviceName: String,
    val role: String,
    val certificate: String,
    val rootSignature: String
)

data class TransferCreateRequest(
    val transferId: String,
    val receiverDeviceId: String,
    val totalBytes: Long,
    val totalChunks: Int,
    val handshake: String
)

data class HandshakeRequest(val handshake: String)

data class TransferResponse(
    val transferId: String,
    val senderDeviceId: String,
    val receiverDeviceId: String,
    val totalBytes: Long,
    val totalChunks: Int,
    val createdAt: String,
    val expiresAt: String,
    val handshake: String,
    val peerHandshake: String?,
    val state: String
)

data class CommitRequest(val data: String)
data class AckRequest(val verified: Boolean)
data class ErrorResponse(val code: String)

data class EnrollmentDisplay(
    val enrollmentId: String,
    val pollingCredential: String,
    val comparisonCode: String,
    val deviceId: String,
    val publicKeyFingerprint: String,
    val expiresAt: Instant
)

data class ServerManifestDocument(
    val version: Int,
    val topLevel: List<String>,
    val entries: List<ManifestEntry>
)

data class CommitDocument(
    val version: Int,
    val totalBytes: Long,
    val totalChunks: Int
)

data class ServerEventMessage(
    val type: String,
    val occurredAt: String,
    val data: JsonObject?
)

class ApiException(val code: String, val statusCode: Int) : TransportException(mapCode(code)) {
    companion object {
        private fun mapCode(code: String): String = when (code) {
            "SERVER_FULL" -> "服务器当前已被两台设备占用，请稍后再试"
            "TRANSFER_TOO_LARGE", "PAYLOAD_TOO_LARGE" -> "任务超过 20 GiB 上限"
            "INSUFFICIENT_STORAGE" -> "服务器可用空间不足"
            "TRANSFER_EXPIRED" -> "传输任务已超时过期"
            "TRANSFER_DELETED" -> "传输任务已取消或被删除"
            "TRANSFER_NOT_FOUND" -> "传输任务已结束或被取消"
            "TRANSFER_REPLACED" -> "传输任务已被新任务替换"
            "PAYLOAD_NOT_FOUND" -> "传输数据尚未到达服务器"
            "COMMIT_NOT_FOUND" -> "提交确认尚未到达服务器"
            "UNAUTHORIZED", "FORBIDDEN", "AUTHORITY_NOT_INITIALIZED", "ENROLLMENT_CLOSED" -> "服务器授权或权限验证失败"
            "RATE_LIMITED" -> "请求过于频繁"
            else -> "服务器错误（$code）"
        }
    }
}
