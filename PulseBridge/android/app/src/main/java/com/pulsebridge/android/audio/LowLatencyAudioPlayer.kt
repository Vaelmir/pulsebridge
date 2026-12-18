package com.pulsebridge.android.audio

import android.content.Context
import android.media.AudioAttributes
import android.media.AudioDeviceCallback
import android.media.AudioDeviceInfo
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioTrack
import android.os.Build
import android.os.Process
import com.pulsebridge.android.protocol.ProtocolConstants
import com.pulsebridge.android.util.DiagnosticLogBuffer
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger

data class AudioOutputRouteInfo(
    val routeName: String,
    val isBluetooth: Boolean,
    val nativeOutputSampleRate: Int,
    val nativeFramesPerBuffer: Int,
    val actualTrackSampleRate: Int,
    val actualBufferSizeInFrames: Int,
    val actualPerformanceModeLabel: String
)

/**
 * Dedicated Android AudioTrack streaming player running on an URGENT_AUDIO thread.
 * Handles audio route changes, AudioTrack rebuilds, buffer tuning, and underrun monitoring.
 */
class LowLatencyAudioPlayer(
    context: Context,
    private val jitterBuffer: AdaptiveJitterBuffer,
    private val logger: DiagnosticLogBuffer,
    private val onRouteChanged: (AudioOutputRouteInfo) -> Unit
) {
    private val audioManager = context.getSystemService(Context.AUDIO_SERVICE) as AudioManager
    private val running = AtomicBoolean(false)
    private val rebuildRequested = AtomicBoolean(false)

    @Volatile
    private var volume: Float = 1.0f

    @Volatile
    private var activeSampleRate: Int = ProtocolConstants.PRIMARY_SAMPLE_RATE

    @Volatile
    private var latestUnderruns: Int = 0

    @Volatile
    private var latestEstimatedSubmissionDelayMicros: Int = 0

    @Volatile
    private var clockOffsetNsProvider: () -> Long = { 0L }

    private val currentTargetBufferMs = AtomicInteger(AdaptiveJitterBuffer.DEFAULT_TARGET_MS)
    private var playbackThread: Thread? = null
    private var currentTrack: AudioTrack? = null

    private val deviceCallback = object : AudioDeviceCallback() {
        override fun onAudioDevicesAdded(addedDevices: Array<out AudioDeviceInfo>) {
            logger.log("AudioRoute", "Output device added; rebuilding AudioTrack")
            rebuildRequested.set(true)
        }

        override fun onAudioDevicesRemoved(removedDevices: Array<out AudioDeviceInfo>) {
            logger.log("AudioRoute", "Output device removed; rebuilding AudioTrack")
            rebuildRequested.set(true)
        }
    }

    fun setClockOffsetProvider(provider: () -> Long) {
        clockOffsetNsProvider = provider
    }

    fun setVolume(newVolume: Float) {
        val clamped = newVolume.coerceIn(0f, 1f)
        volume = clamped
        try {
            currentTrack?.setVolume(clamped)
        } catch (_: Throwable) {
        }
    }

    fun getVolume(): Float = volume
    fun getUnderrunCount(): Int = latestUnderruns
    fun getEstimatedSubmissionDelayMicros(): Int = latestEstimatedSubmissionDelayMicros

    fun queryCurrentRouteSummary(): AudioOutputRouteInfo {
        val nativeSr = audioManager.getProperty(AudioManager.PROPERTY_OUTPUT_SAMPLE_RATE)?.toIntOrNull() ?: 48_000
        val nativeFpb = audioManager.getProperty(AudioManager.PROPERTY_OUTPUT_FRAMES_PER_BUFFER)?.toIntOrNull() ?: 240
        val outputs = audioManager.getDevices(AudioManager.GET_DEVICES_OUTPUTS)
        val (name, isBt) = classifyRoute(outputs)
        val track = currentTrack
        val actualSr = track?.sampleRate ?: activeSampleRate
        val actualBuf = track?.bufferSizeInFrames ?: 0
        val perfLabel = if (track != null) performanceModeName(track.performanceMode) else "Idle"
        return AudioOutputRouteInfo(name, isBt, nativeSr, nativeFpb, actualSr, actualBuf, perfLabel)
    }

    fun start(sampleRate: Int = ProtocolConstants.PRIMARY_SAMPLE_RATE) {
        if (running.getAndSet(true)) return
        activeSampleRate = sampleRate
        audioManager.registerAudioDeviceCallback(deviceCallback, null)

        playbackThread = Thread({ playbackLoop() }, "PulseBridge-AudioTrack").apply {
            isDaemon = true
            start()
        }
    }

    fun stop() {
        if (!running.getAndSet(false)) return
        try {
            audioManager.unregisterAudioDeviceCallback(deviceCallback)
        } catch (_: Throwable) {
        }
        try {
            playbackThread?.join(1500)
        } catch (_: InterruptedException) {
        }
        playbackThread = null
        releaseTrack()
    }

    private fun playbackLoop() {
        Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO)
        val frameBuffer = ByteArray(ProtocolConstants.PRIMARY_PAYLOAD_BYTES) // Preallocated 960 bytes (5 ms)
        var track: AudioTrack? = null
        var previousUnderruns = 0

        try {
            while (running.get()) {
                if (track == null || rebuildRequested.getAndSet(false)) {
                    releaseTrack()
                    track = buildAndVerifyAudioTrack(activeSampleRate)
                    currentTrack = track
                    previousUnderruns = track.underrunCount
                    track.setVolume(volume)
                    track.play()
                    onRouteChanged(queryCurrentRouteSummary())
                }

                // Tune AudioTrack buffer size dynamically if target jitter buffer changed.
                // A larger target must rebuild the track when the existing allocation
                // cannot grow in place, otherwise the setting only enlarges the jitter
                // buffer while the AudioTrack stays at its old (small) capacity.
                val desiredBufferMs = jitterBuffer.getTargetMs()
                if (desiredBufferMs != currentTargetBufferMs.get()) {
                    currentTargetBufferMs.set(desiredBufferMs)
                    val desiredFrames = (track.sampleRate * (desiredBufferMs + 30)) / 1000
                    val minFrames = AudioTrack.getMinBufferSize(
                        track.sampleRate,
                        AudioFormat.CHANNEL_OUT_STEREO,
                        AudioFormat.ENCODING_PCM_16BIT
                    ) / 4
                    if (desiredFrames > track.bufferCapacityInFrames) {
                        rebuildRequested.set(true)
                    } else {
                        val targetFrames = desiredFrames.coerceIn(minFrames, track.bufferCapacityInFrames)
                        track.setBufferSizeInFrames(targetFrames)
                    }
                }

                val captureTsNs = jitterBuffer.pollNextFrame(frameBuffer)
                val written = track.write(frameBuffer, 0, frameBuffer.size, AudioTrack.WRITE_BLOCKING)
                if (written < 0) {
                    logger.log("AudioTrack", "AudioTrack.write error $written; scheduling rebuild")
                    rebuildRequested.set(true)
                    continue
                }

                val currentUnderruns = track.underrunCount
                latestUnderruns = currentUnderruns
                if (currentUnderruns > previousUnderruns) {
                    previousUnderruns = currentUnderruns
                    jitterBuffer.notifyAudioTrackUnderrun()
                }

                if (captureTsNs > 0L) {
                    val nowNs = System.nanoTime()
                    val offsetNs = clockOffsetNsProvider()
                    // Estimated delay from Windows capture timestamp to AudioTrack.write submission
                    // (adjusted by estimated clock offset; excludes Android HAL/DAC/speaker acoustic latency)
                    val estDelayUs = ((nowNs + offsetNs - captureTsNs) / 1000L).toInt()
                    if (estDelayUs in 0..500_000) {
                        latestEstimatedSubmissionDelayMicros = estDelayUs
                    }
                }
            }
        } catch (t: Throwable) {
            logger.log("AudioTrack", "Playback loop stopped with error: ${t.message}")
        } finally {
            releaseTrack()
        }
    }

    private fun buildAndVerifyAudioTrack(requestedRate: Int): AudioTrack {
        val nativeRate = audioManager.getProperty(AudioManager.PROPERTY_OUTPUT_SAMPLE_RATE)?.toIntOrNull() ?: requestedRate
        val chosenRate = if (requestedRate > 0) requestedRate else nativeRate

        val minBufBytes = AudioTrack.getMinBufferSize(
            chosenRate,
            AudioFormat.CHANNEL_OUT_STEREO,
            AudioFormat.ENCODING_PCM_16BIT
        )
        val targetMs = jitterBuffer.getTargetMs()
        // Keep low-latency mode for small targets; for larger buffers use STANDARD
        // so the platform can allocate a comfortable buffer instead of a tiny
        // low-latency allocation. target + 30 ms headroom absorbs jitter/route changes.
        val extraMs = if (targetMs <= 20) 15 else 30
        val desiredFrames = ((chosenRate * (targetMs + extraMs)) / 1000)
            .coerceAtLeast(minBufBytes / 4)

        val attributes = AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_MEDIA)
            .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
            .build()

        val format = AudioFormat.Builder()
            .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
            .setSampleRate(chosenRate)
            .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
            .build()

        val builder = AudioTrack.Builder()
            .setAudioAttributes(attributes)
            .setAudioFormat(format)
            .setTransferMode(AudioTrack.MODE_STREAM)
            .setBufferSizeInBytes(desiredFrames * 4)
        if (targetMs <= 20) {
            builder.setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
        }
        val track = builder.build()

        // Verify actual AudioTrack configuration rather than assuming low-latency was granted
        val actualRate = track.sampleRate
        val actualBufFrames = track.bufferSizeInFrames
        val actualPerf = performanceModeName(track.performanceMode)
        logger.log(
            "AudioTrack",
            "Initialized AudioTrack: rate=${actualRate}Hz (native=${nativeRate}Hz), buf=${actualBufFrames}/${track.bufferCapacityInFrames} frames, perf=$actualPerf"
        )
        return track
    }

    private fun releaseTrack() {
        val track = currentTrack ?: return
        currentTrack = null
        try {
            if (track.playState == AudioTrack.PLAYSTATE_PLAYING) {
                track.pause()
                track.flush()
            }
            track.stop()
        } catch (_: Throwable) {
        }
        try {
            track.release()
        } catch (_: Throwable) {
        }
    }

    private fun classifyRoute(devices: Array<AudioDeviceInfo>): Pair<String, Boolean> {
        var hasUsb = false
        var hasWired = false
        var hasBt = false
        var hasSpeaker = false

        for (d in devices) {
            when (d.type) {
                AudioDeviceInfo.TYPE_USB_DEVICE,
                AudioDeviceInfo.TYPE_USB_HEADSET,
                AudioDeviceInfo.TYPE_USB_ACCESSORY -> hasUsb = true
                AudioDeviceInfo.TYPE_WIRED_HEADSET,
                AudioDeviceInfo.TYPE_WIRED_HEADPHONES -> hasWired = true
                AudioDeviceInfo.TYPE_BLUETOOTH_A2DP,
                AudioDeviceInfo.TYPE_BLUETOOTH_SCO -> hasBt = true
                AudioDeviceInfo.TYPE_BUILTIN_SPEAKER -> hasSpeaker = true
                else -> {
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S &&
                        (d.type == AudioDeviceInfo.TYPE_BLE_HEADSET || d.type == AudioDeviceInfo.TYPE_BLE_SPEAKER)
                    ) {
                        hasBt = true
                    }
                }
            }
        }

        return when {
            hasUsb -> "USB audio" to false
            hasWired -> "Wired headphones" to false
            hasBt -> "Bluetooth headphones" to true
            hasSpeaker -> "Built-in speaker" to false
            else -> "System default output" to false
        }
    }

    private fun performanceModeName(mode: Int): String = when (mode) {
        AudioTrack.PERFORMANCE_MODE_LOW_LATENCY -> "LOW_LATENCY"
        AudioTrack.PERFORMANCE_MODE_POWER_SAVING -> "POWER_SAVING"
        else -> "STANDARD"
    }
}
