using System.IO;
using System.Text.Json;

namespace PulseBridge.Linux.Services;

public sealed class AppSettings
{
    public string SelectedDeviceId { get; set; } = PulseBridge.Linux.Audio.PulseCaptureEngine.DefaultDeviceId;
    public bool AutoReconnect { get; set; } = true;
    public bool AutoDiscover { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool EnableDiagnosticLogging { get; set; } = true;
    public int UdpPort { get; set; } = 39200;
}

public static class SettingsStore
{
    private static string SettingsPath => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } configHome
            ? configHome
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
        "PulseBridge",
        "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch
        {
            // Fall back to defaults on corrupt settings file
        }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            string json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // Non-fatal persistence failure
        }
    }
}