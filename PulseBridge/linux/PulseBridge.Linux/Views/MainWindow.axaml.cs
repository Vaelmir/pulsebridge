using Avalonia.Controls;
using PulseBridge.Linux.Networking;
using PulseBridge.Linux.Services;
using PulseBridge.Linux.ViewModels;

namespace PulseBridge.Linux.Views;

public partial class MainWindow : Window
{
    private bool _allowRealClose;

    public MainWindow()
    {
        InitializeComponent();

        var settings = SettingsStore.Load();
        var logger = new DiagnosticLogger { Enabled = settings.EnableDiagnosticLogging };
        var coordinator = new StreamingCoordinator(settings, logger);
        DataContext = new MainWindowViewModel(settings, logger, coordinator);
    }

    public void ForceClose()
    {
        _allowRealClose = true;
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_allowRealClose && (DataContext as MainWindowViewModel)?.MinimizeToTray == true)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        (DataContext as IDisposable)?.Dispose();
        base.OnClosed(e);
    }
}
