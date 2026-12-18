using System.Buffers.Binary;
using PulseBridge.Core.Audio;
using PulseBridge.Core.Protocol;
using Xunit;

namespace PulseBridge.Tests;

public class ProtocolAndAudioTests
{
    [Fact]
    public void HeaderRoundTrip_PreservesExact44BytesAndNetworkByteOrder()
    {
        var sessionId = Guid.Parse("11223344-5566-7788-99aa-bbccddeeff00");
        var header = new PacketHeader
        {
            ProtocolVersion = ProtocolConstants.ProtocolVersion,
            PacketType = PacketType.AudioData,
            Flags = PacketFlags.TestTone | PacketFlags.Resampled,
            SessionId = sessionId,
            SequenceNumber = 0x01020304u,
            CaptureTimestampNs = 987654321012345L,
            SampleRate = 48000u,
            ChannelCount = 2,
            AudioFormat = AudioEncodingFormat.PcmS16Le,
            FrameCount = 240
        };

        byte[] buf = new byte[ProtocolConstants.HeaderSize];
        int written = PacketCodec.WriteHeader(buf, header);

        Assert.Equal(44, written);
        Assert.Equal((byte)'P', buf[0]);
        Assert.Equal((byte)'B', buf[1]);
        Assert.Equal((byte)'A', buf[2]);
        Assert.Equal((byte)'1', buf[3]);
        Assert.Equal(1, buf[4]);
        Assert.Equal((byte)PacketType.AudioData, buf[5]);
        Assert.Equal(240, BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(42, 2)));

        Assert.True(PacketCodec.TryReadHeader(buf, out var decoded));
        Assert.Equal(header.ProtocolVersion, decoded.ProtocolVersion);
        Assert.Equal(header.PacketType, decoded.PacketType);
        Assert.Equal(header.Flags, decoded.Flags);
        Assert.Equal(header.SessionId, decoded.SessionId);
        Assert.Equal(header.SequenceNumber, decoded.SequenceNumber);
        Assert.Equal(header.CaptureTimestampNs, decoded.CaptureTimestampNs);
        Assert.Equal(header.SampleRate, decoded.SampleRate);
        Assert.Equal(header.ChannelCount, decoded.ChannelCount);
        Assert.Equal(header.AudioFormat, decoded.AudioFormat);
        Assert.Equal(header.FrameCount, decoded.FrameCount);
        Assert.Equal(960, decoded.ExpectedPayloadBytes);
    }

    [Fact]
    public void InvalidMagicOrVersion_IsRejected()
    {
        byte[] buf = new byte[ProtocolConstants.HeaderSize];
        PacketCodec.WriteHeader(buf, new PacketHeader
        {
            ProtocolVersion = 1,
            PacketType = PacketType.Heartbeat,
            SessionId = Guid.NewGuid()
        });

        byte[] badMagic = (byte[])buf.Clone();
        badMagic[0] = (byte)'X';
        Assert.False(PacketCodec.TryReadHeader(badMagic, out _));

        byte[] badVer = (byte[])buf.Clone();
        badVer[4] = 99;
        Assert.False(PacketCodec.TryReadHeader(badVer, out _));
    }

    [Fact]
    public void SequenceComparison_HandlesWrapAround()
    {
        Assert.True(PacketCodec.CompareSequenceNumbers(1, 0) > 0);
        Assert.True(PacketCodec.CompareSequenceNumbers(0, uint.MaxValue) > 0);
        Assert.True(PacketCodec.CompareSequenceNumbers(uint.MaxValue, 0) < 0);
    }

    [Fact]
    public void RingBuffer_CapsStaleBacklog()
    {
        var ring = new SpscAudioRingBuffer(capacityFrames: 240 * 8, channels: 2, maxBufferedFrames: 240 * 2);
        short[] chunk = new short[240 * 2];
        for (int p = 0; p < 6; p++)
        {
            Array.Fill(chunk, (short)(p + 1));
            ring.WriteFrames(chunk);
        }

        byte[] pkt = new byte[960];
        Assert.True(ring.TryReadPacketBytes(240, pkt, out int dropped));
        Assert.True(dropped > 0);
        Assert.True(ring.DroppedStaleFrames >= 240 * 4);
    }

    [Fact]
    public void PcmConverter_Float48kToPcm16AndResample441k()
    {
        var direct = new PcmAudioConverter(48000, 2, InputSampleEncoding.IeeeFloat32, 48000);
        Assert.False(direct.RequiresResampling);

        byte[] floatBytes = new byte[16];
        BinaryPrimitives.WriteSingleLittleEndian(floatBytes.AsSpan(0, 4), 0.5f);
        BinaryPrimitives.WriteSingleLittleEndian(floatBytes.AsSpan(4, 4), -0.5f);
        BinaryPrimitives.WriteSingleLittleEndian(floatBytes.AsSpan(8, 4), 1.5f);
        BinaryPrimitives.WriteSingleLittleEndian(floatBytes.AsSpan(12, 4), -1.5f);

        short[] outPcm = new short[4];
        int frames = direct.ConvertToStereoPcm16(floatBytes, outPcm);
        Assert.Equal(2, frames);
        Assert.InRange(outPcm[0], 16380, 16385);
        Assert.InRange(outPcm[1], -16385, -16380);
        Assert.Equal(short.MaxValue, outPcm[2]);
        Assert.Equal(short.MinValue, outPcm[3]);

        var resampler = new PcmAudioConverter(44100, 2, InputSampleEncoding.Pcm16, 48000);
        Assert.True(resampler.RequiresResampling);
        byte[] in441 = new byte[441 * 4];
        short[] out48 = new short[600 * 2];
        int resampledFrames = resampler.ConvertToStereoPcm16(in441, out48);
        Assert.InRange(resampledFrames, 470, 485);
    }

    [Fact]
    public void TestToneGenerator_Produces1kHzSine()
    {
        var gen = new TestToneGenerator(48000, 1000.0, 0.25);
        short[] buf = new short[240 * 2];
        gen.FillInterleavedStereoPcm16(buf, 240);

        // 1 kHz at 48 kHz = 48 samples per cycle; sample 12 (quarter cycle) should be near peak
        Assert.Equal(0, buf[0]);
        Assert.True(buf[12 * 2] > 7500);
        Assert.True(buf[36 * 2] < -7500);
    }
}
