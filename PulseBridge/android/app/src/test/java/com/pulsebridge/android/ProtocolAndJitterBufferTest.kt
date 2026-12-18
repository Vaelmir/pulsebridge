package com.pulsebridge.android

import com.pulsebridge.android.audio.AdaptiveJitterBuffer
import com.pulsebridge.android.protocol.AudioEncodingFormat
import com.pulsebridge.android.protocol.MutablePacketHeader
import com.pulsebridge.android.protocol.PacketCodec
import com.pulsebridge.android.protocol.PacketFlags
import com.pulsebridge.android.protocol.PacketType
import com.pulsebridge.android.protocol.ProtocolConstants
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.UUID

class ProtocolAndJitterBufferTest {
    private val frameBytes = 960
    private val frameNs = 5_000_000L

    private fun packet(sequence: Int): ByteArray = ByteArray(frameBytes) { sequence.toByte() }

    private fun offer(jb: AdaptiveJitterBuffer, sequence: Int) {
        val captureNs = sequence.toLong() * frameNs
        jb.offerPacket(sequence.toLong(), captureNs, captureNs + sequence, packet(sequence), 0, frameBytes)
    }

    private fun feedClean(jb: AdaptiveJitterBuffer, frames: Int) {
        val out = ByteArray(frameBytes)
        var seq = 0L
        repeat(jb.getTargetPackets()) {
            offer(jb, seq.toInt())
            seq++
        }
        repeat(frames) {
            jb.pollNextFrame(out)
            offer(jb, seq.toInt())
            seq++
        }
    }

    @Test
    fun headerSerializationAndDeserializationMatchesSpec() {
        val sid = UUID.fromString("11223344-5566-7788-99aa-bbccddeeff00")
        val buf = ByteArray(ProtocolConstants.HEADER_SIZE)
        PacketCodec.writeHeader(
            buf,
            PacketType.AUDIO_DATA,
            PacketFlags.TEST_TONE,
            sid,
            0x01020304L,
            123456789L,
            48000,
            2,
            AudioEncodingFormat.PCM_S16LE,
            240
        )

        val parsed = MutablePacketHeader()
        assertTrue(PacketCodec.tryReadHeader(buf, buf.size, parsed))
        assertEquals(PacketType.AUDIO_DATA, parsed.packetType)
        assertEquals(PacketFlags.TEST_TONE, parsed.flags)
        assertTrue(parsed.matchesSession(sid))
        assertEquals(0x01020304L, parsed.sequenceNumber)
        assertEquals(123456789L, parsed.captureTimestampNs)
        assertEquals(48000, parsed.sampleRate)
        assertEquals(2, parsed.channelCount)
        assertEquals(240, parsed.frameCount)
        assertEquals(960, parsed.expectedAudioPayloadBytes())
    }

    @Test
    fun invalidMagicAndVersionAreRejected() {
        val buf = ByteArray(ProtocolConstants.HEADER_SIZE)
        PacketCodec.writeHeader(
            buf, PacketType.HEARTBEAT, 0, UUID.randomUUID(), 1L, 0L, 48000, 2, AudioEncodingFormat.PCM_S16LE, 0
        )
        val out = MutablePacketHeader()

        val badMagic = buf.copyOf()
        badMagic[0] = 'Z'.code.toByte()
        assertFalse(PacketCodec.tryReadHeader(badMagic, badMagic.size, out))

        val badVersion = buf.copyOf()
        badVersion[4] = 2
        assertFalse(PacketCodec.tryReadHeader(badVersion, badVersion.size, out))
    }

    @Test
    fun jitterBufferReordersOutOfOrderPackets() {
        val jb = AdaptiveJitterBuffer()
        jb.setManualTargetMs(10) // 2 packets to prime

        val p0 = ByteArray(960) { 10 }
        val p1 = ByteArray(960) { 20 }
        val p2 = ByteArray(960) { 30 }

        // Offer 0, then 2, then 1 (out of order)
        jb.offerPacket(0, 0L, 1_000_000L, p0, 0, 960)
        jb.offerPacket(2, 10_000_000L, 11_000_000L, p2, 0, 960)
        jb.offerPacket(1, 5_000_000L, 12_000_000L, p1, 0, 960)

        val out = ByteArray(960)
        assertTrue(jb.pollNextFrame(out) >= 0L)
        assertEquals(10.toByte(), out[0])

        assertTrue(jb.pollNextFrame(out) >= 0L)
        assertEquals(20.toByte(), out[0])

        assertTrue(jb.pollNextFrame(out) >= 0L)
        assertEquals(30.toByte(), out[0])
    }

    @Test
    fun singlePacketDropDoesNotPermanentlyIncreaseTargetLatency() {
        val jb = AdaptiveJitterBuffer()
        jb.setAutoAdaptive(true)
        jb.setManualTargetMs(15)

        val pkt = ByteArray(960) { 1 }
        jb.offerPacket(0, 0L, 0L, pkt, 0, 960)
        jb.offerPacket(1, 5_000_000L, 5_000_000L, pkt, 0, 960)
        // Skip seq 2, send seq 3 and 4
        jb.offerPacket(3, 15_000_000L, 15_000_000L, pkt, 0, 960)
        jb.offerPacket(4, 20_000_000L, 20_000_000L, pkt, 0, 960)

        val out = ByteArray(960)
        jb.pollNextFrame(out) // 0
        jb.pollNextFrame(out) // 1
        jb.pollNextFrame(out) // missing 2 -> crossfade/PLC
        assertEquals(15, jb.getTargetMs())
    }

    @Test
    fun initialPrimingWaitsForTargetBacklog() {
        val jb = AdaptiveJitterBuffer(autoFloorMs = 20)
        jb.setManualTargetMs(20) // 4 packets to prime

        val out = ByteArray(frameBytes)
        offer(jb, 0)
        offer(jb, 1)
        offer(jb, 2)

        assertEquals(-1L, jb.pollNextFrame(out))
        assertTrue(out.contentEquals(ByteArray(frameBytes)))

        offer(jb, 3)
        val ts = jb.pollNextFrame(out)
        assertTrue(ts >= 0L)
        assertEquals(0, out[0].toInt() and 0xFF)
    }

    @Test
    fun queueExhaustionHoldsLastFrameInsteadOfSilence() {
        val jb = AdaptiveJitterBuffer(autoFloorMs = 20)
        jb.setManualTargetMs(20)

        repeat(4) { offer(jb, it) }
        val out = ByteArray(frameBytes)
        repeat(4) { assertTrue(jb.pollNextFrame(out) >= 0L) }
        assertEquals(3, out[0].toInt() and 0xFF)

        repeat(10) {
            assertEquals(-1L, jb.pollNextFrame(out))
            assertTrue(out.contentEquals(packet(3)))
        }
    }

    @Test
    fun isolatedLossCrossfadesThenResumes() {
        val jb = AdaptiveJitterBuffer(autoFloorMs = 20)
        jb.setManualTargetMs(20)

        offer(jb, 0)
        offer(jb, 1)
        offer(jb, 2)
        offer(jb, 4) // sequence 3 is lost

        val out = ByteArray(frameBytes)
        assertTrue(jb.pollNextFrame(out) >= 0L)
        assertEquals(0, out[0].toInt() and 0xFF)
        assertTrue(jb.pollNextFrame(out) >= 0L)
        assertEquals(1, out[0].toInt() and 0xFF)
        assertTrue(jb.pollNextFrame(out) >= 0L)
        assertEquals(2, out[0].toInt() and 0xFF)

        // Missing 3: crossfade from frame 2 into frame 4, not silence and not a hard copy.
        assertEquals(-1L, jb.pollNextFrame(out))
        assertFalse(out.contentEquals(packet(2)))
        assertFalse(out.contentEquals(packet(4)))
        assertFalse(out.contentEquals(ByteArray(frameBytes)))

        // Frame 4 resumes in full after the one-frame crossfade.
        val ts = jb.pollNextFrame(out)
        assertTrue(ts >= 0L)
        assertEquals(4, out[0].toInt() and 0xFF)
    }

    @Test
    fun consecutiveLossHoldsAndResumes() {
        val jb = AdaptiveJitterBuffer(autoFloorMs = 20)
        jb.setManualTargetMs(20)

        offer(jb, 0)
        offer(jb, 1)
        offer(jb, 2)
        offer(jb, 6) // sequences 3, 4, 5 are lost
        offer(jb, 7)
        offer(jb, 8)

        val out = ByteArray(frameBytes)
        repeat(3) { assertTrue(jb.pollNextFrame(out) >= 0L) }
        assertEquals(2, out[0].toInt() and 0xFF)

        // First gap frame holds; subsequent gap frames keep holding the last real frame.
        assertEquals(-1L, jb.pollNextFrame(out))
        assertEquals(2, out[0].toInt() and 0xFF)
        assertEquals(-1L, jb.pollNextFrame(out))
        assertEquals(2, out[0].toInt() and 0xFF)
        assertEquals(-1L, jb.pollNextFrame(out))
        assertEquals(2, out[0].toInt() and 0xFF)

        // Audio resumes with a short crossfade from the held frame into the next real frame.
        val ts = jb.pollNextFrame(out)
        assertTrue(ts >= 0L)
        assertEquals(6, ts / frameNs)
        assertFalse(out.contentEquals(packet(2)))
        assertFalse(out.contentEquals(packet(6)))

        // The frame after the gap plays in full.
        val nextTs = jb.pollNextFrame(out)
        assertTrue(nextTs >= 0L)
        assertEquals(7, nextTs / frameNs)
        assertEquals(7, out[0].toInt() and 0xFF)
    }

    @Test
    fun sequenceJumpRePrimingCrossfades() {
        val jb = AdaptiveJitterBuffer(autoFloorMs = 20)
        jb.setManualTargetMs(20)

        repeat(4) { offer(jb, it) }
        val out = ByteArray(frameBytes)
        repeat(4) { assertTrue(jb.pollNextFrame(out) >= 0L) }
        assertEquals(3, out[0].toInt() and 0xFF)

        // Sender restart: jump far ahead.
        offer(jb, 1000)
        offer(jb, 1001)
        offer(jb, 1002)
        offer(jb, 1003)

        // Re-prime with a full-frame crossfade from the last old frame.
        // The crossfaded frame is still real audio, so it reports its capture time.
        val ts = jb.pollNextFrame(out)
        assertTrue(ts >= 0L)
        assertEquals(1000, ts / frameNs)
        assertFalse(out.contentEquals(packet(3)))
        assertFalse(out.contentEquals(packet(1000)))
        assertFalse(out.contentEquals(ByteArray(frameBytes)))

        val nextTs = jb.pollNextFrame(out)
        assertTrue(nextTs >= 0L)
        assertEquals(1001 and 0xFF, out[0].toInt() and 0xFF)
    }

    @Test
    fun backlogHysteresisRePrime() {
        // Use a small hysteresis to exercise the re-prime path deterministically;
        // production defaults to 200 ms so a stable lead does not re-prime.
        val jb = AdaptiveJitterBuffer(autoFloorMs = 20, reprimeHysteresisMs = 20)
        jb.setManualTargetMs(20) // target 4 packets, hysteresis 4 packets

        repeat(4) { offer(jb, it) }
        val out = ByteArray(frameBytes)
        repeat(2) { assertTrue(jb.pollNextFrame(out) >= 0L) }
        assertEquals(1, out[0].toInt() and 0xFF)

        // Build a lead past target + hysteresis (8 packets); the re-prime fires at seq 11.
        for (s in 4..13) offer(jb, s)

        // Old packets below the target window were purged; the window starts at 7.
        assertEquals(7, jb.getBufferedPackets())

        // Re-prime with a crossfade from frame 1 into the new window (starts at 7).
        val ts = jb.pollNextFrame(out)
        assertTrue(ts >= 0L)
        assertEquals(7, ts / frameNs)
        assertFalse(out.contentEquals(packet(1)))
        assertFalse(out.contentEquals(packet(7)))
        assertFalse(out.contentEquals(ByteArray(frameBytes)))

        val nextTs = jb.pollNextFrame(out)
        assertTrue(nextTs >= 0L)
        assertEquals(8, out[0].toInt() and 0xFF)
    }

    @Test
    fun stableBacklogDoesNotRePrime() {
        val jb = AdaptiveJitterBuffer(autoFloorMs = 20) // default 200 ms hysteresis
        jb.setManualTargetMs(10) // 2 packets

        repeat(2) { offer(jb, it) }
        val out = ByteArray(frameBytes)
        repeat(2) { assertTrue(jb.pollNextFrame(out) >= 0L) }
        assertEquals(1, out[0].toInt() and 0xFF)

        // A stable ~70-75 ms lead must not re-prime or insert a crossfade.
        for (s in 2..17) offer(jb, s)

        assertEquals(0L, jb.getRePrimeCount())
        val ts = jb.pollNextFrame(out)
        assertTrue(ts >= 0L)
        assertEquals(2, ts / frameNs)
        assertEquals(2, out[0].toInt() and 0xFF)
    }

    @Test
    fun autoFloorPreventsStepDownBelowTwentyMs() {
        val jb = AdaptiveJitterBuffer(autoFloorMs = 20)
        jb.setAutoAdaptive(true)
        jb.setManualTargetMs(30)
        jb.setAutoAdaptive(true)

        feedClean(jb, 2400)

        assertEquals(20, jb.getTargetMs())
    }

    @Test
    fun manualTargetFreezesAutoStepping() {
        val jb = AdaptiveJitterBuffer(autoFloorMs = 5)
        jb.setAutoAdaptive(true)
        jb.setManualTargetMs(15)

        feedClean(jb, 2400)

        assertEquals(15, jb.getTargetMs())
    }

    @Test
    fun autoFloorSnapsTargetAndManualOverrideProtectsIt() {
        val jb = AdaptiveJitterBuffer(autoFloorMs = 20)
        jb.setAutoAdaptive(true)
        assertEquals(15, jb.getTargetMs())

        jb.setAutoFloorMs(20)
        assertEquals(20, jb.getTargetMs())

        jb.setManualTargetMs(10)
        assertEquals(10, jb.getTargetMs())
    }
}