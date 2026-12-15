namespace CameraGuard.Recording.Timeline;

public sealed record DayRolloverEvent(DateOnly PreviousDay, DateOnly NewDay, DateTimeOffset OccurredAt);

public sealed class DayRolloverService : IAsyncDisposable
{
    private readonly TimeProvider _timeProvider;
    private readonly TimeZoneInfo _timeZone;
    private PeriodicTimer? _timer;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private DateOnly _currentDay;

    public event Func<DayRolloverEvent, Task>? DayChanged;

    public DayRolloverService(TimeZoneInfo? timeZone = null, TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _timeZone = timeZone ?? TimeZoneInfo.Local;
        _currentDay = GetLocalDay();
    }

    public void Start(TimeSpan? pollInterval = null)
    {
        if (_timer is not null) return;
        _cts = new CancellationTokenSource();
        _timer = new PeriodicTimer(pollInterval ?? TimeSpan.FromSeconds(2));
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    public async Task CheckNowAsync()
    {
        var nowDay = GetLocalDay();
        if (nowDay == _currentDay) return;

        var previous = _currentDay;
        var evt = new DayRolloverEvent(previous, nowDay, _timeProvider.GetLocalNow());
        var handlers = DayChanged;

        // A mudança só é comprometida depois que todos os assinantes concluírem.
        // Assim uma falha transitória pode ser tentada novamente no próximo tick.
        if (handlers is not null)
        {
            foreach (Func<DayRolloverEvent, Task> handler in handlers.GetInvocationList())
                await handler(evt);
        }

        _currentDay = nowDay;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (_timer is not null && await _timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    await CheckNowAsync();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // Mantém o monitor vivo. Como _currentDay só muda após sucesso,
                    // o rollover será tentado novamente no próximo tick.
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private DateOnly GetLocalDay()
    {
        var utcNow = _timeProvider.GetUtcNow();
        var local = TimeZoneInfo.ConvertTime(utcNow, _timeZone);
        return DateOnly.FromDateTime(local.DateTime);
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        _timer?.Dispose();
        if (_loop is not null)
        {
            try { await _loop; } catch { }
        }
        _cts?.Dispose();
    }
}
