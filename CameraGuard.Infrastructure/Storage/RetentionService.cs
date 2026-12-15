using CameraGuard.Core.Configuration;
using CameraGuard.Infrastructure.Catalog;

namespace CameraGuard.Infrastructure.Storage;

public interface IDailyManifestRepair
{
    Task RebuildDayAsync(string dayKey, CancellationToken ct = default);
}

public sealed record RetentionRunResult(int DeletedFragments, long ReclaimedBytes, IReadOnlyCollection<string> AffectedDays);

public sealed class RetentionService
{
    private const long BytesPerGiB = 1024L * 1024L * 1024L;

    private readonly SqliteCatalogRepository _catalog;
    private readonly DiskPressureService _disk;
    private readonly IDailyManifestRepair _manifest;
    private readonly StorageLayout _storage;
    private readonly Func<string, bool>? _canDeleteDay;
    private readonly SemaphoreSlim _runGate = new(1, 1);

    public RetentionService(
        SqliteCatalogRepository catalog,
        DiskPressureService disk,
        IDailyManifestRepair manifest,
        StorageLayout storage,
        Func<string, bool>? canDeleteDay = null)
    {
        _catalog = catalog;
        _disk = disk;
        _manifest = manifest;
        _storage = storage;
        _canDeleteDay = canDeleteDay;
    }

    public async Task<RetentionRunResult> RunAsync(StorageSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await _runGate.WaitAsync(ct);
        try
        {
            return await RunCoreAsync(settings, ct);
        }
        finally
        {
            _runGate.Release();
        }
    }

    // Compatibilidade para callers antigos/diagnósticos. O caminho normal usa StorageSettings.
    public Task<RetentionRunResult> RunAsync(int retentionDays, int minimumFreeSpaceGiB, CancellationToken ct = default)
        => RunAsync(new StorageSettings
        {
            RetentionMode = "days",
            RetentionDays = retentionDays,
            MinimumFreeSpaceGB = minimumFreeSpaceGiB,
            MaxLocalStorageGB = int.MaxValue
        }, ct);

    private async Task<RetentionRunResult> RunCoreAsync(StorageSettings settings, CancellationToken ct)
    {
        var deleted = 0;
        long reclaimed = 0;
        var affectedDays = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mode = NormalizeMode(settings.RetentionMode);

        if (mode == "days")
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Max(1, settings.RetentionDays));
            var ageSafety = 0;
            while (ageSafety++ < 2048)
            {
                var before = deleted;
                (deleted, reclaimed) = await DeleteCandidatesAsync(
                    cutoff,
                    "retention-age",
                    deleted,
                    reclaimed,
                    affectedDays,
                    ct,
                    batchSize: 2048);
                if (deleted == before) break;
            }
        }

        // Quando o arquivo contínuo em nuvem está ativo, o armazenamento local vira
        // buffer. O cap de buffer vale mesmo se a política principal estiver em "dias".
        var cloudBufferActive = settings.CloudArchiveEnabled && settings.RemoveLocalAfterArchive;
        if (mode == "space" || cloudBufferActive)
        {
            var capGiB = mode == "space"
                ? Math.Max(1L, settings.MaxLocalStorageGB)
                : long.MaxValue;
            if (cloudBufferActive)
                capGiB = Math.Min(capGiB, Math.Max(2L, settings.CloudArchiveBufferGB));

            var capBytes = capGiB * BytesPerGiB;
            // Uma árvore de 20+ GB pode conter milhares de fragments. Faça uma única
            // medição completa por rodada; depois desconte os bytes efetivamente removidos
            // em vez de reenumerar toda a árvore após cada dia apagado.
            var localBytes = GetLocalRecordingBytes();
            var safety = 0;
            while (localBytes > capBytes && safety++ < 366)
            {
                var before = deleted;
                var reclaimedBefore = reclaimed;
                (deleted, reclaimed) = await DeleteOldestDayAsync(
                    cloudBufferActive ? "cloud-buffer-cap" : "local-storage-cap",
                    deleted,
                    reclaimed,
                    affectedDays,
                    ct);
                var reclaimedThisPass = Math.Max(0L, reclaimed - reclaimedBefore);
                if (deleted == before || reclaimedThisPass == 0) break;
                localBytes = Math.Max(0L, localBytes - reclaimedThisPass);
            }
        }

        // Reserva de segurança do Windows: independente do modo escolhido pelo usuário.
        var minimumFreeSpaceGiB = Math.Max(1, settings.MinimumFreeSpaceGB);
        var diskSafety = 0;
        while (_disk.IsBelowMinimum(_storage.RootDirectory, minimumFreeSpaceGiB) && diskSafety++ < 366)
        {
            var before = deleted;
            (deleted, reclaimed) = await DeleteOldestDayAsync(
                "disk-pressure",
                deleted,
                reclaimed,
                affectedDays,
                ct);
            if (deleted == before) break;
        }

        foreach (var day in affectedDays)
            await _manifest.RebuildDayAsync(day, ct);

        return new RetentionRunResult(deleted, reclaimed, affectedDays);
    }

    private static string NormalizeMode(string? mode)
        => string.Equals(mode, "days", StringComparison.OrdinalIgnoreCase) ? "days" : "space";

    private long GetLocalRecordingBytes()
    {
        var recordingsRoot = Path.Combine(_storage.RootDirectory, "Gravacoes");
        if (!Directory.Exists(recordingsRoot)) return 0;

        long total = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(recordingsRoot, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(path).Length; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return total;
    }

    private async Task<(int Deleted, long Reclaimed)> DeleteOldestDayAsync(
        string reason,
        int deleted,
        long reclaimed,
        HashSet<string> affectedDays,
        CancellationToken ct)
    {
        // O dia atual nunca entra na rotação. Mesmo que existam sessões encerradas hoje,
        // o CameraGuard preserva o dia em andamento e remove dias antigos primeiro.
        var currentDay = DateTimeOffset.Now.ToString("yyyy-MM-dd");
        string? selectedDay = null;
        const int batchSize = 2048;

        for (var pass = 0; pass < 128; pass++)
        {
            var candidates = await _catalog.GetRetentionCandidatesAsync(null, batchSize, ct);
            if (candidates.Count == 0) break;

            selectedDay ??= candidates.Select(x => x.DayKey)
                .FirstOrDefault(x =>
                    !string.Equals(x, currentDay, StringComparison.OrdinalIgnoreCase) &&
                    CanDeleteDay(x));

            if (string.IsNullOrWhiteSpace(selectedDay)) break;

            var dayCandidates = candidates
                .Where(x => string.Equals(x.DayKey, selectedDay, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (dayCandidates.Length == 0) break;

            var before = deleted;
            foreach (var candidate in dayCandidates)
            {
                ct.ThrowIfCancellationRequested();
                (deleted, reclaimed) = await DeleteCandidateAsync(candidate, reason, deleted, reclaimed, affectedDays, ct);
            }

            if (deleted == before) break;

            // Se vieram menos itens que o batch, não há mais candidatos daquele dia.
            if (candidates.Count < batchSize) break;
        }

        return (deleted, reclaimed);
    }

    private async Task<(int Deleted, long Reclaimed)> DeleteCandidatesAsync(
        DateTimeOffset? beforeUtc,
        string reason,
        int deleted,
        long reclaimed,
        HashSet<string> affectedDays,
        CancellationToken ct,
        int batchSize = 256)
    {
        var candidates = await _catalog.GetRetentionCandidatesAsync(beforeUtc, batchSize, ct);
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            (deleted, reclaimed) = await DeleteCandidateAsync(candidate, reason, deleted, reclaimed, affectedDays, ct);
        }
        return (deleted, reclaimed);
    }

    private async Task<(int Deleted, long Reclaimed)> DeleteCandidateAsync(
        RetentionCandidate candidate,
        string reason,
        int deleted,
        long reclaimed,
        HashSet<string> affectedDays,
        CancellationToken ct)
    {
        if (!CanDeleteDay(candidate.DayKey)) return (deleted, reclaimed);

        var fullPath = _storage.ResolveRelativePath(candidate.RelativePath);
        long bytes = candidate.ByteSize;
        try
        {
            if (File.Exists(fullPath))
            {
                bytes = new FileInfo(fullPath).Length;
                File.Delete(fullPath);
            }

            await _catalog.MarkFragmentDeletedAsync(candidate.FragmentId, reason, bytes, ct);
            affectedDays.Add(candidate.DayKey);
            return (deleted + 1, reclaimed + bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Não marca como apagado quando o filesystem falha; uma rodada futura tentará novamente.
            return (deleted, reclaimed);
        }
    }

    private bool CanDeleteDay(string dayKey)
    {
        try { return _canDeleteDay?.Invoke(dayKey) ?? true; }
        catch { return false; }
    }
}
