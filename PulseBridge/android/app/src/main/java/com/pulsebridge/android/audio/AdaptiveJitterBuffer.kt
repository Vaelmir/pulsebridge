package com.pulsebridge.android.audio

import com.pulsebridge.android.protocol.PacketCodec
import com.pulsebridge.android.protocol.ProtocolConstants
import kotlin.math.abs

/**
 * Preallocated circular jitter buffer for 5 ms PCM16 stereo packets.
 *
 * - Zero heap allocations on offer/poll hot paths.
 * - Preserves sequence order and drops stale/late packets.
 * - Supports manual targets (5, 10, 15, 20, 30, 50 ms) and adaptive auto-tuning.
 * - Applies smooth fade-out packet-loss concealment (PLC) instead of hard clicks.
 */
class AdaptiveJitterBuffer(
    private val slotCount: Int = 64,
    private val packetBytes: Int = ProtocolConstants.PRIMARY_PAYLOAD_BYTES,
    private val packetDurationMs: Int = 5
) {
    companion object {
        val ALLOWED_TARGETS_MS = listOf(5, 10, 15, 20, 30, 50)
        const val DEFAULT_TARGET_MS = 15
    }

    private class Slot(packetBytes: Int) {
        val data = ByteArray(packetBytes)
        var sequence: Long = 0L
        var captureTimestampNs: Long = 0L
        var occupied: Boolean = false
        var payloadLength: Int = 0
    }

    private val slots = Array(slotCount) { Slot(packetBytes) }
    private val lock = Any()

    @Volatile
    var autoAdaptive: Boolean = true

    @Volatile
    private var targetMs: Int = DEFAULT_TARGET_MS

    private var initialized = false
    private var playoutPrimed = false
    private var nextPlaySequence = 0L
    private var highestReceivedSequence = 0L
    private var lastArrivalNs = 0L
    private var lastCaptureNs = 0L
    private var ewmaJitterNs = 0.0

    // Telemetry counters
    private var totalExpectedPackets = 0L
    private var receivedInWindow = 0L
    private var lostInWindow = 0L
    private var latePackets = 0L
    private var stableCleanPackets = 0L
    private var recentLossesInWindow = 0

    // Last stereo sample pair for smooth fade PLC
    private var lastLeftSample: Int = 0
    private var lastRightSample: Int = 0

    fun setManualTargetMs(ms: Int) {
        val clamped = ALLOWED_TARGETS_MS.minByOrNull { abs(it - ms) } ?: DEFAULT_TARGET_MS
        synchronized(lock) {
            targetMs = clamped
        }
    }

    fun getTargetMs(): Int = targetMs
    fun getTargetPackets(): Int = (targetMs / packetDurationMs).coerceAtLeast(1)
    fun getJitterMicros(): Int = (ewmaJitterNs / 1000.0).toInt().coerceAtLeast(0)
    fun getLatePackets(): Long = synchronized(lock) { latePackets }

    fun getPacketLossPermille(): Int = synchronized(lock) {
        if (totalExpectedPackets <= 0) 0
        else ((lostInWindow * 1000L) / totalExpectedPackets).toInt().coerceIn(0, 1000)
    }

    fun getBufferedPackets(): Int = synchronized(lock) {
        var count = 0
        for (slot in slots) {
            if (slot.occupied) count++
        }
        count
    }

    fun reset(initialTargetMs: Int = targetMs) {
        synchronized(lock) {
            for (slot in slots) {
                slot.occupied = false
                slot.sequence = 0L
            }
            initialized = false
            playoutPrimed = false
            nextPlaySequence = 0L
            highestReceivedSequence = 0L
            lastArrivalNs = 0L
            lastCaptureNs = 0L
            ewmaJitterNs = 0.0
            totalExpectedPackets = 0L
            receivedInWindow = 0L
            lostInWindow = 0L
            latePackets = 0L
            stableCleanPackets = 0L
            recentLossesInWindow = 0
            lastLeftSample = 0
            lastRightSample = 0
            targetMs = initialTargetMs
        }
    }

    fun offerPacket(
        sequence: Long,
        captureTimestampNs: Long,
        arrivalNs: Long,
        src: ByteArray,
        srcOffset: Int,
        payloadLength: Int
    ) {
        if (payloadLength <= 0 || payloadLength > packetBytes) return

        synchronized(lock) {
            if (!initialized) {
                initialized = true
                playoutPrimed = false
                nextPlaySequence = sequence
                highestReceivedSequence = sequence
                lastArrivalNs = arrivalNs
                lastCaptureNs = captureTimestampNs
            } else {
                // RFC 3550 style interarrival jitter estimation
                if (lastArrivalNs > 0L && lastCaptureNs > 0L) {
                    val transitDelta = abs((arrivalNs - lastArrivalNs) - (captureTimestampNs - lastCaptureNs))
                    ewmaJitterNs += (transitDelta - ewmaJitterNs) / 16.0
                }
                lastArrivalNs = arrivalNs
                lastCaptureNs = captureTimestampNs

                val diffFromNext = PacketCodec.compareSequence(sequence, nextPlaySequence)
                if (playoutPrimed && diffFromNext < 0) {
                    // Too late; already played past this sequence
                    latePackets++
                    return
                }

                // Jump recovery if sender restarted or huge discontinuity (> 500 ms)
                if (abs(PacketCodec.compareSequence(sequence, highestReceivedSequence)) > 100) {
                    for (slot in slots) slot.occupied = false
                    playoutPrimed = false
                    nextPlaySequence = sequence
                    highestReceivedSequence = sequence
                } else if (PacketCodec.compareSequence(sequence, highestReceivedSequence) > 0) {
                    highestReceivedSequence = sequence
                }
            }

            // Cap backlog if buffer grew way past target + 25 ms
            val maxAllowedLead = getTargetPackets() + 5
            val lead = PacketCodec.compareSequence(highestReceivedSequence, nextPlaySequence)
            if (lead > maxAllowedLead) {
                val skipTo = (highestReceivedSequence - getTargetPackets()) and 0xFFFF_FFFFL
                purgeBelowUnsafe(skipTo)
                nextPlaySequence = skipTo
            }

            val index = (sequence % slotCount).toInt().let { if (it < 0) it + slotCount else it }
            val slot = slots[index]
            System.arraycopy(src, srcOffset, slot.data, 0, payloadLength)
            slot.sequence = sequence
            slot.captureTimestampNs = captureTimestampNs
            slot.payloadLength = payloadLength
            slot.occupied = true

            receivedInWindow++
            totalExpectedPackets++
        }
    }

    /**
     * Reads the next 5 ms PCM16 frame into [destOut].
     * Returns the captureTimestampNs of the packet if real audio was read, or -1L if PLC/waiting.
     */
    fun pollNextFrame(destOut: ByteArray): Long {
        synchronized(lock) {
            if (!initialized) {
                destOut.fill(0)
                return -1L
            }

            if (!playoutPrimed) {
                val queued = countQueuedFromUnsafe(nextPlaySequence)
                if (queued < getTargetPackets()) {
                    destOut.fill(0)
                    return -1L
                }
                playoutPrimed = true
            }

            val index = (nextPlaySequence % slotCount).toInt().let { if (it < 0) it + slotCount else it }
            val slot = slots[index]
            if (slot.occupied && slot.sequence == nextPlaySequence) {
                System.arraycopy(slot.data, 0, destOut, 0, slot.payloadLength)
                val ts = slot.captureTimestampNs
                slot.occupied = false
                nextPlaySequence = (nextPlaySequence + 1L) and 0xFFFF_FFFFL

                // Remember last stereo sample for smooth PLC fade if next packet drops
                if (slot.payloadLength >= 4) {
                    val lastOff = slot.payloadLength - 4
                    lastLeftSample = readInt16LE(destOut, lastOff)
                    lastRightSample = readInt16LE(destOut, lastOff + 2)
                }

                stableCleanPackets++
                maybeStepDownTargetUnsafe()
                return ts
            }

            // Packet missing at playout deadline: advance playout cursor if future packets exist
            val hasFuturePacket = PacketCodec.compareSequence(highestReceivedSequence, nextPlaySequence) > 0
            if (hasFuturePacket) {
                lostInWindow++
                totalExpectedPackets++
                recentLossesInWindow++
                stableCleanPackets = 0
                nextPlaySequence = (nextPlaySequence + 1L) and 0xFFFF_FFFFL

                // Do not permanently raise latency after a single isolated drop;
                // only step up if multiple drops occur in the current short window.
                if (autoAdaptive && recentLossesInWindow >= 3) {
                    stepUpTargetUnsafe()
                    recentLossesInWindow = 0
                }
            } else {
                // Reached end of queued packets (network stall) -> re-prime cleanly
                playoutPrimed = false
                stableCleanPackets = 0
            }

            applyFadeOutPlc(destOut)
            return -1L
        }
    }

    fun notifyAudioTrackUnderrun() {
        synchronized(lock) {
            stableCleanPackets = 0
            recentLossesInWindow += 2
            if (autoAdaptive && recentLossesInWindow >= 3) {
                stepUpTargetUnsafe()
                recentLossesInWindow = 0
            }
        }
    }

    private fun stepUpTargetUnsafe() {
        val idx = ALLOWED_TARGETS_MS.indexOf(targetMs)
        if (idx >= 0 && idx + 1 < ALLOWED_TARGETS_MS.size) {
            targetMs = ALLOWED_TARGETS_MS[idx + 1]
        }
    }

    private fun maybeStepDownTargetUnsafe() {
        if (!autoAdaptive) return
        // Decay recent loss counter gradually
        if (stableCleanPackets % 200L == 0L && recentLossesInWindow > 0) {
            recentLossesInWindow--
        }
        // Step down only after 4 seconds (800 x 5ms packets) of clean playback
        if (stableCleanPackets >= 800L) {
            stableCleanPackets = 0
            val idx = ALLOWED_TARGETS_MS.indexOf(targetMs)
            if (idx > 0 && targetMs > 10) {
                // Auto mode does not aggressively drop below 10 ms unless user explicitly sets 5 ms
                val jitterMs = ewmaJitterNs / 1_000_000.0
                if (jitterMs < (ALLOWED_TARGETS_MS[idx - 1] * 0.45)) {
                    targetMs = ALLOWED_TARGETS_MS[idx - 1]
                }
            }
        }
    }

    private fun applyFadeOutPlc(dest: ByteArray) {
        val frames = dest.size / 4
        if (lastLeftSample == 0 && lastRightSample == 0) {
            dest.fill(0)
            return
        }
        for (f in 0 until frames) {
            val gain = 1.0f - (f.toFloat() / frames.toFloat())
            val l = (lastLeftSample * gain).toInt().coerceIn(-32768, 32767)
            val r = (lastRightSample * gain).toInt().coerceIn(-32768, 32767)
            val off = f * 4
            dest[off] = (l and 0xFF).toByte()
            dest[off + 1] = ((l ushr 8) and 0xFF).toByte()
            dest[off + 2] = (r and 0xFF).toByte()
            dest[off + 3] = ((r ushr 8) and 0xFF).toByte()
        }
        lastLeftSample = 0
        lastRightSample = 0
    }

    private fun countQueuedFromUnsafe(startSeq: Long): Int {
        var count = 0
        for (slot in slots) {
            if (slot.occupied && PacketCodec.compareSequence(slot.sequence, startSeq) >= 0) {
                count++
            }
        }
        return count
    }

    private fun purgeBelowUnsafe(minSeq: Long) {
        for (slot in slots) {
            if (slot.occupied && PacketCodec.compareSequence(slot.sequence, minSeq) < 0) {
                slot.occupied = false
            }
        }
    }

    private fun readInt16LE(buf: ByteArray, offset: Int): Int {
        val lo = buf[offset].toInt() and 0xFF
        val hi = buf[offset + 1].toInt()
        return (hi shl 8) or lo
    }
}
