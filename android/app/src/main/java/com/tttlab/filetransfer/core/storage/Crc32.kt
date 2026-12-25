package com.tttlab.filetransfer.core.storage

import java.util.zip.CRC32

class Crc32 {
    private val crc = CRC32()

    fun update(data: ByteArray, offset: Int = 0, length: Int = data.size - offset) {
        crc.update(data, offset, length)
    }

    fun value(): Long = crc.value and 0xffffffffL

    companion object {
        fun compute(data: ByteArray): Long = Crc32().apply { update(data) }.value()
    }
}
