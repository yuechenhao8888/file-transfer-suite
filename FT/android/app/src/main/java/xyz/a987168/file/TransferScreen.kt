@file:OptIn(androidx.compose.material3.ExperimentalMaterial3Api::class)

package xyz.a987168.file

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.provider.DocumentsContract
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import xyz.p987168.file.MainViewModel as ServerViewModel
import xyz.q987168.myapplication.MainViewModel as LanViewModel
import xyz.v987168.myapplication.MainViewModel as DirectViewModel

private data class DisplayItem(val name: String, val location: String, val size: Long?, val status: String, val uri: Uri?, val incoming: Boolean)

@Composable
fun TransferScreen(mode: TransferMode, server: ServerViewModel, lan: LanViewModel, direct: DirectViewModel, onBack: () -> Unit) {
    val context = LocalContext.current
    val files = rememberLauncherForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { uris -> addSources(mode, uris, server, lan, direct) }
    val folder = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri -> uri?.let { addSources(mode, listOf(it), server, lan, direct) } }
    val localName = when (mode) {
        TransferMode.Server -> server.settings.deviceName
        TransferMode.TrustedLan -> lan.settings.deviceName
        TransferMode.WifiDirect -> direct.settings.deviceName
    }
    val summary = when (mode) {
        TransferMode.Server -> server.connectionSummary
        TransferMode.TrustedLan -> lan.connectionSummary
        TransferMode.WifiDirect -> direct.connectionSummary
    }
    val status = when (mode) {
        TransferMode.Server -> server.status
        TransferMode.TrustedLan -> lan.status
        TransferMode.WifiDirect -> direct.status
    }
    val connected = when (mode) {
        TransferMode.Server -> server.connected
        TransferMode.TrustedLan -> lan.connected
        TransferMode.WifiDirect -> direct.connected
    }
    val busy = when (mode) {
        TransferMode.Server -> server.busy
        TransferMode.TrustedLan -> lan.busy
        TransferMode.WifiDirect -> direct.busy
    }
    val progress = when (mode) {
        TransferMode.Server -> server.progress
        TransferMode.TrustedLan -> lan.progress
        TransferMode.WifiDirect -> direct.progress
    }.toFloat().coerceIn(0f, 1f)
    val speed = when (mode) {
        TransferMode.Server -> server.speedText
        TransferMode.TrustedLan -> lan.speedText
        TransferMode.WifiDirect -> direct.speedText
    }
    val inbox = when (mode) {
        TransferMode.Server -> server.inboxDisplayName
        TransferMode.TrustedLan -> lan.inboxDisplayName
        TransferMode.WifiDirect -> direct.inboxDisplayName
    }
    val inboxUri = when (mode) {
        TransferMode.Server -> server.settings.inboxTreeUri
        TransferMode.TrustedLan -> lan.settings.inboxTreeUri
        TransferMode.WifiDirect -> direct.settings.inboxTreeUri
    }
    val displayItems = when (mode) {
        TransferMode.Server -> server.items.map { DisplayItem(it.name, it.uri?.toString() ?: "$inbox/${it.path}", it.size, it.status, it.uri, it.uri == null) }
        TransferMode.TrustedLan -> lan.items.map { DisplayItem(it.name, it.uri?.toString() ?: "$inbox/${it.path}", it.size, it.status, it.uri, it.uri == null) }
        TransferMode.WifiDirect -> direct.items.map { DisplayItem(it.name, it.uri?.toString() ?: "$inbox/${it.path}", it.size, it.status, it.uri, it.uri == null) }
    }
    val message = when (mode) {
        TransferMode.Server -> server.messageText
        TransferMode.TrustedLan -> lan.messageText
        TransferMode.WifiDirect -> direct.messageText
    }
    val receivedText = when (mode) {
        TransferMode.Server -> server.receivedText
        TransferMode.TrustedLan -> lan.receivedText
        TransferMode.WifiDirect -> direct.receivedText
    }
    val title = when (mode) {
        TransferMode.Server -> "服务器传输"
        TransferMode.TrustedLan -> "可信局域网传输"
        TransferMode.WifiDirect -> "Wi-Fi Direct 传输"
    }
    LaunchedEffect(server.trafficConfirmation) {
        server.trafficConfirmation?.takeIf { it.bytes <= 50L * 1024 * 1024 }?.let { server.confirmTraffic() }
    }
    server.trafficConfirmation?.takeIf { it.bytes > 50L * 1024 * 1024 }?.let { confirmation ->
        AlertDialog(
            onDismissRequest = server::rejectTraffic,
            title = { Text("使用移动数据") },
            text = { Text("这次${confirmation.direction}约 ${formatSize(confirmation.bytes)}，将使用计费网络。是否继续？") },
            confirmButton = { Button(onClick = server::confirmTraffic) { Text("继续") } },
            dismissButton = { TextButton(onClick = server::rejectTraffic) { Text("取消") } }
        )
    }
    direct.pairPrompt?.let { prompt ->
        AlertDialog(
            onDismissRequest = direct::rejectPair,
            title = { Text("确认连接设备") },
            text = { Text("对端：${prompt.deviceName}\n请核对双方显示的验证码：${prompt.code}") },
            confirmButton = { Button(onClick = direct::confirmPair) { Text("一致，连接") } },
            dismissButton = { TextButton(onClick = direct::rejectPair) { Text("拒绝") } }
        )
    }
    Scaffold(
        topBar = {
            TopAppBar(
                title = { Column { Text(title, fontWeight = FontWeight.Bold); Text("本机：$localName · ${peerText(mode, summary, connected)}", style = MaterialTheme.typography.bodySmall, maxLines = 1, overflow = TextOverflow.Ellipsis) } },
                navigationIcon = { TextButton(onClick = onBack, enabled = !busy) { Text("返回") } },
                actions = {
                    Button(
                        onClick = { if (!connected) toggle(mode, server, lan, direct) },
                        colors = ButtonDefaults.buttonColors(containerColor = if (connected) Color(0xFF16833B) else Color(0xFFC62828)),
                        contentPadding = PaddingValues(horizontal = 12.dp, vertical = 0.dp),
                        modifier = Modifier.padding(end = 8.dp)
                    ) { Text(if (connected) "已连接" else "重新连接", maxLines = 1, softWrap = false) }
                }
            )
        }
    ) { padding ->
        Column(Modifier.fillMaxSize().padding(padding).padding(horizontal = 14.dp)) {
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
                OutlinedTextField(
                    value = message,
                    onValueChange = { editMessage(mode, it, server, lan, direct) },
                    modifier = Modifier.weight(1f),
                    label = { Text(if (receivedText) "收到的文字" else "发送文字") },
                    minLines = 1,
                    maxLines = 3
                )
                Button(onClick = {
                    useMessage(mode, server, lan, direct) { value ->
                        val clipboard = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
                        clipboard.setPrimaryClip(ClipData.newPlainText("收到的文字", value))
                    }
                }, enabled = canUseMessage(mode, server, lan, direct)) { Text(if (receivedText) "复制" else "发送") }
            }
            Spacer(Modifier.height(10.dp))
            Card(modifier = Modifier.weight(1f).fillMaxWidth(), shape = RoundedCornerShape(16.dp), colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainerLow)) {
                if (displayItems.isEmpty()) {
                    Column(Modifier.fillMaxSize(), horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.Center) {
                        Text("尚未选择或接收文件", color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                } else {
                    LazyColumn(Modifier.fillMaxSize()) {
                        items(displayItems, key = { "${it.location}:${it.name}" }) { item ->
                            Column(Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 11.dp)) {
                                Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                                    Text(item.name, fontWeight = FontWeight.SemiBold, modifier = Modifier.weight(1f), maxLines = 1, overflow = TextOverflow.Ellipsis)
                                    Text(item.size?.let(::formatSize) ?: "文件夹", style = MaterialTheme.typography.bodySmall)
                                }
                                Text(
                                    item.location,
                                    color = MaterialTheme.colorScheme.primary,
                                    style = MaterialTheme.typography.bodySmall,
                                    maxLines = 2,
                                    overflow = TextOverflow.Ellipsis,
                                    modifier = Modifier.clickable { if (item.incoming) openLocation(context, inboxUri) else openSourcePicker(context, item.uri) }
                                )
                                Text(item.status, color = MaterialTheme.colorScheme.onSurfaceVariant, style = MaterialTheme.typography.bodySmall)
                            }
                        }
                    }
                }
            }
            Spacer(Modifier.height(10.dp))
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(7.dp)) {
                CompactActionButton("选择文件", !busy, Modifier.weight(1f)) { files.launch(arrayOf("*/*")) }
                CompactActionButton("选择文件夹", !busy, Modifier.weight(1f)) { folder.launch(null) }
                CompactActionButton("清空", !busy && displayItems.isNotEmpty(), Modifier.weight(1f)) { clearItems(mode, server, lan, direct) }
            }
            Spacer(Modifier.height(7.dp))
            Button(
                onClick = { if (busy) cancel(mode, server, lan, direct) else sendFiles(mode, server, lan, direct) },
                enabled = busy || canSend(mode, server, lan, direct),
                colors = if (busy) ButtonDefaults.buttonColors(containerColor = MaterialTheme.colorScheme.error) else ButtonDefaults.buttonColors(),
                modifier = Modifier.fillMaxWidth()
            ) { Text(if (busy) "中断传输" else "开始发送", maxLines = 1, softWrap = false) }
            Spacer(Modifier.height(8.dp))
            Row(Modifier.fillMaxWidth()) {
                Text(displayStatus(mode, status, direct.networkStatus), modifier = Modifier.weight(1f), maxLines = 2, overflow = TextOverflow.Ellipsis)
                Text(speed, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            LinearProgressIndicator(progress = { progress }, modifier = Modifier.fillMaxWidth().padding(vertical = 10.dp))
        }
    }
}

@Composable
private fun CompactActionButton(text: String, enabled: Boolean, modifier: Modifier, onClick: () -> Unit) {
    OutlinedButton(
        onClick = onClick,
        enabled = enabled,
        modifier = modifier,
        contentPadding = PaddingValues(horizontal = 3.dp, vertical = 0.dp)
    ) {
        Text(text, fontSize = 14.sp, maxLines = 1, softWrap = false)
    }
}

private fun peerText(mode: TransferMode, summary: String, connected: Boolean): String {
    if (!connected) return "对端未连接"
    val normalized = summary.replace("已连接设备：", "").replace("已连接：", "").trim()
    if (normalized.isBlank() || normalized in setOf("未连接", "尚未连接设备", "正在发现设备", "正在寻找附近设备")) return "对端正在发现"
    if (mode == TransferMode.Server) {
        val names = normalized.split('、').filter(String::isNotBlank)
        return if (names.size > 1) "对端：${names.last()}" else "对端正在匹配"
    }
    return "对端：$normalized"
}

private fun displayStatus(mode: TransferMode, status: String, networkStatus: String): String = when {
    mode == TransferMode.WifiDirect && status.contains("点击连接") -> networkStatus
    else -> status
}

private fun openLocation(context: Context, value: String?) {
    val intent = Intent(Intent.ACTION_OPEN_DOCUMENT_TREE)
    value?.let { runCatching { intent.putExtra(DocumentsContract.EXTRA_INITIAL_URI, Uri.parse(it)) } }
    runCatching { context.startActivity(intent) }
}

private fun openSourcePicker(context: Context, uri: Uri?) {
    val intent = Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE).setType("*/*")
    uri?.let { intent.putExtra(DocumentsContract.EXTRA_INITIAL_URI, it) }
    runCatching { context.startActivity(intent) }
}

private fun formatSize(bytes: Long): String = when {
    bytes >= 1024L * 1024 * 1024 -> "%.2f GB".format(bytes / 1024.0 / 1024 / 1024)
    bytes >= 1024L * 1024 -> "%.1f MB".format(bytes / 1024.0 / 1024)
    bytes >= 1024 -> "%.1f KB".format(bytes / 1024.0)
    else -> "$bytes B"
}

private fun addSources(mode: TransferMode, uris: List<Uri>, server: ServerViewModel, lan: LanViewModel, direct: DirectViewModel) = when (mode) { TransferMode.Server -> server.addSources(uris); TransferMode.TrustedLan -> lan.addSources(uris); TransferMode.WifiDirect -> direct.addSources(uris) }
private fun editMessage(mode: TransferMode, value: String, server: ServerViewModel, lan: LanViewModel, direct: DirectViewModel) = when (mode) { TransferMode.Server -> server.messageText = value; TransferMode.TrustedLan -> lan.messageText = value; TransferMode.WifiDirect -> direct.editMessage(value) }
private fun useMessage(mode: TransferMode, server: ServerViewModel, lan: LanViewModel, direct: DirectViewModel, copied: (String) -> Unit) = when (mode) { TransferMode.Server -> server.useMessage(copied); TransferMode.TrustedLan -> lan.useMessage(copied); TransferMode.WifiDirect -> direct.useMessage(copied) }
private fun canUseMessage(mode: TransferMode, server: ServerViewModel, lan: LanViewModel, direct: DirectViewModel) = when (mode) { TransferMode.Server -> server.canUseMessage; TransferMode.TrustedLan -> lan.canUseMessage; TransferMode.WifiDirect -> direct.canUseMessage }
private fun clearItems(mode: TransferMode, server: ServerViewModel, lan: LanViewModel, direct: DirectViewModel) = when (mode) { TransferMode.Server -> server.clearItems(); TransferMode.TrustedLan -> lan.clearItems(); TransferMode.WifiDirect -> direct.clearItems() }
private fun sendFiles(mode: TransferMode, server: ServerViewModel, lan: LanViewModel, direct: DirectViewModel) = when (mode) { TransferMode.Server -> server.requestSendFiles(); TransferMode.TrustedLan -> lan.requestSendFiles(); TransferMode.WifiDirect -> direct.requestSendFiles() }
private fun canSend(mode: TransferMode, server: ServerViewModel, lan: LanViewModel, direct: DirectViewModel) = when (mode) { TransferMode.Server -> server.canSendFiles; TransferMode.TrustedLan -> lan.canSendFiles; TransferMode.WifiDirect -> direct.canSendFiles }
private fun cancel(mode: TransferMode, server: ServerViewModel, lan: LanViewModel, direct: DirectViewModel) = when (mode) { TransferMode.Server -> server.cancel(); TransferMode.TrustedLan -> lan.cancel(); TransferMode.WifiDirect -> direct.cancel() }
private fun toggle(mode: TransferMode, server: ServerViewModel, lan: LanViewModel, direct: DirectViewModel) = when (mode) { TransferMode.Server -> server.toggleConnection(); TransferMode.TrustedLan -> lan.toggleConnection(); TransferMode.WifiDirect -> direct.toggleConnection() }
