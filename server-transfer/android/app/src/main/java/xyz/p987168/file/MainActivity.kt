package xyz.p987168.file

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import xyz.p987168.file.core.TransferListItem
import xyz.p987168.file.ui.theme.ServerFileTransferTheme

class MainActivity : ComponentActivity() {
    private val model by viewModels<MainViewModel>()
    override fun onCreate(savedInstanceState: Bundle?) { super.onCreate(savedInstanceState); enableEdgeToEdge(); handleShare(intent); setContent { ServerFileTransferTheme(dynamicColor = false) { TransferApp(model) } } }
    override fun onNewIntent(intent: Intent) { super.onNewIntent(intent); setIntent(intent); handleShare(intent) }
    override fun onStop() { if (!isChangingConfigurations) model.disconnectForBackground(); super.onStop() }
    private fun handleShare(intent: Intent?) {
        val shared = intent ?: return
        if (shared.action !in setOf(Intent.ACTION_SEND, Intent.ACTION_SEND_MULTIPLE)) return
        shared.getStringExtra(Intent.EXTRA_TEXT)?.takeIf(String::isNotBlank)?.let { model.messageText = it }
        val uris = if (shared.action == Intent.ACTION_SEND_MULTIPLE) shared.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri::class.java).orEmpty() else listOfNotNull(shared.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java))
        if (uris.isNotEmpty()) model.addSources(uris)
    }
}

@Composable
private fun TransferApp(model: MainViewModel) {
    var tab by remember { mutableIntStateOf(0) }
    model.trafficConfirmation?.let { confirmation ->
        AlertDialog(
            onDismissRequest = model::rejectTraffic,
            title = { Text("流量消耗确认") },
            text = { Text("当前网络按流量计费，本次${confirmation.direction}预计消耗约 ${formatSize(confirmation.bytes)} 流量。是否继续？") },
            confirmButton = { Button(onClick = model::confirmTraffic) { Text("继续") } },
            dismissButton = { TextButton(onClick = model::rejectTraffic) { Text("取消") } }
        )
    }
    Scaffold(
        topBar = { Surface(shadowElevation = 2.dp) { Row(Modifier.fillMaxWidth().statusBarsPadding().padding(horizontal = 20.dp, vertical = 15.dp), verticalAlignment = Alignment.CenterVertically) { Text("文件传输", fontSize = 25.sp, fontWeight = FontWeight.Bold, modifier = Modifier.weight(1f)); StatusBadge(if (model.authorized) "已授权" else "未授权", model.authorized) } } },
        bottomBar = { Surface(tonalElevation = 3.dp) { Column(Modifier.navigationBarsPadding().padding(14.dp)) { Row(verticalAlignment = Alignment.CenterVertically) { Text(model.status, maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.weight(1f)); Text(model.speedText, color = MaterialTheme.colorScheme.primary, fontWeight = FontWeight.Bold) }; LinearProgressIndicator(progress = { (model.progress / 100.0).toFloat() }, modifier = Modifier.fillMaxWidth().padding(top = 8.dp)) } } }
    ) { padding ->
        Column(Modifier.fillMaxSize().padding(padding)) {
            Surface(color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = .55f)) {
                Row(Modifier.fillMaxWidth().padding(horizontal = 18.dp, vertical = 8.dp), verticalAlignment = Alignment.CenterVertically) {
                    Text(model.connectionSummary, modifier = Modifier.weight(1f), fontWeight = FontWeight.Medium)
                    if (model.connected) OutlinedButton(onClick = model::toggleConnection) { Text("断开") }
                    else Button(onClick = model::toggleConnection, enabled = model.ready && !model.busy) { Text("连接") }
                }
            }
            TabRow(selectedTabIndex = tab) { listOf("传输", "授权与设置").forEachIndexed { index, title -> Tab(selected = tab == index, onClick = { tab = index }, text = { Text(title) }) } }
            if (tab == 0) TransferPage(model) else AuthorizationAndSettingsPage(model)
        }
    }
}

@Composable
private fun TransferPage(model: MainViewModel) {
    val context = androidx.compose.ui.platform.LocalContext.current
    val files = rememberLauncherForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { model.addSources(it) }
    val folder = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { it?.let { uri -> model.addSources(listOf(uri)) } }
    Column(Modifier.fillMaxSize().padding(14.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            OutlinedTextField(value = model.messageText, onValueChange = { model.messageText = it }, singleLine = true, label = { Text(if (model.receivedText) "收到的文字" else "发送文字") }, modifier = Modifier.weight(1f))
            Button(onClick = { model.useMessage { text -> (context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager).setPrimaryClip(ClipData.newPlainText("收到的文字", text)) } }, enabled = model.canUseMessage, modifier = Modifier.padding(start = 8.dp).height(56.dp)) { Text(if (model.receivedText) "剪切" else "发送") }
        }
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) { OutlinedButton(onClick = { files.launch(arrayOf("*/*")) }, enabled = model.canEditSelection) { Text("选择文件") }; OutlinedButton(onClick = { folder.launch(null) }, enabled = model.canEditSelection) { Text("选择文件夹") }; TextButton(onClick = model::clearItems, enabled = model.canEditSelection) { Text("清空") } }
        Surface(modifier = Modifier.weight(1f).fillMaxWidth(), shape = RoundedCornerShape(10.dp), border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant)) {
            if (model.items.isEmpty()) Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { Text("选择要发送的文件或文件夹", color = MaterialTheme.colorScheme.onSurfaceVariant) }
            else LazyColumn(contentPadding = PaddingValues(vertical = 5.dp)) { items(model.items, key = { "${it.path}-${it.uri}" }) { FileRow(it) } }
        }
        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End) { if (model.busy) OutlinedButton(onClick = model::cancel) { Text("取消传输") } else Button(onClick = model::requestSendFiles, enabled = model.canSendFiles) { Text("开始发送") } }
    }
}

@Composable
private fun FileRow(item: TransferListItem) {
    Row(Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 9.dp), verticalAlignment = Alignment.CenterVertically) {
        Column(Modifier.weight(1f)) { Text(item.name, fontWeight = FontWeight.Medium, maxLines = 1, overflow = TextOverflow.Ellipsis); Text(item.path, fontSize = 12.sp, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 1, overflow = TextOverflow.Ellipsis) }
        Text(item.size?.let(::formatSize) ?: "文件夹", fontSize = 12.sp, modifier = Modifier.padding(horizontal = 10.dp)); Text(item.status, color = MaterialTheme.colorScheme.primary, fontSize = 12.sp, fontWeight = FontWeight.SemiBold)
    }
    HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
}

@Composable
private fun AuthorizationAndSettingsPage(model: MainViewModel) {
    var server by remember(model.settings) { mutableStateOf(model.settings.serverUrl) }; var pin by remember(model.settings) { mutableStateOf(model.settings.serverSpkiSha256) }; var name by remember(model.settings) { mutableStateOf(model.settings.deviceName) }
    val inbox = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { it?.let(model::setInbox) }
    LazyColumn(Modifier.fillMaxSize(), contentPadding = PaddingValues(18.dp), verticalArrangement = Arrangement.spacedBy(11.dp)) {
        item { Row(verticalAlignment = Alignment.CenterVertically) { Text("设备授权", fontSize = 19.sp, fontWeight = FontWeight.Bold, modifier = Modifier.weight(1f)); Button(onClick = model::requestAuthorization, enabled = !model.busy && !model.authorized) { Text("申请授权") } } }
        item { Surface(Modifier.fillMaxWidth(), shape = RoundedCornerShape(10.dp), color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = .45f)) { Text(model.authorizationDetails, modifier = Modifier.padding(16.dp), lineHeight = 23.sp) } }
        item { HorizontalDivider(modifier = Modifier.padding(vertical = 5.dp)) }
        item { Text("接收文件夹", fontSize = 19.sp, fontWeight = FontWeight.Bold) }
        item { Surface(Modifier.fillMaxWidth(), shape = RoundedCornerShape(10.dp), color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = .45f)) { Column(Modifier.padding(16.dp)) { Text("当前文件夹", fontSize = 12.sp, color = MaterialTheme.colorScheme.onSurfaceVariant); Text(model.inboxDisplayName, fontWeight = FontWeight.Medium, modifier = Modifier.padding(top = 3.dp)) } } }
        item { OutlinedButton(onClick = { inbox.launch(null) }, modifier = Modifier.fillMaxWidth()) { Text(if (model.settings.inboxTreeUri == null) "选择接收文件夹" else "更改接收文件夹") } }
        item { HorizontalDivider(modifier = Modifier.padding(vertical = 5.dp)) }
        item { Text("连接设置", fontSize = 19.sp, fontWeight = FontWeight.Bold) }
        item { OutlinedTextField(server, { server = it }, label = { Text("服务器地址") }, singleLine = true, modifier = Modifier.fillMaxWidth()) }
        item { OutlinedTextField(pin, { pin = it }, label = { Text("服务器 TLS SPKI SHA-256") }, singleLine = true, modifier = Modifier.fillMaxWidth()) }
        item { OutlinedTextField(name, { name = it }, label = { Text("设备名称") }, singleLine = true, modifier = Modifier.fillMaxWidth()) }
        item { Button(onClick = { model.saveSettings(server, pin, name) }, enabled = !model.busy, modifier = Modifier.fillMaxWidth()) { Text("保存设置") } }
    }
}

@Composable private fun StatusBadge(text: String, good: Boolean) { Text(text, color = if (good) Color(0xFF126B3A) else MaterialTheme.colorScheme.error, modifier = Modifier.background(if (good) Color(0xFFE0F3E7) else MaterialTheme.colorScheme.errorContainer, RoundedCornerShape(20.dp)).padding(horizontal = 12.dp, vertical = 6.dp), fontWeight = FontWeight.SemiBold) }
private fun formatSize(bytes: Long): String = when { bytes >= 1024L*1024*1024 -> "%.2f GB".format(bytes/1024.0/1024/1024); bytes >= 1024L*1024 -> "%.1f MB".format(bytes/1024.0/1024); bytes >= 1024 -> "%.1f KB".format(bytes/1024.0); else -> "$bytes B" }
