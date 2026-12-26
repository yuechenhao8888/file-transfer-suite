package com.tttlab.filetransfer

import com.tttlab.filetransfer.core.NoticeCode
import com.tttlab.filetransfer.core.identity.Base64Url
import com.tttlab.filetransfer.core.identity.CryptoCodec
import com.tttlab.filetransfer.core.identity.IdentityKeyProvider
import com.tttlab.filetransfer.core.storage.ManifestEntry
import com.tttlab.filetransfer.core.storage.SourcePlanner
import com.tttlab.filetransfer.core.storage.TransferManifest
import com.tttlab.filetransfer.core.transport.TransferMode
import com.tttlab.filetransfer.core.transport.TransportException
import com.tttlab.filetransfer.core.transport.direct.DirectFrameType
import com.tttlab.filetransfer.core.transport.direct.DirectPairAuthentication
import com.tttlab.filetransfer.core.transport.direct.DirectProtocol
import com.tttlab.filetransfer.core.transport.direct.DirectTextMessage
import com.tttlab.filetransfer.core.transport.lan.AuthHello
import com.tttlab.filetransfer.core.transport.lan.LanDiscoveryService
import com.tttlab.filetransfer.core.transport.lan.LanFrameType
import com.tttlab.filetransfer.core.transport.lan.LanProtocol
import com.tttlab.filetransfer.core.transport.lan.LanTextMessage
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.StandardCharsets
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.Signature
import java.security.spec.ECGenParameterSpec

class TestIdentityKeyProvider : IdentityKeyProvider {
    private val keys = HashMap<String, KeyPair>()

    override fun ensureKey(existingAlias: String?): String {
        if (!existingAlias.isNullOrBlank() && keys.containsKey(existingAlias)) return existingAlias
        val alias = existingAlias?.takeIf { it.isNotBlank() } ?: "key-${keys.size + 1}"
        val gen = KeyPairGenerator.getInstance("EC")
        gen.initialize(ECGenParameterSpec("secp256r1"))
        keys[alias] = gen.generateKeyPair()
        return alias
    }

    override fun isAvailable(alias: String?): Boolean = !alias.isNullOrBlank() && keys.containsKey(alias)
    override fun exportPublicKey(alias: String): ByteArray = keys.getValue(alias).public.encoded

    override fun sign(alias: String, data: ByteArray): ByteArray {
        val sig = Signature.getInstance("SHA256withECDSA")
        sig.initSign(keys.getValue(alias).private)
        sig.update(data)
        return CryptoCodec.derToP1363(sig.sign())
    }

    override fun deleteKey(alias: String?) {
        if (alias != null) keys.remove(alias)
    }

    fun generateCertificate(devicePublicKey: ByteArray, rootAlias: String, serial: Long = 1L, issuedAt: Long = 1_700_000_000L): Pair<ByteArray, ByteArray> {
        val domain = "file-transfer/certificate/v1\u0000".toByteArray(StandardCharsets.UTF_8)
        val devId = MessageDigest.getInstance("SHA-256").digest(devicePublicKey).copyOfRange(0, 16)
        val buf = ByteBuffer.allocate(domain.size + 2 + 8 + 16 + 8 + 4 + devicePublicKey.size).order(ByteOrder.BIG_ENDIAN)
        buf.put(domain)
        buf.putShort(1)
        buf.putLong(serial)
        buf.put(devId)
        buf.putLong(issuedAt)
        buf.putInt(devicePublicKey.size)
        buf.put(devicePublicKey)
        val cert = buf.array()
        return cert to sign(rootAlias, cert)
    }
}

class CryptoCodecTest {
    @Test
    fun certificateAndP1363RoundTrip() {
        val provider = TestIdentityKeyProvider()
        val rootAlias = provider.ensureKey("root")
        val devAlias = provider.ensureKey("dev")
        val rootPub = provider.exportPublicKey(rootAlias)
        val devPub = provider.exportPublicKey(devAlias)
        val devId = CryptoCodec.deviceId(devPub)
        val (cert, rootSig) = provider.generateCertificate(devPub, rootAlias)
        assertEquals(64, rootSig.size)

        val parsed = CryptoCodec.parseCertificate(cert)
        assertEquals(1, parsed.version)
        assertEquals(devId, parsed.deviceId)
        assertArrayEquals(devPub, parsed.publicKey)
        CryptoCodec.validateCertificate(devId, cert, rootSig, rootPub)

        val tampered = rootSig.copyOf().apply { this[0] = (this[0].toInt() xor 1).toByte() }
        assertFalse(CryptoCodec.verify(rootPub, cert, tampered))
    }

    @Test
    fun derAndP1363EdgeCases() {
        val highBit = ByteArray(64) { i -> if (i == 0 || i == 32) 0x80.toByte() else 0x01.toByte() }
        val der = CryptoCodec.p1363ToDer(highBit)
        assertArrayEquals(highBit, CryptoCodec.derToP1363(der))

        val leadingZeros = ByteArray(64) { i -> if (i == 31 || i == 63) 0x05.toByte() else 0x00.toByte() }
        val derZero = CryptoCodec.p1363ToDer(leadingZeros)
        assertArrayEquals(leadingZeros, CryptoCodec.derToP1363(derZero))

        try {
            CryptoCodec.p1363ToDer(ByteArray(63))
            fail("Expected invalid signature length")
        } catch (_: SecurityException) {
        }
    }

    @Test
    fun handshakeAndE2eeRoundTrip() {
        val provider = TestIdentityKeyProvider()
        val rootAlias = provider.ensureKey("root")
        val senderAlias = provider.ensureKey("sender")
        val receiverAlias = provider.ensureKey("receiver")
        val rootPub = provider.exportPublicKey(rootAlias)
        val senderId = CryptoCodec.deviceId(provider.exportPublicKey(senderAlias))
        val receiverId = CryptoCodec.deviceId(provider.exportPublicKey(receiverAlias))
        val (sCert, sSig) = provider.generateCertificate(provider.exportPublicKey(senderAlias), rootAlias, 1L)
        val (rCert, rSig) = provider.generateCertificate(provider.exportPublicKey(receiverAlias), rootAlias, 2L)
        val transferId = "0123456789abcdef0123456789abcdef"
        val sessionNonce = ByteArray(32) { it.toByte() }
        val noncePrefix = ByteArray(8) { (it + 1).toByte() }
        val ephA = CryptoCodec.newEphemeralKey()
        val ephB = CryptoCodec.newEphemeralKey()

        val hsA = CryptoCodec.createHandshake("sender", senderId, senderId, receiverId, transferId, ephA.public.encoded, sessionNonce, noncePrefix, Base64Url.encode(sCert), Base64Url.encode(sSig), provider, senderAlias)
        val hsB = CryptoCodec.createHandshake("receiver", receiverId, senderId, receiverId, transferId, ephB.public.encoded, sessionNonce, noncePrefix, Base64Url.encode(rCert), Base64Url.encode(rSig), provider, receiverAlias)
        CryptoCodec.validateHandshake(hsA, "sender", senderId, senderId, receiverId, transferId, rootPub)
        CryptoCodec.validateHandshake(hsB, "receiver", receiverId, senderId, receiverId, transferId, rootPub)

        val keysA = CryptoCodec.deriveTransferKeys(ephA, hsB, transferId, senderId, receiverId)
        val keysB = CryptoCodec.deriveTransferKeys(ephB, hsA, transferId, senderId, receiverId)
        keysA.use { a ->
            keysB.use { b ->
                assertArrayEquals(a.manifest, b.manifest)
                assertArrayEquals(a.content, b.content)
                assertArrayEquals(a.commit, b.commit)
                val plain = "hello\r\nworld".toByteArray(StandardCharsets.UTF_8)
                val enc = CryptoCodec.encryptChunk(a.content, noncePrefix, transferId, senderId, receiverId, 0, plain, 1)
                val dec = CryptoCodec.decryptChunk(b.content, noncePrefix, transferId, senderId, receiverId, 0, enc, plain.size, 1)
                assertArrayEquals(plain, dec)
                try {
                    CryptoCodec.decryptBlob(b.manifest, CryptoCodec.encryptBlob(a.manifest, plain, CryptoCodec.blobAad("manifest", transferId)), CryptoCodec.blobAad("commit", transferId))
                    fail("Expected AAD mismatch failure")
                } catch (_: SecurityException) {
                }
            }
        }
    }

    @Test
    fun lanV2UnsignedSortAndBigEndianCode() {
        val pairId = "0000111122223333-4444555566667777"
        val pubA = byteArrayOf(0x01, 0x02, 0x03)
        val pubB = byteArrayOf(0xff.toByte(), 0x02, 0x03)
        val nA = ByteArray(32) { 0x10 }
        val nB = ByteArray(32) { 0x90.toByte() }

        val codeAB = CryptoCodec.lanConfirmationCode(pairId, pubA, pubB, nA, nB)
        val codeBA = CryptoCodec.lanConfirmationCode(pairId, pubB, pubA, nB, nA)
        assertEquals(codeAB, codeBA)
        assertEquals(6, codeAB.length)

        val expectedHash = MessageDigest.getInstance("SHA-256").digest(
            "file-transfer/lan-confirm/v2\u0000".toByteArray(StandardCharsets.UTF_8) +
                pairId.toByteArray(StandardCharsets.UTF_8) + pubA + pubB + nA + nB
        )
        val expectedNum = ByteBuffer.wrap(expectedHash, 0, 4).order(ByteOrder.BIG_ENDIAN).int.toLong() and 0xffffffffL
        assertEquals((expectedNum % 1_000_000L).toString().padStart(6, '0'), codeAB)

        val tok = CryptoCodec.lanSessionToken(pairId, nA, nB)
        assertEquals(32, tok.length)
        val signInput = CryptoCodec.lanSignInput("initiator", pairId, "01".repeat(16), "02".repeat(16), nB, nA)
        assertTrue(signInput.startsWith("file-transfer/lan-auth/v2\u0000".toByteArray(StandardCharsets.UTF_8)))
    }

    @Test
    fun directConfirmationCodeUsesLittleEndian() {
        val code1 = DirectPairAuthentication.confirmationCode("link1", "aaaa", "bbbb")
        val code2 = DirectPairAuthentication.confirmationCode("link1", "bbbb", "aaaa")
        assertEquals(code1, code2)
        assertEquals(6, code1.length)
        val tag = DirectPairAuthentication.tag("offer", "p", "l", "t")
        assertTrue(DirectPairAuthentication.verify(tag, "offer", "p", "l", "t"))
        assertFalse(DirectPairAuthentication.verify(tag, "offer", "p", "l", "x"))
    }

    @Test
    fun beaconPascalCaseAndTcpCamelCaseNoHtmlEscape() {
        val beaconJson = String(
            LanDiscoveryService.encodeBeacon("0123456789abcdef", "a".repeat(32), "Phone <A&B>", 12345),
            StandardCharsets.UTF_8
        )
        assertTrue(beaconJson.contains("\"Magic\":\"trusted-lan/v2\""))
        assertTrue(beaconJson.contains("\"DiscoveryId\":\"0123456789abcdef\""))
        assertTrue(beaconJson.contains("\"DeviceId\":"))
        assertTrue(beaconJson.contains("\"DeviceName\":\"Phone <A&B>\""))
        assertTrue(beaconJson.contains("\"ServicePort\":12345"))
        assertFalse(beaconJson.contains("\\u003c"))

        val helloJson = String(
            LanProtocol.toJsonBytes(AuthHello(2, "android", "a".repeat(32), "Test=<1>", "0123456789abcdef", 12345, "pub", "nonce")),
            StandardCharsets.UTF_8
        )
        assertTrue(helloJson.contains("\"deviceId\":"))
        assertTrue(helloJson.contains("\"deviceName\":\"Test=<1>\""))
        assertTrue(helloJson.contains("\"publicKey\":\"pub\""))
        assertFalse(helloJson.contains("\\u003c"))
    }

    @Test
    fun worstCaseEscaped2MiBTextFits13MiBFrameAndRejectsOverflow() {
        assertEquals(13 * 1024 * 1024, LanProtocol.MAX_FRAME_LENGTH)
        assertEquals(13 * 1024 * 1024, DirectProtocol.MAX_FRAME_LENGTH)

        val worstText = "\u0001".repeat(SourcePlanner.MAX_MESSAGE_BYTES)
        val lanBytes = LanProtocol.validateJsonFrameSize(
            LanTextMessage("pair", "token", worstText, 123L),
            NoticeCode.LARGE_MESSAGE
        )
        assertTrue(lanBytes.size > 9 * 1024 * 1024)
        assertTrue(lanBytes.size <= LanProtocol.MAX_FRAME_LENGTH)
        val lanOut = java.io.ByteArrayOutputStream()
        LanProtocol.writeFrame(java.io.DataOutputStream(lanOut), LanFrameType.Text, lanBytes)
        val lanFrame = LanProtocol.readFrame(java.io.DataInputStream(java.io.ByteArrayInputStream(lanOut.toByteArray())))
        assertEquals(worstText, LanProtocol.decode(lanFrame.payload, LanTextMessage::class.java).text)

        val directBytes = DirectProtocol.validateJsonFrameSize(
            DirectTextMessage("pair", "link", worstText, 123L, "tag"),
            NoticeCode.LARGE_MESSAGE
        )
        assertTrue(directBytes.size > 9 * 1024 * 1024)
        assertTrue(directBytes.size <= DirectProtocol.MAX_FRAME_LENGTH)
        val directOut = java.io.ByteArrayOutputStream()
        DirectProtocol.writeFrame(java.io.DataOutputStream(directOut), DirectFrameType.Text, directBytes)
        val directFrame = DirectProtocol.readFrame(java.io.DataInputStream(java.io.ByteArrayInputStream(directOut.toByteArray())))
        assertEquals(worstText, DirectProtocol.decode(directFrame.payload, DirectTextMessage::class.java).text)

        try {
            LanProtocol.validateJsonFrameSize(
                LanTextMessage("pair", "token", "a".repeat(LanProtocol.MAX_FRAME_LENGTH + 1), 0L),
                NoticeCode.LARGE_MESSAGE
            )
            fail("Expected oversized JSON rejection")
        } catch (_: TransportException) {
        }
    }

    @Test
    fun offlineModesAllowOver20GiBManifestWhileServerRejects() {
        val totalBytes = 25L * 1024 * 1024 * 1024
        val totalChunks = ((totalBytes + SourcePlanner.CHUNK_SIZE - 1) / SourcePlanner.CHUNK_SIZE).toInt()
        val manifest = TransferManifest(
            version = 1,
            topLevel = listOf("huge.iso"),
            entries = listOf(ManifestEntry("huge.iso", "file", totalBytes, 0, totalChunks, "2026-01-01T00:00:00Z")),
            totalBytes = totalBytes,
            totalChunks = totalChunks
        )

        SourcePlanner.validateManifest(manifest, SourcePlanner.maxTransferBytesFor(TransferMode.TrustedLan))
        SourcePlanner.validateManifest(manifest, SourcePlanner.maxTransferBytesFor(TransferMode.WifiDirect))

        try {
            SourcePlanner.validateManifest(manifest, SourcePlanner.maxTransferBytesFor(TransferMode.Server))
            fail("Expected Server mode to reject >20 GiB manifest")
        } catch (_: IllegalArgumentException) {
        }
    }

    private fun ByteArray.startsWith(prefix: ByteArray): Boolean =
        size >= prefix.size && copyOfRange(0, prefix.size).contentEquals(prefix)
}
