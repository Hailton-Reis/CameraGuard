using System.Text.Json;

namespace CameraGuard.Infrastructure.Diagnostics;

public interface IAppLogger
{
    Task InfoAsync(string code, string message, object? data = null, CancellationToken ct = default);
    Task WarningAsync(string code, string message, object? data = null, CancellationToken ct = default);
    Task ErrorAsync(string code, string message, Exception? exception = null, object? data = null, CancellationToken ct = default);
}

public sealed class JsonLineAppLogger : IAppLogger, IDisposable
{
    private readonly string _logDirectory;
    private readonly SemaphoreSlim _gate = new(1,1);
    private readonly int _retentionDays;

    public JsonLineAppLogger(string logDirectory, int retentionDays = 14)
    {
        _logDirectory = logDirectory;
        _retentionDays = Math.Max(1, retentionDays);
        Directory.CreateDirectory(_logDirectory);
        PruneOldLogs();
    }

    public Task InfoAsync(string code, string message, object? data = null, CancellationToken ct = default)
        => WriteAsync("info",code,message,null,data,ct);

    public Task WarningAsync(string code, string message, object? data = null, CancellationToken ct = default)
        => WriteAsync("warning",code,message,null,data,ct);

    public Task ErrorAsync(string code, string message, Exception? exception = null, object? data = null, CancellationToken ct = default)
        => WriteAsync("error",code,message,exception,data,ct);

    private async Task WriteAsync(string level, string code, string message, Exception? exception, object? data, CancellationToken ct)
    {
        var entry = new
        {
            atUtc = DateTimeOffset.UtcNow,
            level,
            code,
            message,
            exception = exception?.ToString(),
            data
        };
        var json = JsonSerializer.Serialize(entry);
        var path = Path.Combine(_logDirectory,$"cameraguard-{DateTime.UtcNow:yyyy-MM-dd}.jsonl");
        await _gate.WaitAsync(ct);
        try
        {
            await File.AppendAllTextAsync(path,json + Environment.NewLine,ct);
        }
        finally { _gate.Release(); }
    }

    private void PruneOldLogs()
    {
        var cutoff = DateTime.UtcNow.Date.AddDays(-_retentionDays);
        foreach (var path in Directory.EnumerateFiles(_logDirectory,"cameraguard-*.jsonl"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(path) < cutoff) File.Delete(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public void Dispose() => _gate.Dispose();
}
