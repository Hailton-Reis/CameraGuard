using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using CameraGuard.Core.Configuration;
using CameraGuard.Infrastructure.Diagnostics;

namespace CameraGuard.Infrastructure.Storage;

public sealed record CloudArchiveStatus(
    bool Enabled,
    string? ArchiveRoot,
    int PendingFiles,
    long PendingBytes,
    long LocalBufferBytes,
    DateTimeOffset? LastSyncUtc,
    string? LastArchivedFile,
    string? LastError);

/// <summary>
/// Arquivamento contínuo para pastas gerenciadas por provedores de nuvem
/// (ex.: Google Drive Desktop em modo streaming).
///
/// O FFmpeg nunca grava diretamente na pasta sincronizada. A captura acontece na
/// StorageLayout local e apenas arquivos já fechados são copiados para o arquivo.
/// A retenção local só recebe permissão para remover dias concluídos depois de a
/// árvore ter sido conferida no destino; o serviço nunca apaga o catálogo por conta própria.
/// </summary>
public sealed class CloudArchiveService : IAsyncDisposable
{
    private const int MaxFilesPerPass = 24;
    private const long MaxBytesPerPass = 64L * 1024L * 1024L;
    private const int CopyBufferBytes = 128 * 1024;
    private static readonly TimeSpan InventoryInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MediaStableAge = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan MetadataStableAge = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DeferredLogInterval = TimeSpan.FromMinutes(1);
    private const int DestinationLengthSettleAttempts = 5;
    private static readonly TimeSpan DestinationLengthSettleDelay = TimeSpan.FromMilliseconds(200);

    private readonly StorageLayout _localStorage;
    private readonly StorageSettings _settings;
    private readonly IAppLogger _log;
    private readonly string? _archiveRootOverride;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly object _statusGate = new();

    private CancellationTokenSource? _cts;
    private Task? _task;
    private DateTimeOffset _lastInventoryUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastDeferredLogUtc = DateTimeOffset.MinValue;
    private CloudArchiveStatus _status = new(false, null, 0, 0, 0, null, null, null);

    public CloudArchiveService(
        StorageLayout localStorage,
        StorageSettings settings,
        IAppLogger log,
        string? archiveRootOverride = null)
    {
        _localStorage = localStorage;
        _settings = settings;
        _log = log;
        _archiveRootOverride = string.IsNullOrWhiteSpace(archiveRootOverride)
            ? null
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(archiveRootOverride));
    }

    public string? ArchiveRootDirectory
    {
        get
        {
            var raw = _archiveRootOverride ?? _settings.CloudArchiveDirectory;
            if (string.IsNullOrWhiteSpace(raw)) return null;
            try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw)); }
            catch { return null; }
        }
    }

    public bool Enabled => _archiveRootOverride is not null ||
                           (_settings.CloudArchiveEnabled && !string.IsNullOrWhiteSpace(_settings.CloudArchiveDirectory));

    public CloudArchiveStatus Status
    {
        get { lock (_statusGate) return _status; }
    }

    public void Start(TimeSpan? interval = null, TimeSpan? initialDelay = null)
    {
        if (_task is not null) return;
        _cts = new CancellationTokenSource();
        _task = Task.Run(() => RunLoopAsync(
            interval ?? TimeSpan.FromSeconds(10),
            initialDelay ?? TimeSpan.FromSeconds(2),
            _cts.Token));
    }

    public async Task RunOnceAsync(CancellationToken ct = default)
    {
        if (!Enabled)
        {
            UpdateStatus(new CloudArchiveStatus(false, ArchiveRootDirectory, 0, 0, GetLocalRecordingBytes(), null, null, null));
            return;
        }

        var archiveRoot = ArchiveRootDirectory
            ?? throw new InvalidOperationException("Pasta do arquivo em nuvem não configurada.");

        var localRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_localStorage.RootDirectory));
        archiveRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(archiveRoot));

        if (string.Equals(localRoot, archiveRoot, StringComparison.OrdinalIgnoreCase) ||
            archiveRoot.StartsWith(localRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            localRoot.StartsWith(archiveRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("A pasta de arquivo em nuvem deve ser independente do buffer local.");
        }

        await _runGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(archiveRoot);
            var localRecordings = Path.Combine(localRoot, "Gravacoes");
            if (!Directory.Exists(localRecordings))
            {
                UpdateStatus(new CloudArchiveStatus(true, archiveRoot, 0, 0, 0, DateTimeOffset.UtcNow, null, null));
                return;
            }

            string? lastArchived = null;
            var copied = 0;
            long copiedBytes = 0;
            var deferred = 0;
            string? firstDeferred = null;

            // Priorize mídia fechada e mais antiga. Directory.EnumerateFiles não garante
            // ordem; sem isso um backlog pode virar uma sequência esparsa no arquivo.
            // Alguns milhares de FileInfo ainda custam muito menos RAM que reprocessar
            // fragments repetidamente ou deixar a fila crescer por horas.
            var candidates = Directory.EnumerateFiles(localRecordings, "*", SearchOption.AllDirectories)
                .Where(IsArchiveCandidate)
                .Select(path => new FileInfo(path))
                .Where(file => file.Exists)
                .OrderBy(file => IsMediaFile(file.Extension) ? 0 : 1)
                .ThenBy(file => file.LastWriteTimeUtc)
                .ToArray();

            foreach (var source in candidates)
            {
                ct.ThrowIfCancellationRequested();
                if (copied >= MaxFilesPerPass || copiedBytes >= MaxBytesPerPass) break;

                // fMP4 fechado recebe uma margem maior que o fragmento de 10 s. Isso
                // evita disputar o mesmo arquivo com o FFmpeg e elimina falsos positivos
                // de "origem mudou" causados pela finalização tardia do timestamp.
                var stableAge = DateTime.UtcNow - source.LastWriteTimeUtc;
                var minAge = IsMediaFile(source.Extension) ? MediaStableAge : MetadataStableAge;
                if (stableAge < minAge) continue;

                var sourcePath = source.FullName;
                var relative = Path.GetRelativePath(localRoot, sourcePath);
                var destination = Path.Combine(archiveRoot, relative);
                if (IsCurrentCopy(destination, source)) continue;

                try
                {
                    await CopyVerifiedAsync(sourcePath, destination, ct).ConfigureAwait(false);
                    lastArchived = relative.Replace('\\', '/');
                    copied++;
                    copiedBytes += source.Length;
                }
                catch (IOException ex)
                {
                    // Falha transitória não bloqueia a fila. Não grave um warning por
                    // fragmento a cada 10 s: em notebook/pendrive isso vira carga de I/O
                    // e pressão de memória por si só. Um resumo periódico basta.
                    deferred++;
                    firstDeferred ??= $"{relative}: {ex.Message}";
                }
            }

            var now = DateTimeOffset.UtcNow;
            var previous = Status;
            (int Files, long Bytes) pending;
            long localBytes;

            // Em mídia flash lenta, reenumerar toda a árvore e consultar o destino do
            // Drive a cada 10 s custa mais I/O do que a própria gravação CFTV. O
            // inventário completo fica limitado a uma vez por minuto; entre inventários
            // mantemos uma estimativa conservadora baseada no último estado conhecido.
            if (_lastInventoryUtc == DateTimeOffset.MinValue ||
                now - _lastInventoryUtc >= InventoryInterval ||
                !string.Equals(previous.ArchiveRoot, archiveRoot, StringComparison.OrdinalIgnoreCase))
            {
                pending = CountPending(archiveRoot);
                localBytes = GetLocalRecordingBytes();
                _lastInventoryUtc = now;
            }
            else
            {
                // Entre inventários, preserve o último valor conhecido. Subtrair
                // "copied" aqui é incorreto quando o item é um manifesto já existente
                // que apenas mudou desde a última varredura.
                pending = (previous.PendingFiles, previous.PendingBytes);
                localBytes = previous.LocalBufferBytes;
            }

            UpdateStatus(new CloudArchiveStatus(
                true,
                archiveRoot,
                pending.Files,
                pending.Bytes,
                localBytes,
                copied > 0 ? now : previous.LastSyncUtc,
                lastArchived ?? previous.LastArchivedFile,
                null));

            if (copied > 0)
            {
                await _log.InfoAsync(
                    "cloud.archive.synced",
                    $"Arquivo em nuvem atualizado: {copied} arquivo(s).",
                    new
                    {
                        archiveRoot,
                        copied,
                        copiedBytes,
                        deferred,
                        pendingFiles = pending.Files,
                        pendingBytes = pending.Bytes,
                        localBufferBytes = localBytes,
                        lastArchived
                    },
                    ct).ConfigureAwait(false);
            }

            if (deferred > 0 && now - _lastDeferredLogUtc >= DeferredLogInterval)
            {
                _lastDeferredLogUtc = now;
                await _log.WarningAsync(
                    "cloud.archive.deferred.summary",
                    $"{deferred} arquivo(s) foram adiados nesta rodada; a gravação local permanece íntegra. Primeiro: {firstDeferred}",
                    ct: ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var previous = Status;
            UpdateStatus(previous with { Enabled = true, ArchiveRoot = archiveRoot, LastError = ex.Message });
            await _log.ErrorAsync(
                "cloud.archive.failed",
                "Falha no arquivamento contínuo. A gravação local foi preservada.",
                ex,
                new { archiveRoot },
                CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _runGate.Release();
        }
    }

    public bool CanDeleteDay(string dayKey)
    {
        if (!Enabled) return true;
        if (!_settings.RemoveLocalAfterArchive) return false;
        if (!DateOnly.TryParseExact(dayKey, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return false;
        if (day >= DateOnly.FromDateTime(DateTime.Now)) return false;

        var archiveRoot = ArchiveRootDirectory;
        if (string.IsNullOrWhiteSpace(archiveRoot)) return false;
        return IsDayFullyArchived(day, archiveRoot);
    }

    private async Task RunLoopAsync(TimeSpan interval, TimeSpan initialDelay, CancellationToken ct)
    {
        try
        {
            if (initialDelay > TimeSpan.Zero)
                await Task.Delay(initialDelay, ct).ConfigureAwait(false);

            await RunOnceAsync(ct).ConfigureAwait(false);
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                await RunOnceAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private bool IsDayFullyArchived(DateOnly day, string archiveRoot)
    {
        var localDay = _localStorage.GetDayDirectory(day);
        if (!Directory.Exists(localDay)) return true;

        var archiveLayout = new StorageLayout(archiveRoot);
        var archiveDay = archiveLayout.GetDayDirectory(day);
        if (!Directory.Exists(archiveDay)) return false;

        var localFiles = Directory.EnumerateFiles(localDay, "*", SearchOption.AllDirectories)
            .Where(IsArchiveCandidate)
            .ToArray();
        if (localFiles.Length == 0) return false;

        foreach (var sourcePath in localFiles)
        {
            try
            {
                var source = new FileInfo(sourcePath);
                var relativeWithinDay = Path.GetRelativePath(localDay, sourcePath);
                var destinationPath = Path.Combine(archiveDay, relativeWithinDay);
                var destination = new FileInfo(destinationPath);
                if (!destination.Exists || destination.Length != source.Length) return false;
                using var sourceStream = File.OpenRead(sourcePath);
                using var destinationStream = File.OpenRead(destinationPath);
                if (sourceStream.Length != destinationStream.Length ||
                    !SHA256.HashData(sourceStream).AsSpan().SequenceEqual(SHA256.HashData(destinationStream)))
                    return false;

                // Arquivos mutáveis (manifestos) precisam estar pelo menos tão novos quanto a origem.
                if (source.Extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) &&
                    destination.LastWriteTimeUtc < source.LastWriteTimeUtc.AddSeconds(-2))
                    return false;
            }
            catch
            {
                return false;
            }
        }

        return File.Exists(archiveLayout.GetManifestPath(day));
    }

    private (int Files, long Bytes) CountPending(string archiveRoot)
    {
        var recordingsRoot = Path.Combine(_localStorage.RootDirectory, "Gravacoes");
        if (!Directory.Exists(recordingsRoot)) return (0, 0);

        var count = 0;
        long bytes = 0;
        foreach (var sourcePath in Directory.EnumerateFiles(recordingsRoot, "*", SearchOption.AllDirectories))
        {
            if (!IsArchiveCandidate(sourcePath)) continue;
            try
            {
                var source = new FileInfo(sourcePath);
                var relative = Path.GetRelativePath(_localStorage.RootDirectory, sourcePath);
                var destination = Path.Combine(archiveRoot, relative);
                if (!IsCurrentCopy(destination, source))
                {
                    count++;
                    bytes += source.Length;
                }
            }
            catch { }
        }
        return (count, bytes);
    }

    private long GetLocalRecordingBytes()
    {
        var recordingsRoot = Path.Combine(_localStorage.RootDirectory, "Gravacoes");
        if (!Directory.Exists(recordingsRoot)) return 0;

        long total = 0;
        foreach (var path in Directory.EnumerateFiles(recordingsRoot, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(path).Length; } catch { }
        }
        return total;
    }

    private static bool IsCurrentCopy(string destinationPath, FileInfo source)
    {
        try
        {
            var destination = new FileInfo(destinationPath);
            if (!destination.Exists || destination.Length != source.Length) return false;
            if (source.Extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
                return destination.LastWriteTimeUtc >= source.LastWriteTimeUtc.AddSeconds(-2);
            return true;
        }
        catch { return false; }
    }

    private static async Task CopyVerifiedAsync(string sourcePath, string destinationPath, CancellationToken ct)
    {
        var destinationDirectory = Path.GetDirectoryName(destinationPath)
            ?? throw new InvalidOperationException("Destino do arquivo em nuvem inválido.");
        Directory.CreateDirectory(destinationDirectory);

        var sourceBefore = new FileInfo(sourcePath);
        var expectedLength = sourceBefore.Length;
        var expectedWrite = sourceBefore.LastWriteTimeUtc;
        var partial = destinationPath + ".cameraguard-uploading";

        try { if (File.Exists(partial)) File.Delete(partial); } catch { }

        try
        {
            string sourceHash;
            await using (var source = new FileStream(
                sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                CopyBufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var target = new FileStream(
                partial, FileMode.Create, FileAccess.Write, FileShare.None,
                CopyBufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                // Calcula o hash enquanto lê a origem para copiar. Isso elimina uma
                // segunda leitura completa do pendrive por fragmento. O destino ainda
                // é relido uma vez para conferir a persistência antes da promoção.
                sourceHash = await CopyAndHashAsync(source, target, ct).ConfigureAwait(false);
                await target.FlushAsync(ct).ConfigureAwait(false);
            }

            var sourceAfter = new FileInfo(sourcePath);
            if (!sourceAfter.Exists || sourceAfter.Length != expectedLength)
            {
                var actualLength = sourceAfter.Exists ? sourceAfter.Length : -1;
                throw new IOException(
                    $"Arquivo de origem mudou de tamanho durante o arquivamento ({expectedLength} -> {actualLength}); tentativa adiada.");
            }

            // Em pastas de streaming do Google Drive, o handle pode fechar antes de o
            // metadata provider refletir imediatamente o comprimento final do staging.
            // Espere apenas quando houver divergência; isso evita falso retry sem
            // penalizar a cópia normal.
            var stagingLength = await WaitForExpectedLengthAsync(partial, expectedLength, ct).ConfigureAwait(false);
            if (stagingLength != expectedLength)
            {
                throw new IOException(
                    $"Staging do arquivo em nuvem ainda não estabilizou ({stagingLength} != {expectedLength}); tentativa adiada.");
            }

            var targetHash = await ComputeSha256Async(partial, ct).ConfigureAwait(false);
            if (!sourceHash.Equals(targetHash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Checksum do arquivo em nuvem não confere.");

            File.Move(partial, destinationPath, overwrite: true);
            try { File.SetLastWriteTimeUtc(destinationPath, expectedWrite); } catch { }
        }
        finally
        {
            try { if (File.Exists(partial)) File.Delete(partial); } catch { }
        }
    }


    private static async Task<long> WaitForExpectedLengthAsync(string path, long expectedLength, CancellationToken ct)
    {
        long lastLength = -1;
        for (var attempt = 0; attempt < DestinationLengthSettleAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(path);
                info.Refresh();
                if (info.Exists)
                {
                    lastLength = info.Length;
                    if (lastLength == expectedLength) return lastLength;
                }
            }
            catch (IOException)
            {
                // Provider de nuvem pode estar finalizando o metadata do arquivo.
            }

            if (attempt + 1 < DestinationLengthSettleAttempts)
                await Task.Delay(DestinationLengthSettleDelay, ct).ConfigureAwait(false);
        }

        return lastLength;
    }


    private static async Task<string> CopyAndHashAsync(FileStream source, FileStream target, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, CopyBufferBytes), ct).ConfigureAwait(false);
                if (read == 0) break;
                sha.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }

            return Convert.ToHexString(sha.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            CopyBufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    private static bool IsMediaFile(string extension)
        => extension.Equals(".m4s", StringComparison.OrdinalIgnoreCase) ||
           extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase);

    private static bool IsArchiveCandidate(string path)
    {
        var name = Path.GetFileName(path);
        if (name.StartsWith(".cameraguard-", StringComparison.OrdinalIgnoreCase)) return false;
        if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".cameraguard-uploading", StringComparison.OrdinalIgnoreCase))
            return false;

        var extension = Path.GetExtension(path);
        return extension.Equals(".m4s", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".json", StringComparison.OrdinalIgnoreCase);
    }

    private static DateOnly? TryParseDay(string filename)
    {
        const string prefix = "ASSISTIR_DIA_";
        if (!filename.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var raw = Path.GetFileNameWithoutExtension(filename)[prefix.Length..];
        return DateOnly.TryParseExact(raw, "dd-MM-yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day
            : null;
    }

    private void UpdateStatus(CloudArchiveStatus status)
    {
        lock (_statusGate) _status = status;
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        if (_task is not null)
        {
            try { await _task.ConfigureAwait(false); } catch { }
        }
        _cts?.Dispose();
        _runGate.Dispose();
    }
}
