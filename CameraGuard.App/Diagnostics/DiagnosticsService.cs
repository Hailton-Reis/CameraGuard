using System.Diagnostics;
using System.Text;
using CameraGuard.Core.Configuration;
using CameraGuard.Infrastructure.Storage;
using CameraGuard.Recording;
using CameraGuard.Recording.FFmpeg;

namespace CameraGuard.App.Diagnostics;

public sealed class DiagnosticsService
{
    private readonly AppSettings _settings;
    private readonly StorageLayout _storage;
    private readonly DiskPressureService _disk;
    private readonly FfmpegProcessRunner _runner;
    private readonly EncoderSelector _encoderSelector;
    private readonly Func<RecordingStatus> _status;
    private readonly CloudArchiveService? _cloudArchive;

    public DiagnosticsService(
        AppSettings settings,
        StorageLayout storage,
        DiskPressureService disk,
        FfmpegProcessRunner runner,
        EncoderSelector encoderSelector,
        Func<RecordingStatus> status,
        CloudArchiveService? cloudArchive = null)
    {
        _settings = settings;
        _storage = storage;
        _disk = disk;
        _runner = runner;
        _encoderSelector = encoderSelector;
        _status = status;
        _cloudArchive = cloudArchive;
    }

    public async Task<string> CreateSnapshotAsync(string outputDirectory, CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var s = _status();
        var disk = _disk.ReadForPath(_storage.RootDirectory);
        var r = _settings.Recording;
        var encoderDiagnostics = _encoderSelector.LastSelection;
        using var process = Process.GetCurrentProcess();
        using var ffmpegProcess = TryOpenProcess(_runner.ProcessId);
        var appWorkingSet = SafeProcessMetric(process, p => p.WorkingSet64);
        var appPrivate = SafeProcessMetric(process, p => p.PrivateMemorySize64);
        var ffmpegWorkingSet = SafeProcessMetric(ffmpegProcess, p => p.WorkingSet64);
        var ffmpegPrivate = SafeProcessMetric(ffmpegProcess, p => p.PrivateMemorySize64);
        var gcInfo = GC.GetGCMemoryInfo();
        var maxBudgetKbps = r.VideoMaxBitrateKbps + (r.AudioEnabled ? r.AudioBitrateKbps : 0);
        var maxBudgetGiBPerHour = maxBudgetKbps * 1000d / 8d * 3600d / 1024d / 1024d / 1024d;
        var moduleHealthPath = Path.Combine(outputDirectory, "module-health-latest.json");
        var migrationPath = Path.Combine(outputDirectory, "catalog-migration-latest.json");
        var updateChannelPath = Path.Combine(outputDirectory, "update-channel-latest.json");
        var appData = Path.GetDirectoryName(outputDirectory) ?? outputDirectory;
        var stagedUpdatePath = Path.Combine(appData, "updates", "staged-update.json");
        var codeSignReportPath = Path.Combine(AppContext.BaseDirectory, "codesign-report.json");
        var sb = new StringBuilder();
        sb.AppendLine("CameraGuard — diagnóstico");
        sb.AppendLine($"Gerado UTC: {DateTimeOffset.UtcNow:O}");
        sb.AppendLine($"Estado: {s.State}");
        sb.AppendLine($"Sessão: {s.SessionId ?? "—"}");
        sb.AppendLine($"Epoch: {s.EpochNumber}");
        sb.AppendLine($"Câmera: {s.Camera?.FriendlyName ?? "—"}");
        sb.AppendLine($"Microfone: {s.Microphone?.FriendlyName ?? "—"}");
        sb.AppendLine($"FFmpeg PID: {_runner.ProcessId?.ToString() ?? "—"}");
        sb.AppendLine($"Perfil de qualidade: {r.QualityPreset}");
        sb.AppendLine($"Vídeo: {r.Width}x{r.Height} @ teto {r.Fps} FPS");
        sb.AppendLine($"Adaptativo: {r.AdaptiveRecordingEnabled}; perfil movimento: {r.AdaptiveMotionProfile}; piso FPS: {r.AdaptiveMinFps}");
        sb.AppendLine($"Codec preferido: {r.PreferredCodec}");
        sb.AppendLine($"Bitrate alvo/máximo: {r.VideoBitrateKbps}/{r.VideoMaxBitrateKbps} kbps");
        sb.AppendLine($"Áudio: {(r.AudioEnabled ? $"{r.AudioBitrateKbps} kbps / {r.AudioChannels} canal(is)" : "desativado")}");
        sb.AppendLine($"Modo PC fraco: {r.LowMemoryMode}");
        sb.AppendLine($"Encoder selecionado no último probe: {encoderDiagnostics?.SelectedEncoder ?? "—"}");
        sb.AppendLine($"Encoder por hardware: {encoderDiagnostics?.HardwareAccelerated.ToString() ?? "—"}");
        sb.AppendLine($"Fallback de codec: {encoderDiagnostics?.UsedFallbackCodec.ToString() ?? "—"}");
        if (encoderDiagnostics?.Failures.Count > 0)
        {
            sb.AppendLine("Falhas dos probes anteriores:");
            foreach (var failure in encoderDiagnostics.Failures)
                sb.AppendLine($"  - {failure.Encoder}: {failure.Reason}");
        }
        sb.AppendLine($"Orçamento máximo teórico: {maxBudgetGiBPerHour:0.000} GiB/h");
        sb.AppendLine($"RAM CameraGuard (working set): {ToMiB(appWorkingSet):0.0} MiB");
        sb.AppendLine($"RAM CameraGuard privada: {ToMiB(appPrivate):0.0} MiB");
        sb.AppendLine($"RAM FFmpeg (working set): {FormatMiB(ffmpegWorkingSet)}");
        sb.AppendLine($"RAM FFmpeg privada: {FormatMiB(ffmpegPrivate)}");
        sb.AppendLine($"RAM total CameraGuard+FFmpeg (working set): {FormatMiB(AddNullable(appWorkingSet, ffmpegWorkingSet))}");
        sb.AppendLine($"RAM total CameraGuard+FFmpeg privada: {FormatMiB(AddNullable(appPrivate, ffmpegPrivate))}");
        sb.AppendLine($"Heap gerenciado atual: {GC.GetTotalMemory(forceFullCollection: false) / 1024d / 1024d:0.0} MiB");
        sb.AppendLine($"Heap GC reservado/fragmentado: {gcInfo.HeapSizeBytes / 1024d / 1024d:0.0}/{gcInfo.FragmentedBytes / 1024d / 1024d:0.0} MiB");
        sb.AppendLine($"Raiz gravações: {_storage.RootDirectory}");
        sb.AppendLine($"Espaço livre GiB: {disk.FreeGiB:0.00}");
        sb.AppendLine($"Reserva mínima GiB: {_settings.Storage.MinimumFreeSpaceGB}");
        sb.AppendLine($"Modo retenção: {_settings.Storage.RetentionMode}");
        sb.AppendLine($"Limite local GiB: {_settings.Storage.MaxLocalStorageGB}");
        sb.AppendLine($"Buffer local com nuvem GiB: {_settings.Storage.CloudArchiveBufferGB}");
        sb.AppendLine($"Retenção dias: {_settings.Storage.RetentionDays}");
        sb.AppendLine($"Proteção última aula min: {_settings.Storage.ProtectLastClassMinutes}");
        sb.AppendLine($"Backup diário: {(_settings.Storage.BackupEnabled ? "ativado" : "desativado")}");
        sb.AppendLine($"Exigir backup antes de apagar: {_settings.Storage.RequireBackupBeforeDelete}");
        var cloud = _cloudArchive?.Status;
        sb.AppendLine($"Arquivo na nuvem: {(cloud?.Enabled == true ? "ativado" : "desativado")}");
        sb.AppendLine($"Destino do arquivo: {cloud?.ArchiveRoot ?? _settings.Storage.CloudArchiveDirectory}");
        sb.AppendLine($"Fila do arquivo: {cloud?.PendingFiles ?? 0} arquivo(s) / {(cloud?.PendingBytes ?? 0L) / 1024d / 1024d:0.0} MiB");
        sb.AppendLine($"Buffer local atual: {(cloud?.LocalBufferBytes ?? 0L) / 1024d / 1024d:0.0} MiB");
        sb.AppendLine($"Última sincronização do arquivo: {(cloud?.LastSyncUtc?.ToString("O") ?? "—")}");
        sb.AppendLine($"Último arquivo arquivado: {cloud?.LastArchivedFile ?? "—"}");
        if (!string.IsNullOrWhiteSpace(cloud?.LastError))
            sb.AppendLine($"Último erro do arquivo: {cloud!.LastError}");
        sb.AppendLine($"Saúde dos módulos: {(File.Exists(moduleHealthPath) ? $"disponível ({File.GetLastWriteTime(moduleHealthPath):O})" : "ainda não gerada")}");
        sb.AppendLine($"Migrações do catálogo: {(File.Exists(migrationPath) ? $"relatório disponível ({File.GetLastWriteTime(migrationPath):O})" : "relatório ainda não gerado")}");
        sb.AppendLine($"Canal de atualização: {(File.Exists(updateChannelPath) ? $"relatório disponível ({File.GetLastWriteTime(updateChannelPath):O})" : "ainda não verificado")}");
        sb.AppendLine($"Atualização preparada: {(File.Exists(stagedUpdatePath) ? "sim (staging validado)" : "não")}");
        sb.AppendLine($"Code signing da release: {(File.Exists(codeSignReportPath) ? "relatório disponível" : "sem relatório (build interno/legado)")}");
        sb.AppendLine();
        sb.AppendLine("Último stderr do FFmpeg:");
        sb.AppendLine(_runner.RecentErrorOutput);

        var fileName = $"diagnostico-{DateTime.Now:yyyyMMdd-HHmmss}.txt";
        var path = Path.Combine(outputDirectory, fileName);
        await File.WriteAllTextAsync(path, sb.ToString(), ct);

        // Mantém a cópia local de suporte e, quando a pasta base for sincronizada
        // pelo Drive, deixa também uma cópia acessível junto ao projeto.
        try
        {
            var mirrorDirectory = Path.Combine(_storage.RootDirectory, "Diagnosticos");
            Directory.CreateDirectory(mirrorDirectory);
            await File.WriteAllTextAsync(Path.Combine(mirrorDirectory, fileName), sb.ToString(), ct);
        }
        catch
        {
            // Diagnóstico local continua válido mesmo se a raiz estiver offline/sem permissão.
        }

        return path;
    }

    private static Process? TryOpenProcess(int? processId)
    {
        if (processId is null) return null;
        try
        {
            var process = Process.GetProcessById(processId.Value);
            if (process.HasExited)
            {
                process.Dispose();
                return null;
            }
            return process;
        }
        catch { return null; }
    }

    private static long? SafeProcessMetric(Process? process, Func<Process, long> selector)
    {
        if (process is null) return null;
        try
        {
            process.Refresh();
            return selector(process);
        }
        catch { return null; }
    }

    private static long? AddNullable(long? first, long? second)
        => first is null ? second : second is null ? first : first.Value + second.Value;

    private static double ToMiB(long? bytes) => (bytes ?? 0L) / 1024d / 1024d;

    private static string FormatMiB(long? bytes)
        => bytes is null ? "—" : $"{ToMiB(bytes):0.0} MiB";
}
