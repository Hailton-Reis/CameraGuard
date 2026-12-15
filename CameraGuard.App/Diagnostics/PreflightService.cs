using System.Diagnostics;
using System.Text;
using CameraGuard.Core.Configuration;
using CameraGuard.Infrastructure.Diagnostics;
using CameraGuard.Infrastructure.Storage;
using CameraGuard.Recording.Devices;
using CameraGuard.Recording.FFmpeg;


namespace CameraGuard.App.Diagnostics;


public enum PreflightCheckStatus { Pass, Warning, Fail }


public sealed record PreflightCheck(string Name, PreflightCheckStatus Status, string Detail);


public sealed record PreflightReport(DateTimeOffset GeneratedAtUtc, IReadOnlyList<PreflightCheck> Checks)
{
    public bool HasFailures => Checks.Any(x => x.Status == PreflightCheckStatus.Fail);
    public int PassCount => Checks.Count(x => x.Status == PreflightCheckStatus.Pass);
    public int WarningCount => Checks.Count(x => x.Status == PreflightCheckStatus.Warning);
    public int FailCount => Checks.Count(x => x.Status == PreflightCheckStatus.Fail);
}


public sealed class PreflightService
{
    private readonly string _ffmpegPath;
    private readonly string _schemaPath;
    private readonly AppSettings _settings;
    private readonly StorageLayout _storage;
    private readonly DiskPressureService _disk;
    private readonly FfmpegDeviceDiscovery _discovery;
    private readonly DeviceSelectionService _selection;
    private readonly DeviceCapabilitiesProbe _capabilities;
    private readonly EncoderSelector _encoderSelector;
    private readonly IAppLogger _log;


    public PreflightService(
        string ffmpegPath,
        string schemaPath,
        AppSettings settings,
        StorageLayout storage,
        DiskPressureService disk,
        FfmpegDeviceDiscovery discovery,
        DeviceSelectionService selection,
        DeviceCapabilitiesProbe capabilities,
        EncoderSelector encoderSelector,
        IAppLogger log)
    {
        _ffmpegPath = ffmpegPath;
        _schemaPath = schemaPath;
        _settings = settings;
        _storage = storage;
        _disk = disk;
        _discovery = discovery;
        _selection = selection;
        _capabilities = capabilities;
        _encoderSelector = encoderSelector;
        _log = log;
    }


    public async Task<PreflightReport> RunAsync(bool probeCameraCapabilities, CancellationToken ct = default)
    {
        var checks = new List<PreflightCheck>();


        checks.Add(OperatingSystem.IsWindows()
            ? Pass("Windows", $"{Environment.OSVersion}")
            : Warn("Windows", "Este teste está rodando fora do Windows; DirectShow não pode ser validado aqui."));


        checks.Add(File.Exists(_schemaPath)
            ? Pass("Schema SQLite", Path.GetFileName(_schemaPath))
            : Fail("Schema SQLite", $"Arquivo ausente: {_schemaPath}"));


        if (File.Exists(_ffmpegPath))
        {
            checks.Add(Pass("FFmpeg", _ffmpegPath));
            var version = await RunProcessAsync(_ffmpegPath, ["-hide_banner", "-version"], ct);
            checks.Add(version.ExitCode == 0
                ? Pass("FFmpeg executável", FirstMeaningfulLine(version.Output))
                : Fail("FFmpeg executável", version.Output));


            var filters = await RunProcessAsync(_ffmpegPath, ["-hide_banner", "-filters"], ct);
            var hasDrawText = filters.Output.Contains("drawtext", StringComparison.OrdinalIgnoreCase);
            checks.Add(hasDrawText
                ? Pass("Filtro drawtext", "Marca d'água de data/hora disponível.")
                : _settings.Recording.TimestampOverlay
                    ? Fail("Filtro drawtext", "O FFmpeg empacotado não anuncia o filtro drawtext, mas o timestamp está habilitado.")
                    : Warn("Filtro drawtext", "Filtro ausente, porém o timestamp está desabilitado."));
        }
        else
        {
            checks.Add(Fail("FFmpeg", $"Arquivo ausente: {_ffmpegPath}"));
        }


        try
        {
            Directory.CreateDirectory(_storage.RootDirectory);
            var probe = Path.Combine(_storage.RootDirectory, $".cameraguard-write-test-{Guid.NewGuid():N}.tmp");
            await File.WriteAllTextAsync(probe, "ok", ct);
            File.Delete(probe);
            checks.Add(Pass("Pasta de gravações", $"Leitura/escrita OK: {_storage.RootDirectory}"));


            var disk = _disk.ReadForPath(_storage.RootDirectory);
            checks.Add(disk.FreeGiB >= _settings.Storage.MinimumFreeSpaceGB
                ? Pass("Espaço livre", $"{disk.FreeGiB:0.0} GiB livres")
                : Warn("Espaço livre", $"{disk.FreeGiB:0.0} GiB livres; reserva configurada: {_settings.Storage.MinimumFreeSpaceGB} GiB."));
        }
        catch (Exception ex)
        {
            checks.Add(Fail("Pasta de gravações", ex.Message));
        }


        if (_settings.Recording.TimestampOverlay && OperatingSystem.IsWindows())
        {
            var font = @"C:\Windows\Fonts\arial.ttf";
            checks.Add(File.Exists(font)
                ? Pass("Fonte do timestamp", font)
                : Warn("Fonte do timestamp", $"Fonte não encontrada: {font}. Será necessário fallback de fonte."));
        }


        if (File.Exists(_ffmpegPath) && OperatingSystem.IsWindows())
        {
            try
            {
                var devices = await _discovery.DiscoverAsync(ct);
                var cameras = devices.Where(x => x.Kind == CaptureDeviceKind.Camera).ToArray();
                var microphones = devices.Where(x => x.Kind == CaptureDeviceKind.Microphone).ToArray();
                checks.Add(cameras.Length > 0
                    ? Pass("Câmeras DirectShow", $"{cameras.Length} detectada(s): {string.Join(", ", cameras.Select(x => x.FriendlyName))}")
                    : Fail("Câmeras DirectShow", "Nenhuma câmera detectada."));
                checks.Add(microphones.Length > 0
                    ? Pass("Microfones DirectShow", $"{microphones.Length} detectado(s): {string.Join(", ", microphones.Select(x => x.FriendlyName))}")
                    : Warn("Microfones DirectShow", "Nenhum microfone detectado. O vídeo pode continuar sem áudio."));


                // O preflight deve provar que o encoder realmente consegue abrir uma sessão curta,
                // e não apenas confiar que ele aparece na lista `ffmpeg -encoders`.
                _encoderSelector.ResetRuntimeFailures();
                var encoder = await _encoderSelector.SelectAsync(
                    _settings.Recording.PreferredCodec,
                    ct,
                    forceReprobe: true,
                    settings: _settings.Recording);
                checks.Add(Pass("Encoder", $"{encoder.FfmpegName} ({(encoder.HardwareAccelerated ? "hardware" : "software")}) validado por probe de encode curto."));


                if (probeCameraCapabilities && cameras.Length > 0)
                {
                    var selected = _selection.Select(_settings, devices);
                    var cameraToProbe = selected.Camera ?? cameras[0];
                    var caps = await _capabilities.ProbeVideoAsync(cameraToProbe, ct);
                    checks.Add(caps.VideoModes.Count > 0
                        ? Pass("Modos da câmera", $"{caps.VideoModes.Count} modo(s) anunciados pela câmera selecionada {cameraToProbe.FriendlyName}.")
                        : Warn("Modos da câmera", $"A câmera selecionada {cameraToProbe.FriendlyName} foi detectada, mas nenhum modo de captura foi interpretado."));
                }
            }
            catch (Exception ex)
            {
                checks.Add(Fail("DirectShow/encoder", ex.Message));
            }
        }


        var report = new PreflightReport(DateTimeOffset.UtcNow, checks);
        await _log.InfoAsync("preflight.completed", "Pré-validação concluída.", new { report.PassCount, report.WarningCount, report.FailCount }, ct);
        return report;
    }


    public async Task<string> SaveReportAsync(PreflightReport report, string outputDirectory, CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var path = Path.Combine(outputDirectory, $"preflight-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        var sb = new StringBuilder();
        sb.AppendLine("CameraGuard — pré-validação do sistema");
        sb.AppendLine($"Gerado UTC: {report.GeneratedAtUtc:O}");
        sb.AppendLine($"PASS={report.PassCount} WARNING={report.WarningCount} FAIL={report.FailCount}");
        sb.AppendLine();
        foreach (var c in report.Checks)
            sb.AppendLine($"[{c.Status.ToString().ToUpperInvariant()}] {c.Name}: {c.Detail}");
        await File.WriteAllTextAsync(path, sb.ToString(), ct);
        return path;
    }


    private static PreflightCheck Pass(string name, string detail) => new(name, PreflightCheckStatus.Pass, detail);
    private static PreflightCheck Warn(string name, string detail) => new(name, PreflightCheckStatus.Warning, detail);
    private static PreflightCheck Fail(string name, string detail) => new(name, PreflightCheckStatus.Fail, detail);


    private static string FirstMeaningfulLine(string text)
        => text.Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "OK";


    private static async Task<(int ExitCode, string Output)> RunProcessAsync(string path, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);


        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Não foi possível iniciar {path}.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();


        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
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
            catch { }


            if (ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);


            throw new TimeoutException($"Timeout de 12 s ao executar {Path.GetFileName(path)}.");
        }


        var output = (await stdout) + Environment.NewLine + (await stderr);
        return (process.ExitCode, output);
    }
}