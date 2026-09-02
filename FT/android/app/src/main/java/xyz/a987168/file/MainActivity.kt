package xyz.a987168.file

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.core.content.ContextCompat
import androidx.lifecycle.lifecycleScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import xyz.a987168.file.ui.theme.FileTransferTheme
import xyz.p987168.file.MainViewModel as ServerViewModel
import xyz.q987168.myapplication.MainViewModel as LanViewModel
import xyz.v987168.myapplication.MainViewModel as DirectViewModel
import java.io.File

enum class TransferMode { Server, TrustedLan, WifiDirect }

class MainActivity : ComponentActivity() {
    private val server by viewModels<ServerViewModel>()
    private val lan by viewModels<LanViewModel>()
    private val direct by viewModels<DirectViewModel>()
    private var activeMode by mutableStateOf<TransferMode?>(null)
    private var sharedUris by mutableStateOf<List<Uri>>(emptyList())
    private var permissionVersion by mutableIntStateOf(0)
    private var backgroundDisconnect: Job? = null
    private val permissionLauncher = registerForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) { permissionVersion++ }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        sharedUris = sharedFrom(intent)
        lifecycleScope.launch(Dispatchers.IO) { cleanStagingFiles() }
        requestInitialPermissions()
        setContent {
            FileTransferTheme {
                FileTransferApp(
                    server = server,
                    lan = lan,
                    direct = direct,
                    activeMode = activeMode,
                    pendingSharedUris = sharedUris,
                    permissionVersion = permissionVersion,
                    hasNetworkPermissions = hasNetworkPermissions(),
                    hasStoragePermission = hasStoragePermission(),
                    hasWifiDirect = packageManager.hasSystemFeature(PackageManager.FEATURE_WIFI_DIRECT),
                    onRequestPermissions = { permissionLauncher.launch(allRuntimePermissions()) },
                    onEnterMode = ::enterMode,
                    onLeaveMode = ::leaveMode,
                    onSharedUrisConsumed = { sharedUris = emptyList() }
                )
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        sharedUris = sharedFrom(intent)
    }

    override fun onStart() {
        super.onStart()
        backgroundDisconnect?.cancel()
        backgroundDisconnect = null
    }

    override fun onStop() {
        super.onStop()
        if (isChangingConfigurations || activeMode == null) return
        backgroundDisconnect?.cancel()
        backgroundDisconnect = lifecycleScope.launch {
            delay(15_000)
            disconnectActiveForBackground()
        }
    }

    override fun onDestroy() {
        if (isFinishing) disconnectActiveForBackground()
        super.onDestroy()
    }

    private fun enterMode(mode: TransferMode) {
        if (activeMode != mode) leaveMode()
        activeMode = mode
        if (sharedUris.isNotEmpty()) {
            when (mode) {
                TransferMode.Server -> server.addSources(sharedUris)
                TransferMode.TrustedLan -> lan.addSources(sharedUris)
                TransferMode.WifiDirect -> direct.addSources(sharedUris)
            }
            sharedUris = emptyList()
        }
        when (mode) {
            TransferMode.Server -> if (!server.connected) server.toggleConnection()
            TransferMode.TrustedLan -> if (!lan.connected) lan.toggleConnection()
            TransferMode.WifiDirect -> if (!direct.connected) direct.toggleConnection()
        }
    }

    private fun leaveMode() {
        when (activeMode) {
            TransferMode.Server -> if (server.connected) server.toggleConnection()
            TransferMode.TrustedLan -> if (lan.connected) lan.toggleConnection()
            TransferMode.WifiDirect -> if (direct.connected) direct.toggleConnection()
            null -> Unit
        }
        activeMode = null
    }

    private fun disconnectActiveForBackground() {
        when (activeMode) {
            TransferMode.Server -> server.disconnectForBackground()
            TransferMode.TrustedLan -> lan.disconnectForBackground()
            TransferMode.WifiDirect -> direct.disconnectForBackground()
            null -> Unit
        }
    }

    private fun requestInitialPermissions() {
        val missing = allRuntimePermissions().filter { ContextCompat.checkSelfPermission(this, it) != PackageManager.PERMISSION_GRANTED }
        if (missing.isNotEmpty()) permissionLauncher.launch(missing.toTypedArray())
    }

    private fun hasNetworkPermissions(): Boolean = networkPermissions().all { ContextCompat.checkSelfPermission(this, it) == PackageManager.PERMISSION_GRANTED }

    private fun hasStoragePermission(): Boolean {
        if (Build.VERSION.SDK_INT >= 33) return true
        return ContextCompat.checkSelfPermission(this, Manifest.permission.READ_EXTERNAL_STORAGE) == PackageManager.PERMISSION_GRANTED
    }

    private fun networkPermissions(): Array<String> = when {
        Build.VERSION.SDK_INT >= 33 -> arrayOf(Manifest.permission.NEARBY_WIFI_DEVICES, Manifest.permission.ACCESS_COARSE_LOCATION, Manifest.permission.ACCESS_FINE_LOCATION)
        Build.VERSION.SDK_INT >= 31 -> arrayOf(Manifest.permission.ACCESS_COARSE_LOCATION, Manifest.permission.ACCESS_FINE_LOCATION)
        else -> arrayOf(Manifest.permission.ACCESS_FINE_LOCATION)
    }

    private fun allRuntimePermissions(): Array<String> = buildList {
        addAll(networkPermissions())
        if (Build.VERSION.SDK_INT <= 32) add(Manifest.permission.READ_EXTERNAL_STORAGE)
    }.distinct().toTypedArray()

    private fun sharedFrom(intent: Intent): List<Uri> {
        if (intent.action !in setOf(Intent.ACTION_SEND, Intent.ACTION_SEND_MULTIPLE)) return emptyList()
        val values = mutableListOf<Uri>()
        if (Build.VERSION.SDK_INT >= 33) {
            intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java)?.let(values::add)
            intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri::class.java)?.let(values::addAll)
        } else {
            @Suppress("DEPRECATION")
            intent.getParcelableExtra<Uri>(Intent.EXTRA_STREAM)?.let(values::add)
            @Suppress("DEPRECATION")
            intent.getParcelableArrayListExtra<Uri>(Intent.EXTRA_STREAM)?.let(values::addAll)
        }
        val clip = intent.clipData
        if (clip != null) for (index in 0 until clip.itemCount) clip.getItemAt(index).uri?.let(values::add)
        return values.distinct()
    }

    private fun cleanStagingFiles() {
        val root = getExternalFilesDir("incoming") ?: File(filesDir, "incoming")
        root.listFiles()?.forEach { it.deleteRecursively() }
    }
}
