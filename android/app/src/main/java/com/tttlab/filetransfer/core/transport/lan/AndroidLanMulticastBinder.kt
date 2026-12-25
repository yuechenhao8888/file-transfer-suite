package com.tttlab.filetransfer.core.transport.lan

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.wifi.WifiManager
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.MulticastSocket
import java.net.NetworkInterface

// Binds UDP discovery socket first, then best-effort attaches multicast and collects IPv4 subnet broadcasts.
class AndroidLanMulticastBinder(context: Context) : LanMulticastBinder {
    private val app = context.applicationContext
    private val connectivity = app.getSystemService(ConnectivityManager::class.java)
    private val wifi = app.getSystemService(WifiManager::class.java)
    private var multicastLock: WifiManager.MulticastLock? = null

    override fun openSocket(options: TrustedLanOptions): OpenedDiscoverySocket {
        val activeNetwork = connectivity.activeNetwork
            ?: throw IllegalStateException("当前 Wi-Fi 网络不可用。")
        val caps = connectivity.getNetworkCapabilities(activeNetwork)
        if (caps?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) != true) {
            throw IllegalStateException("当前未连接 Wi-Fi。")
        }
        val ifName = connectivity.getLinkProperties(activeNetwork)?.interfaceName
            ?: throw IllegalStateException("无法读取当前 Wi-Fi 网卡。")
        val networkInterface = NetworkInterface.getByName(ifName)
            ?: throw IllegalStateException("无法打开当前 Wi-Fi 网卡。")
        val lock = wifi.createMulticastLock("ft-trusted-lan-discovery").apply {
            setReferenceCounted(false)
            runCatching { acquire() }
        }
        multicastLock = lock
        val socket = try {
            MulticastSocket(null).apply {
                reuseAddress = true
                broadcast = true
                bind(InetSocketAddress(options.discoveryPort))
            }
        } catch (exception: Exception) {
            release()
            throw exception
        }
        runCatching { socket.networkInterface = networkInterface }
        runCatching { activeNetwork.bindSocket(socket) }
        runCatching { socket.timeToLive = 1 }
        runCatching {
            socket.joinGroup(
                InetSocketAddress(InetAddress.getByName(options.multicastAddress), options.discoveryPort),
                networkInterface
            )
        }
        val subnetBroadcasts = LanDiscoveryService.extractSubnetBroadcasts(networkInterface)
        return OpenedDiscoverySocket(socket, subnetBroadcasts)
    }

    override fun release() {
        runCatching { multicastLock?.release() }
        multicastLock = null
    }
}
