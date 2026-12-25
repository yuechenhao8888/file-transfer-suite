package com.tttlab.filetransfer.core.platform

import android.Manifest
import android.annotation.SuppressLint
import android.content.Context
import android.content.pm.PackageManager
import android.location.LocationManager
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.wifi.WifiInfo
import android.net.wifi.WifiManager
import android.os.Build
import androidx.core.content.ContextCompat
import java.net.Inet4Address

data class WifiSnapshot(
    val key: String,
    val displayName: String,
    val bssid: String,
    val gateway: String,
    val ssid: String = ""
) {
    val hasSsid: Boolean
        get() = ssid.isNotBlank()
}

interface WifiNetworkProvider {
    fun current(): WifiSnapshot?
    fun observeChanges(onChange: () -> Unit): AutoCloseable
    fun refreshMetadata() {}
}

// Reads current Wi-Fi SSID/BSSID via FLAG_INCLUDE_LOCATION_INFO callback and legacy fallback, falling back to gateway tuple.
class AndroidWifiNetworkProvider(context: Context) : WifiNetworkProvider {
    private val app = context.applicationContext
    private val connectivity = app.getSystemService(ConnectivityManager::class.java)
    private val wifi = app.getSystemService(WifiManager::class.java)
    private val locationManager = app.getSystemService(LocationManager::class.java)

    private val callbackLock = Any()
    private val listeners = LinkedHashSet<() -> Unit>()
    private var infoCallback: ConnectivityManager.NetworkCallback? = null

    @Volatile private var cachedNetwork: Network? = null
    @Volatile private var cachedWifiInfo: WifiInfo? = null
    @Volatile private var callbackRegisteredWithLocationReady = false

    override fun current(): WifiSnapshot? {
        val network = connectivity.activeNetwork ?: return null
        val capabilities = connectivity.getNetworkCapabilities(network) ?: return null
        if (!capabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) return null
        val properties = connectivity.getLinkProperties(network) ?: return null
        val route = properties.routes.firstOrNull { it.isDefaultRoute && it.gateway is Inet4Address } ?: return null
        val gateway = route.gateway?.hostAddress.orEmpty()
        if (gateway.isBlank()) return null
        val prefix = properties.linkAddresses.firstOrNull { it.address is Inet4Address }?.prefixLength ?: 0
        val dns = properties.dnsServers
            .filterIsInstance<Inet4Address>()
            .mapNotNull { it.hostAddress }
            .sorted()
            .joinToString(",")

        val (validSsid, validBssid) = resolveWifiIdentity(network, capabilities)
        return buildWifiSnapshot(gateway, prefix, dns, validSsid, validBssid)
    }

    override fun observeChanges(onChange: () -> Unit): AutoCloseable {
        synchronized(callbackLock) {
            listeners.add(onChange)
            if (infoCallback == null) {
                registerInfoCallbackLocked()
            }
        }
        val defaultCallback = createLocationAwareCallback(
            onChanged = { network, capabilities ->
                updateCachedWifiInfo(network, capabilities)
                onChange()
            },
            onLostNetwork = { network ->
                if (cachedNetwork == network) {
                    cachedNetwork = null
                    cachedWifiInfo = null
                }
                onChange()
            },
            onAvailableNetwork = { _ -> onChange() }
        )
        val registeredDefault = runCatching {
            connectivity.registerDefaultNetworkCallback(defaultCallback)
            true
        }.getOrDefault(false)

        return AutoCloseable {
            if (registeredDefault) {
                runCatching { connectivity.unregisterNetworkCallback(defaultCallback) }
            }
            synchronized(callbackLock) {
                listeners.remove(onChange)
                if (listeners.isEmpty()) {
                    unregisterInfoCallbackLocked()
                }
            }
        }
    }

    override fun refreshMetadata() {
        val locationReady = hasFineLocationPermission() && isLocationEnabled()
        synchronized(callbackLock) {
            if (listeners.isEmpty()) return
            if (locationReady && !callbackRegisteredWithLocationReady) {
                unregisterInfoCallbackLocked()
                registerInfoCallbackLocked()
            } else if (!locationReady) {
                callbackRegisteredWithLocationReady = false
            }
        }
    }

    fun hasFineLocationPermission(): Boolean =
        ContextCompat.checkSelfPermission(app, Manifest.permission.ACCESS_FINE_LOCATION) == PackageManager.PERMISSION_GRANTED

    fun isLocationEnabled(): Boolean =
        runCatching { locationManager?.isLocationEnabled == true }.getOrDefault(false)

    private fun registerInfoCallbackLocked() {
        val request = NetworkRequest.Builder()
            .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
            .build()
        val callback = createLocationAwareCallback(
            onChanged = { network, capabilities ->
                val changed = updateCachedWifiInfo(network, capabilities)
                if (changed) notifyListeners()
            },
            onLostNetwork = { network ->
                if (cachedNetwork == network) {
                    cachedNetwork = null
                    cachedWifiInfo = null
                    notifyListeners()
                }
            },
            onAvailableNetwork = { _ -> }
        )
        val ok = runCatching {
            connectivity.registerNetworkCallback(request, callback)
            true
        }.getOrDefault(false)
        if (ok) {
            infoCallback = callback
            callbackRegisteredWithLocationReady = hasFineLocationPermission() && isLocationEnabled()
        }
    }

    private fun unregisterInfoCallbackLocked() {
        infoCallback?.let { cb ->
            runCatching { connectivity.unregisterNetworkCallback(cb) }
        }
        infoCallback = null
        callbackRegisteredWithLocationReady = false
    }

    private fun notifyListeners() {
        val snapshot = synchronized(callbackLock) { listeners.toList() }
        snapshot.forEach { runCatching { it() } }
    }

    private fun updateCachedWifiInfo(network: Network, capabilities: NetworkCapabilities): Boolean {
        if (!capabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) return false
        val info = capabilities.transportInfo as? WifiInfo ?: return false
        val newSsid = sanitizeSsid(info.ssid)
        val newBssid = sanitizeBssid(info.bssid)
        val prevNetwork = cachedNetwork
        val prevInfo = cachedWifiInfo
        val prevSsid = sanitizeSsid(prevInfo?.ssid)
        val prevBssid = sanitizeBssid(prevInfo?.bssid)
        if (prevNetwork == network && newSsid == null && newBssid == null && (prevSsid != null || prevBssid != null)) {
            return false
        }
        cachedNetwork = network
        cachedWifiInfo = info
        return prevNetwork != network || prevSsid != newSsid || prevBssid != newBssid
    }

    private fun createLocationAwareCallback(
        onChanged: (Network, NetworkCapabilities) -> Unit,
        onLostNetwork: (Network) -> Unit,
        onAvailableNetwork: (Network) -> Unit
    ): ConnectivityManager.NetworkCallback {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            object : ConnectivityManager.NetworkCallback(FLAG_INCLUDE_LOCATION_INFO) {
                override fun onAvailable(network: Network) = onAvailableNetwork(network)
                override fun onLost(network: Network) = onLostNetwork(network)
                override fun onCapabilitiesChanged(network: Network, networkCapabilities: NetworkCapabilities) =
                    onChanged(network, networkCapabilities)
            }
        } else {
            object : ConnectivityManager.NetworkCallback() {
                override fun onAvailable(network: Network) = onAvailableNetwork(network)
                override fun onLost(network: Network) = onLostNetwork(network)
                override fun onCapabilitiesChanged(network: Network, networkCapabilities: NetworkCapabilities) =
                    onChanged(network, networkCapabilities)
            }
        }
    }

    @SuppressLint("MissingPermission")
    @Suppress("DEPRECATION")
    private fun resolveWifiIdentity(network: Network, capabilities: NetworkCapabilities): Pair<String?, String?> {
        if (!hasFineLocationPermission()) return null to null
        val candidates = ArrayList<WifiInfo>(3)
        val cached = cachedWifiInfo
        if (cached != null && cachedNetwork == network) {
            candidates.add(cached)
        }
        (capabilities.transportInfo as? WifiInfo)?.let(candidates::add)
        runCatching { wifi.connectionInfo }.getOrNull()?.let(candidates::add)

        var validSsid: String? = null
        var validBssid: String? = null
        for (info in candidates) {
            if (validSsid == null) validSsid = sanitizeSsid(info.ssid)
            if (validBssid == null) validBssid = sanitizeBssid(info.bssid)
            if (validSsid != null && validBssid != null) break
        }
        return validSsid to validBssid
    }

    companion object {
        private const val INVALID_BSSID = "02:00:00:00:00:00"
        private const val UNKNOWN_SSID = "<unknown ssid>"

        internal fun sanitizeSsid(raw: String?): String? {
            val cleaned = raw.orEmpty().trim().removeSurrounding("\"").trim()
            if (cleaned.isEmpty()) return null
            if (cleaned.equals(UNKNOWN_SSID, ignoreCase = true)) return null
            if (cleaned.equals("0x", ignoreCase = true)) return null
            return cleaned
        }

        internal fun sanitizeBssid(raw: String?): String? {
            val cleaned = raw.orEmpty().trim()
            if (cleaned.isEmpty()) return null
            if (cleaned.equals(INVALID_BSSID, ignoreCase = true)) return null
            return cleaned
        }

        internal fun buildWifiSnapshot(
            gateway: String,
            prefix: Int,
            dns: String,
            ssid: String?,
            bssid: String?
        ): WifiSnapshot {
            val validSsid = sanitizeSsid(ssid)
            val validBssid = sanitizeBssid(bssid)
            val displayName = validSsid ?: "Wi-Fi · $gateway"
            return if (validBssid != null) {
                val key = "wifi|${validBssid.lowercase()}|$gateway|$prefix"
                WifiSnapshot(
                    key = key,
                    displayName = displayName,
                    bssid = validBssid,
                    gateway = gateway,
                    ssid = validSsid.orEmpty()
                )
            } else {
                val key = "route|$gateway|$prefix|$dns"
                WifiSnapshot(
                    key = key,
                    displayName = displayName,
                    bssid = "",
                    gateway = gateway,
                    ssid = validSsid.orEmpty()
                )
            }
        }
    }
}
