package xyz.v987168.myapplication

import android.app.Application
import android.content.Intent
import android.net.Uri
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableDoubleStateOf
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.documentfile.provider.DocumentFile
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import xyz.v987168.myapplication.core.DirectCoordinator
import xyz.v987168.myapplication.core.DirectEntry
import xyz.v987168.myapplication.core.DirectException
import xyz.v987168.myapplication.core.KnownDevice
import xyz.v987168.myapplication.core.PairPrompt
import xyz.v987168.myapplication.core.SettingsStore
import xyz.v987168.myapplication.core.SourcePlanner
import xyz.v987168.myapplication.core.TransferListItem
import xyz.v987168.myapplication.core.TransferProgress

class MainViewModel(application: Application) : AndroidViewModel(application) {
    private val store = SettingsStore(application)
    var settings by mutableStateOf(store.load()); private set
    private val coordinator = DirectCoordinator(application, { settings }) { rememberDevice(it) }
    var status by mutableStateOf("点击连接后开始寻找附近设备"); private set
    var networkStatus by mutableStateOf("未启动"); private set
    var connectionSummary by mutableStateOf("尚未连接设备"); private set
    var messageText by mutableStateOf("")
    var receivedText by mutableStateOf(false); private set
    var speedText by mutableStateOf("0 B/s"); private set
    var progress by mutableDoubleStateOf(0.0); private set
    var busy by mutableStateOf(false); private set
    var connected by mutableStateOf(false); private set
    var paired by mutableStateOf(false); private set
    var pairPrompt by mutableStateOf<PairPrompt?>(null); private set
    val items = mutableStateListOf<TransferListItem>()
    val knownDevices get() = settings.knownDevices
    val inboxDisplayName get() = settings.inboxTreeUri?.let { DocumentFile.fromTreeUri(getApplication(), Uri.parse(it))?.name } ?: "尚未选择"
    val canSendFiles get() = paired && !busy && items.any { it.uri != null && it.status == "待发送" }
    val canUseMessage get() = paired && !busy && (receivedText || messageText.isNotBlank())
    val canEditSelection get() = !busy
    private var operation: Job? = null
    private val incomingRate = RateTracker()

    init {
        coordinator.onStatus = { value -> viewModelScope.launch { status = value } }
        coordinator.onNetworkStatus = { value -> viewModelScope.launch { networkStatus = value } }
        coordinator.onPair = { value ->
            viewModelScope.launch {
                paired = value != null
                connectionSummary = value?.let { "已连接：${it.peerName}" } ?: if (connected) "正在寻找附近设备" else "尚未连接设备"
            }
        }
        coordinator.onPairPrompt = { value -> viewModelScope.launch { pairPrompt = value } }
        coordinator.onIncoming = { entries -> viewModelScope.launch { showIncoming(entries) } }
        coordinator.onProgress = { value -> viewModelScope.launch { updateProgress(value) } }
        coordinator.onCompleted = {
            viewModelScope.launch {
                setItemStatus("已接收")
                busy = false
                status = "接收完成"
                progress = 100.0
            }
        }
        coordinator.onText = { value ->
            viewModelScope.launch {
                messageText = value
                receivedText = true
                status = "已接收文字"
                progress = 100.0
            }
        }
        coordinator.onIncomingActive = { value -> viewModelScope.launch { busy = value; if (!value) speedText = "0 B/s" } }
    }

    fun toggleConnection() {
        if (connected) {
            disconnect("已断开")
            return
        }
        if (settings.inboxTreeUri == null) {
            status = "请先在设置中选择接收文件夹"
            return
        }
        connected = true
        paired = false
        connectionSummary = "正在寻找附近设备"
        networkStatus = "正在启动"
        status = "正在启动 Wi-Fi Direct"
        operation = viewModelScope.launch {
            try {
                withContext(Dispatchers.IO) { coordinator.start() }
            } catch (exception: Exception) {
                connected = false
                connectionSummary = "尚未连接设备"
                networkStatus = "启动失败"
                status = message(exception)
            }
        }
    }

    fun disconnectForBackground() {
        if (connected) disconnect("已进入后台并断开")
    }

    fun confirmPair() {
        pairPrompt = null
        viewModelScope.launch {
            try {
                withContext(Dispatchers.IO) { coordinator.confirmPendingPair() }
            } catch (exception: Exception) {
                status = message(exception)
            }
        }
    }

    fun rejectPair() {
        pairPrompt = null
        disconnect("已取消配对")
    }

    fun setInbox(uri: Uri) {
        getApplication<Application>().contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
        settings = store.save(settings.copy(inboxTreeUri = uri.toString()))
        status = "接收文件夹已保存"
    }

    fun saveDeviceName(name: String) {
        val value = name.trim()
        if (value.isEmpty() || value == settings.deviceName) return
        if (connected) disconnect("设备名称已保存，请重新连接")
        runCatching { settings = store.save(settings.copy(deviceName = value)) }
            .onSuccess { status = "设备名称已保存" }
            .onFailure { status = message(it) }
    }

    fun removeKnownDevice(deviceId: String) {
        val current = coordinator.pair()?.peerDeviceId
        settings = store.save(settings.copy(knownDevices = settings.knownDevices.filterNot { it.deviceId == deviceId }))
        if (current == deviceId) disconnect("已删除可信设备并断开") else status = "已删除可信设备"
    }

    fun addSources(uris: List<Uri>) {
        if (!canEditSelection) return
        if (items.any { it.uri == null || it.status != "待发送" }) items.clear()
        uris.forEach { uri ->
            runCatching { getApplication<Application>().contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION) }
            val document = if (android.provider.DocumentsContract.isTreeUri(uri)) DocumentFile.fromTreeUri(getApplication(), uri) else DocumentFile.fromSingleUri(getApplication(), uri)
            if (document != null && items.none { it.uri == uri }) {
                items += TransferListItem(document.name ?: "未命名", document.name ?: uri.toString(), if (document.isFile) document.length() else null, "待发送", uri, document.isDirectory)
            }
        }
    }

    fun clearItems() {
        if (canEditSelection) items.clear()
    }

    fun editMessage(value: String) {
        if (receivedText) receivedText = false
        messageText = value
    }

    fun requestSendFiles() {
        val uris = items.filter { it.uri != null && it.status == "待发送" }.mapNotNull { it.uri }
        if (!canSendFiles || uris.isEmpty()) return
        busy = true
        setItemStatus("发送中", true)
        resetSpeed()
        operation = viewModelScope.launch {
            val tracker = RateTracker()
            try {
                val plan = withContext(Dispatchers.IO) { SourcePlanner.build(getApplication(), uris) }
                withContext(Dispatchers.IO) { coordinator.sendFiles(plan) { value -> viewModelScope.launch { updateProgress(value, tracker) } } }
                setItemStatus("已发送", true)
                status = "传输完成"
                progress = 100.0
            } catch (_: CancellationException) {
                setItemStatus("待发送", true)
                status = "传输已取消"
            } catch (exception: Exception) {
                setItemStatus("待发送", true)
                status = message(exception)
            } finally {
                busy = false
                speedText = "0 B/s"
            }
        }
    }

    fun useMessage(onCopied: (String) -> Unit) {
        if (receivedText) {
            onCopied(messageText)
            messageText = ""
            receivedText = false
            status = "已复制"
            return
        }
        val text = messageText
        if (!canUseMessage) return
        busy = true
        operation = viewModelScope.launch {
            try {
                withContext(Dispatchers.IO) { coordinator.sendText(text) }
                if (messageText == text) messageText = ""
                status = "文字已发送"
                progress = 100.0
            } catch (exception: Exception) {
                status = message(exception)
            } finally {
                busy = false
            }
        }
    }

    fun cancel() {
        coordinator.cancelTransfers()
        operation?.cancel()
        status = "正在取消传输…"
    }

    private fun disconnect(reason: String) {
        coordinator.cancelTransfers()
        operation?.cancel()
        connected = false
        paired = false
        busy = false
        pairPrompt = null
        connectionSummary = "尚未连接设备"
        networkStatus = "正在断开"
        viewModelScope.launch {
            withContext(Dispatchers.IO) { coordinator.stop(reason) }
            networkStatus = "已断开"
            status = reason
        }
    }

    private fun rememberDevice(device: KnownDevice) {
        viewModelScope.launch {
            settings = store.save(settings.copy(knownDevices = settings.knownDevices.filterNot { it.deviceId == device.deviceId } + device))
        }
    }

    private fun showIncoming(entries: List<DirectEntry>) {
        busy = true
        resetSpeed()
        items.clear()
        items += entries.filter { entry -> entry.path.count { it == '/' } == 0 }.map {
            TransferListItem(it.path.substringAfterLast('/'), it.path, if (it.type == "file") it.size else null, "接收中", isDirectory = it.type == "directory")
        }
    }

    private fun updateProgress(value: TransferProgress, tracker: RateTracker? = null) {
        status = value.stage
        progress = if (value.totalBytes == 0L) if (value.completedChunks == value.totalChunks) 100.0 else 0.0 else value.completedBytes * 100.0 / value.totalBytes
        speedText = tracker?.update(value.completedBytes) ?: incomingRate.update(value.completedBytes)
    }

    private fun resetSpeed() {
        progress = 0.0
        speedText = "0 B/s"
        incomingRate.reset()
    }

    private fun setItemStatus(value: String, outgoingOnly: Boolean = false) {
        items.indices.forEach { index -> if (!outgoingOnly || items[index].uri != null) items[index] = items[index].copy(status = value) }
    }

    private fun message(exception: Throwable) = (exception as? DirectException)?.message ?: exception.message ?: "操作失败"

    override fun onCleared() {
        runBlocking(Dispatchers.IO) { coordinator.destroy() }
        super.onCleared()
    }
}

private class RateTracker {
    private var time = System.nanoTime()
    private var bytes = 0L
    private var rate = 0.0

    fun reset() {
        time = System.nanoTime()
        bytes = 0
        rate = 0.0
    }

    fun update(value: Long): String {
        val now = System.nanoTime()
        val seconds = (now - time) / 1_000_000_000.0
        if (seconds >= .2) {
            val current = (value - bytes).coerceAtLeast(0) / seconds
            rate = if (rate == 0.0) current else rate * .65 + current * .35
            time = now
            bytes = value
        }
        return when {
            rate >= 1024 * 1024 * 1024 -> "%.2f GB/s".format(rate / 1024 / 1024 / 1024)
            rate >= 1024 * 1024 -> "%.1f MB/s".format(rate / 1024 / 1024)
            rate >= 1024 -> "%.1f KB/s".format(rate / 1024)
            else -> "%.0f B/s".format(rate)
        }
    }
}
