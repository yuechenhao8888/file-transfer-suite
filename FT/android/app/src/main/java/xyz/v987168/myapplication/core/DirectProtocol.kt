package xyz.v987168.myapplication.core

import com.google.gson.Gson
import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.Socket

object FrameType {
    const val PAIR_HELLO = 1
    const val PAIR_WELCOME = 2
    const val PING = 3
    const val DISCONNECT = 4
    const val TRANSFER_OFFER = 5
    const val REPLY = 6
    const val CHUNK = 7
    const val FILE_COMPLETE = 8
    const val TRANSFER_COMPLETE = 9
    const val TEXT = 10
    const val PAIR_CONFIRM = 11
}

data class DirectFrame(val type: Int, val payload: ByteArray)

object DirectProtocol {
    const val PORT = 45873
    private const val MAXIMUM_FRAME = 16 * 1024 * 1024
    val gson = Gson()

    fun configure(socket: Socket) {
        socket.tcpNoDelay = true
        socket.sendBufferSize = 4 * 1024 * 1024
        socket.receiveBufferSize = 4 * 1024 * 1024
    }

    fun writeJson(output: DataOutputStream, type: Int, value: Any) = writeFrame(output, type, gson.toJson(value).toByteArray(Charsets.UTF_8))

    fun writeChunk(output: DataOutputStream, index: Int, data: ByteArray, length: Int) {
        output.writeByte(FrameType.CHUNK)
        output.writeInt(length + 4)
        output.writeInt(index)
        output.write(data, 0, length)
        output.flush()
    }

    fun writeFrame(output: DataOutputStream, type: Int, payload: ByteArray) {
        if (payload.size > MAXIMUM_FRAME) throw DirectException("Wi-Fi Direct 数据帧过大。")
        output.writeByte(type)
        output.writeInt(payload.size)
        output.write(payload)
        output.flush()
    }

    fun readFrame(input: DataInputStream): DirectFrame {
        val type = input.readUnsignedByte()
        val length = input.readInt()
        if (length !in 0..MAXIMUM_FRAME) throw DirectException("Wi-Fi Direct 数据帧无效。")
        return DirectFrame(type, ByteArray(length).also(input::readFully))
    }

    fun <T> decode(frame: DirectFrame, type: Class<T>): T = gson.fromJson(frame.payload.toString(Charsets.UTF_8), type) ?: throw DirectException("Wi-Fi Direct 控制消息无效。")
}
