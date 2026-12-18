using PulseBridge.Core.Protocol;

namespace PulseBridge.Windows.Networking;

public readonly record struct TransportTelemetry(
    bool IsConnected,
    string ConnectionStateText,
    string? ConnectedDeviceName,
    string? RemoteEndpoint,
    DateTimeOffset? SessionStartedUtc,
    DateTimeOffset? LastPacketReceivedUtc,
    ReceiverStreamStats ReceiverStats,
    long PacketsSentPerSecond,
    long TotalPacketsSent,
    long StaleFramesDropped);

public interface IAudioTransport : IDisposable
{
    string TransportName { get; }
    bool IsListening { get; }
    bool IsClientConnected { get; }
    Guid ActiveSessionId { get; }
    string? ConnectedDeviceName { get; }
    string? RemoteEndpoint { get; }
    DateTimeOffset? SessionStartedUtc { get; }
    DateTimeOffset? LastPacketReceivedUtc { get; }
    ReceiverStreamStats LatestReceiverStats { get; }

    void Start();
    void Stop();
    bool SendAudioPacket(ReadOnlySpan<byte> packetBytes);
    void CheckSessionTimeout(TimeSpan timeout);
}
