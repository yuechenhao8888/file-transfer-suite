package com.tttlab.filetransfer.ui

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.widget.Toast
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.tttlab.filetransfer.core.transport.ConnectionState
import com.tttlab.filetransfer.core.transport.PairConfirmationRequest
import com.tttlab.filetransfer.core.transport.TransferItemStatus
import com.tttlab.filetransfer.core.transport.TransferMode
import com.tttlab.filetransfer.ui.theme.BrandBlue
import com.tttlab.filetransfer.ui.theme.ErrorRed
import com.tttlab.filetransfer.ui.theme.ErrorRedBg
import com.tttlab.filetransfer.ui.theme.InfoBlueBg
import com.tttlab.filetransfer.ui.theme.ReadyGreen
import com.tttlab.filetransfer.ui.theme.ReadyGreenBg
import com.tttlab.filetransfer.ui.theme.SurfaceMuted
import com.tttlab.filetransfer.ui.theme.SurfaceWhite
import com.tttlab.filetransfer.ui.theme.TextPrimary
import com.tttlab.filetransfer.ui.theme.TextSecondary
import com.tttlab.filetransfer.ui.theme.WarnAmber
import com.tttlab.filetransfer.ui.theme.WarnAmberBg
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

@Composable
fun TransferScreen(
    state: AppUiState,
    hasNetworkPermissions: Boolean,
    hasLocalNetworkPermission: Boolean,
    hasWifiDirect: Boolean,
    onBack: () -> Unit,
    onOpenSettings: () -> Unit,
    onSelectTab: (TransferTab) -> Unit,
    onPickFiles: () -> Unit,
    onPickFolder: () -> Unit,
    onSendFiles: () -> Unit,
    onCancelTransfer: () -> Unit,
    onRemovePendingItem: (String) -> Unit,
    onTextDraftChange: (String) -> Unit,
    onSendText: () -> Unit,
    onReconnect: () -> Unit,
    onRequestLocalNetworkPermission: () -> Unit,
    onRespondPair: (String, Boolean) -> Unit
) {
    val context = LocalContext.current
    val modeTitle = when (state.activeMode) {
        TransferMode.Server -> "服务器传输"
        TransferMode.TrustedLan -> "可信局域网"
        TransferMode.WifiDirect -> "Wi-Fi Direct"
        null -> "传输"
    }
    val modeReady = state.activeMode?.let {
        BackgroundLifecyclePolicy.isModeReady(
            mode = it,
            settings = state.settings,
            currentWifi = state.currentWifi,
            hasNetworkPermissions = hasNetworkPermissions,
            hasLocalNetworkPermission = hasLocalNetworkPermission,
            hasWifiDirect = hasWifiDirect
        )
    } ?: false
    val canSend = state.connectionState == ConnectionState.Connected && !state.isTransferring
    val pendingCount = state.fileItems.count { it.isPendingSource }
    val activeOrPendingCount = state.fileItems.count { it.isPendingSource || it.status == TransferItemStatus.Active }
    val shortPillLabel = buildShortStatusLabel(state, modeReady)

    Column(
        modifier = Modifier
            .fillMaxSize()
            .navigationBarsPadding()
            .imePadding()
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(horizontal = 8.dp, vertical = 6.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            TextButton(onClick = onBack) { Text("返回") }
            Text(
                text = modeTitle,
                style = MaterialTheme.typography.titleMedium,
                modifier = Modifier.weight(1f),
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
            Spacer(modifier = Modifier.width(6.dp))
            StatusPill(state.connectionState, shortPillLabel)
            Spacer(modifier = Modifier.width(8.dp))
        }

        if (state.connectionState == ConnectionState.Error || state.connectionState == ConnectionState.Disconnected) {
            val missingLocalNet = state.activeMode == TransferMode.TrustedLan && !hasLocalNetworkPermission
            val reason = if (missingLocalNet) {
                "缺少本地网络权限"
            } else {
                state.statusDetail.takeIf { it.isNotBlank() && it != "未连接" } ?: "连接已断开"
            }
            InlineStatusBanner(
                message = reason,
                actionLabel = when {
                    missingLocalNet -> "去授权"
                    modeReady -> "重新连接"
                    else -> "去设置"
                },
                onAction = when {
                    missingLocalNet -> onRequestLocalNetworkPermission
                    modeReady -> onReconnect
                    else -> onOpenSettings
                }
            )
        }

        state.pendingPairConfirmation?.let { req ->
            PairConfirmationCard(
                request = req,
                onReject = { onRespondPair(req.requestId, false) },
                onAccept = { onRespondPair(req.requestId, true) }
            )
        }

        SegmentedTabBar(
            selectedTab = state.selectedTab,
            fileBadgeCount = activeOrPendingCount,
            unreadTextCount = state.unreadTextCount,
            onSelectTab = onSelectTab,
            modifier = Modifier.padding(horizontal = 16.dp, vertical = 6.dp)
        )

        when (state.selectedTab) {
            TransferTab.Files -> FilesTabContent(
                state = state,
                canSend = canSend,
                pendingCount = pendingCount,
                onPickFiles = onPickFiles,
                onPickFolder = onPickFolder,
                onSendFiles = onSendFiles,
                onCancelTransfer = onCancelTransfer,
                onRemovePendingItem = onRemovePendingItem,
                modifier = Modifier.weight(1f)
            )
            TransferTab.Text -> TextTabContent(
                context = context,
                state = state,
                canSend = canSend,
                onTextDraftChange = onTextDraftChange,
                onSendText = onSendText,
                modifier = Modifier.weight(1f)
            )
        }
    }
}

@Composable
private fun FilesTabContent(
    state: AppUiState,
    canSend: Boolean,
    pendingCount: Int,
    onPickFiles: () -> Unit,
    onPickFolder: () -> Unit,
    onSendFiles: () -> Unit,
    onCancelTransfer: () -> Unit,
    onRemovePendingItem: (String) -> Unit,
    modifier: Modifier = Modifier
) {
    Column(modifier = modifier.fillMaxWidth()) {
        if (state.fileItems.isEmpty()) {
            Box(
                modifier = Modifier
                    .weight(1f)
                    .fillMaxWidth()
                    .padding(horizontal = 32.dp),
                contentAlignment = Alignment.Center
            ) {
                Text(
                    text = "选择文件或文件夹发送，对端发来的内容会自动保存",
                    style = MaterialTheme.typography.bodyMedium,
                    color = TextSecondary,
                    textAlign = TextAlign.Center
                )
            }
        } else {
            LazyColumn(
                modifier = Modifier
                    .weight(1f)
                    .fillMaxWidth(),
                contentPadding = PaddingValues(horizontal = 16.dp, vertical = 6.dp)
            ) {
                items(state.fileItems, key = { it.id }) { item ->
                    CompactFileRow(
                        item = item,
                        canRemove = item.isPendingSource && !state.isTransferring,
                        onRemove = { onRemovePendingItem(item.id) }
                    )
                    HorizontalDivider(color = Color(0xFFE5EAF0))
                }
            }
        }

        Surface(
            color = SurfaceWhite,
            shadowElevation = 4.dp,
            modifier = Modifier.fillMaxWidth()
        ) {
            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(horizontal = 16.dp, vertical = 10.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                state.progress?.let { prog ->
                    if (state.isTransferring || prog.totalBytes > 0L) {
                        val ratio = if (prog.totalBytes > 0L) {
                            (prog.completedBytes.toFloat() / prog.totalBytes.toFloat()).coerceIn(0f, 1f)
                        } else 0f
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(
                                text = "${prog.stage} · ${formatBytes(prog.completedBytes)} / ${formatBytes(prog.totalBytes)}",
                                style = MaterialTheme.typography.bodySmall,
                                color = TextSecondary,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                                modifier = Modifier.weight(1f)
                            )
                            Spacer(modifier = Modifier.width(8.dp))
                            Text(
                                text = if (state.isTransferring && state.speedBytesPerSec > 0L) {
                                    "${formatBytes(state.speedBytesPerSec)}/s"
                                } else {
                                    "${(ratio * 100).toInt()}%"
                                },
                                style = MaterialTheme.typography.bodySmall,
                                fontWeight = FontWeight.Medium,
                                color = BrandBlue
                            )
                        }
                        LinearProgressIndicator(
                            progress = { ratio },
                            modifier = Modifier
                                .fillMaxWidth()
                                .height(4.dp)
                                .clip(RoundedCornerShape(999.dp))
                        )
                    }
                }

                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    OutlinedButton(
                        onClick = onPickFiles,
                        contentPadding = PaddingValues(horizontal = 10.dp, vertical = 10.dp),
                        modifier = Modifier.weight(1f)
                    ) { Text("选文件", maxLines = 1) }
                    OutlinedButton(
                        onClick = onPickFolder,
                        contentPadding = PaddingValues(horizontal = 10.dp, vertical = 10.dp),
                        modifier = Modifier.weight(1f)
                    ) { Text("选文件夹", maxLines = 1) }
                    if (state.isTransferring) {
                        Button(
                            onClick = onCancelTransfer,
                            colors = ButtonDefaults.buttonColors(containerColor = ErrorRed),
                            contentPadding = PaddingValues(horizontal = 10.dp, vertical = 10.dp),
                            modifier = Modifier.weight(1f)
                        ) { Text("取消", maxLines = 1) }
                    } else {
                        Button(
                            onClick = onSendFiles,
                            enabled = canSend && pendingCount > 0,
                            contentPadding = PaddingValues(horizontal = 10.dp, vertical = 10.dp),
                            modifier = Modifier.weight(1f)
                        ) { Text(if (pendingCount > 0) "发送($pendingCount)" else "发送", maxLines = 1) }
                    }
                }
            }
        }
    }
}

@Composable
private fun TextTabContent(
    context: Context,
    state: AppUiState,
    canSend: Boolean,
    onTextDraftChange: (String) -> Unit,
    onSendText: () -> Unit,
    modifier: Modifier = Modifier
) {
    Column(modifier = modifier.fillMaxWidth()) {
        if (state.receivedTexts.isEmpty()) {
            Box(
                modifier = Modifier
                    .weight(1f)
                    .fillMaxWidth(),
                contentAlignment = Alignment.Center
            ) {
                Text(
                    text = "暂无收到的文字",
                    style = MaterialTheme.typography.bodyMedium,
                    color = TextSecondary
                )
            }
        } else {
            LazyColumn(
                modifier = Modifier
                    .weight(1f)
                    .fillMaxWidth(),
                contentPadding = PaddingValues(horizontal = 16.dp, vertical = 8.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                items(state.receivedTexts, key = { it.id }) { msg ->
                    Card(
                        colors = CardDefaults.cardColors(containerColor = SurfaceWhite),
                        shape = RoundedCornerShape(12.dp),
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Column(
                            modifier = Modifier.padding(horizontal = 12.dp, vertical = 10.dp),
                            verticalArrangement = Arrangement.spacedBy(4.dp)
                        ) {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Text(
                                    text = "${msg.senderName} · ${formatTime(msg.receivedAtEpochMs)}",
                                    style = MaterialTheme.typography.bodySmall,
                                    color = TextSecondary,
                                    modifier = Modifier.weight(1f),
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                                TextButton(
                                    onClick = { copyToClipboard(context, msg.text) },
                                    contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp),
                                    modifier = Modifier.height(28.dp)
                                ) {
                                    Text("复制", style = MaterialTheme.typography.labelSmall)
                                }
                            }
                            SelectionContainer {
                                Text(
                                    text = msg.text,
                                    style = MaterialTheme.typography.bodyMedium
                                )
                            }
                        }
                    }
                }
            }
        }

        Surface(
            color = SurfaceWhite,
            shadowElevation = 4.dp,
            modifier = Modifier.fillMaxWidth()
        ) {
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(horizontal = 12.dp, vertical = 8.dp),
                verticalAlignment = Alignment.Bottom,
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                OutlinedTextField(
                    value = state.textDraft,
                    onValueChange = onTextDraftChange,
                    placeholder = { Text("输入文字") },
                    minLines = 1,
                    maxLines = 4,
                    singleLine = false,
                    modifier = Modifier.weight(1f)
                )
                Button(
                    onClick = onSendText,
                    enabled = canSend && state.textDraft.isNotBlank(),
                    contentPadding = PaddingValues(horizontal = 16.dp, vertical = 14.dp)
                ) {
                    Text("发送")
                }
            }
        }
    }
}

@Composable
private fun CompactFileRow(
    item: UiFileItem,
    canRemove: Boolean,
    onRemove: () -> Unit
) {
    val (statusLabel, statusColor) = when (item.status) {
        TransferItemStatus.Pending -> "待发送" to TextSecondary
        TransferItemStatus.Active -> "传输中" to BrandBlue
        TransferItemStatus.Completed -> "已完成" to ReadyGreen
        TransferItemStatus.Failed -> "已失败" to ErrorRed
        TransferItemStatus.Cancelled -> "已取消" to WarnAmber
    }
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(vertical = 8.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        Column(modifier = Modifier.weight(1f)) {
            Text(
                text = item.name,
                style = MaterialTheme.typography.bodyMedium,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text(
                    text = item.sizeBytes?.let(::formatBytes) ?: "文件夹",
                    style = MaterialTheme.typography.bodySmall,
                    color = TextSecondary
                )
                Text(
                    text = " · $statusLabel",
                    style = MaterialTheme.typography.bodySmall,
                    color = statusColor
                )
            }
        }
        if (canRemove) {
            TextButton(
                onClick = onRemove,
                contentPadding = PaddingValues(horizontal = 8.dp, vertical = 4.dp)
            ) {
                Text("移除", style = MaterialTheme.typography.bodySmall, color = TextSecondary)
            }
        }
    }
}

@Composable
private fun SegmentedTabBar(
    selectedTab: TransferTab,
    fileBadgeCount: Int,
    unreadTextCount: Int,
    onSelectTab: (TransferTab) -> Unit,
    modifier: Modifier = Modifier
) {
    Row(
        modifier = modifier
            .fillMaxWidth()
            .background(SurfaceMuted, RoundedCornerShape(10.dp))
            .padding(3.dp),
        horizontalArrangement = Arrangement.spacedBy(3.dp)
    ) {
        SegmentItem(
            label = if (fileBadgeCount > 0) "文件 ($fileBadgeCount)" else "文件",
            selected = selectedTab == TransferTab.Files,
            badgeCount = 0,
            onClick = { onSelectTab(TransferTab.Files) },
            modifier = Modifier.weight(1f)
        )
        SegmentItem(
            label = "文字",
            selected = selectedTab == TransferTab.Text,
            badgeCount = if (selectedTab != TransferTab.Text) unreadTextCount else 0,
            onClick = { onSelectTab(TransferTab.Text) },
            modifier = Modifier.weight(1f)
        )
    }
}

@Composable
private fun SegmentItem(
    label: String,
    selected: Boolean,
    badgeCount: Int,
    onClick: () -> Unit,
    modifier: Modifier = Modifier
) {
    Surface(
        shape = RoundedCornerShape(8.dp),
        color = if (selected) SurfaceWhite else Color.Transparent,
        shadowElevation = if (selected) 1.dp else 0.dp,
        modifier = modifier.clickable(onClick = onClick)
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(vertical = 8.dp),
            horizontalArrangement = Arrangement.Center,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Text(
                text = label,
                style = MaterialTheme.typography.labelLarge,
                color = if (selected) TextPrimary else TextSecondary,
                fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Medium
            )
            if (badgeCount > 0) {
                Spacer(modifier = Modifier.width(6.dp))
                Box(
                    modifier = Modifier
                        .size(18.dp)
                        .background(ErrorRed, CircleShape),
                    contentAlignment = Alignment.Center
                ) {
                    Text(
                        text = if (badgeCount > 9) "9+" else badgeCount.toString(),
                        color = SurfaceWhite,
                        fontSize = 10.sp,
                        fontWeight = FontWeight.Bold
                    )
                }
            }
        }
    }
}

@Composable
private fun InlineStatusBanner(
    message: String,
    actionLabel: String,
    onAction: () -> Unit
) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(horizontal = 16.dp, vertical = 4.dp)
            .background(ErrorRedBg, RoundedCornerShape(10.dp))
            .padding(horizontal = 12.dp, vertical = 6.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        Text(
            text = message,
            style = MaterialTheme.typography.bodySmall,
            color = ErrorRed,
            maxLines = 2,
            overflow = TextOverflow.Ellipsis,
            modifier = Modifier.weight(1f)
        )
        TextButton(
            onClick = onAction,
            contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp)
        ) {
            Text(actionLabel, color = ErrorRed, fontWeight = FontWeight.SemiBold)
        }
    }
}

@Composable
private fun PairConfirmationCard(
    request: PairConfirmationRequest,
    onReject: () -> Unit,
    onAccept: () -> Unit
) {
    Card(
        colors = CardDefaults.cardColors(containerColor = SurfaceWhite),
        shape = RoundedCornerShape(14.dp),
        modifier = Modifier
            .fillMaxWidth()
            .padding(horizontal = 16.dp, vertical = 6.dp)
    ) {
        Column(
            modifier = Modifier.padding(14.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp)
        ) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text("确认新设备", style = MaterialTheme.typography.titleMedium, modifier = Modifier.weight(1f))
                Text(
                    text = request.peerDeviceName,
                    style = MaterialTheme.typography.bodySmall,
                    color = TextSecondary,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
            }
            Text(
                text = "指纹 ${request.shortFingerprint}",
                style = MaterialTheme.typography.bodySmall,
                fontFamily = FontFamily.Monospace,
                color = TextSecondary
            )
            Box(
                modifier = Modifier
                    .fillMaxWidth()
                    .background(InfoBlueBg, RoundedCornerShape(10.dp))
                    .padding(vertical = 10.dp),
                contentAlignment = Alignment.Center
            ) {
                Text(
                    text = request.confirmationCode,
                    fontSize = 26.sp,
                    fontWeight = FontWeight.Bold,
                    fontFamily = FontFamily.Monospace,
                    letterSpacing = 4.sp,
                    color = BrandBlue
                )
            }
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                OutlinedButton(
                    onClick = onReject,
                    modifier = Modifier.weight(1f)
                ) {
                    Text("拒绝", color = ErrorRed)
                }
                Button(
                    onClick = onAccept,
                    modifier = Modifier.weight(1f)
                ) {
                    Text("确认信任")
                }
            }
        }
    }
}

private fun buildShortStatusLabel(state: AppUiState, modeReady: Boolean): String = when (state.connectionState) {
    ConnectionState.Connected -> {
        val peerName = state.connectedPeer?.deviceName?.take(10)
        if (!peerName.isNullOrBlank()) "已连接 · $peerName" else "已连接"
    }
    ConnectionState.Transferring -> "传输中"
    ConnectionState.Connecting -> "连接中"
    ConnectionState.WaitingForPeer -> "等待对端"
    ConnectionState.AwaitingPairConfirmation -> "配对确认"
    ConnectionState.Disconnected -> "已断开"
    ConnectionState.Error -> if (modeReady) "已断开" else "未就绪"
}

@Composable
private fun StatusPill(state: ConnectionState, label: String) {
    val (bg, fg) = when (state) {
        ConnectionState.Connected -> ReadyGreenBg to ReadyGreen
        ConnectionState.Transferring, ConnectionState.Connecting -> InfoBlueBg to BrandBlue
        ConnectionState.WaitingForPeer, ConnectionState.AwaitingPairConfirmation -> WarnAmberBg to WarnAmber
        ConnectionState.Error -> ErrorRedBg to ErrorRed
        ConnectionState.Disconnected -> SurfaceMuted to TextSecondary
    }
    Box(
        modifier = Modifier
            .background(bg, RoundedCornerShape(999.dp))
            .padding(horizontal = 10.dp, vertical = 4.dp)
    ) {
        Text(
            text = label,
            style = MaterialTheme.typography.labelSmall,
            color = fg,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis
        )
    }
}

private fun formatBytes(bytes: Long): String {
    if (bytes < 1024L) return "$bytes B"
    val kb = bytes / 1024.0
    if (kb < 1024.0) return String.format(Locale.US, "%.1f KB", kb)
    val mb = kb / 1024.0
    if (mb < 1024.0) return String.format(Locale.US, "%.1f MB", mb)
    val gb = mb / 1024.0
    return String.format(Locale.US, "%.2f GB", gb)
}

private fun formatTime(epochMs: Long): String =
    SimpleDateFormat("HH:mm:ss", Locale.getDefault()).format(Date(epochMs))

private fun copyToClipboard(context: Context, text: String) {
    val copied = runCatching {
        val clipboard = checkNotNull(context.getSystemService(ClipboardManager::class.java))
        clipboard.setPrimaryClip(ClipData.newPlainText("text", text))
    }.isSuccess
    val message = if (copied) "已复制" else "文字过长超出系统剪贴板上限，请长按分段选中复制"
    Toast.makeText(context, message, if (copied) Toast.LENGTH_SHORT else Toast.LENGTH_LONG).show()
}
