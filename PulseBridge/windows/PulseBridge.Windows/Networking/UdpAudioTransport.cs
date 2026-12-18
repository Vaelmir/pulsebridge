using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using PulseBridge.Core.Protocol;
using PulseBridge.Windows.Services;

namespace PulseBridge.Windows.Networking;

public sealed class UdpAudioTransport : IAudioTransport
{
    private const int SioUdpConnReset = -1744830452;

    private readonly DiagnosticLogger _logger;
    private readonly int _port;
    private readonly Func<bool> _autoDiscoverProvider;
    private readonly Func<uint> _queueDepthFramesProvider;

    private Socket? _socket;
    private Thread? _receiveThread;
    private CancellationTokenSource? _cts;
    private readonly object _sessionLock = new();

    private Guid _activeSessionId = Guid.Empty;
    private IPEndPoint? _clientAudioEndpoint;
    private IPEndPoint? _clientControlEndpoint;
    private string? _connectedDeviceName;
    private DateTimeOffset? _sessionStartedUtc;
    private DateTimeOffset? _lastPacketReceivedUtc;
    private ReceiverStreamStats _latestStats;
    private uint _senderLossPermille;

    public string TransportName => "Wi-Fi UDP";
    public bool IsListening { get; private set; }
    public bool IsClientConnected => _activeSessionId != Guid.Empty && _clientAudioEndpoint != null;
    public Guid ActiveSessionId => _activeSessionId;
    public string? ConnectedDeviceName => _connectedDeviceName;
    public string? RemoteEndpoint => _clientAudioEndpoint?.ToString();
    public DateTimeOffset? SessionStartedUtc => _sessionStartedUtc;
    public DateTimeOffset? LastPacketReceivedUtc => _lastPacketReceivedUtc;
    public ReceiverStreamStats LatestReceiverStats => _latestStats;

    public UdpAudioTransport(
        int port,
        DiagnosticLogger logger,
        Func<bool> autoDiscoverProvider,
        Func<uint> queueDepthFramesProvider)
    {
        _port = port;
        _logger = logger;
        _autoDiscoverProvider = autoDiscoverProvider;
        _queueDepthFramesProvider = queueDepthFramesProvider;
    }

    public void UpdateSenderLossPermille(uint permille) => _senderLossPermille = permille;

    public void Start()
    {
        if (IsListening) return;

        _cts = new CancellationTokenSource();
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _socket.SendBufferSize = 1024 * 1024;
        _socket.ReceiveBufferSize = 256 * 1024;
        try
        {
            _socket.IOControl(SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null);
        }
        catch
        {
            // Non-Windows or unsupported socket option
        }

        _socket.Bind(new IPEndPoint(IPAddress.Any, _port));
        IsListening = true;
        _logger.Log("UDP", $"Listening on UDP port {_port}");

        _receiveThread = new Thread(() => ReceiveLoop(_cts.Token))
        {
            Name = "PulseBridge-UDP-Control",
            IsBackground = true
        };
        _receiveThread.Start();
    }

    public void Stop()
    {
        if (!IsListening) return;
        IsListening = false;

        SendDisconnectIfConnected(DisconnectReasonCode.UserRequested);
        ClearSession();

        _cts?.Cancel();
        try { _socket?.Close(); } catch { }
        _socket?.Dispose();
        _socket = null;
        _receiveThread?.Join(1000);
        _receiveThread = null;
        _cts?.Dispose();
        _cts = null;
        _logger.Log("UDP", "UDP transport stopped");
    }

    public bool SendAudioPacket(ReadOnlySpan<byte> packetBytes)
    {
        Socket? sock = _socket;
        IPEndPoint? target;
        lock (_sessionLock)
        {
            if (_activeSessionId == Guid.Empty || _clientAudioEndpoint == null || sock == null)
            {
                return false;
            }
            target = _clientAudioEndpoint;
        }

        try
        {
            sock.SendTo(packetBytes, SocketFlags.None, target);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    public void CheckSessionTimeout(TimeSpan timeout)
    {
        lock (_sessionLock)
        {
            if (_activeSessionId == Guid.Empty || _lastPacketReceivedUtc == null) return;
            if (DateTimeOffset.UtcNow - _lastPacketReceivedUtc.Value > timeout)
            {
                string dev = _connectedDeviceName ?? "Unknown";
                _logger.Log("UDP", $"Session timed out for {dev} after {timeout.TotalSeconds:F0}s of silence on control channel");
                ClearSessionUnsafe();
            }
        }
    }

    private void ReceiveLoop(CancellationToken token)
    {
        byte[] rxBuffer = new byte[2048];
        byte[] txBuffer = new byte[512];
        EndPoint remoteAny = new IPEndPoint(IPAddress.Any, 0);

        while (!token.IsCancellationRequested && _socket != null)
        {
            try
            {
                int bytesRead = _socket.ReceiveFrom(rxBuffer, SocketFlags.None, ref remoteAny);
                if (bytesRead < ProtocolConstants.HeaderSize) continue;
                if (remoteAny is not IPEndPoint senderEp) continue;

                long receiveNs = GetMonotonicNs();
                var packetSpan = rxBuffer.AsSpan(0, bytesRead);
                if (!PacketCodec.TryReadHeader(packetSpan, out var header)) continue;
                var payload = packetSpan.Slice(ProtocolConstants.HeaderSize);

                HandlePacket(header, payload, senderEp, receiveNs, txBuffer);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.Interrupted || ex.SocketErrorCode == SocketError.OperationAborted)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                {
                    _logger.Log("UDP", $"Receive error: {ex.Message}");
                }
            }
        }
    }

    private void HandlePacket(in PacketHeader header, ReadOnlySpan<byte> payload, IPEndPoint senderEp, long receiveNs, byte[] txBuffer)
    {
        switch (header.PacketType)
        {
            case PacketType.DiscoverRequest:
            {
                if (!_autoDiscoverProvider()) return;
                if (!PacketCodec.TryReadDiscoverRequest(payload, out ushort replyPort, out string devName)) return;
                int targetPort = replyPort > 0 ? replyPort : senderEp.Port;
                var replyEp = new IPEndPoint(senderEp.Address, targetPort);

                bool busy;
                lock (_sessionLock) { busy = _activeSessionId != Guid.Empty; }

                int len = PacketCodec.WriteDiscoverResponse(
                    txBuffer,
                    (ushort)_port,
                    busy,
                    ProtocolConstants.PrimarySampleRate,
                    ProtocolConstants.PrimaryChannels,
                    Environment.MachineName);
                _socket?.SendTo(txBuffer.AsSpan(0, len), SocketFlags.None, replyEp);
                _logger.Log("Discovery", $"Responded to {devName} ({senderEp.Address}:{targetPort}) busy={busy}");
                break;
            }

            case PacketType.ConnectRequest:
            {
                if (!PacketCodec.TryReadConnectRequest(payload, out ushort listenPort, out uint prefRate, out byte prefCh, out string devName)) return;
                int audioPort = listenPort > 0 ? listenPort : senderEp.Port;

                lock (_sessionLock)
                {
                    bool sameDeviceReconnect = _activeSessionId != Guid.Empty &&
                        _clientAudioEndpoint != null &&
                        Equals(_clientAudioEndpoint.Address, senderEp.Address);

                    if (_activeSessionId != Guid.Empty && !sameDeviceReconnect)
                    {
                        int rejLen = PacketCodec.WriteConnectRejected(txBuffer, RejectReasonCode.Busy, $"Already streaming to {_connectedDeviceName}");
                        _socket?.SendTo(txBuffer.AsSpan(0, rejLen), SocketFlags.None, senderEp);
                        _logger.Log("Session", $"Rejected {devName} ({senderEp.Address}) because {_connectedDeviceName} is active");
                        return;
                    }

                    _activeSessionId = Guid.NewGuid();
                    _clientAudioEndpoint = new IPEndPoint(senderEp.Address, audioPort);
                    _clientControlEndpoint = senderEp;
                    _connectedDeviceName = string.IsNullOrWhiteSpace(devName) ? senderEp.Address.ToString() : devName;
                    _sessionStartedUtc = DateTimeOffset.UtcNow;
                    _lastPacketReceivedUtc = DateTimeOffset.UtcNow;
                    _latestStats = default;

                    int accLen = PacketCodec.WriteConnectAccepted(
                        txBuffer,
                        _activeSessionId,
                        ProtocolConstants.PrimarySampleRate,
                        ProtocolConstants.PrimaryChannels,
                        AudioEncodingFormat.PcmS16Le,
                        ProtocolConstants.PrimaryFramesPerPacket,
                        Environment.MachineName);
                    _socket?.SendTo(txBuffer.AsSpan(0, accLen), SocketFlags.None, senderEp);
                    _logger.Log("Session", $"Accepted '{_connectedDeviceName}' at {senderEp.Address}:{audioPort} (pref={prefRate}Hz/{prefCh}ch, session={_activeSessionId:N})");
                }
                break;
            }

            case PacketType.Heartbeat:
            {
                lock (_sessionLock)
                {
                    if (_activeSessionId == Guid.Empty || header.SessionId != _activeSessionId) return;
                    _lastPacketReceivedUtc = DateTimeOffset.UtcNow;
                }
                if (!PacketCodec.TryReadHeartbeat(payload, out long clientSendNs, out _, out _, out _)) return;

                long sendNs = GetMonotonicNs();
                int len = PacketCodec.WriteHeartbeatResponse(
                    txBuffer,
                    header.SessionId,
                    header.SequenceNumber,
                    clientSendNs,
                    receiveNs,
                    sendNs,
                    _senderLossPermille,
                    _queueDepthFramesProvider());
                _socket?.SendTo(txBuffer.AsSpan(0, len), SocketFlags.None, senderEp);
                break;
            }

            case PacketType.StreamStats:
            {
                if (!PacketCodec.TryReadStreamStats(payload, out var stats)) return;
                lock (_sessionLock)
                {
                    if (_activeSessionId == Guid.Empty || header.SessionId != _activeSessionId) return;
                    _lastPacketReceivedUtc = DateTimeOffset.UtcNow;
                    _latestStats = stats;
                }
                break;
            }

            case PacketType.Disconnect:
            {
                lock (_sessionLock)
                {
                    if (_activeSessionId == Guid.Empty || header.SessionId != _activeSessionId) return;
                    _logger.Log("Session", $"Device '{_connectedDeviceName}' disconnected cleanly");
                    ClearSessionUnsafe();
                }
                break;
            }
        }
    }

    private void SendDisconnectIfConnected(DisconnectReasonCode reason)
    {
        Guid sid;
        IPEndPoint? ep;
        lock (_sessionLock)
        {
            sid = _activeSessionId;
            ep = _clientControlEndpoint ?? _clientAudioEndpoint;
        }
        if (sid == Guid.Empty || ep == null || _socket == null) return;

        Span<byte> buf = stackalloc byte[ProtocolConstants.HeaderSize + 1];
        int len = PacketCodec.WriteDisconnect(buf, sid, reason);
        try { _socket.SendTo(buf.Slice(0, len), SocketFlags.None, ep); } catch { }
    }

    private void ClearSession()
    {
        lock (_sessionLock)
        {
            ClearSessionUnsafe();
        }
    }

    private void ClearSessionUnsafe()
    {
        _activeSessionId = Guid.Empty;
        _clientAudioEndpoint = null;
        _clientControlEndpoint = null;
        _connectedDeviceName = null;
        _sessionStartedUtc = null;
        _lastPacketReceivedUtc = null;
        _latestStats = default;
    }

    private static long GetMonotonicNs() =>
        (long)((double)Stopwatch.GetTimestamp() * 1_000_000_000.0 / Stopwatch.Frequency);

    public void Dispose() => Stop();
}
