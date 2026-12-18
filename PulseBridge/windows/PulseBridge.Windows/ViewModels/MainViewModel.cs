using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using PulseBridge.Windows.Services;
using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using PulseBridge.Core.Protocol;
using PulseBridge.Windows.Audio;
using PulseBridge.Windows.Networking;

namespace PulseBridge.Windows.ViewModels;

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

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly AppSettings _settings;
    private readonly DiagnosticLogger _logger;
    private readonly StreamingCoordinator _coordinator;
    private readonly TrayService _trayService;
    private readonly DispatcherTimer _telemetryTimer;

    private AudioEndpointInfo? _selectedEndpoint;
    private string _connectionStatus = "Listening";
    private bool _isConnected;
    private string _connectedDeviceName = "None";
    private string _localIpAddresses = "Detecting...";
    private string _udpPortText = "39200";
    private string _lastPacketReceivedText = "—";
    private string _sessionDurationText = "00:00:00";
    private string _inputFormatText = "—";
    private string _inputSampleRateText = "—";
    private string _inputChannelCountText = "—";
    private string _rttText = "—";
    private string _jitterText = "—";
    private string _packetLossText = "—";
    private string _senderBufferText = "0 frames (0.0 ms)";
    private string _packetsPerSecondText = "0 pkt/s";
    private string _streamingFormatText = "48,000 Hz · 2 ch · PCM16 LE (5 ms)";
    private string _usbStatusText = "No USB ADB tunnel active";
    private string _statusMessage = "Ready";
    private string _updateStatus = "Up to date";

    public ObservableCollection<AudioEndpointInfo> AudioEndpoints { get; } = [];
    public ObservableCollection<string> RecentLogs { get; } = [];

    public RelayCommand StartStreamingCommand { get; }
    public RelayCommand StopStreamingCommand { get; }
    public RelayCommand ToggleTestToneCommand { get; }
    public RelayCommand RefreshEndpointsCommand { get; }
    public RelayCommand SetupUsbCommand { get; }
    public RelayCommand ExportLogsCommand { get; }
    public RelayCommand CheckForUpdatesCommand { get; }

    public MainViewModel(AppSettings settings, DiagnosticLogger logger, StreamingCoordinator coordinator, TrayService trayService)
    {
        _settings = settings;
        _logger = logger;
        _coordinator = coordinator;
        _trayService = trayService;

        _logger.Enabled = _settings.EnableDiagnosticLogging;
        _udpPortText = _settings.UdpPort.ToString();

        StartStreamingCommand = new RelayCommand(StartStreaming, () => !_coordinator.IsStreaming);
        StopStreamingCommand = new RelayCommand(StopStreaming, () => _coordinator.IsStreaming);
        ToggleTestToneCommand = new RelayCommand(ToggleTestTone);
        RefreshEndpointsCommand = new RelayCommand(RefreshEndpoints);
        SetupUsbCommand = new RelayCommand(SetupUsbAdb);
        ExportLogsCommand = new RelayCommand(ExportDiagnosticLog);
        CheckForUpdatesCommand = new RelayCommand(async () => await CheckForUpdatesAsync(false));

        _logger.EntryAdded += entry =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                RecentLogs.Add(entry);
                while (RecentLogs.Count > 120) RecentLogs.RemoveAt(0);
            });
        };

        _coordinator.CaptureEngine.EndpointsChanged += () =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(RefreshEndpoints);
        };

        _coordinator.CaptureEngine.ActiveFormatChanged += info =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => ApplyFormatInfo(info));
        };

        _coordinator.CaptureEngine.CaptureError += err =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                StatusMessage = $"Capture notice: {err}";
            });
        };

        RefreshLocalIpAddresses();
        RefreshEndpoints();
        _coordinator.StartListening();

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _telemetryTimer.Tick += (_, _) => UpdateTelemetry();
        _telemetryTimer.Start();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string AppVersion => "v" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0");
    public bool IsStreaming => _coordinator.IsStreaming;
    public bool IsTestToneEnabled => _coordinator.CaptureEngine.IsTestToneEnabled;

    public AudioEndpointInfo? SelectedEndpoint
    {
        get => _selectedEndpoint;
        set
        {
            if (Equals(_selectedEndpoint, value)) return;
            _selectedEndpoint = value;
            OnPropertyChanged();
            if (value != null)
            {
                _settings.SelectedDeviceId = value.Id;
                SettingsStore.Save(_settings);
                _coordinator.CaptureEngine.SelectDevice(value.Id);
                ApplyFormatInfo(value);
            }
        }
    }

    public bool StartWithWindows
    {
        get => _settings.StartWithWindows;
        set
        {
            if (_settings.StartWithWindows == value) return;
            _settings.StartWithWindows = value;
            StartupManager.SetEnabled(value);
            SettingsStore.Save(_settings);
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

    public bool AutoReconnect
    {
        get => _settings.AutoReconnect;
        set
        {
            if (_settings.AutoReconnect == value) return;
            _settings.AutoReconnect = value;
            SettingsStore.Save(_settings);
            OnPropertyChanged();
        }
    }

    public bool AutoDiscover
    {
        get => _settings.AutoDiscover;
        set
        {
            if (_settings.AutoDiscover == value) return;
            _settings.AutoDiscover = value;
            SettingsStore.Save(_settings);
            OnPropertyChanged();
        }
    }

    public bool EnableDiagnosticLogging
    {
        get => _settings.EnableDiagnosticLogging;
        set
        {
            if (_settings.EnableDiagnosticLogging == value) return;
            _settings.EnableDiagnosticLogging = value;
            _logger.Enabled = value;
            SettingsStore.Save(_settings);
            OnPropertyChanged();
        }
    }

    public string ConnectionStatus { get => _connectionStatus; private set { _connectionStatus = value; OnPropertyChanged(); } }
    public bool IsConnected { get => _isConnected; private set { _isConnected = value; OnPropertyChanged(); } }
    public string ConnectedDeviceName { get => _connectedDeviceName; private set { _connectedDeviceName = value; OnPropertyChanged(); } }
    public string LocalIpAddresses { get => _localIpAddresses; private set { _localIpAddresses = value; OnPropertyChanged(); } }
    public string UdpPortText { get => _udpPortText; private set { _udpPortText = value; OnPropertyChanged(); } }
    public string LastPacketReceivedText { get => _lastPacketReceivedText; private set { _lastPacketReceivedText = value; OnPropertyChanged(); } }
    public string SessionDurationText { get => _sessionDurationText; private set { _sessionDurationText = value; OnPropertyChanged(); } }
    public string InputFormatText { get => _inputFormatText; private set { _inputFormatText = value; OnPropertyChanged(); } }
    public string InputSampleRateText { get => _inputSampleRateText; private set { _inputSampleRateText = value; OnPropertyChanged(); } }
    public string InputChannelCountText { get => _inputChannelCountText; private set { _inputChannelCountText = value; OnPropertyChanged(); } }
    public string RttText { get => _rttText; private set { _rttText = value; OnPropertyChanged(); } }
    public string JitterText { get => _jitterText; private set { _jitterText = value; OnPropertyChanged(); } }
    public string PacketLossText { get => _packetLossText; private set { _packetLossText = value; OnPropertyChanged(); } }
    public string SenderBufferText { get => _senderBufferText; private set { _senderBufferText = value; OnPropertyChanged(); } }
    public string PacketsPerSecondText { get => _packetsPerSecondText; private set { _packetsPerSecondText = value; OnPropertyChanged(); } }
    public string StreamingFormatText { get => _streamingFormatText; private set { _streamingFormatText = value; OnPropertyChanged(); } }
    public string UsbStatusText { get => _usbStatusText; private set { _usbStatusText = value; OnPropertyChanged(); } }
    public string StatusMessage { get => _statusMessage; private set { _statusMessage = value; OnPropertyChanged(); } }
    public string UpdateStatus { get => _updateStatus; private set { _updateStatus = value; OnPropertyChanged(); } }

    public void StartStreaming()
    {
        _coordinator.StartStreaming();
        OnPropertyChanged(nameof(IsStreaming));
        StartStreamingCommand.RaiseCanExecuteChanged();
        StopStreamingCommand.RaiseCanExecuteChanged();
        StatusMessage = "WASAPI loopback active — ready to stream.";
        UpdateTelemetry();
    }

    public void StopStreaming()
    {
        _coordinator.StopStreaming();
        OnPropertyChanged(nameof(IsStreaming));
        StartStreamingCommand.RaiseCanExecuteChanged();
        StopStreamingCommand.RaiseCanExecuteChanged();
        StatusMessage = "Streaming stopped.";
        UpdateTelemetry();
    }

    public void ToggleTestTone()
    {
        _coordinator.CaptureEngine.IsTestToneEnabled = !_coordinator.CaptureEngine.IsTestToneEnabled;
        OnPropertyChanged(nameof(IsTestToneEnabled));
        if (_coordinator.CaptureEngine.IsTestToneEnabled && !_coordinator.IsStreaming)
        {
            StartStreaming();
        }
        StatusMessage = _coordinator.CaptureEngine.IsTestToneEnabled
            ? "1 kHz diagnostic test tone active."
            : "Switched back to WASAPI desktop loopback.";
    }

    public void RefreshEndpoints()
    {
        var list = _coordinator.CaptureEngine.GetEndpoints();
        AudioEndpoints.Clear();
        foreach (var ep in list)
        {
            AudioEndpoints.Add(ep);
        }

        var match = AudioEndpoints.FirstOrDefault(e => e.Id == _settings.SelectedDeviceId)
            ?? AudioEndpoints.FirstOrDefault();
        if (match != null)
        {
            _selectedEndpoint = match;
            OnPropertyChanged(nameof(SelectedEndpoint));
            _coordinator.CaptureEngine.SelectDevice(match.Id);
            ApplyFormatInfo(match);
        }
        RefreshLocalIpAddresses();
    }

    private void SetupUsbAdb()
    {
        if (_coordinator.UsbTransport.TrySetupAdbReverse(out string msg))
        {
            UsbStatusText = msg;
            StatusMessage = msg;
        }
        else
        {
            UsbStatusText = msg;
            StatusMessage = msg;
        }
    }

    private void ExportDiagnosticLog()
    {
        try
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export PulseBridge Diagnostic Log",
                Filter = "Log files (*.log)|*.log|Text files (*.txt)|*.txt",
                FileName = $"pulsebridge-windows-{DateTime.Now:yyyyMMdd-HHmmss}.log"
            };
            string savedPath = dlg.ShowDialog() == true
                ? _logger.SaveToFile(dlg.FileName)
                : _logger.SaveToFile();
            StatusMessage = $"Diagnostic log exported to {savedPath}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to export log: {ex.Message}";
        }
    }

    public async Task CheckForUpdatesAsync(bool automatic)
    {
        try
        {
            UpdateStatus = "Checking for updates...";
            var update = await new UpdateService().CheckLatestAsync();
            if (update is null)
            {
                UpdateStatus = $"Up to date ({AppVersion})";
                if (!automatic)
                    System.Windows.MessageBox.Show($"PulseBridge {AppVersion} is up to date.", "PulseBridge", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var answer = System.Windows.MessageBox.Show(
                $"A newer PulseBridge ({update.Version}) is available (current: {AppVersion}).\n\nDownload and install it now? The app will restart.",
                "PulseBridge Update Available",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                UpdateStatus = $"Update {update.Version} available";
                return;
            }

            UpdateStatus = "Downloading and verifying update...";
            var dir = Path.Combine(Path.GetTempPath(), "PulseBridgeUpdate");
            var newExe = await UpdateService.DownloadVerifiedAsync(update, dir);

            _coordinator.StopStreaming();
            UpdateService.ApplyAndRestart(newExe);
            System.Windows.Application.Current?.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateStatus = $"Update check failed: {ex.Message}";
            if (!automatic)
                System.Windows.MessageBox.Show($"Could not check for updates:\n{ex.Message}", "PulseBridge Update", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ApplyFormatInfo(AudioEndpointInfo info)
    {
        InputFormatText = info.EncodingDescription;
        InputSampleRateText = $"{info.SampleRate:N0} Hz";
        InputChannelCountText = info.Channels == 2 ? "2 (Stereo)" : $"{info.Channels} ch";
    }

    private void RefreshLocalIpAddresses()
    {
        try
        {
            var ips = NetworkInterface.GetAllNetworkInterfaces()
                .Where(ni => ni.OperationalStatus == OperationalStatus.Up &&
                             ni.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
                .Where(ua => ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                .Select(ua => ua.Address.ToString())
                .Distinct()
                .ToList();
            LocalIpAddresses = ips.Count > 0 ? string.Join(", ", ips) : "127.0.0.1";
        }
        catch
        {
            LocalIpAddresses = "Unavailable";
        }
    }

    private void UpdateTelemetry()
    {
        var t = _coordinator.GetTelemetry();
        ConnectionStatus = t.ConnectionStateText;
        IsConnected = t.IsConnected;
        ConnectedDeviceName = string.IsNullOrWhiteSpace(t.ConnectedDeviceName) ? "None" : t.ConnectedDeviceName;

        if (t.LastPacketReceivedUtc.HasValue)
        {
            double ageMs = (DateTimeOffset.UtcNow - t.LastPacketReceivedUtc.Value).TotalMilliseconds;
            LastPacketReceivedText = ageMs < 1000
                ? $"{t.LastPacketReceivedUtc.Value.LocalDateTime:HH:mm:ss} ({ageMs:F0} ms ago)"
                : $"{t.LastPacketReceivedUtc.Value.LocalDateTime:HH:mm:ss} ({ageMs / 1000.0:F1} s ago)";
        }
        else
        {
            LastPacketReceivedText = "—";
        }

        SessionDurationText = t.SessionStartedUtc.HasValue
            ? (DateTimeOffset.UtcNow - t.SessionStartedUtc.Value).ToString(@"hh\:mm\:ss")
            : "00:00:00";

        var stats = t.ReceiverStats;
        RttText = t.IsConnected && stats.RttMicros > 0 ? $"{stats.RttMicros / 1000.0:F1} ms" : "—";
        JitterText = t.IsConnected ? $"{stats.JitterMicros / 1000.0:F1} ms" : "—";
        PacketLossText = t.IsConnected ? $"{stats.PacketLossPermille / 10.0:F1}% ({stats.LatePackets} late)" : "—";

        int queuedFrames = _coordinator.QueuedFrames;
        double queuedMs = queuedFrames * 1000.0 / ProtocolConstants.PrimarySampleRate;
        double droppedMs = t.StaleFramesDropped * 1000.0 / ProtocolConstants.PrimarySampleRate;
        SenderBufferText = $"{queuedFrames} frames ({queuedMs:F1} ms) · {t.StaleFramesDropped} stale dropped ({droppedMs:F1} ms)";
        PacketsPerSecondText = $"{t.PacketsSentPerSecond:N0} pkt/s";

        string resampledTag = _coordinator.CaptureEngine.LastChunkWasResampled ? " · Resampled" : " · Direct";
        StreamingFormatText = $"48,000 Hz · 2 ch · PCM16 LE (5 ms){resampledTag}";

        _trayService.UpdateStreamingState(_coordinator.IsStreaming, ConnectionStatus);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        _telemetryTimer.Stop();
    }
}
