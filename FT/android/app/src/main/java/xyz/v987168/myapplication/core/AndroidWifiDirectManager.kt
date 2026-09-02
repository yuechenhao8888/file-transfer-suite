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
import android.net.wifi.p2p.WifiP2pGroup
import android.net.wifi.p2p.WifiP2pManager
import android.os.SystemClock
import androidx.core.content.ContextCompat
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.delay
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withTimeoutOrNull
import java.net.InetAddress
import kotlin.coroutines.resume

class AndroidWifiDirectManager(context: Context) {
    private val app = context.applicationContext
    private val connectivity = app.getSystemService(ConnectivityManager::class.java)
    private val wifi = app.getSystemService(WifiManager::class.java)
    private val p2p = app.getSystemService(WifiP2pManager::class.java)
    private val channelLock = Any()
    @Volatile private var channelGeneration = 0
    @Volatile private var channelLost = false
    private var channel = openChannel()
    private var networkCallback: ConnectivityManager.NetworkCallback? = null
    private var requestedNetwork: Network? = null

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
        ensureP2pEnabled()
        val operatingBands = buildList {
            if (wifi.is5GHzBandSupported) add(WifiP2pConfig.GROUP_OWNER_BAND_5GHZ)
            add(WifiP2pConfig.GROUP_OWNER_BAND_2GHZ)
        }
        var lastReason = WifiP2pManager.ERROR
        for (attempt in operatingBands.indices) {
            if (attempt > 0) {
                resetChannel()
                clearGroup()
                delay(750)
            }
            val config = WifiP2pConfig.Builder()
                .setNetworkName(profile.ssid)
                .setPassphrase(profile.password)
                .setGroupOperatingBand(operatingBands[attempt])
                .enablePersistentMode(false)
                .build()
            val result = requestGroupCreation(config)
            if (result == ACTION_SUCCEEDED) {
                if (waitForGroup(profile.ssid, 10_000)) return
                lastReason = WifiP2pManager.ERROR
            } else {
                lastReason = result
                if (result == WifiP2pManager.P2P_UNSUPPORTED) throw DirectException("本机不支持 Android Wi-Fi Direct。")
            }
        }
        throw DirectException("无法创建 Android Wi-Fi Direct 网络：${failureName(lastReason)}（$lastReason）")
    }

    fun socket(network: Network?, address: InetAddress, port: Int) = (network?.socketFactory?.createSocket(address, port) ?: java.net.Socket(address, port)).also(DirectProtocol::configure)

    suspend fun release() {
        networkCallback?.let { runCatching { connectivity.unregisterNetworkCallback(it) } }
        networkCallback = null
        requestedNetwork = null
        clearGroup()
    }

    suspend fun close() {
        release()
        synchronized(channelLock) {
            channelGeneration++
            channelLost = false
            channel.close()
        }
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

    private fun openChannel(): WifiP2pManager.Channel {
        val generation = ++channelGeneration
        return p2p.initialize(app, app.mainLooper) {
            if (channelGeneration == generation) channelLost = true
        }
    }

    private fun activeChannel(): WifiP2pManager.Channel = synchronized(channelLock) {
        if (channelLost) {
            replaceChannel()
        }
        channel
    }

    private fun resetChannel() = synchronized(channelLock) { replaceChannel() }

    private fun replaceChannel() {
        channelGeneration++
        runCatching { channel.close() }
        channelLost = false
        channel = openChannel()
    }

    private suspend fun ensureP2pEnabled() {
        val state = withTimeoutOrNull(1500) {
            suspendCancellableCoroutine { continuation ->
                p2p.requestP2pState(activeChannel()) { value -> if (continuation.isActive) continuation.resume(value) }
            }
        }
        if (state == WifiP2pManager.WIFI_P2P_STATE_DISABLED) throw DirectException("Wi-Fi Direct 当前不可用，请先开启 Wi-Fi。")
    }

    private suspend fun requestGroupCreation(config: WifiP2pConfig): Int = try {
        withTimeoutOrNull(10_000) {
            suspendCancellableCoroutine { continuation ->
                p2p.createGroup(activeChannel(), config, object : WifiP2pManager.ActionListener {
                    override fun onSuccess() { if (continuation.isActive) continuation.resume(ACTION_SUCCEEDED) else removeGroupNow() }
                    override fun onFailure(reason: Int) { if (continuation.isActive) continuation.resume(reason) }
                })
                continuation.invokeOnCancellation { removeGroupNow() }
            }
        } ?: WifiP2pManager.ERROR
    } catch (exception: CancellationException) {
        throw exception
    } catch (exception: SecurityException) {
        throw exception
    } catch (_: Exception) {
        WifiP2pManager.ERROR
    }

    private suspend fun clearGroup() {
        repeat(3) {
            if (!requestGroupRemoval()) return
            if (waitForGroup(null, 2500)) return
            delay(500)
        }
    }

    private suspend fun requestGroupRemoval(): Boolean = try {
        withTimeoutOrNull(3000) {
            suspendCancellableCoroutine { continuation ->
                p2p.removeGroup(activeChannel(), object : WifiP2pManager.ActionListener {
                    override fun onSuccess() { if (continuation.isActive) continuation.resume(Unit) }
                    override fun onFailure(reason: Int) { if (continuation.isActive) continuation.resume(Unit) }
                })
            }
        } != null
    } catch (exception: CancellationException) {
        throw exception
    } catch (_: Exception) {
        false
    }

    private suspend fun waitForGroup(networkName: String?, timeoutMillis: Long): Boolean {
        val deadline = SystemClock.elapsedRealtime() + timeoutMillis
        while (SystemClock.elapsedRealtime() < deadline) {
            val state = groupState()
            if (state != null && (if (networkName == null) state.group == null else state.group?.networkName == networkName)) return true
            delay(250)
        }
        return false
    }

    private suspend fun groupState(): GroupState? = try {
        withTimeoutOrNull(1500) {
            suspendCancellableCoroutine { continuation ->
                p2p.requestGroupInfo(activeChannel()) { group -> if (continuation.isActive) continuation.resume(GroupState(group)) }
            }
        }
    } catch (exception: CancellationException) {
        throw exception
    } catch (_: Exception) {
        null
    }

    private fun removeGroupNow() {
        runCatching {
            p2p.removeGroup(activeChannel(), object : WifiP2pManager.ActionListener {
                override fun onSuccess() { }
                override fun onFailure(reason: Int) { }
            })
        }
    }

    private fun failureName(reason: Int) = when (reason) {
        WifiP2pManager.BUSY -> "系统忙碌"
        WifiP2pManager.P2P_UNSUPPORTED -> "设备不支持"
        else -> "系统错误"
    }

    private data class GroupState(val group: WifiP2pGroup?)
    private data class ScanTarget(val ssid: String, val token: String, val level: Int)

    private companion object {
        const val ACTION_SUCCEEDED = -1
    }
}
