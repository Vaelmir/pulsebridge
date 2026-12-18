package com.pulsebridge.android.ui

import android.app.Application
import android.content.Intent
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.pulsebridge.android.audio.AudioEngineHolder
import com.pulsebridge.android.audio.AudioReceiverService
import com.pulsebridge.android.audio.ReceiverUiState
import com.pulsebridge.android.protocol.DiscoveredHost
import com.pulsebridge.android.protocol.ProtocolConstants
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

class ReceiverViewModel(application: Application) : AndroidViewModel(application) {
    init {
        AudioEngineHolder.ensureInitialized(application)
        viewModelScope.launch(Dispatchers.Default) {
            while (isActive) {
                AudioEngineHolder.refreshTelemetry()
                delay(250L)
            }
        }
    }

    val uiState: StateFlow<ReceiverUiState> = AudioEngineHolder.uiState

    fun scanForComputers() {
        val ctx = getApplication<Application>()
        AudioEngineHolder.ensureInitialized(ctx)
        if (uiState.value.isScanning) return

        AudioEngineHolder.setScanning(true)
        viewModelScope.launch(Dispatchers.IO) {
            val found = AudioEngineHolder.networkEngine.scanForSenders()
            AudioEngineHolder.setDiscoveredHosts(found)
            AudioEngineHolder.setScanning(false)
        }
    }

    fun updateManualIp(ip: String) {
        AudioEngineHolder.updateManualIp(ip)
    }

    fun connectToHost(host: DiscoveredHost) {
        AudioEngineHolder.updateManualIp(host.address)
        connectUdp(host.address, host.port)
    }

    fun connectManualIp() {
        val raw = uiState.value.manualIp.trim()
        if (raw.isEmpty()) return
        val parts = raw.split(":")
        val ip = parts[0]
        val port = parts.getOrNull(1)?.toIntOrNull() ?: ProtocolConstants.DEFAULT_UDP_PORT
        connectUdp(ip, port)
    }

    private fun connectUdp(ip: String, port: Int) {
        val ctx = getApplication<Application>()
        if (uiState.value.backgroundPlaybackEnabled) {
            AudioReceiverService.startUdp(ctx, ip, port)
        } else {
            AudioEngineHolder.networkEngine.connectUdp(ip, port)
        }
    }

    fun connectUsb() {
        val ctx = getApplication<Application>()
        if (uiState.value.backgroundPlaybackEnabled) {
            AudioReceiverService.startUsb(ctx)
        } else {
            AudioEngineHolder.networkEngine.connectUsbAdb()
        }
    }

    fun disconnect() {
        val ctx = getApplication<Application>()
        AudioReceiverService.stopStreaming(ctx)
        AudioEngineHolder.networkEngine.disconnect()
    }

    fun setVolume(volume: Float) = AudioEngineHolder.setVolume(volume)
    fun setBufferPresetMs(ms: Int) = AudioEngineHolder.setTargetBufferMs(ms)
    fun setAutoBufferEnabled(enabled: Boolean) = AudioEngineHolder.setAutoBufferEnabled(enabled)
    fun setBackgroundPlaybackEnabled(enabled: Boolean) = AudioEngineHolder.setBackgroundPlaybackEnabled(enabled)
    fun setDiagnosticLoggingEnabled(enabled: Boolean) = AudioEngineHolder.setDiagnosticLoggingEnabled(enabled)

    fun exportDiagnosticLogIntent(): Intent {
        val logText = AudioEngineHolder.logger.exportText()
        val sendIntent = Intent(Intent.ACTION_SEND).apply {
            type = "text/plain"
            putExtra(Intent.EXTRA_SUBJECT, "PulseBridge Android Diagnostic Log")
            putExtra(Intent.EXTRA_TEXT, logText)
        }
        return Intent.createChooser(sendIntent, "Export PulseBridge Diagnostic Log").apply {
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        }
    }
}
