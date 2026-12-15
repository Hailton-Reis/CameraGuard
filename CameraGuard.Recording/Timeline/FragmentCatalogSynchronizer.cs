using System.Collections.Concurrent;
using System.Globalization;
using CameraGuard.Infrastructure.Catalog;
using CameraGuard.Infrastructure.Storage;

namespace CameraGuard.Recording.Timeline;

public sealed class FragmentCatalogSynchronizer
{
    private readonly SqliteCatalogRepository _catalog;
    private readonly StorageLayout _storage;

    // O manifest HLS EVENT cresce durante toda a epoch. Sem estado incremental, reler
    // e tentar reinserir todos os fragments a cada ciclo transforma o monitor em O(n²)
    // ao longo de gravações longas. O watermark é apenas memória de runtime: o catálogo
    // continua sendo a fonte persistente e UNIQUE(epoch_id, sequence_no) mantém idempotência.
    private readonly ConcurrentDictionary<string, int> _lastProcessedSequence =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _lastManifestStamp =
        new(StringComparer.Ordinal);

    public FragmentCatalogSynchronizer(SqliteCatalogRepository catalog, StorageLayout storage)
    {
        _catalog = catalog;
        _storage = storage;
    }

    public async Task<int> SyncCompletedFragmentsAsync(
        string sessionId,
        string epochId,
        string epochDirectory,
        DateTimeOffset epochStartedUtc,
        CancellationToken ct = default)
    {
        var manifestPath = Path.Combine(epochDirectory, "epoch.m3u8");
        if (!File.Exists(manifestPath)) return 0;

        var manifestInfo = new FileInfo(manifestPath);
        var manifestStamp = $"{manifestInfo.Length}:{manifestInfo.LastWriteTimeUtc.Ticks}";
        if (_lastManifestStamp.TryGetValue(epochId, out var previousStamp) &&
            previousStamp == manifestStamp)
            return 0;

        var lastProcessedSequence = _lastProcessedSequence.TryGetValue(epochId, out var previousSequence)
            ? previousSequence
            : -1;

        var cursor = epochStartedUtc.ToUniversalTime();
        var manifestSequence = 0;
        var inserted = 0;
        var completeScan = true;
        double? durationSeconds = null;
        DateTimeOffset? programDateTime = null;

        // File.ReadLines mantém memória praticamente constante mesmo quando a playlist EVENT
        // já acumulou milhares de entradas. Linhas antigas ainda atualizam o cursor temporal,
        // mas fragments <= watermark não voltam ao SQLite.
        foreach (var raw in File.ReadLines(manifestPath))
        {
            ct.ThrowIfCancellationRequested();
            var line = raw.Trim();

            if (line.StartsWith("#EXT-X-PROGRAM-DATE-TIME:", StringComparison.Ordinal))
            {
                if (DateTimeOffset.TryParse(
                        line[25..],
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind,
                        out var parsed))
                    programDateTime = parsed.ToUniversalTime();
                continue;
            }

            if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var text = line[8..].TrimEnd(',');
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    durationSeconds = value;
                continue;
            }

            if (line.Length == 0 || line.StartsWith('#') || durationSeconds is null)
                continue;

            var sequence = ParseFragmentSequence(line, manifestSequence);
            manifestSequence++;

            var start = programDateTime ?? cursor;
            var duration = TimeSpan.FromSeconds(durationSeconds.Value);
            var end = start + duration;

            if (sequence <= lastProcessedSequence)
            {
                cursor = end;
                durationSeconds = null;
                programDateTime = null;
                continue;
            }

            var fragmentPath = Path.Combine(
                epochDirectory,
                line.Replace('/', Path.DirectorySeparatorChar));

            // Com temp_file, um item publicado no manifest normalmente já existe no disco.
            // Se houver uma janela transitória (sincronização/AV/FS), não avance o watermark:
            // a mesma sequência precisa ser reavaliada no próximo ciclo.
            if (!File.Exists(fragmentPath))
            {
                completeScan = false;
                break;
            }

            var info = new FileInfo(fragmentPath);
            var relative = _storage.GetRelativePath(fragmentPath);

            try
            {
                await _catalog.AddFragmentAsync(new FragmentRecord(
                    0,
                    sessionId,
                    epochId,
                    sequence,
                    relative,
                    start,
                    end,
                    (long)Math.Round(duration.TotalMilliseconds),
                    info.Length,
                    "complete"), ct);
                inserted++;
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
                when (ex.SqliteErrorCode == 19 && ex.SqliteExtendedErrorCode == 2067)
            {
                // SQLITE_CONSTRAINT_UNIQUE: UNIQUE(epoch_id, sequence_no).
                // Após restart o watermark em memória pode estar vazio, mas o catálogo já
                // possuir o fragment. Isso é idempotência esperada; outras constraints sobem.
            }

            lastProcessedSequence = Math.Max(lastProcessedSequence, sequence);
            _lastProcessedSequence[epochId] = lastProcessedSequence;

            cursor = end;
            durationSeconds = null;
            programDateTime = null;
        }

        // Só memoriza o stamp quando todo o manifest observado foi consumido. Se apareceu
        // uma referência sem arquivo correspondente, o mesmo manifest será tentado de novo.
        if (completeScan)
            _lastManifestStamp[epochId] = manifestStamp;

        return inserted;
    }

    public void ForgetEpoch(string? epochId)
    {
        if (string.IsNullOrWhiteSpace(epochId)) return;
        _lastProcessedSequence.TryRemove(epochId, out _);
        _lastManifestStamp.TryRemove(epochId, out _);
    }

    private static int ParseFragmentSequence(string manifestUri, int fallback)
    {
        var fileName = Path.GetFileNameWithoutExtension(
            manifestUri.Replace('/', Path.DirectorySeparatorChar));
        var match = System.Text.RegularExpressions.Regex.Match(fileName, @"(?<seq>\d+)$");
        return match.Success && int.TryParse(match.Groups["seq"].Value, out var parsed)
            ? parsed
            : fallback;
    }
}
