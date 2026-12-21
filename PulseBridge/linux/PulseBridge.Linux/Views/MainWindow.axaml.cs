using Avalonia.Controls;
using PulseBridge.Linux.Networking;
using PulseBridge.Linux.Services;
using PulseBridge.Linux.ViewModels;

namespace PulseBridge.Linux.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        var settings = SettingsStore.Load();
        var logger = new DiagnosticLogger { Enabled = settings.EnableDiagnosticLogging };
        var coordinator = new StreamingCoordinator(settings, logger);
        DataContext = new MainWindowViewModel(settings, logger, coordinator);
    }

    protected override void OnClosed(EventArgs e)
    {
        (DataContext as IDisposable)?.Dispose();
        base.OnClosed(e);
    }
}