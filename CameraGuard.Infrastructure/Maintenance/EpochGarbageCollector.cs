using CameraGuard.Infrastructure.Catalog;
using CameraGuard.Infrastructure.Diagnostics;
using CameraGuard.Infrastructure.Storage;

namespace CameraGuard.Infrastructure.Maintenance;

public sealed record EpochGcResult(int PrunedEpochs, IReadOnlyCollection<string> AffectedDays);

public sealed class EpochGarbageCollector
{
    private readonly CatalogRecoveryRepository _catalog;
    private readonly StorageLayout _storage;
    private readonly IDailyManifestRepair _manifest;
    private readonly IAppLogger _log;

    public EpochGarbageCollector(CatalogRecoveryRepository catalog, StorageLayout storage, IDailyManifestRepair manifest, IAppLogger log)
    {
        _catalog = catalog;
        _storage = storage;
        _manifest = manifest;
        _log = log;
    }

    public async Task<EpochGcResult> RunAsync(CancellationToken ct = default)
    {
        var candidates = await _catalog.GetPrunableEpochsAsync(ct:ct);
        var pruned = 0;
        var days = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var full = _storage.ResolveRelativePath(candidate.RelativePath);
            var details = "directory-missing";

            if (Directory.Exists(full))
            {
                // Não apagamos recursivamente conteúdo desconhecido. Apenas resíduos do CameraGuard.
                foreach (var file in Directory.EnumerateFiles(full,"*.tmp",SearchOption.TopDirectoryOnly)) SafeDelete(file);
                SafeDelete(Path.Combine(full,"init.mp4"));
                SafeDelete(Path.Combine(full,"epoch.m3u8"));

                // Fragments elegíveis já devem ter sido removidos pela retenção. Se sobrou qualquer arquivo,
                // não removemos a pasta e não marcamos como pruned para permitir investigação/rodada futura.
                if (Directory.EnumerateFileSystemEntries(full).Any())
                {
                    await _log.WarningAsync("maintenance.epoch-gc.skipped",
                        $"Epoch {candidate.Id} possui conteúdo residual desconhecido e não foi removida.",new { full },ct);
                    continue;
                }

                Directory.Delete(full,false);
                details = "init/manifest/temp removed; empty epoch directory deleted";
            }

            await _catalog.MarkEpochPrunedAsync(candidate.Id,details,ct);
            days.Add(candidate.DayKey);
            pruned++;
        }

        foreach (var day in days) await _manifest.RebuildDayAsync(day,ct);
        if (pruned > 0)
            await _log.InfoAsync("maintenance.epoch-gc",$"Garbage collector removeu {pruned} epoch(s) órfã(s).",new { days },ct);

        return new EpochGcResult(pruned,days);
    }

    private static void SafeDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
