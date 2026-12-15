using CameraGuard.Infrastructure.Catalog;

namespace CameraGuard.Infrastructure.Protection;

public sealed class ProtectedRangeService
{
    private readonly SqliteCatalogRepository _catalog;
    private readonly Func<int> _classMinutesProvider;

    public ProtectedRangeService(SqliteCatalogRepository catalog, int defaultClassMinutes = 90)
        : this(catalog, () => defaultClassMinutes)
    {
    }

    public ProtectedRangeService(SqliteCatalogRepository catalog, Func<int> classMinutesProvider)
    {
        _catalog = catalog;
        _classMinutesProvider = classMinutesProvider ?? throw new ArgumentNullException(nameof(classMinutesProvider));
    }

    public async Task<ProtectedRangeRecord> ProtectLastClassAsync(DateTimeOffset now, string? description = null, CancellationToken ct = default)
    {
        var minutes = Math.Max(1, _classMinutesProvider());
        var end = now.ToUniversalTime();
        var start = end.AddMinutes(-minutes);
        var effectiveDescription = description ?? $"Última aula ({minutes} min)";
        var id = await _catalog.AddProtectedRangeAsync(start, end, effectiveDescription, "last-class", ct);
        return new ProtectedRangeRecord(id,start,end,effectiveDescription,"last-class",DateTimeOffset.UtcNow);
    }

    public async Task<ProtectedRangeRecord> ProtectRangeAsync(DateTimeOffset start, DateTimeOffset end, string? description = null, CancellationToken ct = default)
    {
        var startUtc = start.ToUniversalTime();
        var endUtc = end.ToUniversalTime();
        var id = await _catalog.AddProtectedRangeAsync(startUtc,endUtc,description,"manual",ct);
        return new ProtectedRangeRecord(id,startUtc,endUtc,description,"manual",DateTimeOffset.UtcNow);
    }
}
