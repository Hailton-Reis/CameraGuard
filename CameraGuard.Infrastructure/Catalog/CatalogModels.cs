namespace CameraGuard.Infrastructure.Catalog;

public sealed record RecordingSessionRecord(
    string Id,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? EndedAtUtc,
    string Status,
    string RootPath,
    string DayKey,
    string? StopReason = null);

public sealed record EpochRecord(
    string Id,
    string SessionId,
    int SequenceNo,
    string RelativePath,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? EndedAtUtc,
    string? VideoDeviceId,
    string? AudioDeviceId,
    int? CaptureWidth,
    int? CaptureHeight,
    double? CaptureFps,
    string? Encoder,
    string Status);

public sealed record FragmentRecord(
    long Id,
    string SessionId,
    string EpochId,
    int SequenceNo,
    string RelativePath,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? EndedAtUtc,
    long? DurationMs,
    long? ByteSize,
    string Status,
    DateTimeOffset? DeletedAtUtc = null);

public sealed record ProtectedRangeRecord(
    long Id,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    string? Description,
    string Source,
    DateTimeOffset CreatedAtUtc);

public sealed record RetentionCandidate(
    long FragmentId,
    string DayKey,
    string EpochId,
    string RelativePath,
    long ByteSize,
    DateTimeOffset EndedAtUtc);

public sealed record PlaybackFragmentRecord(
    string DayKey,
    string EpochId,
    int EpochSequenceNo,
    string EpochRelativePath,
    DateTimeOffset EpochStartedAtUtc,
    int FragmentSequenceNo,
    string FragmentRelativePath,
    DateTimeOffset FragmentStartedAtUtc,
    DateTimeOffset FragmentEndedAtUtc,
    long DurationMs);
