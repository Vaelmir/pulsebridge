package com.pulsebridge.android.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape

import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Bluetooth
import androidx.compose.material.icons.filled.Computer
import androidx.compose.material.icons.filled.GraphicEq
import androidx.compose.material.icons.filled.Headphones
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Speaker
import androidx.compose.material.icons.filled.Usb
import androidx.compose.material.icons.filled.Warning
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.FilterChip
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Slider
import androidx.compose.material3.TextButton
import androidx.compose.material3.SliderDefaults
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.pulsebridge.android.audio.AdaptiveJitterBuffer
import com.pulsebridge.android.audio.AudioEngineHolder
import com.pulsebridge.android.audio.ReceiverUiState
import com.pulsebridge.android.network.ConnectionState
import com.pulsebridge.android.network.TransportMode
import com.pulsebridge.android.update.RemoteUpdate
import java.util.Locale

private val BgCanvas = Color(0xFF0E1116)
private val BgCard = Color(0xFF151A22)
private val BorderSubtle = Color(0xFF26303D)
private val TextPrimary = Color(0xFFE6EDF3)
private val TextMuted = Color(0xFF8B949E)
private val AccentEmerald = Color(0xFF10B981)
private val AccentCyan = Color(0xFF06B6D4)
private val AccentAmber = Color(0xFFF59E0B)
private val DangerRed = Color(0xFFEF4444)

@Composable
fun PulseBridgeMainScreen(
    viewModel: ReceiverViewModel
) {
    val state by viewModel.uiState.collectAsState()
    val update by viewModel.updateState.collectAsState()

    Surface(
        modifier = Modifier.fillMaxSize(),
        color = BgCanvas
    ) {
        Column(
            modifier = Modifier
                .fillMaxSize()
                .safeDrawingPadding()
                .verticalScroll(rememberScrollState())
                .padding(horizontal = 16.dp, vertical = 14.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            HeaderCard(state)
            PlaybackStatusCard(state, onVolumeChange = viewModel::setVolume)
            ConnectionCard(state, viewModel)
            PerformanceDashboardCard(state)
            SettingsCard(state, viewModel)
            Spacer(modifier = Modifier.height(12.dp))
        }
    }

    if (state.showEmailDialog) {
        DiagnosticLogEmailDialog(
            email = ReceiverViewModel.DIAGNOSTIC_EMAIL,
            onSend = viewModel::sendDiagnosticLogEmail,
            onDismiss = viewModel::dismissEmailDialog
        )
    }

    when (val current = update) {
        is UpdateState.Available -> UpdateDialog(
            update = current.update,
            onInstall = { viewModel.installUpdate(current.update) },
            onOpenDownload = { viewModel.openApkDownload(current.update.apkUrl) },
            onDismiss = { viewModel.dismissUpdate() }
        )
        is UpdateState.Error -> ErrorDialog(
            message = current.message,
            onDismiss = { viewModel.dismissUpdate() }
        )
        else -> Unit
    }
}

@Composable
private fun HeaderCard(state: ReceiverUiState) {
    val statusColor = when (state.connectionState) {
        ConnectionState.CONNECTED -> AccentEmerald
        ConnectionState.CONNECTING, ConnectionState.RECONNECTING -> AccentAmber
        ConnectionState.ERROR -> DangerRed
        ConnectionState.DISCONNECTED -> TextMuted
    }

    SectionCard {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Icon(
                        imageVector = Icons.Default.GraphicEq,
                        contentDescription = null,
                        tint = AccentEmerald,
                        modifier = Modifier.size(22.dp)
                    )
                    Spacer(modifier = Modifier.width(8.dp))
                    Text(
                        text = "PulseBridge",
                        color = TextPrimary,
                        fontSize = 20.sp,
                        fontWeight = FontWeight.Bold
                    )
                }
                Spacer(modifier = Modifier.height(4.dp))
                Text(
                    text = "Active PC: ${state.activePcName}",
                    color = TextMuted,
                    fontSize = 12.sp
                )
            }

            Row(
                verticalAlignment = Alignment.CenterVertically,
                modifier = Modifier
                    .clip(RoundedCornerShape(6.dp))
                    .background(Color(0xFF0F151D))
                    .border(1.dp, BorderSubtle, RoundedCornerShape(6.dp))
                    .padding(horizontal = 10.dp, vertical = 6.dp)
            ) {
                Box(
                    modifier = Modifier
                        .size(8.dp)
                        .clip(CircleShape)
                        .background(statusColor)
                )
                Spacer(modifier = Modifier.width(6.dp))
                Text(
                    text = state.connectionState.name,
                    color = TextPrimary,
                    fontSize = 11.sp,
                    fontWeight = FontWeight.SemiBold,
                    fontFamily = FontFamily.Monospace
                )
            }
        }
    }
}

@Composable
private fun PlaybackStatusCard(
    state: ReceiverUiState,
    onVolumeChange: (Float) -> Unit
) {
    val isPlaying = state.connectionState == ConnectionState.CONNECTED
    val routeIcon = when {
        state.isBluetoothRoute -> Icons.Default.Bluetooth
        state.outputRouteName.contains("USB", ignoreCase = true) -> Icons.Default.Usb
        state.outputRouteName.contains("Wired", ignoreCase = true) -> Icons.Default.Headphones
        else -> Icons.Default.Speaker
    }

    SectionCard {
        Text(
            text = "PLAYBACK",
            color = AccentCyan,
            fontSize = 11.sp,
            fontWeight = FontWeight.SemiBold
        )
        Spacer(modifier = Modifier.height(8.dp))

        Row(
            modifier = Modifier
                .fillMaxWidth()
                .clip(RoundedCornerShape(8.dp))
                .background(if (isPlaying) Color(0xFF0C241C) else Color(0xFF10151C))
                .border(
                    1.dp,
                    if (isPlaying) AccentEmerald.copy(alpha = 0.6f) else BorderSubtle,
                    RoundedCornerShape(8.dp)
                )
                .padding(14.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Box(
                modifier = Modifier
                    .size(14.dp)
                    .clip(CircleShape)
                    .background(if (isPlaying) AccentEmerald else TextMuted)
            )
            Spacer(modifier = Modifier.width(12.dp))
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = when {
                        isPlaying && state.testToneDetected -> "LIVE: 1 kHz Test Tone"
                        isPlaying -> "LIVE AUDIO STREAMING"
                        state.connectionState == ConnectionState.RECONNECTING -> "RECONNECTING..."
                        state.connectionState == ConnectionState.CONNECTING -> "CONNECTING..."
                        else -> "PLAYBACK IDLE"
                    },
                    color = TextPrimary,
                    fontSize = 16.sp,
                    fontWeight = FontWeight.Bold
                )
                Text(
                    text = state.statusMessage,
                    color = TextMuted,
                    fontSize = 12.sp
                )
            }
        }

        Spacer(modifier = Modifier.height(10.dp))

        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Icon(routeIcon, contentDescription = null, tint = AccentCyan, modifier = Modifier.size(18.dp))
                Spacer(modifier = Modifier.width(6.dp))
                Text(text = state.outputRouteName, color = TextPrimary, fontSize = 13.sp, fontWeight = FontWeight.Medium)
            }
            Text(
                text = "${state.actualTrackSampleRate} Hz · PCM16 LE",
                color = TextMuted,
                fontSize = 12.sp,
                fontFamily = FontFamily.Monospace
            )
        }

        if (state.isBluetoothRoute) {
            Spacer(modifier = Modifier.height(8.dp))
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .clip(RoundedCornerShape(6.dp))
                    .background(Color(0xFF2B2110))
                    .border(1.dp, AccentAmber.copy(alpha = 0.6f), RoundedCornerShape(6.dp))
                    .padding(10.dp),
                verticalAlignment = Alignment.CenterVertically
            ) {
                Icon(Icons.Default.Warning, contentDescription = null, tint = AccentAmber, modifier = Modifier.size(18.dp))
                Spacer(modifier = Modifier.width(8.dp))
                Text(
                    text = "Bluetooth audio adds substantial codec & radio latency. Use built-in speaker or wired/USB audio for lowest delay.",
                    color = Color(0xFFFDE68A),
                    fontSize = 11.sp
                )
            }
        }

        Spacer(modifier = Modifier.height(8.dp))
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Text(text = "Volume", color = TextMuted, fontSize = 12.sp, modifier = Modifier.width(56.dp))
            Slider(
                value = state.volume,
                onValueChange = onVolumeChange,
                modifier = Modifier.weight(1f),
                colors = SliderDefaults.colors(thumbColor = AccentEmerald, activeTrackColor = AccentEmerald)
            )
            Text(
                text = "${(state.volume * 100).toInt()}%",
                color = TextPrimary,
                fontSize = 12.sp,
                fontFamily = FontFamily.Monospace,
                modifier = Modifier.width(42.dp)
            )
        }
    }
}

@Composable
private fun ConnectionCard(
    state: ReceiverUiState,
    viewModel: ReceiverViewModel
) {
    val isActive = state.connectionState != ConnectionState.DISCONNECTED

    SectionCard {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Text(
                text = "CONNECTION",
                color = AccentCyan,
                fontSize = 11.sp,
                fontWeight = FontWeight.SemiBold
            )
            OutlinedButton(
                onClick = { viewModel.scanForComputers(autoConnect = true) },
                enabled = !state.isScanning
            ) {
                Icon(Icons.Default.Refresh, contentDescription = null, modifier = Modifier.size(16.dp))
                Spacer(modifier = Modifier.width(6.dp))
                Text(if (state.isScanning) "Scanning..." else "Scan LAN")
            }
        }

        if (state.discoveredHosts.isNotEmpty()) {
            Spacer(modifier = Modifier.height(8.dp))
            Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                state.discoveredHosts.forEach { host ->
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clip(RoundedCornerShape(6.dp))
                            .background(Color(0xFF10151C))
                            .border(1.dp, BorderSubtle, RoundedCornerShape(6.dp))
                            .clickable {
                                if (state.connectionState == ConnectionState.DISCONNECTED && !host.busy) {
                                    viewModel.connectToHost(host)
                                }
                            }
                            .padding(10.dp),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Icon(Icons.Default.Computer, contentDescription = null, tint = AccentEmerald, modifier = Modifier.size(18.dp))
                            Spacer(modifier = Modifier.width(8.dp))
                            Column {
                                Text(host.machineName, color = TextPrimary, fontSize = 13.sp, fontWeight = FontWeight.SemiBold)
                                Text("${host.address}:${host.port} · ${host.sampleRate} Hz", color = TextMuted, fontSize = 11.sp, fontFamily = FontFamily.Monospace)
                            }
                        }
                        Text(
                            text = when {
                                state.connectionState == ConnectionState.CONNECTED && !host.busy -> "Connected"
                                host.busy -> "Busy"
                                else -> "Connect"
                            },
                            color = when {
                                state.connectionState == ConnectionState.CONNECTED && !host.busy -> AccentEmerald
                                host.busy -> AccentAmber
                                else -> AccentEmerald
                            },
                            fontSize = 12.sp,
                            fontWeight = FontWeight.SemiBold
                        )
                    }
                }
            }
        }

        Spacer(modifier = Modifier.height(10.dp))
        Text(
            text = if (state.connectionState == ConnectionState.CONNECTED) {
                "Connected to a sender."
            } else {
                "Auto-connects to the only sender found. Tap a discovered host to connect manually."
            },
            color = TextMuted,
            fontSize = 11.sp
        )

        if (isActive) {
            Spacer(modifier = Modifier.height(8.dp))
            Button(
                onClick = viewModel::disconnect,
                colors = ButtonDefaults.buttonColors(containerColor = Color(0xFF7F1D1D)),
                modifier = Modifier.fillMaxWidth()
            ) {
                Text("Disconnect (${if (state.transportMode == TransportMode.USB_ADB) "USB" else "Wi-Fi"})")
            }
        }
    }
}

@Composable
private fun PerformanceDashboardCard(state: ReceiverUiState) {
    SectionCard {
        Text(
            text = "PERFORMANCE DASHBOARD",
            color = AccentCyan,
            fontSize = 11.sp,
            fontWeight = FontWeight.SemiBold
        )
        Spacer(modifier = Modifier.height(10.dp))

        Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(12.dp)) {
            MetricTile("Network RTT", String.format(Locale.US, "%.1f ms", state.rttMs), Modifier.weight(1f))
            MetricTile("Jitter", String.format(Locale.US, "%.1f ms", state.jitterMs), Modifier.weight(1f))
            MetricTile("Packet Loss", String.format(Locale.US, "%.1f%%", state.packetLossPercent), Modifier.weight(1f))
        }
        Spacer(modifier = Modifier.height(8.dp))
        Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(12.dp)) {
            MetricTile("Buffer Target", "${state.targetBufferMs} ms", Modifier.weight(1f))
            MetricTile("Underruns", "${state.underrunCount}", Modifier.weight(1f))
            MetricTile("Late Pkts", "${state.latePackets}", Modifier.weight(1f))
        }

        Spacer(modifier = Modifier.height(8.dp))
        HorizontalDivider(color = BorderSubtle)
        Spacer(modifier = Modifier.height(8.dp))
        Text(
            text = "Est. Capture-to-AudioTrack Submission Delay: ${String.format(Locale.US, "%.1f ms", state.estimatedSubmissionDelayMs)}",
            color = TextPrimary,
            fontSize = 12.sp,
            fontFamily = FontFamily.Monospace
        )
        Text(
            text = "Software pipeline estimate only (clock-offset adjusted); excludes phone HAL/DAC/speaker acoustic latency.",
            color = TextMuted,
            fontSize = 10.sp
        )
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun SettingsCard(
    state: ReceiverUiState,
    viewModel: ReceiverViewModel
) {
    SectionCard {
        Text(
            text = "SETTINGS & AUDIO ROUTE",
            color = AccentCyan,
            fontSize = 11.sp,
            fontWeight = FontWeight.SemiBold
        )
        Spacer(modifier = Modifier.height(8.dp))

        Text("Buffer Target Presets (ms)", color = TextMuted, fontSize = 12.sp)
        Spacer(modifier = Modifier.height(6.dp))
        FlowRow(
            horizontalArrangement = Arrangement.spacedBy(6.dp),
            verticalArrangement = Arrangement.spacedBy(4.dp)
        ) {
            AdaptiveJitterBuffer.ALLOWED_TARGETS_MS.forEach { preset ->
                FilterChip(
                    selected = state.targetBufferMs == preset,
                    onClick = { viewModel.setBufferPresetMs(preset) },
                    label = { Text("${preset} ms", fontFamily = FontFamily.Monospace, fontSize = 12.sp) }
                )
            }
        }

        Spacer(modifier = Modifier.height(8.dp))
        SettingSwitchRow("Automatic adaptive buffering", state.autoBufferEnabled, viewModel::setAutoBufferEnabled)
        SettingSwitchRow("Background playback service (screen off)", state.backgroundPlaybackEnabled, viewModel::setBackgroundPlaybackEnabled)
        SettingSwitchRow("Diagnostic logging", state.diagnosticLoggingEnabled, viewModel::setDiagnosticLoggingEnabled)
        Text(
            text = "Diagnostic logging is off by default. Enable only when troubleshooting.",
            color = TextMuted,
            fontSize = 11.sp
        )

        Spacer(modifier = Modifier.height(8.dp))
        HorizontalDivider(color = BorderSubtle)
        Spacer(modifier = Modifier.height(8.dp))

        Text(
            text = "Native Output: ${state.nativeOutputSampleRate} Hz · Track: ${state.actualTrackSampleRate} Hz · Buffer: ${state.actualBufferFrames} frames · Mode: ${state.actualPerformanceMode}",
            color = TextMuted,
            fontSize = 11.sp,
            fontFamily = FontFamily.Monospace
        )
        Text(
            text = "Stream Format: ${AudioEngineHolder.getPrimaryFormatSummary()}",
            color = TextMuted,
            fontSize = 11.sp,
            fontFamily = FontFamily.Monospace
        )

        Spacer(modifier = Modifier.height(10.dp))
        OutlinedButton(onClick = viewModel::requestExportDiagnosticLog, modifier = Modifier.fillMaxWidth()) {
            Text("Export Diagnostic Log")
        }
        Spacer(modifier = Modifier.height(8.dp))
        OutlinedButton(onClick = { viewModel.checkForUpdate() }, modifier = Modifier.fillMaxWidth()) {
            Text("Check for Updates")
        }
    }
}

@Composable
private fun DiagnosticLogEmailDialog(
    email: String,
    onSend: () -> Unit,
    onDismiss: () -> Unit
) {
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("Send diagnostic log?") },
        text = {
            Text("Send the diagnostic log to $email? You can choose not to send it.")
        },
        confirmButton = {
            TextButton(onClick = onSend) { Text("Send") }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) { Text("Don't send") }
        }
    )
}

@Composable
private fun UpdateDialog(
    update: RemoteUpdate,
    onInstall: () -> Unit,
    onOpenDownload: () -> Unit,
    onDismiss: () -> Unit
) {
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("Update available: ${update.versionName}") },
        text = {
            Column(
                modifier = Modifier.verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                Text(update.notes?.ifBlank { null } ?: "A new version of PulseBridge is available.")
                Text(
                    "If the in-app installer is blocked by your phone's security settings, use Download APK to install through your browser/file manager.",
                    color = TextMuted,
                    fontSize = 12.sp
                )
            }
        },
        confirmButton = {
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Button(onClick = onOpenDownload) { Text("Download APK") }
                TextButton(onClick = onInstall) { Text("Update in app") }
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) { Text("Later") }
        }
    )
}

@Composable
private fun ErrorDialog(message: String, onDismiss: () -> Unit) {
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("Update") },
        text = { Text(message) },
        confirmButton = {
            TextButton(onClick = onDismiss) { Text("OK") }
        }
    )
}

@Composable
private fun SettingSwitchRow(label: String, checked: Boolean, onCheckedChange: (Boolean) -> Unit) {
    Row(
        modifier = Modifier.fillMaxWidth(),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically
    ) {
        Text(text = label, color = TextPrimary, fontSize = 13.sp, modifier = Modifier.weight(1f))
        Switch(checked = checked, onCheckedChange = onCheckedChange)
    }
}

@Composable
private fun MetricTile(label: String, value: String, modifier: Modifier = Modifier) {
    Column(
        modifier = modifier
            .clip(RoundedCornerShape(6.dp))
            .background(Color(0xFF10151C))
            .border(1.dp, BorderSubtle, RoundedCornerShape(6.dp))
            .padding(8.dp)
    ) {
        Text(text = label, color = TextMuted, fontSize = 10.sp)
        Spacer(modifier = Modifier.height(2.dp))
        Text(
            text = value,
            color = TextPrimary,
            fontSize = 13.sp,
            fontWeight = FontWeight.SemiBold,
            fontFamily = FontFamily.Monospace
        )
    }
}

@Composable
private fun SectionCard(content: @Composable () -> Unit) {
    Card(
        modifier = Modifier
            .fillMaxWidth()
            .border(1.dp, BorderSubtle, RoundedCornerShape(8.dp)),
        shape = RoundedCornerShape(8.dp),
        colors = CardDefaults.cardColors(containerColor = BgCard)
    ) {
        Column(modifier = Modifier.padding(14.dp)) {
            content()
        }
    }
}
