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
        jb.autoAdaptive = true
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
        jb.pollNextFrame(out) // missing 2 -> PLC fade
        assertEquals(15, jb.getTargetMs())
    }
}
