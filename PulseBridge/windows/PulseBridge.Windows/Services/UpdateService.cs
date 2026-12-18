using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace PulseBridge.Windows.Services;

public sealed record UpdateInfo(string Version, string ExeUrl, string Sha256, string Notes);

public sealed class UpdateService
{
    private const string Owner = "Vaelmir";
    private const string Repo = "pulsebridge";
    private const string ExeName = "PulseBridge.exe";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    static UpdateService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("PulseBridge-Windows");
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public static string CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    public async Task<UpdateInfo?> CheckLatestAsync(CancellationToken ct = default)
    {
        var releaseJson = await Http.GetStringAsync($"https://api.github.com/repos/{Owner}/{Repo}/releases/latest", ct);
        using var doc = JsonDocument.Parse(releaseJson);
        var root = doc.RootElement;

        var tag = root.GetProperty("tag_name").GetString() ?? "";
        var version = ParseVersion(tag);
        var current = ParseVersion(CurrentVersion) ?? new Version(0, 0, 0);
        if (version is null || !IsNewer(version, current))
            return null;

        string? exeUrl = null;
        string? sumsUrl = null;
        string? notes = null;

        if (root.TryGetProperty("body", out var body))
            notes = body.GetString();

        if (root.TryGetProperty("assets", out var assets))
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString();
                if (string.Equals(name, ExeName, StringComparison.OrdinalIgnoreCase))
                    exeUrl = asset.GetProperty("browser_download_url").GetString();
                else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    sumsUrl = asset.GetProperty("browser_download_url").GetString();
            }
        }

        if (exeUrl is null || sumsUrl is null)
            return null;

        var sums = await Http.GetStringAsync(sumsUrl, ct);
        var sha = ParseSha256(sums, ExeName);
        if (sha is null)
            return null;

        return new UpdateInfo(version.ToString(3), exeUrl, sha, notes ?? "");
    }

    public static async Task<string> DownloadVerifiedAsync(UpdateInfo update, string destDir, CancellationToken ct = default)
    {
        Directory.CreateDirectory(destDir);
        var dest = Path.Combine(destDir, ExeName);

        using (var resp = await Http.GetAsync(update.ExeUrl, ct))
        {
            resp.EnsureSuccessStatusCode();
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(dest);
            await src.CopyToAsync(dst, ct);
        }

        var actual = await Sha256FileAsync(dest, ct);
        if (!string.Equals(actual, update.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(dest); } catch { }
            throw new InvalidOperationException("SHA-256 verification failed for the downloaded update.");
        }

        return dest;
    }

    public static void ApplyAndRestart(string newExePath)
    {
        var current = Process.GetCurrentProcess().MainModule?.FileName
            ?? Path.Combine(AppContext.BaseDirectory, ExeName);

        var helper = Path.Combine(Path.GetTempPath(), $"pulsebridge-update-{Guid.NewGuid():N}.ps1");
        var ps = @"
$current = '__CURRENT__'
$new = '__NEW__'
$backup = $current + '.old'
$deadline = (Get-Date).AddSeconds(90)
while (Get-Process -Name 'PulseBridge' -ErrorAction SilentlyContinue) {
    if ((Get-Date) -gt $deadline) { exit 1 }
    Start-Sleep -Seconds 1
}
if (Test-Path $current) {
    if (Test-Path $backup) { Remove-Item $backup -Force }
    Move-Item $current $backup -Force
}
Copy-Item $new $current -Force
Start-Process $current
".Replace("__CURRENT__", current.Replace("'", "''")).Replace("__NEW__", newExePath.Replace("'", "''"));

        File.WriteAllText(helper, ps);
        try
        {
            Process.Start(new ProcessStartInfo("powershell.exe")
            {
                Arguments = $"-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{helper}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch
        {
            try { File.Delete(helper); } catch { }
            throw;
        }
    }

    internal static Version? ParseVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return Version.TryParse(value.Trim().TrimStart('v', 'V'), out var parsed) ? parsed : null;
    }

    internal static bool IsNewer(Version candidate, Version current) => candidate > current;

    internal static string? ParseSha256(string text, string fileName)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            var parts = line.Split(new[] { ' ', '*' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            if (!string.Equals(parts[^1], fileName, StringComparison.OrdinalIgnoreCase)) continue;
            if (parts[0].Length == 64 && parts[0].All(Uri.IsHexDigit))
                return parts[0].ToLowerInvariant();
        }
        return null;
    }

    internal static async Task<string> Sha256FileAsync(string path, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}