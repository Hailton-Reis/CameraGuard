using System.Text.Json;
using CameraGuard.Infrastructure.Diagnostics;
using Microsoft.Data.Sqlite;

namespace CameraGuard.Infrastructure.Catalog;

public sealed record CatalogMigration(int Version, string Name, string Sql);

public static class CatalogMigrations
{
    // R016.5 introduces the framework without changing the effective schema.
    // Future incompatible changes must be appended here in strictly sequential versions.
    public const int SupportedSchemaVersion = 8;
    public static IReadOnlyList<CatalogMigration> All { get; } = [];
}

public sealed record CatalogMigrationStatus(
    DateTimeOffset GeneratedAtUtc,
    int InitialVersion,
    int CurrentVersion,
    int SupportedVersion,
    IReadOnlyList<int> AppliedVersions,
    string? BackupPath,
    string IntegrityCheck,
    string Status);

/// <summary>
/// Applies catalog migrations transactionally, with a database backup before the first
/// pending migration and a SQLite quick_check before recording success. In R016.5 the
/// migration list is intentionally empty: the goal is to establish the safe path before
/// any incompatible schema change is introduced.
/// </summary>
public sealed class CatalogMigrationService
{
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly string _backupDirectory;
    private readonly string _diagnosticsDirectory;
    private readonly IAppLogger _log;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public CatalogMigrationService(
        string databasePath,
        string backupDirectory,
        string diagnosticsDirectory,
        IAppLogger log)
    {
        _databasePath = databasePath;
        _backupDirectory = backupDirectory;
        _diagnosticsDirectory = diagnosticsDirectory;
        _log = log;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public async Task<CatalogMigrationStatus> ApplyPendingAsync(CancellationToken ct = default)
    {
        var initialVersion = -1;
        string? backupPath = null;
        var applied = new List<int>();

        try
        {
            if (!File.Exists(_databasePath))
                throw new FileNotFoundException("catalog.db não existe após a inicialização do schema.", _databasePath);

            initialVersion = await ReadSchemaVersionAsync(ct).ConfigureAwait(false);
            if (initialVersion > CatalogMigrations.SupportedSchemaVersion)
                throw new InvalidOperationException(
                    $"O catálogo usa schema v{initialVersion}, mais novo que o suportado por esta build (v{CatalogMigrations.SupportedSchemaVersion}). Downgrade bloqueado.");

            var pending = CatalogMigrations.All
                .Where(x => x.Version > initialVersion)
                .OrderBy(x => x.Version)
                .ToArray();

            ValidateSequence(initialVersion, pending);

            if (pending.Length > 0)
            {
                await CheckpointWalAsync(ct).ConfigureAwait(false);
                backupPath = CreateBackup(initialVersion);
                PruneBackups(keep: 5);
            }

            var current = initialVersion;
            foreach (var migration in pending)
            {
                ct.ThrowIfCancellationRequested();
                await ApplyOneAsync(migration, ct).ConfigureAwait(false);
                current = migration.Version;
                applied.Add(current);
                await _log.InfoAsync(
                    "catalog.migration.applied",
                    $"Migração do catálogo aplicada: v{migration.Version} — {migration.Name}.",
                    new { migration.Version, migration.Name }, ct).ConfigureAwait(false);
            }

            current = await ReadSchemaVersionAsync(ct).ConfigureAwait(false);
            var integrity = await QuickCheckAsync(ct).ConfigureAwait(false);
            var status = string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase) ? "PASS" : "FAIL";
            var report = new CatalogMigrationStatus(
                DateTimeOffset.UtcNow,
                initialVersion,
                current,
                CatalogMigrations.SupportedSchemaVersion,
                applied,
                backupPath,
                integrity,
                status);

            await SaveReportAsync(report, ct).ConfigureAwait(false);
            if (status != "PASS")
                throw new InvalidDataException($"SQLite quick_check retornou: {integrity}");

            await _log.InfoAsync(
                "catalog.migration.completed",
                $"Catálogo validado em schema v{current}; {applied.Count} migração(ões) aplicada(s).",
                new { initialVersion, currentVersion = current, applied, integrity }, ct).ConfigureAwait(false);
            return report;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await SaveFailureReportAsync(initialVersion, backupPath, applied, ex, CancellationToken.None).ConfigureAwait(false);
            await _log.ErrorAsync(
                "catalog.migration.failed",
                "Falha ao validar/aplicar migrações do catálogo. A inicialização será interrompida para preservar os dados.",
                ex,
                new { initialVersion, backupPath, applied },
                CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<int> ReadSchemaVersionAsync(CancellationToken ct)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM app_meta WHERE key='schema_version' LIMIT 1;";
        var raw = (string?)await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (!int.TryParse(raw, out var version) || version < 1)
            throw new InvalidDataException("app_meta.schema_version ausente ou inválido.");
        return version;
    }

    private async Task ApplyOneAsync(CatalogMigration migration, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = migration.Sql;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var version = connection.CreateCommand())
        {
            version.Transaction = tx;
            version.CommandText = "UPDATE app_meta SET value=$version WHERE key='schema_version';";
            version.Parameters.AddWithValue("$version", migration.Version.ToString());
            if (await version.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                throw new InvalidDataException("Não foi possível atualizar app_meta.schema_version.");
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task CheckpointWalAsync(CancellationToken ct)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(FULL);";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<string> QuickCheckAsync(CancellationToken ct)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        return (string?)await command.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? "sem resposta";
    }

    private string CreateBackup(int currentVersion)
    {
        Directory.CreateDirectory(_backupDirectory);
        var path = Path.Combine(
            _backupDirectory,
            $"catalog-before-v{currentVersion + 1}-{DateTime.Now:yyyyMMdd-HHmmss}.db");
        File.Copy(_databasePath, path, overwrite: false);
        return path;
    }

    private void PruneBackups(int keep)
    {
        try
        {
            if (!Directory.Exists(_backupDirectory)) return;
            foreach (var path in Directory.EnumerateFiles(_backupDirectory, "catalog-before-v*.db")
                         .OrderByDescending(File.GetLastWriteTimeUtc)
                         .Skip(Math.Max(1, keep)))
            {
                try { File.Delete(path); } catch { }
            }
        }
        catch
        {
        }
    }

    private static void ValidateSequence(int currentVersion, IReadOnlyList<CatalogMigration> pending)
    {
        var expected = currentVersion + 1;
        foreach (var migration in pending)
        {
            if (migration.Version != expected)
                throw new InvalidOperationException(
                    $"Sequência de migrations inválida: esperado v{expected}, encontrado v{migration.Version} ({migration.Name}).");
            if (string.IsNullOrWhiteSpace(migration.Sql))
                throw new InvalidOperationException($"Migration v{migration.Version} não possui SQL.");
            expected++;
        }
    }

    private async Task SaveReportAsync(CatalogMigrationStatus report, CancellationToken ct)
    {
        Directory.CreateDirectory(_diagnosticsDirectory);
        var json = JsonSerializer.Serialize(report, JsonOptions);
        await WriteAtomicAsync(Path.Combine(_diagnosticsDirectory, "catalog-migration-latest.json"), json, ct).ConfigureAwait(false);
    }

    private async Task SaveFailureReportAsync(
        int initialVersion,
        string? backupPath,
        IReadOnlyList<int> applied,
        Exception ex,
        CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(_diagnosticsDirectory);
            var payload = new
            {
                generatedAtUtc = DateTimeOffset.UtcNow,
                initialVersion,
                supportedVersion = CatalogMigrations.SupportedSchemaVersion,
                appliedVersions = applied,
                backupPath,
                status = "FAIL",
                error = ex.Message
            };
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            await WriteAtomicAsync(Path.Combine(_diagnosticsDirectory, "catalog-migration-latest.json"), json, ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static async Task WriteAtomicAsync(string path, string content, CancellationToken ct)
    {
        var partial = path + ".partial";
        await File.WriteAllTextAsync(partial, content, ct).ConfigureAwait(false);
        File.Move(partial, path, overwrite: true);
    }
}
