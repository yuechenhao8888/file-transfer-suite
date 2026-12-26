package com.tttlab.filetransfer.core.transport.direct

import com.google.gson.GsonBuilder
import com.tttlab.filetransfer.core.Notice
import com.tttlab.filetransfer.core.NoticeCode
import com.tttlab.filetransfer.core.storage.TransferManifest
import com.tttlab.filetransfer.core.transport.TransportException
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.StandardCharsets

enum class DirectFrameType(val code: Byte) {
    PairHello(1),
    PairWelcome(2),
    Ping(3),
    Disconnect(4),
    TransferOffer(5),
    Reply(6),
    Chunk(7),
    FileComplete(8),
    TransferComplete(9),
    Text(10),
    PairConfirm(11);

    companion object {
        fun fromCode(code: Byte): DirectFrameType =
            entries.firstOrNull { it.code == code }
                ?: throw TransportException(Notice(NoticeCode.BAD_DIRECT_TYPE, (code.toInt() and 0xff).toString()))
    }
}

class DirectFrame(val type: DirectFrameType, val payload: ByteArray)

data class DirectPairHello(
    val version: Int,
    val deviceId: String,
    val deviceName: String,
    val deviceToken: String,
    val expectedPeerToken: String,
    val linkId: String,
    val authenticationTag: String
)

data class DirectPairWelcome(
    val accepted: Boolean,
    val error: String? = null,
    val deviceId: String? = null,
    val deviceName: String? = null,
    val deviceToken: String? = null,
    val linkId: String? = null,
    val authenticationTag: String? = null
)

data class DirectPairConfirmation(
    val deviceId: String,
    val linkId: String,
    val authenticationTag: String
)

data class DirectTransferOffer(
    val pairId: String,
    val linkId: String,
    val transferId: String,
    val manifest: TransferManifest,
    val authenticationTag: String
)

data class DirectTransferComplete(
    val pairId: String,
    val linkId: String,
    val transferId: String,
    val authenticationTag: String
)

data class DirectFileComplete(val transferId: String, val path: String, val crc32: Long)
data class DirectPairControl(val pairId: String, val linkId: String, val deviceId: String, val authenticationTag: String)
data class DirectTextMessage(val pairId: String, val linkId: String, val text: String, val crc32: Long, val authenticationTag: String)
data class DirectProtocolReply(val accepted: Boolean, val error: String? = null, val confirmed: Boolean = false)

object DirectProtocol {
    const val PORT = 45873
    const val MAX_FRAME_LENGTH = 13 * 1024 * 1024
    private val gson = GsonBuilder().disableHtmlEscaping().create()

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

    fun writeJson(output: DataOutputStream, type: DirectFrameType, value: Any) {
        writeFrame(output, type, toJsonBytes(value))
    }

    fun writeChunk(output: DataOutputStream, index: Int, data: ByteArray) {
        if (data.size + 4 > MAX_FRAME_LENGTH) throw TransportException(Notice(NoticeCode.DIRECT_CHUNK))
        val header = ByteArray(9)
        header[0] = DirectFrameType.Chunk.code
        ByteBuffer.wrap(header, 1, 8).order(ByteOrder.BIG_ENDIAN).putInt(data.size + 4).putInt(index)
        output.write(header)
        output.write(data)
        output.flush()
    }

    fun writeFrame(output: DataOutputStream, type: DirectFrameType, payload: ByteArray) {
        if (payload.size > MAX_FRAME_LENGTH) throw TransportException(Notice(NoticeCode.DIRECT_FRAME))
        val header = ByteArray(5)
        header[0] = type.code
        ByteBuffer.wrap(header, 1, 4).order(ByteOrder.BIG_ENDIAN).putInt(payload.size)
        output.write(header)
        output.write(payload)
        output.flush()
    }

    fun readFrame(input: DataInputStream): DirectFrame {
        val typeByte = input.readByte()
        val length = input.readInt()
        if (length < 0 || length > MAX_FRAME_LENGTH) {
            throw TransportException(Notice(NoticeCode.DIRECT_INVALID))
        }
        val payload = ByteArray(length)
        input.readFully(payload)
        return DirectFrame(DirectFrameType.fromCode(typeByte), payload)
    }

    fun <T> decode(payload: ByteArray, type: Class<T>): T =
        try {
            gson.fromJson(String(payload, StandardCharsets.UTF_8), type) ?: throw IOException("空消息")
        } catch (exception: Exception) {
            throw TransportException(Notice(NoticeCode.DIRECT_CONTROL), exception)
        }
}
