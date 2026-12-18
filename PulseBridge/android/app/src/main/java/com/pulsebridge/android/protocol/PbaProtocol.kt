package com.pulsebridge.android.protocol

import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.StandardCharsets
import java.util.UUID

object ProtocolConstants {
    const val HEADER_SIZE = 44
    const val PROTOCOL_VERSION: Byte = 1
    const val DEFAULT_UDP_PORT = 39200
    const val DEFAULT_USB_TCP_PORT = 39201
    const val PRIMARY_SAMPLE_RATE = 48_000
    const val PRIMARY_CHANNELS = 2
    const val PRIMARY_FRAMES_PER_PACKET = 240 // 5 ms @ 48 kHz
    const val PRIMARY_PAYLOAD_BYTES = PRIMARY_FRAMES_PER_PACKET * PRIMARY_CHANNELS * 2 // 960 bytes
    const val MAX_UDP_DATAGRAM_BYTES = 1200
    val MAGIC_BYTES = byteArrayOf('P'.code.toByte(), 'B'.code.toByte(), 'A'.code.toByte(), '1'.code.toByte())
    val ZERO_SESSION_ID = UUID(0L, 0L)
}

enum class PacketType(val code: Byte) {
    DISCOVER_REQUEST(0x01),
    DISCOVER_RESPONSE(0x02),
    CONNECT_REQUEST(0x03),
    CONNECT_ACCEPTED(0x04),
    CONNECT_REJECTED(0x05),
    AUDIO_DATA(0x06),
    HEARTBEAT(0x07),
    HEARTBEAT_RESPONSE(0x08),
    STREAM_STATS(0x09),
    DISCONNECT(0x0A);

    companion object {
        fun fromByte(b: Byte): PacketType? = entries.firstOrNull { it.code == b }
    }
}

object PacketFlags {
    const val NONE: Int = 0x0000
    const val TEST_TONE: Int = 0x0001
    const val RESAMPLED: Int = 0x0002
    const val USB_TRANSPORT: Int = 0x0004
    const val SILENCE: Int = 0x0008
}

enum class AudioEncodingFormat(val code: Byte) {
    PCM_S16LE(1),
    OPUS_RESERVED(2);

    companion object {
        fun fromByte(b: Byte): AudioEncodingFormat? = entries.firstOrNull { it.code == b }
    }
}

class MutablePacketHeader {
    var protocolVersion: Byte = 0
    var packetType: PacketType? = null
    var flags: Int = 0
    var sessionMsb: Long = 0L
    var sessionLsb: Long = 0L
    var sequenceNumber: Long = 0L // unsigned 32-bit held in Long
    var captureTimestampNs: Long = 0L
    var sampleRate: Int = 0
    var channelCount: Int = 0
    var audioFormat: Byte = 0
    var frameCount: Int = 0

    fun matchesSession(sessionId: UUID): Boolean =
        sessionMsb == sessionId.mostSignificantBits && sessionLsb == sessionId.leastSignificantBits

    fun expectedAudioPayloadBytes(): Int =
        if (packetType == PacketType.AUDIO_DATA && audioFormat == AudioEncodingFormat.PCM_S16LE.code) {
            frameCount * channelCount * 2
        } else 0
}

data class DiscoveredHost(
    val address: String,
    val port: Int,
    val machineName: String,
    val busy: Boolean,
    val sampleRate: Int,
    val channelCount: Int,
    val lastSeenMs: Long = System.currentTimeMillis()
)

data class ConnectAcceptedPayload(
    val sessionId: UUID,
    val sampleRate: Int,
    val channels: Int,
    val audioFormat: AudioEncodingFormat,
    val framesPerPacket: Int,
    val machineName: String
)

data class HeartbeatResponsePayload(
    val echoedClientSendNs: Long,
    val serverReceiveNs: Long,
    val serverSendNs: Long,
    val senderLossPermille: Int,
    val senderQueueDepthFrames: Int
)

object PacketCodec {
    fun writeHeader(
        dest: ByteArray,
        packetType: PacketType,
        flags: Int,
        sessionId: UUID,
        sequenceNumber: Long,
        captureTimestampNs: Long,
        sampleRate: Int,
        channelCount: Int,
        audioFormat: AudioEncodingFormat,
        frameCount: Int
    ): Int {
        require(dest.size >= ProtocolConstants.HEADER_SIZE)
        System.arraycopy(ProtocolConstants.MAGIC_BYTES, 0, dest, 0, 4)
        dest[4] = ProtocolConstants.PROTOCOL_VERSION
        dest[5] = packetType.code
        putShortBE(dest, 6, flags)
        putLongBE(dest, 8, sessionId.mostSignificantBits)
        putLongBE(dest, 16, sessionId.leastSignificantBits)
        putIntBE(dest, 24, sequenceNumber.toInt())
        putLongBE(dest, 28, captureTimestampNs)
        putIntBE(dest, 36, sampleRate)
        dest[40] = channelCount.toByte()
        dest[41] = audioFormat.code
        putShortBE(dest, 42, frameCount)
        return ProtocolConstants.HEADER_SIZE
    }

    /**
     * Zero-allocation header parser used on the real-time receiver hot path.
     */
    fun tryReadHeader(src: ByteArray, length: Int, out: MutablePacketHeader): Boolean {
        if (length < ProtocolConstants.HEADER_SIZE) return false
        if (src[0] != ProtocolConstants.MAGIC_BYTES[0] ||
            src[1] != ProtocolConstants.MAGIC_BYTES[1] ||
            src[2] != ProtocolConstants.MAGIC_BYTES[2] ||
            src[3] != ProtocolConstants.MAGIC_BYTES[3]
        ) return false

        val version = src[4]
        if (version != ProtocolConstants.PROTOCOL_VERSION) return false
        val type = PacketType.fromByte(src[5]) ?: return false

        out.protocolVersion = version
        out.packetType = type
        out.flags = getUShortBE(src, 6)
        out.sessionMsb = getLongBE(src, 8)
        out.sessionLsb = getLongBE(src, 16)
        out.sequenceNumber = getIntBE(src, 24).toLong() and 0xFFFF_FFFFL
        out.captureTimestampNs = getLongBE(src, 28)
        out.sampleRate = getIntBE(src, 36)
        out.channelCount = src[40].toInt() and 0xFF
        out.audioFormat = src[41]
        out.frameCount = getUShortBE(src, 42)
        return true
    }

    fun buildDiscoverRequest(replyPort: Int, deviceName: String): ByteArray {
        val nameBytes = encodeBoundedUtf8(deviceName, 128)
        val total = ProtocolConstants.HEADER_SIZE + 3 + nameBytes.size
        val buf = ByteArray(total)
        writeHeader(
            buf,
            PacketType.DISCOVER_REQUEST,
            PacketFlags.NONE,
            ProtocolConstants.ZERO_SESSION_ID,
            0L,
            0L,
            ProtocolConstants.PRIMARY_SAMPLE_RATE,
            ProtocolConstants.PRIMARY_CHANNELS,
            AudioEncodingFormat.PCM_S16LE,
            0
        )
        putShortBE(buf, ProtocolConstants.HEADER_SIZE, replyPort)
        buf[ProtocolConstants.HEADER_SIZE + 2] = nameBytes.size.toByte()
        System.arraycopy(nameBytes, 0, buf, ProtocolConstants.HEADER_SIZE + 3, nameBytes.size)
        return buf
    }

    fun tryReadDiscoverResponse(src: ByteArray, length: Int, sourceIp: String): DiscoveredHost? {
        val offset = ProtocolConstants.HEADER_SIZE
        if (length < offset + 9) return null
        val port = getUShortBE(src, offset)
        val busy = src[offset + 2].toInt() != 0
        val sampleRate = getIntBE(src, offset + 3)
        val channels = src[offset + 7].toInt() and 0xFF
        val nameLen = src[offset + 8].toInt() and 0xFF
        if (length < offset + 9 + nameLen) return null
        val name = String(src, offset + 9, nameLen, StandardCharsets.UTF_8)
        return DiscoveredHost(sourceIp, port, name, busy, sampleRate, channels)
    }

    fun buildConnectRequest(listenPort: Int, preferredSampleRate: Int, preferredChannels: Int, deviceName: String): ByteArray {
        val nameBytes = encodeBoundedUtf8(deviceName, 128)
        val total = ProtocolConstants.HEADER_SIZE + 8 + nameBytes.size
        val buf = ByteArray(total)
        writeHeader(
            buf,
            PacketType.CONNECT_REQUEST,
            PacketFlags.NONE,
            ProtocolConstants.ZERO_SESSION_ID,
            0L,
            0L,
            preferredSampleRate,
            preferredChannels,
            AudioEncodingFormat.PCM_S16LE,
            0
        )
        val offset = ProtocolConstants.HEADER_SIZE
        putShortBE(buf, offset, listenPort)
        putIntBE(buf, offset + 2, preferredSampleRate)
        buf[offset + 6] = preferredChannels.toByte()
        buf[offset + 7] = nameBytes.size.toByte()
        System.arraycopy(nameBytes, 0, buf, offset + 8, nameBytes.size)
        return buf
    }

    fun tryReadConnectAccepted(src: ByteArray, length: Int, header: MutablePacketHeader): ConnectAcceptedPayload? {
        val offset = ProtocolConstants.HEADER_SIZE
        if (length < offset + 9) return null
        val rate = getIntBE(src, offset)
        val channels = src[offset + 4].toInt() and 0xFF
        val fmt = AudioEncodingFormat.fromByte(src[offset + 5]) ?: return null
        val frames = getUShortBE(src, offset + 6)
        val nameLen = src[offset + 8].toInt() and 0xFF
        if (length < offset + 9 + nameLen) return null
        val name = String(src, offset + 9, nameLen, StandardCharsets.UTF_8)
        return ConnectAcceptedPayload(
            sessionId = UUID(header.sessionMsb, header.sessionLsb),
            sampleRate = rate,
            channels = channels,
            audioFormat = fmt,
            framesPerPacket = frames,
            machineName = name
        )
    }

    fun tryReadConnectRejected(src: ByteArray, length: Int): String? {
        val offset = ProtocolConstants.HEADER_SIZE
        if (length < offset + 2) return null
        val msgLen = src[offset + 1].toInt() and 0xFF
        if (length < offset + 2 + msgLen) return null
        return String(src, offset + 2, msgLen, StandardCharsets.UTF_8)
    }

    fun writeHeartbeatInto(
        dest: ByteArray,
        sessionId: UUID,
        seq: Long,
        clientSendNs: Long,
        lastServerTsNs: Long,
        lastAckedSeq: Long,
        targetBufferMicros: Int
    ): Int {
        writeHeader(
            dest,
            PacketType.HEARTBEAT,
            PacketFlags.NONE,
            sessionId,
            seq,
            clientSendNs,
            ProtocolConstants.PRIMARY_SAMPLE_RATE,
            ProtocolConstants.PRIMARY_CHANNELS,
            AudioEncodingFormat.PCM_S16LE,
            0
        )
        val offset = ProtocolConstants.HEADER_SIZE
        putLongBE(dest, offset, clientSendNs)
        putLongBE(dest, offset + 8, lastServerTsNs)
        putIntBE(dest, offset + 16, lastAckedSeq.toInt())
        putIntBE(dest, offset + 20, targetBufferMicros)
        return ProtocolConstants.HEADER_SIZE + 24
    }

    fun tryReadHeartbeatResponse(src: ByteArray, length: Int): HeartbeatResponsePayload? {
        val offset = ProtocolConstants.HEADER_SIZE
        if (length < offset + 32) return null
        return HeartbeatResponsePayload(
            echoedClientSendNs = getLongBE(src, offset),
            serverReceiveNs = getLongBE(src, offset + 8),
            serverSendNs = getLongBE(src, offset + 16),
            senderLossPermille = getIntBE(src, offset + 24),
            senderQueueDepthFrames = getIntBE(src, offset + 28)
        )
    }

    fun writeStreamStatsInto(
        dest: ByteArray,
        sessionId: UUID,
        rttMicros: Int,
        jitterMicros: Int,
        packetLossPermille: Int,
        latePackets: Int,
        underrunCount: Int,
        targetBufferMicros: Int,
        estimatedSubmissionDelayMicros: Int
    ): Int {
        writeHeader(
            dest,
            PacketType.STREAM_STATS,
            PacketFlags.NONE,
            sessionId,
            0L,
            0L,
            ProtocolConstants.PRIMARY_SAMPLE_RATE,
            ProtocolConstants.PRIMARY_CHANNELS,
            AudioEncodingFormat.PCM_S16LE,
            0
        )
        val offset = ProtocolConstants.HEADER_SIZE
        putIntBE(dest, offset, rttMicros)
        putIntBE(dest, offset + 4, jitterMicros)
        putIntBE(dest, offset + 8, packetLossPermille)
        putIntBE(dest, offset + 12, latePackets)
        putIntBE(dest, offset + 16, underrunCount)
        putIntBE(dest, offset + 20, targetBufferMicros)
        putIntBE(dest, offset + 24, estimatedSubmissionDelayMicros)
        return ProtocolConstants.HEADER_SIZE + 28
    }

    fun buildDisconnect(sessionId: UUID, reasonCode: Int): ByteArray {
        val buf = ByteArray(ProtocolConstants.HEADER_SIZE + 1)
        writeHeader(
            buf,
            PacketType.DISCONNECT,
            PacketFlags.NONE,
            sessionId,
            0L,
            0L,
            0,
            0,
            AudioEncodingFormat.PCM_S16LE,
            0
        )
        buf[ProtocolConstants.HEADER_SIZE] = reasonCode.toByte()
        return buf
    }

    /** Signed 32-bit wrap-around sequence comparison: positive if a > b. */
    fun compareSequence(a: Long, b: Long): Int = ((a - b).toInt())

    private fun encodeBoundedUtf8(value: String, maxBytes: Int): ByteArray {
        val raw = value.toByteArray(StandardCharsets.UTF_8)
        return if (raw.size <= maxBytes) raw else raw.copyOf(maxBytes)
    }

    private fun putShortBE(buf: ByteArray, offset: Int, v: Int) {
        buf[offset] = ((v ushr 8) and 0xFF).toByte()
        buf[offset + 1] = (v and 0xFF).toByte()
    }

    private fun getUShortBE(buf: ByteArray, offset: Int): Int =
        ((buf[offset].toInt() and 0xFF) shl 8) or (buf[offset + 1].toInt() and 0xFF)

    private fun putIntBE(buf: ByteArray, offset: Int, v: Int) {
        buf[offset] = ((v ushr 24) and 0xFF).toByte()
        buf[offset + 1] = ((v ushr 16) and 0xFF).toByte()
        buf[offset + 2] = ((v ushr 8) and 0xFF).toByte()
        buf[offset + 3] = (v and 0xFF).toByte()
    }

    private fun getIntBE(buf: ByteArray, offset: Int): Int =
        ((buf[offset].toInt() and 0xFF) shl 24) or
            ((buf[offset + 1].toInt() and 0xFF) shl 16) or
            ((buf[offset + 2].toInt() and 0xFF) shl 8) or
            (buf[offset + 3].toInt() and 0xFF)

    private fun putLongBE(buf: ByteArray, offset: Int, v: Long) {
        for (i in 0 until 8) {
            buf[offset + i] = ((v ushr ((7 - i) * 8)) and 0xFFL).toByte()
        }
    }

    private fun getLongBE(buf: ByteArray, offset: Int): Long {
        var acc = 0L
        for (i in 0 until 8) {
            acc = (acc shl 8) or (buf[offset + i].toLong() and 0xFFL)
        }
        return acc
    }
}
