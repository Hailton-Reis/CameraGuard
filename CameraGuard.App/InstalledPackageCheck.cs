using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using CameraGuard.Core.Configuration;
using CameraGuard.Infrastructure.Application;
using CameraGuard.Infrastructure.Configuration;
using CameraGuard.Infrastructure.Diagnostics;
using CameraGuard.Infrastructure.Storage;
using CameraGuard.Infrastructure.Updates;
using CameraGuard.Recording.Devices;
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

    public static async Task<int> CheckUpdateStagingAsync()
    {
        var scratch = Directory.CreateTempSubdirectory("CameraGuard-update-check-");
        try
        {
            var payload = "CameraGuard installer fixture"u8.ToArray();
            var digest = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            using var logger = new JsonLineAppLogger(Path.Combine(scratch.FullName, "logs"));
            using var updates = new UpdateChannelService(scratch.FullName, "0.16.0", "CI", logger,
                new UpdateFixtureHandler(payload));
            var release = new UpdateRelease("0.17.1", "v0.17.1", DateTimeOffset.UtcNow.ToString("O"),
                $"https://github.com/{UpdateChannelService.Repository}/releases/download/v0.17.1/CameraGuard-Setup-0.17.1-win-x64.exe",
                digest, payload.Length, null, new UpdateRollbackPolicy());

            var staged = await updates.StageAsync(release);
            var reused = await updates.StageAsync(release);
            var bytes = await File.ReadAllBytesAsync(reused.PackagePath);
            return staged.PackagePath == reused.PackagePath && staged.Sha256 == digest &&
                File.Exists(staged.StatePath) && bytes.SequenceEqual(payload) &&
                !Directory.EnumerateFiles(Path.GetDirectoryName(staged.PackagePath)!, "*.partial").Any()
                ? 0 : 80;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 81;
        }
        finally { scratch.Delete(recursive: true); }
    }

    private sealed class UpdateFixtureHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
    }

    public static int CaptureWorkspaceWindows(string outputDirectory)
    {
        try
        {
            var ffmpegPath = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
            return CheckWorkspaceWindows(ffmpegPath, Path.GetFullPath(outputDirectory)) ? 0 : 82;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 83;
        }
    }

    private static bool CheckWorkspaceWindows(string ffmpegPath, string? outputDirectory = null)
    {
        ApplicationConfiguration.Initialize();
        var scratch = Directory.CreateTempSubdirectory("CameraGuard-layout-check-");
        try
        {
            var settings = new AppSettings();
            settings.Storage.RootDirectory = Path.Combine(scratch.FullName, "recordings");
            var store = new SettingsStore(Path.Combine(scratch.FullName, "config.json"));
            var startup = new StartupRegistrationService();
            var executable = Environment.ProcessPath ?? Application.ExecutablePath;
            var discovery = new FfmpegDeviceDiscovery(ffmpegPath);
            using var firstRun = new FirstRunForm(settings, store, startup, executable);
            using var configuration = new SettingsForm(settings, store, discovery, startup, executable, () => false);
            using var history = new HistoryForm(new RecordingLibraryService(scratch.FullName, ffmpegPath));
            foreach (var form in new Form[] { firstRun, configuration, history })
            {
                _ = form.Handle;
                form.CreateControl();
            }

            if (outputDirectory is not null)
            {
                Directory.CreateDirectory(outputDirectory);
                CaptureForm(firstRun, outputDirectory, "01-configuracao-inicial.png");
                CaptureForm(configuration, outputDirectory, "02-configuracoes.png");
                CaptureForm(history, outputDirectory, "03-historico.png");
            }

            return firstRun.BackColor == UiStyle.WorkspaceSurface &&
                configuration.BackColor == UiStyle.WorkspaceSurface &&
                history.BackColor == UiStyle.WorkspaceBackground;
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static void CaptureForm(Form form, string outputDirectory, string name)
    {
        form.Show();
        form.PerformLayout();
        Application.DoEvents();

        using var bitmap = new Bitmap(form.ClientSize.Width, form.ClientSize.Height);
        form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
        using var output = new FileStream(Path.Combine(outputDirectory, name), FileMode.CreateNew, FileAccess.Write);
        bitmap.Save(output, ImageFormat.Png);
        form.Hide();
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
            if (process.ExitCode != 0) return 74;
            return CheckWorkspaceWindows(executable) ? 0 : 82;
        }
        catch
        {
            return 75;
        }
    }
}
