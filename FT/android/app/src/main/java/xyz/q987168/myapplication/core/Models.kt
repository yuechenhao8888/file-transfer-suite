package xyz.q987168.myapplication.core

import android.net.Uri
import com.google.gson.annotations.SerializedName

data class LanSettings(
    val deviceName: String,
    val deviceId: String,
    val inboxTreeUri: String? = null,
    val trustedNetworks: List<TrustedWifi> = emptyList()
)

data class TrustedWifi(val key: String, val name: String, val ssid: String, val bssid: String, val gateway: String, val addedAt: String)
data class WifiSnapshot(val key: String, val name: String, val ssid: String, val bssid: String, val gateway: String)
data class DiscoveryPeer(val host: String, val port: Int, val discoveryId: String, val deviceId: String, val deviceName: String)
data class PairRequest(val version: Int, val platform: String, val deviceId: String, val deviceName: String, val discoveryId: String, val port: Int)
data class PairReply(val accepted: Boolean, val pairId: String? = null, val reason: String? = null, val peer: PairRequest? = null)
data class PairSession(val pairId: String, val peerDeviceId: String, val peerName: String, val peerDiscoveryId: String, val peerHost: String, val peerPort: Int)
data class PairControl(val pairId: String, val deviceId: String)
data class Beacon(
    @SerializedName(value = "Magic", alternate = ["magic"]) val magic: String,
    @SerializedName(value = "DiscoveryId", alternate = ["discoveryId"]) val discoveryId: String,
    @SerializedName(value = "DeviceId", alternate = ["deviceId"]) val deviceId: String,
    @SerializedName(value = "DeviceName", alternate = ["deviceName"]) val deviceName: String,
    @SerializedName(value = "ServicePort", alternate = ["servicePort"]) val servicePort: Int
)

data class LanManifest(val version: Int, val topLevel: List<String>, val entries: List<LanEntry>, val totalBytes: Long, val totalChunks: Int)
data class LanEntry(val path: String, val type: String, val size: Long, val firstChunk: Int, val chunkCount: Int, val lastModified: String)
data class PlannedFile(val entry: LanEntry, val uri: Uri)
data class SendPlan(val manifest: LanManifest, val files: List<PlannedFile>)
data class TransferOffer(val pairId: String, val transferId: String, val manifest: LanManifest)
data class FileComplete(val transferId: String, val path: String, val crc32: Long)
data class TransferComplete(val pairId: String, val transferId: String)
data class TextMessage(val pairId: String, val text: String, val crc32: Long)
data class ProtocolReply(val accepted: Boolean, val error: String? = null)

data class TransferProgress(val stage: String, val completedBytes: Long, val totalBytes: Long, val completedChunks: Int, val totalChunks: Int)
data class TransferListItem(val name: String, val path: String, val size: Long?, val status: String, val uri: Uri? = null, val isDirectory: Boolean = false)

class LanException(message: String, cause: Throwable? = null) : Exception(message, cause)
