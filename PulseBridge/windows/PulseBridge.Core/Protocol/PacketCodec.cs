using System.Buffers.Binary;
using System.Text;

namespace PulseBridge.Core.Protocol;

public enum PacketType : byte
{
    DiscoverRequest = 0x01,
    DiscoverResponse = 0x02,
    ConnectRequest = 0x03,
    ConnectAccepted = 0x04,
    ConnectRejected = 0x05,
    AudioData = 0x06,
    Heartbeat = 0x07,
    HeartbeatResponse = 0x08,
    StreamStats = 0x09,
    Disconnect = 0x0A
}

[Flags]
public enum PacketFlags : ushort
{
    None = 0x0000,
    TestTone = 0x0001,
    Resampled = 0x0002,
    UsbTransport = 0x0004,
    Silence = 0x0008
}

public enum AudioEncodingFormat : byte
{
    PcmS16Le = 1,
    OpusReserved = 2
}

public enum RejectReasonCode : byte
{
    Busy = 1,
    UnsupportedFormat = 2,
    ProtocolMismatch = 3
}

public enum DisconnectReasonCode : byte
{
    UserRequested = 0,
    Timeout = 1,
    AppClosing = 2,
    TransportSwitch = 3
}

public static class ProtocolConstants
{
    public const int HeaderSize = 44;
    public const byte ProtocolVersion = 1;
    public const int DefaultUdpPort = 39200;
    public const int DefaultUsbTcpPort = 39201;
    public const int PrimarySampleRate = 48000;
    public const byte PrimaryChannels = 2;
    public const ushort PrimaryFramesPerPacket = 240; // 5 ms @ 48 kHz
    public const int PrimaryAudioPayloadBytes = PrimaryFramesPerPacket * PrimaryChannels * 2; // 960 bytes
    public const int MaxUdpDatagramBytes = 1200;
    public const int MaxTcpFrameBytes = 4096;

    public static ReadOnlySpan<byte> MagicBytes => "PBA1"u8;
}

public readonly struct PacketHeader
{
    public byte ProtocolVersion { get; init; }
    public PacketType PacketType { get; init; }
    public PacketFlags Flags { get; init; }
    public Guid SessionId { get; init; }
    public uint SequenceNumber { get; init; }
    public long CaptureTimestampNs { get; init; }
    public uint SampleRate { get; init; }
    public byte ChannelCount { get; init; }
    public AudioEncodingFormat AudioFormat { get; init; }
    public ushort FrameCount { get; init; }

    public int ExpectedPayloadBytes => PacketType == PacketType.AudioData && AudioFormat == AudioEncodingFormat.PcmS16Le
        ? FrameCount * ChannelCount * 2
        : 0;
}

public static class PacketCodec
{
    public static int WriteHeader(Span<byte> destination, in PacketHeader header)
    {
        if (destination.Length < ProtocolConstants.HeaderSize)
        {
            throw new ArgumentException($"Destination buffer must be at least {ProtocolConstants.HeaderSize} bytes.", nameof(destination));
        }

        ProtocolConstants.MagicBytes.CopyTo(destination);
        destination[4] = header.ProtocolVersion;
        destination[5] = (byte)header.PacketType;
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(6, 2), (ushort)header.Flags);
        header.SessionId.TryWriteBytes(destination.Slice(8, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(24, 4), header.SequenceNumber);
        BinaryPrimitives.WriteInt64BigEndian(destination.Slice(28, 8), header.CaptureTimestampNs);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(36, 4), header.SampleRate);
        destination[40] = header.ChannelCount;
        destination[41] = (byte)header.AudioFormat;
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(42, 2), header.FrameCount);

        return ProtocolConstants.HeaderSize;
    }

    public static bool TryReadHeader(ReadOnlySpan<byte> source, out PacketHeader header)
    {
        header = default;
        if (source.Length < ProtocolConstants.HeaderSize)
        {
            return false;
        }

        if (!source.Slice(0, 4).SequenceEqual(ProtocolConstants.MagicBytes))
        {
            return false;
        }

        byte version = source[4];
        if (version != ProtocolConstants.ProtocolVersion)
        {
            return false;
        }

        byte rawType = source[5];
        if (!Enum.IsDefined(typeof(PacketType), rawType))
        {
            return false;
        }

        var flags = (PacketFlags)BinaryPrimitives.ReadUInt16BigEndian(source.Slice(6, 2));
        var sessionId = new Guid(source.Slice(8, 16), bigEndian: true);
        uint seq = BinaryPrimitives.ReadUInt32BigEndian(source.Slice(24, 4));
        long ts = BinaryPrimitives.ReadInt64BigEndian(source.Slice(28, 8));
        uint sampleRate = BinaryPrimitives.ReadUInt32BigEndian(source.Slice(36, 4));
        byte channels = source[40];
        byte rawFmt = source[41];
        ushort frameCount = BinaryPrimitives.ReadUInt16BigEndian(source.Slice(42, 2));

        header = new PacketHeader
        {
            ProtocolVersion = version,
            PacketType = (PacketType)rawType,
            Flags = flags,
            SessionId = sessionId,
            SequenceNumber = seq,
            CaptureTimestampNs = ts,
            SampleRate = sampleRate,
            ChannelCount = channels,
            AudioFormat = (AudioEncodingFormat)rawFmt,
            FrameCount = frameCount
        };

        return true;
    }

    public static int WriteDiscoverResponse(Span<byte> buffer, ushort streamPort, bool busy, uint sampleRate, byte channels, string machineName)
    {
        int offset = ProtocolConstants.HeaderSize;
        var nameBytes = EncodeBoundedUtf8(machineName, 128);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.Slice(offset, 2), streamPort);
        buffer[offset + 2] = busy ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(buffer.Slice(offset + 3, 4), sampleRate);
        buffer[offset + 7] = channels;
        buffer[offset + 8] = (byte)nameBytes.Length;
        nameBytes.CopyTo(buffer.Slice(offset + 9));
        int payloadLen = 9 + nameBytes.Length;

        var header = new PacketHeader
        {
            ProtocolVersion = ProtocolConstants.ProtocolVersion,
            PacketType = PacketType.DiscoverResponse,
            Flags = PacketFlags.None,
            SessionId = Guid.Empty,
            SequenceNumber = 0,
            CaptureTimestampNs = 0,
            SampleRate = sampleRate,
            ChannelCount = channels,
            AudioFormat = AudioEncodingFormat.PcmS16Le,
            FrameCount = 0
        };
        WriteHeader(buffer, header);
        return ProtocolConstants.HeaderSize + payloadLen;
    }

    public static bool TryReadDiscoverRequest(ReadOnlySpan<byte> payload, out ushort replyPort, out string deviceName)
    {
        replyPort = 0;
        deviceName = string.Empty;
        if (payload.Length < 3)
        {
            return false;
        }
        replyPort = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(0, 2));
        int len = payload[2];
        if (payload.Length < 3 + len)
        {
            return false;
        }
        deviceName = Encoding.UTF8.GetString(payload.Slice(3, len));
        return true;
    }

    public static bool TryReadConnectRequest(ReadOnlySpan<byte> payload, out ushort listenPort, out uint preferredSampleRate, out byte preferredChannels, out string deviceName)
    {
        listenPort = 0;
        preferredSampleRate = 0;
        preferredChannels = 0;
        deviceName = string.Empty;
        if (payload.Length < 8)
        {
            return false;
        }
        listenPort = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(0, 2));
        preferredSampleRate = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(2, 4));
        preferredChannels = payload[6];
        int len = payload[7];
        if (payload.Length < 8 + len)
        {
            return false;
        }
        deviceName = Encoding.UTF8.GetString(payload.Slice(8, len));
        return true;
    }

    public static int WriteConnectAccepted(Span<byte> buffer, Guid sessionId, uint sampleRate, byte channels, AudioEncodingFormat format, ushort framesPerPacket, string machineName, PacketFlags flags = PacketFlags.None)
    {
        int offset = ProtocolConstants.HeaderSize;
        var nameBytes = EncodeBoundedUtf8(machineName, 128);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.Slice(offset, 4), sampleRate);
        buffer[offset + 4] = channels;
        buffer[offset + 5] = (byte)format;
        BinaryPrimitives.WriteUInt16BigEndian(buffer.Slice(offset + 6, 2), framesPerPacket);
        buffer[offset + 8] = (byte)nameBytes.Length;
        nameBytes.CopyTo(buffer.Slice(offset + 9));
        int payloadLen = 9 + nameBytes.Length;

        var header = new PacketHeader
        {
            ProtocolVersion = ProtocolConstants.ProtocolVersion,
            PacketType = PacketType.ConnectAccepted,
            Flags = flags,
            SessionId = sessionId,
            SequenceNumber = 0,
            CaptureTimestampNs = 0,
            SampleRate = sampleRate,
            ChannelCount = channels,
            AudioFormat = format,
            FrameCount = framesPerPacket
        };
        WriteHeader(buffer, header);
        return ProtocolConstants.HeaderSize + payloadLen;
    }

    public static int WriteConnectRejected(Span<byte> buffer, RejectReasonCode reason, string message)
    {
        int offset = ProtocolConstants.HeaderSize;
        var msgBytes = EncodeBoundedUtf8(message, 128);
        buffer[offset] = (byte)reason;
        buffer[offset + 1] = (byte)msgBytes.Length;
        msgBytes.CopyTo(buffer.Slice(offset + 2));
        int payloadLen = 2 + msgBytes.Length;

        var header = new PacketHeader
        {
            ProtocolVersion = ProtocolConstants.ProtocolVersion,
            PacketType = PacketType.ConnectRejected,
            Flags = PacketFlags.None,
            SessionId = Guid.Empty,
            SequenceNumber = 0,
            CaptureTimestampNs = 0,
            SampleRate = 0,
            ChannelCount = 0,
            AudioFormat = AudioEncodingFormat.PcmS16Le,
            FrameCount = 0
        };
        WriteHeader(buffer, header);
        return ProtocolConstants.HeaderSize + payloadLen;
    }

    public static bool TryReadHeartbeat(ReadOnlySpan<byte> payload, out long clientSendNs, out long lastServerTsNs, out uint lastAckedSeq, out uint targetBufferMicros)
    {
        clientSendNs = 0;
        lastServerTsNs = 0;
        lastAckedSeq = 0;
        targetBufferMicros = 0;
        if (payload.Length < 24)
        {
            return false;
        }
        clientSendNs = BinaryPrimitives.ReadInt64BigEndian(payload.Slice(0, 8));
        lastServerTsNs = BinaryPrimitives.ReadInt64BigEndian(payload.Slice(8, 8));
        lastAckedSeq = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(16, 4));
        targetBufferMicros = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(20, 4));
        return true;
    }

    public static int WriteHeartbeatResponse(
        Span<byte> buffer,
        Guid sessionId,
        uint seq,
        long echoedClientSendNs,
        long serverReceiveNs,
        long serverSendNs,
        uint senderPacketLossPermille,
        uint senderQueueDepthFrames,
        PacketFlags flags = PacketFlags.None)
    {
        int offset = ProtocolConstants.HeaderSize;
        BinaryPrimitives.WriteInt64BigEndian(buffer.Slice(offset, 8), echoedClientSendNs);
        BinaryPrimitives.WriteInt64BigEndian(buffer.Slice(offset + 8, 8), serverReceiveNs);
        BinaryPrimitives.WriteInt64BigEndian(buffer.Slice(offset + 16, 8), serverSendNs);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.Slice(offset + 24, 4), senderPacketLossPermille);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.Slice(offset + 28, 4), senderQueueDepthFrames);

        var header = new PacketHeader
        {
            ProtocolVersion = ProtocolConstants.ProtocolVersion,
            PacketType = PacketType.HeartbeatResponse,
            Flags = flags,
            SessionId = sessionId,
            SequenceNumber = seq,
            CaptureTimestampNs = serverSendNs,
            SampleRate = ProtocolConstants.PrimarySampleRate,
            ChannelCount = ProtocolConstants.PrimaryChannels,
            AudioFormat = AudioEncodingFormat.PcmS16Le,
            FrameCount = 0
        };
        WriteHeader(buffer, header);
        return ProtocolConstants.HeaderSize + 32;
    }

    public static bool TryReadStreamStats(ReadOnlySpan<byte> payload, out ReceiverStreamStats stats)
    {
        stats = default;
        if (payload.Length < 28)
        {
            return false;
        }

        stats = new ReceiverStreamStats(
            RttMicros: BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(0, 4)),
            JitterMicros: BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4)),
            PacketLossPermille: BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(8, 4)),
            LatePackets: BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(12, 4)),
            UnderrunCount: BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(16, 4)),
            TargetBufferMicros: BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(20, 4)),
            EstimatedCaptureToSubmissionDelayMicros: BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(24, 4))
        );
        return true;
    }

    public static int WriteDisconnect(Span<byte> buffer, Guid sessionId, DisconnectReasonCode reason)
    {
        buffer[ProtocolConstants.HeaderSize] = (byte)reason;
        var header = new PacketHeader
        {
            ProtocolVersion = ProtocolConstants.ProtocolVersion,
            PacketType = PacketType.Disconnect,
            Flags = PacketFlags.None,
            SessionId = sessionId,
            SequenceNumber = 0,
            CaptureTimestampNs = 0,
            SampleRate = 0,
            ChannelCount = 0,
            AudioFormat = AudioEncodingFormat.PcmS16Le,
            FrameCount = 0
        };
        WriteHeader(buffer, header);
        return ProtocolConstants.HeaderSize + 1;
    }

    public static int CompareSequenceNumbers(uint a, uint b)
    {
        int diff = unchecked((int)(a - b));
        return diff;
    }

    private static byte[] EncodeBoundedUtf8(string value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value))
        {
            return [];
        }
        var raw = Encoding.UTF8.GetBytes(value);
        if (raw.Length <= maxBytes)
        {
            return raw;
        }
        return raw.AsSpan(0, maxBytes).ToArray();
    }
}

public readonly record struct ReceiverStreamStats(
    uint RttMicros,
    uint JitterMicros,
    uint PacketLossPermille,
    uint LatePackets,
    uint UnderrunCount,
    uint TargetBufferMicros,
    uint EstimatedCaptureToSubmissionDelayMicros);
