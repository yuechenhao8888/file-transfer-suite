package com.tttlab.filetransfer.core.transport.lan

data class TrustedLanOptions(
    val discoveryPort: Int = DEFAULT_DISCOVERY_PORT,
    val multicastAddress: String = DEFAULT_MULTICAST_ADDRESS,
    val bindLoopbackOnly: Boolean = false,
    val skipWifiTrustCheck: Boolean = false,
    val useLoopbackDiscovery: Boolean = false,
    val loopbackDiscoveryPorts: List<Int> = emptyList(),
    val pairConfirmationTimeoutMs: Long = 60_000L,
    val ignoreDurationMs: Long = 30_000L,
    val networkChangeDebounceMs: Long = 400L
) {
    companion object {
        const val DEFAULT_DISCOVERY_PORT = 49735
        const val DEFAULT_MULTICAST_ADDRESS = "239.255.77.77"
    }
}
