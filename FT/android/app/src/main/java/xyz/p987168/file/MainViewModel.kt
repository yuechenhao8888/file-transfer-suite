package xyz.p987168.file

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
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import xyz.p987168.file.core.*

class MainViewModel(application: Application) : AndroidViewModel(application) {
    private val store = SettingsStore(application)
    private val identity = IdentityKeyStore()
    private val connectivity = application.getSystemService(ConnectivityManager::class.java)
    var settings by mutableStateOf(store.load()); private set
    var status by mutableStateOf("正在启动…"); private set
    var connectionSummary by mutableStateOf("未连接"); private set
    var authorizationDetails by mutableStateOf(""); private set
    var messageText by mutableStateOf("")
    var receivedText by mutableStateOf(false); private set
    var speedText by mutableStateOf("0 B/s"); private set
    var progress by mutableDoubleStateOf(0.0); private set
    var busy by mutableStateOf(false); private set
    var connected by mutableStateOf(false); private set
    var trafficConfirmation by mutableStateOf<TrafficConfirmation?>(null); private set
    val items = mutableStateListOf<TransferListItem>()
    val authorized get() = settings.isAuthorized && identity.available(settings.identityKeyAlias)
    val ready get() = authorized && settings.inboxTreeUri != null
    val inboxDisplayName: String get() = settings.inboxTreeUri?.let { uri -> DocumentFile.fromTreeUri(getApplication(), Uri.parse(uri))?.name } ?: "尚未选择"
    val canSendFiles get() = connected && !busy && trafficConfirmation == null && items.isNotEmpty() && items.all { it.uri != null }
    val canUseMessage get() = connected && !busy && trafficConfirmation == null && (receivedText || messageText.isNotBlank())
    val canEditSelection get() = !busy && trafficConfirmation == null

    private var api: ServerApi? = null
    private var localServerName: String? = null
    private var operation: Job? = null
    private var pendingSend: PendingSend? = null
    @Volatile private var transferActive = false
    @Volatile private var meteredTransferAllowed = false
    @Volatile private var transferNetwork: Network? = null
    private val networkCallback = object : ConnectivityManager.NetworkCallback() {
        override fun onLost(network: Network) {
            viewModelScope.launch {
                if (!connected) return@launch
                if (transferActive && network == transferNetwork) disconnect("传输网络已断开")
                else if (connectivity.activeNetwork == null) disconnect("网络已断开")
            }
        }

        override fun onCapabilitiesChanged(network: Network, capabilities: NetworkCapabilities) {
            if (connected && transferActive && network == transferNetwork && !meteredTransferAllowed && !capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED))
                viewModelScope.launch {
                    if (connected && transferActive && network == transferNetwork && !meteredTransferAllowed)
                        disconnect("网络已切换为计费网络，传输已终止")
                }
        }
    }

    init {
        connectivity.registerDefaultNetworkCallback(networkCallback)
        refreshAuthorization()
        status = when { !authorized -> "请先完成设备授权"; settings.inboxTreeUri == null -> "请选择接收文件夹"; else -> "点击连接后开始使用" }
    }

    fun saveSettings(serverUrl: String, pin: String, deviceName: String) {
        runAction {
            val updated = settings.copy(serverUrl = serverUrl, serverSpkiSha256 = pin, deviceName = deviceName)
            store.save(updated); settings = updated; refreshAuthorization()
            closeApi(); status = if (ready) "设置已保存，请重新连接" else "设置已保存"
        }
    }

    fun setInbox(uri: Uri) {
        getApplication<Application>().contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
        settings = settings.copy(inboxTreeUri = uri.toString()); store.save(settings); status = if (authorized) "接收文件夹已保存，请点击连接" else "接收文件夹已保存"
    }

    fun addSources(uris: List<Uri>) {
        if (!canEditSelection) return
        if (items.any { it.uri == null } || items.all { it.status in setOf("已上传", "已接收") }) items.clear()
        uris.forEach { uri ->
            runCatching { getApplication<Application>().contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION) }
            val doc = if (android.provider.DocumentsContract.isTreeUri(uri)) DocumentFile.fromTreeUri(getApplication(), uri) else DocumentFile.fromSingleUri(getApplication(), uri)
            if (doc != null && items.none { it.uri == uri }) items += TransferListItem(doc.name ?: "未命名", doc.name ?: uri.toString(), if (doc.isFile) doc.length() else null, "待上传", uri, doc.isDirectory)
        }
    }

    fun clearItems() { if (canEditSelection) items.clear() }

    fun requestAuthorization() = runAction {
        var current = settings.copy(deviceName = settings.deviceName.trim())
        val ensured = identity.ensure(current); current = ensured.first; settings = current; store.save(current)
        val nonce = CryptoCodec.random(32)
        val proof = identity.sign(current.identityKeyAlias!!, CryptoCodec.enrollmentMessage(current.deviceName, ensured.second, nonce))
        val enrollmentApi = ServerApi(current, identity)
        try {
            val created = withContext(Dispatchers.IO) { enrollmentApi.createEnrollment(EnrollmentCreateRequest(current.deviceName, CryptoCodec.base64Url(ensured.second), CryptoCodec.base64Url(nonce), CryptoCodec.base64Url(proof))) }
            authorizationDetails = "核对码：${created.comparisonCode}\n申请编号：${created.enrollmentId}\n设备 ID：${CryptoCodec.deviceId(ensured.second)}"
            status = "等待授权台批准…"
            val expires = parseServerInstant(created.expiresAt)
            while (java.time.Instant.now().isBefore(expires)) {
                delay(2000)
                val result = withContext(Dispatchers.IO) { enrollmentApi.getEnrollment(created.enrollmentId, created.pollingCredential) }
                if (result.status == "approved") {
                    val certificate = CryptoCodec.fromBase64Url(result.certificate!!); val root = CryptoCodec.fromBase64Url(result.rootPublicKey!!)
                    val parsed = CryptoCodec.parseCertificate(certificate)
                    if (parsed.deviceId != CryptoCodec.deviceId(ensured.second) || !parsed.publicKey.contentEquals(ensured.second) || !CryptoCodec.verify(root, certificate, CryptoCodec.fromBase64Url(result.rootSignature!!))) throw ClientException("授权证书验证失败。")
                    current = current.copy(deviceId = parsed.deviceId, certificate = result.certificate, rootSignature = result.rootSignature, rootPublicKey = result.rootPublicKey)
                    settings = current; store.save(current); refreshAuthorization()
                    status = if (current.inboxTreeUri == null) "设备授权完成，请选择接收文件夹" else "设备授权完成，请点击连接"
                    return@runAction
                }
                if (result.status == "expired") throw ClientException("授权申请已过期，请重新申请。")
            }
            throw ClientException("授权申请已过期，请重新申请。")
        } finally {
            withContext(Dispatchers.IO) { enrollmentApi.close() }
        }
    }

    fun requestSendFiles() {
        val uris = items.mapNotNull { it.uri }
        if (!connected || busy || uris.isEmpty()) return
        if (connectivity.isActiveNetworkMetered) {
            runAction {
                val plan = withContext(Dispatchers.IO) { SourcePlanner.build(getApplication(), uris) }
                pendingSend = PendingSend(plan)
                trafficConfirmation = TrafficConfirmation("发送", plan.totalBytes)
                status = "等待确认流量消耗"
            }
        } else sendFiles(uris = uris)
    }

    private fun sendFiles(uris: List<Uri> = emptyList(), plan: SendPlan? = null, meteredAllowed: Boolean = false) {
        setItemStatus("正在上传", true)
        runTransfer(meteredAllowed, onFailure = { setItemStatus("待上传", true) }) { engine, report ->
            val prepared = plan ?: withContext(Dispatchers.IO) { SourcePlanner.build(getApplication(), uris) }
            withContext(Dispatchers.IO) { engine.send(prepared, report) }
            setItemStatus("已上传", true); status = "传输完成"
        }
    }

    fun useMessage(onCopied: (String) -> Unit) {
        if (receivedText) {
            onCopied(messageText); messageText = ""; receivedText = false; status = "已复制"
        } else {
            val text = messageText
            val plan = SourcePlanner.message(text)
            if (connectivity.isActiveNetworkMetered) {
                pendingSend = PendingSend(plan, text)
                trafficConfirmation = TrafficConfirmation("发送", plan.totalBytes)
                status = "等待确认流量消耗"
            } else sendMessage(plan, text)
        }
    }

    private fun sendMessage(plan: SendPlan, text: String, meteredAllowed: Boolean = false) {
        runTransfer(meteredAllowed) { engine, report -> withContext(Dispatchers.IO) { engine.send(plan, report) }; if (messageText == text) messageText = ""; status = "文字已发送" }
    }

    fun confirmTraffic() {
        val confirmation = trafficConfirmation ?: return
        val outgoing = pendingSend
        trafficConfirmation = null; pendingSend = null
        if (outgoing != null) {
            if (outgoing.message != null) sendMessage(outgoing.plan, outgoing.message, true)
            else sendFiles(plan = outgoing.plan, meteredAllowed = true)
        } else confirmation.transferId?.let { receiveTransfer(it, true) }
    }

    fun rejectTraffic() {
        val transferId = trafficConfirmation?.transferId
        trafficConfirmation = null; pendingSend = null
        if (transferId == null) { status = "已取消发送"; return }
        viewModelScope.launch {
            withContext(Dispatchers.IO) { runCatching { api?.deleteTransfer(transferId) } }
            status = "已拒绝接收"
        }
    }

    fun cancel() { operation?.cancel(); status = "正在取消传输…" }

    fun toggleConnection() {
        if (connected) disconnect("已断开")
        else if (ready && !busy) runAction { connectCore() }
    }

    fun disconnectForBackground() { disconnect("已进入后台并断开") }

    private suspend fun connectCore() {
        closeApi(); status = "正在连接服务器…"
        val next = ServerApi(settings, identity)
        try {
            next.onEvent = { event -> viewModelScope.launch { handleEvent(event) } }
            next.onConnectionLost = { viewModelScope.launch { connectionLost() } }
            val session = withContext(Dispatchers.IO) { next.connect().also { next.setRole("receive") } }
            api = next; localServerName = session.deviceName; connected = true; status = "连接成功"; refreshPeer()
        } catch (e: Exception) {
            withContext(Dispatchers.IO) { next.close() }
            connected = false; connectionSummary = "未连接"; status = message(e)
        }
    }

    private fun disconnect(reason: String) {
        val active = operation
        val pendingTransfer = trafficConfirmation?.transferId
        api?.abortActiveCalls()
        connected = false; connectionSummary = "未连接"; trafficConfirmation = null; pendingSend = null; status = reason
        viewModelScope.launch {
            if (active?.isActive == true) active.cancelAndJoin()
            if (pendingTransfer != null) withContext(Dispatchers.IO) { runCatching { api?.deleteTransfer(pendingTransfer) } }
            closeApi(); status = reason
        }
    }

    private suspend fun connectionLost() { if (!connected) return; operation?.cancel(); closeApi(); status = "连接已断开" }

    private suspend fun refreshPeer() {
        val current = api ?: return
        runCatching { withContext(Dispatchers.IO) { current.getPeer() } }.onSuccess { peer -> connectionSummary = if (peer == null) "已连接设备：${localServerName}" else "已连接设备：${localServerName}、${peer.deviceName}" }
    }

    private suspend fun handleEvent(event: ServerEventMessage) {
        if (event.type in setOf("seat.peer_joined", "seat.peer_left", "seat.role_conflict")) refreshPeer()
        if (event.type == "transfer.created") {
            val id = event.data.get("transferId")?.asString ?: return
            val transfer = withContext(Dispatchers.IO) { runCatching { api?.getTransfer(id) }.getOrNull() } ?: return
            if (transfer.receiverDeviceId != settings.deviceId) return
            if (busy || trafficConfirmation != null) {
                withContext(Dispatchers.IO) { runCatching { api?.deleteTransfer(id) } }
                return
            }
            if (connectivity.isActiveNetworkMetered) {
                trafficConfirmation = TrafficConfirmation("接收", transfer.totalBytes, id)
                status = "等待确认流量消耗"
            } else receiveTransfer(id)
        }
        if (event.type == "transfer.expired") status = "传输已超时"
        if (event.type == "transfer.replaced") status = "传输失败"
    }

    private fun receiveTransfer(id: String, meteredAllowed: Boolean = false) {
        runTransfer(meteredAllowed) { engine, report ->
            val result = withContext(Dispatchers.IO) { engine.receive(id, report) }
            if (result.message != null) { messageText = result.message; receivedText = true; status = "已接收文字" }
            else { setItemStatus("已接收"); status = "接收完成" }
        }
    }

    private fun runTransfer(meteredAllowed: Boolean = false, onFailure: () -> Unit = {}, block: suspend (TransferEngine, (TransferProgress) -> Unit) -> Unit) {
        if (!connected || busy) return
        busy = true; transferNetwork = connectivity.activeNetwork; transferActive = true; meteredTransferAllowed = meteredAllowed; progress = 0.0; speedText = "0 B/s"
        operation = viewModelScope.launch {
            val tracker = RateTracker()
            try {
                val current = api ?: throw ClientException("尚未连接服务器。")
                block(TransferEngine(getApplication(), current, settings, identity)) { value ->
                    viewModelScope.launch { status = value.stage; progress = if (value.totalBytes == 0L) 0.0 else value.completedBytes * 100.0 / value.totalBytes; speedText = tracker.update(value.completedBytes); value.items?.let { items.clear(); items.addAll(it) }; if (value.stage == "正在下载并验证") setItemStatus("正在接收") }
                }
            } catch (_: kotlinx.coroutines.CancellationException) { status = "传输已取消"; onFailure() }
            catch (e: Exception) { status = message(e); onFailure() }
            finally { transferActive = false; transferNetwork = null; meteredTransferAllowed = false; busy = false; speedText = "0 B/s"; withContext(Dispatchers.IO) { runCatching { api?.setRole("receive") } }; refreshPeer() }
        }
    }

    private fun runAction(block: suspend () -> Unit) { if (busy) return; busy = true; operation = viewModelScope.launch { try { block() } catch (e: Exception) { status = message(e) } finally { busy = false } } }
    private fun setItemStatus(value: String, outgoingOnly: Boolean = false) { items.indices.forEach { i -> if (!outgoingOnly || items[i].uri != null) items[i] = items[i].copy(status = value) } }
    private fun refreshAuthorization() { authorizationDetails = if (!settings.isAuthorized) "尚未申请设备授权。" else "授权状态：${if (authorized) "已授权" else "授权失效"}\n设备名称：${settings.deviceName}\n设备 ID：${settings.deviceId}\n服务器：${settings.serverUrl}\n私钥：Android Keystore（不可导出）" }
    private suspend fun closeApi() { val old = api; api = null; connected = false; localServerName = null; withContext(Dispatchers.IO) { old?.close() }; connectionSummary = "未连接" }
    private fun message(e: Exception) = (e as? ClientException)?.message ?: "操作失败"

    override fun onCleared() { connectivity.unregisterNetworkCallback(networkCallback); operation?.cancel(); api?.close(); super.onCleared() }
}

data class TrafficConfirmation(val direction: String, val bytes: Long, val transferId: String? = null)
private data class PendingSend(val plan: SendPlan, val message: String? = null)

private class RateTracker {
    private var time = System.nanoTime(); private var bytes = 0L; private var rate = 0.0
    fun update(value: Long): String { val now = System.nanoTime(); val seconds = (now - time) / 1_000_000_000.0; if (seconds >= .2) { val current = (value - bytes).coerceAtLeast(0) / seconds; rate = if (rate == 0.0) current else rate * .65 + current * .35; time = now; bytes = value }; return when { rate >= 1024*1024 -> "%.1f MB/s".format(rate/1024/1024); rate >= 1024 -> "%.1f KB/s".format(rate/1024); else -> "%.0f B/s".format(rate) } }
}
