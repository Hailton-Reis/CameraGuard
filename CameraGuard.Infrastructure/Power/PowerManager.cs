using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CameraGuard.Infrastructure.Power;

public sealed class PowerManager : IDisposable
{
    [Flags]
    private enum ExecutionState : uint
    {
        SystemRequired = 0x00000001,
        Continuous = 0x80000000
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern ExecutionState SetThreadExecutionState(ExecutionState esFlags);

    private readonly object _sync = new();
    private Thread? _ownerThread;
    private ManualResetEventSlim? _releaseSignal;
    private ManualResetEventSlim? _readySignal;
    private Exception? _activationError;

    public void PreventSystemSleepAllowDisplayOff()
    {
        if (!OperatingSystem.IsWindows()) return;

        ManualResetEventSlim readySignal;
        lock (_sync)
        {
            if (_ownerThread is { IsAlive: true }) return;

            _releaseSignal?.Dispose();
            _readySignal?.Dispose();
            _releaseSignal = new ManualResetEventSlim(false);
            _readySignal = new ManualResetEventSlim(false);
            readySignal = _readySignal;
            _activationError = null;

            var releaseSignal = _releaseSignal;
            _ownerThread = new Thread(() =>
            {
                try
                {
                    var result = SetThreadExecutionState(ExecutionState.Continuous | ExecutionState.SystemRequired);
                    if (result == 0)
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows recusou a solicitação para impedir suspensão.");

                    readySignal.Set();
                    releaseSignal.Wait();
                }
                catch (Exception ex)
                {
                    _activationError = ex;
                    readySignal.Set();
                }
                finally
                {
                    // SetThreadExecutionState é ligado à thread. A mesma thread que
                    // criou a exigência contínua precisa removê-la.
                    try { SetThreadExecutionState(ExecutionState.Continuous); } catch { }
                }
            })
            {
                IsBackground = true,
                Name = "CameraGuard.PowerRequest"
            };
            _ownerThread.Start();
        }

        if (!readySignal.Wait(TimeSpan.FromSeconds(3)))
        {
            RestoreNormalPowerPolicy();
            throw new TimeoutException("Timeout ao aplicar a política de energia do CameraGuard.");
        }

        if (_activationError is not null)
        {
            var error = _activationError;
            RestoreNormalPowerPolicy();
            throw new InvalidOperationException("Não foi possível impedir a suspensão do sistema.", error);
        }
    }

    public void RestoreNormalPowerPolicy()
    {
        Thread? thread;
        ManualResetEventSlim? release;
        ManualResetEventSlim? ready;

        lock (_sync)
        {
            thread = _ownerThread;
            release = _releaseSignal;
            ready = _readySignal;
            _ownerThread = null;
            _releaseSignal = null;
            _readySignal = null;
        }

        try { release?.Set(); } catch { }
        if (thread is { IsAlive: true })
        {
            try { thread.Join(TimeSpan.FromSeconds(3)); } catch { }
        }
        try { release?.Dispose(); } catch { }
        try { ready?.Dispose(); } catch { }
    }

    public void Dispose() => RestoreNormalPowerPolicy();
}
