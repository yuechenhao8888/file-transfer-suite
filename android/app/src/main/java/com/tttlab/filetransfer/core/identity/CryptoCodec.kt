package com.tttlab.filetransfer.core.identity

import com.google.gson.GsonBuilder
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

data class ParsedDeviceCertificate(
    val version: Int,
    val serial: Long,
    val deviceId: String,
    val issuedAtSeconds: Long,
    val publicKey: ByteArray
)

data class EndpointHandshake(
    val version: Int,
    val role: String,
    val deviceId: String,
    val ephemeralPublicKey: String,
    val sessionNonce: String,
    val noncePrefix: String,
    val certificate: String,
    val rootSignature: String,
    val signature: String
)

class TransferKeys(
    val manifest: ByteArray,
    val content: ByteArray,
    val commit: ByteArray
) : AutoCloseable {
    override fun close() {
        manifest.fill(0)
        content.fill(0)
        commit.fill(0)
    }
}

// Implements byte-exact Server v1 E2EE/certificate codec and Trusted LAN v2 mutual authentication primitives.
object CryptoCodec {
    private val enrollmentDomain = utf8("file-transfer/enrollment/v1\u0000")
    private val sessionDomain = utf8("file-transfer/session/v1\u0000")
    private val certificateDomain = utf8("file-transfer/certificate/v1\u0000")
    private val handshakeDomain = utf8("file-transfer/ephemeral/v1\u0000")
    private val masterDomain = utf8("file-transfer/master/v1\u0000")
    private val lanAuthDomain = utf8("file-transfer/lan-auth/v2\u0000")
    private val lanConfirmDomain = utf8("file-transfer/lan-confirm/v2\u0000")
    private val lanSessionDomain = utf8("file-transfer/lan-session/v2\u0000")
    private val gson = GsonBuilder().disableHtmlEscaping().create()
    private val secureRandom = java.security.SecureRandom()

    fun deviceId(publicKey: ByteArray): String {
        validateP256PublicKey(publicKey)
        return sha256(publicKey).copyOfRange(0, 16).toHexLower()
    }

    fun publicKeyFingerprint(publicKey: ByteArray): String = sha256(publicKey).toHexLower()

    fun formatShortFingerprint(hexFingerprint: String): String {
        val clean = hexFingerprint.trim().uppercase()
        if (clean.length < 16) return clean
        return "${clean.substring(0, 4)}-${clean.substring(4, 8)}-${clean.substring(8, 12)}-${clean.substring(12, 16)}"
    }

    fun randomBytes(count: Int): ByteArray = ByteArray(count).also(secureRandom::nextBytes)

    fun newEphemeralKey(): KeyPair =
        KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()

    fun enrollmentMessage(deviceName: String, publicKey: ByteArray, nonce: ByteArray): ByteArray {
        require(nonce.size == 32) { "Nonce 长度无效。" }
        validateP256PublicKey(publicKey)
        return join(enrollmentDomain, field(utf8(deviceName.trim())), field(publicKey), field(nonce))
    }

    fun sessionMessage(deviceId: String, sessionId: ByteArray, challenge: ByteArray, serverTimeSeconds: Long): ByteArray {
        val idBytes = hexToBytes(deviceId)
        require(idBytes.size == 16 && sessionId.size == 16 && challenge.size == 32) { "会话签名参数无效。" }
        return join(sessionDomain, u16be(1), idBytes, sessionId, challenge, i64be(serverTimeSeconds))
    }

    fun parseCertificate(certificate: ByteArray): ParsedDeviceCertificate {
        var offset = 0
        fun read(count: Int): ByteArray {
            if (count < 0 || offset < 0 || certificate.size - offset < count) {
                throw SecurityException("设备证书无效。")
            }
            return certificate.copyOfRange(offset, offset + count).also { offset += count }
        }
        if (!read(certificateDomain.size).contentEquals(certificateDomain)) {
            throw SecurityException("设备证书无效。")
        }
        val version = ByteBuffer.wrap(read(2)).order(ByteOrder.BIG_ENDIAN).short.toInt() and 0xffff
        if (version != 1) throw SecurityException("设备证书版本不受支持。")
        val serial = ByteBuffer.wrap(read(8)).order(ByteOrder.BIG_ENDIAN).long
        val deviceIdBytes = read(16)
        val issuedAt = ByteBuffer.wrap(read(8)).order(ByteOrder.BIG_ENDIAN).long
        val keyLen = ByteBuffer.wrap(read(4)).order(ByteOrder.BIG_ENDIAN).int
        if (keyLen < 1 || keyLen > 512) throw SecurityException("设备证书无效。")
        val publicKey = read(keyLen)
        if (offset != certificate.size) throw SecurityException("设备证书无效。")
        validateP256PublicKey(publicKey)
        if (!MessageDigest.isEqual(deviceIdBytes, sha256(publicKey).copyOfRange(0, 16))) {
            throw SecurityException("设备证书与公钥不匹配。")
        }
        return ParsedDeviceCertificate(version, serial, deviceIdBytes.toHexLower(), issuedAt, publicKey)
    }

    fun validateCertificate(expectedDeviceId: String, certificate: ByteArray, rootSignature: ByteArray, rootPublicKey: ByteArray) {
        val parsed = parseCertificate(certificate)
        if (!parsed.deviceId.equals(expectedDeviceId, ignoreCase = true) || !verify(rootPublicKey, certificate, rootSignature)) {
            throw SecurityException("对端设备证书验证失败。")
        }
    }

    fun createHandshake(
        role: String,
        deviceId: String,
        senderId: String,
        receiverId: String,
        transferId: String,
        ephemeralPublicKey: ByteArray,
        sessionNonce: ByteArray,
        noncePrefix: ByteArray,
        certificate: String,
        rootSignature: String,
        identity: IdentityKeyProvider,
        identityKeyAlias: String
    ): EndpointHandshake {
        val message = handshakeMessage(role, ephemeralPublicKey, senderId, receiverId, transferId, sessionNonce, noncePrefix)
        val signature = identity.sign(identityKeyAlias, message)
        return EndpointHandshake(
            version = 1,
            role = role,
            deviceId = deviceId,
            ephemeralPublicKey = Base64Url.encode(ephemeralPublicKey),
            sessionNonce = Base64Url.encode(sessionNonce),
            noncePrefix = Base64Url.encode(noncePrefix),
            certificate = certificate,
            rootSignature = rootSignature,
            signature = Base64Url.encode(signature)
        )
    }

    fun validateHandshake(
        value: EndpointHandshake,
        role: String,
        expectedDeviceId: String,
        senderId: String,
        receiverId: String,
        transferId: String,
        rootPublicKey: ByteArray
    ) {
        if (value.version != 1 || value.role != role || value.deviceId != expectedDeviceId) {
            throw SecurityException("传输握手无效。")
        }
        val certificate = Base64Url.decode(value.certificate)
        val rootSignature = Base64Url.decode(value.rootSignature)
        validateCertificate(expectedDeviceId, certificate, rootSignature, rootPublicKey)
        val parsed = parseCertificate(certificate)
        val ephemeral = Base64Url.decode(value.ephemeralPublicKey)
        validateP256PublicKey(ephemeral)
        val message = handshakeMessage(
            role,
            ephemeral,
            senderId,
            receiverId,
            transferId,
            Base64Url.decode(value.sessionNonce),
            Base64Url.decode(value.noncePrefix)
        )
        if (!verify(parsed.publicKey, message, Base64Url.decode(value.signature))) {
            throw SecurityException("传输握手签名无效。")
        }
    }

    fun deriveTransferKeys(
        local: KeyPair,
        peer: EndpointHandshake,
        transferId: String,
        senderId: String,
        receiverId: String
    ): TransferKeys {
        val peerEphemeral = Base64Url.decode(peer.ephemeralPublicKey)
        validateP256PublicKey(peerEphemeral)
        val remote = KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(peerEphemeral))
        val agreement = KeyAgreement.getInstance("ECDH")
        agreement.init(local.private)
        agreement.doPhase(remote, true)
        val secret = agreement.generateSecret()
        val salt = sha256(
            join(
                masterDomain,
                hexToBytes(transferId),
                hexToBytes(senderId),
                hexToBytes(receiverId),
                Base64Url.decode(peer.sessionNonce)
            )
        )
        val master = hkdf(secret, salt, utf8("master"), 32)
        secret.fill(0)
        return try {
            TransferKeys(
                hkdf(master, ByteArray(0), utf8("manifest"), 32),
                hkdf(master, ByteArray(0), utf8("content"), 32),
                hkdf(master, ByteArray(0), utf8("commit"), 32)
            )
        } finally {
            master.fill(0)
        }
    }

    fun encryptBlob(key: ByteArray, plaintext: ByteArray, aad: ByteArray): ByteArray {
        val nonce = randomBytes(12)
        return nonce + aesGcm(Cipher.ENCRYPT_MODE, key, nonce, plaintext, aad)
    }

    fun decryptBlob(key: ByteArray, ciphertext: ByteArray, aad: ByteArray): ByteArray {
        if (ciphertext.size < 28) throw SecurityException("加密数据无效。")
        return try {
            aesGcm(Cipher.DECRYPT_MODE, key, ciphertext.copyOfRange(0, 12), ciphertext.copyOfRange(12, ciphertext.size), aad)
        } catch (exception: Exception) {
            throw SecurityException("加密数据校验失败。", exception)
        }
    }

    fun encryptChunk(
        key: ByteArray,
        noncePrefix: ByteArray,
        transferId: String,
        senderId: String,
        receiverId: String,
        index: Int,
        plaintext: ByteArray,
        totalChunks: Int
    ): ByteArray = aesGcm(
        Cipher.ENCRYPT_MODE,
        key,
        chunkNonce(noncePrefix, index),
        plaintext,
        chunkAad(transferId, senderId, receiverId, index, plaintext.size, totalChunks)
    )

    fun decryptChunk(
        key: ByteArray,
        noncePrefix: ByteArray,
        transferId: String,
        senderId: String,
        receiverId: String,
        index: Int,
        ciphertext: ByteArray,
        plaintextLength: Int,
        totalChunks: Int
    ): ByteArray {
        if (ciphertext.size != plaintextLength + 16) throw SecurityException("文件分块长度无效。")
        return try {
            aesGcm(
                Cipher.DECRYPT_MODE,
                key,
                chunkNonce(noncePrefix, index),
                ciphertext,
                chunkAad(transferId, senderId, receiverId, index, plaintextLength, totalChunks)
            )
        } catch (exception: Exception) {
            throw SecurityException("文件分块校验失败。", exception)
        }
    }

    fun blobAad(label: String, transferId: String): ByteArray =
        join(utf8("file-transfer/$label/v1\u0000"), hexToBytes(transferId))

    fun lanSignInput(
        role: String,
        pairId: String,
        signerDeviceId: String,
        peerDeviceId: String,
        peerNonce: ByteArray,
        signerNonce: ByteArray
    ): ByteArray {
        require(peerNonce.size == 32 && signerNonce.size == 32) { "局域网认证随机数无效。" }
        return join(
            lanAuthDomain,
            field(utf8(role)),
            field(utf8(pairId)),
            field(hexToBytes(signerDeviceId)),
            field(hexToBytes(peerDeviceId)),
            field(peerNonce),
            field(signerNonce)
        )
    }

    fun lanConfirmationCode(
        pairId: String,
        publicKeyA: ByteArray,
        publicKeyB: ByteArray,
        nonceA: ByteArray,
        nonceB: ByteArray
    ): String {
        val (pub0, pub1) = if (compareUnsigned(publicKeyA, publicKeyB) <= 0) publicKeyA to publicKeyB else publicKeyB to publicKeyA
        val (n0, n1) = if (compareUnsigned(nonceA, nonceB) <= 0) nonceA to nonceB else nonceB to nonceA
        val hash = sha256(join(lanConfirmDomain, utf8(pairId), pub0, pub1, n0, n1))
        val value = ByteBuffer.wrap(hash, 0, 4).order(ByteOrder.BIG_ENDIAN).int.toLong() and 0xffffffffL
        return (value % 1_000_000L).toString().padStart(6, '0')
    }

    fun lanSessionToken(pairId: String, initiatorNonce: ByteArray, responderNonce: ByteArray): String =
        sha256(join(lanSessionDomain, utf8(pairId), initiatorNonce, responderNonce)).copyOfRange(0, 16).toHexLower()

    fun <T> serialize(value: T): ByteArray = utf8(gson.toJson(value))

    fun <T> deserialize(value: ByteArray, type: Class<T>): T =
        try {
            gson.fromJson(String(value, StandardCharsets.UTF_8), type)
                ?: throw SecurityException("数据格式无效。")
        } catch (exception: Exception) {
            throw SecurityException("数据格式无效。", exception)
        }

    fun verify(publicKey: ByteArray, data: ByteArray, p1363Signature: ByteArray): Boolean {
        if (p1363Signature.size != 64) return false
        return try {
            validateP256PublicKey(publicKey)
            val key = KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(publicKey))
            val signature = Signature.getInstance("SHA256withECDSA")
            signature.initVerify(key)
            signature.update(data)
            signature.verify(p1363ToDer(p1363Signature))
        } catch (_: Exception) {
            false
        }
    }

    fun derToP1363(der: ByteArray): ByteArray {
        var offset = 0
        fun readLength(): Int {
            if (offset >= der.size) throw SecurityException("签名格式无效。")
            val first = der[offset++].toInt() and 0xff
            if (first < 0x80) return first
            val count = first and 0x7f
            if (count == 0 || count > 4 || offset + count > der.size) throw SecurityException("签名格式无效。")
            var length = 0
            repeat(count) { length = (length shl 8) or (der[offset++].toInt() and 0xff) }
            return length
        }
        if (der.isEmpty() || (der[offset++].toInt() and 0xff) != 0x30) throw SecurityException("签名格式无效。")
        val seqLen = readLength()
        if (seqLen < 0 || offset + seqLen != der.size) throw SecurityException("签名格式无效。")
        fun readInteger(): ByteArray {
            if (offset >= der.size || (der[offset++].toInt() and 0xff) != 0x02) throw SecurityException("签名格式无效。")
            val len = readLength()
            if (len < 1 || offset + len > der.size) throw SecurityException("签名格式无效。")
            val raw = der.copyOfRange(offset, offset + len)
            offset += len
            if (raw.size > 1 && raw[0] == 0.toByte() && (raw[1].toInt() and 0x80) == 0) {
                throw SecurityException("签名格式无效。")
            }
            var start = 0
            while (start < raw.size && raw[start] == 0.toByte()) start++
            return raw.copyOfRange(start, raw.size)
        }
        val r = readInteger()
        val s = readInteger()
        if (offset != der.size || r.size > 32 || s.size > 32) throw SecurityException("签名格式无效。")
        return ByteArray(64).also {
            r.copyInto(it, 32 - r.size)
            s.copyInto(it, 64 - s.size)
        }
    }

    fun p1363ToDer(value: ByteArray): ByteArray {
        if (value.size != 64) throw SecurityException("签名格式无效。")
        fun encodeInt(bytes: ByteArray): ByteArray {
            var start = 0
            while (start < bytes.size && bytes[start] == 0.toByte()) start++
            val raw = if (start == bytes.size) byteArrayOf(0) else bytes.copyOfRange(start, bytes.size)
            val positive = if ((raw[0].toInt() and 0x80) != 0) byteArrayOf(0) + raw else raw
            return byteArrayOf(0x02, positive.size.toByte()) + positive
        }
        val body = encodeInt(value.copyOfRange(0, 32)) + encodeInt(value.copyOfRange(32, 64))
        return byteArrayOf(0x30, body.size.toByte()) + body
    }

    fun validateP256PublicKey(publicKey: ByteArray) {
        if (publicKey.isEmpty()) throw SecurityException("公钥格式无效。")
        val derLen = readDerTotalLength(publicKey)
        if (derLen != publicKey.size) throw SecurityException("公钥格式无效。")
        val parsed = try {
            KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(publicKey)) as? ECPublicKey
        } catch (exception: Exception) {
            throw SecurityException("公钥格式无效。", exception)
        } ?: throw SecurityException("公钥格式无效。")
        if (parsed.params.curve.field.fieldSize != 256) {
            throw SecurityException("公钥格式无效。")
        }
    }

    fun fixedTimeEqualsAscii(left: String, right: String): Boolean =
        MessageDigest.isEqual(utf8(left), utf8(right))

    fun hexToBytes(value: String): ByteArray {
        if (value.length % 2 != 0) throw SecurityException("标识符无效。")
        return try {
            ByteArray(value.length / 2) { value.substring(it * 2, it * 2 + 2).toInt(16).toByte() }
        } catch (exception: Exception) {
            throw SecurityException("标识符无效。", exception)
        }
    }

    fun ByteArray.toHexLower(): String {
        val out = CharArray(size * 2)
        val digits = "0123456789abcdef"
        for (i in indices) {
            val v = this[i].toInt() and 0xff
            out[i * 2] = digits[v ushr 4]
            out[i * 2 + 1] = digits[v and 0x0f]
        }
        return String(out)
    }

    private fun readDerTotalLength(data: ByteArray): Int {
        if (data.size < 2 || (data[0].toInt() and 0xff) != 0x30) return -1
        val first = data[1].toInt() and 0xff
        if (first < 0x80) return 2 + first
        val count = first and 0x7f
        if (count == 0 || count > 4 || 2 + count > data.size) return -1
        var len = 0
        for (i in 0 until count) {
            len = (len shl 8) or (data[2 + i].toInt() and 0xff)
        }
        return 2 + count + len
    }

    private fun compareUnsigned(a: ByteArray, b: ByteArray): Int {
        val limit = minOf(a.size, b.size)
        for (i in 0 until limit) {
            val av = a[i].toInt() and 0xff
            val bv = b[i].toInt() and 0xff
            if (av != bv) return av - bv
        }
        return a.size - b.size
    }

    private fun handshakeMessage(
        role: String,
        ephemeral: ByteArray,
        senderId: String,
        receiverId: String,
        transferId: String,
        nonce: ByteArray,
        noncePrefix: ByteArray
    ): ByteArray {
        if (nonce.size != 32 || noncePrefix.size != 8 || role !in setOf("sender", "receiver")) {
            throw SecurityException("传输握手无效。")
        }
        return join(
            handshakeDomain,
            byteArrayOf(if (role == "sender") 1 else 2),
            field(ephemeral),
            hexToBytes(senderId),
            hexToBytes(receiverId),
            hexToBytes(transferId),
            nonce,
            noncePrefix
        )
    }

    private fun aesGcm(mode: Int, key: ByteArray, nonce: ByteArray, input: ByteArray, aad: ByteArray): ByteArray =
        Cipher.getInstance("AES/GCM/NoPadding").run {
            init(mode, SecretKeySpec(key, "AES"), GCMParameterSpec(128, nonce))
            updateAAD(aad)
            doFinal(input)
        }

    private fun chunkNonce(prefix: ByteArray, index: Int): ByteArray {
        require(prefix.size == 8 && index >= 0) { "分块参数无效。" }
        return prefix + u32be(index)
    }

    private fun chunkAad(transferId: String, senderId: String, receiverId: String, index: Int, length: Int, count: Int): ByteArray =
        join(u16be(1), hexToBytes(transferId), hexToBytes(senderId), hexToBytes(receiverId), u32be(index), u32be(length), u32be(count))

    private fun hkdf(ikm: ByteArray, salt: ByteArray, info: ByteArray, length: Int): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        val actualSalt = if (salt.isEmpty()) ByteArray(32) else salt
        mac.init(SecretKeySpec(actualSalt, "HmacSHA256"))
        val prk = mac.doFinal(ikm)
        val output = ByteArrayOutputStream()
        var previous = ByteArray(0)
        var counter = 1
        while (output.size() < length) {
            mac.init(SecretKeySpec(prk, "HmacSHA256"))
            previous = mac.doFinal(previous + info + byteArrayOf(counter++.toByte()))
            output.write(previous, 0, minOf(previous.size, length - output.size()))
        }
        prk.fill(0)
        return output.toByteArray()
    }

    private fun field(value: ByteArray): ByteArray = u32be(value.size) + value
    private fun sha256(value: ByteArray): ByteArray = MessageDigest.getInstance("SHA-256").digest(value)
    private fun utf8(value: String): ByteArray = value.toByteArray(StandardCharsets.UTF_8)
    private fun u16be(value: Int): ByteArray = ByteBuffer.allocate(2).order(ByteOrder.BIG_ENDIAN).putShort(value.toShort()).array()
    private fun u32be(value: Int): ByteArray = ByteBuffer.allocate(4).order(ByteOrder.BIG_ENDIAN).putInt(value).array()
    private fun i64be(value: Long): ByteArray = ByteBuffer.allocate(8).order(ByteOrder.BIG_ENDIAN).putLong(value).array()

    private fun join(vararg values: ByteArray): ByteArray {
        val total = values.sumOf { it.size }
        val out = ByteArray(total)
        var offset = 0
        for (item in values) {
            item.copyInto(out, offset)
            offset += item.size
        }
        return out
    }
}
