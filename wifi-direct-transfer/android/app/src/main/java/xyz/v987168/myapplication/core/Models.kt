package xyz.v987168.myapplication.core

import android.net.Network
import android.net.Uri
import java.net.InetAddress

data class DirectSettings(val deviceName: String, val deviceId: String, val inboxTreeUri: String? = null, val knownDevices: List<KnownDevice> = emptyList())
data class KnownDevice(val deviceId: String, val deviceName: String, val lastSeen: String)
data class WifiProfile(val profileName: String, val ssid: String, val password: String)
data class NetworkLink(val network: Network?, val hostAddress: InetAddress, val peerToken: String, val hostSession: String? = null)
data class PairHello(val version: Int, val deviceId: String, val deviceName: String, val deviceToken: String, val expectedPeerToken: String, val linkId: String, val authenticationTag: String)
data class PairWelcome(val accepted: Boolean, val error: String? = null, val deviceId: String? = null, val deviceName: String? = null, val deviceToken: String? = null, val linkId: String? = null, val authenticationTag: String? = null)
data class PairConfirmation(val deviceId: String, val linkId: String, val authenticationTag: String)
data class PairConfirmationResult(val accepted: Boolean, val localConfirmed: Boolean)
data class PairSession(val pairId: String, val linkId: String, val peerDeviceId: String, val peerName: String, val peerToken: String, val peerAddress: InetAddress, val peerPort: Int, val network: Network?)
data class PairControl(val pairId: String, val linkId: String, val deviceId: String, val authenticationTag: String)
data class DirectManifest(val version: Int, val topLevel: List<String>, val entries: List<DirectEntry>, val totalBytes: Long, val totalChunks: Int)
data class DirectEntry(val path: String, val type: String, val size: Long, val firstChunk: Int, val chunkCount: Int, val lastModified: String)
data class PlannedFile(val entry: DirectEntry, val uri: Uri)
data class SendPlan(val manifest: DirectManifest, val files: List<PlannedFile>)
data class TransferOffer(val pairId: String, val linkId: String, val transferId: String, val manifest: DirectManifest, val authenticationTag: String)
data class FileComplete(val transferId: String, val path: String, val crc32: Long)
data class TransferComplete(val pairId: String, val linkId: String, val transferId: String, val authenticationTag: String)
data class TextMessage(val pairId: String, val linkId: String, val text: String, val crc32: Long, val authenticationTag: String)
data class ProtocolReply(val accepted: Boolean, val error: String? = null, val confirmed: Boolean = false)
data class TransferProgress(val stage: String, val completedBytes: Long, val totalBytes: Long, val completedChunks: Int, val totalChunks: Int)
data class TransferResult(val paths: List<String>)
data class TransferListItem(val name: String, val path: String, val size: Long?, val status: String, val uri: Uri? = null, val isDirectory: Boolean = false)
data class PairPrompt(val deviceName: String, val code: String)

class DirectException(message: String, cause: Throwable? = null) : Exception(message, cause)
