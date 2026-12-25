package com.tttlab.filetransfer.core.transport.lan

import com.google.gson.GsonBuilder
import com.google.gson.annotations.SerializedName
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.io.Closeable
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.MulticastSocket
import java.net.NetworkInterface
import java.nio.charset.StandardCharsets

data class LanBeacon(
    @SerializedName("Magic") val magic: String,
    @SerializedName("DiscoveryId") val discoveryId: String,
    @SerializedName("DeviceId") val deviceId: String,
    @SerializedName("DeviceName") val deviceName: String,
    @SerializedName("ServicePort") val servicePort: Int
)

data class OpenedDiscoverySocket(
    val socket: DatagramSocket,
    val subnetBroadcasts: List<InetAddress> = emptyList()
)

interface LanMulticastBinder {
    fun openSocket(options: TrustedLanOptions): OpenedDiscoverySocket
    fun release()
}

// UDP discovery service broadcasting strictly PascalCase trusted-lan/v2 beacons.
class LanDiscoveryService(
    private val options: TrustedLanOptions,
    private val multicastBinder: LanMulticastBinder? = null,
    private val onPeerFound: (LanDiscoveryPeer) -> Unit
) : Closeable {
    private val gson = GsonBuilder().disableHtmlEscaping().create()
    @Volatile private var socket: DatagramSocket? = null
    private var receiveJob: Job? = null
    private var announceJob: Job? = null
    private var selfDiscoveryId: String = ""

    fun start(
        scope: CoroutineScope,
        discoveryId: String,
        deviceId: String,
        deviceName: String,
        servicePort: Int
    ) {
        selfDiscoveryId = discoveryId
        val openedResult = if (options.useLoopbackDiscovery) {
            OpenedDiscoverySocket(
                DatagramSocket(null).apply {
                    reuseAddress = true
                    bind(InetSocketAddress(InetAddress.getLoopbackAddress(), options.discoveryPort))
                }
            )
        } else if (multicastBinder != null) {
            multicastBinder.openSocket(options)
        } else {
            val iface = defaultWifiInterface()
            val sock = MulticastSocket(null).apply {
                reuseAddress = true
                broadcast = true
                bind(InetSocketAddress(options.discoveryPort))
                runCatching { timeToLive = 1 }
                if (iface != null) {
                    runCatching { this.networkInterface = iface }
                    runCatching {
                        joinGroup(
                            InetSocketAddress(InetAddress.getByName(options.multicastAddress), options.discoveryPort),
                            iface
                        )
                    }
                }
            }
            val subnets = iface?.let(::extractSubnetBroadcasts).orEmpty()
            OpenedDiscoverySocket(sock, subnets)
        }
        val opened = openedResult.socket
        socket = opened
        val beaconBytes = encodeBeacon(discoveryId, deviceId, deviceName, servicePort)
        receiveJob = scope.launch(Dispatchers.IO) { receiveLoop(opened) }
        announceJob = scope.launch(Dispatchers.IO) { announceLoop(opened, beaconBytes, openedResult.subnetBroadcasts) }
    }

    private suspend fun announceLoop(target: DatagramSocket, payload: ByteArray, subnetBroadcasts: List<InetAddress>) {
        val targets = if (options.useLoopbackDiscovery) {
            emptyList()
        } else {
            buildBroadcastTargets(options.multicastAddress, subnetBroadcasts)
        }
        val loopback = InetAddress.getLoopbackAddress()
        while (socket === target && !target.isClosed) {
            if (options.useLoopbackDiscovery) {
                for (port in options.loopbackDiscoveryPorts) {
                    if (port == options.discoveryPort) continue
                    runCatching { target.send(DatagramPacket(payload, payload.size, loopback, port)) }
                }
            } else {
                for (addr in targets) {
                    runCatching { target.send(DatagramPacket(payload, payload.size, addr, options.discoveryPort)) }
                }
            }
            delay(1_000)
        }
    }

    private suspend fun receiveLoop(target: DatagramSocket) {
        val buffer = ByteArray(2048)
        while (socket === target && !target.isClosed) {
            try {
                val packet = DatagramPacket(buffer, buffer.size)
                target.receive(packet)
                val beacon = decodeBeacon(packet.data, packet.offset, packet.length) ?: continue
                if (beacon.magic != MAGIC ||
                    beacon.discoveryId == selfDiscoveryId ||
                    beacon.discoveryId.length != 16 ||
                    beacon.deviceId.length != 32 ||
                    beacon.deviceName.isBlank() ||
                    beacon.servicePort <= 0 ||
                    beacon.servicePort > 65535
                ) {
                    continue
                }
                val host = LanProtocol.normalizeIp(packet.address)
                onPeerFound(LanDiscoveryPeer(host, beacon.servicePort, beacon.discoveryId, beacon.deviceId, beacon.deviceName))
            } catch (_: Exception) {
                if (target.isClosed) break
            }
        }
    }

    override fun close() {
        val current = socket
        socket = null
        receiveJob?.cancel()
        announceJob?.cancel()
        receiveJob = null
        announceJob = null
        runCatching { current?.close() }
        runCatching { multicastBinder?.release() }
    }

    private fun defaultWifiInterface(): NetworkInterface? =
        NetworkInterface.getNetworkInterfaces()?.toList()
            ?.firstOrNull { !it.isLoopback && it.isUp && it.supportsMulticast() }

    companion object {
        const val MAGIC = "trusted-lan/v2"
        private val sharedGson = GsonBuilder().disableHtmlEscaping().create()

        fun buildBroadcastTargets(multicastAddress: String, subnetBroadcasts: List<InetAddress>): List<InetAddress> {
            val map = LinkedHashMap<String, InetAddress>()
            runCatching { InetAddress.getByName(multicastAddress) }.getOrNull()?.let { addr ->
                addr.hostAddress?.let { map[it] = addr }
            }
            runCatching { InetAddress.getByName("255.255.255.255") }.getOrNull()?.let { addr ->
                addr.hostAddress?.let { map[it] = addr }
            }
            for (addr in subnetBroadcasts) {
                if (addr is Inet4Address && !addr.isLoopbackAddress) {
                    addr.hostAddress?.let { map[it] = addr }
                }
            }
            return map.values.toList()
        }

        fun extractSubnetBroadcasts(networkInterface: NetworkInterface): List<InetAddress> =
            runCatching {
                networkInterface.interfaceAddresses
                    .mapNotNull { it.broadcast }
                    .filter { it is Inet4Address && !it.isLoopbackAddress && it.hostAddress != "255.255.255.255" }
                    .distinctBy { it.hostAddress }
            }.getOrDefault(emptyList())

        fun encodeBeacon(discoveryId: String, deviceId: String, deviceName: String, servicePort: Int): ByteArray =
            sharedGson.toJson(LanBeacon(MAGIC, discoveryId, deviceId, deviceName, servicePort))
                .toByteArray(StandardCharsets.UTF_8)

        fun decodeBeacon(data: ByteArray, offset: Int = 0, length: Int = data.size - offset): LanBeacon? =
            runCatching {
                val json = String(data, offset, length, StandardCharsets.UTF_8)
                sharedGson.fromJson(json, LanBeacon::class.java)
            }.getOrNull()
    }
}
