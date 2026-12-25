package com.tttlab.filetransfer.core.identity

import java.util.Base64

object Base64Url {
    private val encoder = Base64.getUrlEncoder().withoutPadding()
    private val decoder = Base64.getUrlDecoder()
    private val stdDecoder = Base64.getDecoder()

    fun encode(data: ByteArray): String = encoder.encodeToString(data)

    fun decode(value: String): ByteArray {
        if (value.isEmpty()) throw IllegalArgumentException("Base64Url value cannot be empty.")
        return decoder.decode(value)
    }

    fun decodeStandardBase64(value: String): ByteArray {
        val cleaned = value.trim()
        if (cleaned.isEmpty()) throw IllegalArgumentException("Base64 value cannot be empty.")
        return stdDecoder.decode(cleaned)
    }
}
