namespace CameraGuard.Infrastructure.Application;

public sealed class SingleInstanceGuard : IDisposable
{
    private readonly Mutex _mutex;
    private bool _ownsMutex;

    public bool IsPrimaryInstance => _ownsMutex;
    public bool WaitedForPreviousInstance { get; }

    public SingleInstanceGuard(
        string name = "Local\\CameraGuard.SingleInstance",
        TimeSpan? relaunchGracePeriod = null)
    {
        var grace = relaunchGracePeriod ?? TimeSpan.FromSeconds(5);
        if (grace < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(relaunchGracePeriod));

        _mutex = new Mutex(initiallyOwned: true, name, out var createdNew);
        if (createdNew)
        {
            _ownsMutex = true;
            return;
        }

        if (grace == TimeSpan.Zero) return;

        WaitedForPreviousInstance = true;
        try
        {
            // A janela e o tray somem antes de Program finalizar todos os serviços.
            // Aguarde a instância anterior liberar o mutex para permitir relaunch imediato seguro.
            _ownsMutex = _mutex.WaitOne(grace);
        }
        catch (AbandonedMutexException)
        {
            // A instância anterior terminou abruptamente; o mutex já pertence a esta thread.
            _ownsMutex = true;
        }
    }

    public void Dispose()
    {
        if (_ownsMutex)
        {
            try { _mutex.ReleaseMutex(); }
            catch (ApplicationException) { }
            _ownsMutex = false;
        }

        _mutex.Dispose();
    }
}
