package com.tttlab.filetransfer.ui

import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.tttlab.filetransfer.R
import com.tttlab.filetransfer.core.transport.TransferMode
import com.tttlab.filetransfer.ui.theme.BrandBlue
import com.tttlab.filetransfer.ui.theme.ErrorRed
import com.tttlab.filetransfer.ui.theme.InfoBlueBg
import com.tttlab.filetransfer.ui.theme.ReadyGreen
import com.tttlab.filetransfer.ui.theme.SurfaceWhite
import com.tttlab.filetransfer.ui.theme.TextSecondary
import com.tttlab.filetransfer.ui.theme.WarnAmber
import com.tttlab.filetransfer.ui.theme.WarnAmberBg

@Composable
fun HomeScreen(
    state: AppUiState,
    hasNetworkPermissions: Boolean,
    hasLocalNetworkPermission: Boolean,
    hasWifiDirect: Boolean,
    onPickInbox: () -> Unit,
    onOpenSettings: () -> Unit,
    onRequestPermissions: () -> Unit,
    onRequestLocalNetworkPermission: () -> Unit,
    onSelectMode: (TransferMode) -> Unit,
    onClearPendingShare: () -> Unit,
    modifier: Modifier = Modifier
) {
    val hasInbox = state.settings.hasInbox
    val serverConfigured = state.settings.server.hasEndpointConfig
    val serverAuthorized = state.settings.server.isAuthorized
    val serverReady = serverConfigured && serverAuthorized
    val serverStatus = when {
        !serverConfigured -> "未配置服务器" to WarnAmber
        !serverAuthorized -> "设备未授权" to WarnAmber
        else -> "已就绪" to ReadyGreen
    }

    val lanTrusted = state.currentWifi != null && state.settings.trustedNetworks.any { it.key == state.currentWifi.key }
    val lanReady = hasLocalNetworkPermission && lanTrusted
    val lanStatus = when {
        !hasLocalNetworkPermission -> "缺少本地网络权限" to WarnAmber
        state.currentWifi == null -> "未连接 Wi-Fi" to ErrorRed
        !lanTrusted -> "当前 Wi-Fi 未信任" to WarnAmber
        else -> "已就绪" to ReadyGreen
    }

    val directReady = hasWifiDirect && hasNetworkPermissions
    val directStatus = when {
        !hasWifiDirect -> "设备不支持" to TextSecondary
        !hasNetworkPermissions -> "缺少所需权限" to WarnAmber
        else -> "Wi-Fi Direct 可用" to ReadyGreen
    }

    Column(
        modifier = modifier
            .fillMaxSize()
            .padding(horizontal = 16.dp, vertical = 14.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Image(
                painter = painterResource(id = R.drawable.logo),
                contentDescription = null,
                modifier = Modifier
                    .size(34.dp)
                    .clip(RoundedCornerShape(8.dp))
            )
            Spacer(modifier = Modifier.width(10.dp))
            Text(
                text = "文件传输",
                style = MaterialTheme.typography.titleLarge,
                modifier = Modifier.weight(1f)
            )
            TextButton(onClick = onOpenSettings) {
                Text("设置")
            }
        }

        if (!hasInbox) {
            Card(
                colors = CardDefaults.cardColors(containerColor = WarnAmberBg),
                shape = RoundedCornerShape(12.dp),
                modifier = Modifier.fillMaxWidth()
            ) {
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(horizontal = 14.dp, vertical = 8.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Text(
                        text = "未设置收件目录",
                        style = MaterialTheme.typography.bodyMedium,
                        color = WarnAmber,
                        fontWeight = FontWeight.Medium,
                        modifier = Modifier.weight(1f)
                    )
                    TextButton(onClick = onPickInbox) {
                        Text("去选择", color = WarnAmber, fontWeight = FontWeight.SemiBold)
                    }
                }
            }
        }

        if (state.pendingSharedUris.isNotEmpty() || !state.pendingSharedText.isNullOrBlank()) {
            Card(
                colors = CardDefaults.cardColors(containerColor = InfoBlueBg),
                shape = RoundedCornerShape(12.dp),
                modifier = Modifier.fillMaxWidth()
            ) {
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(horizontal = 14.dp, vertical = 8.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    val label = if (state.pendingSharedUris.isNotEmpty()) {
                        "已附加 ${state.pendingSharedUris.size} 个待分享项目"
                    } else {
                        "已附加待分享文字"
                    }
                    Text(
                        text = label,
                        style = MaterialTheme.typography.bodyMedium,
                        color = BrandBlue,
                        modifier = Modifier.weight(1f)
                    )
                    TextButton(onClick = onClearPendingShare) {
                        Text("清除")
                    }
                }
            }
        }

        ModeCard(
            title = "服务器传输",
            subtitle = "跨网络与移动数据可用",
            statusText = serverStatus.first,
            statusColor = serverStatus.second,
            actionLabel = if (serverReady) "进入" else "去设置",
            primaryAction = serverReady,
            enabled = true,
            onAction = {
                if (serverReady) onSelectMode(TransferMode.Server) else onOpenSettings()
            }
        )

        ModeCard(
            title = "可信局域网",
            subtitle = "同一可信 Wi-Fi 直连",
            statusText = lanStatus.first,
            statusColor = lanStatus.second,
            actionLabel = when {
                !hasLocalNetworkPermission -> "去授权"
                lanReady -> "进入"
                else -> "去设置"
            },
            primaryAction = lanReady,
            enabled = true,
            onAction = {
                when {
                    !hasLocalNetworkPermission -> onRequestLocalNetworkPermission()
                    lanReady -> onSelectMode(TransferMode.TrustedLan)
                    else -> onOpenSettings()
                }
            }
        )

        ModeCard(
            title = "Wi-Fi Direct",
            subtitle = "无路由器点对点直连",
            statusText = directStatus.first,
            statusColor = directStatus.second,
            actionLabel = when {
                !hasWifiDirect -> "不支持"
                !hasNetworkPermissions -> "去授权"
                else -> "进入"
            },
            primaryAction = directReady,
            enabled = hasWifiDirect,
            onAction = {
                when {
                    directReady -> onSelectMode(TransferMode.WifiDirect)
                    !hasNetworkPermissions -> onRequestPermissions()
                }
            }
        )
    }
}

@Composable
private fun ModeCard(
    title: String,
    subtitle: String,
    statusText: String,
    statusColor: Color,
    actionLabel: String,
    primaryAction: Boolean,
    enabled: Boolean,
    onAction: () -> Unit
) {
    Surface(
        shape = RoundedCornerShape(16.dp),
        color = SurfaceWhite,
        tonalElevation = 0.dp,
        shadowElevation = 1.dp,
        modifier = Modifier.fillMaxWidth()
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(horizontal = 16.dp, vertical = 16.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = title,
                    style = MaterialTheme.typography.titleMedium
                )
                Spacer(modifier = Modifier.height(3.dp))
                Text(
                    text = subtitle,
                    style = MaterialTheme.typography.bodySmall,
                    color = TextSecondary
                )
                Spacer(modifier = Modifier.height(5.dp))
                Text(
                    text = statusText,
                    style = MaterialTheme.typography.labelSmall,
                    color = statusColor,
                    fontWeight = FontWeight.Medium
                )
            }
            Spacer(modifier = Modifier.width(12.dp))
            if (primaryAction) {
                Button(
                    onClick = onAction,
                    enabled = enabled,
                    shape = RoundedCornerShape(999.dp),
                    contentPadding = PaddingValues(horizontal = 18.dp, vertical = 8.dp)
                ) {
                    Text(actionLabel)
                }
            } else {
                OutlinedButton(
                    onClick = onAction,
                    enabled = enabled,
                    shape = RoundedCornerShape(999.dp),
                    contentPadding = PaddingValues(horizontal = 14.dp, vertical = 8.dp)
                ) {
                    Text(actionLabel)
                }
            }
        }
    }
}
