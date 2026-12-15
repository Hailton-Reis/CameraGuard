using Microsoft.Data.Sqlite;

namespace CameraGuard.Infrastructure.Catalog;

public sealed record AbandonedSessionRecord(string Id, string DayKey, string RootPath, DateTimeOffset StartedAtUtc);
public sealed record AbandonedEpochRecord(string Id, string SessionId, int SequenceNo, string RelativePath, DateTimeOffset StartedAtUtc);
public sealed record PrunableEpochRecord(string Id, string DayKey, string RelativePath);

/// <summary>
/// Queries de recuperação/manutenção mantidas separadas do repositório principal
/// para reduzir o risco de afetar o caminho normal de gravação.
/// </summary>
public sealed class CatalogRecoveryRepository
{
    private readonly string _connectionString;

    public CatalogRecoveryRepository(string databasePath)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public async Task<IReadOnlyList<AbandonedSessionRecord>> GetAbandonedSessionsAsync(CancellationToken ct = default)
    {
        const string sql = """
        SELECT id,day_key,root_path,started_at_utc
        FROM recording_sessions
        WHERE ended_at_utc IS NULL
          AND status IN ('recording','starting')
        ORDER BY started_at_utc ASC;
        """;
        var list = new List<AbandonedSessionRecord>();
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),DateTimeOffset.Parse(r.GetString(3))));
        return list;
    }

    public async Task<IReadOnlyList<AbandonedEpochRecord>> GetOpenEpochsAsync(string sessionId, CancellationToken ct = default)
    {
        const string sql = """
        SELECT id,session_id,sequence_no,relative_path,started_at_utc
        FROM epochs
        WHERE session_id=$session
          AND ended_at_utc IS NULL
          AND status='recording'
        ORDER BY sequence_no ASC;
        """;
        var list = new List<AbandonedEpochRecord>();
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$session",sessionId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new(r.GetString(0),r.GetString(1),r.GetInt32(2),r.GetString(3),DateTimeOffset.Parse(r.GetString(4))));
        return list;
    }

    public async Task MarkEpochInterruptedAsync(string epochId, DateTimeOffset endedUtc, CancellationToken ct = default)
    {
        await ExecuteAsync("UPDATE epochs SET ended_at_utc=$end,status='faulted' WHERE id=$id AND ended_at_utc IS NULL;",ct,
            ("$end",endedUtc.ToUniversalTime().ToString("O")),("$id",epochId));
    }

    public async Task MarkSessionInterruptedAsync(string sessionId, DateTimeOffset endedUtc, CancellationToken ct = default)
    {
        await ExecuteAsync("UPDATE recording_sessions SET ended_at_utc=$end,status='faulted',stop_reason='unclean-shutdown' WHERE id=$id AND ended_at_utc IS NULL;",ct,
            ("$end",endedUtc.ToUniversalTime().ToString("O")),("$id",sessionId));
    }

    public async Task RecordBootRecoveryIncidentAsync(string sessionId, string message, CancellationToken ct = default)
    {
        const string sql = """
        INSERT INTO incidents(session_id,occurred_at_utc,severity,code,message,recovered_at_utc)
        VALUES($session,$now,'warning','boot.recovery',$message,$now);
        """;
        var now = DateTimeOffset.UtcNow.ToString("O");
        await ExecuteAsync(sql,ct,("$session",sessionId),("$now",now),("$message",message));
    }

    public async Task<IReadOnlyList<PrunableEpochRecord>> GetPrunableEpochsAsync(int limit = 256, CancellationToken ct = default)
    {
        const string sql = """
        SELECT e.id,s.day_key,e.relative_path
        FROM epochs e
        JOIN recording_sessions s ON s.id=e.session_id
        WHERE e.status <> 'recording'
          AND s.ended_at_utc IS NOT NULL
          AND e.status <> 'pruned'
          AND NOT EXISTS (
              SELECT 1 FROM fragments f
              WHERE f.epoch_id=e.id
                AND f.deleted_at_utc IS NULL
                AND f.status='complete'
          )
        ORDER BY COALESCE(e.ended_at_utc,e.started_at_utc) ASC
        LIMIT $limit;
        """;
        var list = new List<PrunableEpochRecord>();
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$limit",limit);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(new(r.GetString(0),r.GetString(1),r.GetString(2)));
        return list;
    }

    public async Task MarkEpochPrunedAsync(string epochId, string details, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
        await using (var update = c.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE epochs SET status='pruned' WHERE id=$id AND status<>'recording';";
            update.Parameters.AddWithValue("$id",epochId);
            await update.ExecuteNonQueryAsync(ct);
        }
        await using (var log = c.CreateCommand())
        {
            log.Transaction = tx;
            log.CommandText = "INSERT INTO epoch_maintenance_actions(epoch_id,occurred_at_utc,action,details) VALUES($id,$now,'prune',$details);";
            log.Parameters.AddWithValue("$id",epochId);
            log.Parameters.AddWithValue("$now",DateTimeOffset.UtcNow.ToString("O"));
            log.Parameters.AddWithValue("$details",details);
            await log.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct);
        await using var pragma = c.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        await pragma.ExecuteNonQueryAsync(ct);
        return c;
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name,value) in args) cmd.Parameters.AddWithValue(name,value);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
