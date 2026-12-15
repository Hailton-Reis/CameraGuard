using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CameraGuard.Core.Configuration;
using CameraGuard.Infrastructure.Diagnostics;

namespace CameraGuard.Infrastructure.Storage;

public sealed record DailyBackupRunResult(int ArchivedDays, long ArchivedBytes, IReadOnlyCollection<string> Days);

public sealed class DailyBackupService
{
    private static readonly Regex ManifestDate = new(@"(?<day>\d{2})-(?<month>\d{2})-(?<year>\d{4})", RegexOptions.Compiled);
    private readonly StorageLayout _storage;
    private readonly StorageSettings _settings;
    private readonly IAppLogger _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public DailyBackupService(StorageLayout storage, StorageSettings settings, IAppLogger log)
    {
        _storage = storage;
        _settings = settings;
        _log = log;
    }

    public bool CanDeleteDay(string dayKey)
    {
        if (!_settings.BackupEnabled || !_settings.RequireBackupBeforeDelete) return true;
        return IsDayBackedUp(dayKey);
    }

    public bool IsDayBackedUp(string dayKey)
    {
        if (!_settings.BackupEnabled || string.IsNullOrWhiteSpace(_settings.BackupDirectory)) return false;
        if (!DateOnly.TryParseExact(dayKey, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return false;
        var archive = GetArchivePath(day);
        try
        {
            if (!File.Exists(archive) || !File.Exists(archive + ".sha256")) return false;
            var expected = File.ReadAllText(archive + ".sha256").Trim();
            if (expected.Length != 64 || !expected.All(Uri.IsHexDigit)) return false;
            using var stream = File.OpenRead(archive);
            if (stream.Length == 0) return false;
            var actual = Convert.ToHexString(SHA256.HashData(stream));
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase)) return false;
            stream.Position = 0;
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            return zip.Entries.Any(entry => !string.IsNullOrEmpty(entry.Name));
        }
        catch { return false; }
    }

    public async Task<DailyBackupRunResult> RunOnceAsync(int maxDaysPerRun = 4, CancellationToken ct = default)
    {
        if (!_settings.BackupEnabled || string.IsNullOrWhiteSpace(_settings.BackupDirectory))
            return new DailyBackupRunResult(0, 0, []);

        await _gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(_settings.BackupDirectory);
            var recordingsRoot = Path.Combine(_storage.RootDirectory, "Gravacoes");
            if (!Directory.Exists(recordingsRoot)) return new DailyBackupRunResult(0, 0, []);

            var today = DateOnly.FromDateTime(DateTime.Now);
            var candidates = Directory.EnumerateFiles(recordingsRoot, "ASSISTIR_DIA_*.m3u8", SearchOption.AllDirectories)
                .Select(path => (Path: path, Day: TryParseDay(path)))
                .Where(x => x.Day is not null && x.Day.Value < today)
                .OrderBy(x => x.Day)
                .ToArray();

            var archivedDays = new List<string>();
            long archivedBytes = 0;

            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                if (archivedDays.Count >= Math.Max(1, maxDaysPerRun)) break;
                var day = candidate.Day!.Value;
                var dayKey = day.ToString("yyyy-MM-dd");
                if (IsDayBackedUp(dayKey)) continue;

                try
                {
                    var bytes = await ArchiveDayAsync(day, Path.GetDirectoryName(candidate.Path)!, ct);
                    archivedDays.Add(dayKey);
                    archivedBytes += bytes;
                    await _log.InfoAsync(
                        "backup.day.completed",
                        $"Backup diário concluído: {dayKey}.",
                        new { day = dayKey, bytes, archive = GetArchivePath(day) },
                        ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await _log.ErrorAsync(
                        "backup.day.failed",
                        $"Falha ao criar backup diário de {dayKey}.",
                        ex,
                        new { day = dayKey, backupDirectory = _settings.BackupDirectory },
                        CancellationToken.None);
                    break;
                }
            }

            return new DailyBackupRunResult(archivedDays.Count, archivedBytes, archivedDays);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<long> ArchiveDayAsync(DateOnly day, string dayDirectory, CancellationToken ct)
    {
        var archivePath = GetArchivePath(day);
        var destinationDirectory = Path.GetDirectoryName(archivePath)!;
        Directory.CreateDirectory(destinationDirectory);

        var partial = archivePath + ".partial";
        try { if (File.Exists(partial)) File.Delete(partial); } catch { }

        await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true))
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: false))
        {
            foreach (var path in Directory.EnumerateFiles(dayDirectory, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                var fileName = Path.GetFileName(path);
                if (fileName.StartsWith(".cameraguard-", StringComparison.OrdinalIgnoreCase) ||
                    fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                    fileName.EndsWith(".partial", StringComparison.OrdinalIgnoreCase))
                    continue;

                var relative = Path.GetRelativePath(dayDirectory, path).Replace('\\', '/');
                var entry = zip.CreateEntry(relative, CompressionLevel.NoCompression);
                entry.LastWriteTime = new DateTimeOffset(File.GetLastWriteTime(path));
                await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 1024, useAsync: true);
                await using var target = entry.Open();
                await source.CopyToAsync(target, 1024 * 1024, ct);
            }
        }

        if (!File.Exists(partial) || new FileInfo(partial).Length == 0)
            throw new IOException("O pacote de backup ficou vazio.");

        using (var check = ZipFile.OpenRead(partial))
        {
            if (check.Entries.Count == 0)
                throw new InvalidDataException("O pacote de backup não contém arquivos.");
        }

        File.Move(partial, archivePath, overwrite: true);
        var hash = await ComputeSha256Async(archivePath, ct);
        await File.WriteAllTextAsync(archivePath + ".sha256", hash + Environment.NewLine, ct);
        return new FileInfo(archivePath).Length;
    }

    private string GetArchivePath(DateOnly day)
        => Path.Combine(
            _settings.BackupDirectory,
            "CameraGuard",
            day.Year.ToString("0000"),
            day.Month.ToString("00"),
            $"{day:yyyy-MM-dd}.zip");

    private static DateOnly? TryParseDay(string manifestPath)
    {
        var match = ManifestDate.Match(Path.GetFileName(manifestPath));
        if (!match.Success) return null;
        return DateOnly.TryParseExact(
            $"{match.Groups["year"].Value}-{match.Groups["month"].Value}-{match.Groups["day"].Value}",
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var day)
            ? day
            : null;
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
