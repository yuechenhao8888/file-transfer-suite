package com.tttlab.filetransfer.core.transport

import com.tttlab.filetransfer.core.Notice
enum class TransferMode {
    Server,
    TrustedLan,
    WifiDirect
}

enum class ConnectionState {
    Disconnected,
    Connecting,
    WaitingForPeer,
    AwaitingPairConfirmation,
    Connected,
    Transferring,
    Error
}

enum class TransferDirection {
    Send,
    Receive
}

enum class TransferItemStatus {
    Pending,
    Active,
    Completed,
    Failed,
    Cancelled
}

data class PeerInfo(
    val deviceId: String,
    val deviceName: String,
    val shortFingerprint: String? = null
)

data class TransferProgress(
    val direction: TransferDirection,
    val stage: Notice,
    val completedBytes: Long,
    val totalBytes: Long,
    val completedChunks: Int,
    val totalChunks: Int
)

data class TransferItemInfo(
    val name: String,
    val relativePath: String,
    val type: String,
    val size: Long
)

data class FinalizedItem(
    val originalTopLevel: String,
    val actualPath: String,
    val isDirectory: Boolean
)

data class TransferCompletedEvent(
    val direction: TransferDirection,
    val transferId: String,
    val succeeded: Boolean,
    val message: Notice,
    val finalizedItems: List<FinalizedItem>,
    val entries: List<TransferItemInfo>
)

data class ReceivedTextEvent(
    val text: String,
    val receivedAtEpochMs: Long,
    val senderName: String,
    val id: String = java.util.UUID.randomUUID().toString()
)

data class PairConfirmationRequest(
    val requestId: String,
    val mode: TransferMode,
    val peerDeviceId: String,
    val peerDeviceName: String,
    val shortFingerprint: String,
    val confirmationCode: String,
    val expiresAtEpochMs: Long
)

data class TransportSnapshot(
    val connectionState: ConnectionState = ConnectionState.Disconnected,
    val statusDetail: Notice? = null,
    val connectedPeer: PeerInfo? = null,
    val isTransferring: Boolean = false,
    val progress: TransferProgress? = null,
    val pendingPairConfirmation: PairConfirmationRequest? = null
)

sealed interface TransportEvent {
    data class TransferStarted(
        val direction: TransferDirection,
        val transferId: String,
        val items: List<TransferItemInfo>,
        val sourceItemIds: Set<String>? = null
    ) : TransportEvent

    data class TransferCompleted(val event: TransferCompletedEvent) : TransportEvent
    data class TextReceived(val event: ReceivedTextEvent) : TransportEvent
    data class ErrorNotice(val message: Notice) : TransportEvent
}

open class TransportException(val notice: Notice, cause: Throwable? = null) : Exception(notice.toString(), cause)
