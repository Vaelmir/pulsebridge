package com.pulsebridge.android.ui

import android.app.Application
import android.content.Intent
import android.net.Uri
import android.widget.Toast
import androidx.core.content.FileProvider
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.pulsebridge.android.audio.AudioEngineHolder
import com.pulsebridge.android.audio.AudioReceiverService
import com.pulsebridge.android.audio.ReceiverUiState
import com.pulsebridge.android.network.ConnectionState
import com.pulsebridge.android.protocol.DiscoveredHost
import com.pulsebridge.android.update.RemoteUpdate
import com.pulsebridge.android.update.UpdateChecker
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.io.File

sealed interface UpdateState {
    data object Idle : UpdateState
    data object Checking : UpdateState
    data class Available(val update: RemoteUpdate) : UpdateState
    data object Downloading : UpdateState
    data object Installing : UpdateState
    data class Error(val message: String) : UpdateState
}

class ReceiverViewModel(application: Application) : AndroidViewModel(application) {
    companion object {
        const val DIAGNOSTIC_EMAIL = "angkool.dev@gmail.com"
    }

    private val _updateState = MutableStateFlow<UpdateState>(UpdateState.Idle)
    val updateState: StateFlow<UpdateState> = _updateState.asStateFlow()

    private var autoConnectAttempted = false

    init {
        AudioEngineHolder.ensureInitialized(application)
        viewModelScope.launch(Dispatchers.Default) {
            while (isActive) {
                AudioEngineHolder.refreshTelemetry()
                delay(250L)
            }
        }
        viewModelScope.launch {
            checkForUpdate(silent = true)
        }
        viewModelScope.launch {
            delay(750L)
            autoConnect()
        }
    }

    val uiState: StateFlow<ReceiverUiState> = AudioEngineHolder.uiState

    fun autoConnect() {
        if (autoConnectAttempted) return
        autoConnectAttempted = true
        if (uiState.value.connectionState != ConnectionState.DISCONNECTED) return
        scanForComputers(autoConnect = true)
    }

    fun scanForComputers(autoConnect: Boolean = false) {
        val ctx = getApplication<Application>()
        AudioEngineHolder.ensureInitialized(ctx)
        if (uiState.value.isScanning) return

        AudioEngineHolder.setScanning(true)
        viewModelScope.launch(Dispatchers.IO) {
            val found = AudioEngineHolder.networkEngine.scanForSenders()
            AudioEngineHolder.setDiscoveredHosts(found)
            AudioEngineHolder.setScanning(false)
            if (autoConnect &&
                found.size == 1 && !found[0].busy &&
                uiState.value.connectionState == ConnectionState.DISCONNECTED
            ) {
                connectToHost(found[0])
            }
        }
    }

    fun connectToHost(host: DiscoveredHost) {
        connectUdp(host.address, host.port)
    }

    private fun connectUdp(ip: String, port: Int) {
        val ctx = getApplication<Application>()
        if (uiState.value.backgroundPlaybackEnabled) {
            AudioReceiverService.startUdp(ctx, ip, port)
        } else {
            AudioEngineHolder.networkEngine.connectUdp(ip, port)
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

    fun requestExportDiagnosticLog() {
        AudioEngineHolder.setShowEmailDialog(true)
    }

    fun dismissEmailDialog() {
        AudioEngineHolder.setShowEmailDialog(false)
    }

    fun sendDiagnosticLogEmail() {
        val ctx = getApplication<Application>()
        val logFile = File(ctx.cacheDir, "pulsebridge-diagnostic-log.txt")
        logFile.writeText(AudioEngineHolder.logger.exportText())
        val uri = FileProvider.getUriForFile(ctx, "${ctx.packageName}.fileprovider", logFile)
        val sendIntent = Intent(Intent.ACTION_SEND).apply {
            type = "text/plain"
            putExtra(Intent.EXTRA_STREAM, uri)
            putExtra(Intent.EXTRA_EMAIL, arrayOf(DIAGNOSTIC_EMAIL))
            putExtra(Intent.EXTRA_SUBJECT, "PulseBridge Android Diagnostic Log")
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        val chooser = Intent.createChooser(sendIntent, "Send diagnostic log")
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        AudioEngineHolder.setShowEmailDialog(false)
        runCatching { ctx.startActivity(chooser) }
            .onFailure { toast("No email app available.") }
    }

    fun openApkDownload(url: String) {
        val ctx = getApplication<Application>()
        val intent = Intent(Intent.ACTION_VIEW, Uri.parse(url))
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        runCatching { ctx.startActivity(intent) }
            .onFailure { toast("Could not open the download link.") }
    }

    fun checkForUpdate(silent: Boolean = false) {
        if (_updateState.value is UpdateState.Checking) return
        viewModelScope.launch {
            _updateState.value = UpdateState.Checking
            try {
                val update = UpdateChecker.checkLatest(getApplication())
                if (update != null) {
                    _updateState.value = UpdateState.Available(update)
                } else {
                    _updateState.value = UpdateState.Idle
                    if (!silent) toast("Up to date (${currentVersionName()})")
                }
            } catch (e: Exception) {
                _updateState.value = UpdateState.Error(e.message ?: "Update check failed")
                if (!silent) toast("Update check failed: ${e.message}")
            }
        }
    }

    fun installUpdate(update: RemoteUpdate) {
        if (_updateState.value !is UpdateState.Available) return
        viewModelScope.launch {
            _updateState.value = UpdateState.Downloading
            toast("Downloading update...")
            try {
                val apk = UpdateChecker.downloadApk(update, getApplication())
                _updateState.value = UpdateState.Installing
                toast("Download complete — confirming installation...")
                if (!UpdateChecker.launchInstall(getApplication(), apk)) {
                    UpdateChecker.openUnknownAppsSettings(getApplication())
                    _updateState.value = UpdateState.Error("Enable 'Install unknown apps' for PulseBridge, then try again.")
                }
            } catch (e: Exception) {
                _updateState.value = UpdateState.Error(e.message ?: "Update download failed")
                toast("Update failed: ${e.message}")
            }
        }
    }

    fun dismissUpdate() {
        _updateState.value = UpdateState.Idle
    }

    private fun currentVersionName(): String {
        val context = getApplication<Application>()
        return runCatching {
            context.packageManager.getPackageInfo(context.packageName, 0).versionName ?: ""
        }.getOrDefault("")
    }

    private fun toast(message: String) {
        Toast.makeText(getApplication(), message, Toast.LENGTH_SHORT).show()
    }
}
