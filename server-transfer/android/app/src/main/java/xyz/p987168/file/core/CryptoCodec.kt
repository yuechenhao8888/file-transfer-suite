package xyz.p987168.file.core

import android.util.Base64
import com.google.gson.Gson
import java.io.ByteArrayOutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.StandardCharsets
import java.security.KeyFactory
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.Signature
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec
import java.security.spec.X509EncodedKeySpec
import javax.crypto.Cipher
import javax.crypto.KeyAgreement
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

object CryptoCodec {
    private val enrollmentDomain = utf8("file-transfer/enrollment/v1\u0000")
    private val sessionDomain = utf8("file-transfer/session/v1\u0000")
    private val certificateDomain = utf8("file-transfer/certificate/v1\u0000")
    private val handshakeDomain = utf8("file-transfer/ephemeral/v1\u0000")
    private val masterDomain = utf8("file-transfer/master/v1\u0000")
    private val gson = Gson()

    fun enrollmentMessage(deviceName: String, publicKey: ByteArray, nonce: ByteArray) = join(enrollmentDomain, field(utf8(deviceName.trim())), field(publicKey), field(nonce))

    fun sessionMessage(deviceId: String, sessionId: ByteArray, challenge: ByteArray, serverTimeSeconds: Long) = join(
        sessionDomain, u16(1), hexToBytes(deviceId), sessionId, challenge, i64(serverTimeSeconds)
    )

    fun deviceId(publicKey: ByteArray): String = sha256(publicKey).copyOfRange(0, 16).toHex()
    fun base64Url(value: ByteArray): String = Base64.encodeToString(value, Base64.URL_SAFE or Base64.NO_WRAP or Base64.NO_PADDING)
    fun fromBase64Url(value: String): ByteArray = try { Base64.decode(value, Base64.URL_SAFE or Base64.NO_WRAP or Base64.NO_PADDING) } catch (e: Exception) { throw ClientException("编码数据无效。", e) }
    fun random(count: Int): ByteArray = ByteArray(count).also(java.security.SecureRandom()::nextBytes)
    fun newEphemeralKey(): KeyPair = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()

    fun parseCertificate(certificate: ByteArray): ParsedDeviceCertificate {
        var offset = 0
        fun read(count: Int): ByteArray {
            if (count < 0 || offset > certificate.size - count) throw ClientException("设备证书无效。")
            return certificate.copyOfRange(offset, offset + count).also { offset += count }
        }
        if (!read(certificateDomain.size).contentEquals(certificateDomain)) throw ClientException("设备证书无效。")
        val version = ByteBuffer.wrap(read(2)).order(ByteOrder.BIG_ENDIAN).short.toInt() and 0xffff
        val serial = ByteBuffer.wrap(read(8)).order(ByteOrder.BIG_ENDIAN).long
        val deviceId = read(16).toHex()
        val issued = ByteBuffer.wrap(read(8)).order(ByteOrder.BIG_ENDIAN).long
        val length = ByteBuffer.wrap(read(4)).order(ByteOrder.BIG_ENDIAN).int
        val publicKey = read(length)
        if (version != 1 || offset != certificate.size || deviceId(publicKey) != deviceId) throw ClientException("设备证书无效。")
        validateP256(publicKey)
        return ParsedDeviceCertificate(version, serial, deviceId, issued, publicKey)
    }

    fun validateCertificate(expectedDeviceId: String, certificate: ByteArray, rootSignature: ByteArray, rootPublicKey: ByteArray) {
        val parsed = parseCertificate(certificate)
        if (parsed.deviceId != expectedDeviceId || !verify(rootPublicKey, certificate, rootSignature)) throw ClientException("对端设备证书验证失败。")
    }

    fun createHandshake(role: String, deviceId: String, senderId: String, receiverId: String, transferId: String, ephemeralPublicKey: ByteArray, sessionNonce: ByteArray, noncePrefix: ByteArray, settings: ClientSettings, identity: IdentityKeyStore): EndpointHandshake {
        val message = handshakeMessage(role, ephemeralPublicKey, senderId, receiverId, transferId, sessionNonce, noncePrefix)
        return EndpointHandshake(1, role, deviceId, base64Url(ephemeralPublicKey), base64Url(sessionNonce), base64Url(noncePrefix), settings.certificate!!, settings.rootSignature!!, base64Url(identity.sign(settings.identityKeyAlias!!, message)))
    }

    fun validateHandshake(value: EndpointHandshake, role: String, expectedDeviceId: String, senderId: String, receiverId: String, transferId: String, rootPublicKey: ByteArray) {
        if (value.version != 1 || value.role != role || value.deviceId != expectedDeviceId) throw ClientException("传输握手无效。")
        val certificate = fromBase64Url(value.certificate)
        validateCertificate(expectedDeviceId, certificate, fromBase64Url(value.rootSignature), rootPublicKey)
        val parsed = parseCertificate(certificate)
        val ephemeral = fromBase64Url(value.ephemeralPublicKey)
        validateP256(ephemeral)
        val message = handshakeMessage(role, ephemeral, senderId, receiverId, transferId, fromBase64Url(value.sessionNonce), fromBase64Url(value.noncePrefix))
        if (!verify(parsed.publicKey, message, fromBase64Url(value.signature))) throw ClientException("传输握手签名无效。")
    }

    fun deriveTransferKeys(local: KeyPair, peer: EndpointHandshake, transferId: String, senderId: String, receiverId: String): TransferKeys {
        val remote = KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(fromBase64Url(peer.ephemeralPublicKey)))
        val agreement = KeyAgreement.getInstance("ECDH")
        agreement.init(local.private)
        agreement.doPhase(remote, true)
        val secret = agreement.generateSecret()
        val salt = sha256(join(masterDomain, hexToBytes(transferId), hexToBytes(senderId), hexToBytes(receiverId), fromBase64Url(peer.sessionNonce)))
        val master = hkdf(secret, salt, utf8("master"), 32)
        secret.fill(0)
        return TransferKeys(hkdf(master, ByteArray(0), utf8("manifest"), 32), hkdf(master, ByteArray(0), utf8("content"), 32), hkdf(master, ByteArray(0), utf8("commit"), 32)).also { master.fill(0) }
    }

    fun encryptBlob(key: ByteArray, plaintext: ByteArray, aad: ByteArray): ByteArray {
        val nonce = random(12)
        return nonce + aesGcm(Cipher.ENCRYPT_MODE, key, nonce, plaintext, aad)
    }

    fun decryptBlob(key: ByteArray, ciphertext: ByteArray, aad: ByteArray): ByteArray {
        if (ciphertext.size < 28) throw ClientException("加密数据无效。")
        return try { aesGcm(Cipher.DECRYPT_MODE, key, ciphertext.copyOfRange(0, 12), ciphertext.copyOfRange(12, ciphertext.size), aad) }
        catch (e: Exception) { throw ClientException("文件完整性验证失败。", e) }
    }

    fun encryptChunk(key: ByteArray, noncePrefix: ByteArray, transferId: String, senderId: String, receiverId: String, index: Int, plaintext: ByteArray, totalChunks: Int): ByteArray =
        aesGcm(Cipher.ENCRYPT_MODE, key, chunkNonce(noncePrefix, index), plaintext, chunkAad(transferId, senderId, receiverId, index, plaintext.size, totalChunks))

    fun decryptChunk(key: ByteArray, noncePrefix: ByteArray, transferId: String, senderId: String, receiverId: String, index: Int, ciphertext: ByteArray, plaintextLength: Int, totalChunks: Int): ByteArray {
        if (ciphertext.size != plaintextLength + 16) throw ClientException("文件分块长度无效。")
        return try { aesGcm(Cipher.DECRYPT_MODE, key, chunkNonce(noncePrefix, index), ciphertext, chunkAad(transferId, senderId, receiverId, index, plaintextLength, totalChunks)) }
        catch (e: Exception) { throw ClientException("文件完整性验证失败。", e) }
    }

    fun blobAad(label: String, transferId: String) = join(utf8("file-transfer/$label/v1\u0000"), hexToBytes(transferId))
    fun <T> serialize(value: T): ByteArray = utf8(gson.toJson(value))
    fun <T> deserialize(value: ByteArray, type: Class<T>): T = try { gson.fromJson(String(value, StandardCharsets.UTF_8), type) } catch (e: Exception) { throw ClientException("加密数据格式无效。", e) }

    fun verify(publicKey: ByteArray, data: ByteArray, p1363Signature: ByteArray): Boolean = try {
        val signature = Signature.getInstance("SHA256withECDSA")
        signature.initVerify(KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(publicKey)))
        signature.update(data)
        signature.verify(p1363ToDer(p1363Signature))
    } catch (_: Exception) { false }

    fun derToP1363(der: ByteArray): ByteArray {
        var offset = 0
        fun readLength(): Int {
            val first = der[offset++].toInt() and 0xff
            if (first < 0x80) return first
            val count = first and 0x7f
            var length = 0
            repeat(count) { length = (length shl 8) or (der[offset++].toInt() and 0xff) }
            return length
        }
        if ((der[offset++].toInt() and 0xff) != 0x30) throw ClientException("签名格式无效。")
        readLength()
        fun readInteger(): ByteArray {
            if ((der[offset++].toInt() and 0xff) != 0x02) throw ClientException("签名格式无效。")
            val length = readLength()
            if (offset > der.size - length) throw ClientException("签名格式无效。")
            val bytes = der.copyOfRange(offset, offset + length)
            offset += length
            return bytes.dropWhile { it == 0.toByte() }.toByteArray()
        }
        val r = readInteger(); val s = readInteger()
        if (r.size > 32 || s.size > 32) throw ClientException("签名格式无效。")
        return ByteArray(64).also { r.copyInto(it, 32 - r.size); s.copyInto(it, 64 - s.size) }
    }

    private fun p1363ToDer(value: ByteArray): ByteArray {
        if (value.size != 64) throw ClientException("签名格式无效。")
        fun integer(bytes: ByteArray): ByteArray {
            val stripped = bytes.dropWhile { it == 0.toByte() }.toByteArray()
            val raw = if (stripped.isEmpty()) byteArrayOf(0) else stripped
            val positive = if ((raw[0].toInt() and 0x80) != 0) byteArrayOf(0) + raw else raw
            return byteArrayOf(0x02, positive.size.toByte()) + positive
        }
        val body = integer(value.copyOfRange(0, 32)) + integer(value.copyOfRange(32, 64))
        return byteArrayOf(0x30, body.size.toByte()) + body
    }

    private fun handshakeMessage(role: String, ephemeral: ByteArray, senderId: String, receiverId: String, transferId: String, nonce: ByteArray, noncePrefix: ByteArray): ByteArray {
        if (nonce.size != 32 || noncePrefix.size != 8 || role !in setOf("sender", "receiver")) throw ClientException("传输握手无效。")
        return join(handshakeDomain, byteArrayOf(if (role == "sender") 1 else 2), field(ephemeral), hexToBytes(senderId), hexToBytes(receiverId), hexToBytes(transferId), nonce, noncePrefix)
    }

    private fun validateP256(key: ByteArray) {
        val parsed = try { KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(key)) as ECPublicKey } catch (e: Exception) { throw ClientException("公钥格式无效。", e) }
        if (parsed.params.curve.field.fieldSize != 256) throw ClientException("公钥格式无效。")
    }

    private fun aesGcm(mode: Int, key: ByteArray, nonce: ByteArray, input: ByteArray, aad: ByteArray): ByteArray = Cipher.getInstance("AES/GCM/NoPadding").run {
        init(mode, SecretKeySpec(key, "AES"), GCMParameterSpec(128, nonce)); updateAAD(aad); doFinal(input)
    }

    private fun chunkNonce(prefix: ByteArray, index: Int): ByteArray {
        if (prefix.size != 8 || index < 0) throw ClientException("分块参数无效。")
        return prefix + ByteBuffer.allocate(4).order(ByteOrder.BIG_ENDIAN).putInt(index).array()
    }

    private fun chunkAad(transferId: String, senderId: String, receiverId: String, index: Int, length: Int, count: Int) = join(u16(1), hexToBytes(transferId), hexToBytes(senderId), hexToBytes(receiverId), u32(index), u32(length), u32(count))

    private fun hkdf(ikm: ByteArray, salt: ByteArray, info: ByteArray, length: Int): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(if (salt.isEmpty()) ByteArray(32) else salt, "HmacSHA256"))
        val prk = mac.doFinal(ikm)
        val output = ByteArrayOutputStream(); var previous = ByteArray(0); var counter = 1
        while (output.size() < length) {
            mac.init(SecretKeySpec(prk, "HmacSHA256")); previous = mac.doFinal(previous + info + byteArrayOf(counter++.toByte()))
            output.write(previous, 0, minOf(previous.size, length - output.size()))
        }
        prk.fill(0)
        return output.toByteArray()
    }

    private fun field(value: ByteArray) = u32(value.size) + value
    private fun sha256(value: ByteArray) = MessageDigest.getInstance("SHA-256").digest(value)
    private fun utf8(value: String) = value.toByteArray(StandardCharsets.UTF_8)
    private fun join(vararg values: ByteArray) = values.fold(ByteArray(0)) { result, value -> result + value }
    private fun u16(value: Int) = ByteBuffer.allocate(2).order(ByteOrder.BIG_ENDIAN).putShort(value.toShort()).array()
    private fun u32(value: Int) = ByteBuffer.allocate(4).order(ByteOrder.BIG_ENDIAN).putInt(value).array()
    private fun i64(value: Long) = ByteBuffer.allocate(8).order(ByteOrder.BIG_ENDIAN).putLong(value).array()
    private fun hexToBytes(value: String): ByteArray {
        if (value.length % 2 != 0) throw ClientException("标识符无效。")
        return try { ByteArray(value.length / 2) { value.substring(it * 2, it * 2 + 2).toInt(16).toByte() } } catch (e: Exception) { throw ClientException("标识符无效。", e) }
    }
    private fun ByteArray.toHex() = joinToString("") { "%02x".format(it.toInt() and 0xff) }
}
