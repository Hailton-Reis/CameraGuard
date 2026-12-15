using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace CameraGuard.Recording.Devices;

public enum CaptureDeviceKind
{
    Camera,
    Microphone
}

public sealed record CaptureDevice(
    string Id,
    string FriendlyName,
    string DirectShowId,
    CaptureDeviceKind Kind,
    int DeviceNumber = 0);

public sealed class FfmpegDeviceDiscovery
{
    private static readonly Regex QuotedValue = new("\\\"(?<value>[^\\\"]+)\\\"", RegexOptions.Compiled);
    private static readonly Regex TypedDevice = new("\\\"(?<value>[^\\\"]+)\\\"\\s*\\((?<kind>video|audio)\\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private readonly string _ffmpegPath;

    public FfmpegDeviceDiscovery(string ffmpegPath) => _ffmpegPath = ffmpegPath;

    public async Task<IReadOnlyList<CaptureDevice>> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8
        };

        foreach (var arg in new[] { "-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy" })
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Não foi possível iniciar FFmpeg para enumerar dispositivos.");
        var stderrTask = process.StandardError.ReadToEndAsync();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            await KillProbeProcessAsync(process);
            await DrainProbeOutputAsync(stderrTask, stdoutTask);

            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(cancellationToken);

            throw new TimeoutException("Timeout de 10 s ao enumerar dispositivos DirectShow.");
        }

        var stderr = await stderrTask;
        var stdout = await stdoutTask;
        var combined = string.Concat(stderr, Environment.NewLine, stdout);
        var devices = ParseDirectShowDeviceList(combined);

        // FFmpeg normalmente encerra esse comando com exit 1 porque "dummy" não é uma fonte real.
        // O código de saída, portanto, não é suficiente para decidir sucesso: o que importa é a listagem.
        if (devices.Count == 0 &&
            (combined.Contains("(video)", StringComparison.OrdinalIgnoreCase) ||
             combined.Contains("(audio)", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "O FFmpeg anunciou dispositivos DirectShow, mas o CameraGuard não conseguiu interpretar a listagem. " +
                "Gere um diagnóstico e preserve a saída para análise.");
        }

        return devices;
    }

    private static async Task KillProbeProcessAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch { }

        try
        {
            using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await process.WaitForExitAsync(cleanupCts.Token);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private static async Task DrainProbeOutputAsync(params Task<string>[] drains)
    {
        try
        {
            var all = Task.WhenAll(drains);
            var completed = await Task.WhenAny(
                all,
                Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None));

            if (ReferenceEquals(completed, all))
                _ = await all;
        }
        catch { }
    }

    public static IReadOnlyList<CaptureDevice> ParseDirectShowDeviceList(string ffmpegOutput)
    {
        var result = new List<CaptureDevice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var friendlyOccurrences = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        CaptureDeviceKind? section = null;
        string? pendingFriendlyName = null;
        string? pendingAltName = null;

        void FlushPending()
        {
            if (section is null || string.IsNullOrWhiteSpace(pendingFriendlyName))
                return;

            var directShowId = string.IsNullOrWhiteSpace(pendingAltName) ? pendingFriendlyName : pendingAltName;
            var occurrenceKey = $"{section}:{pendingFriendlyName}";
            friendlyOccurrences.TryGetValue(occurrenceKey, out var friendlyOccurrence);
            friendlyOccurrences[occurrenceKey] = friendlyOccurrence + 1;

            var deviceNumber = 0;
            string stableId;
            if (string.IsNullOrWhiteSpace(pendingAltName))
            {
                // O índice DirectShow considera as ocorrências do mesmo FriendlyName,
                // inclusive quando outra ocorrência possui Alternative name.
                deviceNumber = friendlyOccurrence;
                stableId = deviceNumber == 0
                    ? $"{section}:{pendingFriendlyName}"
                    : $"{section}:{pendingFriendlyName}|dup={deviceNumber}";
            }
            else
            {
                // Alternative name já identifica a fonte; nesse nome único o índice é 0.
                stableId = $"{section}:{directShowId}";
            }

            if (seen.Add(stableId))
                result.Add(new CaptureDevice(stableId, pendingFriendlyName, directShowId, section.Value, deviceNumber));

            pendingFriendlyName = null;
            pendingAltName = null;
        }

        foreach (var raw in ffmpegOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();

            // Formato moderno do FFmpeg no Windows:
            // [dshow @ ...] "Fifine K420" (video)
            // [dshow @ ...]   Alternative name "@device_pnp_..."
            var typed = TypedDevice.Match(line);
            if (typed.Success)
            {
                FlushPending();
                section = typed.Groups["kind"].Value.Equals("video", StringComparison.OrdinalIgnoreCase)
                    ? CaptureDeviceKind.Camera
                    : CaptureDeviceKind.Microphone;
                pendingFriendlyName = typed.Groups["value"].Value.Trim();
                pendingAltName = null;
                continue;
            }

            // Formato legado que separa a listagem em seções.
            if (line.Contains("DirectShow video devices", StringComparison.OrdinalIgnoreCase))
            {
                FlushPending();
                section = CaptureDeviceKind.Camera;
                continue;
            }

            if (line.Contains("DirectShow audio devices", StringComparison.OrdinalIgnoreCase))
            {
                FlushPending();
                section = CaptureDeviceKind.Microphone;
                continue;
            }

            if (section is null)
                continue;

            var match = QuotedValue.Match(line);
            if (!match.Success)
                continue;

            var value = match.Groups["value"].Value.Trim();
            if (line.Contains("Alternative name", StringComparison.OrdinalIgnoreCase))
            {
                pendingAltName = value;
                FlushPending();
            }
            else
            {
                FlushPending();
                pendingFriendlyName = value;
            }
        }

        FlushPending();
        return result;
    }
}
