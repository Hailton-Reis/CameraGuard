using System.Text.Json;
using CameraGuard.Core.Configuration;
using CameraGuard.Infrastructure.Configuration;
using CameraGuard.Infrastructure.Diagnostics;
using Microsoft.Data.Sqlite;

namespace CameraGuard.Infrastructure.Storage;

public sealed record StorageRootMigrationRequest(
    string SourceRoot,
    string TargetRoot,
    DateTimeOffset RequestedAtUtc,
    string Patch);

public sealed record StorageRootMigrationResult(
    DateTimeOffset GeneratedAtUtc,
    string Patch,
    string Status,
    string SourceRoot,
    string TargetRoot,
    long FilesCopied,
    long BytesCopied,
    string? CatalogBackupPath,
    bool SourceCleanupPending,
    string? Error);

/// <summary>
/// R016.7: migração transacional da pasta base. A UI apenas agenda a mudança; a cópia
/// acontece no próximo startup, antes de StorageLayout/catálogo/recorder serem compostos.
/// A origem nunca é removida antes de a mídia ser copiada/verificada e a nova configuração
/// ser persistida. Em falha pré-commit, a configuração antiga permanece ativa.
/// </summary>
public sealed class StorageRootMigrationService
{
    private const string CurrentPatch = "R016.7";
    private const string RequestFileName = "storage-root-migration-request.json";
    private const string ReportFileName = "storage-root-migration-latest.json";

    private readonly string _appData;
    private readonly string _databasePath;
    private readonly string _diagnosticsDirectory;
    private readonly IAppLogger _log;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public StorageRootMigrationService(
        string appData,
        string databasePath,
        string diagnosticsDirectory,
        IAppLogger log)
    {
        _appData = appData;
        _databasePath = databasePath;
        _diagnosticsDirectory = diagnosticsDirectory;
        _log = log;
    }

    public string RequestPath => Path.Combine(_appData, RequestFileName);

    public async Task QueueAsync(string sourceRoot, string targetRoot, CancellationToken ct = default)
    {
        var source = Normalize(sourceRoot);
        var target = Normalize(targetRoot);
        ValidateRootPair(source, target);
        var sourceRecordings = Path.Combine(source, "Gravacoes");
        var targetRecordings = Path.Combine(target, "Gravacoes");
        var sourceHasRecordings = HasContent(sourceRecordings);
        var targetHasRecordings = HasContent(targetRecordings);
        if (sourceHasRecordings && targetHasRecordings)
            throw new IOException(
                "A pasta atual e o novo destino possuem gravações. Para evitar mistura/sobrescrita, esvazie um dos lados antes de continuar.");

        // Se o usuário já moveu manualmente a árvore Gravacoes e a origem ficou vazia,
        // permita agendar a adoção da árvore existente no próximo startup.
        await EnsureTargetReadyAsync(target, allowExistingRecordings: !sourceHasRecordings, ct: ct).ConfigureAwait(false);

        var request = new StorageRootMigrationRequest(source, target, DateTimeOffset.UtcNow, CurrentPatch);
        Directory.CreateDirectory(_appData);
        await WriteAtomicAsync(RequestPath, JsonSerializer.Serialize(request, JsonOptions), ct).ConfigureAwait(false);

        await _log.InfoAsync(
            "storage.root.migration.requested",
            "Mudança da pasta base agendada para o próximo início do CameraGuard.",
            new { sourceRoot = source, targetRoot = target, request.RequestedAtUtc, request.Patch },
            ct).ConfigureAwait(false);
    }

    public async Task<StorageRootMigrationResult?> ProcessPendingAsync(
        AppSettings settings,
        SettingsStore settingsStore,
        CancellationToken ct = default)
    {
        if (!File.Exists(RequestPath)) return null;

        StorageRootMigrationRequest? request = null;
        string? stageRoot = null;
        string? catalogBackupPath = null;
        var filesCopied = 0L;
        var bytesCopied = 0L;

        try
        {
            request = JsonSerializer.Deserialize<StorageRootMigrationRequest>(
                await File.ReadAllTextAsync(RequestPath, ct).ConfigureAwait(false), JsonOptions)
                ?? throw new InvalidDataException("Pedido de migração da pasta base está vazio.");

            var sourceRoot = Normalize(request.SourceRoot);
            var targetRoot = Normalize(request.TargetRoot);
            var configuredRoot = Normalize(settings.Storage.RootDirectory);

            if (PathEquals(configuredRoot, targetRoot))
            {
                TryDeleteFile(RequestPath);
                var alreadyCommitted = new StorageRootMigrationResult(
                    DateTimeOffset.UtcNow, CurrentPatch, "PASS", sourceRoot, targetRoot,
                    0, 0, null, false, null);
                await SaveReportAsync(alreadyCommitted, ct).ConfigureAwait(false);
                return alreadyCommitted;
            }

            if (!PathEquals(configuredRoot, sourceRoot))
                throw new InvalidOperationException(
                    "O pedido de migração não corresponde à pasta base atualmente configurada. Nenhum dado foi movido.");

            ValidateRootPair(sourceRoot, targetRoot);
            var sourceRecordings = Path.Combine(sourceRoot, "Gravacoes");
            var destinationRecordings = Path.Combine(targetRoot, "Gravacoes");
            var sourceHasRecordings = HasContent(sourceRecordings);
            var targetHasRecordings = HasContent(destinationRecordings);

            if (sourceHasRecordings && targetHasRecordings)
                throw new IOException(
                    "A pasta atual e o novo destino possuem gravações. A migração foi cancelada para evitar mistura/sobrescrita.");

            await EnsureTargetReadyAsync(targetRoot, allowExistingRecordings: !sourceHasRecordings, ct: ct).ConfigureAwait(false);

            await _log.InfoAsync(
                "storage.root.migration.started",
                "Migração da pasta base iniciada antes da composição dos serviços de gravação.",
                new { sourceRoot, targetRoot, sourceHasRecordings, targetHasRecordings }, ct).ConfigureAwait(false);

            catalogBackupPath = await BackupCatalogAsync(ct).ConfigureAwait(false);

            // A árvore já pode ter sido movida manualmente. Como o catálogo armazena
            // caminhos relativos à raiz, se a origem estiver vazia podemos adotar o destino
            // existente sem recopiá-lo.
            if (!sourceHasRecordings && targetHasRecordings)
            {
                var adopted = CountTree(destinationRecordings);
                filesCopied = adopted.Files;
                bytesCopied = adopted.Bytes;

                settings.Storage.RootDirectory = targetRoot;
                await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);
                TryDeleteFile(RequestPath);

                var adoptedResult = new StorageRootMigrationResult(
                    DateTimeOffset.UtcNow,
                    CurrentPatch,
                    "PASS",
                    sourceRoot,
                    targetRoot,
                    filesCopied,
                    bytesCopied,
                    catalogBackupPath,
                    false,
                    null);
                await SaveReportAsync(adoptedResult, ct).ConfigureAwait(false);
                await _log.InfoAsync(
                    "storage.root.migration.adopted-existing",
                    "Árvore Gravacoes já existente no destino foi adotada sem recópia porque a origem estava vazia.",
                    new { sourceRoot, targetRoot, filesCopied, bytesCopied, catalogBackupPath },
                    ct).ConfigureAwait(false);
                return adoptedResult;
            }

            stageRoot = Path.Combine(targetRoot, $".cameraguard-migration-{Guid.NewGuid():N}");
            var stageRecordings = Path.Combine(stageRoot, "Gravacoes");

            Directory.CreateDirectory(stageRecordings);
            if (Directory.Exists(sourceRecordings))
            {
                var copy = await CopyTreeVerifiedAsync(sourceRecordings, stageRecordings, ct).ConfigureAwait(false);
                filesCopied = copy.Files;
                bytesCopied = copy.Bytes;
            }

            if (Directory.Exists(destinationRecordings))
            {
                if (Directory.EnumerateFileSystemEntries(destinationRecordings).Any())
                    throw new IOException("A pasta Gravacoes do destino já contém arquivos. A migração foi cancelada para evitar mistura/sobrescrita.");
                Directory.Delete(destinationRecordings, recursive: true);
            }

            // Commit de mídia: stage e destino estão no mesmo volume/raiz, então a promoção
            // final usa rename de diretório em vez de copiar diretamente sobre o destino.
            Directory.Move(stageRecordings, destinationRecordings);
            TryDeleteDirectory(stageRoot);
            stageRoot = null;

            try
            {
                settings.Storage.RootDirectory = targetRoot;
                await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);
            }
            catch
            {
                settings.Storage.RootDirectory = sourceRoot;
                TryDeleteDirectory(destinationRecordings);
                throw;
            }

            TryDeleteFile(RequestPath);

            var cleanupPending = false;
            if (Directory.Exists(sourceRecordings))
            {
                try
                {
                    Directory.Delete(sourceRecordings, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    cleanupPending = true;
                    await _log.WarningAsync(
                        "storage.root.migration.cleanup-warning",
                        "A nova pasta base já foi confirmada, mas a cópia antiga de Gravacoes não pôde ser removida automaticamente.",
                        new { sourceRecordings, ex.Message }, CancellationToken.None).ConfigureAwait(false);
                }
            }

            var result = new StorageRootMigrationResult(
                DateTimeOffset.UtcNow,
                CurrentPatch,
                "PASS",
                sourceRoot,
                targetRoot,
                filesCopied,
                bytesCopied,
                catalogBackupPath,
                cleanupPending,
                null);
            await SaveReportAsync(result, ct).ConfigureAwait(false);
            await _log.InfoAsync(
                "storage.root.migration.completed",
                "Migração da pasta base concluída e configuração promovida para o novo destino.",
                new { filesCopied, bytesCopied, cleanupPending, catalogBackupPath }, ct).ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (stageRoot is not null) TryDeleteDirectory(stageRoot);
            throw;
        }
        catch (Exception ex)
        {
            if (stageRoot is not null) TryDeleteDirectory(stageRoot);
            var source = request?.SourceRoot ?? settings.Storage.RootDirectory;
            var target = request?.TargetRoot ?? string.Empty;
            var result = new StorageRootMigrationResult(
                DateTimeOffset.UtcNow,
                CurrentPatch,
                "FAIL",
                source,
                target,
                filesCopied,
                bytesCopied,
                catalogBackupPath,
                false,
                ex.Message);
            await SaveReportAsync(result, CancellationToken.None).ConfigureAwait(false);
            await _log.ErrorAsync(
                "storage.root.migration.failed",
                "A migração da pasta base falhou antes de poder ser confirmada. A configuração antiga foi preservada.",
                ex,
                new { sourceRoot = source, targetRoot = target, catalogBackupPath },
                CancellationToken.None).ConfigureAwait(false);
            return result;
        }
    }

    private async Task<string?> BackupCatalogAsync(CancellationToken ct)
    {
        if (!File.Exists(_databasePath)) return null;

        var backupDirectory = Path.Combine(_appData, "storage-migration-backups");
        Directory.CreateDirectory(backupDirectory);
        var backupPath = Path.Combine(backupDirectory, $"catalog-before-storage-root-{DateTime.Now:yyyyMMdd-HHmmss}.db");

        var sourceCs = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private
        }.ToString();
        var destinationCs = new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        }.ToString();

        await using var source = new SqliteConnection(sourceCs);
        await using var destination = new SqliteConnection(destinationCs);
        await source.OpenAsync(ct).ConfigureAwait(false);
        await destination.OpenAsync(ct).ConfigureAwait(false);
        source.BackupDatabase(destination);

        foreach (var stale in Directory.EnumerateFiles(backupDirectory, "catalog-before-storage-root-*.db")
                     .OrderByDescending(File.GetCreationTimeUtc)
                     .Skip(3))
            TryDeleteFile(stale);

        return backupPath;
    }

    private static async Task<(long Files, long Bytes)> CopyTreeVerifiedAsync(
        string sourceRoot,
        string destinationRoot,
        CancellationToken ct)
    {
        long files = 0;
        long bytes = 0;
        var stack = new Stack<(DirectoryInfo Source, string Destination)>();
        stack.Push((new DirectoryInfo(sourceRoot), destinationRoot));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (source, destination) = stack.Pop();
            if ((source.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"A migração não segue junction/symlink: {source.FullName}");

            Directory.CreateDirectory(destination);

            foreach (var file in source.EnumerateFiles())
            {
                ct.ThrowIfCancellationRequested();
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"A migração não segue link de arquivo: {file.FullName}");

                var target = Path.Combine(destination, file.Name);
                await using (var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan))
                await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan))
                    await input.CopyToAsync(output, 1024 * 1024, ct).ConfigureAwait(false);

                var copied = new FileInfo(target);
                if (copied.Length != file.Length)
                    throw new IOException($"Verificação de tamanho falhou para {file.Name}.");
                File.SetLastWriteTimeUtc(target, file.LastWriteTimeUtc);
                files++;
                bytes += file.Length;
            }

            foreach (var child in source.EnumerateDirectories())
                stack.Push((child, Path.Combine(destination, child.Name)));
        }

        return (files, bytes);
    }

    private static async Task EnsureTargetReadyAsync(
        string targetRoot,
        bool allowExistingRecordings,
        CancellationToken ct)
    {
        Directory.CreateDirectory(targetRoot);
        var targetRecordings = Path.Combine(targetRoot, "Gravacoes");
        if (!allowExistingRecordings && HasContent(targetRecordings))
            throw new IOException("O destino já possui uma pasta Gravacoes com conteúdo.");

        var probe = Path.Combine(targetRoot, $".cameraguard-migration-write-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(probe, "ok", ct).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteFile(probe);
        }
    }

    private static bool HasContent(string directory)
        => Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any();


    private static (long Files, long Bytes) CountTree(string root)
    {
        long files = 0;
        long bytes = 0;
        if (!Directory.Exists(root)) return (0, 0);

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var info = new FileInfo(file);
            files++;
            bytes += info.Length;
        }

        return (files, bytes);
    }


    private static void ValidateRootPair(string sourceRoot, string targetRoot)
    {
        if (PathEquals(sourceRoot, targetRoot))
            throw new InvalidOperationException("A nova pasta base é igual à atual.");
        if (IsInside(targetRoot, sourceRoot) || IsInside(sourceRoot, targetRoot))
            throw new InvalidOperationException("A pasta atual e a nova pasta base não podem ficar uma dentro da outra.");
    }

    private async Task SaveReportAsync(StorageRootMigrationResult report, CancellationToken ct)
    {
        Directory.CreateDirectory(_diagnosticsDirectory);
        await WriteAtomicAsync(
            Path.Combine(_diagnosticsDirectory, ReportFileName),
            JsonSerializer.Serialize(report, JsonOptions),
            ct).ConfigureAwait(false);
    }

    private static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Pasta base vazia.", nameof(path));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
    }

    private static bool PathEquals(string left, string right)
        => string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);

    private static bool IsInside(string candidate, string parent)
    {
        var normalizedCandidate = Normalize(candidate) + Path.DirectorySeparatorChar;
        var normalizedParent = Normalize(parent) + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(normalizedParent, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task WriteAtomicAsync(string path, string content, CancellationToken ct)
    {
        var partial = path + ".partial";
        await File.WriteAllTextAsync(partial, content, ct).ConfigureAwait(false);
        File.Move(partial, path, overwrite: true);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
