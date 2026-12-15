using System.Text.Json;
using System.Windows.Forms;
using CameraGuard.Core.Configuration;


namespace CameraGuard.App.Diagnostics;


/// <summary>
/// R016.4: captura best-effort de falhas não tratadas. Não substitui os logs funcionais;
/// registra o último recurso para permitir diagnóstico posterior sem exigir reprodução
/// manual do problema no mesmo momento em que ele ocorreu.
/// </summary>
public sealed class RuntimeFaultMonitor : IDisposable
{
    private const string CurrentPatch = "R016.13";
    private readonly string _localLogPath;
    private readonly StorageSettings _storage;
    private readonly object _gate = new();
    private bool _started;


    public RuntimeFaultMonitor(string appData, StorageSettings storage)
    {
        _storage = storage;
        var logs = Path.Combine(appData, "logs");
        Directory.CreateDirectory(logs);
        _localLogPath = Path.Combine(logs, "runtime-faults.jsonl");
    }


    public void Start()
    {
        if (_started) return;
        _started = true;
        Application.ThreadException += OnThreadException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        WriteEvent("runtime.monitor.started", null, isTerminating: false);
    }


    private void OnThreadException(object? sender, ThreadExceptionEventArgs e)
        => WriteEvent("winforms.thread-exception", e.Exception, isTerminating: false);


    private void OnUnhandledException(object? sender, UnhandledExceptionEventArgs e)
        => WriteEvent(
            "appdomain.unhandled-exception",
            e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "Unhandled exception sem objeto."),
            e.IsTerminating);


    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteEvent("task.unobserved-exception", e.Exception, isTerminating: false);
        e.SetObserved();
    }


    private void WriteEvent(string source, Exception? exception, bool isTerminating)
    {
        try
        {
            var entry = new
            {
                atUtc = DateTimeOffset.UtcNow,
                patch = CurrentPatch,
                source,
                isTerminating,
                processId = Environment.ProcessId,
                managedThreadId = Environment.CurrentManagedThreadId,
                exceptionType = exception?.GetType().FullName,
                message = Sanitize(exception?.Message),
                stackTrace = Sanitize(exception?.ToString())
            };


            var line = JsonSerializer.Serialize(entry) + Environment.NewLine;
            AppendLine(_localLogPath, line);
            TryMirror(line);
        }
        catch
        {
            // O capturador de última chance nunca pode provocar outra falha fatal.
        }
    }


    private void TryMirror(string line)
    {
        try
        {
            if (!_storage.BackupEnabled || string.IsNullOrWhiteSpace(_storage.BackupDirectory)) return;
            var directory = Path.Combine(_storage.BackupDirectory, "CameraGuard", "Diagnostics");
            Directory.CreateDirectory(directory);
            AppendLine(Path.Combine(directory, "runtime-faults.jsonl"), line);
        }
        catch
        {
        }
    }


    private void AppendLine(string path, string line)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, line);
        }
    }


    private string? Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        var result = value;


        try
        {
            if (!string.IsNullOrWhiteSpace(_storage.RootDirectory))
                result = result.Replace(_storage.RootDirectory, "[REDACTED_ROOT]", StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(_storage.BackupDirectory))
                result = result.Replace(_storage.BackupDirectory, "[REDACTED_BACKUP]", StringComparison.OrdinalIgnoreCase);


            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(profile))
                result = result.Replace(profile, "[REDACTED_PROFILE]", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
        }


        return result;
    }


    public void Dispose()
    {
        if (!_started) return;
        _started = false;
        Application.ThreadException -= OnThreadException;
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
    }
}