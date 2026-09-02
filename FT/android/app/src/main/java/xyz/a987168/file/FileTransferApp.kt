@file:OptIn(androidx.compose.material3.ExperimentalMaterial3Api::class)

package xyz.a987168.file

import android.content.Context
import android.content.Intent
import android.net.ConnectivityManager
import android.net.Network
import android.net.Uri
import android.os.Build
import android.provider.Settings
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.Checkbox
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import kotlinx.coroutines.delay
import xyz.p987168.file.MainViewModel as ServerViewModel
import xyz.q987168.myapplication.MainViewModel as LanViewModel
import xyz.v987168.myapplication.MainViewModel as DirectViewModel

private enum class RootPage { Home, Settings }

@Composable
fun FileTransferApp(
    server: ServerViewModel,
    lan: LanViewModel,
    direct: DirectViewModel,
    activeMode: TransferMode?,
    pendingSharedUris: List<Uri>,
    permissionVersion: Int,
    hasNetworkPermissions: Boolean,
    hasStoragePermission: Boolean,
    hasWifiDirect: Boolean,
    onRequestPermissions: () -> Unit,
    onEnterMode: (TransferMode) -> Unit,
    onLeaveMode: () -> Unit,
    onSharedUrisConsumed: () -> Unit
) {
    var page by remember { mutableStateOf(RootPage.Home) }
    if (activeMode != null) {
        BackHandler(enabled = !modeBusy(activeMode, server, lan, direct)) { onLeaveMode() }
        TransferScreen(activeMode, server, lan, direct, onLeaveMode)
        return
    }
    BackHandler(enabled = page == RootPage.Settings) { page = RootPage.Home }
    when (page) {
        RootPage.Home -> HomeScreen(server, lan, hasNetworkPermissions, hasWifiDirect, permissionVersion, onRequestPermissions, onEnterMode) {
            page = RootPage.Settings
        }
        RootPage.Settings -> SettingsScreen(server, lan, direct, hasNetworkPermissions, hasStoragePermission, onRequestPermissions) {
            page = RootPage.Home
        }
    }
}

@Composable
private fun HomeScreen(
    server: ServerViewModel,
    lan: LanViewModel,
    hasNetworkPermissions: Boolean,
    hasWifiDirect: Boolean,
    permissionVersion: Int,
    onRequestPermissions: () -> Unit,
    onEnterMode: (TransferMode) -> Unit,
    onSettings: () -> Unit
) {
    val context = LocalContext.current
    var refresh by remember { mutableIntStateOf(0) }
    var serverAvailability by remember { mutableStateOf(ModeAvailability(false, "正在检测服务器…")) }
    val connectivity = remember { context.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager }
    DisposableEffect(connectivity) {
        val callback = object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) { refresh++ }
            override fun onLost(network: Network) { refresh++ }
            override fun onCapabilitiesChanged(network: Network, networkCapabilities: android.net.NetworkCapabilities) { refresh++ }
        }
        connectivity.registerDefaultNetworkCallback(callback)
        onDispose { runCatching { connectivity.unregisterNetworkCallback(callback) } }
    }
    LaunchedEffect(Unit) {
        while (true) {
            delay(15_000)
            refresh++
        }
    }
    LaunchedEffect(refresh, permissionVersion, server.settings, server.authorized) {
        lan.refreshWifi()
        serverAvailability = checkServerAvailability(server.settings, server.authorized)
    }
    val lanReady = hasNetworkPermissions && lan.currentWifi != null && lan.trustedCurrent
    val directReady = hasNetworkPermissions && hasWifiDirect
    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text("文件传输", fontWeight = FontWeight.Bold) },
                actions = { TextButton(onClick = onSettings) { Text("设置") } },
                colors = TopAppBarDefaults.topAppBarColors(containerColor = MaterialTheme.colorScheme.surface)
            )
        }
    ) { padding ->
        LazyColumn(
            modifier = Modifier.fillMaxSize().padding(padding).padding(horizontal = 18.dp),
            verticalArrangement = Arrangement.spacedBy(14.dp)
        ) {
            item {
                Spacer(Modifier.height(8.dp))
                Text("选择传输方式", style = MaterialTheme.typography.headlineSmall, fontWeight = FontWeight.Bold)
                Text("进入后自动连接；返回后台 15 秒后自动断开。", color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            item { ModeCard("服务器传输", "适合跨网络和移动数据环境", serverAvailability.available, serverAvailability.text) { onEnterMode(TransferMode.Server) } }
            item {
                ModeCard(
                    "可信局域网",
                    "同一可信 Wi-Fi 内直接传输",
                    lanReady,
                    when {
                        !hasNetworkPermissions -> "缺少附近设备与位置权限"
                        lan.currentWifi == null -> "当前未连接 Wi-Fi"
                        !lan.trustedCurrent -> "当前 Wi-Fi 尚未信任"
                        else -> "当前可信网络可用"
                    }
                ) { onEnterMode(TransferMode.TrustedLan) }
            }
            item {
                ModeCard(
                    "Wi-Fi Direct",
                    "大文件高速直连，使用期间会临时占用 Wi-Fi",
                    directReady,
                    when {
                        !hasWifiDirect -> "本机不支持 Wi-Fi Direct"
                        !hasNetworkPermissions -> "缺少附近设备与位置权限"
                        else -> "Wi-Fi Direct 可用"
                    }
                ) { onEnterMode(TransferMode.WifiDirect) }
            }
            if (!hasNetworkPermissions) item {
                Button(onClick = onRequestPermissions, modifier = Modifier.fillMaxWidth()) { Text("授予附近设备与位置权限") }
            }
            item { Text("状态每 15 秒刷新一次，网络变化时立即刷新。", color = MaterialTheme.colorScheme.onSurfaceVariant, style = MaterialTheme.typography.bodySmall) }
        }
    }
}

@Composable
private fun ModeCard(title: String, subtitle: String, available: Boolean, detail: String, onClick: () -> Unit) {
    Card(
        modifier = Modifier.fillMaxWidth().clickable(enabled = available, onClick = onClick),
        shape = RoundedCornerShape(20.dp),
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainerLow)
    ) {
        Column(Modifier.padding(20.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                Text(title, style = MaterialTheme.typography.titleLarge, fontWeight = FontWeight.Bold, modifier = Modifier.weight(1f))
                Button(onClick = onClick, enabled = available) { Text("进入") }
            }
            Text(subtitle, color = MaterialTheme.colorScheme.onSurfaceVariant)
            Text(detail, color = if (available) Color(0xFF16833B) else Color(0xFFC62828), fontWeight = FontWeight.SemiBold)
        }
    }
}

@Composable
private fun SettingsScreen(
    server: ServerViewModel,
    lan: LanViewModel,
    direct: DirectViewModel,
    hasNetworkPermissions: Boolean,
    hasStoragePermission: Boolean,
    onRequestPermissions: () -> Unit,
    onBack: () -> Unit
) {
    val context = LocalContext.current
    var deviceName by remember(server.settings.deviceName) { mutableStateOf(server.settings.deviceName) }
    var serverUrl by remember(server.settings.serverUrl) { mutableStateOf(server.settings.serverUrl) }
    var pin by remember(server.settings.serverSpkiSha256) { mutableStateOf(server.settings.serverSpkiSha256) }
    var editServer by remember { mutableStateOf(false) }
    val inboxPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri ->
        uri?.let {
            runCatching { context.contentResolver.takePersistableUriPermission(it, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION) }
            server.setInbox(it); lan.setInbox(it); direct.setInbox(it)
        }
    }
    fun saveAll() {
        server.saveSettings(serverUrl, pin, deviceName)
        lan.saveDeviceName(deviceName)
        direct.saveDeviceName(deviceName)
        editServer = false
    }
    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text("设置", fontWeight = FontWeight.Bold) },
                navigationIcon = { TextButton(onClick = onBack) { Text("返回") } },
                actions = { TextButton(onClick = ::saveAll, enabled = deviceName.trim().isNotEmpty()) { Text("保存全部设置") } }
            )
        }
    ) { padding ->
        LazyColumn(
            modifier = Modifier.fillMaxSize().padding(padding).padding(horizontal = 16.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            item {
                SettingsCard("通用") {
                    OutlinedTextField(deviceName, { deviceName = it }, label = { Text("设备名称") }, singleLine = true, modifier = Modifier.fillMaxWidth())
                    Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                        Column(Modifier.weight(1f)) {
                            Text("收件目录", fontWeight = FontWeight.SemiBold)
                            Text(server.inboxDisplayName, color = MaterialTheme.colorScheme.primary)
                        }
                        OutlinedButton(onClick = { inboxPicker.launch(null) }) { Text("选择") }
                    }
                }
            }
            item {
                SettingsCard("服务器") {
                    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        OutlinedButton(onClick = { editServer = true }, modifier = Modifier.weight(1f)) { Text("修改服务器设置") }
                        Button(onClick = server::requestAuthorization, modifier = Modifier.weight(1f)) { Text("申请设备授权") }
                    }
                    OutlinedTextField(serverUrl, { serverUrl = it }, label = { Text("服务器地址") }, enabled = editServer, singleLine = true, modifier = Modifier.fillMaxWidth())
                    OutlinedTextField(pin, { pin = it }, label = { Text("服务器公钥固定值（SPKI SHA-256）") }, enabled = editServer, singleLine = true, modifier = Modifier.fillMaxWidth())
                    Text(if (server.authorized) "设备已授权" else "设备尚未授权", color = if (server.authorized) Color(0xFF16833B) else Color(0xFFC62828))
                    if (server.authorizationDetails.isNotBlank()) Text(server.authorizationDetails, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
            item {
                SettingsCard("可信局域网") {
                    Text(lan.currentWifi?.let { "当前 Wi-Fi：${it.name}" } ?: "当前未连接 Wi-Fi")
                    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        Button(onClick = lan::trustCurrentWifi, enabled = lan.currentWifi != null && !lan.trustedCurrent, modifier = Modifier.weight(1f)) { Text("信任当前 Wi-Fi") }
                        OutlinedButton(onClick = { lan.currentWifi?.let { lan.removeTrustedWifi(it.key) } }, enabled = lan.currentWifi != null && lan.trustedCurrent, modifier = Modifier.weight(1f)) { Text("删除当前 Wi-Fi") }
                    }
                    lan.trustedNetworks.forEach { network ->
                        Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                            Text(network.name, modifier = Modifier.weight(1f), maxLines = 1, overflow = TextOverflow.Ellipsis)
                            TextButton(onClick = { lan.removeTrustedWifi(network.key) }) { Text("删除") }
                        }
                    }
                }
            }
            item {
                SettingsCard("Wi-Fi Direct 已知设备") {
                    if (direct.knownDevices.isEmpty()) Text("暂无已知设备", color = MaterialTheme.colorScheme.onSurfaceVariant)
                    direct.knownDevices.forEach { device ->
                        Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                            Text(device.deviceName, modifier = Modifier.weight(1f), maxLines = 1, overflow = TextOverflow.Ellipsis)
                            TextButton(onClick = { direct.removeKnownDevice(device.deviceId) }) { Text("删除") }
                        }
                    }
                }
            }
            item {
                SettingsCard("权限") {
                    Text("附近设备与位置：${if (hasNetworkPermissions) "已允许" else "未允许"}")
                    if (Build.VERSION.SDK_INT <= 32) Text("文件读取：${if (hasStoragePermission) "已允许" else "未允许"}")
                    if (!hasNetworkPermissions || !hasStoragePermission) Button(onClick = onRequestPermissions) { Text("授予所需权限") }
                    Text("Android 10 及以上通过系统文件选择器访问发送文件和收件目录，不会获得整个存储空间的任意访问权。", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
            item { Spacer(Modifier.height(18.dp)) }
        }
    }
}

@Composable
private fun SettingsCard(title: String, content: @Composable ColumnScope.() -> Unit) {
    Card(modifier = Modifier.fillMaxWidth(), shape = RoundedCornerShape(18.dp), colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainerLow)) {
        Column(Modifier.padding(18.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
            Text(title, style = MaterialTheme.typography.titleLarge, fontWeight = FontWeight.Bold)
            content()
        }
    }
}

private fun modeBusy(mode: TransferMode, server: ServerViewModel, lan: LanViewModel, direct: DirectViewModel) = when (mode) {
    TransferMode.Server -> server.busy
    TransferMode.TrustedLan -> lan.busy
    TransferMode.WifiDirect -> direct.busy
}
