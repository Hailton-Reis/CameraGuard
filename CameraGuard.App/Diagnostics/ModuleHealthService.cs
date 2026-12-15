using System.Text.Json;
using System.Text.Json.Serialization;
using CameraGuard.Core.Configuration;
using CameraGuard.Infrastructure.Diagnostics;
using CameraGuard.Infrastructure.Storage;
using CameraGuard.Infrastructure.Updates;




namespace CameraGuard.App.Diagnostics;




public enum ModuleHealthStatus
{
    Pass,
    Warning,
    Fail,
    Skipped
}




public sealed record ModuleHealthCheck(
    string Module,
    ModuleHealthStatus Status,
    string Detail,
    long ElapsedMilliseconds = 0);




public sealed record ModuleHealthReport(
    DateTimeOffset GeneratedAtUtc,
    string Patch,
    IReadOnlyList<ModuleHealthCheck> Checks)
{
    public int PassCount => Checks.Count(x => x.Status == ModuleHealthStatus.Pass);
    public int WarningCount => Checks.Count(x => x.Status == ModuleHealthStatus.Warning);
    public int FailCount => Checks.Count(x => x.Status == ModuleHealthStatus.Fail);
    public int SkippedCount => Checks.Count(x => x.Status == ModuleHealthStatus.Skipped);
    public string OverallStatus => FailCount > 0 ? "FAIL" : WarningCount > 0 ? "WARNING" : "PASS";
}




/// <summary>
/// R016.3: diagnóstico passivo por módulo. Não abre câmera, não inicia gravação e não
/// reencoda mídia. O objetivo é deixar evidência objetiva em disco/Drive para que uma
/// falha possa ser localizada depois sem exigir uma bateria manual de testes isolados.
/// </summary>
public sealed class ModuleHealthService : IAsyncDisposable
{
    private const string CurrentPatch = "R016.13";




    private readonly AppSettings _settings;
    private readonly StorageLayout _storage;
    private readonly DiskPressureService _disk;
    private readonly string _ffmpegPath;
    private readonly string _schemaPath;
    private readonly string _databasePath;
    private readonly string _diagnosticsDirectory;
    private readonly RecordingLibraryService _library;
    private readonly IAppLogger _log;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _loopTask;




    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };




    public ModuleHealthService(
        AppSettings settings,
        StorageLayout storage,
        DiskPressureService disk,
        string ffmpegPath,
        string schemaPath,
        string databasePath,
        string diagnosticsDirectory,
        RecordingLibraryService library,
        IAppLogger log)
    {
        _settings = settings;
        _storage = storage;
        _disk = disk;
        _ffmpegPath = ffmpegPath;
        _schemaPath = schemaPath;
        _databasePath = databasePath;
        _diagnosticsDirectory = diagnosticsDirectory;
        _library = library;
        _log = log;
    }




    public void Start(TimeSpan? interval = null, TimeSpan? initialDelay = null)
    {
        if (_loopTask is not null) return;
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => RunLoopAsync(
            interval ?? TimeSpan.FromHours(1),
            initialDelay ?? TimeSpan.Zero,
            _cts.Token));
    }




    public async Task<ModuleHealthReport> RunOnceAsync(CancellationToken ct = default)
    {
        await _runGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var checks = new List<ModuleHealthCheck>();




            AddTimed(checks, "platform", () =>
                OperatingSystem.IsWindows()
                    ? Pass("platform", $"Windows {Environment.OSVersion.Version}")
                    : Warn("platform", "Execução fora do Windows; captura DirectShow fica para o hardware real."));




            AddTimed(checks, "configuration", () =>
            {
                if (_settings.ConfigVersion < 17)
                    return Fail("configuration", $"ConfigVersion={_settings.ConfigVersion}; esperado >= 17.");
                if (_settings.Recording.Width <= 0 || _settings.Recording.Height <= 0 || _settings.Recording.Fps <= 0)
                    return Fail("configuration", "Resolução/FPS inválidos.");
                if (_settings.Recording.FragmentSeconds < 2 || _settings.Recording.VideoBitrateKbps <= 0 || _settings.Recording.VideoMaxBitrateKbps <= 0)
                    return Fail("configuration", "Parâmetros de gravação/bitrate inválidos.");
                if (_settings.Recording.AdaptiveRecordingEnabled)
                {
                    if (_settings.Recording.AdaptiveMinFps < 1 || _settings.Recording.AdaptiveMinFps > _settings.Recording.Fps)
                        return Fail("configuration", "FPS mínimo adaptativo precisa ficar entre 1 e o FPS máximo.");
                    if (_settings.Recording.AdaptiveKeyframeSeconds < 1 || _settings.Recording.AdaptiveKeyframeSeconds > _settings.Recording.FragmentSeconds)
                        return Fail("configuration", "Keyframe adaptativo precisa ficar dentro da duração do fragmento.");
                    if (_settings.Recording.AdaptiveMotionProfile is not ("conservative" or "balanced" or "economy"))
                        return Fail("configuration", $"Perfil adaptativo inválido: {_settings.Recording.AdaptiveMotionProfile}.");
                }
                var adaptive = _settings.Recording.AdaptiveRecordingEnabled
                    ? $"adaptativo {_settings.Recording.AdaptiveMinFps}-{_settings.Recording.Fps}fps/{_settings.Recording.AdaptiveMotionProfile}; lowMemory={_settings.Recording.LowMemoryMode}"
                    : "modo legado";
                return Pass("configuration", $"config v{_settings.ConfigVersion}; {_settings.Recording.Width}x{_settings.Recording.Height}; {adaptive}; fragmentos {_settings.Recording.FragmentSeconds}s.");
            });




            AddTimed(checks, "ffmpeg", () =>
                File.Exists(_ffmpegPath)
                    ? Pass("ffmpeg", _ffmpegPath)
                    : Fail("ffmpeg", $"ffmpeg.exe ausente: {_ffmpegPath}"));




            AddTimed(checks, "sqlite-schema", () =>
                File.Exists(_schemaPath)
                    ? Pass("sqlite-schema", Path.GetFileName(_schemaPath))
                    : Fail("sqlite-schema", $"Schema ausente: {_schemaPath}"));




            AddTimed(checks, "catalog", () =>
            {
                if (!File.Exists(_databasePath))
                    return Fail("catalog", $"Banco não encontrado após inicialização: {_databasePath}");
                try
                {
                    using var stream = new FileStream(_databasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    return Pass("catalog", $"catalog.db acessível; {stream.Length / 1024d:0.0} KiB.");
                }
                catch (Exception ex)
                {
                    return Fail("catalog", $"catalog.db inacessível: {ex.Message}");
                }
            });




            checks.Add(CheckCatalogMigrationState());
            checks.Add(CheckStorageRootMigrationState());
            checks.Add(CheckUpdateChannelConfiguration());
            checks.Add(CheckCodeSigningState());
            checks.Add(await CheckStorageAsync(ct).ConfigureAwait(false));
            AddTimed(checks, "retention", CheckRetention);
            checks.Add(await CheckDiagnosticsDirectoryAsync(ct).ConfigureAwait(false));
            checks.Add(CheckPlaybackLibrary());
            checks.Add(await CheckBackupAsync(ct).ConfigureAwait(false));




            var report = new ModuleHealthReport(DateTimeOffset.UtcNow, CurrentPatch, checks);
            await SaveReportAsync(report, ct).ConfigureAwait(false);
            await LogReportAsync(report, ct).ConfigureAwait(false);
            return report;
        }
        finally
        {
            _runGate.Release();
        }
    }




    private async Task RunLoopAsync(TimeSpan interval, TimeSpan initialDelay, CancellationToken ct)
    {
        if (initialDelay > TimeSpan.Zero)
            await Task.Delay(initialDelay, ct).ConfigureAwait(false);
        await RunSafeAsync(ct).ConfigureAwait(false);
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                await RunSafeAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }




    private async Task RunSafeAsync(CancellationToken ct)
    {
        try
        {
            await RunOnceAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await _log.ErrorAsync(
                "module.health.crashed",
                "A varredura automática de saúde dos módulos falhou.",
                ex,
                ct: CancellationToken.None).ConfigureAwait(false);
        }
    }




    private ModuleHealthCheck CheckCatalogMigrationState()
    {
        var started = Environment.TickCount64;
        try
        {
            var path = Path.Combine(_diagnosticsDirectory, "catalog-migration-latest.json");
            if (!File.Exists(path))
                return new ModuleHealthCheck("catalog-migration", ModuleHealthStatus.Warning,
                    "Relatório de migration ainda não foi gerado.", Environment.TickCount64 - started);




            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var status = root.TryGetProperty("status", out var statusNode) ? statusNode.GetString() : null;
            var current = root.TryGetProperty("currentVersion", out var currentNode) && currentNode.TryGetInt32(out var currentValue)
                ? currentValue : -1;
            var supported = root.TryGetProperty("supportedVersion", out var supportedNode) && supportedNode.TryGetInt32(out var supportedValue)
                ? supportedValue : -1;




            if (!string.Equals(status, "PASS", StringComparison.OrdinalIgnoreCase))
                return new ModuleHealthCheck("catalog-migration", ModuleHealthStatus.Fail,
                    $"Último relatório de migration está em {status ?? "estado desconhecido"}.", Environment.TickCount64 - started);
            if (current < 1 || supported < 1 || current > supported)
                return new ModuleHealthCheck("catalog-migration", ModuleHealthStatus.Fail,
                    $"Versão de schema incoerente: atual={current}, suportada={supported}.", Environment.TickCount64 - started);




            return new ModuleHealthCheck("catalog-migration", ModuleHealthStatus.Pass,
                $"schema v{current}; build suporta até v{supported}.", Environment.TickCount64 - started);
        }
        catch (Exception ex)
        {
            return new ModuleHealthCheck("catalog-migration", ModuleHealthStatus.Fail,
                ex.Message, Environment.TickCount64 - started);
        }
    }




    private ModuleHealthCheck CheckStorageRootMigrationState()
    {
        var started = Environment.TickCount64;
        try
        {
            var appData = Path.GetDirectoryName(_diagnosticsDirectory) ?? _diagnosticsDirectory;
            var requestPath = Path.Combine(appData, "storage-root-migration-request.json");
            var reportPath = Path.Combine(_diagnosticsDirectory, "storage-root-migration-latest.json");




            if (File.Exists(requestPath))
                return new ModuleHealthCheck("storage-root-migration", ModuleHealthStatus.Warning,
                    "Mudança da pasta base agendada; será processada no próximo início.", Environment.TickCount64 - started);




            if (!File.Exists(reportPath))
                return new ModuleHealthCheck("storage-root-migration", ModuleHealthStatus.Skipped,
                    "Nenhuma migração de pasta base foi executada ainda.", Environment.TickCount64 - started);




            using var document = JsonDocument.Parse(File.ReadAllText(reportPath));
            var root = document.RootElement;
            var status = root.TryGetProperty("status", out var statusNode) ? statusNode.GetString() : null;
            var cleanupPending = root.TryGetProperty("sourceCleanupPending", out var cleanupNode) && cleanupNode.ValueKind == JsonValueKind.True;
            var target = root.TryGetProperty("targetRoot", out var targetNode) ? targetNode.GetString() : null;




            if (!string.Equals(status, "PASS", StringComparison.OrdinalIgnoreCase))
                return new ModuleHealthCheck("storage-root-migration", ModuleHealthStatus.Fail,
                    $"Última migração da pasta base está em {status ?? "estado desconhecido"}.", Environment.TickCount64 - started);




            if (cleanupPending)
                return new ModuleHealthCheck("storage-root-migration", ModuleHealthStatus.Warning,
                    $"Nova raiz confirmada ({target ?? "destino"}), mas a limpeza da cópia antiga ficou pendente.", Environment.TickCount64 - started);




            return new ModuleHealthCheck("storage-root-migration", ModuleHealthStatus.Pass,
                $"Última migração concluída; raiz confirmada={target ?? _storage.RootDirectory}.", Environment.TickCount64 - started);
        }
        catch (Exception ex)
        {
            return new ModuleHealthCheck("storage-root-migration", ModuleHealthStatus.Fail,
                ex.Message, Environment.TickCount64 - started);
        }
    }




    private ModuleHealthCheck CheckUpdateChannelConfiguration()
    {
        var started = Environment.TickCount64;
        try
        {
            var api = UpdateChannelService.DefaultGitHubReleaseApi;
            if (!Uri.TryCreate(api, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(uri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase) ||
                !string.IsNullOrEmpty(uri.UserInfo))
                return new ModuleHealthCheck(
                    "update-channel", ModuleHealthStatus.Fail,
                    "Endpoint de atualização do GitHub inválido.",
                    Environment.TickCount64 - started);

            return new ModuleHealthCheck(
                "update-channel", ModuleHealthStatus.Pass,
                "GitHub Releases API configurada; versão e asset oficial serão conferidos e o digest SHA-256 do GitHub será validado antes da instalação.",
                Environment.TickCount64 - started);
        }
        catch (Exception ex)
        {
            return new ModuleHealthCheck(
                "update-channel", ModuleHealthStatus.Fail, ex.Message,
                Environment.TickCount64 - started);
        }
    }

    private ModuleHealthCheck CheckCodeSigningState()
    {
        var started = Environment.TickCount64;
        try
        {
            var reportPath = Path.Combine(AppContext.BaseDirectory, "codesign-report.json");
            var required = string.Equals(
                Environment.GetEnvironmentVariable("CAMERAGUARD_REQUIRE_CODESIGN"),
                "1",
                StringComparison.OrdinalIgnoreCase);




            if (!File.Exists(reportPath))
                return new ModuleHealthCheck(
                    "code-signing",
                    required ? ModuleHealthStatus.Fail : ModuleHealthStatus.Skipped,
                    required
                        ? "Code signing obrigatório, mas codesign-report.json não existe na release."
                        : "Build sem relatório Authenticode; aceitável apenas para desenvolvimento interno.",
                    Environment.TickCount64 - started);




            using var doc = JsonDocument.Parse(File.ReadAllText(reportPath));
            var root = doc.RootElement;
            var status = root.TryGetProperty("status", out var statusElement) &&
                         statusElement.ValueKind == JsonValueKind.String
                ? statusElement.GetString()
                : null;




            if (string.Equals(status, "SIGNED", StringComparison.OrdinalIgnoreCase))
                return new ModuleHealthCheck(
                    "code-signing",
                    ModuleHealthStatus.Pass,
                    "Release marcada como SIGNED; assinatura Authenticode foi validada no pipeline antes do manifesto de release.",
                    Environment.TickCount64 - started);




            if (string.Equals(status, "SKIPPED", StringComparison.OrdinalIgnoreCase))
                return new ModuleHealthCheck(
                    "code-signing",
                    required ? ModuleHealthStatus.Fail : ModuleHealthStatus.Warning,
                    required
                        ? "Code signing obrigatório, mas a release foi gerada como SKIPPED."
                        : "Release interna sem Authenticode; não usar para distribuição pública.",
                    Environment.TickCount64 - started);




            return new ModuleHealthCheck(
                "code-signing",
                ModuleHealthStatus.Fail,
                $"Estado de code signing inválido: {status ?? "ausente"}.",
                Environment.TickCount64 - started);
        }
        catch (Exception ex)
        {
            return new ModuleHealthCheck(
                "code-signing", ModuleHealthStatus.Fail, ex.Message,
                Environment.TickCount64 - started);
        }
    }




    private async Task<ModuleHealthCheck> CheckStorageAsync(CancellationToken ct)
    {
        var started = Environment.TickCount64;
        try
        {
            Directory.CreateDirectory(_storage.RootDirectory);
            var probe = Path.Combine(_storage.RootDirectory, $".cameraguard-module-health-{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllTextAsync(probe, "ok", ct).ConfigureAwait(false);
            }
            finally
            {
                try { if (File.Exists(probe)) File.Delete(probe); } catch { }
            }




            var disk = _disk.ReadForPath(_storage.RootDirectory);
            var elapsed = Environment.TickCount64 - started;
            if (disk.FreeGiB < _settings.Storage.MinimumFreeSpaceGB)
                return new ModuleHealthCheck("storage", ModuleHealthStatus.Warning,
                    $"Escrita OK, mas só {disk.FreeGiB:0.0} GiB livres; reserva={_settings.Storage.MinimumFreeSpaceGB} GiB.", elapsed);




            return new ModuleHealthCheck("storage", ModuleHealthStatus.Pass,
                $"Escrita OK; {disk.FreeGiB:0.0} GiB livres; raiz={_storage.RootDirectory}", elapsed);
        }
        catch (Exception ex)
        {
            return new ModuleHealthCheck("storage", ModuleHealthStatus.Fail, ex.Message, Environment.TickCount64 - started);
        }
    }




    private ModuleHealthCheck CheckRetention()
    {
        var mode = string.Equals(_settings.Storage.RetentionMode, "days", StringComparison.OrdinalIgnoreCase) ? "days" :
                   string.Equals(_settings.Storage.RetentionMode, "space", StringComparison.OrdinalIgnoreCase) ? "space" : null;
        if (mode is null)
            return Fail("retention", $"Modo inválido: {_settings.Storage.RetentionMode}");
        if (_settings.Storage.MinimumFreeSpaceGB < 1)
            return Fail("retention", "Reserva mínima livre deve ser >= 1 GiB.");
        if (mode == "space" && _settings.Storage.MaxLocalStorageGB < 2)
            return Fail("retention", "Limite local por espaço deve ser >= 2 GiB.");
        if (mode == "days" && _settings.Storage.RetentionDays < 1)
            return Fail("retention", "Retenção por dias deve ser >= 1 dia.");




        return Pass("retention",
            mode == "space"
                ? $"por espaço: {_settings.Storage.MaxLocalStorageGB} GiB; reserva {_settings.Storage.MinimumFreeSpaceGB} GiB"
                : $"por dias: {_settings.Storage.RetentionDays} dias; reserva {_settings.Storage.MinimumFreeSpaceGB} GiB");
    }




    private async Task<ModuleHealthCheck> CheckDiagnosticsDirectoryAsync(CancellationToken ct)
    {
        var started = Environment.TickCount64;
        try
        {
            Directory.CreateDirectory(_diagnosticsDirectory);
            var probe = Path.Combine(_diagnosticsDirectory, $".health-write-{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllTextAsync(probe, "ok", ct).ConfigureAwait(false);
            }
            finally
            {
                try { if (File.Exists(probe)) File.Delete(probe); } catch { }
            }
            return new ModuleHealthCheck("diagnostics", ModuleHealthStatus.Pass,
                $"Diretório gravável: {_diagnosticsDirectory}", Environment.TickCount64 - started);
        }
        catch (Exception ex)
        {
            return new ModuleHealthCheck("diagnostics", ModuleHealthStatus.Fail, ex.Message, Environment.TickCount64 - started);
        }
    }




    private ModuleHealthCheck CheckPlaybackLibrary()
    {
        var started = Environment.TickCount64;
        try
        {
            var days = _library.ListDays();
            if (days.Count == 0)
                return new ModuleHealthCheck("playback-library", ModuleHealthStatus.Skipped,
                    "Nenhum dia gravado disponível ainda; player será validado automaticamente quando houver mídia.", Environment.TickCount64 - started);




            var playable = days.Count(x => x.Duration > TimeSpan.Zero && x.FragmentCount > 0);
            if (playable == 0)
                return new ModuleHealthCheck("playback-library", ModuleHealthStatus.Fail,
                    $"{days.Count} dia(s) encontrados, mas nenhum com duração/fragments reproduzíveis.", Environment.TickCount64 - started);




            return new ModuleHealthCheck("playback-library", ModuleHealthStatus.Pass,
                $"{playable}/{days.Count} dia(s) com timeline/fragments reproduzíveis.", Environment.TickCount64 - started);
        }
        catch (Exception ex)
        {
            return new ModuleHealthCheck("playback-library", ModuleHealthStatus.Fail, ex.Message, Environment.TickCount64 - started);
        }
    }




    private async Task<ModuleHealthCheck> CheckBackupAsync(CancellationToken ct)
    {
        var started = Environment.TickCount64;
        if (!_settings.Storage.BackupEnabled)
            return new ModuleHealthCheck("backup", ModuleHealthStatus.Skipped,
                "Backup diário desativado pelo usuário.", Environment.TickCount64 - started);




        if (string.IsNullOrWhiteSpace(_settings.Storage.BackupDirectory))
            return new ModuleHealthCheck("backup", ModuleHealthStatus.Fail,
                "Backup habilitado, mas a pasta de backup não foi definida.", Environment.TickCount64 - started);




        try
        {
            Directory.CreateDirectory(_settings.Storage.BackupDirectory);
            var probe = Path.Combine(_settings.Storage.BackupDirectory, $".cameraguard-backup-health-{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllTextAsync(probe, "ok", ct).ConfigureAwait(false);
            }
            finally
            {
                try { if (File.Exists(probe)) File.Delete(probe); } catch { }
            }




            return new ModuleHealthCheck("backup", ModuleHealthStatus.Pass,
                $"Destino gravável; proteção antes de apagar={_settings.Storage.RequireBackupBeforeDelete}.", Environment.TickCount64 - started);
        }
        catch (Exception ex)
        {
            return new ModuleHealthCheck("backup", ModuleHealthStatus.Fail,
                $"Destino indisponível: {ex.Message}", Environment.TickCount64 - started);
        }
    }




    private async Task SaveReportAsync(ModuleHealthReport report, CancellationToken ct)
    {
        Directory.CreateDirectory(_diagnosticsDirectory);
        var json = JsonSerializer.Serialize(report, JsonOptions);
        var latest = Path.Combine(_diagnosticsDirectory, "module-health-latest.json");
        await WriteAtomicAsync(latest, json, ct).ConfigureAwait(false);




        if (report.FailCount > 0 || report.WarningCount > 0)
        {
            var history = Path.Combine(_diagnosticsDirectory, $"module-health-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            await File.WriteAllTextAsync(history, json, ct).ConfigureAwait(false);
        }




        if (_settings.Storage.BackupEnabled && !string.IsNullOrWhiteSpace(_settings.Storage.BackupDirectory))
        {
            try
            {
                var mirror = Path.Combine(_settings.Storage.BackupDirectory, "CameraGuard", "Diagnostics");
                Directory.CreateDirectory(mirror);
                await WriteAtomicAsync(Path.Combine(mirror, "module-health-latest.json"), json, ct).ConfigureAwait(false);
                if (report.FailCount > 0)
                    await File.WriteAllTextAsync(Path.Combine(mirror, $"module-health-FAIL-{DateTime.Now:yyyyMMdd-HHmmss}.json"), json, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await _log.WarningAsync("module.health.mirror.failed",
                    "Não foi possível espelhar o diagnóstico de módulos para a pasta de backup.",
                    new { ex.Message }, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }




    private async Task LogReportAsync(ModuleHealthReport report, CancellationToken ct)
    {
        foreach (var check in report.Checks.Where(x => x.Status is ModuleHealthStatus.Warning or ModuleHealthStatus.Fail))
        {
            if (check.Status == ModuleHealthStatus.Fail)
            {
                await _log.ErrorAsync(
                    "module.health.failed",
                    $"Módulo {check.Module} falhou: {check.Detail}",
                    data: new { check.Module, status = check.Status.ToString(), check.ElapsedMilliseconds },
                    ct: ct).ConfigureAwait(false);
            }
            else
            {
                await _log.WarningAsync(
                    "module.health.warning",
                    $"Módulo {check.Module} requer atenção: {check.Detail}",
                    new { check.Module, status = check.Status.ToString(), check.ElapsedMilliseconds },
                    ct).ConfigureAwait(false);
            }
        }




        await _log.InfoAsync(
            "module.health.completed",
            $"Saúde dos módulos: {report.OverallStatus}.",
            new { report.Patch, report.PassCount, report.WarningCount, report.FailCount, report.SkippedCount },
            ct).ConfigureAwait(false);
    }




    private static async Task WriteAtomicAsync(string path, string content, CancellationToken ct)
    {
        var partial = path + ".partial";
        await File.WriteAllTextAsync(partial, content, ct).ConfigureAwait(false);
        File.Move(partial, path, overwrite: true);
    }




    private static void AddTimed(List<ModuleHealthCheck> checks, string module, Func<ModuleHealthCheck> factory)
    {
        var started = Environment.TickCount64;
        try
        {
            var result = factory();
            checks.Add(result with { ElapsedMilliseconds = Environment.TickCount64 - started });
        }
        catch (Exception ex)
        {
            checks.Add(new ModuleHealthCheck(module, ModuleHealthStatus.Fail, ex.Message, Environment.TickCount64 - started));
        }
    }




    private static ModuleHealthCheck Pass(string module, string detail) => new(module, ModuleHealthStatus.Pass, detail);
    private static ModuleHealthCheck Warn(string module, string detail) => new(module, ModuleHealthStatus.Warning, detail);
    private static ModuleHealthCheck Fail(string module, string detail) => new(module, ModuleHealthStatus.Fail, detail);




    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        if (_loopTask is not null)
        {
            try { await _loopTask.ConfigureAwait(false); }
            catch { }
        }
        _cts?.Dispose();
        _runGate.Dispose();
    }
}