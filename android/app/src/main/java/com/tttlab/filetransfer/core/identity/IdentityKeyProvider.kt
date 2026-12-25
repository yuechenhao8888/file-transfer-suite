package com.tttlab.filetransfer.core.identity

import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.PrivateKey
import java.security.Signature
import java.security.spec.ECGenParameterSpec
import java.util.UUID

interface IdentityKeyProvider {
    fun ensureKey(existingAlias: String?): String
    fun isAvailable(alias: String?): Boolean
    fun exportPublicKey(alias: String): ByteArray
    fun sign(alias: String, data: ByteArray): ByteArray
    fun deleteKey(alias: String?)
}

// Manages the single non-exportable ECDSA P-256 identity keypair inside AndroidKeyStore.
class AndroidKeystoreIdentityProvider : IdentityKeyProvider {
    private val store: KeyStore
        get() = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }

    override fun ensureKey(existingAlias: String?): String {
        val ks = store
        if (!existingAlias.isNullOrBlank() && ks.containsAlias(existingAlias)) {
            return existingAlias
        }
        val alias = "ft-device-identity-${UUID.randomUUID()}"
        val generator = KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore")
        generator.initialize(
            KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_SIGN)
                .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
                .setDigests(KeyProperties.DIGEST_SHA256)
                .build()
        )
        generator.generateKeyPair()
        return alias
    }

    override fun isAvailable(alias: String?): Boolean =
        !alias.isNullOrBlank() && runCatching { store.containsAlias(alias) }.getOrDefault(false)

    override fun exportPublicKey(alias: String): ByteArray =
        store.getCertificate(alias)?.publicKey?.encoded
            ?: throw SecurityException("本机身份密钥不存在。")

    override fun sign(alias: String, data: ByteArray): ByteArray {
        val privateKey = store.getKey(alias, null) as? PrivateKey
            ?: throw SecurityException("本机身份私钥不可用。")
        val signature = Signature.getInstance("SHA256withECDSA")
        signature.initSign(privateKey)
        signature.update(data)
        return CryptoCodec.derToP1363(signature.sign())
    }

    override fun deleteKey(alias: String?) {
        if (alias.isNullOrBlank()) return
        val ks = store
        if (ks.containsAlias(alias)) ks.deleteEntry(alias)
    }
}
