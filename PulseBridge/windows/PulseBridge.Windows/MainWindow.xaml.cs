using System.ComponentModel;
using System.Windows;
using PulseBridge.Windows.ViewModels;

namespace PulseBridge.Windows;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _allowRealClose;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
    }

    public void ForceClose()
    {
        _allowRealClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowRealClose && _viewModel.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void FirewallHelp_Click(object sender, RoutedEventArgs e)
    {
        const string cmd = "netsh advfirewall firewall add rule name=\"PulseBridge UDP 39200\" dir=in action=allow protocol=UDP localport=39200 profile=private";
        try
        {
            System.Windows.Clipboard.SetText(cmd);
        }
        catch { }

        System.Windows.MessageBox.Show(
            this,
            "Allow PulseBridge through Windows Defender Firewall on Private networks so your Android phone can discover and connect over UDP port 39200.\n\n" +
            "An elevated PowerShell / Command Prompt command has been copied to your clipboard:\n\n" +
            cmd,
            "Windows Firewall Configuration",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }
}
