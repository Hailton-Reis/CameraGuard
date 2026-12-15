using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CameraGuard.Core.Configuration;

namespace CameraGuard.Infrastructure.Diagnostics;

public sealed class SupportBundleService
{
    private readonly string _appData;
    private readonly AppSettings _settings;

    public SupportBundleService(string appData, AppSettings settings)
    {
        _appData = appData;
        _settings = settings;
    }

    public async Task<string> CreateAsync(CancellationToken cancellationToken = default)
    {
        var supportDir = Path.Combine(_appData, "support");
        Directory.CreateDirectory(supportDir);
        var zipPath = Path.Combine(supportDir, $"CameraGuard-Suporte-{DateTime.Now:yyyyMMdd-HHmmss}.zip");

        await using var stream = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false);

        await AddSanitizedSettingsAsync(zip, cancellationToken);
        AddRecentSanitizedTextFiles(zip, Path.Combine(_appData, "logs"), "logs", "*.jsonl", 10);
        AddRecentSanitizedTextFiles(zip, Path.Combine(_appData, "logs"), "logs", "*.log", 10);
        AddRecentSanitizedTextFiles(zip, Path.Combine(_appData, "diagnostics"), "diagnostics", "*.*", 10);
        AddRecentSanitizedTextFiles(zip, Path.Combine(_appData, "updates"), "updates", "*.json", 10);
        AddFileIfExists(zip, Path.Combine(AppContext.BaseDirectory, "release-manifest.json"), "release/release-manifest.json");
        AddFileIfExists(zip, Path.Combine(AppContext.BaseDirectory, "codesign-report.json"), "release/codesign-report.json");

        var environment = zip.CreateEntry("environment.txt", CompressionLevel.Fastest);
        await using (var writer = new StreamWriter(environment.Open(), Encoding.UTF8))
        {
            await writer.WriteLineAsync($"Generated: {DateTimeOffset.Now:O}");
            await writer.WriteLineAsync($"OS: {Environment.OSVersion}");
            await writer.WriteLineAsync($"64-bit OS: {Environment.Is64BitOperatingSystem}");
            await writer.WriteLineAsync($".NET: {Environment.Version}");
            await writer.WriteLineAsync($"App version: {typeof(SupportBundleService).Assembly.GetName().Version}");
            await writer.WriteLineAsync("Recording root: redacted");
            await writer.WriteLineAsync("Device IDs: redacted");
            await writer.WriteLineAsync("Media files: intentionally excluded");
            await writer.WriteLineAsync("catalog.db: intentionally excluded");
        }
        cancellationToken.ThrowIfCancellationRequested();
        return zipPath;
    }

    private async Task AddSanitizedSettingsAsync(ZipArchive zip, CancellationToken ct)
    {
        var safe = new
        {
            _settings.ConfigVersion,
            Recording = new
            {
                _settings.Recording.Width,
                _settings.Recording.Height,
                _settings.Recording.Fps,
                _settings.Recording.FragmentSeconds,
                _settings.Recording.StallWatchdogSeconds,
                _settings.Recording.PreferredCodec,
                _settings.Recording.FallbackCodec,
                _settings.Recording.AudioEnabled,
                _settings.Recording.AudioBitrateKbps,
                _settings.Recording.AudioChannels,
                _settings.Recording.TimestampOverlay
            },
            Devices = new
            {
                Cameras = _settings.Devices.Cameras.Select(x => new { x.Name, x.Priority, x.Enabled }).ToArray(),
                Microphones = _settings.Devices.Microphones.Select(x => new { x.Name, x.Priority, x.Enabled }).ToArray(),
                _settings.Devices.CameraReconnectTimeoutSeconds,
                _settings.Devices.ReturnToPreferredCamera
            },
            Storage = new
            {
                RootPath = "[redacted]",
                RootDriveType = GetDriveType(_settings.Storage.RootDirectory),
                _settings.Storage.RetentionMode,
                _settings.Storage.RetentionDays,
                _settings.Storage.MaxLocalStorageGB,
                _settings.Storage.MinimumFreeSpaceGB,
                _settings.Storage.ProtectLastClassMinutes,
                _settings.Storage.BackupEnabled,
                BackupDirectoryConfigured = !string.IsNullOrWhiteSpace(_settings.Storage.BackupDirectory),
                _settings.Storage.RequireBackupBeforeDelete
            },
            Application = new
            {
                _settings.Application.FirstRunCompleted,
                _settings.Application.StartWithWindows,
                _settings.Application.StartMinimized,
                _settings.Application.AutoStartRecording,
                _settings.Application.PreventSleepWhileRecording,
                _settings.Application.AllowDisplayOff,
                _settings.Application.BatterySafetyEnabled,
                _settings.Application.BatteryStopPercent
            }
        };

        var entry = zip.CreateEntry("config/support-settings.json", CompressionLevel.Fastest);
        await using var entryStream = entry.Open();
        await JsonSerializer.SerializeAsync(entryStream, safe, new JsonSerializerOptions { WriteIndented = true }, ct);
    }

    private static string GetDriveType(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrWhiteSpace(root)) return "unknown";
            return new DriveInfo(root).DriveType.ToString();
        }
        catch { return "unknown"; }
    }

    private static void AddFileIfExists(ZipArchive zip, string source, string entry)
    {
        if (File.Exists(source)) zip.CreateEntryFromFile(source, entry, CompressionLevel.Fastest);
    }

    private void AddRecentSanitizedTextFiles(ZipArchive zip, string directory, string prefix, string pattern, int max)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly)
                     .OrderByDescending(File.GetLastWriteTimeUtc).Take(max))
        {
            try
            {
                var content = File.ReadAllText(path);
                content = Redact(content);
                var entry = zip.CreateEntry($"{prefix}/{Path.GetFileName(path)}", CompressionLevel.Fastest);
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write(content);
            }
            catch
            {
                // Arquivo de diagnóstico não textual ou bloqueado: omitir é mais seguro que copiar sem sanitização.
            }
        }
    }

    private string Redact(string text)
    {
        if (!string.IsNullOrWhiteSpace(_settings.Storage.RootDirectory))
            text = text.Replace(_settings.Storage.RootDirectory, "[REDACTED_ROOT]", StringComparison.OrdinalIgnoreCase);

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
            text = text.Replace(profile, "[REDACTED_PROFILE]", StringComparison.OrdinalIgnoreCase);

        foreach (var id in _settings.Devices.Cameras.Concat(_settings.Devices.Microphones)
                     .Select(x => x.Id).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
            text = text.Replace(id, "[REDACTED_DEVICE_ID]", StringComparison.OrdinalIgnoreCase);

        // IDs DirectShow alternativos podem aparecer em logs antes de o usuário salvar
        // a lista de prioridades. Redija também qualquer token @device_* observado.
        text = Regex.Replace(
            text,
            @"@device_[^""\r\n]+",
            "[REDACTED_DEVICE_ID]",
            RegexOptions.IgnoreCase);

        return text;
    }
}
