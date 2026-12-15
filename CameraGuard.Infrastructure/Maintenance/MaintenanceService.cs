using CameraGuard.Core.Configuration;
using CameraGuard.Infrastructure.Diagnostics;
using CameraGuard.Infrastructure.Storage;

namespace CameraGuard.Infrastructure.Maintenance;

public sealed class MaintenanceService : IAsyncDisposable
{
    private readonly RetentionService _retention;
    private readonly EpochGarbageCollector _epochGc;
    private readonly DailyBackupService? _backup;
    private readonly AppSettings _settings;
    private readonly IAppLogger _log;
    private CancellationTokenSource? _cts;
    private Task? _task;

    public MaintenanceService(
        RetentionService retention,
        EpochGarbageCollector epochGc,
        AppSettings settings,
        IAppLogger log,
        DailyBackupService? backup = null)
    {
        _retention = retention;
        _epochGc = epochGc;
        _settings = settings;
        _log = log;
        _backup = backup;
    }

    public void Start(TimeSpan? interval = null, TimeSpan? initialDelay = null)
    {
        if (_task is not null) return;
        _cts = new CancellationTokenSource();
        _task = Task.Run(() => RunAsync(
            interval ?? TimeSpan.FromHours(1),
            initialDelay ?? TimeSpan.Zero,
            _cts.Token));
    }

    public async Task RunOnceAsync(CancellationToken ct = default)
    {
        try
        {
            var backup = _backup is null
                ? new DailyBackupRunResult(0, 0, [])
                : await _backup.RunOnceAsync(ct: ct);
            var retention = await _retention.RunAsync(_settings.Storage, ct);
            var gc = await _epochGc.RunAsync(ct);
            if (backup.ArchivedDays > 0 || retention.DeletedFragments > 0 || gc.PrunedEpochs > 0)
                await _log.InfoAsync("maintenance.completed",
                    $"Manutenção: {backup.ArchivedDays} dia(s) arquivado(s), {retention.DeletedFragments} fragments removidos, {gc.PrunedEpochs} epochs limpas.",
                    new
                    {
                        backup.ArchivedBytes,
                        BackupDays = backup.Days,
                        retention.ReclaimedBytes,
                        RetentionAffectedDays = retention.AffectedDays,
                        GcAffectedDays = gc.AffectedDays
                    },ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await _log.ErrorAsync("maintenance.failed","Falha na manutenção automática.",ex,ct:ct);
        }
    }

    private async Task RunAsync(TimeSpan interval, TimeSpan initialDelay, CancellationToken ct)
    {
        if (initialDelay > TimeSpan.Zero)
            await Task.Delay(initialDelay, ct).ConfigureAwait(false);
        await RunOnceAsync(ct);
        using var timer = new PeriodicTimer(interval);
        try { while (await timer.WaitForNextTickAsync(ct)) await RunOnceAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        if (_task is not null) { try { await _task; } catch { } }
        _cts?.Dispose();
    }
}
