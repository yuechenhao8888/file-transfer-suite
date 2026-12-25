package com.tttlab.filetransfer.ui

import com.tttlab.filetransfer.core.platform.WifiSnapshot
import com.tttlab.filetransfer.core.storage.AppSettings
import com.tttlab.filetransfer.core.transport.TransferItemInfo
import com.tttlab.filetransfer.core.transport.TransferItemStatus
import com.tttlab.filetransfer.core.transport.TransferMode
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

enum class AppPage {
    Home,
    Transfer,
    Settings
}

enum class TransferTab {
    Files,
    Text
}

data class UiFileItem(
    val id: String,
    val name: String,
    val sizeBytes: Long?,
    val status: TransferItemStatus,
    val sourceUriString: String? = null,
    val isPendingSource: Boolean = false
)

object RuntimePermissionPolicy {
    const val ACCESS_LOCAL_NETWORK = "android.permission.ACCESS_LOCAL_NETWORK"
    const val NEARBY_WIFI_DEVICES = "android.permission.NEARBY_WIFI_DEVICES"
    const val ACCESS_COARSE_LOCATION = "android.permission.ACCESS_COARSE_LOCATION"
    const val ACCESS_FINE_LOCATION = "android.permission.ACCESS_FINE_LOCATION"
    const val READ_EXTERNAL_STORAGE = "android.permission.READ_EXTERNAL_STORAGE"
    const val API_ANDROID_17 = 37

    fun localNetworkPermissions(sdkInt: Int): List<String> =
        if (sdkInt >= API_ANDROID_17) listOf(ACCESS_LOCAL_NETWORK) else emptyList()

    fun directNetworkPermissions(sdkInt: Int): List<String> = when {
        sdkInt >= 33 -> listOf(NEARBY_WIFI_DEVICES, ACCESS_COARSE_LOCATION, ACCESS_FINE_LOCATION)
        sdkInt >= 31 -> listOf(ACCESS_COARSE_LOCATION, ACCESS_FINE_LOCATION)
        else -> listOf(ACCESS_FINE_LOCATION)
    }

    fun allRuntimePermissions(sdkInt: Int): List<String> = buildList {
        addAll(localNetworkPermissions(sdkInt))
        addAll(directNetworkPermissions(sdkInt))
        if (sdkInt <= 32) add(READ_EXTERNAL_STORAGE)
    }.distinct()

    fun hasLocalNetworkPermission(sdkInt: Int, isGranted: (String) -> Boolean): Boolean =
        sdkInt < API_ANDROID_17 || isGranted(ACCESS_LOCAL_NETWORK)
}

object TextDraftPolicy {
    fun afterSendSucceeded(currentDraft: String, sentDraft: String): String =
        if (currentDraft == sentDraft) "" else currentDraft
}

// Pure Kotlin queue reducer keeping pending/active items untruncated separately from bounded history.
object TransferQueueReducer {
    const val MAX_HISTORY_ITEMS = 40

    fun mergePreservingPendingAndActive(
        headItems: List<UiFileItem>,
        tailItems: List<UiFileItem>,
        maxHistory: Int = MAX_HISTORY_ITEMS
    ): List<UiFileItem> {
        val combined = headItems + tailItems
        val result = ArrayList<UiFileItem>(combined.size)
        var historyCount = 0
        for (item in combined) {
            val protected = item.isPendingSource || item.status == TransferItemStatus.Active
            if (protected) {
                result.add(item)
            } else if (historyCount < maxHistory) {
                result.add(item)
                historyCount++
            }
        }
        return result
    }

    fun onSendStarted(
        currentItems: List<UiFileItem>,
        transferId: String,
        startedItems: List<TransferItemInfo>,
        lockedPendingIds: Set<String>? = null
    ): Pair<List<UiFileItem>, List<UiFileItem>> {
        val matchesBatch: (UiFileItem) -> Boolean = { item ->
            item.isPendingSource && (lockedPendingIds == null || item.id in lockedPendingIds)
        }
        val savedBatch = currentItems.filter(matchesBatch)
        val activeItems = startedItems.map {
            UiFileItem(
                id = "$transferId:${it.relativePath}",
                name = it.name,
                sizeBytes = it.size,
                status = TransferItemStatus.Active
            )
        }
        val remaining = currentItems.filterNot(matchesBatch)
        return mergePreservingPendingAndActive(activeItems, remaining) to savedBatch
    }

    fun onReceiveStarted(
        currentItems: List<UiFileItem>,
        transferId: String,
        startedItems: List<TransferItemInfo>
    ): List<UiFileItem> {
        val activeItems = startedItems.map {
            UiFileItem(
                id = "$transferId:${it.relativePath}",
                name = it.name,
                sizeBytes = it.size,
                status = TransferItemStatus.Active
            )
        }
        return mergePreservingPendingAndActive(activeItems, currentItems)
    }

    fun onSendCompleted(
        currentItems: List<UiFileItem>,
        transferId: String,
        succeeded: Boolean,
        savedBatch: List<UiFileItem>
    ): List<UiFileItem> {
        val prefix = "$transferId:"
        return if (succeeded) {
            val mapped = currentItems.map { item ->
                if (item.id.startsWith(prefix)) item.copy(status = TransferItemStatus.Completed) else item
            }
            mergePreservingPendingAndActive(emptyList(), mapped)
        } else {
            val withoutFailed = currentItems.filterNot { it.id.startsWith(prefix) }
            val existingUris = withoutFailed.filter { it.isPendingSource }.mapNotNull { it.sourceUriString }.toSet()
            val restored = savedBatch
                .filter { it.sourceUriString == null || it.sourceUriString !in existingUris }
                .map { it.copy(status = TransferItemStatus.Pending, isPendingSource = true) }
            mergePreservingPendingAndActive(restored, withoutFailed)
        }
    }

    fun onBackgroundInterrupted(
        currentItems: List<UiFileItem>,
        activeSendBatches: Map<String, List<UiFileItem>>
    ): List<UiFileItem> {
        val sendPrefixes = activeSendBatches.keys.map { "$it:" }
        val withoutInterruptedSends = currentItems.filterNot { item ->
            sendPrefixes.any { item.id.startsWith(it) }
        }
        val converged = withoutInterruptedSends.map { item ->
            if (item.status == TransferItemStatus.Active) item.copy(status = TransferItemStatus.Failed) else item
        }
        val existingUris = converged.filter { it.isPendingSource }.mapNotNull { it.sourceUriString }.toSet()
        val seenRestored = HashSet<String>()
        val restored = ArrayList<UiFileItem>()
        for (batch in activeSendBatches.values) {
            for (item in batch) {
                val uri = item.sourceUriString
                if (uri == null || (uri !in existingUris && seenRestored.add(uri))) {
                    restored.add(item.copy(status = TransferItemStatus.Pending, isPendingSource = true))
                }
            }
        }
        return mergePreservingPendingAndActive(restored, converged)
    }
}

object BackgroundLifecyclePolicy {
    fun shouldScheduleDisconnect(activeMode: TransferMode?, isAwaitingSystemPicker: Boolean): Boolean =
        activeMode != null && !isAwaitingSystemPicker

    fun shouldScheduleDisconnectAfterPickerCleared(activeMode: TransferMode?, isInForeground: Boolean): Boolean =
        activeMode != null && !isInForeground

    fun shouldAutoReconnect(
        activeMode: TransferMode?,
        disconnectedByBackground: Boolean,
        isModeReady: Boolean
    ): Boolean = activeMode != null && disconnectedByBackground && isModeReady

    fun isModeReady(
        mode: TransferMode,
        settings: AppSettings,
        currentWifi: WifiSnapshot?,
        hasNetworkPermissions: Boolean,
        hasLocalNetworkPermission: Boolean,
        hasWifiDirect: Boolean
    ): Boolean {
        if (!settings.hasInbox) return false
        return when (mode) {
            TransferMode.Server -> settings.server.hasEndpointConfig && settings.server.isAuthorized
            TransferMode.TrustedLan -> hasLocalNetworkPermission &&
                currentWifi != null &&
                settings.trustedNetworks.any { it.key == currentWifi.key }
            TransferMode.WifiDirect -> hasWifiDirect && hasNetworkPermissions
        }
    }
}

// Serializes 15s background disconnect and foreground resume to close mid-stop reconnect races.
class BackgroundDisconnectCoordinator {
    private val mutex = Mutex()
    @Volatile var isInForeground: Boolean = true
    @Volatile var disconnectedByBackground: Boolean = false

    fun onBackgrounded() {
        isInForeground = false
    }

    suspend fun onForegroundResumed(
        hasActiveMode: () -> Boolean,
        isModeReady: () -> Boolean,
        onReconnect: suspend () -> Unit
    ) {
        isInForeground = true
        mutex.withLock {
            val shouldCheck = hasActiveMode() && disconnectedByBackground
            disconnectedByBackground = false
            if (shouldCheck && isModeReady()) {
                onReconnect()
            }
        }
    }

    suspend fun disconnectForBackground(
        hasActiveMode: () -> Boolean,
        stopAndConverge: suspend () -> Unit,
        isModeReady: () -> Boolean,
        onReconnect: suspend () -> Unit
    ) {
        if (!hasActiveMode()) return
        disconnectedByBackground = true
        mutex.withLock {
            if (!hasActiveMode()) {
                disconnectedByBackground = false
                return
            }
            if (isInForeground) {
                disconnectedByBackground = false
                return
            }
            stopAndConverge()
            if (isInForeground && hasActiveMode() && disconnectedByBackground) {
                disconnectedByBackground = false
                if (isModeReady()) {
                    onReconnect()
                }
            }
        }
    }
}
