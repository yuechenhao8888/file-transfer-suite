package xyz.q987168.myapplication.core

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import java.net.Inet4Address

class WifiNetworkService(context: Context) {
    private val connectivity = context.getSystemService(ConnectivityManager::class.java)

    fun current(): WifiSnapshot? {
        val network = connectivity.activeNetwork ?: return null
        val capabilities = connectivity.getNetworkCapabilities(network) ?: return null
        if (!capabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) return null
        val properties = connectivity.getLinkProperties(network) ?: return null
        val route = properties.routes.firstOrNull { it.isDefaultRoute && it.gateway is Inet4Address } ?: return null
        val gateway = route.gateway?.hostAddress.orEmpty()
        if (gateway.isBlank()) return null
        val local = properties.linkAddresses.firstOrNull { it.address is Inet4Address }
        val prefix = local?.prefixLength ?: 0
        val dns = properties.dnsServers.filterIsInstance<Inet4Address>().mapNotNull { it.hostAddress }.sorted().joinToString(",")
        val key = "route|$gateway|$prefix|$dns"
        val name = "Wi-Fi · 网关 $gateway"
        return WifiSnapshot(key, name, name, "", gateway)
    }
}
