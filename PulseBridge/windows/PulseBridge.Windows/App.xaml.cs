using System.Windows;
using PulseBridge.Windows.Networking;
using PulseBridge.Windows.Services;
using PulseBridge.Windows.ViewModels;

namespace PulseBridge.Windows;

public partial class App : System.Windows.Application
{
    private DiagnosticLogger? _logger;
    private StreamingCoordinator? _coordinator;
    private TrayService? _trayService;
    private MainViewModel? _viewModel;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var settings = SettingsStore.Load();
        _logger = new DiagnosticLogger();
        _coordinator = new StreamingCoordinator(settings, _logger);
        _trayService = new TrayService();
        _viewModel = new MainViewModel(settings, _logger, _coordinator, _trayService);
        _mainWindow = new MainWindow(_viewModel);

        _trayService.OpenRequested += () => Dispatcher.Invoke(() =>
        {
            _mainWindow.Show();
            if (_mainWindow.WindowState == WindowState.Minimized)
            {
                _mainWindow.WindowState = WindowState.Normal;
            }
            _mainWindow.Activate();
        });

        _trayService.StartRequested += () => Dispatcher.Invoke(() => _viewModel.StartStreaming());
        _trayService.StopRequested += () => Dispatcher.Invoke(() => _viewModel.StopStreaming());
        _trayService.ExitRequested += () => Dispatcher.Invoke(ShutdownApplication);

        if (!e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase))
        {
            _mainWindow.Show();
        }

        _ = _viewModel.CheckForUpdatesAsync(true);
    }

    private void ShutdownApplication()
    {
        _viewModel?.Dispose();
        _coordinator?.Dispose();
        _trayService?.Dispose();
        _mainWindow?.ForceClose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _viewModel?.Dispose();
        _coordinator?.Dispose();
        _trayService?.Dispose();
        base.OnExit(e);
    }
}
