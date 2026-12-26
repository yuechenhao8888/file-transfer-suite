package com.tttlab.filetransfer.ui

import android.app.Application
import android.content.res.Resources
import android.net.Uri
import android.provider.DocumentsContract
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.documentfile.provider.DocumentFile
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.tttlab.filetransfer.core.Notice
import com.tttlab.filetransfer.core.NoticeCode
import com.tttlab.filetransfer.core.asNotice
import com.tttlab.filetransfer.core.identity.AndroidKeystoreIdentityProvider
import com.tttlab.filetransfer.core.identity.CryptoCodec
import com.tttlab.filetransfer.core.platform.AndroidWifiNetworkProvider
import com.tttlab.filetransfer.core.platform.WifiSnapshot
import com.tttlab.filetransfer.core.storage.AppSettings
import com.tttlab.filetransfer.core.storage.SafInboxExporter
import com.tttlab.filetransfer.core.storage.SettingsValidator
import com.tttlab.filetransfer.core.storage.SharedPreferencesSettingsStore
import com.tttlab.filetransfer.core.storage.SourcePlanner
import com.tttlab.filetransfer.core.storage.StagingSink
import com.tttlab.filetransfer.core.storage.TrustedWifi
import com.tttlab.filetransfer.core.transport.ConnectionState
import com.tttlab.filetransfer.core.transport.PairConfirmationRequest
import com.tttlab.filetransfer.core.transport.PeerInfo
import com.tttlab.filetransfer.core.transport.ReceivedTextEvent
import com.tttlab.filetransfer.core.transport.TransferDirection
import com.tttlab.filetransfer.core.transport.TransferItemStatus
import com.tttlab.filetransfer.core.transport.TransferMode
import com.tttlab.filetransfer.core.transport.TransferProgress
import com.tttlab.filetransfer.core.transport.TransferTransport
import com.tttlab.filetransfer.core.transport.TransportEvent
import com.tttlab.filetransfer.core.transport.direct.WifiDirectTransport
import com.tttlab.filetransfer.core.transport.lan.AndroidLanMulticastBinder
import com.tttlab.filetransfer.core.transport.lan.TrustedLanTransport
import com.tttlab.filetransfer.core.transport.server.EnrollmentDisplay
import com.tttlab.filetransfer.core.transport.server.ServerEnrollmentClient
import com.tttlab.filetransfer.core.transport.server.ServerTransport
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.io.File
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap

data class AppUiState(
    val settings: AppSettings = AppSettings(),
    val currentPage: AppPage = AppPage.Home,
    val currentWifi: WifiSnapshot? = null,
    val activeMode: TransferMode? = null,
    val connectionState: ConnectionState = ConnectionState.Disconnected,
    val statusDetail: Notice? = null,
    val connectedPeer: PeerInfo? = null,
    val isTransferring: Boolean = false,
    val progress: TransferProgress? = null,
    val speedBytesPerSec: Long = 0L,
    val pendingPairConfirmation: PairConfirmationRequest? = null,
    val fileItems: List<UiFileItem> = emptyList(),
    val textDraft: String = "",
    val receivedTexts: List<ReceivedTextEvent> = emptyList(),
    val selectedTab: TransferTab = TransferTab.Files,
    val unreadTextCount: Int = 0,
    val pendingSharedUris: List<Uri> = emptyList(),
    val pendingSharedText: String? = null,
    val enrollment: EnrollmentDisplay? = null,
    val enrollmentBusy: Boolean = false,
    val enrollmentStatus: Notice? = null,
    val disconnectedByBackground: Boolean = false,
    val isAwaitingSystemPicker: Boolean = false,
    val notice: Notice? = null
)

// Single unified ViewModel coordinating settings, mutually exclusive transports, and lifecycle state.
class AppViewModel(application: Application) : AndroidViewModel(application) {
    var chinese by mutableStateOf(Resources.getSystem().configuration.locales[0]?.language == "zh")
        private set

    fun toggleLanguage() {
        chinese = !chinese
    }

    private val appContext = application.applicationContext
    private val settingsStore = SharedPreferencesSettingsStore(appContext)
    private val identityProvider = AndroidKeystoreIdentityProvider()
    private val wifiProvider = AndroidWifiNetworkProvider(appContext)
    private val stagingBaseDir: File = appContext.getExternalFilesDir("incoming") ?: File(appContext.filesDir, "incoming")
    private val enrollmentClient = ServerEnrollmentClient(settingsStore, identityProvider)

    private val _uiState = MutableStateFlow(AppUiState(settings = settingsStore.load()))
    val uiState: StateFlow<AppUiState> = _uiState.asStateFlow()

    private val serverTransport = ServerTransport(settingsStore, identityProvider, stagingBaseDir, ::makeExporter)
    private val lanTransport = TrustedLanTransport(
        settingsStore,
        identityProvider,
        wifiProvider,
        stagingBaseDir,
        ::makeExporter,
        AndroidLanMulticastBinder(appContext)
    )
    private val directTransport = WifiDirectTransport(appContext, settingsStore, stagingBaseDir, ::makeExporter)

    private val activeSendBatches = ConcurrentHashMap<String, List<UiFileItem>>()
    private val lifecycleMutex = Mutex()
    private val backgroundCoordinator = BackgroundDisconnectCoordinator()
    private var connectJob: Job? = null
    private var sendJob: Job? = null
    private var connectionGeneration = 0L
    @Volatile var pendingModeAfterInbox: TransferMode? = null
    @Volatile private var lastHasNetworkPermissions: Boolean = false
    @Volatile private var lastHasLocalNetworkPermission: Boolean = true
    @Volatile private var lastHasWifiDirect: Boolean = false
    private var stateCollectJob: Job? = null
    private var eventCollectJob: Job? = null
    private var enrollmentJob: Job? = null
    private var wifiSubscription: AutoCloseable? = null
    private var lastSpeedSampleMs = 0L
    private var lastSpeedSampleBytes = 0L

    init {
        viewModelScope.launch(Dispatchers.IO) {
            StagingSink.cleanupStale(stagingBaseDir)
        }
        refreshWifi()
        wifiSubscription = wifiProvider.observeChanges {
            viewModelScope.launch { refreshWifi() }
        }
    }

    fun refreshSettingsAndWifi() {
        _uiState.update { it.copy(settings = settingsStore.load()) }
        refreshWifi()
    }

    fun refreshWifi() {
        wifiProvider.refreshMetadata()
        val current = wifiProvider.current()
        var settings = settingsStore.load()
        if (current != null && current.hasSsid) {
            val needsRename = settings.trustedNetworks.any {
                it.key == current.key && it.displayName != current.displayName
            }
            if (needsRename) {
                settings = settingsStore.update { existing ->
                    existing.copy(
                        trustedNetworks = existing.trustedNetworks.map { net ->
                            if (net.key == current.key) net.copy(displayName = current.displayName) else net
                        }
                    )
                }
            }
        }
        _uiState.update { it.copy(settings = settings, currentWifi = current) }
    }

    fun clearNotice() {
        _uiState.update { it.copy(notice = null) }
    }

    fun setAwaitingSystemPicker(awaiting: Boolean) {
        _uiState.update { it.copy(isAwaitingSystemPicker = awaiting) }
    }

    fun selectTab(tab: TransferTab) {
        _uiState.update {
            it.copy(
                selectedTab = tab,
                unreadTextCount = if (tab == TransferTab.Text) 0 else it.unreadTextCount
            )
        }
    }

    fun setInboxUri(uri: Uri) {
        val name = runCatching {
            DocumentFile.fromTreeUri(appContext, uri)?.name
        }.getOrNull() ?: uri.lastPathSegment
        val updated = settingsStore.update {
            it.copy(inboxTreeUri = uri.toString(), inboxDisplayName = name)
        }
        val notice = if (name == null) Notice(NoticeCode.INBOX_SAVED) else Notice(NoticeCode.INBOX_SET, name)
        _uiState.update { it.copy(settings = updated, notice = notice) }
    }

    fun saveSettings(deviceName: String, serverUrl: String, serverSpki: String): Boolean {
        val cleanName = try {
            SettingsValidator.validateDeviceName(deviceName)
        } catch (err: Exception) {
            _uiState.update { it.copy(notice = err.asNotice()) }
            return false
        }
        val trimmedUrl = serverUrl.trim()
        val trimmedSpki = serverSpki.trim()
        val normalizedUrl: String
        val normalizedSpki: String
        if (trimmedUrl.isEmpty() && trimmedSpki.isEmpty()) {
            normalizedUrl = ""
            normalizedSpki = ""
        } else {
            val validated = try {
                SettingsValidator.validateServerEndpoint(trimmedUrl, trimmedSpki)
            } catch (err: Exception) {
                _uiState.update { it.copy(notice = err.asNotice()) }
                return false
            }
            normalizedUrl = validated.first
            normalizedSpki = trimmedSpki
        }
        val updated = settingsStore.update {
            it.copy(
                deviceName = cleanName,
                server = it.server.copy(serverUrl = normalizedUrl, serverSpkiSha256 = normalizedSpki)
            )
        }
        _uiState.update { it.copy(settings = updated, notice = Notice(NoticeCode.SAVED)) }
        return true
    }

    fun startServerEnrollment(url: String, spki: String, deviceName: String) {
        enrollmentJob?.cancel()
        enrollmentJob = viewModelScope.launch {
            _uiState.update { it.copy(enrollmentBusy = true, enrollmentStatus = Notice(NoticeCode.SUBMITTING), notice = null) }
            runCatching {
                val display = enrollmentClient.begin(url, spki, deviceName)
                _uiState.update {
                    it.copy(
                        settings = settingsStore.load(),
                        enrollment = display,
                        enrollmentStatus = Notice(NoticeCode.WAITING_APPROVAL)
                    )
                }
                enrollmentClient.waitForApproval(display) { status ->
                    _uiState.update { it.copy(enrollmentStatus = status) }
                }
            }.onSuccess {
                _uiState.update {
                    it.copy(
                        settings = settingsStore.load(),
                        enrollmentBusy = false,
                        enrollmentStatus = Notice(NoticeCode.AUTHORIZED),
                        notice = Notice(NoticeCode.SERVER_AUTHORIZED)
                    )
                }
            }.onFailure { err ->
                _uiState.update {
                    it.copy(
                        enrollmentBusy = false,
                        enrollmentStatus = err.asNotice(NoticeCode.AUTH_FAILED),
                        notice = err.asNotice()
                    )
                }
            }
        }
    }

    fun cancelEnrollment() {
        enrollmentJob?.cancel()
        enrollmentJob = null
        _uiState.update { it.copy(enrollmentBusy = false, enrollmentStatus = Notice(NoticeCode.CANCELLED)) }
    }

    fun clearServerAuthorization() {
        val updated = settingsStore.update {
            it.copy(
                server = it.server.copy(
                    deviceId = null,
                    certificate = null,
                    rootSignature = null,
                    rootPublicKey = null
                )
            )
        }
        _uiState.update { it.copy(settings = updated, enrollment = null, enrollmentStatus = null, notice = Notice(NoticeCode.AUTH_CLEARED)) }
    }

    fun trustCurrentWifi() {
        val wifi = wifiProvider.current() ?: run {
            _uiState.update { it.copy(notice = Notice(NoticeCode.NO_CURRENT_WIFI)) }
            return
        }
        val updated = settingsStore.update { current ->
            val filtered = current.trustedNetworks.filterNot { it.key == wifi.key }
            current.copy(
                trustedNetworks = filtered + TrustedWifi(
                    key = wifi.key,
                    displayName = wifi.displayName,
                    bssid = wifi.bssid,
                    gateway = wifi.gateway,
                    addedAtEpochMs = System.currentTimeMillis()
                )
            )
        }
        _uiState.update { it.copy(settings = updated, currentWifi = wifi, notice = Notice(NoticeCode.TRUSTED_NETWORK, wifi.displayName)) }
    }

    fun removeTrustedWifi(key: String) {
        val updated = settingsStore.update { current ->
            current.copy(trustedNetworks = current.trustedNetworks.filterNot { it.key == key })
        }
        _uiState.update { it.copy(settings = updated) }
    }

    fun removeTrustedLanPeer(deviceId: String) {
        val updated = settingsStore.update { current ->
            current.copy(trustedLanPeers = current.trustedLanPeers.filterNot { it.deviceId.equals(deviceId, ignoreCase = true) })
        }
        _uiState.update { it.copy(settings = updated) }
    }

    fun removeDirectKnownDevice(deviceId: String) {
        val updated = settingsStore.update { current ->
            current.copy(directKnownDevices = current.directKnownDevices.filterNot { it.deviceId.equals(deviceId, ignoreCase = true) })
        }
        _uiState.update { it.copy(settings = updated) }
    }

    fun setPendingShare(uris: List<Uri>, text: String?) {
        _uiState.update { state ->
            state.copy(
                pendingSharedUris = (state.pendingSharedUris + uris).distinct(),
                pendingSharedText = if (!text.isNullOrBlank()) text else state.pendingSharedText
            )
        }
    }

    fun clearPendingShare() {
        _uiState.update { it.copy(pendingSharedUris = emptyList(), pendingSharedText = null) }
    }

    fun openHome() {
        _uiState.update { it.copy(currentPage = AppPage.Home) }
    }

    fun openSettings() {
        refreshSettingsAndWifi()
        _uiState.update { it.copy(currentPage = AppPage.Settings) }
    }

    fun enterMode(mode: TransferMode) {
        val settings = settingsStore.load()
        if (!settings.hasInbox) {
            _uiState.update { it.copy(notice = Notice(NoticeCode.CHOOSE_INBOX_FIRST)) }
            return
        }
        cancelModeJobs()
        connectJob = viewModelScope.launch {
            lifecycleMutex.withLock {
                startActiveModeLocked(mode, settings)
            }
        }
    }

    private fun cancelModeJobs() {
        connectionGeneration++
        connectJob?.cancel()
        sendJob?.cancel()
    }

    private suspend fun startActiveModeLocked(mode: TransferMode, settings: AppSettings) {
        val prevMode = _uiState.value.activeMode
        if (prevMode != null && prevMode != mode) {
            stopActiveTransportInternal(prevMode)
        }
        val transport = transportFor(mode)
        attachTransport(transport)
        val sharedUris = _uiState.value.pendingSharedUris
        val sharedText = _uiState.value.pendingSharedText
        val initialTab = if (sharedUris.isEmpty() && !sharedText.isNullOrBlank()) {
            TransferTab.Text
        } else {
            _uiState.value.selectedTab
        }
        backgroundCoordinator.disconnectedByBackground = false
        _uiState.update {
            it.copy(
                settings = settings,
                currentPage = AppPage.Transfer,
                activeMode = mode,
                disconnectedByBackground = false,
                selectedTab = initialTab,
                unreadTextCount = if (initialTab == TransferTab.Text) 0 else it.unreadTextCount,
                pendingSharedUris = emptyList(),
                pendingSharedText = null,
                textDraft = if (!sharedText.isNullOrBlank()) sharedText else it.textDraft,
                notice = null
            )
        }
        if (sharedUris.isNotEmpty()) {
            addSourceUris(sharedUris)
        }
        runCatching { transport.start() }.onFailure { err ->
            if (err is CancellationException) throw err
            _uiState.update {
                it.copy(
                    connectionState = ConnectionState.Error,
                    statusDetail = err.asNotice(NoticeCode.CANNOT_START),
                    notice = err.asNotice()
                )
            }
        }
    }

    fun leaveMode(targetPage: AppPage = AppPage.Home) {
        cancelModeJobs()
        viewModelScope.launch {
            lifecycleMutex.withLock {
                val mode = _uiState.value.activeMode
                if (mode != null) {
                    stopActiveTransportInternal(mode)
                    detachTransport()
                    convergeInterruptedBatch()
                }
                backgroundCoordinator.disconnectedByBackground = false
                if (targetPage == AppPage.Settings) {
                    refreshSettingsAndWifi()
                }
                _uiState.update {
                    it.copy(
                        currentPage = targetPage,
                        activeMode = null,
                        disconnectedByBackground = false,
                        connectionState = ConnectionState.Disconnected,
                        statusDetail = null,
                        connectedPeer = null,
                        isTransferring = false,
                        progress = null,
                        speedBytesPerSec = 0L,
                        pendingPairConfirmation = null,
                        selectedTab = TransferTab.Files,
                        unreadTextCount = 0
                    )
                }
            }
        }
    }

    private fun convergeInterruptedBatch() {
        val batches = HashMap(activeSendBatches)
        _uiState.update { it.copy(fileItems = TransferQueueReducer.onBackgroundInterrupted(it.fileItems, batches)) }
        activeSendBatches.clear()
    }

    fun onBackgrounded() {
        backgroundCoordinator.onBackgrounded()
    }

    fun disconnectForBackground() {
        if (_uiState.value.activeMode == null) return
        viewModelScope.launch {
            backgroundCoordinator.disconnectForBackground(
                hasActiveMode = { _uiState.value.activeMode != null },
                stopAndConverge = {
                    cancelModeJobs()
                    lifecycleMutex.withLock {
                        val mode = _uiState.value.activeMode ?: return@withLock
                        stopActiveTransportInternal(mode)
                        convergeInterruptedBatch()
                        _uiState.update { state ->
                            state.copy(
                                disconnectedByBackground = backgroundCoordinator.disconnectedByBackground,
                                connectionState = ConnectionState.Disconnected,
                                statusDetail = Notice(NoticeCode.DISCONNECTED),
                                connectedPeer = null,
                                isTransferring = false,
                                progress = null,
                                speedBytesPerSec = 0L,
                                pendingPairConfirmation = null
                            )
                        }
                    }
                },
                isModeReady = { isActiveModeReadyForReconnect() },
                onReconnect = { reconnectActiveMode() }
            )
            _uiState.update { it.copy(disconnectedByBackground = backgroundCoordinator.disconnectedByBackground) }
        }
    }

    fun onForegroundResumed(
        hasNetworkPermissions: Boolean,
        hasLocalNetworkPermission: Boolean,
        hasWifiDirect: Boolean
    ) {
        lastHasNetworkPermissions = hasNetworkPermissions
        lastHasLocalNetworkPermission = hasLocalNetworkPermission
        lastHasWifiDirect = hasWifiDirect
        val settings = settingsStore.load()
        wifiProvider.refreshMetadata()
        val wifi = wifiProvider.current()
        _uiState.update {
            it.copy(
                settings = settings,
                currentWifi = wifi,
                currentPage = if (it.activeMode != null && it.currentPage == AppPage.Home) AppPage.Transfer else it.currentPage
            )
        }
        viewModelScope.launch {
            backgroundCoordinator.onForegroundResumed(
                hasActiveMode = { _uiState.value.activeMode != null },
                isModeReady = { isActiveModeReadyForReconnect() },
                onReconnect = { reconnectActiveMode() }
            )
            _uiState.update { it.copy(disconnectedByBackground = backgroundCoordinator.disconnectedByBackground) }
        }
    }

    private fun isActiveModeReadyForReconnect(): Boolean {
        val state = _uiState.value
        val activeMode = state.activeMode ?: return false
        val settings = settingsStore.load()
        wifiProvider.refreshMetadata()
        val wifi = wifiProvider.current()
        return BackgroundLifecyclePolicy.isModeReady(
            mode = activeMode,
            settings = settings,
            currentWifi = wifi,
            hasNetworkPermissions = lastHasNetworkPermissions,
            hasLocalNetworkPermission = lastHasLocalNetworkPermission,
            hasWifiDirect = lastHasWifiDirect
        )
    }

    fun reconnectActiveMode() {
        val mode = _uiState.value.activeMode ?: return
        enterMode(mode)
    }

    fun addSourceUris(uris: List<Uri>) {
        if (uris.isEmpty()) return
        viewModelScope.launch(Dispatchers.IO) {
            val added = uris.mapNotNull { uri ->
                val doc = runCatching {
                    if (DocumentsContract.isTreeUri(uri)) DocumentFile.fromTreeUri(appContext, uri)
                    else DocumentFile.fromSingleUri(appContext, uri)
                }.getOrNull() ?: return@mapNotNull null
                val name = doc.name ?: uri.lastPathSegment.orEmpty()
                val size = if (doc.isDirectory) null else doc.length().takeIf { it >= 0L }
                UiFileItem(
                    id = UUID.randomUUID().toString(),
                    name = name,
                    sizeBytes = size,
                    status = TransferItemStatus.Pending,
                    sourceUriString = uri.toString(),
                    isPendingSource = true
                )
            }
            if (added.isEmpty()) return@launch
            _uiState.update { state ->
                val existingUris = state.fileItems.filter { it.isPendingSource }.mapNotNull { it.sourceUriString }.toSet()
                val unique = added.filter { it.sourceUriString !in existingUris }
                state.copy(fileItems = TransferQueueReducer.mergePreservingPendingAndActive(unique, state.fileItems))
            }
        }
    }

    fun removePendingItem(id: String) {
        _uiState.update { state ->
            state.copy(fileItems = state.fileItems.filterNot { it.id == id && it.isPendingSource })
        }
    }

    fun sendPendingFiles() {
        val mode = _uiState.value.activeMode ?: return
        if (sendJob?.isActive == true) return
        val generation = connectionGeneration
        val lockedItems = _uiState.value.fileItems.filter { it.isPendingSource && it.sourceUriString != null }
        val lockedIds = lockedItems.map { it.id }.toSet()
        val lockedUris = lockedItems.mapNotNull { it.sourceUriString }.map(Uri::parse)
        if (lockedUris.isEmpty()) {
            _uiState.update { it.copy(notice = Notice(NoticeCode.ADD_FIRST)) }
            return
        }
        val transport = transportFor(mode)
        sendJob = viewModelScope.launch {
            try {
                val maxBytes = SourcePlanner.maxTransferBytesFor(mode)
                val plan = withContext(Dispatchers.IO) {
                    SourcePlanner.buildFilesFromUris(appContext, lockedUris, maxBytes, sourceItemIds = lockedIds)
                }
                if (generation != connectionGeneration || _uiState.value.activeMode != mode) return@launch
                resetSpeedMeter()
                transport.sendFiles(plan)
            } catch (err: CancellationException) {
                throw err
            } catch (err: Exception) {
                if (generation == connectionGeneration) _uiState.update { it.copy(notice = err.asNotice(NoticeCode.SEND_FAILED)) }
            }
        }
    }

    fun updateTextDraft(text: String) {
        _uiState.update { it.copy(textDraft = text) }
    }

    fun sendTextDraft() {
        val mode = _uiState.value.activeMode ?: return
        val draft = _uiState.value.textDraft
        val transport = transportFor(mode)
        viewModelScope.launch {
            runCatching {
                transport.sendText(draft)
            }.onSuccess {
                _uiState.update {
                    it.copy(
                        textDraft = TextDraftPolicy.afterSendSucceeded(it.textDraft, draft),
                        notice = Notice(NoticeCode.TEXT_SENT)
                    )
                }
            }.onFailure { err ->
                _uiState.update { it.copy(notice = err.asNotice(NoticeCode.TEXT_FAILED)) }
            }
        }
    }

    fun cancelTransfer() {
        sendJob?.cancel()
        val mode = _uiState.value.activeMode ?: return
        viewModelScope.launch {
            transportFor(mode).cancelCurrentTransfer()
        }
    }

    fun respondPairConfirmation(requestId: String, accepted: Boolean) {
        val mode = _uiState.value.activeMode ?: return
        viewModelScope.launch {
            transportFor(mode).respondToPairConfirmation(requestId, accepted)
        }
    }

    fun getDeviceIdentityFingerprint(): String? {
        val alias = settingsStore.load().identityKeyAlias ?: return null
        if (!identityProvider.isAvailable(alias)) return null
        return runCatching {
            val pub = identityProvider.exportPublicKey(alias)
            CryptoCodec.formatShortFingerprint(CryptoCodec.publicKeyFingerprint(pub))
        }.getOrNull()
    }

    private fun attachTransport(transport: TransferTransport) {
        detachTransport()
        stateCollectJob = viewModelScope.launch {
            transport.state.collect { snap ->
                val speed = updateSpeed(snap.progress, snap.isTransferring)
                _uiState.update {
                    it.copy(
                        settings = settingsStore.load(),
                        connectionState = snap.connectionState,
                        statusDetail = snap.statusDetail,
                        connectedPeer = snap.connectedPeer,
                        isTransferring = snap.isTransferring,
                        progress = snap.progress,
                        speedBytesPerSec = speed,
                        pendingPairConfirmation = snap.pendingPairConfirmation
                    )
                }
            }
        }
        eventCollectJob = viewModelScope.launch {
            transport.events.collect { event ->
                when (event) {
                    is TransportEvent.TransferStarted -> {
                        resetSpeedMeter()
                        _uiState.update { state ->
                            if (event.direction == TransferDirection.Send) {
                                val (updatedList, savedBatch) = TransferQueueReducer.onSendStarted(
                                    state.fileItems,
                                    event.transferId,
                                    event.items,
                                    event.sourceItemIds
                                )
                                activeSendBatches[event.transferId] = savedBatch
                                state.copy(fileItems = updatedList)
                            } else {
                                state.copy(
                                    fileItems = TransferQueueReducer.onReceiveStarted(
                                        state.fileItems,
                                        event.transferId,
                                        event.items
                                    )
                                )
                            }
                        }
                    }
                    is TransportEvent.TransferCompleted -> {
                        val savedBatch = activeSendBatches.remove(event.event.transferId).orEmpty()
                        _uiState.update { state ->
                            val updatedList = if (event.event.direction == TransferDirection.Send) {
                                TransferQueueReducer.onSendCompleted(
                                    state.fileItems,
                                    event.event.transferId,
                                    event.event.succeeded,
                                    savedBatch
                                )
                            } else {
                                val finalStatus = if (event.event.succeeded) TransferItemStatus.Completed else TransferItemStatus.Failed
                                state.fileItems.map { item ->
                                    if (item.id.startsWith("${event.event.transferId}:")) {
                                        item.copy(status = finalStatus)
                                    } else {
                                        item
                                    }
                                }
                            }
                            state.copy(
                                fileItems = updatedList,
                                notice = event.event.message
                            )
                        }
                    }
                    is TransportEvent.TextReceived -> {
                        _uiState.update { state ->
                            val incUnread = if (state.selectedTab != TransferTab.Text) 1 else 0
                            state.copy(
                                receivedTexts = (listOf(event.event) + state.receivedTexts).take(50),
                                unreadTextCount = state.unreadTextCount + incUnread
                            )
                        }
                    }
                    is TransportEvent.ErrorNotice -> {
                        _uiState.update { it.copy(notice = event.message) }
                    }
                }
            }
        }
    }

    private fun detachTransport() {
        stateCollectJob?.cancel()
        eventCollectJob?.cancel()
        stateCollectJob = null
        eventCollectJob = null
    }

    private suspend fun stopActiveTransportInternal(mode: TransferMode) {
        runCatching { transportFor(mode).stop() }
    }

    private fun transportFor(mode: TransferMode): TransferTransport = when (mode) {
        TransferMode.Server -> serverTransport
        TransferMode.TrustedLan -> lanTransport
        TransferMode.WifiDirect -> directTransport
    }

    private fun makeExporter(settings: AppSettings): SafInboxExporter {
        val uriText = settings.inboxTreeUri ?: throw IllegalStateException("请先设置收件目录。")
        return SafInboxExporter(appContext, Uri.parse(uriText))
    }

    private fun resetSpeedMeter() {
        lastSpeedSampleMs = System.currentTimeMillis()
        lastSpeedSampleBytes = 0L
    }

    private fun updateSpeed(progress: TransferProgress?, transferring: Boolean): Long {
        if (!transferring || progress == null) return 0L
        val now = System.currentTimeMillis()
        val elapsed = now - lastSpeedSampleMs
        if (elapsed < 500L) return _uiState.value.speedBytesPerSec
        val delta = (progress.completedBytes - lastSpeedSampleBytes).coerceAtLeast(0L)
        lastSpeedSampleMs = now
        lastSpeedSampleBytes = progress.completedBytes
        return (delta * 1000L) / elapsed.coerceAtLeast(1L)
    }

    override fun onCleared() {
        wifiSubscription?.close()
        detachTransport()
        enrollmentJob?.cancel()
        val cleanupScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        cleanupScope.launch {
            try {
                runCatching { serverTransport.stop() }
                runCatching { lanTransport.stop() }
                runCatching { directTransport.destroy() }
                runCatching { StagingSink.cleanupStale(stagingBaseDir) }
            } finally {
                serverTransport.shutdown()
                lanTransport.shutdown()
                cleanupScope.cancel()
            }
        }
        super.onCleared()
    }
}
