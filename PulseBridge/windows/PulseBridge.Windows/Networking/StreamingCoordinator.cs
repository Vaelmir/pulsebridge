using System.Diagnostics;
using PulseBridge.Core.Audio;
using PulseBridge.Core.Protocol;
using PulseBridge.Windows.Audio;
using PulseBridge.Windows.Native;
using PulseBridge.Windows.Services;

namespace PulseBridge.Windows.Networking;

public sealed class StreamingCoordinator : IDisposable
{
    private readonly SpscAudioRingBuffer _ringBuffer;
    private readonly WasapiLoopbackEngine _captureEngine;
    private readonly UdpAudioTransport _udpTransport;
    private readonly AdbUsbTransport _usbTransport;
    private readonly DiagnosticLogger _logger;

    private Thread? _senderThread;
    private CancellationTokenSource? _cts;
    private volatile bool _isStreaming;
private uint _sequenceNumber;
private long _captureTimelineNs;
private long _lastDroppedFrames;
private long _totalPacketsSent;
    private long _packetsWindowCount;
    private long _packetsPerSecond;
    private long _lastRateCheckTimestamp;

    public WasapiLoopbackEngine CaptureEngine => _captureEngine;
    public UdpAudioTransport UdpTransport => _udpTransport;
    public AdbUsbTransport UsbTransport => _usbTransport;
    public bool IsStreaming => _isStreaming;
    public int QueuedFrames => _ringBuffer.AvailableFrames;

    public StreamingCoordinator(AppSettings settings, DiagnosticLogger logger)
    {
        _logger = logger;
        // 500 ms ring capacity, capped at 200 ms unread backlog to absorb Wi-Fi send stalls
        // without cutting music. Stale drops are telemetry only; normal operation stays near 0.
        _ringBuffer = new SpscAudioRingBuffer(capacityFrames: 240 * 200, channels: 2, maxBufferedFrames: 240 * 80);
        _captureEngine = new WasapiLoopbackEngine(_ringBuffer, logger);
        _udpTransport = new UdpAudioTransport(
            settings.UdpPort,
            logger,
            () => settings.AutoDiscover,
            () => (uint)_ringBuffer.AvailableFrames);
        _usbTransport = new AdbUsbTransport(
            ProtocolConstants.DefaultUsbTcpPort,
            logger,
            () => (uint)_ringBuffer.AvailableFrames);
    }

    public void StartListening()
    {
        _udpTransport.Start();
        _usbTransport.Start();
    }

    public void StartStreaming()
    {
        if (_isStreaming) return;
        StartListening();
        _sequenceNumber = 0;
        _totalPacketsSent = 0;
        _packetsWindowCount = 0;
        _packetsPerSecond = 0;
        _lastRateCheckTimestamp = Stopwatch.GetTimestamp();
        _captureTimelineNs = NowNs();
        _lastDroppedFrames = _ringBuffer.DroppedStaleFrames;

        _cts = new CancellationTokenSource();
        _isStreaming = true;
        _captureEngine.Start();

        _senderThread = new Thread(() => SenderLoop(_cts.Token))
        {
            Name = "PulseBridge-Packet-Sender",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _senderThread.Start();
        _logger.Log("Engine", "Audio streaming started");
    }

    public void StopStreaming()
    {
        if (!_isStreaming) return;
        _isStreaming = false;
        _cts?.Cancel();
        _captureEngine.Stop();
        _senderThread?.Join(1500);
        _senderThread = null;
        _cts?.Dispose();
        _cts = null;
        _packetsPerSecond = 0;
        _logger.Log("Engine", "Audio streaming stopped");
    }

    public TransportTelemetry GetTelemetry()
    {
        IAudioTransport? active = _usbTransport.IsClientConnected
            ? _usbTransport
            : _udpTransport.IsClientConnected
                ? _udpTransport
                : null;

        string stateText = active != null
            ? $"Connected ({active.TransportName})"
            : _isStreaming
                ? "Streaming / Waiting for Android"
                : _udpTransport.IsListening
                    ? "Listening"
                    : "Stopped";

        return new TransportTelemetry(
            IsConnected: active != null,
            ConnectionStateText: stateText,
            ConnectedDeviceName: active?.ConnectedDeviceName,
            RemoteEndpoint: active?.RemoteEndpoint,
            SessionStartedUtc: active?.SessionStartedUtc,
            LastPacketReceivedUtc: active?.LastPacketReceivedUtc,
            ReceiverStats: active?.LatestReceiverStats ?? default,
            PacketsSentPerSecond: Interlocked.Read(ref _packetsPerSecond),
            TotalPacketsSent: Interlocked.Read(ref _totalPacketsSent),
            StaleFramesDropped: _ringBuffer.DroppedStaleFrames);
    }

    private void SenderLoop(CancellationToken token)
    {
        Win32Native.timeBeginPeriod(1);
        byte[] packetBuffer = new byte[ProtocolConstants.HeaderSize + ProtocolConstants.PrimaryAudioPayloadBytes];
        Span<byte> payloadSpan = packetBuffer.AsSpan(ProtocolConstants.HeaderSize, ProtocolConstants.PrimaryAudioPayloadBytes);
        long lastTimeoutCheck = Stopwatch.GetTimestamp();

        try
        {
            while (!token.IsCancellationRequested)
            {
                bool sentAny = false;
                while (_ringBuffer.TryReadPacketBytes(ProtocolConstants.PrimaryFramesPerPacket, payloadSpan, out _))
                {
                    PacketFlags flags = PacketFlags.None;
                    if (_captureEngine.IsTestToneEnabled) flags |= PacketFlags.TestTone;
                    if (_captureEngine.LastChunkWasResampled) flags |= PacketFlags.Resampled;

                    // Advance a monotonic audio-content timeline by the frames sent
                    // plus any stale frames the ring buffer dropped. The capture
                    // timestamp then reflects the audio, not the sender's send
                    // cadence, so the receiver's interarrival jitter measures
                    // transport/arrival jitter rather than burst drain timing.
                    long droppedFrames = _ringBuffer.DroppedStaleFrames - _lastDroppedFrames;
                    _lastDroppedFrames = _ringBuffer.DroppedStaleFrames;
                    _captureTimelineNs += droppedFrames * 1_000_000_000L / ProtocolConstants.PrimarySampleRate;
                    _captureTimelineNs += ProtocolConstants.PrimaryFramesPerPacket * 1_000_000_000L / ProtocolConstants.PrimarySampleRate;
                    long captureNs = _captureTimelineNs;

                    if (_usbTransport.IsClientConnected)
                    {
                        WriteAndSend(_usbTransport, packetBuffer, flags | PacketFlags.UsbTransport, captureNs);
                    }
                    else if (_udpTransport.IsClientConnected)
                    {
                        WriteAndSend(_udpTransport, packetBuffer, flags, captureNs);
                    }

                    _sequenceNumber++;
                    sentAny = true;
                }

                long now = Stopwatch.GetTimestamp();
                double elapsedSec = (double)(now - _lastRateCheckTimestamp) / Stopwatch.Frequency;
                if (elapsedSec >= 1.0)
                {
                    long count = Interlocked.Exchange(ref _packetsWindowCount, 0);
                    Interlocked.Exchange(ref _packetsPerSecond, (long)Math.Round(count / elapsedSec));
                    _lastRateCheckTimestamp = now;
                }

                if ((double)(now - lastTimeoutCheck) / Stopwatch.Frequency >= 1.0)
                {
                    _udpTransport.CheckSessionTimeout(TimeSpan.FromSeconds(12));
                    _usbTransport.CheckSessionTimeout(TimeSpan.FromSeconds(12));
                    lastTimeoutCheck = now;
                }

                if (!sentAny)
                {
                    Thread.Sleep(1);
                }
            }
        }
        finally
        {
            Win32Native.timeEndPeriod(1);
        }
    }

    private static long NowNs() =>
        (long)((double)Stopwatch.GetTimestamp() * 1_000_000_000.0 / Stopwatch.Frequency);

    private void WriteAndSend(IAudioTransport transport, byte[] packetBuffer, PacketFlags flags, long captureNs)
    {
        var header = new PacketHeader
        {
            ProtocolVersion = ProtocolConstants.ProtocolVersion,
            PacketType = PacketType.AudioData,
            Flags = flags,
            SessionId = transport.ActiveSessionId,
            SequenceNumber = _sequenceNumber,
            CaptureTimestampNs = captureNs,
            SampleRate = ProtocolConstants.PrimarySampleRate,
            ChannelCount = ProtocolConstants.PrimaryChannels,
            AudioFormat = AudioEncodingFormat.PcmS16Le,
            FrameCount = ProtocolConstants.PrimaryFramesPerPacket
        };
        PacketCodec.WriteHeader(packetBuffer, header);

        if (transport.SendAudioPacket(packetBuffer))
        {
            Interlocked.Increment(ref _totalPacketsSent);
            Interlocked.Increment(ref _packetsWindowCount);
        }
    }

    public void Dispose()
    {
        StopStreaming();
        _captureEngine.Dispose();
        _udpTransport.Dispose();
        _usbTransport.Dispose();
    }
}
