using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using PulseBridge.Core.Protocol;
using PulseBridge.Windows.Services;

namespace PulseBridge.Windows.Networking;

public sealed record AdbDeviceInfo(string Serial, string State);

/// <summary>
/// Optional USB transport over ADB reverse TCP (127.0.0.1:39201) with TCP_NODELAY
/// and 4-byte Big-Endian length-prefixed PBA1 frames.
/// </summary>
public sealed class AdbUsbTransport : IAudioTransport
{
    private readonly DiagnosticLogger _logger;
    private readonly int _tcpPort;
    private readonly Func<uint> _queueDepthFramesProvider;

    private TcpListener? _listener;
    private TcpClient? _client;
    private NetworkStream? _stream;
    private Thread? _acceptThread;
    private CancellationTokenSource? _cts;
    private readonly object _clientLock = new();

    private Guid _activeSessionId = Guid.Empty;
    private string? _connectedDeviceName;
    private DateTimeOffset? _sessionStartedUtc;
    private DateTimeOffset? _lastPacketReceivedUtc;
    private ReceiverStreamStats _latestStats;
    private readonly byte[] _frameTxBuffer = new byte[4 + ProtocolConstants.MaxTcpFrameBytes];

    public string TransportName => "USB ADB Reverse";
    public bool IsListening { get; private set; }
    public bool IsClientConnected => _activeSessionId != Guid.Empty && _client?.Connected == true;
    public Guid ActiveSessionId => _activeSessionId;
    public string? ConnectedDeviceName => _connectedDeviceName;
    public string? RemoteEndpoint => _client?.Connected == true ? $"127.0.0.1:{_tcpPort} (USB)" : null;
    public DateTimeOffset? SessionStartedUtc => _sessionStartedUtc;
    public DateTimeOffset? LastPacketReceivedUtc => _lastPacketReceivedUtc;
    public ReceiverStreamStats LatestReceiverStats => _latestStats;

    public AdbUsbTransport(int tcpPort, DiagnosticLogger logger, Func<uint> queueDepthFramesProvider)
    {
        _tcpPort = tcpPort;
        _logger = logger;
        _queueDepthFramesProvider = queueDepthFramesProvider;
    }

    public static List<AdbDeviceInfo> QueryAuthorizedAdbDevices(DiagnosticLogger? logger = null)
    {
        var result = new List<AdbDeviceInfo>();
        try
        {
            var psi = new ProcessStartInfo("adb", "devices")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return result;
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(2000);

            foreach (string rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(line))
                    continue;
                var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    result.Add(new AdbDeviceInfo(parts[0], parts[1]));
                }
            }
        }
        catch (Exception ex)
        {
            logger?.Log("USB", $"ADB query failed (ensure Android Platform Tools 'adb.exe' is in PATH): {ex.Message}");
        }
        return result;
    }

    public bool TrySetupAdbReverse(out string statusMessage)
    {
        var devices = QueryAuthorizedAdbDevices(_logger);
        var authorized = devices.FirstOrDefault(d => d.State.Equals("device", StringComparison.OrdinalIgnoreCase));
        if (authorized == null)
        {
            statusMessage = devices.Any(d => d.State.Equals("unauthorized", StringComparison.OrdinalIgnoreCase))
                ? "USB device detected but unauthorized. Accept the USB debugging prompt on your Android phone."
                : "No authorized Android ADB device detected. Enable USB Debugging and connect USB cable.";
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo("adb", $"-s {authorized.Serial} reverse tcp:{_tcpPort} tcp:{_tcpPort}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null)
            {
                statusMessage = "Failed to start adb.exe.";
                return false;
            }
            string err = proc.StandardError.ReadToEnd();
            proc.WaitForExit(3000);
            if (proc.ExitCode == 0)
            {
                statusMessage = $"ADB reverse active on {authorized.Serial} (tcp:{_tcpPort} -> tcp:{_tcpPort}).";
                _logger.Log("USB", statusMessage);
                return true;
            }
            statusMessage = $"ADB reverse failed: {err.Trim()}";
            _logger.Log("USB", statusMessage);
            return false;
        }
        catch (Exception ex)
        {
            statusMessage = $"ADB execution failed: {ex.Message}";
            _logger.Log("USB", statusMessage);
            return false;
        }
    }

    public void Start()
    {
        if (IsListening) return;
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Loopback, _tcpPort);
        _listener.Start();
        IsListening = true;
        _logger.Log("USB", $"ADB reverse TCP listener started on 127.0.0.1:{_tcpPort}");

        _acceptThread = new Thread(() => AcceptLoop(_cts.Token))
        {
            Name = "PulseBridge-USB-Accept",
            IsBackground = true
        };
        _acceptThread.Start();
    }

    public void Stop()
    {
        if (!IsListening) return;
        IsListening = false;
        _cts?.Cancel();
        CloseClient();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        _acceptThread?.Join(1000);
        _acceptThread = null;
        _cts?.Dispose();
        _cts = null;

        try
        {
            var psi = new ProcessStartInfo("adb", $"reverse --remove tcp:{_tcpPort}")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            Process.Start(psi)?.WaitForExit(1000);
        }
        catch { }
    }

    public bool SendAudioPacket(ReadOnlySpan<byte> packetBytes)
    {
        lock (_clientLock)
        {
            if (_activeSessionId == Guid.Empty || _client == null || _stream == null || !_client.Connected)
            {
                return false;
            }

            // Do not block if TCP send socket is congested; drop stale frame instead
            if (!_client.Client.Poll(0, SelectMode.SelectWrite))
            {
                return false;
            }

            return WriteFramedUnsafe(packetBytes);
        }
    }

    public void CheckSessionTimeout(TimeSpan timeout)
    {
        lock (_clientLock)
        {
            if (_activeSessionId == Guid.Empty || _lastPacketReceivedUtc == null) return;
            if (DateTimeOffset.UtcNow - _lastPacketReceivedUtc.Value > timeout)
            {
                _logger.Log("USB", "USB session timed out.");
                CloseClientUnsafe();
            }
        }
    }

    private void AcceptLoop(CancellationToken token)
    {
        byte[] lenPrefix = new byte[4];
        byte[] rxBuf = new byte[2048];
        byte[] txBuf = new byte[512];

        while (!token.IsCancellationRequested && _listener != null)
        {
            try
            {
                TcpClient client = _listener.AcceptTcpClient();
                client.NoDelay = true;
                client.SendBufferSize = 4096;
                client.ReceiveBufferSize = 16384;

                lock (_clientLock)
                {
                    CloseClientUnsafe();
                    _client = client;
                    _stream = client.GetStream();
                }

                _logger.Log("USB", "USB client socket connected");
                RunClientReadLoop(client.GetStream(), lenPrefix, rxBuf, txBuf, token);
            }
            catch (SocketException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Log("USB", $"USB accept/read error: {ex.Message}");
                CloseClient();
            }
        }
    }

    private void RunClientReadLoop(NetworkStream stream, byte[] lenPrefix, byte[] rxBuf, byte[] txBuf, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (!ReadExact(stream, lenPrefix, 4)) break;
            int frameLen = (int)BinaryPrimitives.ReadUInt32BigEndian(lenPrefix);
            if (frameLen < ProtocolConstants.HeaderSize || frameLen > rxBuf.Length) break;
            if (!ReadExact(stream, rxBuf, frameLen)) break;

            long receiveNs = (long)((double)Stopwatch.GetTimestamp() * 1_000_000_000.0 / Stopwatch.Frequency);
            var span = rxBuf.AsSpan(0, frameLen);
            if (!PacketCodec.TryReadHeader(span, out var header)) continue;
            var payload = span.Slice(ProtocolConstants.HeaderSize);

            switch (header.PacketType)
            {
                case PacketType.ConnectRequest:
                {
                    if (!PacketCodec.TryReadConnectRequest(payload, out _, out _, out _, out string devName)) break;
                    lock (_clientLock)
                    {
                        _activeSessionId = Guid.NewGuid();
                        _connectedDeviceName = string.IsNullOrWhiteSpace(devName) ? "Android USB" : $"{devName} (USB)";
                        _sessionStartedUtc = DateTimeOffset.UtcNow;
                        _lastPacketReceivedUtc = DateTimeOffset.UtcNow;
                        _latestStats = default;

                        int len = PacketCodec.WriteConnectAccepted(
                            txBuf,
                            _activeSessionId,
                            ProtocolConstants.PrimarySampleRate,
                            ProtocolConstants.PrimaryChannels,
                            AudioEncodingFormat.PcmS16Le,
                            ProtocolConstants.PrimaryFramesPerPacket,
                            Environment.MachineName,
                            PacketFlags.UsbTransport);
                        WriteFramedUnsafe(txBuf.AsSpan(0, len));
                    }
                    _logger.Log("USB", $"USB session accepted for {_connectedDeviceName}");
                    break;
                }
                case PacketType.Heartbeat:
                {
                    if (!PacketCodec.TryReadHeartbeat(payload, out long clientSendNs, out _, out _, out _)) break;
                    lock (_clientLock)
                    {
                        if (_activeSessionId == Guid.Empty || header.SessionId != _activeSessionId) break;
                        _lastPacketReceivedUtc = DateTimeOffset.UtcNow;
                        long sendNs = (long)((double)Stopwatch.GetTimestamp() * 1_000_000_000.0 / Stopwatch.Frequency);
                        int len = PacketCodec.WriteHeartbeatResponse(
                            txBuf,
                            header.SessionId,
                            header.SequenceNumber,
                            clientSendNs,
                            receiveNs,
                            sendNs,
                            0,
                            _queueDepthFramesProvider(),
                            PacketFlags.UsbTransport);
                        WriteFramedUnsafe(txBuf.AsSpan(0, len));
                    }
                    break;
                }
                case PacketType.StreamStats:
                {
                    if (!PacketCodec.TryReadStreamStats(payload, out var stats)) break;
                    lock (_clientLock)
                    {
                        if (_activeSessionId == Guid.Empty || header.SessionId != _activeSessionId) break;
                        _lastPacketReceivedUtc = DateTimeOffset.UtcNow;
                        _latestStats = stats;
                    }
                    break;
                }
                case PacketType.Disconnect:
                {
                    CloseClient();
                    return;
                }
            }
        }
        CloseClient();
    }

    private bool WriteFramedUnsafe(ReadOnlySpan<byte> packetBytes)
    {
        if (_stream == null || packetBytes.Length > ProtocolConstants.MaxTcpFrameBytes) return false;
        try
        {
            BinaryPrimitives.WriteUInt32BigEndian(_frameTxBuffer.AsSpan(0, 4), (uint)packetBytes.Length);
            packetBytes.CopyTo(_frameTxBuffer.AsSpan(4));
            _stream.Write(_frameTxBuffer, 0, 4 + packetBytes.Length);
            return true;
        }
        catch (IOException)
        {
            CloseClientUnsafe();
            return false;
        }
        catch (SocketException)
        {
            CloseClientUnsafe();
            return false;
        }
    }

    private static bool ReadExact(NetworkStream stream, byte[] buffer, int length)
    {
        int total = 0;
        while (total < length)
        {
            int read = stream.Read(buffer, total, length - total);
            if (read <= 0) return false;
            total += read;
        }
        return true;
    }

    private void CloseClient()
    {
        lock (_clientLock)
        {
            CloseClientUnsafe();
        }
    }

    private void CloseClientUnsafe()
    {
        _activeSessionId = Guid.Empty;
        _connectedDeviceName = null;
        _sessionStartedUtc = null;
        _lastPacketReceivedUtc = null;
        _latestStats = default;
        try { _stream?.Close(); } catch { }
        try { _client?.Close(); } catch { }
        _stream = null;
        _client = null;
    }

    public void Dispose() => Stop();
}
