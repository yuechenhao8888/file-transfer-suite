package com.tttlab.filetransfer.ui

import android.Manifest
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.location.LocationManager
import android.net.Uri
import android.os.Build
import androidx.core.content.ContextCompat
import androidx.compose.foundation.BorderStroke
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
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.tttlab.filetransfer.ui.theme.BorderSoft
import com.tttlab.filetransfer.ui.theme.BrandBlue
import com.tttlab.filetransfer.ui.theme.ErrorRed
import com.tttlab.filetransfer.ui.theme.InfoBlueBg
import com.tttlab.filetransfer.ui.theme.ReadyGreen
import com.tttlab.filetransfer.ui.theme.SurfaceWhite
import com.tttlab.filetransfer.ui.theme.TextPrimary
import com.tttlab.filetransfer.ui.theme.TextSecondary
import kotlinx.coroutines.delay

@Composable
fun SettingsScreen(
    state: AppUiState,
    hasNetworkPermissions: Boolean,
    hasLocalNetworkPermission: Boolean,
    hasStoragePermission: Boolean,
    onBack: () -> Unit,
    onSaveAll: (String, String, String) -> Boolean,
    onPickInbox: () -> Unit,
    onStartEnrollment: (String, String, String) -> Unit,
    onCancelEnrollment: () -> Unit,
    onClearServerAuth: () -> Unit,
    onTrustCurrentWifi: () -> Unit,
    onRemoveTrustedWifi: (String) -> Unit,
    onRemoveTrustedLanPeer: (String) -> Unit,
    onRemoveDirectDevice: (String) -> Unit,
    onRequestPermissions: () -> Unit,
    onRequestLocalNetworkPermission: () -> Unit,
    identityFingerprint: String?,
    modifier: Modifier = Modifier
) {
    var deviceNameInput by remember(state.settings.deviceName) { mutableStateOf(state.settings.deviceName) }
    var serverUrlInput by remember(state.settings.server.serverUrl) { mutableStateOf(state.settings.server.serverUrl) }
    var serverSpkiInput by remember(state.settings.server.serverSpkiSha256) { mutableStateOf(state.settings.server.serverSpkiSha256) }
    val isAuthorized = state.settings.server.isAuthorized
    var editingServer by remember(isAuthorized) { mutableStateOf(!isAuthorized) }

    val hasUnsavedChanges = deviceNameInput != state.settings.deviceName ||
        serverUrlInput != state.settings.server.serverUrl ||
        serverSpkiInput != state.settings.server.serverSpkiSha256

    Column(modifier = modifier.fillMaxSize()) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(horizontal = 8.dp, vertical = 8.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            TextButton(onClick = onBack) { Text("返回") }
            Text(
                text = "设置",
                style = MaterialTheme.typography.titleLarge,
                modifier = Modifier.weight(1f)
            )
            Button(
                onClick = {
                    if (onSaveAll(deviceNameInput, serverUrlInput, serverSpkiInput) && isAuthorized) {
                        editingServer = false
                    }
                },
                enabled = hasUnsavedChanges,
                contentPadding = PaddingValues(horizontal = 16.dp, vertical = 6.dp),
                modifier = Modifier.padding(end = 8.dp)
            ) {
                Text("保存")
            }
        }

        LazyColumn(
            modifier = Modifier
                .weight(1f)
                .fillMaxWidth(),
            contentPadding = PaddingValues(start = 16.dp, top = 6.dp, end = 16.dp, bottom = 16.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            item {
                SectionCard(title = "通用") {
                    OutlinedTextField(
                        value = deviceNameInput,
                        onValueChange = { deviceNameInput = it },
                        label = { Text("设备名称") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                    HorizontalDivider()
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Column(modifier = Modifier.weight(1f)) {
                            Text("收件目录", style = MaterialTheme.typography.bodyMedium)
                            Text(
                                text = state.settings.inboxDisplayName ?: "未选择",
                                style = MaterialTheme.typography.bodySmall,
                                color = TextSecondary
                            )
                        }
                        OutlinedButton(onClick = onPickInbox) {
                            Text(if (state.settings.hasInbox) "更换" else "选择")
                        }
                    }
                }
            }

            item {
                SectionCard(
                    title = "服务器",
                    headerAction = if (isAuthorized) {
                        {
                            TextButton(
                                onClick = { editingServer = !editingServer },
                                contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp)
                            ) {
                                Text(if (editingServer) "锁定" else "修改")
                            }
                        }
                    } else null
                ) {
                    OutlinedTextField(
                        value = serverUrlInput,
                        onValueChange = { serverUrlInput = it },
                        label = { Text("服务器地址（HTTPS）") },
                        enabled = !isAuthorized || editingServer,
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                    OutlinedTextField(
                        value = serverSpkiInput,
                        onValueChange = { serverSpkiInput = it },
                        label = { Text("服务器证书指纹") },
                        enabled = !isAuthorized || editingServer,
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )

                    if (isAuthorized) {
                        Text(
                            text = "已授权 · ${state.settings.server.deviceId.orEmpty().take(12).uppercase()}",
                            style = MaterialTheme.typography.bodySmall,
                            color = ReadyGreen,
                            fontFamily = FontFamily.Monospace
                        )
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            if (state.enrollmentBusy) {
                                OutlinedButton(
                                    onClick = onCancelEnrollment,
                                    modifier = Modifier.weight(1f)
                                ) { Text("取消申请") }
                            } else {
                                OutlinedButton(
                                    onClick = { onStartEnrollment(serverUrlInput, serverSpkiInput, deviceNameInput) },
                                    modifier = Modifier.weight(1f)
                                ) { Text("重新申请") }
                            }
                            TextButton(onClick = onClearServerAuth) {
                                Text("清除授权", color = ErrorRed)
                            }
                        }
                    } else {
                        if (state.enrollmentBusy) {
                            OutlinedButton(
                                onClick = onCancelEnrollment,
                                modifier = Modifier.fillMaxWidth()
                            ) { Text("取消申请") }
                        } else {
                            Button(
                                onClick = { onStartEnrollment(serverUrlInput, serverSpkiInput, deviceNameInput) },
                                modifier = Modifier.fillMaxWidth()
                            ) { Text("申请授权") }
                        }
                    }

                    state.enrollment?.let { enr ->
                        HorizontalDivider()
                        Text("核对码：${enr.comparisonCode}", style = MaterialTheme.typography.titleMedium, color = BrandBlue, fontFamily = FontFamily.Monospace)
                        Text("申请编号：${enr.enrollmentId}", style = MaterialTheme.typography.bodySmall, fontFamily = FontFamily.Monospace, color = TextSecondary)
                        Text("设备指纹：${enr.publicKeyFingerprint.take(16).uppercase()}", style = MaterialTheme.typography.bodySmall, fontFamily = FontFamily.Monospace, color = TextSecondary)
                    }

                    state.enrollmentStatus?.let {
                        Text(it, style = MaterialTheme.typography.bodySmall, color = TextSecondary)
                    }
                }
            }

            item {
                SectionCard(title = "可信局域网") {
                    val context = LocalContext.current
                    val current = state.currentWifi
                    val isCurrentTrusted = current != null && state.settings.trustedNetworks.any { it.key == current.key }
                    val fineLocationGranted =
                        ContextCompat.checkSelfPermission(context, Manifest.permission.ACCESS_FINE_LOCATION) == PackageManager.PERMISSION_GRANTED
                    val locationEnabled =
                        runCatching { context.getSystemService(LocationManager::class.java)?.isLocationEnabled == true }.getOrDefault(false)
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Column(modifier = Modifier.weight(1f)) {
                            Text("当前 Wi-Fi", style = MaterialTheme.typography.bodyMedium)
                            Text(
                                text = current?.displayName ?: "未连接 Wi-Fi",
                                style = MaterialTheme.typography.bodySmall,
                                color = TextSecondary
                            )
                        }
                        if (current != null) {
                            if (isCurrentTrusted) {
                                Text(
                                    text = "已信任",
                                    style = MaterialTheme.typography.labelLarge,
                                    color = ReadyGreen,
                                    fontWeight = FontWeight.Medium
                                )
                            } else {
                                Button(onClick = onTrustCurrentWifi) {
                                    Text("信任")
                                }
                            }
                        }
                    }

                    if (current != null && !current.hasSsid) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(
                                text = if (!fineLocationGranted) {
                                    "缺少精确位置权限，无法读取 Wi-Fi 名称"
                                } else if (!locationEnabled) {
                                    "请开启系统位置信息以读取 Wi-Fi 名称"
                                } else {
                                    "暂未获取到 Wi-Fi 名称，已按网关识别"
                                },
                                style = MaterialTheme.typography.bodySmall,
                                color = TextSecondary,
                                modifier = Modifier.weight(1f)
                            )
                            if (!fineLocationGranted) {
                                OutlinedButton(onClick = onRequestPermissions) {
                                    Text("授权")
                                }
                            }
                        }
                    }

                    if (!hasLocalNetworkPermission) {
                        HorizontalDivider()
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(
                                text = "缺少本地网络权限",
                                style = MaterialTheme.typography.bodySmall,
                                color = ErrorRed,
                                modifier = Modifier.weight(1f)
                            )
                            OutlinedButton(onClick = onRequestLocalNetworkPermission) {
                                Text("授权")
                            }
                        }
                    }

                    if (state.settings.trustedNetworks.isNotEmpty()) {
                        HorizontalDivider()
                        Text("已信任 Wi-Fi", style = MaterialTheme.typography.bodySmall, fontWeight = FontWeight.Medium, color = TextSecondary)
                        state.settings.trustedNetworks.forEach { net ->
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Text(net.displayName, style = MaterialTheme.typography.bodyMedium, modifier = Modifier.weight(1f))
                                TextButton(
                                    onClick = { onRemoveTrustedWifi(net.key) },
                                    contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp)
                                ) {
                                    Text("移除", color = ErrorRed)
                                }
                            }
                        }
                    }

                    if (state.settings.trustedLanPeers.isNotEmpty()) {
                        HorizontalDivider()
                        Text("已信任设备", style = MaterialTheme.typography.bodySmall, fontWeight = FontWeight.Medium, color = TextSecondary)
                        state.settings.trustedLanPeers.forEach { peer ->
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(peer.deviceName, style = MaterialTheme.typography.bodyMedium)
                                    Text(peer.deviceId.take(12).uppercase(), style = MaterialTheme.typography.bodySmall, fontFamily = FontFamily.Monospace, color = TextSecondary)
                                }
                                TextButton(
                                    onClick = { onRemoveTrustedLanPeer(peer.deviceId) },
                                    contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp)
                                ) {
                                    Text("删除", color = ErrorRed)
                                }
                            }
                        }
                    }
                }
            }

            item {
                SectionCard(title = "Wi-Fi Direct") {
                    if (state.settings.directKnownDevices.isEmpty()) {
                        Text("暂无已知设备", style = MaterialTheme.typography.bodySmall, color = TextSecondary)
                    } else {
                        state.settings.directKnownDevices.forEach { dev ->
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(dev.deviceName, style = MaterialTheme.typography.bodyMedium)
                                    Text(dev.deviceId.take(12).uppercase(), style = MaterialTheme.typography.bodySmall, fontFamily = FontFamily.Monospace, color = TextSecondary)
                                }
                                TextButton(
                                    onClick = { onRemoveDirectDevice(dev.deviceId) },
                                    contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp)
                                ) {
                                    Text("删除", color = ErrorRed)
                                }
                            }
                        }
                    }

                    if (!hasNetworkPermissions || !hasStoragePermission) {
                        HorizontalDivider()
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(
                                text = "缺少运行时权限",
                                style = MaterialTheme.typography.bodySmall,
                                color = ErrorRed,
                                modifier = Modifier.weight(1f)
                            )
                            OutlinedButton(onClick = onRequestPermissions) {
                                Text("授权")
                            }
                        }
                    }
                }
            }

            identityFingerprint?.let { fp ->
                item {
                    Spacer(modifier = Modifier.height(2.dp))
                    Text(
                        text = "本机指纹：$fp",
                        style = MaterialTheme.typography.bodySmall,
                        fontFamily = FontFamily.Monospace,
                        color = TextSecondary,
                        modifier = Modifier.padding(horizontal = 4.dp)
                    )
                }
            }

            item {
                AboutSectionCard()
            }
        }
    }
}

private const val ABOUT_APP_NAME = "文件传输"
private const val ABOUT_APP_SUMMARY = "支持服务器、局域网与直连的跨设备文件及文字传输工具。"
private const val ABOUT_APPS_URL = "https://apps.tttlab.com"
private const val ABOUT_WEB_URL = "https://www.tttlab.com"
private const val ABOUT_EMAIL = "contact@tttlab.com"
private const val ABOUT_COPYRIGHT = "© 2026 TTT Lab"

internal fun formatAboutVersion(versionName: String?): String {
    val clean = versionName?.trim().orEmpty()
    if (clean.isEmpty()) return ""
    return if (clean.startsWith("v", ignoreCase = true)) clean else "v$clean"
}

internal fun displayAboutUrl(url: String): String {
    val trimmed = url.trim()
    val stripped = when {
        trimmed.startsWith("https://", ignoreCase = true) -> trimmed.substring("https://".length)
        trimmed.startsWith("http://", ignoreCase = true) -> trimmed.substring("http://".length)
        else -> trimmed
    }
    return stripped.trimEnd('/')
}

@Composable
private fun AboutSectionCard() {
    val context = LocalContext.current
    val versionText = remember(context) {
        val raw = runCatching {
            val info = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                context.packageManager.getPackageInfo(
                    context.packageName,
                    PackageManager.PackageInfoFlags.of(0)
                )
            } else {
                @Suppress("DEPRECATION")
                context.packageManager.getPackageInfo(context.packageName, 0)
            }
            info.versionName
        }.getOrNull().orEmpty().ifBlank { "2.1" }
        formatAboutVersion(raw)
    }
    var emailCopied by remember { mutableStateOf(false) }

    LaunchedEffect(emailCopied) {
        if (emailCopied) {
            delay(1500)
            emailCopied = false
        }
    }

    SectionCard(title = "关于本软件") {
        Row(
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(8.dp)
        ) {
            Text(
                text = ABOUT_APP_NAME,
                style = MaterialTheme.typography.titleMedium,
                fontWeight = FontWeight.Bold,
                color = TextPrimary
            )
            if (versionText.isNotEmpty()) {
                Surface(
                    color = InfoBlueBg,
                    shape = RoundedCornerShape(6.dp),
                    border = BorderStroke(1.dp, BrandBlue.copy(alpha = 0.28f))
                ) {
                    Text(
                        text = versionText,
                        style = MaterialTheme.typography.labelMedium,
                        fontWeight = FontWeight.SemiBold,
                        color = BrandBlue,
                        modifier = Modifier.padding(horizontal = 8.dp, vertical = 2.dp)
                    )
                }
            }
        }

        Text(
            text = ABOUT_APP_SUMMARY,
            style = MaterialTheme.typography.bodySmall,
            color = TextSecondary
        )

        HorizontalDivider()

        AboutInfoRow(label = "软件发布") {
            Text(
                text = "${displayAboutUrl(ABOUT_APPS_URL)} ↗",
                style = MaterialTheme.typography.bodyMedium,
                fontWeight = FontWeight.SemiBold,
                color = BrandBlue,
                modifier = Modifier
                    .clip(RoundedCornerShape(6.dp))
                    .clickable { openExternalUrl(context, ABOUT_APPS_URL) }
                    .padding(vertical = 2.dp)
            )
        }

        AboutInfoRow(label = "在线工具") {
            Text(
                text = "${displayAboutUrl(ABOUT_WEB_URL)} ↗",
                style = MaterialTheme.typography.bodyMedium,
                fontWeight = FontWeight.SemiBold,
                color = BrandBlue,
                modifier = Modifier
                    .clip(RoundedCornerShape(6.dp))
                    .clickable { openExternalUrl(context, ABOUT_WEB_URL) }
                    .padding(vertical = 2.dp)
            )
        }

        AboutInfoRow(
            label = "联系邮箱",
            trailing = {
                Surface(
                    color = if (emailCopied) InfoBlueBg else SurfaceWhite,
                    shape = RoundedCornerShape(6.dp),
                    border = BorderStroke(
                        1.dp,
                        if (emailCopied) BrandBlue.copy(alpha = 0.45f) else BorderSoft
                    ),
                    modifier = Modifier
                        .clip(RoundedCornerShape(6.dp))
                        .clickable {
                            val clipboard = context.getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
                            if (clipboard != null) {
                                clipboard.setPrimaryClip(ClipData.newPlainText("email", ABOUT_EMAIL))
                                emailCopied = true
                            }
                        }
                ) {
                    Text(
                        text = if (emailCopied) "已复制" else "复制",
                        style = MaterialTheme.typography.labelMedium,
                        fontWeight = if (emailCopied) FontWeight.SemiBold else FontWeight.Medium,
                        color = if (emailCopied) BrandBlue else TextSecondary,
                        modifier = Modifier.padding(horizontal = 10.dp, vertical = 4.dp)
                    )
                }
            }
        ) {
            SelectionContainer {
                Text(
                    text = ABOUT_EMAIL,
                    style = MaterialTheme.typography.bodyMedium,
                    fontFamily = FontFamily.Monospace,
                    color = TextPrimary
                )
            }
        }

        HorizontalDivider()

        Text(
            text = ABOUT_COPYRIGHT,
            style = MaterialTheme.typography.bodySmall,
            color = TextSecondary
        )
    }
}

@Composable
private fun AboutInfoRow(
    label: String,
    trailing: (@Composable () -> Unit)? = null,
    content: @Composable () -> Unit
) {
    Row(
        modifier = Modifier.fillMaxWidth(),
        verticalAlignment = Alignment.CenterVertically
    ) {
        Text(
            text = label,
            style = MaterialTheme.typography.bodySmall,
            color = TextSecondary,
            modifier = Modifier.width(68.dp)
        )
        Column(modifier = Modifier.weight(1f)) {
            content()
        }
        if (trailing != null) {
            Spacer(modifier = Modifier.width(8.dp))
            trailing()
        }
    }
}

private fun openExternalUrl(context: Context, url: String) {
    val parsed = Uri.parse(url)
    val scheme = parsed.scheme?.lowercase()
    if (scheme != "https" && scheme != "http") return
    runCatching {
        context.startActivity(
            Intent(Intent.ACTION_VIEW, parsed).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        )
    }
}

@Composable
private fun SectionCard(
    title: String,
    headerAction: (@Composable () -> Unit)? = null,
    content: @Composable () -> Unit
) {
    Card(
        colors = CardDefaults.cardColors(containerColor = SurfaceWhite),
        shape = RoundedCornerShape(16.dp),
        modifier = Modifier.fillMaxWidth()
    ) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .padding(14.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp)
        ) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(title, style = MaterialTheme.typography.titleMedium, modifier = Modifier.weight(1f))
                headerAction?.invoke()
            }
            content()
        }
    }
}
