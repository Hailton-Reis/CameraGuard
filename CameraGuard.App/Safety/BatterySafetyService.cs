using System.Windows.Forms;
using CameraGuard.Core.Configuration;
using CameraGuard.Core.Recording;
using CameraGuard.Infrastructure.Diagnostics;
using CameraGuard.Recording;

namespace CameraGuard.App.Safety;

public sealed class BatterySafetyService : IAsyncDisposable
{
    private readonly AppSettings _settings;
    private readonly RecorderCoordinator _recorder;
    private readonly IAppLogger _log;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private int _triggered;

    public BatterySafetyService(AppSettings settings, RecorderCoordinator recorder, IAppLogger log)
    {
        _settings = settings;
        _recorder = recorder;
        _log = log;
    }

    public event Action<int>? RecordingStoppedForLowBattery;

    public void Start()
    {
        if (_loop is not null) return;
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                // Em repouso o CameraGuard pode ficar horas apenas na bandeja. Evita um wake-up
                // a cada 20 s quando não há gravação; durante a gravação preserva a mesma
                // latência máxima de reação à bateria baixa.
                var stateBeforeDelay = _recorder.Status.State;
                var recordingBeforeDelay = stateBeforeDelay is RecordingState.RecordingPrimary or RecordingState.RecordingFallback or RecordingState.Reconnecting;
                await Task.Delay(recordingBeforeDelay ? TimeSpan.FromSeconds(20) : TimeSpan.FromMinutes(1), ct);

                if (!_settings.Application.BatterySafetyEnabled) continue;
                var state = _recorder.Status.State;
                var recording = state is RecordingState.RecordingPrimary or RecordingState.RecordingFallback or RecordingState.Reconnecting;
                if (!recording) { Interlocked.Exchange(ref _triggered, 0); continue; }

                var power = SystemInformation.PowerStatus;
                if (power.PowerLineStatus != PowerLineStatus.Offline) { Interlocked.Exchange(ref _triggered, 0); continue; }
                if (power.BatteryLifePercent < 0) continue;

                var percent = (int)Math.Round(power.BatteryLifePercent * 100);
                var threshold = Math.Clamp(_settings.Application.BatteryStopPercent, 3, 30);
                if (percent > threshold) { Interlocked.Exchange(ref _triggered, 0); continue; }
                if (Interlocked.Exchange(ref _triggered, 1) == 1) continue;

                await _log.WarningAsync("battery.safety.stop",
                    $"Bateria em {percent}% sem alimentação externa. Finalizando gravação para preservar o arquivo.",
                    new { percent, threshold }, ct);
                try
                {
                    await _recorder.StopAsync(ct);
                    var handlers = RecordingStoppedForLowBattery;
                    if (handlers is not null)
                    {
                        foreach (Action<int> handler in handlers.GetInvocationList())
                        {
                            try { handler(percent); }
                            catch { /* UI/telemetria não deve transformar uma parada segura em falha. */ }
                        }
                    }
                }
                catch (Exception ex)
                {
                    await _log.ErrorAsync("battery.safety.stop.failed", "Falha ao finalizar gravação por bateria baixa.", ex, ct:ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loop is not null) { try { await _loop; } catch { } }
        _cts.Dispose();
    }
}
