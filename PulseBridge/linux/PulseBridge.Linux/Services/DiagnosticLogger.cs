using System.IO;
using System.Text;

namespace PulseBridge.Linux.Services;

public sealed class DiagnosticLogger
{
    private readonly object _lock = new();
    private readonly Queue<string> _entries = new();
    private const int MaxEntries = 1500;

    public bool Enabled { get; set; } = true;

    public event Action<string>? EntryAdded;

    public void Log(string category, string message)
    {
        if (!Enabled) return;
        string line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff}Z [{category}] {message}";
        lock (_lock)
        {
            if (_entries.Count >= MaxEntries)
            {
                _entries.Dequeue();
            }
            _entries.Enqueue(line);
        }
        EntryAdded?.Invoke(line);
    }

    public string ExportSnapshot()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# PulseBridge Linux Sender Diagnostic Log");
        sb.AppendLine($"# Exported: {DateTime.UtcNow:O}");
        sb.AppendLine($"# Machine: {Environment.MachineName}");
        sb.AppendLine("# Note: Audio sample data is never recorded in diagnostic logs.");
        sb.AppendLine();
        lock (_lock)
        {
            foreach (string entry in _entries)
            {
                sb.AppendLine(entry);
            }
        }
        return sb.ToString();
    }

    public string SaveToFile(string? targetPath = null)
    {
        string path = targetPath ?? Path.Combine(
            LogDirectory,
            $"pulsebridge-linux-{DateTime.UtcNow:yyyyMMdd-HHmmss}.log");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ExportSnapshot(), Encoding.UTF8);
        return path;
    }

    private static string LogDirectory => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } dataHome
            ? dataHome
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"),
        "PulseBridge",
        "logs");
}