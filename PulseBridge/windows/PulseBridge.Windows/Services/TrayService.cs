using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace PulseBridge.Windows.Services;

public sealed class TrayService : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ToolStripMenuItem _startItem;
    private readonly WinForms.ToolStripMenuItem _stopItem;

    public event Action? OpenRequested;
    public event Action? StartRequested;
    public event Action? StopRequested;
    public event Action? ExitRequested;

    public TrayService()
    {
        var menu = new WinForms.ContextMenuStrip();
        var openItem = new WinForms.ToolStripMenuItem("Open PulseBridge");
        openItem.Click += (_, _) => OpenRequested?.Invoke();

        _startItem = new WinForms.ToolStripMenuItem("Start Streaming");
        _startItem.Click += (_, _) => StartRequested?.Invoke();

        _stopItem = new WinForms.ToolStripMenuItem("Stop Streaming");
        _stopItem.Click += (_, _) => StopRequested?.Invoke();

        var exitItem = new WinForms.ToolStripMenuItem("Exit");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(openItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_startItem);
        menu.Items.Add(_stopItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Text = "PulseBridge Audio Sender",
            Icon = CreateWaveformIcon(),
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke();
    }

    public void UpdateStreamingState(bool isStreaming, string statusText)
    {
        _startItem.Enabled = !isStreaming;
        _stopItem.Enabled = isStreaming;
        string tooltip = $"PulseBridge — {statusText}";
        _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
    }

    private static Drawing.Icon CreateWaveformIcon()
    {
        using var bmp = new Drawing.Bitmap(16, 16);
        using var g = Drawing.Graphics.FromImage(bmp);
        g.Clear(Drawing.Color.FromArgb(14, 17, 22));
        using var pen = new Drawing.Pen(Drawing.Color.FromArgb(16, 185, 129), 2f);
        g.DrawLine(pen, 2, 10, 2, 6);
        g.DrawLine(pen, 6, 13, 6, 3);
        g.DrawLine(pen, 10, 11, 10, 5);
        g.DrawLine(pen, 14, 12, 14, 4);
        IntPtr hIcon = bmp.GetHicon();
        return Drawing.Icon.FromHandle(hIcon);
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }
}
