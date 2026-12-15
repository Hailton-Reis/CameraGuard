using System.Globalization;
using CameraGuard.Infrastructure.Catalog;
using CameraGuard.Infrastructure.Storage;

namespace CameraGuard.Recording.Timeline;

public sealed class DailyManifestRepairService : IDailyManifestRepair
{
    private readonly SqliteCatalogRepository _catalog;
    private readonly StorageLayout _storage;
    private readonly TimeZoneInfo _timeZone;
    private readonly SemaphoreSlim _rebuildGate = new(1, 1);

    public DailyManifestRepairService(SqliteCatalogRepository catalog, StorageLayout storage, TimeZoneInfo? timeZone = null)
    {
        _catalog = catalog;
        _storage = storage;
        _timeZone = timeZone ?? TimeZoneInfo.Local;
    }

    public async Task RebuildDayAsync(string dayKey, CancellationToken ct = default)
    {
        await _rebuildGate.WaitAsync(ct);
        try
        {
            await RebuildDayCoreAsync(dayKey, ct);
        }
        finally
        {
            _rebuildGate.Release();
        }
    }

    private async Task RebuildDayCoreAsync(string dayKey, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(dayKey, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new ArgumentException("dayKey inválido. Esperado yyyy-MM-dd.", nameof(dayKey));

        var records = await _catalog.GetPlaybackFragmentsForDayAsync(dayKey, ct);
        var dayDirectory = _storage.GetDayDirectory(day);
        Directory.CreateDirectory(dayDirectory);
        var manifestPath = _storage.GetManifestPath(day);

        var existing = records.Where(x => File.Exists(_storage.ResolveRelativePath(x.FragmentRelativePath)))
                              .OrderBy(x => x.FragmentStartedAtUtc)
                              .ThenBy(x => x.EpochStartedAtUtc)
                              .ThenBy(x => x.FragmentSequenceNo)
                              .ToArray();

        var targetDuration = Math.Max(1, existing.Length == 0 ? 1 : (int)Math.Ceiling(existing.Max(x => x.DurationMs) / 1000d));
        var output = new List<string>
        {
            "#EXTM3U",
            "#EXT-X-VERSION:7",
            $"#EXT-X-TARGETDURATION:{targetDuration}",
            "#EXT-X-MEDIA-SEQUENCE:0",
            "#EXT-X-PLAYLIST-TYPE:EVENT"
        };

        var groups = existing.GroupBy(x => new { x.EpochId, x.EpochSequenceNo, x.EpochRelativePath, x.EpochStartedAtUtc })
                             .OrderBy(x => x.Min(f => f.FragmentStartedAtUtc))
                             .ThenBy(x => x.Key.EpochStartedAtUtc)
                             .ToArray();

        var emittedGroups = 0;
        for (var i = 0; i < groups.Length; i++)
        {
            var group = groups[i];

            var initFull = _storage.ResolveRelativePath(Path.Combine(group.Key.EpochRelativePath, "init.mp4").Replace('\\','/'));
            // fMP4 exige o init segment correspondente à epoch. Sem ele, a playlist
            // é inválida para VLC/players HLS; não publique fragments órfãos.
            if (!File.Exists(initFull))
                continue;

            if (emittedGroups > 0) output.Add("#EXT-X-DISCONTINUITY");
            emittedGroups++;

            var initUri = Path.GetRelativePath(dayDirectory, initFull).Replace('\\','/');
            output.Add($"#EXT-X-MAP:URI=\"{initUri}\"");

            int? previousSequence = null;
            DateTimeOffset? previousEnd = null;
            foreach (var fragment in group.OrderBy(x => x.FragmentStartedAtUtc).ThenBy(x => x.FragmentSequenceNo))
            {
                var hasSequenceGap = previousSequence is not null && fragment.FragmentSequenceNo != previousSequence.Value + 1;
                var hasTimeGap = previousEnd is not null &&
                                 fragment.FragmentStartedAtUtc - previousEnd.Value > TimeSpan.FromSeconds(2);

                if (hasSequenceGap || hasTimeGap)
                {
                    output.Add("#EXT-X-DISCONTINUITY");
                    output.Add($"#EXT-X-MAP:URI=\"{initUri}\"");
                }

                var full = _storage.ResolveRelativePath(fragment.FragmentRelativePath);
                var uri = Path.GetRelativePath(dayDirectory, full).Replace('\\','/');
                output.Add($"#EXT-X-PROGRAM-DATE-TIME:{fragment.FragmentStartedAtUtc:O}");
                output.Add(FormattableString.Invariant($"#EXTINF:{fragment.DurationMs / 1000d:0.###},"));
                output.Add(uri);

                previousSequence = fragment.FragmentSequenceNo;
                previousEnd = fragment.FragmentEndedAtUtc;
            }
        }

        var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, _timeZone).DateTime);
        if (day < localToday) output.Add("#EXT-X-ENDLIST");

        var temp = manifestPath + ".tmp";
        try
        {
            await File.WriteAllLinesAsync(temp, output, ct);
            File.Move(temp, manifestPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }
}
