package com.tttlab.filetransfer.core.transport.lan

import com.google.gson.GsonBuilder
import com.tttlab.filetransfer.core.Notice
import com.tttlab.filetransfer.core.NoticeCode
import com.tttlab.filetransfer.core.storage.TransferManifest
import com.tttlab.filetransfer.core.transport.TransportException
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.net.Inet6Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.StandardCharsets

enum class LanFrameType(val code: Byte) {
    Disconnect(3),
    TransferOffer(4),
    Reply(5),
    Chunk(6),
    FileComplete(7),
    TransferComplete(8),
    Text(9),
    AuthHello(10),
    AuthChallenge(11),
    AuthConfirm(12),
    AuthAccepted(13),
    PairTrustConfirm(14);

    companion object {
        fun fromCode(code: Byte): LanFrameType =
            entries.firstOrNull { it.code == code }
                ?: throw TransportException(Notice(NoticeCode.LAN_TYPE, (code.toInt() and 0xff).toString()))
    }
}

class LanFrame(val type: LanFrameType, val payload: ByteArray)

data class LanDiscoveryPeer(
    val host: String,
    val port: Int,
    val discoveryId: String,
    val deviceId: String,
    val deviceName: String
)

data class AuthHello(
    val version: Int,
    val platform: String,
    val deviceId: String,
    val deviceName: String,
    val discoveryId: String,
    val port: Int,
    val publicKey: String,
    val nonce: String
)

data class AuthChallenge(
    val accepted: Boolean,
    val pairId: String? = null,
    val platform: String? = null,
    val deviceId: String? = null,
    val deviceName: String? = null,
    val discoveryId: String? = null,
    val port: Int = 0,
    val publicKey: String? = null,
    val nonce: String? = null,
    val signature: String? = null,
    val reason: String? = null
)

data class AuthConfirm(val pairId: String, val signature: String)
data class AuthAccepted(val accepted: Boolean, val reason: String? = null)
data class PairTrustConfirm(val pairId: String, val sessionToken: String, val accepted: Boolean)

data class LanTransferOffer(val pairId: String, val sessionToken: String, val transferId: String, val manifest: TransferManifest)
data class LanTransferComplete(val pairId: String, val sessionToken: String, val transferId: String)
data class LanFileComplete(val transferId: String, val path: String, val crc32: Long)
data class LanPairControl(val pairId: String, val sessionToken: String, val deviceId: String)
data class LanTextMessage(val pairId: String, val sessionToken: String, val text: String, val crc32: Long)
data class LanProtocolReply(val accepted: Boolean, val error: String? = null)

// Wire framing for Trusted LAN v2 with camelCase JSON and a strict 13 MiB frame ceiling.
object LanProtocol {
    const val MAX_FRAME_LENGTH = 13 * 1024 * 1024
    private val gson = GsonBuilder().disableHtmlEscaping().create()

    fun connect(host: String, port: Int, timeoutMs: Int = 10_000, socket: Socket = Socket()): Socket {
        try {
            configure(socket)
            socket.connect(InetSocketAddress(host, port), timeoutMs)
            return socket
        } catch (exception: Exception) {
            runCatching { socket.close() }
            throw exception
        }
    }

    fun configure(socket: Socket) {
        socket.tcpNoDelay = true
        socket.sendBufferSize = 4 * 1024 * 1024
        socket.receiveBufferSize = 4 * 1024 * 1024
    }

    fun toJsonBytes(value: Any): ByteArray = gson.toJson(value).toByteArray(StandardCharsets.UTF_8)

    fun validateJsonFrameSize(value: Any, tooLarge: NoticeCode): ByteArray {
        val bytes = toJsonBytes(value)
        if (bytes.size > MAX_FRAME_LENGTH) {
            throw TransportException(Notice(tooLarge))
        }
        return bytes
    }

    fun writeJson(output: DataOutputStream, type: LanFrameType, value: Any) {
        writeFrame(output, type, toJsonBytes(value))
    }

    fun writeChunk(output: DataOutputStream, index: Int, data: ByteArray) {
        if (data.size + 4 > MAX_FRAME_LENGTH) throw TransportException(Notice(NoticeCode.LAN_CHUNK))
        val header = ByteArray(9)
        header[0] = LanFrameType.Chunk.code
        ByteBuffer.wrap(header, 1, 8).order(ByteOrder.BIG_ENDIAN).putInt(data.size + 4).putInt(index)
        output.write(header)
        output.write(data)
        output.flush()
    }

    fun writeFrame(output: DataOutputStream, type: LanFrameType, payload: ByteArray) {
        if (payload.size > MAX_FRAME_LENGTH) throw TransportException(Notice(NoticeCode.LAN_FRAME))
        val header = ByteArray(5)
        header[0] = type.code
        ByteBuffer.wrap(header, 1, 4).order(ByteOrder.BIG_ENDIAN).putInt(payload.size)
        output.write(header)
        output.write(payload)
        output.flush()
    }

    fun readFrame(input: DataInputStream): LanFrame {
        val typeByte = input.readByte()
        val length = input.readInt()
        if (length < 0 || length > MAX_FRAME_LENGTH) {
            throw TransportException(Notice(NoticeCode.LAN_INVALID))
        }
        val payload = ByteArray(length)
        input.readFully(payload)
        return LanFrame(LanFrameType.fromCode(typeByte), payload)
    }

    fun <T> decode(payload: ByteArray, type: Class<T>): T =
        try {
            gson.fromJson(String(payload, StandardCharsets.UTF_8), type)
                ?: throw IOException("空消息")
        } catch (exception: Exception) {
            throw TransportException(Notice(NoticeCode.LAN_CONTROL), exception)
        }

    fun normalizeIp(address: InetAddress): String {
        if (address is Inet6Address) {
            val bytes = address.address
            val isV4Mapped = bytes.size == 16 &&
                (0 until 10).all { bytes[it] == 0.toByte() } &&
                bytes[10] == 0xff.toByte() &&
                bytes[11] == 0xff.toByte()
            if (isV4Mapped) {
                return InetAddress.getByAddress(bytes.copyOfRange(12, 16)).hostAddress ?: ""
            }
        }
        return address.hostAddress.orEmpty()
    }
}
