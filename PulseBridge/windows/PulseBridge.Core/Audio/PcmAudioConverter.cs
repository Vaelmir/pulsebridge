using System.Buffers.Binary;

namespace PulseBridge.Core.Audio;

public enum InputSampleEncoding
{
    IeeeFloat32,
    Pcm16,
    Pcm24,
    Pcm32
}

/// <summary>
/// Converts WASAPI mix-format audio buffers into interleaved stereo PCM16 (little-endian)
/// at the negotiated target sample rate with minimal latency and zero steady-state allocations.
/// </summary>
public sealed class PcmAudioConverter
{
    private readonly int _sourceSampleRate;
    private readonly int _sourceChannels;
    private readonly InputSampleEncoding _encoding;
    private readonly int _targetSampleRate;

    // Preallocated scratch buffer for decoded stereo float32 frames
    private float[] _stereoScratch = new float[8192 * 2];

    // Streaming Catmull-Rom cubic resampler state (when sourceSampleRate != targetSampleRate)
    private double _phase;
    private float _histL0, _histL1, _histL2;
    private float _histR0, _histR1, _histR2;
    private bool _hasHistory;

    public bool RequiresResampling => _sourceSampleRate != _targetSampleRate;

    public PcmAudioConverter(int sourceSampleRate, int sourceChannels, InputSampleEncoding encoding, int targetSampleRate = 48000)
    {
        if (sourceSampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sourceSampleRate));
        if (sourceChannels <= 0) throw new ArgumentOutOfRangeException(nameof(sourceChannels));
        if (targetSampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(targetSampleRate));

        _sourceSampleRate = sourceSampleRate;
        _sourceChannels = sourceChannels;
        _encoding = encoding;
        _targetSampleRate = targetSampleRate;
    }

    public int BytesPerSourceFrame => _sourceChannels * _encoding switch
    {
        InputSampleEncoding.IeeeFloat32 => 4,
        InputSampleEncoding.Pcm16 => 2,
        InputSampleEncoding.Pcm24 => 3,
        InputSampleEncoding.Pcm32 => 4,
        _ => throw new NotSupportedException()
    };

    /// <summary>
    /// Converts source audio bytes into interleaved stereo signed 16-bit PCM frames (2 shorts per frame).
    /// Returns the number of output stereo frames written into <paramref name="destInterleavedStereoPcm16"/>.
    /// </summary>
    public int ConvertToStereoPcm16(ReadOnlySpan<byte> sourceBytes, Span<short> destInterleavedStereoPcm16)
    {
        int bytesPerFrame = BytesPerSourceFrame;
        int sourceFrames = sourceBytes.Length / bytesPerFrame;
        if (sourceFrames == 0)
        {
            return 0;
        }

        // Fast path: 48 kHz stereo PCM16 -> direct copy without float intermediate
        if (_sourceSampleRate == _targetSampleRate && _sourceChannels == 2 && _encoding == InputSampleEncoding.Pcm16)
        {
            int copyFrames = Math.Min(sourceFrames, destInterleavedStereoPcm16.Length / 2);
            int sampleCount = copyFrames * 2;
            for (int i = 0; i < sampleCount; i++)
            {
                destInterleavedStereoPcm16[i] = BinaryPrimitives.ReadInt16LittleEndian(sourceBytes.Slice(i * 2, 2));
            }
            return copyFrames;
        }

        // Fast path: 48 kHz stereo IEEE float32 -> direct clamp/quantize without resampling
        if (_sourceSampleRate == _targetSampleRate && _sourceChannels == 2 && _encoding == InputSampleEncoding.IeeeFloat32)
        {
            int copyFrames = Math.Min(sourceFrames, destInterleavedStereoPcm16.Length / 2);
            int sampleCount = copyFrames * 2;
            for (int i = 0; i < sampleCount; i++)
            {
                float sample = BinaryPrimitives.ReadSingleLittleEndian(sourceBytes.Slice(i * 4, 4));
                destInterleavedStereoPcm16[i] = FloatToPcm16(sample);
            }
            return copyFrames;
        }

        EnsureScratchCapacity(sourceFrames);
        DecodeToStereoFloat(sourceBytes, sourceFrames, _stereoScratch);

        if (_sourceSampleRate == _targetSampleRate)
        {
            int copyFrames = Math.Min(sourceFrames, destInterleavedStereoPcm16.Length / 2);
            int sampleCount = copyFrames * 2;
            for (int i = 0; i < sampleCount; i++)
            {
                destInterleavedStereoPcm16[i] = FloatToPcm16(_stereoScratch[i]);
            }
            return copyFrames;
        }

        return ResampleCubicToPcm16(_stereoScratch.AsSpan(0, sourceFrames * 2), sourceFrames, destInterleavedStereoPcm16);
    }

    private void EnsureScratchCapacity(int frames)
    {
        int needed = frames * 2;
        if (_stereoScratch.Length < needed)
        {
            _stereoScratch = new float[Math.Max(needed, _stereoScratch.Length * 2)];
        }
    }

    private void DecodeToStereoFloat(ReadOnlySpan<byte> src, int frames, float[] dstStereo)
    {
        int ch = _sourceChannels;
        int stride = BytesPerSourceFrame;

        for (int f = 0; f < frames; f++)
        {
            int baseOffset = f * stride;
            float left;
            float right;

            if (ch == 1)
            {
                left = ReadNormalizedSample(src, baseOffset);
                right = left;
            }
            else if (ch == 2)
            {
                int sampleBytes = stride / 2;
                left = ReadNormalizedSample(src, baseOffset);
                right = ReadNormalizedSample(src, baseOffset + sampleBytes);
            }
            else
            {
                // Standard channel order: FL, FR, FC, LFE, BL, BR...
                int sampleBytes = stride / ch;
                float fl = ReadNormalizedSample(src, baseOffset);
                float fr = ReadNormalizedSample(src, baseOffset + sampleBytes);
                float fc = ch >= 3 ? ReadNormalizedSample(src, baseOffset + sampleBytes * 2) * 0.7071f : 0f;
                float bl = ch >= 5 ? ReadNormalizedSample(src, baseOffset + sampleBytes * 4) * 0.5f : 0f;
                float br = ch >= 6 ? ReadNormalizedSample(src, baseOffset + sampleBytes * 5) * 0.5f : 0f;
                left = (fl + fc + bl) * 0.85f;
                right = (fr + fc + br) * 0.85f;
            }

            dstStereo[f * 2] = left;
            dstStereo[f * 2 + 1] = right;
        }
    }

    private float ReadNormalizedSample(ReadOnlySpan<byte> src, int offset)
    {
        return _encoding switch
        {
            InputSampleEncoding.IeeeFloat32 => BinaryPrimitives.ReadSingleLittleEndian(src.Slice(offset, 4)),
            InputSampleEncoding.Pcm16 => BinaryPrimitives.ReadInt16LittleEndian(src.Slice(offset, 2)) / 32768f,
            InputSampleEncoding.Pcm24 => ReadPcm24(src, offset) / 8388608f,
            InputSampleEncoding.Pcm32 => BinaryPrimitives.ReadInt32LittleEndian(src.Slice(offset, 4)) / 2147483648f,
            _ => 0f
        };
    }

    private static int ReadPcm24(ReadOnlySpan<byte> src, int offset)
    {
        int value = src[offset] | (src[offset + 1] << 8) | (src[offset + 2] << 16);
        if ((value & 0x800000) != 0)
        {
            value |= unchecked((int)0xFF000000);
        }
        return value;
    }

    private int ResampleCubicToPcm16(ReadOnlySpan<float> stereoIn, int inFrames, Span<short> destOut)
    {
        if (inFrames == 0) return 0;

        if (!_hasHistory)
        {
            _histL0 = _histL1 = _histL2 = stereoIn[0];
            _histR0 = _histR1 = _histR2 = stereoIn[1];
            _hasHistory = true;
        }

        double step = (double)_sourceSampleRate / _targetSampleRate;
        int maxOutFrames = destOut.Length / 2;
        int outFrames = 0;

        float SampleAt(ReadOnlySpan<float> span, int frames, int idx, int channel)
        {
            if (idx == -3) return channel == 0 ? _histL0 : _histR0;
            if (idx == -2) return channel == 0 ? _histL1 : _histR1;
            if (idx == -1) return channel == 0 ? _histL2 : _histR2;
            int clamped = Math.Clamp(idx, 0, frames - 1);
            return span[clamped * 2 + channel];
        }

        while (_phase < inFrames - 1 && outFrames < maxOutFrames)
        {
            int idx = (int)Math.Floor(_phase);
            float t = (float)(_phase - idx);

            float l = CubicHermite(SampleAt(stereoIn, inFrames, idx - 1, 0), SampleAt(stereoIn, inFrames, idx, 0), SampleAt(stereoIn, inFrames, idx + 1, 0), SampleAt(stereoIn, inFrames, idx + 2, 0), t);
            float r = CubicHermite(SampleAt(stereoIn, inFrames, idx - 1, 1), SampleAt(stereoIn, inFrames, idx, 1), SampleAt(stereoIn, inFrames, idx + 1, 1), SampleAt(stereoIn, inFrames, idx + 2, 1), t);

            destOut[outFrames * 2] = FloatToPcm16(l);
            destOut[outFrames * 2 + 1] = FloatToPcm16(r);
            outFrames++;
            _phase += step;
        }

        _phase -= inFrames;

        if (inFrames >= 3)
        {
            _histL0 = stereoIn[(inFrames - 3) * 2];
            _histR0 = stereoIn[(inFrames - 3) * 2 + 1];
            _histL1 = stereoIn[(inFrames - 2) * 2];
            _histR1 = stereoIn[(inFrames - 2) * 2 + 1];
            _histL2 = stereoIn[(inFrames - 1) * 2];
            _histR2 = stereoIn[(inFrames - 1) * 2 + 1];
        }
        else
        {
            for (int i = 0; i < inFrames; i++)
            {
                _histL0 = _histL1; _histL1 = _histL2; _histL2 = stereoIn[i * 2];
                _histR0 = _histR1; _histR1 = _histR2; _histR2 = stereoIn[i * 2 + 1];
            }
        }

        return outFrames;
    }

    private static float CubicHermite(float y0, float y1, float y2, float y3, float t)
    {
        float c0 = y1;
        float c1 = 0.5f * (y2 - y0);
        float c2 = y0 - 2.5f * y1 + 2.0f * y2 - 0.5f * y3;
        float c3 = 0.5f * (y3 - y0) + 1.5f * (y1 - y2);
        return ((c3 * t + c2) * t + c1) * t + c0;
    }

    public static short FloatToPcm16(float sample)
    {
        if (float.IsNaN(sample)) return 0;
        if (sample >= 1.0f) return short.MaxValue;
        if (sample <= -1.0f) return short.MinValue;
        return (short)MathF.Round(sample * 32767f);
    }

    public void Reset()
    {
        _phase = 0;
        _hasHistory = false;
        _histL0 = _histL1 = _histL2 = 0;
        _histR0 = _histR1 = _histR2 = 0;
    }
}
