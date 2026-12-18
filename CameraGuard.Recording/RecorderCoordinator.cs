using System.Diagnostics;
using CameraGuard.Core.Configuration;
using CameraGuard.Core.Recording;
using CameraGuard.Infrastructure.Diagnostics;
using CameraGuard.Infrastructure.Power;
using CameraGuard.Infrastructure.Storage;
using CameraGuard.Recording.Catalog;
using CameraGuard.Recording.Devices;
using CameraGuard.Recording.FFmpeg;
using CameraGuard.Recording.Timeline;


namespace CameraGuard.Recording;


public sealed record RecordingStatus(
    RecordingState State,
    CaptureDevice? Camera,
    CaptureDevice? Microphone,
    int EpochNumber,
    DateTimeOffset? StartedAt,
    string? SessionId,
    string? Message = null);


public sealed class RecorderCoordinator : IAsyncDisposable
{
    private readonly AppSettings _settings;
    private readonly FfmpegDeviceDiscovery _discovery;
    private readonly DeviceSelectionService _selection;
    private readonly DeviceCapabilitiesProbe _capabilities;
    private readonly EncoderSelector _encoderSelector;
    private readonly FfmpegProcessRunner _runner;
    private readonly StorageLayout _storage;
    private readonly DiskPressureService _disk;
    private readonly RetentionService _retention;
    private readonly PowerManager _power;
    private readonly RecorderCatalogBridge _catalog;
    private readonly FragmentCatalogSynchronizer _fragmentSync;
    private readonly IDailyManifestRepair _manifestRepair;
    private readonly DayRolloverService _dayRollover;
    private readonly IAppLogger _log;
    private readonly RecordingStateMachine _stateMachine = new();
    private readonly SemaphoreSlim _gate = new(1, 1);


    private CancellationTokenSource? _sessionCts;
    private Task? _monitorTask;
    private Task? _fragmentSyncTask;
    private int _epochNumber;
    private DateTimeOffset? _startedAt;
    private CaptureDevice? _currentCamera;
    private CaptureDevice? _currentMicrophone;
    private string? _sessionId;
    private string? _currentEpochId;
    private string? _currentDayKey;
    private string? _currentEpochDirectory;
    private DateTimeOffset? _currentEpochStartedUtc;
    private bool _intentionalStop;
    private bool _plannedRestart;
    private DateTimeOffset _lastFragmentProgressUtc;
    private DateTimeOffset _lastDiskSafetyCheckUtc;
    private DateTimeOffset _lastPipelineActivityScanUtc;
    private DateTimeOffset _lastDailyManifestRefreshUtc;
    private int _stallRecoveryInProgress;
    private int _unexpectedRecoveryInProgress;
    private int _deviceLossRecoveryInProgress;
    private string? _currentEncoderName;
    private long _currentRunnerGeneration;
    private long _expectedExitGeneration;


    public RecorderCoordinator(
        AppSettings settings,
        FfmpegDeviceDiscovery discovery,
        DeviceSelectionService selection,
        DeviceCapabilitiesProbe capabilities,
        EncoderSelector encoderSelector,
        FfmpegProcessRunner runner,
        StorageLayout storage,
        DiskPressureService disk,
        RetentionService retention,
        PowerManager power,
        RecorderCatalogBridge catalog,
        FragmentCatalogSynchronizer fragmentSync,
        IDailyManifestRepair manifestRepair,
        DayRolloverService dayRollover,
        IAppLogger log)
    {
        _settings = settings;
        _discovery = discovery;
        _selection = selection;
        _capabilities = capabilities;
        _encoderSelector = encoderSelector;
        _runner = runner;
        _storage = storage;
        _disk = disk;
        _retention = retention;
        _power = power;
        _catalog = catalog;
        _fragmentSync = fragmentSync;
        _manifestRepair = manifestRepair;
        _dayRollover = dayRollover;
        _log = log;
        _runner.Exited += OnFfmpegExited;
        _dayRollover.DayChanged += OnDayChangedAsync;
        _dayRollover.Start();
    }


    private string? _statusMessage;

    public RecordingStatus Status => new(
        _stateMachine.State, _currentCamera, _currentMicrophone, _epochNumber, _startedAt, _sessionId, Volatile.Read(ref _statusMessage));


    public event Action<RecordingStatus>? StatusChanged;


    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_stateMachine.State is not (RecordingState.Stopped or RecordingState.ErrorNoCamera or RecordingState.ErrorRecording))
                throw new InvalidOperationException("A gravação já está ativa ou em transição.");


            await DrainPreviousSessionTasksAsync(cancellationToken);


            _intentionalStop = false;
            _encoderSelector.ResetRuntimeFailures();
            _encoderSelector.InvalidateCache();
            _currentEncoderName = null;
            _stateMachine.Apply(RecordingEvent.StartRequested);
            Publish("Selecionando dispositivos...");
            await _log.InfoAsync("recording.start.requested","Início de gravação solicitado.",ct:cancellationToken);


            _sessionCts?.Cancel();
            _sessionCts?.Dispose();
            _sessionCts = new CancellationTokenSource();
            using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _sessionCts.Token);
            var startupToken = startupCts.Token;


            var devices = await _discovery.DiscoverAsync(startupToken);
            var selected = _selection.Select(_settings, devices);
            if (selected.Camera is null)
            {
                _stateMachine.Apply(RecordingEvent.NoCameraAvailable);
                Publish("Sem fonte de câmera disponível.");
                await _catalog.IncidentAsync(null,"error","camera.none","Nenhuma câmera disponível no início.",startupToken);
                _sessionCts.Cancel();
                return;
            }


            if (!await EnsureDiskReserveAsync(startupToken))
            {
                _stateMachine.Apply(RecordingEvent.FatalError);
                var disk = _disk.ReadForPath(_storage.RootDirectory);
                Publish($"Espaço livre insuficiente para iniciar. Livre: {disk.FreeGiB:0.0} GiB; reserva: {_settings.Storage.MinimumFreeSpaceGB} GiB.");
                await _catalog.IncidentAsync(null, "error", "disk.reserve", "Reserva mínima de espaço livre não pôde ser restabelecida antes da gravação.", startupToken);
                _sessionCts.Cancel();
                return;
            }


            _startedAt = DateTimeOffset.Now;
            _lastDiskSafetyCheckUtc = DateTimeOffset.UtcNow;
            if (_settings.Application.PreventSleepWhileRecording) _power.PreventSystemSleepAllowDisplayOff();
            await BeginSessionAsync(_startedAt.Value,startupToken);
            await StartNewEpochAsync(selected.Camera,selected.Microphone,
                selected.CameraIsPreferred ? RecordingEvent.StartedPrimary : RecordingEvent.StartedFallback,startupToken);


            // Estes monitores não pertencem à UI. Executá-los no ThreadPool impede que
            // capturem o WindowsFormsSynchronizationContext e bloqueiem o shutdown depois
            // que o message loop já tiver sido encerrado.
            var sessionToken = _sessionCts.Token;
            _monitorTask = Task.Run(() => MonitorPreferredDevicesAsync(sessionToken));
            _fragmentSyncTask = Task.Run(() => MonitorFragmentsAsync(sessionToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await CleanupFailedStartAsync("start-cancelled", false, CancellationToken.None);
            _stateMachine.Apply(RecordingEvent.StopRequested);
            _stateMachine.Apply(RecordingEvent.Stopped);
            Publish("Início da gravação cancelado.");
            await _log.InfoAsync("recording.start.cancelled","Início de gravação cancelado antes da sessão ficar ativa.",ct:CancellationToken.None);
        }
        catch (Exception ex)
        {
            await CleanupFailedStartAsync("start-failed", true, CancellationToken.None);
            _stateMachine.Apply(RecordingEvent.FatalError);
            Publish($"Falha ao iniciar: {ex.Message}");
            await _log.ErrorAsync("recording.start.failed","Falha ao iniciar gravação.",ex,ct:CancellationToken.None);
        }
        finally { _gate.Release(); }
    }


    private async Task CleanupFailedStartAsync(string reason, bool faulted, CancellationToken ct)
    {
        _intentionalStop = true;
        try { _sessionCts?.Cancel(); } catch { }
        try { await _runner.StopGracefullyAsync(TimeSpan.FromSeconds(3),ct); } catch { }
        try { await FinalizeCurrentEpochAsync(faulted,ct); } catch { }
        try { await FinalizeCurrentSessionAsync(reason,faulted,ct); } catch { }


        _currentCamera = null;
        _currentMicrophone = null;
        _currentEncoderName = null;
        Interlocked.Exchange(ref _currentRunnerGeneration, 0);
        Interlocked.Exchange(ref _expectedExitGeneration, 0);
        _currentEpochId = null;
        _currentEpochDirectory = null;
        _currentEpochStartedUtc = null;
        _power.RestoreNormalPowerPolicy();
        _intentionalStop = false;
    }


    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_stateMachine.State == RecordingState.Stopped) return;


            // O token do chamador pode cancelar a espera pelo gate, mas depois que a parada
            // é confirmada ela vira uma operação comprometida: não podemos abandonar epoch,
            // sessão ou política de energia pela metade só porque o chamador foi cancelado.
            cancellationToken.ThrowIfCancellationRequested();
            _intentionalStop = true;
            _stateMachine.Apply(RecordingEvent.StopRequested);
            Publish("Finalizando gravação...");
            try
            {
                await _log.InfoAsync("recording.stop.requested","Parada de gravação solicitada.",ct:CancellationToken.None);
            }
            catch { }


            Exception? stopFailure = null;
            try { _sessionCts?.Cancel(); }
            catch (Exception ex) { stopFailure ??= ex; }


            try { await _runner.StopGracefullyAsync(TimeSpan.FromSeconds(8),CancellationToken.None); }
            catch (Exception ex) { stopFailure ??= ex; }


            try { await FinalizeCurrentEpochAsync(stopFailure is not null,CancellationToken.None); }
            catch (Exception ex) { stopFailure ??= ex; }


            try
            {
                await FinalizeCurrentSessionAsync(
                    stopFailure is null ? "manual-stop" : "manual-stop-with-errors",
                    stopFailure is not null,
                    CancellationToken.None);
            }
            catch (Exception ex) { stopFailure ??= ex; }


            _currentCamera = null;
            _currentMicrophone = null;
            _currentEncoderName = null;
            Interlocked.Exchange(ref _currentRunnerGeneration, 0);
            Interlocked.Exchange(ref _expectedExitGeneration, 0);
            try { _power.RestoreNormalPowerPolicy(); }
            catch (Exception ex) { stopFailure ??= ex; }


            _stateMachine.Apply(RecordingEvent.Stopped);
            Publish(stopFailure is null
                ? "Gravação parada."
                : "Gravação parada com pendências; a recuperação verificará o estado no próximo início.");


            if (stopFailure is not null)
            {
                try
                {
                    await _log.ErrorAsync(
                        "recording.stop.cleanup-warning",
                        "A parada terminou, mas uma etapa de finalização apresentou erro.",
                        stopFailure,
                        ct:CancellationToken.None);
                }
                catch { }
            }
        }
        finally { _gate.Release(); }
    }


    private async Task BeginSessionAsync(DateTimeOffset localNow, CancellationToken ct)
    {
        _sessionId = Guid.NewGuid().ToString("N");
        _epochNumber = 0;
        var dayKey = _storage.GetDayKey(localNow);
        _currentDayKey = dayKey;
        await _catalog.SessionStartedAsync(_sessionId,localNow.ToUniversalTime(),_storage.RootDirectory,dayKey,ct);
        await _log.InfoAsync("session.started",$"Sessão {_sessionId} iniciada.",new { dayKey },ct);
    }


    private async Task StartNewEpochAsync(CaptureDevice camera, CaptureDevice? microphone, RecordingEvent? successEvent, CancellationToken ct)
    {
        if (_sessionId is null) throw new InvalidOperationException("Sessão não inicializada.");


        // Probes podem levar vários segundos; a hora da epoch deve refletir o início real
        // do pipeline, não o início da negociação de câmera/encoder.
        var capabilities = await _capabilities.ProbeVideoAsync(camera,ct);
        var plan = CaptureProfileSelector.SelectBest(capabilities.VideoModes,
            _settings.Recording.Width,_settings.Recording.Height,_settings.Recording.Fps);
        var encoder = await _encoderSelector.SelectAsync(
            _settings.Recording.PreferredCodec,
            ct,
            settings: _settings.Recording);
        var encoderSelection = _encoderSelector.LastSelection;


        var nowLocal = DateTimeOffset.Now;
        await EnsureSessionDayMatchesAsync(nowLocal, ct);
        var nowUtc = DateTimeOffset.UtcNow;


        _storage.EnsureDay(nowLocal);
        _epochNumber++;
        _storage.EnsureSessionEpoch(nowLocal,_sessionId,_epochNumber);
        var epochDirectory = _storage.GetSessionEpochDirectory(nowLocal,_sessionId,_epochNumber);
        var args = FfmpegCaptureCommandBuilder.Build(_settings,camera,microphone,plan,encoder,epochDirectory);


        _currentEncoderName = encoder.FfmpegName;
        _currentCamera = camera;
        _currentMicrophone = microphone;
        _currentEpochId = $"{_sessionId}-e{_epochNumber:0000}";
        _currentEpochDirectory = epochDirectory;
        _currentEpochStartedUtc = nowUtc;
        _lastFragmentProgressUtc = nowUtc;


        await _catalog.EpochStartedAsync(
            _currentEpochId,_sessionId,_epochNumber,_storage.GetRelativePath(epochDirectory),nowUtc,
            camera.Id,microphone?.Id,plan.CaptureWidth,plan.CaptureHeight,plan.CaptureFps,encoder.FfmpegName,ct);


        await _runner.StartAsync(args,ct);
        Interlocked.Exchange(ref _currentRunnerGeneration, _runner.CurrentGeneration);
        if (successEvent is not null) _stateMachine.Apply(successEvent.Value);
        var primary = _stateMachine.State == RecordingState.RecordingPrimary;
        var encoderMessage = encoderSelection?.UsedFallbackCodec == true
            ? $"Encoder: {encoder.FfmpegName} (fallback; HEVC indisponível no probe)."
            : $"Encoder: {encoder.FfmpegName}.";
        Publish(primary
            ? $"Gravando pela câmera principal. {encoderMessage}"
            : $"Gravando pela câmera reserva. {encoderMessage}");
        await _log.InfoAsync(
            "epoch.started",
            $"Epoch {_currentEpochId} iniciada.",
            new
            {
                camera = camera.FriendlyName,
                microphone = microphone?.FriendlyName,
                encoder = encoder.FfmpegName,
                preferredCodec = _settings.Recording.PreferredCodec,
                encoderFallback = encoderSelection?.UsedFallbackCodec ?? false,
                encoderProbeFailures = encoderSelection?.Failures.Select(x => new { x.Encoder, x.Reason }).ToArray(),
                plan
            },
            ct);
    }


    private async Task FinalizeCurrentEpochAsync(bool faulted, CancellationToken ct)
    {
        if (_sessionId is null || _currentEpochId is null || _currentEpochDirectory is null || _currentEpochStartedUtc is null) return;
        var finalizedEpochId = _currentEpochId;
        try
        {
            var inserted = await _fragmentSync.SyncCompletedFragmentsAsync(_sessionId,_currentEpochId,_currentEpochDirectory,_currentEpochStartedUtc.Value,ct);
            if ((inserted > 0 || File.Exists(Path.Combine(_currentEpochDirectory,"epoch.m3u8"))) && _currentDayKey is not null)
                await _manifestRepair.RebuildDayAsync(_currentDayKey,ct);
            await _catalog.EpochEndedAsync(_currentEpochId,DateTimeOffset.UtcNow,faulted,ct);
        }
        finally
        {
            _fragmentSync.ForgetEpoch(finalizedEpochId);
            _currentEpochId = null;
            _currentEpochDirectory = null;
            _currentEpochStartedUtc = null;
        }
    }


    private async Task FinalizeCurrentSessionAsync(string reason, bool faulted, CancellationToken ct)
    {
        if (_sessionId is null) return;
        var id = _sessionId;
        _sessionId = null;
        await _catalog.SessionEndedAsync(id,DateTimeOffset.UtcNow,reason,faulted,ct);
        await _log.InfoAsync("session.ended",$"Sessão {id} finalizada.",new { reason,faulted },ct);
    }


    private void OnFfmpegExited(FfmpegExitEvent exit)
    {
        var sessionCts = _sessionCts;
        var runnerGeneration = _runner.CurrentGeneration;


        // A geração do próprio runner é a autoridade. Isso cobre tanto eventos atrasados
        // de processos antigos quanto a pequena janela entre StartAsync retornar e o
        // coordinator registrar a nova geração.
        if (exit.Generation != runnerGeneration) return;
        Interlocked.Exchange(ref _currentRunnerGeneration, runnerGeneration);


        var expectedGeneration = Interlocked.Read(ref _expectedExitGeneration);
        if (expectedGeneration == exit.Generation)
        {
            Interlocked.CompareExchange(ref _expectedExitGeneration, 0, exit.Generation);
            return;
        }


        if (_intentionalStop || _plannedRestart || sessionCts is null || sessionCts.IsCancellationRequested) return;
        _ = HandleUnexpectedFfmpegExitAsync(exit.ExitCode, exit.Generation, exit.ProcessId, sessionCts.Token);
    }


    private async Task HandleUnexpectedFfmpegExitAsync(int exitCode, long generation, int processId, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _unexpectedRecoveryInProgress, 1) == 1) return;
        try
        {
            if (_intentionalStop || _plannedRestart || ct.IsCancellationRequested) return;
            var stderrTail = TailRecentFfmpegError();
            await _log.WarningAsync("ffmpeg.unexpected-exit",$"FFmpeg encerrou inesperadamente com código {exitCode}.",
                new { generation, processId, encoder=_currentEncoderName, stderrTail },ct);


            await _gate.WaitAsync(ct);
            try
            {
                if (_intentionalStop || _plannedRestart || ct.IsCancellationRequested) return;
                if (_sessionId is not null)
                    await _catalog.IncidentAsync(_sessionId,"warning","ffmpeg.exit",$"Exit code {exitCode}",ct);
                await FinalizeCurrentEpochAsync(true,ct);
            }
            finally { _gate.Release(); }


            if (!_intentionalStop && !ct.IsCancellationRequested)
                await RecoverAfterUnexpectedExitAsync(ct, quarantineEncoderWhenDevicesAreStable: true, recoveryCause: "unexpected-exit");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            await FailActiveSessionAsync("recovery-failed", $"Falha ao recuperar a gravação: {ex.Message}", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _unexpectedRecoveryInProgress, 0);
        }
    }


    private async Task FailActiveSessionAsync(string reason, string userMessage, Exception? ex = null)
    {
        try { _sessionCts?.Cancel(); } catch { }
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            _intentionalStop = true;
            try { await _runner.StopGracefullyAsync(TimeSpan.FromSeconds(3),CancellationToken.None); } catch { }
            try { await FinalizeCurrentEpochAsync(true,CancellationToken.None); } catch { }
            try { await FinalizeCurrentSessionAsync(reason,true,CancellationToken.None); } catch { }
            _currentCamera = null;
            _currentMicrophone = null;
            _currentEncoderName = null;
            Interlocked.Exchange(ref _currentRunnerGeneration, 0);
            Interlocked.Exchange(ref _expectedExitGeneration, 0);
            _power.RestoreNormalPowerPolicy();
            _stateMachine.Apply(RecordingEvent.FatalError);
            Publish(userMessage);
        }
        finally
        {
            _intentionalStop = false;
            _gate.Release();
        }
        if (ex is not null)
            await _log.ErrorAsync("recording.recovery.failed","Falha irrecuperável após saída do FFmpeg.",ex,ct:CancellationToken.None);
    }


    private async Task RecoverAfterUnexpectedExitAsync(CancellationToken ct, bool quarantineEncoderWhenDevicesAreStable = false, string recoveryCause = "unexpected-exit")
    {
        var discovered = await _discovery.DiscoverAsync(ct);
        var selected = _selection.Select(_settings,discovered);
        var plan = DeviceContinuityPlanner.PlanAfterUnexpectedExit(_currentCamera,_currentMicrophone,discovered,selected);


        if (plan.Action == DeviceContinuityAction.RestartSameCamera && plan.Camera is not null)
        {
            // Se câmera e microfone continuam disponíveis após uma saída inesperada, o
            // encoder/driver ativo passa a ser suspeito. Coloque-o no fim da fila nesta
            // sessão para que um fallback comprovado seja tentado antes dele.
            if (quarantineEncoderWhenDevicesAreStable && plan.Reason == "ffmpeg-exit-camera-present")
            {
                var failedEncoder = _currentEncoderName;
                _encoderSelector.MarkRuntimeFailure(failedEncoder);
                await _log.WarningAsync("encoder.runtime-quarantine","Encoder ativo colocado em quarentena após falha do pipeline.",
                    new { encoder=failedEncoder, plan.Reason },ct);
            }
            else if (plan.Reason == "ffmpeg-exit-camera-present")
            {
                // Stall sem saída inesperada: invalida apenas o cache de validação. A causa
                // pode estar em câmera/USB/driver e não deve condenar o encoder por si só.
                _encoderSelector.InvalidateCache();
            }


            var transitionWatch = Stopwatch.StartNew();
            await _gate.WaitAsync(ct);
            try
            {
                var oldMic = _currentMicrophone;
                if (_sessionId is not null && !string.Equals(oldMic?.Id,plan.Microphone?.Id,StringComparison.OrdinalIgnoreCase))
                    await _catalog.DeviceSwitchAsync(_sessionId,"microphone",oldMic?.Id,plan.Microphone?.Id,plan.Reason,ct);


                await StartNewEpochAsync(plan.Camera,plan.Microphone,null,ct);
                if (plan.Microphone is null)
                    Publish("Microfone indisponível; a gravação de vídeo continua sem áudio.");
                else if (string.Equals(recoveryCause, "stall", StringComparison.OrdinalIgnoreCase))
                    Publish($"Pipeline recuperado após falta de progresso. Encoder: {_currentEncoderName}.");
                else
                    Publish($"FFmpeg recuperado após saída inesperada. Encoder: {_currentEncoderName}.");


                transitionWatch.Stop();
                await _log.WarningAsync("recording.fast-restart","FFmpeg reiniciado mantendo a mesma câmera.",
                    new { plan.Reason, recoveryCause, microphone=plan.Microphone?.FriendlyName, encoder=_currentEncoderName, elapsedMs=transitionWatch.ElapsedMilliseconds },ct);
                return;
            }
            finally { _gate.Release(); }
        }


        await RecoverCameraAsync(ct);
    }


    private async Task RecoverCameraAsync(CancellationToken ct)
    {
        CaptureDevice? oldCamera;
        var recoveryWatch = Stopwatch.StartNew();
        var recoveryStartedUtc = DateTimeOffset.UtcNow;


        // Não segurar o gate durante todo o timeout de reconexão.
        await _gate.WaitAsync(ct);
        try
        {
            if (_intentionalStop || ct.IsCancellationRequested) return;
            _stateMachine.Apply(RecordingEvent.CameraLost);
            oldCamera = _currentCamera;
            Publish("Câmera perdida. Tentando reconectar...");
        }
        finally { _gate.Release(); }


        await _log.WarningAsync("camera.recovery.started","Câmera perdida; início da recuperação automática.",
            new { oldCamera=oldCamera?.FriendlyName, oldCameraId=oldCamera?.Id, recoveryStartedUtc, timeoutSeconds=_settings.Devices.CameraReconnectTimeoutSeconds },ct);


        var deadline = DateTimeOffset.UtcNow.AddSeconds(_settings.Devices.CameraReconnectTimeoutSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (_intentionalStop) return;
            var discovered = await _discovery.DiscoverAsync(ct);
            var selected = _selection.Select(_settings,discovered);
            if (selected.Camera is not null)
            {
                await _gate.WaitAsync(ct);
                try
                {
                    if (_intentionalStop || ct.IsCancellationRequested) return;
                    if (_sessionId is not null)
                        await _catalog.DeviceSwitchAsync(_sessionId,"camera",oldCamera?.Id,selected.Camera.Id,"recovery",ct);
                    await StartNewEpochAsync(selected.Camera,selected.Microphone,
                        selected.CameraIsPreferred ? RecordingEvent.RecoveredPrimary : RecordingEvent.RecoveredFallback,ct);
                }
                finally { _gate.Release(); }


                recoveryWatch.Stop();
                await _log.WarningAsync("camera.recovery.completed","Fonte de vídeo recuperada.",
                    new { elapsedMs=recoveryWatch.ElapsedMilliseconds, oldCamera=oldCamera?.FriendlyName, newCamera=selected.Camera.FriendlyName, preferred=selected.CameraIsPreferred },ct);
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(3),ct);
        }


        recoveryWatch.Stop();
        await _log.ErrorAsync("camera.recovery.timeout","Tempo limite de recuperação de câmera excedido.",
            data:new { elapsedMs=recoveryWatch.ElapsedMilliseconds, oldCamera=oldCamera?.FriendlyName },ct:ct);


        await _gate.WaitAsync(ct);
        try
        {
            if (_intentionalStop || ct.IsCancellationRequested) return;
            _stateMachine.Apply(RecordingEvent.ReconnectTimeout);
            Publish("Sem fonte de câmera disponível. A gravação foi interrompida.");
            if (_sessionId is not null)
                await _catalog.IncidentAsync(_sessionId,"error","camera.timeout","Timeout de reconexão de câmera.",ct);
            await FinalizeCurrentEpochAsync(true,ct);
            await FinalizeCurrentSessionAsync("camera-timeout",true,ct);
            _currentCamera = null;
            _currentMicrophone = null;
            _currentEncoderName = null;
            Interlocked.Exchange(ref _currentRunnerGeneration, 0);
            Interlocked.Exchange(ref _expectedExitGeneration, 0);
            _power.RestoreNormalPowerPolicy();
        }
        finally { _gate.Release(); }


        try { _sessionCts?.Cancel(); } catch { }
    }


    private async Task MonitorFragmentsAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    var sid = _sessionId;
                    var eid = _currentEpochId;
                    var dir = _currentEpochDirectory;
                    var started = _currentEpochStartedUtc;
                    if (sid is null || eid is null || dir is null || started is null) continue;


                    if (DateTimeOffset.UtcNow - _lastDiskSafetyCheckUtc >= TimeSpan.FromSeconds(30))
                    {
                        _lastDiskSafetyCheckUtc = DateTimeOffset.UtcNow;
                        if (!await EnsureDiskReserveAsync(ct))
                        {
                            var disk = _disk.ReadForPath(_storage.RootDirectory);
                            await FailActiveSessionAsync(
                                "disk-reserve-exhausted",
                                $"Espaço livre abaixo da reserva de segurança ({disk.FreeGiB:0.0} GiB livres; mínimo {_settings.Storage.MinimumFreeSpaceGB} GiB). A gravação foi finalizada com segurança.");
                            return;
                        }
                    }


                    var inserted = await _fragmentSync.SyncCompletedFragmentsAsync(sid,eid,dir,started.Value,ct);
                    if (inserted > 0)
                    {
                        var now = DateTimeOffset.UtcNow;
                        _lastFragmentProgressUtc = now;
                        // A playlist diária não precisa ser reconsultada/regravada para cada
                        // fragmento de 10 s. Limita o custo O(n) do manifest a duas vezes/min;
                        // FinalizeCurrentEpochAsync sempre força a versão completa final.
                        if (_currentDayKey is not null &&
                            now - _lastDailyManifestRefreshUtc >= TimeSpan.FromSeconds(30))
                        {
                            await _manifestRepair.RebuildDayAsync(_currentDayKey,ct);
                            _lastDailyManifestRefreshUtc = now;
                        }
                        continue;
                    }


                    // O watchdog deve observar atividade física do pipeline, não somente
                    // inserts novos no catálogo. O FFmpeg pode estar escrevendo o próximo
                    // .tmp/.m4s ou atualizando a playlist enquanto o fragmento ainda não
                    // ficou elegível para catalogação. Reiniciar nessa janela derruba a webcam.
                    // A pasta de uma epoch pode acumular milhares de fragments. Varredura
                    // completa a cada 2 s cresce em custo ao longo do dia; 10 s ainda é bem
                    // menor que o watchdog e preserva a detecção de escrita em andamento.
                    if (DateTimeOffset.UtcNow - _lastPipelineActivityScanUtc >= TimeSpan.FromSeconds(10))
                    {
                        _lastPipelineActivityScanUtc = DateTimeOffset.UtcNow;
                        var fileActivityUtc = GetLatestPipelineActivityUtc(dir);
                        if (fileActivityUtc > _lastFragmentProgressUtc)
                            _lastFragmentProgressUtc = fileActivityUtc;
                    }


                    var stallSeconds = Math.Max(_settings.Recording.StallWatchdogSeconds, _settings.Recording.FragmentSeconds * 4 + 10);
                    var recording = _stateMachine.State is RecordingState.RecordingPrimary or RecordingState.RecordingFallback;
                    if (recording && _runner.IsRunning &&
                        DateTimeOffset.UtcNow - _lastFragmentProgressUtc > TimeSpan.FromSeconds(stallSeconds))
                    {
                        await RecoverFromStalledPipelineAsync(stallSeconds, ct);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    await _log.ErrorAsync("fragment.sync.failed","Falha no sincronizador/watchdog de fragments; o monitor continuará ativo.",ex,ct:CancellationToken.None);
                    if (ShouldFailSessionBecausePipelineIsDown())
                    {
                        await FailActiveSessionAsync("fragment-monitor-recovery-failed",
                            $"A gravação não pôde ser recuperada: {ex.Message}", ex);
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }




    private DateTimeOffset GetLatestPipelineActivityUtc(string epochDirectory)
    {
        var latest = _currentEpochStartedUtc ?? DateTimeOffset.MinValue;
        try
        {
            if (!Directory.Exists(epochDirectory)) return latest;
            foreach (var path in Directory.EnumerateFiles(epochDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(path);
                if (!name.Equals("epoch.m3u8", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals("init.mp4", StringComparison.OrdinalIgnoreCase) &&
                    !name.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase) &&
                    !name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    continue;


                DateTime writeUtc;
                try { writeUtc = File.GetLastWriteTimeUtc(path); } catch { continue; }
                var activity = new DateTimeOffset(DateTime.SpecifyKind(writeUtc, DateTimeKind.Utc));
                if (activity > latest) latest = activity;
            }
        }
        catch { }
        return latest;
    }


    private string TailRecentFfmpegError(int maxChars = 3000)
    {
        var text = _runner.RecentErrorOutput;
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        text = text.Trim();
        return text.Length <= maxChars ? text : text[^maxChars..];
    }


    private bool ShouldFailSessionBecausePipelineIsDown()
        => !_intentionalStop &&
           _sessionCts is { IsCancellationRequested: false } &&
           _stateMachine.State is RecordingState.RecordingPrimary or RecordingState.RecordingFallback or RecordingState.Reconnecting &&
           !_runner.IsRunning;


    private async Task RecoverFromStalledPipelineAsync(int stallSeconds, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _stallRecoveryInProgress, 1) == 1) return;
        try
        {
            var transitionWatch = Stopwatch.StartNew();
            var stderrTail = TailRecentFfmpegError();
            await _log.WarningAsync("ffmpeg.stalled", $"Pipeline sem atividade útil por mais de {stallSeconds}s; reiniciando.",
                new { encoder=_currentEncoderName, epoch=_currentEpochId, stderrTail },ct);
            if (_sessionId is not null)
                await _catalog.IncidentAsync(_sessionId, "warning", "ffmpeg.stalled", $"Sem progresso de fragments por > {stallSeconds}s.", ct);


            await _gate.WaitAsync(ct);
            try
            {
                if (_intentionalStop || _sessionCts is null || _sessionCts.IsCancellationRequested) return;
                await StopRunnerForPlannedRestartAsync(TimeSpan.FromSeconds(5), ct);
                await FinalizeCurrentEpochAsync(true, ct);
            }
            finally { _gate.Release(); }


            if (!_intentionalStop && _sessionCts is { IsCancellationRequested: false })
                await RecoverAfterUnexpectedExitAsync(ct, recoveryCause: "stall");
            transitionWatch.Stop();
            await _log.WarningAsync("ffmpeg.stall-recovery.completed","Recuperação do pipeline congelado concluída.",
                new { elapsedMs=transitionWatch.ElapsedMilliseconds, stallSeconds },ct);
        }
        finally { Interlocked.Exchange(ref _stallRecoveryInProgress, 0); }
    }


    private async Task StopRunnerForPlannedRestartAsync(TimeSpan timeout, CancellationToken ct)
    {
        var generation = _runner.CurrentGeneration;
        if (generation > 0)
            Interlocked.Exchange(ref _expectedExitGeneration, generation);


        _plannedRestart = true;
        try
        {
            await _runner.StopGracefullyAsync(timeout, ct);
        }
        finally
        {
            _plannedRestart = false;
        }
    }


    private async Task MonitorPreferredDevicesAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // A saída do FFmpeg já dispara recovery imediato quando a câmera cai. O
                // polling serve sobretudo para descobrir retorno à fonte preferencial; quando
                // a principal está saudável, 20 s evita criar processos FFmpeg auxiliares
                // desnecessariamente. Em fallback mantemos 5 s para retorno rápido.
                var pollDelay = _stateMachine.State == RecordingState.RecordingFallback
                    ? TimeSpan.FromSeconds(5)
                    : TimeSpan.FromSeconds(20);
                await Task.Delay(pollDelay,ct);
                if (_currentCamera is null || _stateMachine.State is not (RecordingState.RecordingPrimary or RecordingState.RecordingFallback)) continue;


                var devices = await _discovery.DiscoverAsync(ct);
                var selected = _selection.Select(_settings,devices);
                var continuity = DeviceContinuityPlanner.PlanWhileRunning(_currentCamera,_currentMicrophone,devices,selected);


                if (continuity.Action == DeviceContinuityAction.RecoverCamera)
                {
                    if (Volatile.Read(ref _unexpectedRecoveryInProgress) == 0)
                        await RecoverFromDetectedCameraLossAsync(ct);
                    continue;
                }


                if (continuity.Action == DeviceContinuityAction.RestartSameCamera && continuity.Camera is not null)
                {
                    await RestartForAudioChangeAsync(continuity.Camera,continuity.Microphone,continuity.Reason,ct);
                    continue;
                }


                if (selected.Camera is null) continue;


                var cameraChange = _settings.Devices.ReturnToPreferredCamera &&
                    selected.Camera.Id != _currentCamera.Id &&
                    (_stateMachine.State == RecordingState.RecordingFallback && selected.CameraIsPreferred);
                var microphoneChange = selected.Camera.Id == _currentCamera.Id &&
                    selected.Microphone?.Id != _currentMicrophone?.Id &&
                    (selected.MicrophoneIsPreferred || _currentMicrophone is null);


                if (!cameraChange && !microphoneChange) continue;


                var transitionWatch = Stopwatch.StartNew();
                await _gate.WaitAsync(ct);
                try
                {
                    var oldCamera = _currentCamera;
                    var oldMic = _currentMicrophone;
                    await StopRunnerForPlannedRestartAsync(TimeSpan.FromSeconds(8),ct);
                    await FinalizeCurrentEpochAsync(false,ct);


                    if (_sessionId is not null && cameraChange)
                        await _catalog.DeviceSwitchAsync(_sessionId,"camera",oldCamera?.Id,selected.Camera.Id,"preferred-returned",ct);
                    if (_sessionId is not null && microphoneChange)
                        await _catalog.DeviceSwitchAsync(_sessionId,"microphone",oldMic?.Id,selected.Microphone?.Id,"preferred-returned",ct);


                    await StartNewEpochAsync(selected.Camera,selected.Microphone,
                        cameraChange ? RecordingEvent.PreferredReturned : null,ct);
                    transitionWatch.Stop();
                    await _log.InfoAsync("device.preferred-return.completed","Retorno à fonte preferencial concluído.",
                        new { elapsedMs=transitionWatch.ElapsedMilliseconds, cameraChange, microphoneChange, oldCamera=oldCamera?.FriendlyName, newCamera=selected.Camera.FriendlyName, oldMicrophone=oldMic?.FriendlyName, newMicrophone=selected.Microphone?.FriendlyName },ct);
                }
                finally { _gate.Release(); }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                await _log.WarningAsync("device.monitor.failed","Falha temporária ao monitorar dispositivos.",new { ex.Message },CancellationToken.None);
                if (ShouldFailSessionBecausePipelineIsDown())
                {
                    await FailActiveSessionAsync("device-restart-failed",
                        $"A gravação foi interrompida durante uma troca de dispositivo: {ex.Message}", ex);
                    return;
                }
            }
        }
    }


    private async Task RecoverFromDetectedCameraLossAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _deviceLossRecoveryInProgress, 1) == 1) return;
        try
        {
            await _log.WarningAsync(
                "camera.disappeared.detected",
                "A câmera ativa deixou de aparecer no inventário DirectShow; iniciando failover controlado.",
                ct:ct);


            await _gate.WaitAsync(ct);
            try
            {
                if (_intentionalStop || ct.IsCancellationRequested ||
                    _stateMachine.State is not (RecordingState.RecordingPrimary or RecordingState.RecordingFallback))
                    return;


                await StopRunnerForPlannedRestartAsync(TimeSpan.FromSeconds(5), ct);
                await FinalizeCurrentEpochAsync(true, ct);
            }
            finally
            {
                _gate.Release();
            }


            if (!_intentionalStop && !ct.IsCancellationRequested)
                await RecoverCameraAsync(ct);
        }
        finally
        {
            Interlocked.Exchange(ref _deviceLossRecoveryInProgress, 0);
        }
    }


    private async Task RestartForAudioChangeAsync(CaptureDevice camera, CaptureDevice? microphone, string reason, CancellationToken ct)
    {
        var transitionWatch = Stopwatch.StartNew();
        await _gate.WaitAsync(ct);
        try
        {
            var oldMic = _currentMicrophone;
            await StopRunnerForPlannedRestartAsync(TimeSpan.FromSeconds(8),ct);
            await FinalizeCurrentEpochAsync(false,ct);


            if (_sessionId is not null)
                await _catalog.DeviceSwitchAsync(_sessionId,"microphone",oldMic?.Id,microphone?.Id,reason,ct);


            await StartNewEpochAsync(camera,microphone,null,ct);
            Publish(microphone is null
                ? "Microfone desconectado; vídeo continua gravando sem áudio."
                : $"Microfone alterado para {microphone.FriendlyName}.");
            transitionWatch.Stop();
            await _log.WarningAsync("audio.source.changed","Pipeline reiniciado de forma controlada para manter a gravação após mudança de áudio.",
                new { reason, old=oldMic?.FriendlyName, current=microphone?.FriendlyName, elapsedMs=transitionWatch.ElapsedMilliseconds },ct);
        }
        finally { _gate.Release(); }
    }


    private async Task OnDayChangedAsync(DayRolloverEvent evt)
    {
        var sessionCts = _sessionCts;
        if (sessionCts is null || sessionCts.IsCancellationRequested ||
            _stateMachine.State is not (RecordingState.RecordingPrimary or RecordingState.RecordingFallback)) return;


        try
        {
            await _gate.WaitAsync(sessionCts.Token);
            try
            {
                var camera = _currentCamera;
                var microphone = _currentMicrophone;
                if (camera is null) return;


                await _log.InfoAsync("day.rollover",$"Virada de dia {evt.PreviousDay} → {evt.NewDay}.",ct:sessionCts.Token);
                await StopRunnerForPlannedRestartAsync(TimeSpan.FromSeconds(8),sessionCts.Token);
                await FinalizeCurrentEpochAsync(false,sessionCts.Token);
                await FinalizeCurrentSessionAsync("day-rollover",false,sessionCts.Token);


                var newLocal = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow,TimeZoneInfo.Local);
                await BeginSessionAsync(newLocal,sessionCts.Token);
                await StartNewEpochAsync(camera,microphone,null,sessionCts.Token);
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) when (sessionCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            await _log.ErrorAsync("day.rollover.failed","Falha ao reiniciar a gravação após a virada do dia.",ex,ct:CancellationToken.None);
            if (ShouldFailSessionBecausePipelineIsDown())
                await FailActiveSessionAsync("day-rollover-failed", $"Falha na virada do dia: {ex.Message}", ex);
        }
    }


    private async Task<bool> EnsureDiskReserveAsync(CancellationToken ct)
    {
        var minimum = Math.Max(1, _settings.Storage.MinimumFreeSpaceGB);
        if (!_disk.IsBelowMinimum(_storage.RootDirectory, minimum))
            return true;


        await _log.WarningAsync(
            "disk.reserve.low",
            "Espaço livre abaixo da reserva; executando retenção antes de continuar.",
            new { minimumFreeSpaceGiB = minimum },
            ct);


        await _retention.RunAsync(_settings.Storage, ct);
        return !_disk.IsBelowMinimum(_storage.RootDirectory, minimum);
    }


    private async Task DrainPreviousSessionTasksAsync(CancellationToken ct)
    {
        var tasks = new[] { _monitorTask, _fragmentSyncTask }
            .Where(x => x is not null)
            .Cast<Task>()
            .ToArray();


        if (tasks.Length == 0)
            return;


        var all = Task.WhenAll(tasks);
        var delay = Task.Delay(TimeSpan.FromSeconds(5), ct);
        var completed = await Task.WhenAny(all, delay);
        if (!ReferenceEquals(completed, all))
        {
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("Monitores da sessão anterior não encerraram dentro de 5 s.");
        }


        try { await all; }
        catch
        {
            // A sessão anterior já foi encerrada/cancelada; falhas dos monitores não
            // devem contaminar uma nova sessão depois que todos efetivamente terminaram.
        }
        finally
        {
            _monitorTask = null;
            _fragmentSyncTask = null;
        }
    }


    private async Task EnsureSessionDayMatchesAsync(DateTimeOffset nowLocal, CancellationToken ct)
    {
        if (_sessionId is null) return;


        var expectedDay = _storage.GetDayKey(nowLocal);
        if (string.Equals(_currentDayKey, expectedDay, StringComparison.OrdinalIgnoreCase))
            return;


        if (_currentEpochId is not null)
            throw new InvalidOperationException("Virada de dia detectada enquanto uma epoch ainda está ativa.");


        await FinalizeCurrentSessionAsync("day-rollover", false, ct);
        await BeginSessionAsync(nowLocal, ct);
        await _log.InfoAsync("day.rollover.deferred",
            $"Sessão realinhada para o novo dia {expectedDay} antes de iniciar a próxima epoch.",
            ct:ct);
    }


    private void Publish(string message)
    {
        Volatile.Write(ref _statusMessage, message);
        var handlers = StatusChanged;
        if (handlers is null) return;


        var snapshot = Status;
        foreach (Action<RecordingStatus> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(snapshot);
            }
            catch (Exception ex)
            {
                // A interface/telemetria não pode derrubar o motor de gravação.
                Debug.WriteLine($"CameraGuard StatusChanged subscriber failed: {ex}");
            }
        }
    }


    public async ValueTask DisposeAsync()
    {
        _runner.Exited -= OnFfmpegExited;
        _dayRollover.DayChanged -= OnDayChangedAsync;
        _sessionCts?.Cancel();
        if (_monitorTask is not null) { try { await _monitorTask; } catch { } }
        if (_fragmentSyncTask is not null) { try { await _fragmentSyncTask; } catch { } }
        await _dayRollover.DisposeAsync();
        _power.RestoreNormalPowerPolicy();
        await _runner.DisposeAsync();
        _sessionCts?.Dispose();
        _gate.Dispose();
    }
}