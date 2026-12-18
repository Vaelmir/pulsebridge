using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using PulseBridge.Core.Audio;
using PulseBridge.Core.Protocol;
using PulseBridge.Windows.Native;
using PulseBridge.Windows.Services;

namespace PulseBridge.Windows.Audio;

public sealed record AudioEndpointInfo(
    string Id,
    string DisplayName,
    bool IsDefaultOption,
    int SampleRate,
    int Channels,
    string EncodingDescription);

public sealed class WasapiLoopbackEngine : IMMNotificationClient, IDisposable
{
    public const string DefaultDeviceId = "__default__";

    private readonly SpscAudioRingBuffer _ringBuffer;
    private readonly DiagnosticLogger _logger;
    private readonly TestToneGenerator _testTone = new(ProtocolConstants.PrimarySampleRate, 1000.0, 0.20);

    private MMDeviceEnumerator? _enumerator;
    private Thread? _captureThread;
    private CancellationTokenSource? _cts;
    private volatile bool _isRunning;
    private volatile bool _testToneEnabled;
    private volatile bool _restartRequested;
    private string _selectedDeviceId = DefaultDeviceId;

    public event Action? EndpointsChanged;
    public event Action<AudioEndpointInfo>? ActiveFormatChanged;
    public event Action<string>? CaptureError;

    public bool IsRunning => _isRunning;
    public bool IsTestToneEnabled
    {
        get => _testToneEnabled;
        set
        {
            _testToneEnabled = value;
            if (value) _testTone.Reset();
            _logger.Log("Audio", value ? "1 kHz diagnostic test tone enabled" : "1 kHz diagnostic test tone disabled");
        }
    }

    public AudioEndpointInfo? CurrentFormatInfo { get; private set; }
    public bool LastChunkWasResampled { get; private set; }

    public WasapiLoopbackEngine(SpscAudioRingBuffer ringBuffer, DiagnosticLogger logger)
    {
        _ringBuffer = ringBuffer;
        _logger = logger;
        try
        {
            _enumerator = new MMDeviceEnumerator();
            _enumerator.RegisterEndpointNotificationCallback(this);
        }
        catch (Exception ex)
        {
            _logger.Log("Audio", $"MMDeviceEnumerator init failed: {ex.Message}");
        }
    }

    public List<AudioEndpointInfo> GetEndpoints()
    {
        var list = new List<AudioEndpointInfo>();
        if (_enumerator == null) return list;

        MMDevice? defaultDev = null;
        try
        {
            defaultDev = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var fmt = defaultDev.AudioClient.MixFormat;
            list.Add(new AudioEndpointInfo(
                DefaultDeviceId,
                $"Default Playback Device ({defaultDev.FriendlyName})",
                true,
                fmt.SampleRate,
                fmt.Channels,
                DescribeWaveFormat(fmt)));
        }
        catch (Exception ex)
        {
            _logger.Log("Audio", $"No default render endpoint found: {ex.Message}");
        }

        try
        {
            var devices = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var dev in devices)
            {
                try
                {
                    var fmt = dev.AudioClient.MixFormat;
                    list.Add(new AudioEndpointInfo(
                        dev.ID,
                        dev.FriendlyName,
                        false,
                        fmt.SampleRate,
                        fmt.Channels,
                        DescribeWaveFormat(fmt)));
                }
                catch
                {
                    // Skip endpoints whose MixFormat cannot be queried right now
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Log("Audio", $"Endpoint enumeration error: {ex.Message}");
        }

        return list;
    }

    public void SelectDevice(string deviceId)
    {
        if (string.Equals(_selectedDeviceId, deviceId, StringComparison.Ordinal)) return;
        _selectedDeviceId = string.IsNullOrWhiteSpace(deviceId) ? DefaultDeviceId : deviceId;
        _logger.Log("Audio", $"Selected audio endpoint: {(_selectedDeviceId == DefaultDeviceId ? "Default" : _selectedDeviceId)}");
        if (_isRunning)
        {
            _restartRequested = true;
        }
    }

    public void Start()
    {
        if (_isRunning) return;
        _cts = new CancellationTokenSource();
        _isRunning = true;
        _ringBuffer.Clear();
        _captureThread = new Thread(() => CaptureLoop(_cts.Token))
        {
            Name = "PulseBridge-WASAPI-Capture",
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
        uint taskIndex = 0;
        IntPtr mmcssHandle = Win32Native.AvSetMmThreadCharacteristics("Pro Audio", out taskIndex);
        Win32Native.timeBeginPeriod(1);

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
                    RunWasapiDeviceLoop(token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.Log("Audio", $"WASAPI capture exception: {ex.Message}");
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
            Win32Native.timeEndPeriod(1);
            if (mmcssHandle != IntPtr.Zero)
            {
                Win32Native.AvRevertMmThreadCharacteristics(mmcssHandle);
            }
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

    private void RunWasapiDeviceLoop(CancellationToken token)
    {
        if (_enumerator == null) throw new InvalidOperationException("MMDeviceEnumerator unavailable.");

        using MMDevice device = _selectedDeviceId == DefaultDeviceId
            ? _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            : _enumerator.GetDevice(_selectedDeviceId);

        using AudioClient audioClient = device.AudioClient;
        WaveFormat mixFormat = audioClient.MixFormat;
        InputSampleEncoding encoding = ResolveSampleEncoding(mixFormat);

        var info = new AudioEndpointInfo(
            device.ID,
            device.FriendlyName,
            _selectedDeviceId == DefaultDeviceId,
            mixFormat.SampleRate,
            mixFormat.Channels,
            DescribeWaveFormat(mixFormat));
        CurrentFormatInfo = info;
        ActiveFormatChanged?.Invoke(info);

        var converter = new PcmAudioConverter(
            mixFormat.SampleRate,
            mixFormat.Channels,
            encoding,
            ProtocolConstants.PrimarySampleRate);
        LastChunkWasResampled = converter.RequiresResampling;

        _logger.Log("Audio", $"Starting event-driven WASAPI loopback on '{device.FriendlyName}' ({mixFormat.SampleRate} Hz, {mixFormat.Channels}ch, {DescribeWaveFormat(mixFormat)}, resampled={converter.RequiresResampling})");

        const long bufferDuration100Ns = 100_000; // 10 ms buffer
        bool eventMode = true;
        try
        {
            audioClient.Initialize(
                AudioClientShareMode.Shared,
                AudioClientStreamFlags.Loopback | AudioClientStreamFlags.EventCallback,
                bufferDuration100Ns,
                0,
                mixFormat,
                Guid.Empty);
        }
        catch (COMException ex)
        {
            _logger.Log("Audio", $"EventCallback loopback rejected (0x{ex.HResult:X8}), falling back to polling loopback.");
            eventMode = false;
            audioClient.Initialize(
                AudioClientShareMode.Shared,
                AudioClientStreamFlags.Loopback,
                bufferDuration100Ns,
                0,
                mixFormat,
                Guid.Empty);
        }

        using var audioReadyEvent = new AutoResetEvent(false);
        if (eventMode)
        {
            audioClient.SetEventHandle(audioReadyEvent.SafeWaitHandle.DangerousGetHandle());
        }

        using AudioCaptureClient captureClient = audioClient.AudioCaptureClient;
        int bytesPerFrame = mixFormat.BlockAlign;
        byte[] rawScratch = new byte[Math.Max(16384, mixFormat.SampleRate * bytesPerFrame / 10)];
        short[] pcmOutScratch = new short[Math.Max(16384, ProtocolConstants.PrimarySampleRate * 2 / 10)];

        audioClient.Start();
        try
        {
            while (!token.IsCancellationRequested && !_restartRequested && !_testToneEnabled)
            {
                if (eventMode)
                {
                    audioReadyEvent.WaitOne(5);
                }
                else
                {
                    Thread.Sleep(2);
                }

                int packetFrames = captureClient.GetNextPacketSize();
                while (packetFrames > 0)
                {
                    IntPtr dataPtr = captureClient.GetBuffer(out int framesRead, out AudioClientBufferFlags flags);
                    try
                    {
                        if (framesRead > 0)
                        {
                            int byteCount = framesRead * bytesPerFrame;
                            if ((flags & AudioClientBufferFlags.Silent) != 0)
                            {
                                int outFrames = (int)Math.Ceiling((double)framesRead * ProtocolConstants.PrimarySampleRate / mixFormat.SampleRate);
                                int sampleCount = Math.Min(outFrames * 2, pcmOutScratch.Length);
                                Array.Clear(pcmOutScratch, 0, sampleCount);
                                _ringBuffer.WriteFrames(pcmOutScratch.AsSpan(0, sampleCount));
                            }
                            else
                            {
                                if (byteCount > rawScratch.Length)
                                {
                                    rawScratch = new byte[byteCount];
                                }
                                Marshal.Copy(dataPtr, rawScratch, 0, byteCount);

                                int maxOutSamples = (int)Math.Ceiling((double)framesRead * ProtocolConstants.PrimarySampleRate / mixFormat.SampleRate + 16) * 2;
                                if (maxOutSamples > pcmOutScratch.Length)
                                {
                                    pcmOutScratch = new short[maxOutSamples];
                                }

                                int convertedFrames = converter.ConvertToStereoPcm16(
                                    rawScratch.AsSpan(0, byteCount),
                                    pcmOutScratch);
                                if (convertedFrames > 0)
                                {
                                    _ringBuffer.WriteFrames(pcmOutScratch.AsSpan(0, convertedFrames * 2));
                                }
                            }
                        }
                    }
                    finally
                    {
                        captureClient.ReleaseBuffer(framesRead);
                    }

                    packetFrames = captureClient.GetNextPacketSize();
                }
            }
        }
        finally
        {
            try { audioClient.Stop(); } catch { }
            try { audioClient.Reset(); } catch { }
        }
    }

    private static InputSampleEncoding ResolveSampleEncoding(WaveFormat format)
    {
        if (format is WaveFormatExtensible ext)
        {
            if (ext.SubFormat == AudioSubtypes.IEEE_FLOAT) return InputSampleEncoding.IeeeFloat32;
            if (ext.SubFormat == AudioSubtypes.PCM)
            {
                return ext.BitsPerSample switch
                {
                    16 => InputSampleEncoding.Pcm16,
                    24 => InputSampleEncoding.Pcm24,
                    32 => InputSampleEncoding.Pcm32,
                    _ => InputSampleEncoding.Pcm16
                };
            }
        }

        if (format.Encoding == WaveFormatEncoding.IeeeFloat) return InputSampleEncoding.IeeeFloat32;
        return format.BitsPerSample switch
        {
            16 => InputSampleEncoding.Pcm16,
            24 => InputSampleEncoding.Pcm24,
            32 => InputSampleEncoding.Pcm32,
            _ => InputSampleEncoding.IeeeFloat32
        };
    }

    private static string DescribeWaveFormat(WaveFormat format)
    {
        var enc = ResolveSampleEncoding(format);
        return enc switch
        {
            InputSampleEncoding.IeeeFloat32 => "IEEE Float 32-bit",
            InputSampleEncoding.Pcm16 => "PCM 16-bit",
            InputSampleEncoding.Pcm24 => "PCM 24-bit",
            InputSampleEncoding.Pcm32 => "PCM 32-bit",
            _ => format.Encoding.ToString()
        };
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        _logger.Log("Audio", $"Device state changed: {deviceId} -> {newState}");
        EndpointsChanged?.Invoke();
        if (_isRunning && (deviceId == _selectedDeviceId || _selectedDeviceId == DefaultDeviceId))
        {
            _restartRequested = true;
        }
    }

    public void OnDeviceAdded(string pwstrDeviceId)
    {
        _logger.Log("Audio", $"Playback endpoint added: {pwstrDeviceId}");
        EndpointsChanged?.Invoke();
    }

    public void OnDeviceRemoved(string deviceId)
    {
        _logger.Log("Audio", $"Playback endpoint removed: {deviceId}");
        EndpointsChanged?.Invoke();
        if (_isRunning && deviceId == _selectedDeviceId)
        {
            _restartRequested = true;
        }
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia)
        {
            _logger.Log("Audio", $"Default playback endpoint changed: {defaultDeviceId}");
            EndpointsChanged?.Invoke();
            if (_isRunning && _selectedDeviceId == DefaultDeviceId)
            {
                _restartRequested = true;
            }
        }
    }

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void Dispose()
    {
        Stop();
        try
        {
            _enumerator?.UnregisterEndpointNotificationCallback(this);
            _enumerator?.Dispose();
        }
        catch { }
    }
}

internal static class AudioSubtypes
{
    public static readonly Guid PCM = new("00000001-0000-0010-8000-00aa00389b71");
    public static readonly Guid IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");
}
