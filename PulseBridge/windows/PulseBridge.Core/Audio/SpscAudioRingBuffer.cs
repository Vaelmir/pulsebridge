using System.Buffers.Binary;

namespace PulseBridge.Core.Audio;

/// <summary>
/// Lock-free bounded single-producer / single-consumer ring buffer storing interleaved
/// stereo PCM16 audio frames. Enforces a low-latency backlog cap by advancing the read
/// cursor past stale frames when the network consumer falls behind.
/// </summary>
public sealed class SpscAudioRingBuffer
{
    private readonly short[] _buffer;
    private readonly int _capacityFrames;
    private readonly int _channels;
    private readonly int _maxBufferedFrames;

    private long _writeFrameIndex;
    private long _readFrameIndex;
    private long _droppedStaleFrames;

    public SpscAudioRingBuffer(int capacityFrames, int channels = 2, int maxBufferedFrames = 960)
    {
        if (capacityFrames <= 0) throw new ArgumentOutOfRangeException(nameof(capacityFrames));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        if (maxBufferedFrames <= 0 || maxBufferedFrames > capacityFrames)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBufferedFrames));
        }

        _capacityFrames = capacityFrames;
        _channels = channels;
        _maxBufferedFrames = maxBufferedFrames;
        _buffer = new short[capacityFrames * channels];
    }

    public int CapacityFrames => _capacityFrames;
    public int MaxBufferedFrames => _maxBufferedFrames;
    public long DroppedStaleFrames => Volatile.Read(ref _droppedStaleFrames);

    public int AvailableFrames
    {
        get
        {
            long w = Volatile.Read(ref _writeFrameIndex);
            long r = Volatile.Read(ref _readFrameIndex);
            long avail = w - r;
            return avail < 0 ? 0 : (int)Math.Min(avail, _capacityFrames);
        }
    }

    /// <summary>
    /// Producer thread writes interleaved PCM16 stereo frames.
    /// Never blocks; if full, oldest frames are dropped to prevent stale latency growth.
    /// </summary>
    public int WriteFrames(ReadOnlySpan<short> interleavedFrames)
    {
        int frames = interleavedFrames.Length / _channels;
        if (frames == 0) return 0;

        if (frames > _capacityFrames)
        {
            // Keep only the newest capacityFrames
            int skip = frames - _capacityFrames;
            interleavedFrames = interleavedFrames.Slice(skip * _channels);
            frames = _capacityFrames;
            Interlocked.Add(ref _droppedStaleFrames, skip);
        }

        long w = Volatile.Read(ref _writeFrameIndex);
        long r = Volatile.Read(ref _readFrameIndex);
        long free = _capacityFrames - (w - r);

        if (frames > free)
        {
            long overflow = frames - free;
            Volatile.Write(ref _readFrameIndex, r + overflow);
            Interlocked.Add(ref _droppedStaleFrames, overflow);
        }

        int writeOffset = (int)(w % _capacityFrames);
        int firstPart = Math.Min(frames, _capacityFrames - writeOffset);
        interleavedFrames.Slice(0, firstPart * _channels)
            .CopyTo(_buffer.AsSpan(writeOffset * _channels, firstPart * _channels));

        int secondPart = frames - firstPart;
        if (secondPart > 0)
        {
            interleavedFrames.Slice(firstPart * _channels, secondPart * _channels)
                .CopyTo(_buffer.AsSpan(0, secondPart * _channels));
        }

        Volatile.Write(ref _writeFrameIndex, w + frames);
        return frames;
    }

    /// <summary>
    /// Consumer thread reads exactly <paramref name="framesToRead"/> frames as little-endian PCM16 bytes.
    /// If backlog exceeds MaxBufferedFrames, drops oldest frames before reading.
    /// </summary>
    public bool TryReadPacketBytes(int framesToRead, Span<byte> destLeBytes, out int droppedNow)
    {
        droppedNow = 0;
        if (destLeBytes.Length < framesToRead * _channels * 2)
        {
            throw new ArgumentException("Destination byte span too small.", nameof(destLeBytes));
        }

        long w = Volatile.Read(ref _writeFrameIndex);
        long r = Volatile.Read(ref _readFrameIndex);
        long avail = w - r;

        if (avail > _maxBufferedFrames)
        {
            long stale = avail - _maxBufferedFrames;
            r += stale;
            Volatile.Write(ref _readFrameIndex, r);
            Interlocked.Add(ref _droppedStaleFrames, stale);
            droppedNow = (int)stale;
            avail = w - r;
        }

        if (avail < framesToRead)
        {
            return false;
        }

        int readOffset = (int)(r % _capacityFrames);
        int firstPart = Math.Min(framesToRead, _capacityFrames - readOffset);
        WriteShortsAsLittleEndian(_buffer.AsSpan(readOffset * _channels, firstPart * _channels), destLeBytes);

        int secondPart = framesToRead - firstPart;
        if (secondPart > 0)
        {
            WriteShortsAsLittleEndian(
                _buffer.AsSpan(0, secondPart * _channels),
                destLeBytes.Slice(firstPart * _channels * 2));
        }

        Volatile.Write(ref _readFrameIndex, r + framesToRead);
        return true;
    }

    public void Clear()
    {
        long w = Volatile.Read(ref _writeFrameIndex);
        Volatile.Write(ref _readFrameIndex, w);
    }

    private static void WriteShortsAsLittleEndian(ReadOnlySpan<short> src, Span<byte> dst)
    {
        for (int i = 0; i < src.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 2, 2), src[i]);
        }
    }
}
