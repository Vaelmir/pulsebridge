using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Avalonia.Threading;
using PulseBridge.Linux.Audio;
using PulseBridge.Linux.Networking;
using PulseBridge.Linux.Services;

namespace PulseBridge.Linux.ViewModels;

public sealed class RelayCommand : ICommand
{
    private readonly Action _execute;
    private readonly Func<bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

    public void Execute(object? parameter) => _execute();

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class MainWindowViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly AppSettings _settings;
    private readonly DiagnosticLogger _logger;
    private readonly StreamingCoordinator _coordinator;
    private readonly DispatcherTimer _telemetryTimer;

    private string _udpPortText;
    private bool _autoDiscover;
    private AudioEndpointInfo? _selectedEndpoint;
    private string _connectionStatus = "Stopped";
    private bool _isConnected;
    private string _connectedDeviceName = "—";
    private string _sessionDurationText = "—";
    private string _inputFormatText = "—";
    private string _inputSampleRateText = "—";
    private string _inputChannelCountText = "—";
    private string _rttText = "—";
    private string _jitterText = "—";
    private string _packetLossText = "—";
    private string _latePacketsText = "—";
    private string _underrunsText = "—";
    private string _senderBufferText = "—";
    private string _packetsPerSecondText = "0 pkt/s";
    private string _statusMessage = "Ready. Select a capture source and start streaming.";

    public ObservableCollection<AudioEndpointInfo> AudioEndpoints { get; } = [];
    public ObservableCollection<string> RecentLogs { get; } = [];

    public RelayCommand StartStreamingCommand { get; }
    public RelayCommand StopStreamingCommand { get; }
    public RelayCommand ToggleTestToneCommand { get; }
    public RelayCommand RefreshEndpointsCommand { get; }
    public RelayCommand ExportLogsCommand { get; }

    public string AppVersion =>
        "v" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.2.0") + " · Linux sender";

    public bool IsStreaming => _coordinator.IsStreaming;

    public bool IsTestToneEnabled => _coordinator.CaptureEngine.IsTestToneEnabled;

    public AudioEndpointInfo? SelectedEndpoint
    {
        get => _selectedEndpoint;
        set
        {
            if (_selectedEndpoint == value) return;
            _selectedEndpoint = value;
            OnPropertyChanged();
        }
    }

    public bool MinimizeToTray
    {
        get => _settings.MinimizeToTray;
        set
        {
            if (_settings.MinimizeToTray == value) return;
            _settings.MinimizeToTray = value;
            SettingsStore.Save(_settings);
            OnPropertyChanged();
        }
    }

    public bool AutoDiscover
    {
        get => _autoDiscover;
        set
        {
            if (_autoDiscover == value) return;
            _autoDiscover = value;
            _settings.AutoDiscover = value;
            SettingsStore.Save(_settings);
            OnPropertyChanged();
        }
    }

    public string UdpPortText => _udpPortText;
    public string LocalIpAddresses { get; }

    public string ConnectionStatus
    {
        get => _connectionStatus;
        private set { _connectionStatus = value; OnPropertyChanged(); }
    }

    public bool IsConnected
    {
        get => _isConnected;
        private set { _isConnected = value; OnPropertyChanged(); }
    }

    public string ConnectedDeviceName
    {
        get => _connectedDeviceName;
        private set { _connectedDeviceName = value; OnPropertyChanged(); }
    }

    public string SessionDurationText
    {
        get => _sessionDurationText;
        private set { _sessionDurationText = value; OnPropertyChanged(); }
    }

    public string InputFormatText
    {
        get => _inputFormatText;
        private set { _inputFormatText = value; OnPropertyChanged(); }
    }

    public string InputSampleRateText
    {
        get => _inputSampleRateText;
        private set { _inputSampleRateText = value; OnPropertyChanged(); }
    }

    public string InputChannelCountText
    {
        get => _inputChannelCountText;
        private set { _inputChannelCountText = value; OnPropertyChanged(); }
    }

    public string RttText
    {
        get => _rttText;
        private set { _rttText = value; OnPropertyChanged(); }
    }

    public string JitterText
    {
        get => _jitterText;
        private set { _jitterText = value; OnPropertyChanged(); }
    }

    public string PacketLossText
    {
        get => _packetLossText;
        private set { _packetLossText = value; OnPropertyChanged(); }
    }

    public string LatePacketsText
    {
        get => _latePacketsText;
        private set { _latePacketsText = value; OnPropertyChanged(); }
    }

    public string UnderrunsText
    {
        get => _underrunsText;
        private set { _underrunsText = value; OnPropertyChanged(); }
    }

    public string SenderBufferText
    {
        get => _senderBufferText;
        private set { _senderBufferText = value; OnPropertyChanged(); }
    }

    public string PacketsPerSecondText
    {
        get => _packetsPerSecondText;
        private set { _packetsPerSecondText = value; OnPropertyChanged(); }
    }

    public string StreamingFormatText => "PCM 16-bit · 48 kHz · stereo · 5 ms packets";

    public string StatusMessage
    {
        get => _statusMessage;
        private set { _statusMessage = value; OnPropertyChanged(); }
    }

    public MainWindowViewModel(AppSettings settings, DiagnosticLogger logger, StreamingCoordinator coordinator)
    {
        _settings = settings;
        _logger = logger;
        _coordinator = coordinator;

        StartStreamingCommand = new RelayCommand(StartStreaming, () => !_coordinator.IsStreaming);
        StopStreamingCommand = new RelayCommand(StopStreaming, () => _coordinator.IsStreaming);
        ToggleTestToneCommand = new RelayCommand(ToggleTestTone);
        RefreshEndpointsCommand = new RelayCommand(RefreshEndpoints);
        ExportLogsCommand = new RelayCommand(ExportLogs);

        _udpPortText = settings.UdpPort.ToString();
        _autoDiscover = settings.AutoDiscover;
        LocalIpAddresses = GetLocalIpAddresses();

        _logger.EntryAdded += line => Dispatcher.UIThread.Post(() =>
        {
            RecentLogs.Add(line);
            while (RecentLogs.Count > 400)
            {
                RecentLogs.RemoveAt(0);
            }
        });

        _coordinator.CaptureEngine.ActiveFormatChanged += info => Dispatcher.UIThread.Post(() =>
        {
            InputFormatText = info.FormatDescription;
            InputSampleRateText = info.SampleRate > 0 ? $"{info.SampleRate} Hz" : "—";
            InputChannelCountText = info.Channels > 0 ? info.Channels.ToString() : "—";
        });

        _coordinator.CaptureEngine.CaptureError += message => Dispatcher.UIThread.Post(() =>
        {
            StatusMessage = $"Capture error: {message}";
        });

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _telemetryTimer.Tick += (_, _) => UpdateTelemetry();
        _telemetryTimer.Start();

        RefreshEndpoints();
    }

    public void StartStreaming()
    {
        if (SelectedEndpoint != null)
        {
            _settings.SelectedDeviceId = SelectedEndpoint.Id;
        }
        else
        {
            _settings.SelectedDeviceId = PulseCaptureEngine.DefaultDeviceId;
        }
        SettingsStore.Save(_settings);

        _coordinator.CaptureEngine.SelectDevice(_settings.SelectedDeviceId);
        _coordinator.StartStreaming();

        StatusMessage = "Streaming started. Launch PulseBridge on your Android phone and connect to this sender.";
        OnPropertyChanged(nameof(IsStreaming));
        StartStreamingCommand.RaiseCanExecuteChanged();
        StopStreamingCommand.RaiseCanExecuteChanged();
    }

    public void StopStreaming()
    {
        _coordinator.StopStreaming();
        StatusMessage = "Streaming stopped.";
        OnPropertyChanged(nameof(IsStreaming));
        StartStreamingCommand.RaiseCanExecuteChanged();
        StopStreamingCommand.RaiseCanExecuteChanged();
    }

    public void ToggleTestTone()
    {
        bool next = !IsTestToneEnabled;
        _coordinator.CaptureEngine.SetTestToneEnabled(next);
        OnPropertyChanged(nameof(IsTestToneEnabled));
        StatusMessage = next
            ? "1 kHz test tone enabled — verify audio on the Android receiver."
            : "Test tone disabled; resuming system audio capture.";
    }

    public void RefreshEndpoints()
    {
        _ = Task.Run(() =>
        {
            try
            {
                var endpoints = _coordinator.CaptureEngine.GetEndpoints();
                Dispatcher.UIThread.Post(() =>
                {
                    AudioEndpoints.Clear();
                    foreach (var endpoint in endpoints)
                    {
                        AudioEndpoints.Add(endpoint);
                    }
                    SelectedEndpoint = endpoints.FirstOrDefault(e => e.Id == _settings.SelectedDeviceId)
                        ?? endpoints.FirstOrDefault(e => e.Id == PulseCaptureEngine.DefaultDeviceId);
                });
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    StatusMessage = $"Audio device enumeration failed: {ex.Message}";
                    _logger.Log("Audio", $"Endpoint enumeration failed: {ex.Message}");
                });
            }
        });
    }

    public void ExportLogs()
    {
        try
        {
            string path = _logger.SaveToFile();
            StatusMessage = $"Diagnostic log saved to {path}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to save diagnostic log: {ex.Message}";
        }
    }

    private void UpdateTelemetry()
    {
        var telemetry = _coordinator.GetTelemetry();
        ConnectionStatus = telemetry.ConnectionStateText;
        IsConnected = telemetry.IsConnected;
        ConnectedDeviceName = telemetry.ConnectedDeviceName ?? "—";

        if (telemetry.SessionStartedUtc is { } started)
        {
            var duration = DateTimeOffset.UtcNow - started;
            SessionDurationText = duration.TotalHours >= 1
                ? $"{(int)duration.TotalHours}h {duration.Minutes}m"
                : $"{duration.Minutes}m {duration.Seconds}s";
        }
        else
        {
            SessionDurationText = "—";
        }

        var stats = telemetry.ReceiverStats;
        RttText = stats.RttMicros > 0 ? $"{stats.RttMicros / 1000.0:F1} ms" : "—";
        JitterText = stats.JitterMicros > 0 ? $"{stats.JitterMicros / 1000.0:F1} ms" : "—";
        PacketLossText = stats.PacketLossPermille > 0 ? $"{stats.PacketLossPermille / 10.0:F1}%" : "0%";
        LatePacketsText = stats.LatePackets > 0 ? stats.LatePackets.ToString() : "0";
        UnderrunsText = stats.UnderrunCount > 0 ? stats.UnderrunCount.ToString() : "0";

        SenderBufferText = $"{_coordinator.QueuedFrames} frames queued · {telemetry.StaleFramesDropped} stale dropped";
        PacketsPerSecondText = $"{telemetry.PacketsSentPerSecond} pkt/s";
    }

    private static string GetLocalIpAddresses()
    {
        try
        {
            var ips = Dns.GetHostAddresses(Dns.GetHostName())
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                .Select(a => a.ToString())
                .Distinct()
                .ToList();
            return ips.Count > 0 ? string.Join(", ", ips) : "unavailable";
        }
        catch
        {
            return "unavailable";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public void Dispose()
    {
        _telemetryTimer.Stop();
        _coordinator.Dispose();
    }
}