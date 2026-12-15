using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using CameraGuard.Core.Configuration;


namespace CameraGuard.Recording.FFmpeg;


public enum EncoderKind
{
    HevcQsv,
    HevcNvenc,
    HevcAmf,
    HevcSoftware,
    H264Qsv,
    H264Nvenc,
    H264Amf,
    H264Software
}


public sealed record EncoderChoice(EncoderKind Kind, string FfmpegName, bool HardwareAccelerated)
{
    public IReadOnlyList<string> BuildArguments(RecordingSettings? settings = null)
    {
        var isHevc = Kind is EncoderKind.HevcQsv or EncoderKind.HevcNvenc or EncoderKind.HevcAmf or EncoderKind.HevcSoftware;
        var target = Math.Clamp(
            settings?.VideoBitrateKbps ?? (isHevc ? 1800 : 2500),
            500,
            12000);
        var max = Math.Clamp(
            settings?.VideoMaxBitrateKbps ?? (isHevc ? 2800 : 3500),
            target,
            20000);
        var buffer = Math.Clamp(max * 2, max, 40000);
        var targetArg = $"{target}k";
        var maxArg = $"{max}k";
        var bufferArg = $"{buffer}k";
        var qualityPreset = (settings?.QualityPreset ?? "balanced").Trim().ToLowerInvariant();
        var lowMemory = settings?.LowMemoryMode == true;
        // Se hardware não existir, o objetivo do modo PC fraco é sobreviver em tempo real
        // com o menor conjunto de threads possível; compressão máxima vira prioridade menor.
        var softwareHevcPreset = lowMemory ? "ultrafast" : qualityPreset == "surveillance" ? "veryfast" : "ultrafast";
        var softwareH264Preset = lowMemory ? "ultrafast" : qualityPreset == "surveillance" ? "veryfast" : "superfast";
        var softwareThreads = lowMemory ? "1" : "4";


        if (settings?.AdaptiveRecordingEnabled != true)
        {
            return Kind switch
            {
                EncoderKind.HevcQsv => ["-c:v", "hevc_qsv", "-b:v", targetArg, "-maxrate", maxArg, "-bufsize", bufferArg, "-look_ahead", "0"],
                EncoderKind.HevcNvenc => ["-c:v", "hevc_nvenc", "-preset", "p3", "-rc", "vbr", "-cq", "29", "-b:v", targetArg, "-maxrate", maxArg, "-bufsize", bufferArg],
                EncoderKind.HevcAmf => ["-c:v", "hevc_amf", "-quality", "speed", "-rc", "vbr_peak", "-b:v", targetArg, "-maxrate", maxArg, "-bufsize", bufferArg, "-gops_per_idr", "1", "-header_insertion_mode", "idr"],
                EncoderKind.HevcSoftware => ["-c:v", "libx265", "-preset", softwareHevcPreset, "-b:v", targetArg, "-maxrate", maxArg, "-bufsize", bufferArg, "-threads", softwareThreads],
                EncoderKind.H264Qsv => ["-c:v", "h264_qsv", "-b:v", targetArg, "-maxrate", maxArg, "-bufsize", bufferArg, "-look_ahead", "0"],
                EncoderKind.H264Nvenc => ["-c:v", "h264_nvenc", "-preset", "p3", "-rc", "vbr", "-cq", "28", "-b:v", targetArg, "-maxrate", maxArg, "-bufsize", bufferArg],
                EncoderKind.H264Amf => ["-c:v", "h264_amf", "-quality", "speed", "-rc", "vbr_peak", "-b:v", targetArg, "-maxrate", maxArg, "-bufsize", bufferArg, "-forced_idr", "1", "-bf", "0"],
                _ => ["-c:v", "libx264", "-preset", softwareH264Preset, "-b:v", targetArg, "-maxrate", maxArg, "-bufsize", bufferArg, "-threads", softwareThreads]
            };
        }


        // Modo adaptativo: o filtro reduz redundância visual, mas o encoder continua
        // preso a um orçamento médio e a um teto de segurança. Qualidade variável pode
        // complementar esse orçamento, nunca substituí-lo. Cada conjunto é provado antes.
        var h264Quality = qualityPreset switch { "surveillance" => 31, "economy" => 29, "high" => 24, _ => 27 };
        var hevcQuality = qualityPreset switch { "surveillance" => 33, "economy" => 31, "high" => 26, _ => 29 };
        var q = isHevc ? hevcQuality : h264Quality;
        var threads = settings.LowMemoryMode ? "1" : "4";


        // O modo adaptativo reduz quadros redundantes no filtro, mas o encoder continua
        // obedecendo a um orçamento de bitrate. Não use QVBR/bitrate zero em hardware:
        // alguns drivers tratam esses modos como qualidade praticamente sem limite e podem
        // produzir dezenas de Mbps mesmo com -maxrate configurado.
        return Kind switch
        {
            EncoderKind.HevcQsv => QsvAdaptive("hevc_qsv", targetArg, maxArg, bufferArg, settings.LowMemoryMode),
            EncoderKind.H264Qsv => QsvAdaptive("h264_qsv", targetArg, maxArg, bufferArg, settings.LowMemoryMode),
            EncoderKind.HevcNvenc => ["-c:v", "hevc_nvenc", "-preset", "p3", "-rc", "vbr", "-cq", q.ToString(), "-b:v", targetArg, "-maxrate", maxArg, "-bufsize", bufferArg],
            EncoderKind.H264Nvenc => ["-c:v", "h264_nvenc", "-preset", "p3", "-rc", "vbr", "-cq", q.ToString(), "-b:v", targetArg, "-maxrate", maxArg, "-bufsize", bufferArg],
            EncoderKind.HevcAmf => ["-c:v", "hevc_amf", "-quality", "speed", "-rc", "vbr_peak", "-b:v", targetArg, "-maxrate", maxArg, "-bufsize", bufferArg, "-gops_per_idr", "1", "-header_insertion_mode", "idr"],
            EncoderKind.H264Amf => ["-c:v", "h264_amf", "-quality", "speed", "-rc", "vbr_peak", "-b:v", targetArg, "-maxrate", maxArg, "-bufsize", bufferArg, "-forced_idr", "1", "-bf", "0"],
            EncoderKind.HevcSoftware => ["-c:v", "libx265", "-preset", softwareHevcPreset, "-crf", q.ToString(), "-maxrate", maxArg, "-bufsize", bufferArg, "-threads", threads],
            _ => ["-c:v", "libx264", "-preset", softwareH264Preset, "-crf", q.ToString(), "-maxrate", maxArg, "-bufsize", bufferArg, "-threads", threads]
        };
    }


    private static IReadOnlyList<string> QsvAdaptive(
        string codec,
        string targetArg,
        string maxArg,
        string bufferArg,
        bool lowMemory)
    {
        var args = new List<string>
        {
            "-c:v", codec,
            "-preset", "veryfast",
            "-b:v", targetArg,
            "-maxrate", maxArg,
            "-bufsize", bufferArg,
            "-look_ahead", "0"
        };
        if (lowMemory)
            args.AddRange(["-async_depth", "2"]);
        return args;
    }
}


public sealed record EncoderProbeFailure(string Encoder, string Reason);

public sealed record EncoderSelectionDiagnostics(
    string PreferredCodec,
    string SelectedEncoder,
    bool HardwareAccelerated,
    bool UsedFallbackCodec,
    IReadOnlyList<EncoderProbeFailure> Failures);


public sealed class EncoderSelector
{
    private readonly string _ffmpegPath;
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private readonly ConcurrentDictionary<string, EncoderChoice> _validatedCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _runtimeFailedEncoders = new(StringComparer.OrdinalIgnoreCase);
    private EncoderSelectionDiagnostics? _lastSelection;


    public EncoderSelectionDiagnostics? LastSelection => _lastSelection;


    public EncoderSelector(string ffmpegPath) => _ffmpegPath = ffmpegPath;


    public async Task<EncoderChoice> SelectAsync(
        string preferredCodec,
        CancellationToken cancellationToken = default,
        bool forceReprobe = false,
        RecordingSettings? settings = null)
    {
        var normalizedPreference = NormalizePreference(preferredCodec);
        var cacheKey = BuildCacheKey(normalizedPreference, settings);
        await _probeGate.WaitAsync(cancellationToken);
        try
        {
            if (!forceReprobe && _validatedCache.TryGetValue(cacheKey, out var cached))
            {
                _lastSelection = new EncoderSelectionDiagnostics(
                    normalizedPreference,
                    cached.FfmpegName,
                    cached.HardwareAccelerated,
                    UsedFallbackCodec(normalizedPreference, cached),
                    []);
                return cached;
            }


            var advertised = await ReadEncodersAsync(cancellationToken);
            var candidates = BuildCandidateOrder(normalizedPreference, settings);
            var failures = new List<EncoderProbeFailure>();


            // Encoders que falharam durante uma gravação real são colocados no fim da fila
            // pelo restante da sessão. Eles ainda são testados como último recurso, evitando
            // tanto um loop no mesmo driver quebrado quanto a perda total da gravação quando
            // só existe um encoder disponível.
            var orderedCandidates = candidates
                .OrderBy(candidate => _runtimeFailedEncoders.ContainsKey(candidate.FfmpegName) ? 1 : 0)
                .ToArray();


            foreach (var candidate in orderedCandidates)
            {
                cancellationToken.ThrowIfCancellationRequested();


                if (!advertised.Contains(candidate.FfmpegName))
                {
                    failures.Add(new EncoderProbeFailure(candidate.FfmpegName, "encoder não anunciado pelo FFmpeg"));
                    continue;
                }


                var wasQuarantined = _runtimeFailedEncoders.ContainsKey(candidate.FfmpegName);
                var probe = await ProbeEncoderAsync(candidate, settings, cancellationToken);
                if (probe.Success)
                {
                    _runtimeFailedEncoders.TryRemove(candidate.FfmpegName, out _);
                    _validatedCache[cacheKey] = candidate;
                    _lastSelection = new EncoderSelectionDiagnostics(
                        normalizedPreference,
                        candidate.FfmpegName,
                        candidate.HardwareAccelerated,
                        UsedFallbackCodec(normalizedPreference, candidate),
                        failures.ToArray());
                    return candidate;
                }


                var reason = wasQuarantined
                    ? $"quarentena de runtime; novo probe falhou: {probe.Error}"
                    : probe.Error;
                failures.Add(new EncoderProbeFailure(candidate.FfmpegName, reason));
            }


            var detail = string.Join(" | ", failures.Select(x => $"{x.Encoder}: {x.Reason}"));
            throw new InvalidOperationException($"Nenhum encoder utilizável foi validado. {detail}");
        }
        finally
        {
            _probeGate.Release();
        }
    }


    public void InvalidateCache() => _validatedCache.Clear();


    public void ResetRuntimeFailures() => _runtimeFailedEncoders.Clear();


    public void MarkRuntimeFailure(string? ffmpegName)
    {
        if (string.IsNullOrWhiteSpace(ffmpegName)) return;
        _runtimeFailedEncoders[ffmpegName] = 0;


        foreach (var cached in _validatedCache.ToArray())
        {
            if (string.Equals(cached.Value.FfmpegName, ffmpegName, StringComparison.OrdinalIgnoreCase))
                _validatedCache.TryRemove(cached.Key, out _);
        }
    }


    private static string NormalizePreference(string preferredCodec)
        => preferredCodec.Equals("hevc", StringComparison.OrdinalIgnoreCase) ||
           preferredCodec.Equals("h265", StringComparison.OrdinalIgnoreCase)
            ? "hevc"
            : "h264";


    private static string BuildCacheKey(string normalizedPreference, RecordingSettings? settings)
    {
        if (settings is null) return $"{normalizedPreference}:default";

        var mode = settings.AdaptiveRecordingEnabled ? "adaptive" : "fixed";
        var memory = settings.LowMemoryMode ? "lowmem" : "normal";
        var quality = (settings.QualityPreset ?? "balanced").Trim().ToLowerInvariant();

        // O cache representa uma combinação de argumentos já provada no FFmpeg.
        // Se qualidade/bitrate mudarem, a nova combinação precisa de um novo probe.
        return $"{normalizedPreference}:{mode}:{memory}:{quality}:{settings.VideoBitrateKbps}:{settings.VideoMaxBitrateKbps}";
    }


    private static bool UsedFallbackCodec(string normalizedPreference, EncoderChoice choice)
        => normalizedPreference == "hevc" &&
           choice.Kind is not (EncoderKind.HevcQsv or EncoderKind.HevcNvenc or EncoderKind.HevcAmf or EncoderKind.HevcSoftware);


    private static IReadOnlyList<EncoderChoice> BuildCandidateOrder(string normalizedPreference, RecordingSettings? settings)
    {
        var quality = (settings?.QualityPreset ?? string.Empty).Trim();
        var hardwareFirst = settings?.LowMemoryMode == true ||
            quality.Equals("surveillance", StringComparison.OrdinalIgnoreCase);

        if (normalizedPreference != "hevc")
        {
            return
            [
                new EncoderChoice(EncoderKind.H264Nvenc, "h264_nvenc", true),
                new EncoderChoice(EncoderKind.H264Amf, "h264_amf", true),
                new EncoderChoice(EncoderKind.H264Qsv, "h264_qsv", true),
                new EncoderChoice(EncoderKind.H264Software, "libx264", false)
            ];
        }

        if (hardwareFirst)
        {
            // Em CFTV/PC fraco, qualquer encoder por hardware é preferível a x265 por CPU.
            // Mantemos HEVC como primeira escolha, depois H.264 por hardware; se nenhum
            // hardware validar, x264 ultrafast/1 thread é um fallback mais leve que x265.
            return
            [
                new EncoderChoice(EncoderKind.HevcNvenc, "hevc_nvenc", true),
                new EncoderChoice(EncoderKind.HevcAmf, "hevc_amf", true),
                new EncoderChoice(EncoderKind.HevcQsv, "hevc_qsv", true),
                new EncoderChoice(EncoderKind.H264Nvenc, "h264_nvenc", true),
                new EncoderChoice(EncoderKind.H264Amf, "h264_amf", true),
                new EncoderChoice(EncoderKind.H264Qsv, "h264_qsv", true),
                new EncoderChoice(EncoderKind.H264Software, "libx264", false),
                new EncoderChoice(EncoderKind.HevcSoftware, "libx265", false)
            ];
        }

        // Nos perfis normais, HEVC continua sendo respeitado como codec antes de H.264.
        return
        [
            new EncoderChoice(EncoderKind.HevcNvenc, "hevc_nvenc", true),
            new EncoderChoice(EncoderKind.HevcAmf, "hevc_amf", true),
            new EncoderChoice(EncoderKind.HevcQsv, "hevc_qsv", true),
            new EncoderChoice(EncoderKind.HevcSoftware, "libx265", false),
            new EncoderChoice(EncoderKind.H264Nvenc, "h264_nvenc", true),
            new EncoderChoice(EncoderKind.H264Amf, "h264_amf", true),
            new EncoderChoice(EncoderKind.H264Qsv, "h264_qsv", true),
            new EncoderChoice(EncoderKind.H264Software, "libx264", false)
        ];
    }


    private async Task<HashSet<string>> ReadEncodersAsync(CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-encoders");


        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Não foi possível consultar encoders do FFmpeg.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();


        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            await KillProbeProcessAsync(process);
            await DrainProbeOutputAsync(stdout, stderr);


            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(cancellationToken);


            throw new TimeoutException("Timeout de 8 s ao enumerar encoders do FFmpeg.");
        }


        var text = (await stdout) + "\n" + (await stderr);
        var known = new[] { "hevc_qsv", "hevc_nvenc", "hevc_amf", "libx265", "h264_qsv", "h264_nvenc", "h264_amf", "libx264" };
        return known.Where(name => text.Contains(name, StringComparison.OrdinalIgnoreCase))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }


    private async Task<(bool Success, string Error)> ProbeEncoderAsync(
        EncoderChoice candidate,
        RecordingSettings? settings,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };


        foreach (var arg in new[]
        {
            "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "color=c=black:s=128x72:r=10:d=0.2",
            "-frames:v", "1"
        })
            psi.ArgumentList.Add(arg);


        foreach (var arg in candidate.BuildArguments(settings))
            psi.ArgumentList.Add(arg);


        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("null");
        psi.ArgumentList.Add("-");


        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Não foi possível testar o encoder {candidate.FfmpegName}.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();


        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            await KillProbeProcessAsync(process);
            await DrainProbeOutputAsync(stdout, stderr);


            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(cancellationToken);


            return (false, "timeout no probe do encoder");
        }


        _ = await stdout;
        var errorText = await stderr;
        if (process.ExitCode == 0)
            return (true, "");


        return (false, FirstMeaningfulError(errorText, process.ExitCode));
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


    private static string FirstMeaningfulError(string text, int exitCode)
    {
        var first = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => x.Trim())
                        .FirstOrDefault(x => x.Length > 0);
        if (string.IsNullOrWhiteSpace(first))
            return $"probe falhou com exit code {exitCode}";


        const int max = 220;
        return first.Length <= max ? first : first[..max] + "…";
    }
}