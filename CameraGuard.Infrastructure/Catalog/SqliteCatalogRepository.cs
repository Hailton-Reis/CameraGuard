using Microsoft.Data.Sqlite;

namespace CameraGuard.Infrastructure.Catalog;

public sealed class SqliteCatalogRepository
{
    private readonly string _connectionString;

    public SqliteCatalogRepository(string databasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public async Task InitializeAsync(string schemaSql, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = schemaSql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CreateSessionAsync(RecordingSessionRecord session, CancellationToken ct = default)
    {
        const string sql = """
        INSERT INTO recording_sessions
        (id, started_at_utc, ended_at_utc, status, root_path, day_key, stop_reason, created_at_utc)
        VALUES ($id,$start,$end,$status,$root,$day,$reason,$created);
        """;
        await ExecuteAsync(sql, ct,
            ("$id", session.Id), ("$start", Iso(session.StartedAtUtc)), ("$end", Iso(session.EndedAtUtc)),
            ("$status", session.Status), ("$root", session.RootPath), ("$day", session.DayKey),
            ("$reason", session.StopReason), ("$created", Iso(DateTimeOffset.UtcNow)));
    }

    public Task CompleteSessionAsync(string sessionId, DateTimeOffset endedUtc, string status, string? stopReason, CancellationToken ct = default)
        => ExecuteAsync("UPDATE recording_sessions SET ended_at_utc=$end,status=$status,stop_reason=$reason WHERE id=$id;", ct,
            ("$end",Iso(endedUtc)),("$status",status),("$reason",stopReason),("$id",sessionId));

    public async Task UpsertEpochAsync(EpochRecord epoch, CancellationToken ct = default)
    {
        const string sql = """
        INSERT INTO epochs
        (id,session_id,sequence_no,relative_path,started_at_utc,ended_at_utc,video_device_id,audio_device_id,
         capture_width,capture_height,capture_fps,encoder,status,created_at_utc)
        VALUES ($id,$session,$seq,$path,$start,$end,$video,$audio,$w,$h,$fps,$encoder,$status,$created)
        ON CONFLICT(id) DO UPDATE SET
          ended_at_utc=excluded.ended_at_utc,
          audio_device_id=excluded.audio_device_id,
          status=excluded.status;
        """;
        await ExecuteAsync(sql, ct,
            ("$id",epoch.Id),("$session",epoch.SessionId),("$seq",epoch.SequenceNo),("$path",epoch.RelativePath),
            ("$start",Iso(epoch.StartedAtUtc)),("$end",Iso(epoch.EndedAtUtc)),("$video",epoch.VideoDeviceId),
            ("$audio",epoch.AudioDeviceId),("$w",epoch.CaptureWidth),("$h",epoch.CaptureHeight),
            ("$fps",epoch.CaptureFps),("$encoder",epoch.Encoder),("$status",epoch.Status),("$created",Iso(DateTimeOffset.UtcNow)));
    }

    public Task CompleteEpochAsync(string epochId, DateTimeOffset endedUtc, string status, CancellationToken ct = default)
        => ExecuteAsync("UPDATE epochs SET ended_at_utc=$end,status=$status WHERE id=$id;", ct,
            ("$end",Iso(endedUtc)),("$status",status),("$id",epochId));

    public async Task<long> AddFragmentAsync(FragmentRecord f, CancellationToken ct = default)
    {
        const string sql = """
        INSERT INTO fragments
        (session_id,epoch_id,sequence_no,relative_path,started_at_utc,ended_at_utc,duration_ms,byte_size,status)
        VALUES ($session,$epoch,$seq,$path,$start,$end,$duration,$bytes,$status);
        SELECT last_insert_rowid();
        """;
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        Add(command,("$session",f.SessionId),("$epoch",f.EpochId),("$seq",f.SequenceNo),("$path",f.RelativePath),
            ("$start",Iso(f.StartedAtUtc)),("$end",Iso(f.EndedAtUtc)),("$duration",f.DurationMs),("$bytes",f.ByteSize),("$status",f.Status));
        return (long)(await command.ExecuteScalarAsync(ct) ?? 0L);
    }

    public async Task<long> AddProtectedRangeAsync(DateTimeOffset startUtc, DateTimeOffset endUtc, string? description, string source, CancellationToken ct = default)
    {
        if (endUtc <= startUtc) throw new ArgumentOutOfRangeException(nameof(endUtc));
        const string sql = """
        INSERT INTO protected_ranges(start_utc,end_utc,description,source,created_at_utc)
        VALUES ($start,$end,$description,$source,$created);
        SELECT last_insert_rowid();
        """;
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        Add(command,("$start",Iso(startUtc)),("$end",Iso(endUtc)),("$description",description),("$source",source),("$created",Iso(DateTimeOffset.UtcNow)));
        return (long)(await command.ExecuteScalarAsync(ct) ?? 0L);
    }

    public async Task<IReadOnlyList<RetentionCandidate>> GetRetentionCandidatesAsync(DateTimeOffset? endedBeforeUtc, int limit, CancellationToken ct = default)
    {
        const string sql = """
        SELECT f.id, s.day_key, f.epoch_id, f.relative_path, COALESCE(f.byte_size,0), f.ended_at_utc
        FROM fragments f
        JOIN recording_sessions s ON s.id=f.session_id
        WHERE f.status='complete'
          AND f.deleted_at_utc IS NULL
          AND f.ended_at_utc IS NOT NULL
          AND s.ended_at_utc IS NOT NULL
          AND ($before IS NULL OR f.ended_at_utc < $before)
          AND NOT EXISTS (
              SELECT 1 FROM protected_ranges p
              WHERE p.start_utc < f.ended_at_utc
                AND p.end_utc > f.started_at_utc
          )
        ORDER BY f.ended_at_utc ASC
        LIMIT $limit;
        """;
        var results = new List<RetentionCandidate>();
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        Add(command,("$before",Iso(endedBeforeUtc)),("$limit",limit));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(new RetentionCandidate(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt64(4), DateTimeOffset.Parse(reader.GetString(5))));
        }
        return results;
    }

    public async Task<IReadOnlyList<PlaybackFragmentRecord>> GetPlaybackFragmentsForDayAsync(string dayKey, CancellationToken ct = default)
    {
        const string sql = """
        SELECT s.day_key,e.id,e.sequence_no,e.relative_path,e.started_at_utc,
               f.sequence_no,f.relative_path,f.started_at_utc,f.ended_at_utc,COALESCE(f.duration_ms,0)
        FROM fragments f
        JOIN epochs e ON e.id=f.epoch_id
        JOIN recording_sessions s ON s.id=f.session_id
        WHERE s.day_key=$day
          AND f.status='complete'
          AND f.deleted_at_utc IS NULL
          AND f.ended_at_utc IS NOT NULL
        ORDER BY f.started_at_utc ASC,e.started_at_utc ASC,f.sequence_no ASC;
        """;
        var results = new List<PlaybackFragmentRecord>();
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$day", dayKey);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(new PlaybackFragmentRecord(
                reader.GetString(0),reader.GetString(1),reader.GetInt32(2),reader.GetString(3),DateTimeOffset.Parse(reader.GetString(4)),
                reader.GetInt32(5),reader.GetString(6),DateTimeOffset.Parse(reader.GetString(7)),DateTimeOffset.Parse(reader.GetString(8)),reader.GetInt64(9)));
        }
        return results;
    }

    public async Task MarkFragmentDeletedAsync(long fragmentId, string reason, long bytesReclaimed, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        string? path = null;
        await using (var q = connection.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT relative_path FROM fragments WHERE id=$id;";
            q.Parameters.AddWithValue("$id", fragmentId);
            path = (string?)await q.ExecuteScalarAsync(ct);
        }
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE fragments SET status='deleted', deleted_at_utc=$now WHERE id=$id;";
            update.Parameters.AddWithValue("$now", Iso(DateTimeOffset.UtcNow)!);
            update.Parameters.AddWithValue("$id", fragmentId);
            await update.ExecuteNonQueryAsync(ct);
        }
        await using (var log = connection.CreateCommand())
        {
            log.Transaction = tx;
            log.CommandText = "INSERT INTO retention_actions(fragment_id,occurred_at_utc,action,reason,relative_path,bytes_reclaimed) VALUES($id,$now,'delete',$reason,$path,$bytes);";
            Add(log,("$id",fragmentId),("$now",Iso(DateTimeOffset.UtcNow)),("$reason",reason),("$path",path),("$bytes",bytesReclaimed));
            await log.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public Task RecordDeviceEventAsync(string? sessionId, string deviceKind, string eventType, string? oldId, string? newId, string? details, CancellationToken ct = default)
    {
        const string sql = """
        INSERT INTO device_events(session_id,occurred_at_utc,device_kind,event_type,old_device_id,new_device_id,details)
        VALUES($session,$at,$kind,$type,$old,$new,$details);
        """;
        return ExecuteAsync(sql,ct,("$session",sessionId),("$at",Iso(DateTimeOffset.UtcNow)),("$kind",deviceKind),("$type",eventType),("$old",oldId),("$new",newId),("$details",details));
    }

    public Task RecordIncidentAsync(string? sessionId, string severity, string code, string message, CancellationToken ct = default)
    {
        const string sql = """
        INSERT INTO incidents(session_id,occurred_at_utc,severity,code,message)
        VALUES($session,$at,$severity,$code,$message);
        """;
        return ExecuteAsync(sql,ct,("$session",sessionId),("$at",Iso(DateTimeOffset.UtcNow)),("$severity",severity),("$code",code),("$message",message));
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        await pragma.ExecuteNonQueryAsync(ct);
        return connection;
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct, params (string Name, object? Value)[] values)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        Add(command, values);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static void Add(SqliteCommand command, params (string Name, object? Value)[] values)
    {
        foreach (var (name,value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    private static string? Iso(DateTimeOffset? value) => value?.ToUniversalTime().ToString("O");
}
