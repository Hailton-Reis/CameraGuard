using System.Diagnostics;
using System.Text;
using System.Runtime.InteropServices;

namespace CameraGuard.Recording.FFmpeg;

public sealed record FfmpegExitEvent(int ExitCode, int ProcessId, long Generation);

public sealed class FfmpegProcessRunner : IAsyncDisposable
{
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectExtendedLimitInformationClass = 9;

    private readonly string _ffmpegPath;
    private IntPtr _jobHandle;
    private Process? _process;
    private readonly StringBuilder _stderr = new();
    private long _generationCounter;
    private long _currentGeneration;

    public FfmpegProcessRunner(string ffmpegPath)
    {
        _ffmpegPath = ffmpegPath;
        _jobHandle = TryCreateLifetimeJob();
    }

    public bool IsRunning => _process is { HasExited: false };
    public int? ProcessId => IsRunning ? _process!.Id : null;
    public long CurrentGeneration => Interlocked.Read(ref _currentGeneration);
    public string RecentErrorOutput
    {
        get
        {
            lock (_stderr) return _stderr.ToString();
        }
    }

    public event Action<string>? ErrorLine;
    public event Action<FfmpegExitEvent>? Exited;

    public async Task StartAsync(IEnumerable<string> arguments, CancellationToken cancellationToken = default)
    {
        if (IsRunning)
            throw new InvalidOperationException("FFmpeg já está em execução.");

        if (_process is not null)
        {
            try { _process.Dispose(); } catch { }
            _process = null;
        }

        lock (_stderr) _stderr.Clear();

        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = false,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        var generation = Interlocked.Increment(ref _generationCounter);
        var startupState = 0; // 0=starting, 1=active, -1=exited during startup
        var process = new Process
        {
            StartInfo = psi,
            EnableRaisingEvents = true
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (_stderr)
            {
                if (_stderr.Length > 64_000)
                    _stderr.Remove(0, Math.Min(16_000, _stderr.Length));
                _stderr.AppendLine(e.Data);
            }
            var errorHandlers = ErrorLine;
            if (errorHandlers is not null)
            {
                foreach (Action<string> handler in errorHandlers.GetInvocationList())
                {
                    try { handler(e.Data); } catch { }
                }
            }
        };

        process.Exited += (_, _) =>
        {
            // Se o processo morrer durante a janela de startup, StartAsync é o único
            // responsável pela falha. Não publique Exited ainda, senão o coordinator
            // pode iniciar recovery ao mesmo tempo em que o bootstrap está desfazendo
            // a epoch/sessão parcial.
            if (Interlocked.CompareExchange(ref startupState, -1, 0) == 0)
                return;

            if (Volatile.Read(ref startupState) != 1)
                return;

            var exitCode = -1;
            var processId = -1;
            try { exitCode = process.ExitCode; } catch { }
            try { processId = process.Id; } catch { }
            var exitEvent = new FfmpegExitEvent(exitCode, processId, generation);
            var exitHandlers = Exited;
            if (exitHandlers is not null)
            {
                foreach (Action<FfmpegExitEvent> handler in exitHandlers.GetInvocationList())
                {
                    try { handler(exitEvent); } catch { }
                }
            }
        };

        var started = false;
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Não foi possível iniciar o FFmpeg.");

            TryAssignToLifetimeJob(process);
            started = true;
            _process = process;
            Interlocked.Exchange(ref _currentGeneration, generation);
            process.BeginErrorReadLine();

            // Janela curta para transformar falhas imediatas de dispositivo/encoder em erro
            // do StartAsync em vez de tratá-las como queda de uma epoch já estabelecida.
            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);
            if (process.HasExited || Volatile.Read(ref startupState) == -1)
            {
                var exitCode = -1;
                try { exitCode = process.ExitCode; } catch { }
                throw new InvalidOperationException(
                    $"FFmpeg encerrou durante a inicialização (exit {exitCode}). {FirstErrorLine()}");
            }

            // A transição 0→1 é atômica. Se o callback Exited venceu a corrida e
            // mudou 0→-1, tratamos como falha de startup. Se nós vencermos 0→1,
            // qualquer saída posterior pertence a uma epoch já estabelecida e pode
            // ser publicada normalmente ao coordinator.
            if (Interlocked.CompareExchange(ref startupState, 1, 0) != 0)
            {
                var exitCode = -1;
                try { exitCode = process.ExitCode; } catch { }
                throw new InvalidOperationException(
                    $"FFmpeg encerrou na transição de inicialização (exit {exitCode}). {FirstErrorLine()}");
            }
        }
        catch
        {
            if (started)
                await KillAndWaitBoundedAsync(process);

            if (ReferenceEquals(_process, process)) _process = null;
            if (Interlocked.Read(ref _currentGeneration) == generation)
                Interlocked.CompareExchange(ref _currentGeneration, 0, generation);
            try { process.Dispose(); } catch { }
            throw;
        }
    }

    private static IntPtr TryCreateLifetimeJob()
    {
        if (!OperatingSystem.IsWindows()) return IntPtr.Zero;

        var handle = CreateJobObject(IntPtr.Zero, null);
        if (handle == IntPtr.Zero) return IntPtr.Zero;

        var info = new JobObjectExtendedLimitInformation();
        info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;

        var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformationClass, ptr, (uint)size))
            {
                CloseHandle(handle);
                return IntPtr.Zero;
            }

            return handle;
        }
        catch
        {
            try { CloseHandle(handle); } catch { }
            return IntPtr.Zero;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private void TryAssignToLifetimeJob(Process process)
    {
        if (_jobHandle == IntPtr.Zero || !OperatingSystem.IsWindows()) return;

        try
        {
            // Best-effort: vincula o FFmpeg ao ciclo de vida do CameraGuard.
            // O Gerenciador de Tarefas decide sozinho se exibirá a árvore aninhada.
            _ = AssignProcessToJobObject(_jobHandle, process.Handle);
        }
        catch
        {
            // Alguns hosts/ambientes podem impor outro Job Object. Não bloqueie a gravação.
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int jobObjectInformationClass,
        IntPtr lpJobObjectInformation,
        uint cbJobObjectInformationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private string FirstErrorLine()
    {
        lock (_stderr)
        {
            var first = _stderr.ToString()
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .FirstOrDefault(x => x.Length > 0);
            return string.IsNullOrWhiteSpace(first) ? "" : first;
        }
    }

    public async Task StopGracefullyAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var process = _process;
        if (process is null || process.HasExited) return;

        try
        {
            await process.StandardInput.WriteLineAsync("q");
            await process.StandardInput.FlushAsync();
        }
        catch
        {
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            var callerCancelled = cancellationToken.IsCancellationRequested;
            await KillAndWaitBoundedAsync(process);

            // Cancelamento do chamador continua sendo respeitado, mas só depois de
            // tentar limpar o processo filho. Timeout interno significa apenas que a
            // parada graciosa expirou e o fallback forçado foi usado.
            if (callerCancelled)
                cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static async Task KillAndWaitBoundedAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // O processo pode ter encerrado entre HasExited e Kill, ou o SO pode
            // recusar o kill. O cleanup ainda precisa permanecer bounded.
        }

        try
        {
            if (process.HasExited) return;
        }
        catch
        {
            return;
        }

        using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await process.WaitForExitAsync(waitCts.Token);
        }
        catch (OperationCanceledException) when (waitCts.IsCancellationRequested)
        {
            // Última barreira contra travamento em shutdown/startup com driver ruim.
        }
        catch
        {
            // Cleanup é best-effort; não deve mascarar a falha original nem travar o app.
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopGracefullyAsync(TimeSpan.FromSeconds(5));
        }
        catch { }
        _process?.Dispose();
        _process = null;
        Interlocked.Exchange(ref _currentGeneration, 0);

        var job = Interlocked.Exchange(ref _jobHandle, IntPtr.Zero);
        if (job != IntPtr.Zero)
        {
            try { CloseHandle(job); } catch { }
        }
    }
}
