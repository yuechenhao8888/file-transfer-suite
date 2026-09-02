package xyz.v987168.myapplication

import android.Manifest
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.core.content.IntentCompat
import xyz.v987168.myapplication.core.TransferListItem
import xyz.v987168.myapplication.ui.theme.WifiFTTheme

class MainActivity : ComponentActivity() {
    private val viewModel by viewModels<MainViewModel>()
    private val permissionLauncher = registerForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) { }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        requestWifiPermissions()
        handleShare(intent)
        setContent { WifiFTTheme(dynamicColor = false) { Surface(Modifier.fillMaxSize(), color = Color.White) { MainScreen(viewModel) } } }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleShare(intent)
    }

    override fun onStop() {
        viewModel.disconnectForBackground()
        super.onStop()
    }

    private fun requestWifiPermissions() {
        val permissions = buildList {
            add(Manifest.permission.ACCESS_FINE_LOCATION)
            if (Build.VERSION.SDK_INT >= 33) add(Manifest.permission.NEARBY_WIFI_DEVICES)
        }.filter { checkSelfPermission(it) != PackageManager.PERMISSION_GRANTED }
        if (permissions.isNotEmpty()) permissionLauncher.launch(permissions.toTypedArray())
    }

    private fun handleShare(intent: Intent?) {
        val shareIntent = intent ?: return
        if (shareIntent.action !in setOf(Intent.ACTION_SEND, Intent.ACTION_SEND_MULTIPLE)) return
        val uris = if (shareIntent.action == Intent.ACTION_SEND_MULTIPLE) IntentCompat.getParcelableArrayListExtra(shareIntent, Intent.EXTRA_STREAM, Uri::class.java).orEmpty()
        else listOfNotNull(IntentCompat.getParcelableExtra(shareIntent, Intent.EXTRA_STREAM, Uri::class.java))
        if (uris.isNotEmpty()) viewModel.addSources(uris)
    }
}

@Composable
private fun MainScreen(viewModel: MainViewModel) {
    var tab by rememberSaveable { mutableIntStateOf(0) }
    val filePicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { viewModel.addSources(it) }
    val folderPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { it?.let { uri -> viewModel.addSources(listOf(uri)) } }
    val inboxPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { it?.let(viewModel::setInbox) }
    val clipboard = LocalContext.current.getSystemService(ClipboardManager::class.java)

    viewModel.pairPrompt?.let { prompt ->
        AlertDialog(
            onDismissRequest = viewModel::rejectPair,
            title = { Text("确认首次配对") },
            text = {
                Column(horizontalAlignment = Alignment.CenterHorizontally, modifier = Modifier.fillMaxWidth()) {
                    Text("请确认另一台设备显示相同号码：${prompt.deviceName}", textAlign = TextAlign.Center)
                    Spacer(Modifier.height(16.dp))
                    Text(prompt.code, fontSize = 34.sp, fontWeight = FontWeight.Bold, letterSpacing = 4.sp)
                }
            },
            confirmButton = { Button(onClick = viewModel::confirmPair) { Text("号码相同，确认") } },
            dismissButton = { TextButton(onClick = viewModel::rejectPair) { Text("取消") } }
        )
    }

    Column(Modifier.fillMaxSize().systemBarsPadding()) {
        Column(Modifier.padding(horizontal = 20.dp, vertical = 14.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text("Wi-Fi Direct 传输", fontSize = 24.sp, fontWeight = FontWeight.SemiBold, color = Color(0xFF202124), modifier = Modifier.weight(1f))
                StatusBadge(if (viewModel.paired) "设备已连接" else if (viewModel.connected) "正在组网" else "未连接", viewModel.paired)
            }
            Spacer(Modifier.height(14.dp))
            Row(Modifier.fillMaxWidth().background(Color(0xFFF4F6F9), RoundedCornerShape(12.dp)).padding(horizontal = 14.dp, vertical = 10.dp), verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text(viewModel.connectionSummary, color = Color(0xFF334155), fontSize = 16.sp)
                    Text("${viewModel.networkStatus} · ${viewModel.status}", color = Color(0xFF64748B), fontSize = 13.sp, maxLines = 1, overflow = TextOverflow.Ellipsis)
                }
                Text(viewModel.speedText, color = Color(0xFF0B67B2), fontWeight = FontWeight.SemiBold, modifier = Modifier.padding(horizontal = 12.dp))
                Button(onClick = viewModel::toggleConnection, colors = ButtonDefaults.buttonColors(containerColor = if (viewModel.connected) Color(0xFF64748B) else Color(0xFF0B67B2))) {
                    Text(if (viewModel.connected) "断开" else "连接")
                }
            }
        }
        TabRow(selectedTabIndex = tab, containerColor = Color.White, contentColor = Color(0xFF0B67B2)) {
            Tab(tab == 0, { tab = 0 }, text = { Text("传输") })
            Tab(tab == 1, { tab = 1 }, text = { Text("设备与设置") })
        }
        if (tab == 0) TransferPage(viewModel, { filePicker.launch(arrayOf("*/*")) }, { folderPicker.launch(null) }, clipboard)
        else SettingsPage(viewModel, { inboxPicker.launch(null) })
    }
}

@Composable
private fun StatusBadge(text: String, ready: Boolean) {
    Text(text, color = if (ready) Color(0xFF237A48) else Color(0xFF64748B), fontSize = 13.sp, modifier = Modifier.background(if (ready) Color(0xFFE8F5ED) else Color(0xFFF2F4F7), RoundedCornerShape(50)).padding(horizontal = 12.dp, vertical = 6.dp))
}

@Composable
private fun TransferPage(viewModel: MainViewModel, chooseFiles: () -> Unit, chooseFolder: () -> Unit, clipboard: ClipboardManager) {
    Column(Modifier.fillMaxSize().padding(20.dp)) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            OutlinedTextField(value = viewModel.messageText, onValueChange = viewModel::editMessage, modifier = Modifier.weight(1f), enabled = !viewModel.busy, singleLine = true, label = { Text(if (viewModel.receivedText) "收到的文字" else "发送文字") })
            Spacer(Modifier.width(10.dp))
            Button(onClick = { viewModel.useMessage { clipboard.setPrimaryClip(ClipData.newPlainText("Wi-Fi Direct 文字", it)) } }, enabled = viewModel.canUseMessage, colors = ButtonDefaults.buttonColors(containerColor = Color(0xFF0B67B2))) {
                Text(if (viewModel.receivedText) "复制" else "发送")
            }
        }
        Spacer(Modifier.height(18.dp))
        Row(verticalAlignment = Alignment.CenterVertically) {
            Text("待传输内容", fontSize = 18.sp, fontWeight = FontWeight.Medium, color = Color(0xFF202124), modifier = Modifier.weight(1f))
            TextButton(onClick = chooseFiles, enabled = viewModel.canEditSelection) { Text("选择文件") }
            TextButton(onClick = chooseFolder, enabled = viewModel.canEditSelection) { Text("选择文件夹") }
            TextButton(onClick = viewModel::clearItems, enabled = viewModel.canEditSelection && viewModel.items.isNotEmpty()) { Text("清空") }
        }
        if (viewModel.items.isEmpty()) Box(Modifier.weight(1f).fillMaxWidth(), contentAlignment = Alignment.Center) { Text("选择文件或文件夹后即可发送", color = Color(0xFF94A3B8)) }
        else LazyColumn(Modifier.weight(1f).fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(8.dp)) { items(viewModel.items, key = { "${it.path}:${it.uri}" }) { TransferRow(it) } }
        LinearProgressIndicator(progress = { (viewModel.progress / 100.0).toFloat() }, modifier = Modifier.fillMaxWidth().height(5.dp), color = Color(0xFF0B67B2), trackColor = Color(0xFFE8EDF3))
        Spacer(Modifier.height(12.dp))
        Button(onClick = if (viewModel.busy) viewModel::cancel else viewModel::requestSendFiles, enabled = viewModel.busy || viewModel.canSendFiles, modifier = Modifier.fillMaxWidth().height(48.dp), colors = ButtonDefaults.buttonColors(containerColor = if (viewModel.busy) Color(0xFF64748B) else Color(0xFF0B67B2))) {
            Text(if (viewModel.busy) "取消传输" else "发送所选内容")
        }
    }
}

@Composable
private fun TransferRow(item: TransferListItem) {
    Row(Modifier.fillMaxWidth().background(Color(0xFFF7F8FA), RoundedCornerShape(10.dp)).padding(12.dp), verticalAlignment = Alignment.CenterVertically) {
        Text(if (item.isDirectory) "文件夹" else "文件", color = Color(0xFF0B67B2), fontSize = 13.sp, modifier = Modifier.width(48.dp))
        Column(Modifier.weight(1f)) {
            Text(item.name, color = Color(0xFF202124), maxLines = 1, overflow = TextOverflow.Ellipsis)
            item.size?.let { Text(formatSize(it), color = Color(0xFF94A3B8), fontSize = 12.sp) }
        }
        Text(item.status, color = Color(0xFF64748B), fontSize = 13.sp)
    }
}

@Composable
private fun SettingsPage(viewModel: MainViewModel, chooseInbox: () -> Unit) {
    var deviceName by remember(viewModel.settings.deviceName) { mutableStateOf(viewModel.settings.deviceName) }
    LazyColumn(Modifier.fillMaxSize().padding(20.dp), verticalArrangement = Arrangement.spacedBy(18.dp)) {
        item {
            SettingCard("接收位置") {
                Text(viewModel.inboxDisplayName, color = Color(0xFF334155))
                Spacer(Modifier.height(10.dp))
                OutlinedButton(onClick = chooseInbox, enabled = !viewModel.busy) { Text("选择接收文件夹") }
            }
        }
        item {
            SettingCard("已配对设备") {
                if (viewModel.knownDevices.isEmpty()) Text("首次连接时双方确认一次六位号码", color = Color(0xFF94A3B8))
                viewModel.knownDevices.forEach { device ->
                    Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                        Text(device.deviceName, modifier = Modifier.weight(1f), color = Color(0xFF334155), maxLines = 1, overflow = TextOverflow.Ellipsis)
                        TextButton(onClick = { viewModel.removeKnownDevice(device.deviceId) }, enabled = !viewModel.busy) { Text("删除", color = Color(0xFFB42318)) }
                    }
                }
            }
        }
        item {
            SettingCard("设备名称") {
                OutlinedTextField(value = deviceName, onValueChange = { deviceName = it }, singleLine = true, modifier = Modifier.fillMaxWidth())
                Spacer(Modifier.height(10.dp))
                Button(onClick = { viewModel.saveDeviceName(deviceName) }, enabled = deviceName.trim().isNotEmpty() && deviceName.trim() != viewModel.settings.deviceName && !viewModel.busy, colors = ButtonDefaults.buttonColors(containerColor = Color(0xFF0B67B2))) { Text("保存设备名称") }
            }
        }
        item { SettingCard("连接规则") { Text("点击连接后持续寻找同一软件；无设备时创建非持久临时 Wi-Fi。进入后台会立即断开，应用关闭后不会保留热点。", color = Color(0xFF64748B), fontSize = 13.sp) } }
    }
}

@Composable
private fun SettingCard(title: String, content: @Composable ColumnScope.() -> Unit) {
    Column(Modifier.fillMaxWidth().background(Color(0xFFF7F8FA), RoundedCornerShape(12.dp)).padding(16.dp)) {
        Text(title, fontSize = 17.sp, fontWeight = FontWeight.Medium, color = Color(0xFF202124))
        Spacer(Modifier.height(12.dp))
        content()
    }
}

private fun formatSize(bytes: Long): String = when {
    bytes >= 1024L * 1024 * 1024 -> "%.2f GB".format(bytes / 1024.0 / 1024 / 1024)
    bytes >= 1024L * 1024 -> "%.1f MB".format(bytes / 1024.0 / 1024)
    bytes >= 1024L -> "%.1f KB".format(bytes / 1024.0)
    else -> "$bytes B"
}
