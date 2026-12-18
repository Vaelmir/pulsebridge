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
 * - Conceals losses by holding the last real frame, with a short crossfade when
 *   audio resumes. A full re-prime only happens on a genuine discontinuity or
 *   when the backlog exceeds the target plus a hysteresis window.
 * - Logging and lock-hold diagnostics are optional so production can stay lean.
 */
class AdaptiveJitterBuffer(
    private val slotCount: Int = 64,
    private val packetBytes: Int = ProtocolConstants.PRIMARY_PAYLOAD_BYTES,
    private val packetDurationMs: Int = 5,
    private val autoFloorMs: Int = DEFAULT_AUTO_FLOOR_MS,
    private val reprimeHysteresisMs: Int = DEFAULT_REPRIME_HYSTERESIS_MS,
    private val reprimeCooldownMs: Long = DEFAULT_REPRIME_COOLDOWN_MS,
    private val logger: ((String, String) -> Unit)? = null
) {
    companion object {
        val ALLOWED_TARGETS_MS = listOf(5, 10, 15, 20, 30, 50)
        const val DEFAULT_TARGET_MS = 15
        const val DEFAULT_AUTO_FLOOR_MS = 20
        const val DEFAULT_REPRIME_HYSTERESIS_MS = 200
        const val DEFAULT_REPRIME_COOLDOWN_MS = 1500L
        const val SEQ_JUMP_PACKETS = 100
        const val MAX_CONCEAL_FRAMES = 40
        private const val SEQUENCE_MASK = 0xFFFF_FFFFL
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
    private val lastFrame = ByteArray(packetBytes)
    private val frameCount = packetBytes / 4
    private val shortFadeFrames = (frameCount / 4).coerceAtLeast(1)

    @Volatile
    private var autoAdaptive = true

    @Volatile
    private var targetMs: Int = DEFAULT_TARGET_MS

    private var minAutoTargetMs = autoFloorMs.coerceIn(5, 50)
    private var manualOverride = false
    private var initialized = false
    private var primed = false
    private var nextPlaySequence = 0L
    private var highestReceivedSequence = 0L
    private var lastArrivalNs = 0L
    private var lastCaptureNs = 0L
    private var ewmaJitterNs = 0.0
    private var gapFrames = 0
    private var suppressNextCrossfade = false
    private var pendingReplayCrossfade = false
    private var stallLogged = false
    private var lastBacklogRePrimeNs = 0L

    // Telemetry counters
    private var totalExpectedPackets = 0L
    private var receivedInWindow = 0L
    private var lostInWindow = 0L
    private var latePackets = 0L
    private var stableCleanPackets = 0L
    private var recentLossesInWindow = 0
    private var concealmentFrames = 0L
    private var rePrimeCount = 0L
    private var maxLockHoldNs = 0L
    private var lockHoldTotalNs = 0L
    private var lockHoldCount = 0L

    fun setManualTargetMs(ms: Int) {
        val clamped = ALLOWED_TARGETS_MS.minByOrNull { abs(it - ms) } ?: DEFAULT_TARGET_MS
        synchronized(lock) {
            targetMs = clamped
            manualOverride = true
        }
    }

    fun setAutoAdaptive(enabled: Boolean) {
        synchronized(lock) {
            autoAdaptive = enabled
            if (enabled) manualOverride = false
        }
    }

    fun setAutoFloorMs(ms: Int) {
        synchronized(lock) {
            minAutoTargetMs = ms.coerceIn(5, 50)
            if (autoAdaptive && !manualOverride && targetMs < minAutoTargetMs) {
                val previous = targetMs
                targetMs = minAutoTargetMs
                logEvent("Jitter", "Auto floor raised target $previous -> $minAutoTargetMs ms")
            }
        }
    }

    fun getTargetMs(): Int = targetMs
    fun getTargetPackets(): Int = (targetMs / packetDurationMs).coerceAtLeast(1)
    fun getJitterMicros(): Int = (ewmaJitterNs / 1000.0).toInt().coerceAtLeast(0)
    fun getLatePackets(): Long = synchronized(lock) { latePackets }
    fun getAutoFloorMs(): Int = minAutoTargetMs
    fun getRePrimeCount(): Long = synchronized(lock) { rePrimeCount }
    fun getConcealmentFrames(): Long = synchronized(lock) { concealmentFrames }
    fun getMaxLockHoldMicros(): Long = synchronized(lock) { maxLockHoldNs / 1000L }
    fun getAvgLockHoldMicros(): Long = synchronized(lock) {
        if (lockHoldCount == 0L) 0 else lockHoldTotalNs / lockHoldCount / 1000L
    }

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
            primed = false
            nextPlaySequence = 0L
            highestReceivedSequence = 0L
            lastArrivalNs = 0L
            lastCaptureNs = 0L
            ewmaJitterNs = 0.0
            gapFrames = 0
            suppressNextCrossfade = false
            pendingReplayCrossfade = false
            stallLogged = false
            lastBacklogRePrimeNs = 0L
            lastFrame.fill(0)
            totalExpectedPackets = 0L
            receivedInWindow = 0L
            lostInWindow = 0L
            latePackets = 0L
            stableCleanPackets = 0L
            recentLossesInWindow = 0
            concealmentFrames = 0L
            rePrimeCount = 0L
            maxLockHoldNs = 0L
            lockHoldTotalNs = 0L
            lockHoldCount = 0L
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
                primed = false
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
                if (primed && diffFromNext < 0) {
                    // Too late; already played past this sequence
                    latePackets++
                    return
                }

                // Jump recovery if sender restarted or huge discontinuity (> 500 ms)
                if (abs(PacketCodec.compareSequence(sequence, highestReceivedSequence)) > SEQ_JUMP_PACKETS) {
                    val previousHighest = highestReceivedSequence
                    for (slot in slots) slot.occupied = false
                    primed = false
                    pendingReplayCrossfade = true
                    gapFrames = 0
                    suppressNextCrossfade = false
                    nextPlaySequence = sequence
                    highestReceivedSequence = sequence
                    rePrimeCount++
                    logEvent(
                        "Jitter",
                        "Re-prime (sequence jump) seq=$sequence backlog=0 wasHighest=$previousHighest"
                    )
                } else {
                    if (PacketCodec.compareSequence(sequence, highestReceivedSequence) > 0) {
                        highestReceivedSequence = sequence
                    }

                    // Backlog hysteresis: only fast-forward on a large, sustained backlog
                    // (target + 200 ms by default). A stable lead near the target must
                    // not re-prime repeatedly; each re-prime inserts an audible crossfade.
                    if (primed) {
                        val targetPackets = getTargetPackets()
                        val hysteresisPackets = reprimeHysteresisMs / packetDurationMs
                        val lead = PacketCodec.compareSequence(highestReceivedSequence, nextPlaySequence)
                        val nowNs = System.nanoTime()
                        val cooldownReady = nowNs - lastBacklogRePrimeNs >= reprimeCooldownMs * 1_000_000L
                        if (lead > targetPackets + hysteresisPackets && cooldownReady) {
                            val windowStart = (highestReceivedSequence - targetPackets) and SEQUENCE_MASK
                            var newPlaySequence = -1L
                            for (slot in slots) {
                                if (slot.occupied && PacketCodec.compareSequence(slot.sequence, windowStart) >= 0) {
                                    if (newPlaySequence < 0L ||
                                        PacketCodec.compareSequence(slot.sequence, newPlaySequence) < 0
                                    ) {
                                        newPlaySequence = slot.sequence
                                    }
                                }
                            }
                            if (newPlaySequence >= 0L &&
                                PacketCodec.compareSequence(newPlaySequence, nextPlaySequence) > 0
                            ) {
                                purgeBelowUnsafe(newPlaySequence)
                                nextPlaySequence = newPlaySequence
                                primed = false
                                pendingReplayCrossfade = true
                                gapFrames = 0
                                suppressNextCrossfade = false
                                lastBacklogRePrimeNs = nowNs
                                rePrimeCount++
                                logEvent(
                                    "Jitter",
                                    "Re-prime (backlog hysteresis) seq=$newPlaySequence " +
                                        "highest=$highestReceivedSequence lead=${lead}pk/${lead * packetDurationMs}ms " +
                                        "threshold=${(targetPackets + hysteresisPackets) * packetDurationMs}ms target=$targetMs"
                                )
                            }
                        }
                    }
                }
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
        val lockStartNs = System.nanoTime()
        synchronized(lock) {
            if (!initialized) {
                destOut.fill(0)
                recordLockHold(lockStartNs)
                return -1L
            }

            if (!primed) {
                if (!hasBacklogFromUnsafe(nextPlaySequence)) {
                    destOut.fill(0)
                    recordLockHold(lockStartNs)
                    return -1L
                }
                primed = true
            }

            val slot = slots[indexOfUnsafe(nextPlaySequence)]
            if (slot.occupied && slot.sequence == nextPlaySequence) {
                val payload = slot.payloadLength.coerceAtMost(packetBytes)
                val fadeFrames = when {
                    gapFrames >= MAX_CONCEAL_FRAMES -> frameCount
                    gapFrames > 0 && !suppressNextCrossfade -> shortFadeFrames.coerceAtMost(frameCount)
                    gapFrames > 0 && suppressNextCrossfade -> {
                        suppressNextCrossfade = false
                        0
                    }
                    pendingReplayCrossfade -> {
                        pendingReplayCrossfade = false
                        frameCount
                    }
                    else -> 0
                }

                if (fadeFrames > 0) {
                    crossfadeFrames(destOut, lastFrame, slot.data, fadeFrames, payload)
                } else {
                    System.arraycopy(slot.data, 0, destOut, 0, payload)
                }
                if (payload < destOut.size) destOut.fill(0, payload, destOut.size)
                System.arraycopy(slot.data, 0, lastFrame, 0, payload)
                if (payload < lastFrame.size) lastFrame.fill(0, payload, lastFrame.size)

                val ts = slot.captureTimestampNs
                slot.occupied = false
                nextPlaySequence = (nextPlaySequence + 1L) and SEQUENCE_MASK
                gapFrames = 0
                stableCleanPackets++
                maybeStepDownTargetUnsafe()
                recordLockHold(lockStartNs)
                return ts
            }

            // Packet missing at the playout cursor.
            val hasFuture = PacketCodec.compareSequence(highestReceivedSequence, nextPlaySequence) > 0
            if (hasFuture) {
                lostInWindow++
                totalExpectedPackets++
                recentLossesInWindow++
                stableCleanPackets = 0
                nextPlaySequence = (nextPlaySequence + 1L) and SEQUENCE_MASK

                if (gapFrames == 0) {
                    val nextSlot = slots[indexOfUnsafe(nextPlaySequence)]
                    if (nextSlot.occupied && nextSlot.sequence == nextPlaySequence) {
                        // Isolated loss: crossfade the held frame into the next real frame.
                        crossfadeFrames(
                            destOut,
                            lastFrame,
                            nextSlot.data,
                            frameCount,
                            nextSlot.payloadLength.coerceAtMost(packetBytes)
                        )
                        gapFrames = 1
                        suppressNextCrossfade = true
                    } else {
                        // Start of a longer run: hold and crossfade when it closes.
                        System.arraycopy(lastFrame, 0, destOut, 0, packetBytes)
                        gapFrames = 1
                        suppressNextCrossfade = false
                    }
                } else {
                    // Consecutive losses: keep holding the last real frame.
                    System.arraycopy(lastFrame, 0, destOut, 0, packetBytes)
                    gapFrames++
                }

                if (autoAdaptive && recentLossesInWindow >= 3) {
                    stepUpTargetUnsafe()
                    recentLossesInWindow = 0
                }
                concealmentFrames++
                recordLockHold(lockStartNs)
                return -1L
            }

            // Stalled: nothing at or after the playout cursor. Hold instead of
            // resetting priming; only fade to silence after a long gap.
            if (gapFrames < MAX_CONCEAL_FRAMES) {
                System.arraycopy(lastFrame, 0, destOut, 0, packetBytes)
                gapFrames++
            } else {
                destOut.fill(0)
                if (!stallLogged) {
                    stallLogged = true
                    logEvent("Jitter", "Stall exceeded ${MAX_CONCEAL_FRAMES * packetDurationMs} ms; outputting silence")
                }
                gapFrames = MAX_CONCEAL_FRAMES
            }
            concealmentFrames++
            recordLockHold(lockStartNs)
            return -1L
        }
    }

    fun notifyAudioTrackUnderrun() {
        synchronized(lock) {
            stableCleanPackets = 0
            recentLossesInWindow += 2
            if (autoAdaptive && !manualOverride && recentLossesInWindow >= 3) {
                stepUpTargetUnsafe()
                recentLossesInWindow = 0
            }
        }
    }

    private fun stepUpTargetUnsafe() {
        val idx = ALLOWED_TARGETS_MS.indexOf(targetMs)
        if (idx >= 0 && idx + 1 < ALLOWED_TARGETS_MS.size) {
            val previous = targetMs
            targetMs = ALLOWED_TARGETS_MS[idx + 1]
            logEvent("Jitter", "Auto step up $previous -> $targetMs ms")
        }
    }

    private fun maybeStepDownTargetUnsafe() {
        if (!autoAdaptive || manualOverride) return
        // Decay recent loss counter gradually
        if (stableCleanPackets % 200L == 0L && recentLossesInWindow > 0) {
            recentLossesInWindow--
        }
        // Step down only after 4 seconds (800 x 5ms packets) of clean playback
        if (stableCleanPackets >= 800L) {
            stableCleanPackets = 0
            val idx = ALLOWED_TARGETS_MS.indexOf(targetMs)
            if (idx > 0 && targetMs > minAutoTargetMs) {
                val jitterMs = ewmaJitterNs / 1_000_000.0
                if (jitterMs < (ALLOWED_TARGETS_MS[idx - 1] * 0.45)) {
                    val previous = targetMs
                    targetMs = ALLOWED_TARGETS_MS[idx - 1]
                    logEvent("Jitter", "Auto step down $previous -> $targetMs ms (jitter=${"%.2f".format(jitterMs)} ms)")
                }
            }
        }
    }

    private fun hasBacklogFromUnsafe(startSeq: Long): Boolean {
        if (PacketCodec.compareSequence(highestReceivedSequence, startSeq) < 0) return false
        val first = slots[indexOfUnsafe(startSeq)]
        if (!first.occupied || first.sequence != startSeq) return false
        var count = 0
        for (slot in slots) {
            if (slot.occupied && PacketCodec.compareSequence(slot.sequence, startSeq) >= 0) count++
        }
        return count >= getTargetPackets()
    }

    private fun indexOfUnsafe(sequence: Long): Int {
        val index = (sequence % slotCount).toInt()
        return if (index < 0) index + slotCount else index
    }

    private fun purgeBelowUnsafe(minSeq: Long) {
        for (slot in slots) {
            if (slot.occupied && PacketCodec.compareSequence(slot.sequence, minSeq) < 0) {
                slot.occupied = false
            }
        }
    }

    private fun crossfadeFrames(
        dest: ByteArray,
        before: ByteArray,
        after: ByteArray,
        fadeFrames: Int,
        payload: Int
    ) {
        val frames = payload / 4
        val fade = fadeFrames.coerceIn(0, frames)
        for (f in 0 until frames) {
            val gain = if (f < fade) f.toFloat() / fade.toFloat() else 1f
            val off = f * 4
            val aLeft = readInt16LE(before, off)
            val bLeft = readInt16LE(after, off)
            val aRight = readInt16LE(before, off + 2)
            val bRight = readInt16LE(after, off + 2)
            val left = (aLeft * (1f - gain) + bLeft * gain).toInt().coerceIn(-32768, 32767)
            val right = (aRight * (1f - gain) + bRight * gain).toInt().coerceIn(-32768, 32767)
            dest[off] = (left and 0xFF).toByte()
            dest[off + 1] = ((left ushr 8) and 0xFF).toByte()
            dest[off + 2] = (right and 0xFF).toByte()
            dest[off + 3] = ((right ushr 8) and 0xFF).toByte()
        }
        if (payload < dest.size) dest.fill(0, payload, dest.size)
    }

    private fun recordLockHold(startNs: Long) {
        val holdNs = System.nanoTime() - startNs
        if (holdNs > maxLockHoldNs) maxLockHoldNs = holdNs
        lockHoldTotalNs += holdNs
        lockHoldCount++
    }

    private fun logEvent(category: String, message: String) {
        logger?.invoke(category, message)
    }

    private fun readInt16LE(buf: ByteArray, offset: Int): Int {
        val lo = buf[offset].toInt() and 0xFF
        val hi = buf[offset + 1].toInt()
        return (hi shl 8) or lo
    }
}