using CameraGuard.Infrastructure.Catalog;
using CameraGuard.Infrastructure.Diagnostics;
using CameraGuard.Infrastructure.Storage;
using CameraGuard.Recording.Timeline;


namespace CameraGuard.Recording.Recovery;


public sealed record BootRecoveryResult(
    int SessionsRecovered,
    int SessionsDeferred,
    int EpochsRecovered,
    int EpochFailures,
    int FragmentsRecovered,
    int ManifestFailures,
    IReadOnlyCollection<string> DaysRebuilt,
    IReadOnlyCollection<string> FailedEpochs);


/// <summary>
/// Recupera sessões interrompidas sem deixar uma epoch corrompida bloquear as demais.
/// Epochs recuperadas são fechadas individualmente. Se ao menos uma epoch falhar, a
/// sessão permanece aberta para que apenas as pendências sejam tentadas novamente no
/// próximo boot; epochs já finalizadas não entram novamente em GetOpenEpochsAsync.
/// </summary>
public sealed class BootRecoveryService
{
    private readonly CatalogRecoveryRepository _recovery;
    private readonly FragmentCatalogSynchronizer _fragmentSync;
    private readonly IDailyManifestRepair _manifestRepair;
    private readonly StorageLayout _storage;
    private readonly IAppLogger _log;


    public BootRecoveryService(
        CatalogRecoveryRepository recovery,
        FragmentCatalogSynchronizer fragmentSync,
        IDailyManifestRepair manifestRepair,
        StorageLayout storage,
        IAppLogger log)
    {
        _recovery = recovery;
        _fragmentSync = fragmentSync;
        _manifestRepair = manifestRepair;
        _storage = storage;
        _log = log;
    }


    public async Task<BootRecoveryResult> RunAsync(CancellationToken ct = default)
    {
        var sessions = await _recovery.GetAbandonedSessionsAsync(ct);
        var daysNeedingRebuild = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rebuiltDays = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failedEpochs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recoveredSessions = 0;
        var deferredSessions = 0;
        var recoveredEpochs = 0;
        var epochFailures = 0;
        var recoveredFragments = 0;
        var manifestFailures = 0;


        foreach (var session in sessions)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<AbandonedEpochRecord> epochs;
            try
            {
                epochs = await _recovery.GetOpenEpochsAsync(session.Id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                deferredSessions++;
                await _log.ErrorAsync(
                    "boot.recovery.session.enumeration.failed",
                    $"Não foi possível enumerar epochs da sessão {session.Id}; a sessão ficará pendente para o próximo boot.",
                    ex,
                    new { session.Id, session.DayKey },
                    CancellationToken.None);
                continue;
            }


            var sessionHasPendingEpoch = false;
            var sessionRecoveredEpochs = 0;


            foreach (var epoch in epochs)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var dir = _storage.ResolveRelativePath(epoch.RelativePath);
                    var fragments = 0;
                    if (Directory.Exists(dir))
                    {
                        DeleteStaleTempFiles(dir);
                        fragments = await _fragmentSync.SyncCompletedFragmentsAsync(
                            session.Id,
                            epoch.Id,
                            dir,
                            epoch.StartedAtUtc,
                            ct);
                    }


                    // Só fecha a epoch depois que toda a recuperação dela terminou. Se qualquer
                    // etapa acima falhar, ela permanece 'recording' para retry no próximo boot.
                    await _recovery.MarkEpochInterruptedAsync(epoch.Id, DateTimeOffset.UtcNow, ct);
                    recoveredFragments += fragments;
                    recoveredEpochs++;
                    sessionRecoveredEpochs++;
                    daysNeedingRebuild.Add(session.DayKey);


                    await _log.InfoAsync(
                        "boot.recovery.epoch.completed",
                        $"Epoch {epoch.SequenceNo} da sessão {session.Id} recuperada isoladamente.",
                        new
                        {
                            sessionId = session.Id,
                            session.DayKey,
                            epochId = epoch.Id,
                            epoch.SequenceNo,
                            fragmentsRecovered = fragments,
                            directoryExists = Directory.Exists(dir)
                        },
                        ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    sessionHasPendingEpoch = true;
                    epochFailures++;
                    failedEpochs.Add(epoch.Id);
                    await _log.ErrorAsync(
                        "boot.recovery.epoch.failed",
                        $"Falha ao recuperar epoch {epoch.SequenceNo} da sessão {session.Id}; outras epochs continuarão e esta ficará para retry no próximo boot.",
                        ex,
                        new
                        {
                            sessionId = session.Id,
                            session.DayKey,
                            epochId = epoch.Id,
                            epoch.SequenceNo,
                            epoch.RelativePath
                        },
                        CancellationToken.None);
                }
            }


            if (sessionHasPendingEpoch)
            {
                deferredSessions++;
                await _log.WarningAsync(
                    "boot.recovery.session.deferred",
                    $"Sessão {session.Id} ficou parcialmente recuperada; epochs pendentes serão tentadas no próximo boot.",
                    new
                    {
                        session.Id,
                        session.DayKey,
                        totalEpochs = epochs.Count,
                        recoveredEpochs = sessionRecoveredEpochs,
                        pendingEpochs = epochs.Count - sessionRecoveredEpochs
                    },
                    ct);
                continue;
            }


            try
            {
                await _recovery.MarkSessionInterruptedAsync(session.Id, DateTimeOffset.UtcNow, ct);
                await _recovery.RecordBootRecoveryIncidentAsync(
                    session.Id,
                    $"Sessão abandonada recuperada no boot. Epochs={epochs.Count}.",
                    ct);
                recoveredSessions++;
                daysNeedingRebuild.Add(session.DayKey);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                deferredSessions++;
                await _log.ErrorAsync(
                    "boot.recovery.session.finalize.failed",
                    $"Epochs da sessão {session.Id} foram processadas, mas a finalização da sessão falhou; haverá nova tentativa no próximo boot.",
                    ex,
                    new { session.Id, session.DayKey, epochs = epochs.Count },
                    CancellationToken.None);
            }
        }


        foreach (var day in daysNeedingRebuild)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await _manifestRepair.RebuildDayAsync(day, ct);
                rebuiltDays.Add(day);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                manifestFailures++;
                await _log.ErrorAsync(
                    "boot.recovery.manifest.failed",
                    $"Falha ao reconstruir o manifesto diário {day}; os demais dias continuarão sendo processados.",
                    ex,
                    new { day },
                    CancellationToken.None);
            }
        }


        if (sessions.Count > 0)
        {
            var hasFailures = deferredSessions > 0 || epochFailures > 0 || manifestFailures > 0;
            var message =
                $"Recuperação de boot: {recoveredSessions} sessão(ões) concluída(s), {deferredSessions} pendente(s), " +
                $"{recoveredEpochs} epoch(s) recuperada(s), {epochFailures} falha(s) de epoch, " +
                $"{recoveredFragments} fragment(s) sincronizados e {manifestFailures} falha(s) de manifesto.";


            if (hasFailures)
                await _log.WarningAsync("boot.recovery.completed-with-pending", message,
                    new { rebuiltDays, failedEpochs }, ct);
            else
                await _log.WarningAsync("boot.recovery.completed", message,
                    new { rebuiltDays }, ct);
        }


        return new BootRecoveryResult(
            recoveredSessions,
            deferredSessions,
            recoveredEpochs,
            epochFailures,
            recoveredFragments,
            manifestFailures,
            rebuiltDays,
            failedEpochs);
    }


    private static void DeleteStaleTempFiles(string epochDirectory)
    {
        foreach (var path in Directory.EnumerateFiles(epochDirectory, "*.tmp", SearchOption.TopDirectoryOnly))
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}