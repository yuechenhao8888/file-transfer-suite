package xyz.v987168.myapplication.core

import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.MessageDigest
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

object PairAuthentication {
    const val SHARED_SECRET = "B7C4F8A19D53E6027B91C6F04E8A352DD9174C2A6F03B8E159D47C62A05E93F1"

    fun deviceToken(deviceId: String) = sha256(deviceId.toByteArray(Charsets.US_ASCII)).copyOfRange(0, 6).hex(false)

    fun discoveryProfile(hostToken: String): WifiProfile {
        val password = auth(SHARED_SECRET, "discovery-network").hex(true).take(63)
        return WifiProfile("WifiDirectFileTransfer-$hostToken", "DIRECT-FT-$hostToken", password)
    }

    fun discoveryLinkId(joinerToken: String, hostToken: String, hostSession: String) = sha256("discovery-link|$joinerToken|$hostToken|$hostSession".toByteArray()).copyOfRange(0, 16).hex(false)

    fun confirmationCode(linkId: String, firstDeviceId: String, secondDeviceId: String): String {
        val devices = listOf(firstDeviceId, secondDeviceId).sorted()
        val value = ByteBuffer.wrap(auth(SHARED_SECRET, "confirm", linkId, devices[0], devices[1]), 0, 4).order(ByteOrder.LITTLE_ENDIAN).int.toLong() and 0xffffffffL
        return (value % 1_000_000).toString().padStart(6, '0')
    }

    fun pairId(firstDeviceId: String, secondDeviceId: String): String {
        val devices = listOf(firstDeviceId, secondDeviceId).sorted()
        return auth(SHARED_SECRET, "pair", devices[0], devices[1]).copyOfRange(0, 16).hex(false)
    }

    fun tag(vararg values: String) = auth(SHARED_SECRET, *values).copyOfRange(0, 16).hex(false)

    fun verify(tag: String, vararg values: String): Boolean = runCatching {
        MessageDigest.isEqual(tag.hexBytes(), auth(SHARED_SECRET, *values).copyOfRange(0, 16))
    }.getOrDefault(false)

    private fun auth(secret: String, vararg values: String): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(sha256(secret.trim().uppercase().toByteArray()), "HmacSHA256"))
        return mac.doFinal(values.joinToString("\u0000").toByteArray())
    }

    private fun sha256(value: ByteArray) = MessageDigest.getInstance("SHA-256").digest(value)
    private fun ByteArray.hex(upper: Boolean) = joinToString("") { if (upper) "%02X".format(it.toInt() and 0xff) else "%02x".format(it.toInt() and 0xff) }
    private fun String.hexBytes(): ByteArray {
        require(length % 2 == 0)
        return chunked(2).map { it.toInt(16).toByte() }.toByteArray()
    }
}
