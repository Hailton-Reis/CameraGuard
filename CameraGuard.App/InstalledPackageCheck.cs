using System.Diagnostics;
using System.Security.Cryptography;
using CameraGuard.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace CameraGuard.App;

internal static class InstalledPackageCheck
{
    public static async Task<int> CheckPlaybackAsync(string fixtureDirectory)
    {
        try
        {
            var fixtureRoot = Path.GetFullPath(fixtureDirectory);
            const string prefix = "CameraGuard-Smoke-";
            var name = Path.GetFileName(fixtureRoot);
            var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if (!string.Equals(Path.GetDirectoryName(fixtureRoot), tempRoot, StringComparison.OrdinalIgnoreCase) ||
                !name.StartsWith(prefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(name[prefix.Length..], "N", out _))
                return 77;
            var recordingsRoot = Path.Combine(fixtureRoot, "recordings");
            var ffmpegPath = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
            var library = new RecordingLibraryService(recordingsRoot, ffmpegPath,
                playbackCacheDirectory: Path.Combine(fixtureRoot, "playback-cache"));
            var entry = library.ListDays().Single();
            var export = Path.Combine(fixtureRoot, "recorte.mp4");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var prepared = await library.PreparePlaybackAsync(entry, timeout.Token);
            var hash = await library.ExportMarkedRangeAsync(prepared, TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(4), export, timeout.Token);
            await using var stream = File.OpenRead(export);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, timeout.Token)).ToLowerInvariant();
            var receipt = await File.ReadAllTextAsync(export + ".sha256", timeout.Token);
            return actual == hash && receipt == $"{actual}  recorte.mp4\n" ? 0 : 76;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 77;
        }
    }

    public static int Run()
    {
        try
        {
            using var database = new SqliteConnection("Data Source=:memory:");
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schema_R008.sql"));
            command.ExecuteNonQuery();
            command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table'";
            if (Convert.ToInt64(command.ExecuteScalar()) == 0)
                return 71;

            var executable = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
            using var process = Process.Start(new ProcessStartInfo(executable, "-version")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (process is null)
                return 72;
            if (!process.WaitForExit(10_000))
            {
                process.Kill(entireProcessTree: true);
                return 73;
            }
            return process.ExitCode == 0 ? 0 : 74;
        }
        catch
        {
            return 75;
        }
    }
}
