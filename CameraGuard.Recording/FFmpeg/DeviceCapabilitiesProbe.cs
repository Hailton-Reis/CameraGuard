using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using CameraGuard.Recording.Devices;

namespace CameraGuard.Recording.FFmpeg;

public sealed record VideoCapability(
    string InputOptionName,
    string InputOptionValue,
    int MinWidth,
    int MinHeight,
    double MinFps,
    int MaxWidth,
    int MaxHeight,
    double MaxFps)
{
    public bool IsFixedResolution => MinWidth == MaxWidth && MinHeight == MaxHeight;
}

public sealed record DeviceCapabilitiesResult(
    CaptureDevice Device,
    IReadOnlyList<VideoCapability> VideoModes,
    string RawOutput);

public sealed class DeviceCapabilitiesProbe
{
    private static readonly Regex ModeRegex = new(
        @"(?:(?<kind>pixel_format|vcodec)=(?<value>\S+)\s+)?min\s+s=(?<minw>\d+)x(?<minh>\d+)\s+fps=(?<minfps>[0-9.]+)\s+max\s+s=(?<maxw>\d+)x(?<maxh>\d+)\s+fps=(?<maxfps>[0-9.]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly string _ffmpegPath;

    public DeviceCapabilitiesProbe(string ffmpegPath) => _ffmpegPath = ffmpegPath;

    public async Task<DeviceCapabilitiesResult> ProbeVideoAsync(
        CaptureDevice camera,
        CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };

        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-list_options");
        psi.ArgumentList.Add("true");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("dshow");
        psi.ArgumentList.Add("-video_device_number");
        psi.ArgumentList.Add(camera.DeviceNumber.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add($"video={camera.DirectShowId}");

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Não foi possível iniciar o FFmpeg para consultar a câmera.");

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

            throw new TimeoutException($"Timeout de 10 s ao consultar capacidades da câmera {camera.FriendlyName}.");
        }

        // O DirectShow/FFmpeg normalmente encerra com código != 0 após apenas listar opções.
        // Por isso o sucesso aqui é determinado pela presença de modos válidos no output.
        var raw = (await stderrTask) + "\n" + (await stdoutTask);
        var modes = ParseVideoModes(raw);

        return new DeviceCapabilitiesResult(camera, modes, raw);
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

    public static IReadOnlyList<VideoCapability> ParseVideoModes(string rawOutput)
    {
        var result = new List<VideoCapability>();

        foreach (Match match in ModeRegex.Matches(rawOutput))
        {
            var kind = match.Groups["kind"].Success ? match.Groups["kind"].Value : "";
            var value = match.Groups["value"].Success ? match.Groups["value"].Value : "";

            result.Add(new VideoCapability(
                InputOptionName: kind,
                InputOptionValue: value,
                MinWidth: int.Parse(match.Groups["minw"].Value, CultureInfo.InvariantCulture),
                MinHeight: int.Parse(match.Groups["minh"].Value, CultureInfo.InvariantCulture),
                MinFps: double.Parse(match.Groups["minfps"].Value, CultureInfo.InvariantCulture),
                MaxWidth: int.Parse(match.Groups["maxw"].Value, CultureInfo.InvariantCulture),
                MaxHeight: int.Parse(match.Groups["maxh"].Value, CultureInfo.InvariantCulture),
                MaxFps: double.Parse(match.Groups["maxfps"].Value, CultureInfo.InvariantCulture)));
        }

        return result
            .Distinct()
            .OrderByDescending(x => x.MaxWidth * x.MaxHeight)
            .ThenByDescending(x => x.MaxFps)
            .ToArray();
    }
}
