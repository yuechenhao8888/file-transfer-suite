package xyz.q987168.myapplication

import android.app.Application
import android.content.Intent
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.Uri
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableDoubleStateOf
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.documentfile.provider.DocumentFile
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import xyz.q987168.myapplication.core.LanCoordinator
import xyz.q987168.myapplication.core.LanException
import xyz.q987168.myapplication.core.LanSettings
import xyz.q987168.myapplication.core.SettingsStore
import xyz.q987168.myapplication.core.SourcePlanner
import xyz.q987168.myapplication.core.TransferListItem
import xyz.q987168.myapplication.core.TransferProgress
import xyz.q987168.myapplication.core.TrustedWifi
import xyz.q987168.myapplication.core.WifiNetworkService
import java.time.Instant

class MainViewModel(application: Application) : AndroidViewModel(application) {
    private val store = SettingsStore(application)
    private val wifi = WifiNetworkService(application)
    private val connectivity = application.getSystemService(ConnectivityManager::class.java)
    var settings by mutableStateOf(store.load()); private set
    private val coordinator = LanCoordinator(application) { settings }
    var currentWifi by mutableStateOf(wifi.current()); private set
    var status by mutableStateOf("点击连接后开始使用"); private set
    var connectionSummary by mutableStateOf("尚未连接设备"); private set
    var messageText by mutableStateOf("")
    var receivedText by mutableStateOf(false); private set
    var speedText by mutableStateOf("0 B/s"); private set
    var progress by mutableDoubleStateOf(0.0); private set
    var busy by mutableStateOf(false); private set
    var connected by mutableStateOf(false); private set
    var paired by mutableStateOf(false); private set
    val items = mutableStateListOf<TransferListItem>()
    val trustedNetworks get() = settings.trustedNetworks
    val trustedCurrent get() = currentWifi?.let { network -> trustedNetworks.any { it.key == network.key } } == true
    val wifiStatus get() = when { currentWifi == null -> "未连接 Wi-Fi"; trustedCurrent -> "已信任当前 Wi-Fi"; else -> "未信任当前 Wi-Fi" }
    val ready get() = currentWifi != null && trustedCurrent && settings.inboxTreeUri != null
    val inboxDisplayName get() = settings.inboxTreeUri?.let { DocumentFile.fromTreeUri(getApplication(), Uri.parse(it))?.name } ?: "尚未选择"
    val canSendFiles get() = paired && !busy && items.any { it.uri != null && it.status == "待发送" }
    val canUseMessage get() = paired && !busy && (receivedText || messageText.isNotBlank())
    val canEditSelection get() = !busy
    private var operation: Job? = null

    private val networkCallback = object : ConnectivityManager.NetworkCallback() {
        override fun onLost(network: Network) { viewModelScope.launch { refreshWifi(); if (connected) disconnect("网络已断开") } }
        override fun onCapabilitiesChanged(network: Network, capabilities: NetworkCapabilities) { viewModelScope.launch { val before = currentWifi?.key; refreshWifi(); if (connected && (currentWifi == null || currentWifi?.key != before)) disconnect("Wi-Fi 已切换") } }
    }

    init {
        coordinator.onStatus = { value -> viewModelScope.launch { status = value; if (value.contains("中断")) busy = false } }
        coordinator.onPair = { value -> viewModelScope.launch { paired = value != null; connectionSummary = value?.let { "已连接：${it.peerName}" } ?: if (connected) "正在发现设备" else "尚未连接设备"; if (value != null && !busy) status = "可以发送文件或文字" } }
        coordinator.onIncoming = { entries -> viewModelScope.launch { busy = true; resetSpeed(); items.clear(); items += entries.filter { it.path.count { value -> value == '/' } == 0 }.map { TransferListItem(it.path.substringAfterLast('/'), it.path, if (it.type == "file") it.size else null, "接收中", isDirectory = it.type == "directory") } } }
        coordinator.onProgress = { value -> viewModelScope.launch { updateProgress(value) } }
        coordinator.onCompleted = { viewModelScope.launch { setItemStatus("已接收"); busy = false; status = "接收完成"; progress = 100.0 } }
        coordinator.onText = { value -> viewModelScope.launch { messageText = value; receivedText = true; status = "已接收文字"; progress = 100.0 } }
        connectivity.registerDefaultNetworkCallback(networkCallback)
    }

    fun refreshWifi() { currentWifi = wifi.current() }

    fun trustCurrentWifi() {
        val network = currentWifi ?: run { status = "无法读取当前 Wi-Fi，请授予附近设备和位置权限"; return }
        if (trustedCurrent) return
        settings = store.save(settings.copy(trustedNetworks = settings.trustedNetworks + TrustedWifi(network.key, network.name, network.ssid, network.bssid, network.gateway, Instant.now().toString())))
        status = "当前 Wi-Fi 已加入可信列表"
    }

    fun removeTrustedWifi(key: String) {
        if (connected && currentWifi?.key == key) disconnect("当前 Wi-Fi 已取消信任")
        settings = store.save(settings.copy(trustedNetworks = settings.trustedNetworks.filterNot { it.key == key }))
        status = "已删除可信 Wi-Fi"
    }

    fun saveDeviceName(name: String) {
        runAction {
            if (connected) withContext(Dispatchers.IO) { coordinator.stop("设置已保存，请重新连接") }
            settings = store.save(settings.copy(deviceName = name))
            connected = false
            paired = false
            connectionSummary = "尚未连接设备"
            status = "设置已保存，请重新连接"
        }
    }

    fun setInbox(uri: Uri) {
        getApplication<Application>().contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
        settings = store.save(settings.copy(inboxTreeUri = uri.toString()))
        status = "接收文件夹已保存"
    }

    fun addSources(uris: List<Uri>) {
        if (!canEditSelection) return
        if (items.any { it.uri == null } || items.all { it.status in setOf("已发送", "已接收") }) items.clear()
        uris.forEach { uri ->
            runCatching { getApplication<Application>().contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION) }
            val document = if (android.provider.DocumentsContract.isTreeUri(uri)) DocumentFile.fromTreeUri(getApplication(), uri) else DocumentFile.fromSingleUri(getApplication(), uri)
            if (document != null && items.none { it.uri == uri }) items += TransferListItem(document.name ?: "未命名", document.name ?: uri.toString(), if (document.isFile) document.length() else null, "待发送", uri, document.isDirectory)
        }
    }

    fun clearItems() { if (canEditSelection) items.clear() }

    fun toggleConnection() {
        if (connected) { disconnect("已断开"); return }
        refreshWifi()
        if (currentWifi == null) { status = "无法读取当前 Wi-Fi，请检查权限"; return }
        if (!trustedCurrent) { status = "请先信任当前 Wi-Fi"; return }
        if (settings.inboxTreeUri == null) { status = "请先选择接收文件夹"; return }
        runAction {
            withContext(Dispatchers.IO) { coordinator.start() }
            connected = true
            paired = false
            connectionSummary = "正在发现设备"
            status = "正在通过局域网发现设备"
        }
    }

    fun disconnectForBackground() { if (connected) disconnect("已进入后台并断开") }

    fun requestSendFiles() {
        val uris = items.filter { it.uri != null && it.status == "待发送" }.mapNotNull { it.uri }
        if (!canSendFiles || uris.isEmpty()) return
        busy = true
        setItemStatus("发送中", outgoingOnly = true)
        resetSpeed()
        operation = viewModelScope.launch {
            val tracker = RateTracker()
            try {
                val plan = withContext(Dispatchers.IO) { SourcePlanner.build(getApplication(), uris) }
                withContext(Dispatchers.IO) { coordinator.sendFiles(plan) { value -> viewModelScope.launch { updateProgress(value, tracker) } } }
                setItemStatus("已发送", outgoingOnly = true)
                status = "传输完成"
                progress = 100.0
            } catch (_: kotlinx.coroutines.CancellationException) { setItemStatus("待发送", true); status = "传输已取消" }
            catch (exception: Exception) { setItemStatus("待发送", true); status = message(exception) }
            finally { busy = false; speedText = "0 B/s" }
        }
    }

    fun useMessage(onCopied: (String) -> Unit) {
        if (receivedText) { onCopied(messageText); messageText = ""; receivedText = false; status = "已复制"; return }
        val text = messageText
        if (!canUseMessage) return
        busy = true
        operation = viewModelScope.launch {
            try { withContext(Dispatchers.IO) { coordinator.sendText(text) }; if (messageText == text) messageText = ""; status = "文字已发送"; progress = 100.0 }
            catch (exception: Exception) { status = message(exception) }
            finally { busy = false }
        }
    }

    fun cancel() { coordinator.cancelTransfers(); operation?.cancel(); status = "正在取消传输…" }

    private fun disconnect(reason: String) {
        coordinator.cancelTransfers()
        operation?.cancel()
        connected = false
        paired = false
        connectionSummary = "尚未连接设备"
        viewModelScope.launch { withContext(Dispatchers.IO) { coordinator.stop(reason) }; status = reason; busy = false }
    }

    private fun updateProgress(value: TransferProgress, tracker: RateTracker? = null) { status = value.stage; progress = if (value.totalBytes == 0L) if (value.completedChunks == value.totalChunks) 100.0 else 0.0 else value.completedBytes * 100.0 / value.totalBytes; speedText = tracker?.update(value.completedBytes) ?: incomingRate.update(value.completedBytes); if (value.stage == "接收完成") setItemStatus("已接收") }
    private fun resetSpeed() { progress = 0.0; speedText = "0 B/s"; incomingRate.reset() }
    private fun setItemStatus(value: String, outgoingOnly: Boolean = false) { items.indices.forEach { index -> if (!outgoingOnly || items[index].uri != null) items[index] = items[index].copy(status = value) } }
    private fun runAction(block: suspend () -> Unit) { if (busy) return; busy = true; operation = viewModelScope.launch { try { block() } catch (exception: Exception) { status = message(exception) } finally { busy = false } } }
    private fun message(exception: Exception) = (exception as? LanException)?.message ?: exception.message ?: "操作失败"
    private val incomingRate = RateTracker()

    override fun onCleared() { connectivity.unregisterNetworkCallback(networkCallback); coordinator.stop("已关闭"); super.onCleared() }
}

private class RateTracker {
    private var time = System.nanoTime()
    private var bytes = 0L
    private var rate = 0.0
    fun reset() { time = System.nanoTime(); bytes = 0; rate = 0.0 }
    fun update(value: Long): String { val now = System.nanoTime(); val seconds = (now - time) / 1_000_000_000.0; if (seconds >= .2) { val current = (value - bytes).coerceAtLeast(0) / seconds; rate = if (rate == 0.0) current else rate * .65 + current * .35; time = now; bytes = value }; return when { rate >= 1024 * 1024 * 1024 -> "%.2f GB/s".format(rate / 1024 / 1024 / 1024); rate >= 1024 * 1024 -> "%.1f MB/s".format(rate / 1024 / 1024); rate >= 1024 -> "%.1f KB/s".format(rate / 1024); else -> "%.0f B/s".format(rate) } }
}
