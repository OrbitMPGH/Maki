namespace Maki.Api.Services;

public static class SourceQualitySamples {
    public const int Keep = 10;
    public static async Task RecordAsync(MakiDbContext db, SourceMapping mapping, int chapterId,
        SourceQualityOrigin origin, int? pageCount, int? medianWidth, int? medianHeight, long? sizeBytes,
        string? imageFormat, DateTime nowUtc, CancellationToken ct, double? upscaleFactor = null) {
        if (pageCount is not > 0 || medianWidth is not > 0 || medianHeight is not > 0 || sizeBytes is not > 0) return;
        var sample = db.SourceQualitySamples.Local.FirstOrDefault(Match)
                     ?? await db.SourceQualitySamples.IgnoreQueryFilters()
                         .FirstOrDefaultAsync(s => s.SourceMappingId == mapping.Id && s.ChapterId == chapterId, ct);
        var added = sample is null;
        if (sample is null) {
            sample = new SourceQualitySample { SourceMappingId = mapping.Id, SeriesId = mapping.SeriesId, ChapterId = chapterId };
            db.SourceQualitySamples.Add(sample);
        }
        sample.Origin = origin;
        sample.PageCount = pageCount.Value;
        sample.MedianWidth = medianWidth.Value;
        sample.MedianHeight = medianHeight.Value;
        sample.SizeBytes = sizeBytes.Value;
        sample.ImageFormat = imageFormat;
        sample.UpscaleFactor = upscaleFactor;
        sample.MeasuredAtUtc = nowUtc;
        if (added) await PruneAsync(db, mapping.Id, ct);
        return;
        bool Match(SourceQualitySample s) => s.SourceMappingId == mapping.Id && s.ChapterId == chapterId;
    }

    public static async Task<Dictionary<int, SourceQualityEstimate>> EstimatesAsync(MakiDbContext db, int seriesId, CancellationToken ct) {
        var samples = await db.SourceQualitySamples.AsNoTracking().Where(s => s.SeriesId == seriesId).ToListAsync(ct);
        var estimates = new Dictionary<int, SourceQualityEstimate>();
        foreach (var group in samples.GroupBy(s => s.SourceMappingId))
            if (SourceQualityEstimate.From([.. group.OrderByDescending(s => s.MeasuredAtUtc).Take(Keep)]) is { } estimate)
                estimates[group.Key] = estimate;
        return estimates;
    }

    public static async Task<Dictionary<string, (SourceQualityEstimate Estimate, int Series)>> LibraryEstimatesAsync(MakiDbContext db, CancellationToken ct, int perSource = 200, IReadOnlyCollection<string>? sources = null) {
        var query = db.SourceQualitySamples.IgnoreQueryFilters().AsNoTracking()
            .Join(db.SourceMappings.IgnoreQueryFilters(), s => s.SourceMappingId, m => m.Id,
                (s, m) => new { Sample = s, m.SourceName });
        if (sources is not null) query = query.Where(x => sources.Contains(x.SourceName));
        var samples = await query.ToListAsync(ct);
        var result = new Dictionary<string, (SourceQualityEstimate, int)>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in samples.GroupBy(x => x.SourceName, StringComparer.OrdinalIgnoreCase)) {
            var newest = group.Select(x => x.Sample).OrderByDescending(s => s.MeasuredAtUtc).Take(perSource).ToList();
            if (SourceQualityEstimate.From(newest) is { } estimate)
                result[group.Key] = (estimate, newest.Select(s => s.SeriesId).Distinct().Count());
        }
        return result;
    }

    private static async Task PruneAsync(MakiDbContext db, int mappingId, CancellationToken ct) {
        var saved = await db.SourceQualitySamples.IgnoreQueryFilters().Where(s => s.SourceMappingId == mappingId).ToListAsync(ct);
        var stale = saved.Concat(db.SourceQualitySamples.Local.Where(s => s.SourceMappingId == mappingId)).Distinct()
            .Where(s => db.Entry(s).State != EntityState.Deleted)
            .OrderByDescending(s => s.MeasuredAtUtc)
            .ThenByDescending(s => db.Entry(s).State == EntityState.Added)
            .ThenByDescending(s => s.Id)
            .Skip(Keep)
            .ToList();
        db.SourceQualitySamples.RemoveRange(stale);
    }
}
