using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using CameraGuard.Core.Configuration;
using CameraGuard.Core.Recording;
using CameraGuard.Infrastructure.Application;
using CameraGuard.Infrastructure.Configuration;
using CameraGuard.Infrastructure.Diagnostics;
using CameraGuard.Infrastructure.Storage;
using CameraGuard.Infrastructure.Updates;
using CameraGuard.Recording.Devices;
using CameraGuard.Recording.FFmpeg;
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

    public static async Task<int> CheckRecordingStopAsync()
    {
        var scratch = Directory.CreateTempSubdirectory("CameraGuard-recording-check-");
        try
        {
            var ffmpegPath = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
            var clip = Path.Combine(scratch.FullName, "capture.mp4");
            var progress = Path.Combine(scratch.FullName, "progress.txt");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var runner = new FfmpegProcessRunner(ffmpegPath);
            var exit = new TaskCompletionSource<FfmpegExitEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            runner.Exited += result => exit.TrySetResult(result);

            await runner.StartAsync([
                "-hide_banner", "-loglevel", "error", "-progress", progress,
                "-re", "-f", "lavfi", "-i", "testsrc2=size=160x90:rate=10",
                "-re", "-f", "lavfi", "-i", "sine=frequency=800:sample_rate=16000",
                "-map", "0:v:0", "-map", "1:a:0",
                "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", clip
            ], timeout.Token);

            // Wait for encoded output before exercising the same stop used by the recorder.
            while (!File.Exists(progress) || new FileInfo(progress).Length == 0)
            {
                if (exit.Task.IsCompleted)
                    throw new InvalidOperationException(runner.RecentErrorOutput);
                await Task.Delay(100, timeout.Token);
            }
            await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token);
            if (!runner.IsRunning)
                throw new InvalidOperationException(runner.RecentErrorOutput);

            await runner.StopGracefullyAsync(TimeSpan.FromSeconds(8), timeout.Token);
            var stopped = await exit.Task.WaitAsync(timeout.Token);
            if (stopped.ExitCode != 0 || runner.IsRunning)
                throw new InvalidOperationException($"FFmpeg exit {stopped.ExitCode}. {runner.RecentErrorOutput}");

            var decoder = new ProcessStartInfo(ffmpegPath) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in new[] { "-v", "error", "-xerror", "-i", clip, "-map", "0:v:0", "-map", "0:a:0", "-f", "null", "-" })
                decoder.ArgumentList.Add(argument);
            using var process = Process.Start(decoder) ?? throw new InvalidOperationException("FFmpeg did not start.");
            try { await process.WaitForExitAsync(timeout.Token); }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    process.WaitForExit();
                }
            }
            return process.ExitCode == 0 ? 0 : 84;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 85;
        }
        finally { scratch.Delete(recursive: true); }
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

            using var installedUpdates = Program.CreateUpdateService(scratch.FullName, logger, new UpdateFixtureHandler(payload));
            var previousRelease = release with
            {
                Version = "0.18.0",
                TagName = "v0.18.0",
                PackageUrl = $"https://github.com/{UpdateChannelService.Repository}/releases/download/v0.18.0/CameraGuard-Setup-0.18.0-win-x64.exe"
            };
            try
            {
                await installedUpdates.StageAsync(previousRelease);
                return 87;
            }
            catch (InvalidOperationException)
            {
                // The installed build must reject this older stable release before download.
            }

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
            var overview = new RecordingOverview();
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

            return overview.HistoryButton.Content is "Gravações" && firstRun.BackColor == UiStyle.WorkspaceSurface &&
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

        using var bitmap = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
        using var output = new FileStream(Path.Combine(outputDirectory, name), FileMode.CreateNew, FileAccess.Write);
        bitmap.Save(output, ImageFormat.Png);
        form.Hide();
    }

    private static bool CheckRecordingFailureStates()
    {
        var recorder = new RecordingStateMachine();
        recorder.Apply(RecordingEvent.StartRequested);
        if (recorder.Apply(RecordingEvent.FatalError) != RecordingState.ErrorRecording ||
            recorder.Apply(RecordingEvent.StartRequested) != RecordingState.Starting)
            return false;

        if (recorder.Apply(RecordingEvent.NoCameraAvailable) != RecordingState.ErrorNoCamera ||
            recorder.Apply(RecordingEvent.StartRequested) != RecordingState.Starting)
            return false;

        recorder.Apply(RecordingEvent.StartedPrimary);
        recorder.Apply(RecordingEvent.CameraLost);
        return recorder.Apply(RecordingEvent.ReconnectTimeout) == RecordingState.ErrorNoCamera;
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
            if (!CheckRecordingFailureStates()) return 86;
            return CheckWorkspaceWindows(executable) ? 0 : 82;
        }
        catch
        {
            return 75;
        }
    }
}
