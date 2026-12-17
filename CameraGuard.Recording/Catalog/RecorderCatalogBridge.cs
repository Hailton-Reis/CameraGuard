using CameraGuard.Infrastructure.Catalog;

namespace CameraGuard.Recording.Catalog;

public sealed class RecorderCatalogBridge
{
    private readonly SqliteCatalogRepository _catalog;

    public RecorderCatalogBridge(SqliteCatalogRepository catalog) => _catalog = catalog;

    public Task SessionStartedAsync(string sessionId, DateTimeOffset startedUtc, string rootPath, string dayKey, CancellationToken ct = default)
        => _catalog.CreateSessionAsync(new RecordingSessionRecord(sessionId, startedUtc.ToUniversalTime(), null, "recording", rootPath, dayKey), ct);

    public Task SessionEndedAsync(string sessionId, DateTimeOffset endedUtc, string reason, bool faulted, CancellationToken ct = default)
        => _catalog.CompleteSessionAsync(sessionId,endedUtc.ToUniversalTime(),faulted ? "faulted" : "complete",reason,ct);

    public Task EpochStartedAsync(
        string epochId, string sessionId, int sequenceNo, string relativePath,
        DateTimeOffset startedUtc, string? videoDeviceId, string? audioDeviceId,
        int width, int height, double fps, string encoder, CancellationToken ct = default)
        => _catalog.UpsertEpochAsync(new EpochRecord(epochId, sessionId, sequenceNo, relativePath, startedUtc.ToUniversalTime(), null,
            videoDeviceId, audioDeviceId, width, height, fps, encoder, "recording"), ct);

    public Task EpochEndedAsync(string epochId, DateTimeOffset endedUtc, bool faulted, CancellationToken ct = default)
        => _catalog.CompleteEpochAsync(epochId,endedUtc.ToUniversalTime(),faulted ? "faulted" : "complete",ct);

    public Task DeviceSwitchAsync(string sessionId, string kind, string? oldId, string? newId, string reason, CancellationToken ct = default)
        => _catalog.RecordDeviceEventAsync(sessionId, kind, "switch", oldId, newId, reason, ct);

    public Task IncidentAsync(string? sessionId, string severity, string code, string message, CancellationToken ct = default)
        => _catalog.RecordIncidentAsync(sessionId,severity,code,message,ct);
}
