package com.tttlab.filetransfer.core.transport.server

import com.google.gson.JsonObject
import com.tttlab.filetransfer.core.Notice
import com.tttlab.filetransfer.core.NoticeCode
import com.tttlab.filetransfer.core.storage.ManifestEntry
import com.tttlab.filetransfer.core.transport.TransportException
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
        private fun mapCode(code: String): Notice = when (code) {
            "SERVER_FULL" -> Notice(NoticeCode.SERVER_FULL)
            "TRANSFER_TOO_LARGE", "PAYLOAD_TOO_LARGE" -> Notice(NoticeCode.TOO_LARGE)
            "INSUFFICIENT_STORAGE" -> Notice(NoticeCode.STORAGE_FULL)
            "TRANSFER_EXPIRED" -> Notice(NoticeCode.EXPIRED)
            "TRANSFER_DELETED" -> Notice(NoticeCode.DELETED)
            "TRANSFER_NOT_FOUND" -> Notice(NoticeCode.NOT_FOUND)
            "TRANSFER_REPLACED" -> Notice(NoticeCode.REPLACED)
            "PAYLOAD_NOT_FOUND" -> Notice(NoticeCode.NO_PAYLOAD)
            "COMMIT_NOT_FOUND" -> Notice(NoticeCode.NO_COMMIT)
            "ENROLLMENT_CLOSED" -> Notice(NoticeCode.ENROLLMENT_CLOSED)
            "AUTHORITY_NOT_INITIALIZED" -> Notice(NoticeCode.ROOT_MISSING)
            "UNAUTHORIZED", "FORBIDDEN" -> Notice(NoticeCode.DENIED)
            "RATE_LIMITED" -> Notice(NoticeCode.RATE_LIMIT)
            else -> Notice(NoticeCode.SERVER_ERROR, code)
        }
    }
}
