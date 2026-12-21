using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using PulseBridge.Linux.ViewModels;
using PulseBridge.Linux.Views;

namespace PulseBridge.Linux;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var mainWindow = new MainWindow();
            desktop.MainWindow = mainWindow;
            SetupTrayIcon(mainWindow);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void SetupTrayIcon(MainWindow mainWindow)
    {
        var trayIcons = new TrayIcons();
        var tray = new TrayIcon { ToolTipText = "PulseBridge Audio Sender" };

        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "pulsebridge.png");
            if (File.Exists(iconPath))
            {
                using var stream = File.OpenRead(iconPath);
                var bitmap = new Bitmap(stream);
                tray.Icon = new WindowIcon(bitmap);
            }
        }
        catch
        {
            // Tray icon without artwork is still functional.
        }

        var menu = new NativeMenu();
        var open = new NativeMenuItem { Header = "Open PulseBridge" };
        open.Click += (_, _) => mainWindow.Show();
        var start = new NativeMenuItem { Header = "Start Streaming" };
        start.Click += (_, _) => ((MainWindowViewModel?)mainWindow.DataContext)?.StartStreamingCommand.Execute(null);
        var stop = new NativeMenuItem { Header = "Stop Streaming" };
        stop.Click += (_, _) => ((MainWindowViewModel?)mainWindow.DataContext)?.StopStreamingCommand.Execute(null);
        var exit = new NativeMenuItem { Header = "Exit" };
        exit.Click += (_, _) => mainWindow.ForceClose();

        menu.Add(open);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(start);
        menu.Add(stop);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(exit);

        tray.Menu = menu;
        trayIcons.Add(tray);
        TrayIcon.SetIcons(this, trayIcons);
    }
}
