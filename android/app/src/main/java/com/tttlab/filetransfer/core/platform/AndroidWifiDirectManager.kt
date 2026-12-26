package com.tttlab.filetransfer.core.platform

import android.annotation.SuppressLint
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.net.ConnectivityManager
import android.net.LinkProperties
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
import com.tttlab.filetransfer.core.Notice
import com.tttlab.filetransfer.core.NoticeCode
import com.tttlab.filetransfer.core.transport.TransportException
import com.tttlab.filetransfer.core.transport.direct.DirectPairAuthentication
import com.tttlab.filetransfer.core.transport.direct.DirectWifiProfile
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.delay
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withTimeoutOrNull
import java.net.InetAddress
import java.net.Socket
import kotlin.coroutines.resume

data class DirectNetworkLink(
    val network: Network?,
    val hostAddress: InetAddress,
    val peerToken: String
)

interface WifiDirectPlatform {
    fun ensureReady()
    suspend fun tryJoin(localToken: String): DirectNetworkLink?
    suspend fun createGroup(profile: DirectWifiProfile)
    fun createSocket(network: Network?): Socket
    suspend fun release()
    suspend fun close()
}

// Manages Android WifiP2pManager group ownership (5GHz fallback 2.4GHz) and WifiNetworkSpecifier join lifecycle.
class AndroidWifiDirectManager(context: Context) : WifiDirectPlatform {
    private val app = context.applicationContext
    private val connectivity = app.getSystemService(ConnectivityManager::class.java)
    private val wifi = app.getSystemService(WifiManager::class.java)
    private val p2p: WifiP2pManager? = runCatching { app.getSystemService(WifiP2pManager::class.java) }.getOrNull()
    private val channelLock = Any()
    @Volatile private var channelGeneration = 0
    @Volatile private var channelLost = false
    private var channel: WifiP2pManager.Channel? = null
    @Volatile private var networkCallback: ConnectivityManager.NetworkCallback? = null

    override fun ensureReady() {
        activeChannel()
    }

    override suspend fun tryJoin(localToken: String): DirectNetworkLink? {
        val target = scanTarget(localToken) ?: return null
        val profile = DirectPairAuthentication.discoveryProfile("000000000000")
        val specifier = WifiNetworkSpecifier.Builder()
            .setSsid(target.ssid)
            .setWpa2Passphrase(profile.password)
            .build()
        val request = NetworkRequest.Builder()
            .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
            .removeCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
            .setNetworkSpecifier(specifier)
            .build()
        return withTimeoutOrNull(30_000L) {
            suspendCancellableCoroutine<DirectNetworkLink?> { continuation ->
                val callback = object : ConnectivityManager.NetworkCallback() {
                    override fun onLinkPropertiesChanged(network: Network, linkProperties: LinkProperties) {
                        if (!continuation.isActive) return
                        val gateway = linkProperties.routes.firstOrNull { it.isDefaultRoute }?.gateway ?: return
                        continuation.resume(DirectNetworkLink(network, gateway, target.token))
                    }

                    override fun onUnavailable() {
                        if (continuation.isActive) continuation.resume(null)
                        unregister(this)
                    }

                    override fun onLost(network: Network) {
                        if (continuation.isActive) continuation.resume(null)
                        unregister(this)
                    }
                }
                networkCallback = callback
                connectivity.requestNetwork(request, callback, 30_000)
                continuation.invokeOnCancellation { unregister(callback) }
            }
        }
    }

    private fun unregister(callback: ConnectivityManager.NetworkCallback) {
        runCatching { connectivity.unregisterNetworkCallback(callback) }
        if (networkCallback === callback) networkCallback = null
    }

    @SuppressLint("MissingPermission")
    override suspend fun createGroup(profile: DirectWifiProfile) {
        ensureP2pEnabled()
        val operatingBands = buildList {
            if (wifi?.is5GHzBandSupported == true) add(WifiP2pConfig.GROUP_OWNER_BAND_5GHZ)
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
                if (result == WifiP2pManager.P2P_UNSUPPORTED) {
                    throw TransportException(Notice(NoticeCode.DIRECT_UNSUPPORTED))
                }
            }
        }
        throw TransportException(Notice(failureCode(lastReason)))
    }

    override fun createSocket(network: Network?): Socket = network?.socketFactory?.createSocket() ?: Socket()

    override suspend fun release() {
        networkCallback?.let(::unregister)
        if (channel != null && p2p != null) {
            clearGroup()
        }
    }

    override suspend fun close() {
        release()
        synchronized(channelLock) {
            channelGeneration++
            channelLost = false
            runCatching { channel?.close() }
            channel = null
        }
    }

    @SuppressLint("MissingPermission")
    @Suppress("DEPRECATION")
    private suspend fun scanTarget(localToken: String): ScanTarget? {
        try {
            withTimeoutOrNull(8_000) {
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
                        override fun onReceive(context: Context, intent: Intent) = finish()
                    }
                    ContextCompat.registerReceiver(
                        app,
                        receiver,
                        IntentFilter(WifiManager.SCAN_RESULTS_AVAILABLE_ACTION),
                        ContextCompat.RECEIVER_NOT_EXPORTED
                    )
                    continuation.invokeOnCancellation {
                        if (registered) {
                            registered = false
                            runCatching { app.unregisterReceiver(receiver) }
                        }
                    }
                    if (!wifi.startScan()) finish()
                }
            }
            val nowMicros = SystemClock.elapsedRealtimeNanos() / 1000
            return wifi.scanResults.asSequence()
                .filter { nowMicros - it.timestamp in 0..15_000_000 }
                .mapNotNull { result ->
                    val ssid = result.SSID
                    val token = ssid.takeIf { it.startsWith("DIRECT-FT-") }?.removePrefix("DIRECT-FT-")?.lowercase()
                    token?.takeIf { it.length == 12 && it.all(Char::isLetterOrDigit) && it != localToken }
                        ?.let { ScanTarget(ssid, it, result.level) }
                }
                .maxByOrNull { it.level }
        } catch (exception: SecurityException) {
            throw TransportException(Notice(NoticeCode.SCAN_PERMISSIONS), exception)
        }
    }

    private fun requireP2p(): WifiP2pManager =
        p2p ?: throw TransportException(Notice(NoticeCode.DIRECT_UNSUPPORTED))

    private fun openChannel(): WifiP2pManager.Channel {
        val manager = requireP2p()
        val generation = ++channelGeneration
        return try {
            manager.initialize(app, app.mainLooper) {
                if (channelGeneration == generation) channelLost = true
            } ?: throw TransportException(Notice(NoticeCode.DIRECT_INIT))
        } catch (exception: TransportException) {
            throw exception
        } catch (exception: Exception) {
            throw TransportException(Notice(NoticeCode.DIRECT_INIT), exception)
        }
    }

    private fun activeChannel(): WifiP2pManager.Channel = synchronized(channelLock) {
        if (channelLost || channel == null) {
            replaceChannel()
        }
        channel ?: throw TransportException(Notice(NoticeCode.DIRECT_INIT))
    }

    private fun resetChannel() = synchronized(channelLock) { replaceChannel() }

    private fun replaceChannel() {
        channelGeneration++
        runCatching { channel?.close() }
        channel = null
        channelLost = false
        channel = openChannel()
    }

    private suspend fun ensureP2pEnabled() {
        val manager = requireP2p()
        val state = withTimeoutOrNull(1_500) {
            suspendCancellableCoroutine { continuation ->
                manager.requestP2pState(activeChannel()) { value ->
                    if (continuation.isActive) continuation.resume(value)
                }
            }
        }
        if (state == WifiP2pManager.WIFI_P2P_STATE_DISABLED) {
            throw TransportException(Notice(NoticeCode.ENABLE_WIFI))
        }
    }

    @SuppressLint("MissingPermission")
    private suspend fun requestGroupCreation(config: WifiP2pConfig): Int = try {
        val manager = requireP2p()
        withTimeoutOrNull(10_000) {
            suspendCancellableCoroutine { continuation ->
                manager.createGroup(activeChannel(), config, object : WifiP2pManager.ActionListener {
                    override fun onSuccess() {
                        if (continuation.isActive) continuation.resume(ACTION_SUCCEEDED) else removeGroupNow()
                    }

                    override fun onFailure(reason: Int) {
                        if (continuation.isActive) continuation.resume(reason)
                    }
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
        if (channel == null || p2p == null) return
        repeat(3) {
            if (!requestGroupRemoval()) return
            if (waitForGroup(null, 2_500)) return
            delay(500)
        }
    }

    private suspend fun requestGroupRemoval(): Boolean = try {
        val manager = p2p ?: return false
        val ch = synchronized(channelLock) { channel } ?: return false
        withTimeoutOrNull(3_000) {
            suspendCancellableCoroutine { continuation ->
                manager.removeGroup(ch, object : WifiP2pManager.ActionListener {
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
            if (state != null && (if (networkName == null) state.group == null else state.group?.networkName == networkName)) {
                return true
            }
            delay(250)
        }
        return false
    }

    @SuppressLint("MissingPermission")
    private suspend fun groupState(): GroupState? = try {
        val manager = p2p ?: return null
        val ch = synchronized(channelLock) { channel } ?: return null
        withTimeoutOrNull(1_500) {
            suspendCancellableCoroutine { continuation ->
                manager.requestGroupInfo(ch) { group ->
                    if (continuation.isActive) continuation.resume(GroupState(group))
                }
            }
        }
    } catch (exception: CancellationException) {
        throw exception
    } catch (_: Exception) {
        null
    }

    private fun removeGroupNow() {
        val manager = p2p ?: return
        val ch = synchronized(channelLock) { channel } ?: return
        runCatching {
            manager.removeGroup(ch, object : WifiP2pManager.ActionListener {
                override fun onSuccess() {}
                override fun onFailure(reason: Int) {}
            })
        }
    }

    private fun failureCode(reason: Int): NoticeCode = when (reason) {
        WifiP2pManager.BUSY -> NoticeCode.DIRECT_BUSY
        WifiP2pManager.P2P_UNSUPPORTED -> NoticeCode.DIRECT_UNAVAILABLE
        else -> NoticeCode.DIRECT_CREATE_FAILED
    }

    private data class GroupState(val group: WifiP2pGroup?)
    private data class ScanTarget(val ssid: String, val token: String, val level: Int)

    private companion object {
        const val ACTION_SUCCEEDED = -1
    }
}
