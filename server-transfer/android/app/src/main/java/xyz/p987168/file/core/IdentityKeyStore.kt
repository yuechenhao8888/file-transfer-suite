package xyz.p987168.file.core

import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.PrivateKey
import java.security.Signature
import java.security.spec.ECGenParameterSpec

class IdentityKeyStore {
    private val store: KeyStore get() = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }

    fun ensure(settings: ClientSettings): Pair<ClientSettings, ByteArray> {
        val existing = settings.identityKeyAlias
        if (existing != null && store.containsAlias(existing)) return settings to publicKey(existing)
        val alias = "server-transfer-${java.util.UUID.randomUUID()}"
        val generator = KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore")
        generator.initialize(
            KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_SIGN)
                .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
                .setDigests(KeyProperties.DIGEST_SHA256)
                .build()
        )
        val pair = generator.generateKeyPair()
        return settings.copy(identityKeyAlias = alias) to pair.public.encoded
    }

    fun available(alias: String?): Boolean = alias != null && store.containsAlias(alias)
    fun publicKey(alias: String): ByteArray = store.getCertificate(alias)?.publicKey?.encoded ?: throw ClientException("设备私钥不存在，需要重新授权。")

    fun sign(alias: String, data: ByteArray): ByteArray {
        val privateKey = store.getKey(alias, null) as? PrivateKey ?: throw ClientException("设备私钥不存在，需要重新授权。")
        val signature = Signature.getInstance("SHA256withECDSA")
        signature.initSign(privateKey)
        signature.update(data)
        return CryptoCodec.derToP1363(signature.sign())
    }

    fun delete(alias: String?) { if (alias != null && store.containsAlias(alias)) store.deleteEntry(alias) }
}
