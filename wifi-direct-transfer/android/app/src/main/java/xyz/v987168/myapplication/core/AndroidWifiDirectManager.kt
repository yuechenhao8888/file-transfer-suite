package xyz.v987168.myapplication.core

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.wifi.WifiManager
import android.net.wifi.WifiNetworkSpecifier
import android.net.wifi.p2p.WifiP2pConfig
import android.net.wifi.p2p.WifiP2pManager
import android.os.SystemClock
import androidx.core.content.ContextCompat
import kotlinx.coroutines.delay
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.withTimeoutOrNull
import java.net.InetAddress
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

class AndroidWifiDirectManager(context: Context) {
    private val app = context.applicationContext
    private val connectivity = app.getSystemService(ConnectivityManager::class.java)
    private val wifi = app.getSystemService(WifiManager::class.java)
    private val p2p = app.getSystemService(WifiP2pManager::class.java)
    private val channel = p2p.initialize(app, app.mainLooper, null)
    private var networkCallback: ConnectivityManager.NetworkCallback? = null
    private var requestedNetwork: Network? = null
    private var groupActive = false

    suspend fun tryJoin(localToken: String): NetworkLink? {
        val target = scanTarget(localToken) ?: return null
        val profile = PairAuthentication.discoveryProfile("000000000000")
        val specifier = WifiNetworkSpecifier.Builder()
            .setSsid(target.ssid)
            .setWpa2Passphrase(profile.password)
            .build()
        val request = NetworkRequest.Builder()
            .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
            .removeCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
            .setNetworkSpecifier(specifier)
            .build()
        return suspendCancellableCoroutine { continuation ->
            val callback = object : ConnectivityManager.NetworkCallback() {
                override fun onAvailable(network: Network) {
                    requestedNetwork = network
                    complete(network)
                }

                override fun onLinkPropertiesChanged(network: Network, linkProperties: android.net.LinkProperties) {
                    complete(network)
                }

                private fun complete(network: Network) {
                    if (!continuation.isActive) return
                    val gateway = connectivity.getLinkProperties(network)?.routes?.firstOrNull { it.isDefaultRoute }?.gateway
                    if (gateway != null) continuation.resume(NetworkLink(network, gateway, target.token))
                }

                override fun onUnavailable() { if (continuation.isActive) continuation.resume(null) }
                override fun onLost(network: Network) { if (requestedNetwork == network) requestedNetwork = null }
            }
            networkCallback = callback
            connectivity.requestNetwork(request, callback, 30_000)
            continuation.invokeOnCancellation { runCatching { connectivity.unregisterNetworkCallback(callback) }; if (networkCallback === callback) networkCallback = null }
        }
    }

    suspend fun createGroup(profile: WifiProfile) {
        val config = WifiP2pConfig.Builder()
            .setNetworkName(profile.ssid)
            .setPassphrase(profile.password)
            .enablePersistentMode(false)
            .build()
        suspendCancellableCoroutine { continuation ->
            p2p.createGroup(channel, config, object : WifiP2pManager.ActionListener {
                override fun onSuccess() {
                    if (continuation.isActive) {
                        groupActive = true
                        continuation.resume(Unit)
                    } else {
                        removeGroupNow()
                    }
                }
                override fun onFailure(reason: Int) { if (continuation.isActive) continuation.resumeWithException(DirectException("无法创建 Android Wi-Fi Direct 网络：$reason")) }
            })
            continuation.invokeOnCancellation { removeGroupNow() }
        }
        delay(500)
    }

    fun socket(network: Network?, address: InetAddress, port: Int) = (network?.socketFactory?.createSocket(address, port) ?: java.net.Socket(address, port)).also(DirectProtocol::configure)

    suspend fun release() {
        networkCallback?.let { runCatching { connectivity.unregisterNetworkCallback(it) } }
        networkCallback = null
        requestedNetwork = null
        if (groupActive) {
            runCatching {
                withTimeout(5000) {
                    suspendCancellableCoroutine { continuation ->
                        p2p.removeGroup(channel, object : WifiP2pManager.ActionListener {
                            override fun onSuccess() { if (continuation.isActive) continuation.resume(Unit) }
                            override fun onFailure(reason: Int) { if (continuation.isActive) continuation.resume(Unit) }
                        })
                    }
                }
            }
        }
        groupActive = false
    }

    suspend fun close() {
        release()
        channel.close()
    }

    private suspend fun scanTarget(localToken: String): ScanTarget? {
        try {
            withTimeoutOrNull(8000) {
                suspendCancellableCoroutine { continuation ->
                    lateinit var receiver: BroadcastReceiver
                    var registered = true
                    fun finish() {
                        if (!registered) return
                        registered = false
                        runCatching { app.unregisterReceiver(receiver) }
                        if (continuation.isActive) continuation.resume(Unit)
                    }
                    receiver = object : BroadcastReceiver() {
                        override fun onReceive(context: Context, intent: Intent) { finish() }
                    }
                    ContextCompat.registerReceiver(app, receiver, IntentFilter(WifiManager.SCAN_RESULTS_AVAILABLE_ACTION), ContextCompat.RECEIVER_NOT_EXPORTED)
                    continuation.invokeOnCancellation {
                        if (registered) {
                            registered = false
                            runCatching { app.unregisterReceiver(receiver) }
                        }
                    }
                    if (!wifi.startScan()) finish()
                }
            }
            val now = SystemClock.elapsedRealtimeNanos() / 1000
            return wifi.scanResults.asSequence()
                .filter { now - it.timestamp in 0..15_000_000 }
                .mapNotNull { result ->
                    val ssid = result.SSID
                    val token = ssid.takeIf { it.startsWith("DIRECT-FT-") }?.removePrefix("DIRECT-FT-")?.lowercase()
                    token?.takeIf { it.length == 12 && it.all(Char::isLetterOrDigit) && it != localToken }?.let { ScanTarget(ssid, it, result.level) }
                }
                .maxByOrNull { it.level }
        } catch (exception: SecurityException) {
            throw DirectException("安卓扫描 Wi-Fi 需要附近设备、精确位置权限，并且必须开启系统定位。", exception)
        }
    }

    private fun removeGroupNow() {
        p2p.removeGroup(channel, object : WifiP2pManager.ActionListener {
            override fun onSuccess() { groupActive = false }
            override fun onFailure(reason: Int) { }
        })
    }

    private data class ScanTarget(val ssid: String, val token: String, val level: Int)
}
