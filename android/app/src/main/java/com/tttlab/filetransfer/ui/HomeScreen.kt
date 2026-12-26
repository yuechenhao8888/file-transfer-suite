package com.tttlab.filetransfer.ui

import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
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
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.pluralStringResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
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
    chinese: Boolean,
    onToggleLanguage: () -> Unit,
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
        !serverConfigured -> stringResource(R.string.server_missing) to WarnAmber
        !serverAuthorized -> stringResource(R.string.not_authorized) to WarnAmber
        else -> stringResource(R.string.ready) to ReadyGreen
    }

    val lanTrusted = state.currentWifi != null && state.settings.trustedNetworks.any { it.key == state.currentWifi.key }
    val lanReady = hasLocalNetworkPermission && lanTrusted
    val lanStatus = when {
        !hasLocalNetworkPermission -> stringResource(R.string.local_permission) to WarnAmber
        state.currentWifi == null -> stringResource(R.string.no_wifi) to ErrorRed
        !lanTrusted -> stringResource(R.string.untrusted_wifi) to WarnAmber
        else -> stringResource(R.string.ready) to ReadyGreen
    }

    val directReady = hasWifiDirect && hasNetworkPermissions
    val directStatus = when {
        !hasWifiDirect -> stringResource(R.string.unsupported_device) to TextSecondary
        !hasNetworkPermissions -> stringResource(R.string.permissions_needed) to WarnAmber
        else -> stringResource(R.string.direct_available) to ReadyGreen
    }

    Column(
        modifier = modifier
            .fillMaxSize()
            .padding(horizontal = 16.dp, vertical = 14.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        BoxWithConstraints(Modifier.fillMaxWidth()) {
            val compact = maxWidth < 320.dp
            Row(verticalAlignment = Alignment.CenterVertically) {
                Image(
                    painter = painterResource(id = R.drawable.logo),
                    contentDescription = null,
                    modifier = Modifier
                        .size(34.dp)
                        .clip(RoundedCornerShape(8.dp))
                )
                Spacer(modifier = Modifier.width(if (compact) 6.dp else 10.dp))
                Text(
                    text = stringResource(R.string.app_name),
                    style = MaterialTheme.typography.titleLarge,
                    modifier = Modifier.weight(1f)
                )
                val hint = stringResource(R.string.switch_language)
                val density = LocalDensity.current
                TextButton(
                    onClick = onToggleLanguage,
                    modifier = Modifier.width(with(density) { 66.sp.toDp() + 4.dp }).semantics { contentDescription = hint },
                    contentPadding = PaddingValues(0.dp)
                ) {
                    Text("中文", color = if (chinese) BrandBlue else TextSecondary, fontWeight = if (chinese) FontWeight.Bold else FontWeight.Normal)
                    Text(" / ", color = TextSecondary)
                    Text("EN", color = if (chinese) TextSecondary else BrandBlue, fontWeight = if (chinese) FontWeight.Normal else FontWeight.Bold)
                }
                if (!compact) Spacer(Modifier.width(10.dp))
                TextButton(
                    onClick = onOpenSettings,
                    modifier = Modifier.width(with(density) { 60.sp.toDp() + 4.dp }),
                    contentPadding = PaddingValues(0.dp)
                ) {
                    Text(stringResource(R.string.settings))
                }
            }
        }

        Column(
            modifier = Modifier.weight(1f).verticalScroll(rememberScrollState()),
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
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
                            text = stringResource(R.string.no_inbox),
                            style = MaterialTheme.typography.bodyMedium,
                            color = WarnAmber,
                            fontWeight = FontWeight.Medium,
                            modifier = Modifier.weight(1f)
                        )
                        TextButton(onClick = onPickInbox, modifier = Modifier.width(78.dp)) {
                            Text(stringResource(R.string.choose_inbox), color = WarnAmber, fontWeight = FontWeight.SemiBold)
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
                            pluralStringResource(R.plurals.shared_items, state.pendingSharedUris.size, state.pendingSharedUris.size)
                        } else {
                            stringResource(R.string.attached_text)
                        }
                        Text(
                            text = label,
                            style = MaterialTheme.typography.bodyMedium,
                            color = BrandBlue,
                            modifier = Modifier.weight(1f)
                        )
                        TextButton(onClick = onClearPendingShare, modifier = Modifier.width(78.dp)) {
                            Text(stringResource(R.string.clear))
                        }
                    }
                }
            }

            ModeCard(
                title = stringResource(R.string.server_mode),
                subtitle = stringResource(R.string.server_summary),
                statusText = serverStatus.first,
                statusColor = serverStatus.second,
                actionLabel = if (serverReady) stringResource(R.string.connect) else stringResource(R.string.go_settings),
                primaryAction = serverReady,
                enabled = true,
                onAction = {
                    if (serverReady) onSelectMode(TransferMode.Server) else onOpenSettings()
                }
            )

            ModeCard(
                title = stringResource(R.string.lan_mode),
                subtitle = stringResource(R.string.lan_summary),
                statusText = lanStatus.first,
                statusColor = lanStatus.second,
                actionLabel = when {
                    !hasLocalNetworkPermission -> stringResource(R.string.grant_access)
                    lanReady -> stringResource(R.string.connect)
                    else -> stringResource(R.string.go_settings)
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
                subtitle = stringResource(R.string.direct_summary),
                statusText = directStatus.first,
                statusColor = directStatus.second,
                actionLabel = when {
                    !hasWifiDirect -> stringResource(R.string.unsupported)
                    !hasNetworkPermissions -> stringResource(R.string.grant_access)
                    else -> stringResource(R.string.connect)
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
                .heightIn(min = 98.dp)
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
            Spacer(modifier = Modifier.width(10.dp))
            if (primaryAction) {
                Button(
                    onClick = onAction,
                    enabled = enabled,
                    shape = RoundedCornerShape(999.dp),
                    modifier = Modifier.width(96.dp),
                    contentPadding = PaddingValues(horizontal = 4.dp, vertical = 8.dp)
                ) {
                    Text(actionLabel)
                }
            } else {
                OutlinedButton(
                    onClick = onAction,
                    enabled = enabled,
                    shape = RoundedCornerShape(999.dp),
                    modifier = Modifier.width(96.dp),
                    contentPadding = PaddingValues(horizontal = 4.dp, vertical = 8.dp)
                ) {
                    Text(actionLabel)
                }
            }
        }
    }
}
