package com.tttlab.filetransfer

import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.statusBars
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.core.content.ContextCompat
import androidx.lifecycle.lifecycleScope
import com.tttlab.filetransfer.ui.AppLanguage
import com.tttlab.filetransfer.ui.AppPage
import com.tttlab.filetransfer.ui.AppViewModel
import com.tttlab.filetransfer.ui.BackgroundLifecyclePolicy
import com.tttlab.filetransfer.ui.HomeScreen
import com.tttlab.filetransfer.ui.RuntimePermissionPolicy
import com.tttlab.filetransfer.ui.SettingsScreen
import com.tttlab.filetransfer.ui.TransferScreen
import com.tttlab.filetransfer.ui.resolve
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

// Hosts the unified Compose UI, ACTION_SEND ingress, and 15-second background disconnect/reconnect lifecycle.
class MainActivity : ComponentActivity() {
    private val viewModel by viewModels<AppViewModel>()
    private var permissionVersion by mutableIntStateOf(0)
    private var backgroundDisconnectJob: Job? = null
    @Volatile private var isActivityForeground = false

    private val permissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) {
        permissionVersion++
        viewModel.refreshWifi()
        onSystemPickerFinished()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        consumeShareIntent(intent)
        if (savedInstanceState == null) {
            requestMissingPermissions()
        }
        setContent {
            val state by viewModel.uiState.collectAsState()
            val currentPage = state.currentPage
            val snackbarHostState = remember { SnackbarHostState() }
            val permTick = permissionVersion

            val inboxPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri ->
                if (uri != null) {
                    val flags = Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION
                    runCatching { contentResolver.takePersistableUriPermission(uri, flags) }
                    viewModel.setInboxUri(uri)
                    val targetMode = viewModel.pendingModeAfterInbox
                    viewModel.pendingModeAfterInbox = null
                    if (targetMode != null) {
                        viewModel.enterMode(targetMode)
                    }
                } else {
                    viewModel.pendingModeAfterInbox = null
                }
                onSystemPickerFinished()
            }

            val filePicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { uris ->
                if (uris.isNotEmpty()) {
                    uris.forEach { uri ->
                        runCatching { contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION) }
                    }
                    viewModel.addSourceUris(uris)
                }
                onSystemPickerFinished()
            }

            val folderPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri ->
                if (uri != null) {
                    runCatching { contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION) }
                    viewModel.addSourceUris(listOf(uri))
                }
                onSystemPickerFinished()
            }

            val launchInboxPicker: () -> Unit = {
                viewModel.setAwaitingSystemPicker(true)
                inboxPicker.launch(null)
            }
            val launchFilePicker: () -> Unit = {
                viewModel.setAwaitingSystemPicker(true)
                filePicker.launch(arrayOf("*/*"))
            }
            val launchFolderPicker: () -> Unit = {
                viewModel.setAwaitingSystemPicker(true)
                folderPicker.launch(null)
            }
            val launchPermissions: () -> Unit = {
                viewModel.setAwaitingSystemPicker(true)
                permissionLauncher.launch(allRuntimePermissions())
            }
            val launchLocalNetworkPermissions: () -> Unit = {
                val perms = RuntimePermissionPolicy.localNetworkPermissions(Build.VERSION.SDK_INT)
                if (perms.isNotEmpty()) {
                    viewModel.setAwaitingSystemPicker(true)
                    permissionLauncher.launch(perms.toTypedArray())
                }
            }

            AppLanguage(viewModel.chinese) {
                val message = state.notice?.resolve()
                LaunchedEffect(state.notice, message) {
                    if (message != null) {
                        snackbarHostState.showSnackbar(message)
                        viewModel.clearNotice()
                    }
                }

                val netGranted = remember(permTick) { hasNetworkPermissions() }
                val localNetGranted = remember(permTick) { hasLocalNetworkPermission() }
                val storageGranted = remember(permTick) { hasStoragePermission() }
                val hasWifiDirect = remember { packageManager.hasSystemFeature(PackageManager.FEATURE_WIFI_DIRECT) }

                BackHandler(enabled = currentPage != AppPage.Home) {
                    if (currentPage == AppPage.Transfer) {
                        viewModel.leaveMode(AppPage.Home)
                    } else {
                        viewModel.openHome()
                    }
                }

                Scaffold(
                    contentWindowInsets = WindowInsets(0, 0, 0, 0),
                    snackbarHost = {
                        SnackbarHost(
                            hostState = snackbarHostState,
                            modifier = Modifier.navigationBarsPadding()
                        )
                    }
                ) { padding ->
                    Box(
                        modifier = Modifier
                            .fillMaxSize()
                            .padding(padding)
                            .windowInsetsPadding(WindowInsets.statusBars)
                    ) {
                        when (currentPage) {
                            AppPage.Home -> HomeScreen(
                                state = state,
                                hasNetworkPermissions = netGranted,
                                hasLocalNetworkPermission = localNetGranted,
                                hasWifiDirect = hasWifiDirect,
                                onPickInbox = launchInboxPicker,
                                chinese = viewModel.chinese,
                                onToggleLanguage = viewModel::toggleLanguage,
                                onOpenSettings = { viewModel.openSettings() },
                                onRequestPermissions = launchPermissions,
                                onRequestLocalNetworkPermission = launchLocalNetworkPermissions,
                                onSelectMode = { mode ->
                                    if (!state.settings.hasInbox) {
                                        viewModel.pendingModeAfterInbox = mode
                                        launchInboxPicker()
                                    } else {
                                        viewModel.enterMode(mode)
                                    }
                                },
                                onClearPendingShare = { viewModel.clearPendingShare() },
                                modifier = Modifier.navigationBarsPadding()
                            )
                            AppPage.Transfer -> TransferScreen(
                                state = state,
                                hasNetworkPermissions = netGranted,
                                hasLocalNetworkPermission = localNetGranted,
                                hasWifiDirect = hasWifiDirect,
                                onBack = { viewModel.leaveMode(AppPage.Home) },
                                onOpenSettings = { viewModel.leaveMode(AppPage.Settings) },
                                onSelectTab = { viewModel.selectTab(it) },
                                onPickFiles = launchFilePicker,
                                onPickFolder = launchFolderPicker,
                                onSendFiles = { viewModel.sendPendingFiles() },
                                onCancelTransfer = { viewModel.cancelTransfer() },
                                onRemovePendingItem = { viewModel.removePendingItem(it) },
                                onTextDraftChange = { viewModel.updateTextDraft(it) },
                                onSendText = { viewModel.sendTextDraft() },
                                onReconnect = { viewModel.reconnectActiveMode() },
                                onRequestLocalNetworkPermission = launchLocalNetworkPermissions,
                                onRespondPair = { id, accepted -> viewModel.respondPairConfirmation(id, accepted) }
                            )
                            AppPage.Settings -> SettingsScreen(
                                state = state,
                                hasNetworkPermissions = netGranted,
                                hasLocalNetworkPermission = localNetGranted,
                                hasStoragePermission = storageGranted,
                                onBack = {
                                    viewModel.refreshSettingsAndWifi()
                                    viewModel.openHome()
                                },
                                onSaveAll = { name, url, spki -> viewModel.saveSettings(name, url, spki) },
                                onPickInbox = launchInboxPicker,
                                onStartEnrollment = { url, spki, name -> viewModel.startServerEnrollment(url, spki, name) },
                                onCancelEnrollment = { viewModel.cancelEnrollment() },
                                onClearServerAuth = { viewModel.clearServerAuthorization() },
                                onTrustCurrentWifi = { viewModel.trustCurrentWifi() },
                                onRemoveTrustedWifi = { viewModel.removeTrustedWifi(it) },
                                onRemoveTrustedLanPeer = { viewModel.removeTrustedLanPeer(it) },
                                onRemoveDirectDevice = { viewModel.removeDirectKnownDevice(it) },
                                onRequestPermissions = launchPermissions,
                                onRequestLocalNetworkPermission = launchLocalNetworkPermissions,
                                identityFingerprint = remember(state.settings.identityKeyAlias) { viewModel.getDeviceIdentityFingerprint() },
                                modifier = Modifier.navigationBarsPadding()
                            )
                        }
                    }
                }
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        consumeShareIntent(intent)
    }

    override fun onStart() {
        super.onStart()
        isActivityForeground = true
        backgroundDisconnectJob?.cancel()
        backgroundDisconnectJob = null
        val hasWifiDirect = packageManager.hasSystemFeature(PackageManager.FEATURE_WIFI_DIRECT)
        viewModel.onForegroundResumed(hasNetworkPermissions(), hasLocalNetworkPermission(), hasWifiDirect)
    }

    override fun onResume() {
        super.onResume()
        isActivityForeground = true
        permissionVersion++
        viewModel.refreshWifi()
        if (viewModel.uiState.value.isAwaitingSystemPicker) {
            viewModel.setAwaitingSystemPicker(false)
        }
    }

    override fun onStop() {
        super.onStop()
        if (isChangingConfigurations) return
        isActivityForeground = false
        viewModel.onBackgrounded()
        scheduleBackgroundDisconnectIfNeeded()
    }

    override fun onDestroy() {
        if (isFinishing) {
            backgroundDisconnectJob?.cancel()
            viewModel.leaveMode(AppPage.Home)
        }
        super.onDestroy()
    }

    private fun onSystemPickerFinished() {
        viewModel.setAwaitingSystemPicker(false)
        val state = viewModel.uiState.value
        if (BackgroundLifecyclePolicy.shouldScheduleDisconnectAfterPickerCleared(state.activeMode, isActivityForeground)) {
            scheduleBackgroundDisconnectIfNeeded()
        }
    }

    private fun scheduleBackgroundDisconnectIfNeeded() {
        val state = viewModel.uiState.value
        if (!BackgroundLifecyclePolicy.shouldScheduleDisconnect(state.activeMode, state.isAwaitingSystemPicker)) return
        backgroundDisconnectJob?.cancel()
        backgroundDisconnectJob = lifecycleScope.launch {
            delay(BACKGROUND_DISCONNECT_MS)
            viewModel.disconnectForBackground()
        }
    }

    private fun consumeShareIntent(intent: Intent?) {
        if (intent == null) return
        if (intent.getBooleanExtra(EXTRA_SHARE_CONSUMED, false)) return
        if ((intent.flags and Intent.FLAG_ACTIVITY_LAUNCHED_FROM_HISTORY) != 0) return
        if (intent.action !in setOf(Intent.ACTION_SEND, Intent.ACTION_SEND_MULTIPLE)) return
        val uris = mutableListOf<Uri>()
        if (Build.VERSION.SDK_INT >= 33) {
            intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java)?.let(uris::add)
            intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri::class.java)?.let(uris::addAll)
        } else {
            @Suppress("DEPRECATION")
            intent.getParcelableExtra<Uri>(Intent.EXTRA_STREAM)?.let(uris::add)
            @Suppress("DEPRECATION")
            intent.getParcelableArrayListExtra<Uri>(Intent.EXTRA_STREAM)?.let(uris::addAll)
        }
        intent.clipData?.let { clip ->
            for (i in 0 until clip.itemCount) {
                clip.getItemAt(i).uri?.let(uris::add)
            }
        }
        val sharedText = intent.getCharSequenceExtra(Intent.EXTRA_TEXT)?.toString()
        intent.putExtra(EXTRA_SHARE_CONSUMED, true)
        intent.action = Intent.ACTION_MAIN
        intent.removeExtra(Intent.EXTRA_STREAM)
        intent.removeExtra(Intent.EXTRA_TEXT)
        intent.clipData = null
        if (uris.isNotEmpty() || !sharedText.isNullOrBlank()) {
            viewModel.setPendingShare(uris.distinct(), sharedText)
        }
    }

    private fun requestMissingPermissions() {
        val missing = allRuntimePermissions().filter {
            ContextCompat.checkSelfPermission(this, it) != PackageManager.PERMISSION_GRANTED
        }
        if (missing.isNotEmpty()) {
            viewModel.setAwaitingSystemPicker(true)
            permissionLauncher.launch(missing.toTypedArray())
        }
    }

    private fun hasNetworkPermissions(): Boolean =
        RuntimePermissionPolicy.directNetworkPermissions(Build.VERSION.SDK_INT)
            .all { ContextCompat.checkSelfPermission(this, it) == PackageManager.PERMISSION_GRANTED }

    private fun hasLocalNetworkPermission(): Boolean =
        RuntimePermissionPolicy.hasLocalNetworkPermission(Build.VERSION.SDK_INT) { permission ->
            ContextCompat.checkSelfPermission(this, permission) == PackageManager.PERMISSION_GRANTED
        }

    private fun hasStoragePermission(): Boolean =
        Build.VERSION.SDK_INT >= 33 ||
            ContextCompat.checkSelfPermission(this, RuntimePermissionPolicy.READ_EXTERNAL_STORAGE) == PackageManager.PERMISSION_GRANTED

    private fun allRuntimePermissions(): Array<String> =
        RuntimePermissionPolicy.allRuntimePermissions(Build.VERSION.SDK_INT).toTypedArray()

    companion object {
        private const val BACKGROUND_DISCONNECT_MS = 15_000L
        private const val EXTRA_SHARE_CONSUMED = "com.tttlab.filetransfer.EXTRA_SHARE_CONSUMED"
    }
}
