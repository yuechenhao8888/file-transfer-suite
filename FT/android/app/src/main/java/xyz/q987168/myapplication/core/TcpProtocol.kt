package xyz.q987168.myapplication.core

import com.google.gson.Gson
import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.Socket

object TcpFrameType {
    const val PAIR_REQUEST = 1
    const val PAIR_REPLY = 2
    const val DISCONNECT = 3
    const val TRANSFER_OFFER = 4
    const val REPLY = 5
    const val CHUNK = 6
    const val FILE_COMPLETE = 7
    const val TRANSFER_COMPLETE = 8
    const val TEXT = 9
}

data class TcpFrame(val type: Int, val payload: ByteArray)

object TcpProtocol {
    private const val MAXIMUM_FRAME = 32 * 1024 * 1024
    val gson = Gson()

    fun configure(socket: Socket) {
        socket.tcpNoDelay = true
        socket.sendBufferSize = 4 * 1024 * 1024
        socket.receiveBufferSize = 4 * 1024 * 1024
    }

    fun writeJson(output: DataOutputStream, type: Int, value: Any) = writeFrame(output, type, gson.toJson(value).toByteArray(Charsets.UTF_8))

    fun writeChunk(output: DataOutputStream, index: Int, data: ByteArray) {
        output.writeByte(TcpFrameType.CHUNK)
        output.writeInt(data.size + 4)
        output.writeInt(index)
        output.write(data)
        output.flush()
    }

    fun writeFrame(output: DataOutputStream, type: Int, payload: ByteArray) {
        if (payload.size > MAXIMUM_FRAME) throw LanException("局域网数据帧过大。")
        output.writeByte(type)
        output.writeInt(payload.size)
        output.write(payload)
        output.flush()
    }

    fun readFrame(input: DataInputStream): TcpFrame {
        val type = input.readUnsignedByte()
        val length = input.readInt()
        if (length !in 0..MAXIMUM_FRAME) throw LanException("局域网数据帧无效。")
        return TcpFrame(type, ByteArray(length).also(input::readFully))
    }

    fun <T> decode(frame: TcpFrame, type: Class<T>): T = gson.fromJson(frame.payload.toString(Charsets.UTF_8), type) ?: throw LanException("局域网控制消息无效。")
}
