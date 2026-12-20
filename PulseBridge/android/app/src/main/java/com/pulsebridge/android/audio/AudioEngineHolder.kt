package com.pulsebridge.android.audio

import android.content.Context
import com.pulsebridge.android.network.ConnectionState
import com.pulsebridge.android.network.NetworkMetricsSnapshot
import com.pulsebridge.android.network.ReceiverNetworkEngine
import com.pulsebridge.android.network.TransportMode
import com.pulsebridge.android.protocol.DiscoveredHost
import com.pulsebridge.android.protocol.ProtocolConstants
import com.pulsebridge.android.util.DiagnosticLogBuffer
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update

data class ReceiverUiState(
    val connectionState: ConnectionState = ConnectionState.DISCONNECTED,
    val transportMode: TransportMode = TransportMode.WIFI_UDP,
    val activePcName: String = "None",
    val statusMessage: String = "Ready to scan or connect",
    val isScanning: Boolean = false,
    val discoveredHosts: List<DiscoveredHost> = emptyList(),
    val outputRouteName: String = "Built-in speaker",
    val isBluetoothRoute: Boolean = false,
    val nativeOutputSampleRate: Int = 48_000,
    val actualTrackSampleRate: Int = 48_000,
    val actualBufferFrames: Int = 0,
    val actualPerformanceMode: String = "Idle",
    val volume: Float = 1.0f,
    val rttMs: Float = 0f,
    val jitterMs: Float = 0f,
    val packetLossPercent: Float = 0f,
    val latePackets: Long = 0L,
    val targetBufferMs: Int = AdaptiveJitterBuffer.DEFAULT_TARGET_MS,
    val autoBufferEnabled: Boolean = true,
    val underrunCount: Int = 0,
    val estimatedSubmissionDelayMs: Float = 0f,
    val backgroundPlaybackEnabled: Boolean = true,
    val diagnosticLoggingEnabled: Boolean = false,
    val showEmailDialog: Boolean = false,
    val testToneDetected: Boolean = false
)

/**
 * Application-scoped singleton holding the audio engine independent of Compose UI lifecycle.
 */
object AudioEngineHolder {
    private var initialized = false
    lateinit var logger: DiagnosticLogBuffer
        private set
    lateinit var jitterBuffer: AdaptiveJitterBuffer
        private set
    lateinit var audioPlayer: LowLatencyAudioPlayer
        private set
    lateinit var networkEngine: ReceiverNetworkEngine
        private set

    private val _uiState = MutableStateFlow(ReceiverUiState())
    val uiState: StateFlow<ReceiverUiState> = _uiState.asStateFlow()

    @Synchronized
    fun ensureInitialized(context: Context) {
        if (initialized) return
        val appCtx = context.applicationContext
        logger = DiagnosticLogBuffer()
        jitterBuffer = AdaptiveJitterBuffer(logger = { category, message -> logger.log(category, message) })
        audioPlayer = LowLatencyAudioPlayer(appCtx, jitterBuffer, logger) { routeInfo ->
            _uiState.update {
                it.copy(
                    outputRouteName = routeInfo.routeName,
                    isBluetoothRoute = routeInfo.isBluetooth,
                    nativeOutputSampleRate = routeInfo.nativeOutputSampleRate,
                    actualTrackSampleRate = routeInfo.actualTrackSampleRate,
                    actualBufferFrames = routeInfo.actualBufferSizeInFrames,
                    actualPerformanceMode = routeInfo.actualPerformanceModeLabel
                )
            }
        }
        networkEngine = ReceiverNetworkEngine(appCtx, jitterBuffer, audioPlayer, logger) { net ->
            applyNetworkSnapshot(net)
        }

        val initialRoute = audioPlayer.queryCurrentRouteSummary()
        _uiState.update {
            it.copy(
                outputRouteName = initialRoute.routeName,
                isBluetoothRoute = initialRoute.isBluetooth,
                nativeOutputSampleRate = initialRoute.nativeOutputSampleRate
            )
        }
        initialized = true
    }

    private fun applyNetworkSnapshot(net: NetworkMetricsSnapshot) {
        _uiState.update {
            it.copy(
                connectionState = net.connectionState,
                transportMode = net.transportMode,
                activePcName = net.activePcName ?: "None",
                statusMessage = net.statusMessage,
                rttMs = net.rttMicros / 1000f,
                actualTrackSampleRate = net.sampleRate,
                testToneDetected = net.testToneDetected
            )
        }
    }

    fun refreshTelemetry() {
        if (!initialized) return
        val route = audioPlayer.queryCurrentRouteSummary()
        _uiState.update {
            it.copy(
                jitterMs = jitterBuffer.getJitterMicros() / 1000f,
                packetLossPercent = jitterBuffer.getPacketLossPermille() / 10f,
                latePackets = jitterBuffer.getLatePackets(),
                targetBufferMs = jitterBuffer.getTargetMs(),
                underrunCount = audioPlayer.getUnderrunCount(),
                estimatedSubmissionDelayMs = audioPlayer.getEstimatedSubmissionDelayMicros() / 1000f,
                outputRouteName = route.routeName,
                isBluetoothRoute = route.isBluetooth,
                nativeOutputSampleRate = route.nativeOutputSampleRate,
                actualBufferFrames = route.actualBufferSizeInFrames,
                actualPerformanceMode = route.actualPerformanceModeLabel
            )
        }
    }

    fun setScanning(scanning: Boolean) = _uiState.update { it.copy(isScanning = scanning) }
    fun setDiscoveredHosts(hosts: List<DiscoveredHost>) = _uiState.update { it.copy(discoveredHosts = hosts) }

    fun setVolume(v: Float) {
        audioPlayer.setVolume(v)
        _uiState.update { it.copy(volume = v.coerceIn(0f, 1f)) }
    }

    fun setTargetBufferMs(ms: Int) {
        jitterBuffer.setManualTargetMs(ms)
        jitterBuffer.setAutoAdaptive(false)
        _uiState.update { it.copy(targetBufferMs = jitterBuffer.getTargetMs(), autoBufferEnabled = false) }
    }

    fun setAutoBufferEnabled(enabled: Boolean) {
        jitterBuffer.setAutoAdaptive(enabled)
        _uiState.update { it.copy(autoBufferEnabled = enabled) }
    }

    fun setBackgroundPlaybackEnabled(enabled: Boolean) {
        _uiState.update { it.copy(backgroundPlaybackEnabled = enabled) }
    }

    fun setDiagnosticLoggingEnabled(enabled: Boolean) {
        logger.enabled = enabled
        _uiState.update { it.copy(diagnosticLoggingEnabled = enabled) }
    }

    fun setShowEmailDialog(show: Boolean) {
        _uiState.update { it.copy(showEmailDialog = show) }
    }

    fun getPrimaryFormatSummary(): String =
        "${ProtocolConstants.PRIMARY_SAMPLE_RATE} Hz · Stereo · PCM16 LE (5 ms)"
}
