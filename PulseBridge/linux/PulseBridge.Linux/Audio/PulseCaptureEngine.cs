using System.Diagnostics;
using System.Runtime.InteropServices;
using PulseBridge.Core.Audio;
using PulseBridge.Core.Protocol;
using PulseBridge.Linux.Native;
using PulseBridge.Linux.Services;

namespace PulseBridge.Linux.Audio;

public sealed record AudioEndpointInfo(
    string Id,
    string FriendlyName,
    bool IsDefault,
    int SampleRate,
    int Channels,
    string FormatDescription)
{
    public override string ToString() =>
        Id == PulseCaptureEngine.DefaultDeviceId
            ? "Default Playback Device"
            : $"{FriendlyName} — {SampleRate} Hz / {Channels} ch";
}

/// <summary>
/// Captures Linux desktop system audio from a sink's PulseAudio/PipeWire monitor
/// source (the equivalent of WASAPI loopback), converts it to interleaved stereo
/// PCM16 at 48 kHz, and feeds the shared SPSC ring buffer. Mirrors the Windows
/// WasapiLoopbackEngine pipeline: test-tone generator, resampling flag, restart
/// on device/format changes, and retry-with-backoff on capture errors.
/// </summary>
public sealed class PulseCaptureEngine : IDisposable
{
    public const string DefaultDeviceId = "__default__";

    private readonly SpscAudioRingBuffer _ringBuffer;
    private readonly DiagnosticLogger _logger;
    private readonly TestToneGenerator _testTone = new(ProtocolConstants.PrimarySampleRate, 1000.0, 0.20);

    private Thread? _captureThread;
    private CancellationTokenSource? _cts;
    private volatile bool _isRunning;
    private volatile bool _testToneEnabled;
    private volatile bool _restartRequested;
    private string _selectedDeviceId = DefaultDeviceId;

    public event Action<AudioEndpointInfo>? ActiveFormatChanged;
    public event Action<string>? CaptureError;

    public bool IsRunning => _isRunning;

    public bool IsTestToneEnabled => _testToneEnabled;

    public AudioEndpointInfo? CurrentFormatInfo { get; private set; }

    public bool LastChunkWasResampled { get; private set; }

    public PulseCaptureEngine(SpscAudioRingBuffer ringBuffer, DiagnosticLogger logger)
    {
        _ringBuffer = ringBuffer;
        _logger = logger;
    }

    public List<AudioEndpointInfo> GetEndpoints()
    {
        var (_, sinks) = PulseSinkEnumerator.Enumerate();
        var endpoints = new List<AudioEndpointInfo>
        {
            new(DefaultDeviceId, "Default Playback Device", true, 0, 0, "Resolved at stream start")
        };
        endpoints.AddRange(sinks.Select(s => new AudioEndpointInfo(
            s.Name,
            s.DisplayName,
            s.IsDefault,
            s.SampleRate,
            s.Channels,
            $"{s.FormatDescription} sink monitor")));
        return endpoints;
    }

    public void SelectDevice(string deviceId)
    {
        if (_selectedDeviceId == deviceId) return;
        _selectedDeviceId = deviceId;
        _restartRequested = true;
    }

    public void SetTestToneEnabled(bool enabled)
    {
        if (_testToneEnabled == enabled) return;
        _testToneEnabled = enabled;
        if (enabled)
        {
            _testTone.Reset();
        }
        _restartRequested = true;
        _logger.Log("Audio", enabled ? "1 kHz test tone enabled" : "Test tone disabled, resuming system audio capture");
    }

    public void Start()
    {
        if (_isRunning) return;
        _cts = new CancellationTokenSource();
        _isRunning = true;
        _ringBuffer.Clear();
        _captureThread = new Thread(() => CaptureLoop(_cts.Token))
        {
            Name = "PulseBridge-PulseCapture",
            IsBackground = true,
            Priority = ThreadPriority.Highest
        };
        _captureThread.Start();
    }

    public void Stop()
    {
        if (!_isRunning) return;
        _isRunning = false;
        _cts?.Cancel();
        _captureThread?.Join(1500);
        _captureThread = null;
        _cts?.Dispose();
        _cts = null;
        _ringBuffer.Clear();
    }

    private void CaptureLoop(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                _restartRequested = false;

                if (_testToneEnabled)
                {
                    RunTestToneLoop(token);
                    continue;
                }

                try
                {
                    RunDeviceLoop(token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.Log("Audio", $"PulseAudio capture exception: {ex.Message}");
                    CaptureError?.Invoke(ex.Message);
                    if (!token.IsCancellationRequested)
                    {
                        Thread.Sleep(400);
                    }
                }
            }
        }
        finally
        {
            _isRunning = false;
        }
    }

    private void RunTestToneLoop(CancellationToken token)
    {
        const int framesPerChunk = ProtocolConstants.PrimaryFramesPerPacket; // 240 frames = 5 ms
        short[] toneBuffer = new short[framesPerChunk * 2];
        var toneInfo = new AudioEndpointInfo(
            "__test_tone__",
            "1 kHz Diagnostic Test Tone",
            false,
            ProtocolConstants.PrimarySampleRate,
            ProtocolConstants.PrimaryChannels,
            "PCM 16-bit (Internal Generator)");
        CurrentFormatInfo = toneInfo;
        LastChunkWasResampled = false;
        ActiveFormatChanged?.Invoke(toneInfo);

        long nextTick = Stopwatch.GetTimestamp();
        long ticksPer5Ms = Stopwatch.Frequency * framesPerChunk / ProtocolConstants.PrimarySampleRate;

        while (!token.IsCancellationRequested && _testToneEnabled && !_restartRequested)
        {
            _testTone.FillInterleavedStereoPcm16(toneBuffer, framesPerChunk);
            _ringBuffer.WriteFrames(toneBuffer);

            nextTick += ticksPer5Ms;
            while (!token.IsCancellationRequested && _testToneEnabled)
            {
                long remaining = nextTick - Stopwatch.GetTimestamp();
                if (remaining <= 0) break;
                double remainingMs = remaining * 1000.0 / Stopwatch.Frequency;
                if (remainingMs > 2.0)
                {
                    Thread.Sleep(1);
                }
                else
                {
                    Thread.SpinWait(64);
                }
            }
        }
    }

    private void RunDeviceLoop(CancellationToken token)
    {
        var (defaultSinkName, sinks) = PulseSinkEnumerator.Enumerate();

        string sinkName = _selectedDeviceId == DefaultDeviceId
            ? defaultSinkName ?? throw new PulseException("No default sink found (is PulseAudio/PipeWire running?)")
            : _selectedDeviceId;

        string monitorSource = sinkName + ".monitor";

        var sink = sinks.FirstOrDefault(s => string.Equals(s.Name, sinkName, StringComparison.Ordinal));
        int sourceSampleRate = sink?.SampleRate is > 0 ? sink.SampleRate : ProtocolConstants.PrimarySampleRate;
        int sourceChannels = sink?.Channels is > 0 ? sink.Channels : ProtocolConstants.PrimaryChannels;

        // Capture float32 LE at the sink's native rate/channel layout; the
        // PcmAudioConverter downmixes to stereo and resamples to 48 kHz when
        // needed (same contract as the Windows WASAPI mix-format path).
        var converter = new PcmAudioConverter(
            sourceSampleRate,
            sourceChannels,
            InputSampleEncoding.IeeeFloat32,
            ProtocolConstants.PrimarySampleRate);
        LastChunkWasResampled = converter.RequiresResampling;

        var info = new AudioEndpointInfo(
            sinkName,
            sink?.DisplayName ?? sinkName,
            sink?.IsDefault ?? false,
            sourceSampleRate,
            sourceChannels,
            $"{sink?.FormatDescription ?? "Float 32-bit LE"} → PCM 16-bit stereo" +
            (converter.RequiresResampling ? $" @ {ProtocolConstants.PrimarySampleRate} Hz (resampled)" : ""));
        CurrentFormatInfo = info;
        ActiveFormatChanged?.Invoke(info);

        _logger.Log("Audio", $"Capturing '{monitorSource}' ({sourceSampleRate} Hz, {sourceChannels}ch, float32 LE, resampled={converter.RequiresResampling})");

        int bytesPerFrame = sourceChannels * 4;

        // Own context + mainloop + record stream for the capture thread. The
        // mainloop is pumped by this thread; stream data arrives through the
        // context connection and is drained with pa_stream_peek/pa_stream_drop.
        IntPtr mainloop = LibPulse.pa_mainloop_new();
        if (mainloop == IntPtr.Zero)
        {
            throw new PulseException("pa_mainloop_new failed (out of memory?)");
        }

        IntPtr context = IntPtr.Zero;
        IntPtr stream = IntPtr.Zero;
        try
        {
            context = LibPulse.pa_context_new(LibPulse.pa_mainloop_get_api(mainloop), "PulseBridge");
            if (context == IntPtr.Zero)
            {
                throw new PulseException("pa_context_new failed");
            }

            if (LibPulse.pa_context_connect(context, null, 0, IntPtr.Zero) < 0)
            {
                throw new PulseException("pa_context_connect failed: " + LibPulse.ErrorString(LibPulse.pa_context_errno(context)));
            }
            PulseMainloop.WaitForContextReady(mainloop, context, token);

            var sampleSpec = new LibPulse.PaSampleSpec
            {
                Format = LibPulse.PaSampleFloat32Ne,
                Rate = (uint)sourceSampleRate,
                Channels = (byte)sourceChannels
            };
            stream = LibPulse.pa_stream_new(context, "PulseBridge system capture", ref sampleSpec, IntPtr.Zero);
            if (stream == IntPtr.Zero)
            {
                throw new PulseException("pa_stream_new failed");
            }

            var bufferAttr = new LibPulse.PaBufferAttr
            {
                Maxlength = 0xFFFFFFFF,                                        // server default
                Tlength = (uint)(sourceSampleRate * bytesPerFrame * 20 / 1000), // 20 ms server buffer
                Prebuf = 0xFFFFFFFF,                                           // server default
                Minreq = 0xFFFFFFFF,                                           // server default
                Fragsize = (uint)(sourceSampleRate * bytesPerFrame * 5 / 1000)  // 5 ms fragment
            };
            int connectRc = LibPulse.pa_stream_connect_record(stream, monitorSource, ref bufferAttr, 0);
            if (connectRc < 0)
            {
                throw new PulseException($"pa_stream_connect_record failed on '{monitorSource}' (rc={connectRc}, stream state={LibPulse.pa_stream_get_state(stream)})");
            }
            PulseMainloop.WaitForStreamReady(mainloop, stream, token);

            int chunkBytes = Math.Max(1, sourceSampleRate * 10 / 1000) * bytesPerFrame; // ~10 ms drain target
            byte[] rawScratch = new byte[Math.Max(chunkBytes * 4, 16384)];
            short[] pcmOutScratch = new short[Math.Max(16384, ProtocolConstants.PrimarySampleRate * 2 / 10)];

            while (!token.IsCancellationRequested && !_restartRequested && !_testToneEnabled)
            {
                // Drain everything currently buffered by the stream.
                bool drainedAny = false;
                nuint readable = LibPulse.pa_stream_readable_size(stream);
                while ((long)readable >= 0 && readable > 0 &&
                       !token.IsCancellationRequested && !_restartRequested && !_testToneEnabled)
                {
                    if (LibPulse.pa_stream_peek(stream, out IntPtr dataPtr, out nuint fragmentBytes) != 0 || fragmentBytes == 0)
                    {
                        break;
                    }

                    if (fragmentBytes > (nuint)rawScratch.Length)
                    {
                        rawScratch = new byte[(long)fragmentBytes * 2];
                    }
                    int toCopy = (int)Math.Min((long)fragmentBytes, rawScratch.Length);
                    Marshal.Copy(dataPtr, rawScratch, 0, toCopy);
                    LibPulse.pa_stream_drop(stream);

                    int maxOutSamples = (int)Math.Ceiling((double)toCopy / bytesPerFrame * ProtocolConstants.PrimarySampleRate / sourceSampleRate + 16) * 2;
                    if (maxOutSamples > pcmOutScratch.Length)
                    {
                        pcmOutScratch = new short[maxOutSamples];
                    }

                    int convertedFrames = converter.ConvertToStereoPcm16(
                        rawScratch.AsSpan(0, toCopy),
                        pcmOutScratch);
                    if (convertedFrames > 0)
                    {
                        _ringBuffer.WriteFrames(pcmOutScratch.AsSpan(0, convertedFrames * 2));
                    }
                    drainedAny = true;
                    readable = LibPulse.pa_stream_readable_size(stream);
                }

                if (drainedAny)
                {
                    continue;
                }

                // No data buffered: verify the stream is still healthy, then
                // pump the mainloop briefly waiting for the next server chunk.
                int streamState = LibPulse.pa_stream_get_state(stream);
                if (streamState == LibPulse.PaStreamFailed || streamState == LibPulse.PaStreamTerminated)
                {
                    throw new PulseException($"Capture stream entered state {streamState} (device removed, suspended, or server restarted?)");
                }

                token.ThrowIfCancellationRequested();
                PulseMainloop.PumpOnce(mainloop);
            }
        }
        finally
        {
            if (stream != IntPtr.Zero)
            {
                try { LibPulse.pa_stream_disconnect(stream); } catch { }
                LibPulse.pa_stream_unref(stream);
            }
            if (context != IntPtr.Zero)
            {
                LibPulse.pa_context_unref(context);
            }
            LibPulse.pa_mainloop_free(mainloop);
        }
    }

    public void Dispose()
    {
        Stop();
    }
}