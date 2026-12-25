package com.tttlab.filetransfer.core.storage

data class ServerSettings(
    val serverUrl: String = "",
    val serverSpkiSha256: String = "",
    val deviceId: String? = null,
    val certificate: String? = null,
    val rootSignature: String? = null,
    val rootPublicKey: String? = null
) {
    val hasEndpointConfig: Boolean
        get() = serverUrl.isNotBlank() && serverSpkiSha256.isNotBlank()

    val isAuthorized: Boolean
        get() = !deviceId.isNullOrBlank() &&
            !certificate.isNullOrBlank() &&
            !rootSignature.isNullOrBlank() &&
            !rootPublicKey.isNullOrBlank()
}

data class TrustedWifi(
    val key: String,
    val displayName: String,
    val bssid: String = "",
    val gateway: String = "",
    val addedAtEpochMs: Long = 0L
)

data class TrustedLanPeer(
    val deviceId: String,
    val deviceName: String,
    val publicKey: String,
    val addedAtEpochMs: Long = 0L,
    val lastSeenEpochMs: Long = 0L
)

data class DirectKnownDevice(
    val deviceId: String,
    val deviceName: String,
    val lastSeenEpochMs: Long = 0L
)

data class AppSettings(
    val schemaVersion: Int = CURRENT_SCHEMA_VERSION,
    val deviceName: String = "Android",
    val inboxTreeUri: String? = null,
    val inboxDisplayName: String? = null,
    val identityKeyAlias: String? = null,
    val directDeviceId: String = "",
    val server: ServerSettings = ServerSettings(),
    val trustedNetworks: List<TrustedWifi> = emptyList(),
    val trustedLanPeers: List<TrustedLanPeer> = emptyList(),
    val directKnownDevices: List<DirectKnownDevice> = emptyList()
) {
    val hasInbox: Boolean
        get() = !inboxTreeUri.isNullOrBlank()

    companion object {
        const val CURRENT_SCHEMA_VERSION = 2
    }
}
