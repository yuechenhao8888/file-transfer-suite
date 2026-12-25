package com.tttlab.filetransfer.core.transport.direct

import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.StandardCharsets
import java.security.MessageDigest
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

data class DirectWifiProfile(val profileName: String, val ssid: String, val password: String)

object DirectPairAuthentication {
    const val SHARED_SECRET = "B7C4F8A19D53E6027B91C6F04E8A352DD9174C2A6F03B8E159D47C62A05E93F1"

    fun deviceToken(deviceId: String): String =
        sha256(deviceId.toByteArray(StandardCharsets.US_ASCII)).copyOfRange(0, 6).toHexLower()

    fun discoveryProfile(hostToken: String): DirectWifiProfile {
        val password = auth(SHARED_SECRET, "discovery-network").toHexUpper().take(63)
        return DirectWifiProfile("WifiDirectFileTransfer-$hostToken", "DIRECT-FT-$hostToken", password)
    }

    fun discoveryLinkId(joinerToken: String, hostToken: String, hostSession: String): String =
        sha256("discovery-link|$joinerToken|$hostToken|$hostSession".toByteArray(StandardCharsets.UTF_8))
            .copyOfRange(0, 16)
            .toHexLower()

    fun confirmationCode(linkId: String, firstDeviceId: String, secondDeviceId: String): String {
        val devices = listOf(firstDeviceId, secondDeviceId).sorted()
        val raw = auth(SHARED_SECRET, "confirm", linkId, devices[0], devices[1])
        val value = ByteBuffer.wrap(raw, 0, 4).order(ByteOrder.LITTLE_ENDIAN).int.toLong() and 0xffffffffL
        return (value % 1_000_000L).toString().padStart(6, '0')
    }

    fun pairId(firstDeviceId: String, secondDeviceId: String): String {
        val devices = listOf(firstDeviceId, secondDeviceId).sorted()
        return auth(SHARED_SECRET, "pair", devices[0], devices[1]).copyOfRange(0, 16).toHexLower()
    }

    fun tag(vararg values: String): String =
        auth(SHARED_SECRET, *values).copyOfRange(0, 16).toHexLower()

    fun verify(tag: String, vararg values: String): Boolean = runCatching {
        if (tag.length != 32) return false
        val actual = ByteArray(16) { tag.substring(it * 2, it * 2 + 2).toInt(16).toByte() }
        MessageDigest.isEqual(actual, auth(SHARED_SECRET, *values).copyOfRange(0, 16))
    }.getOrDefault(false)

    private fun auth(secret: String, vararg values: String): ByteArray {
        val key = sha256(secret.trim().uppercase().toByteArray(StandardCharsets.UTF_8))
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(key, "HmacSHA256"))
        return mac.doFinal(values.joinToString("\u0000").toByteArray(StandardCharsets.UTF_8))
    }

    private fun sha256(data: ByteArray): ByteArray = MessageDigest.getInstance("SHA-256").digest(data)

    private fun ByteArray.toHexLower(): String = joinToString("") { "%02x".format(it.toInt() and 0xff) }
    private fun ByteArray.toHexUpper(): String = joinToString("") { "%02X".format(it.toInt() and 0xff) }
}
