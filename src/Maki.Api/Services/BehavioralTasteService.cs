namespace Maki.Api.Services;

public class BehavioralTasteService(TasteTuning tuning) {
    public async Task<IReadOnlyDictionary<long, SeriesReadSignal>> ReadSignalsAsync(MakiDbContext db, int userId, IReadOnlyCollection<long> visibleIds, CancellationToken ct = default) {
        if (userId <= 0 || visibleIds.Count == 0) return new Dictionary<long, SeriesReadSignal>();
        var visible = visibleIds as IReadOnlySet<long> ?? visibleIds.ToHashSet();

        var visibleSeries = await db.Series.Where(s => s.MangaBakaId != null && s.Incognito != IncognitoMode.Full)
            .Select(s => new { s.Id, MangaBakaId = (long)s.MangaBakaId!.Value })
            .ToListAsync(ct);
        var scoped = visibleSeries.Where(s => visible.Contains(s.MangaBakaId)).ToList();
        if (scoped.Count == 0) return new Dictionary<long, SeriesReadSignal>();
        var bySeries = await ReadSignalsBySeriesAsync(db, userId, [.. scoped.Select(s => s.Id)], ct);
        return CollapseByMangaBakaId(scoped.Select(s => (s.Id, s.MangaBakaId)), bySeries);
    }

    public async Task<IReadOnlyDictionary<int, SeriesReadSignal>> ReadSignalsBySeriesAsync(MakiDbContext db, int userId, IReadOnlyCollection<int> visibleSeriesIds, CancellationToken ct = default) {
        if (userId <= 0 || visibleSeriesIds.Count == 0) return new Dictionary<int, SeriesReadSignal>();
        var visible = visibleSeriesIds as IReadOnlySet<int> ?? visibleSeriesIds.ToHashSet();

        var read = await ReadCounts.ReadFor(db, userId).GroupBy(p => p.SeriesId)
            .Select(
        g => new { SeriesId = g.Key, Completed = g.Count(), Seconds = g.Sum(p => (long)p.ReadSeconds), LastReadAt = g.Max(p => p.BulkMarked ? (DateTime?)null : p.UpdatedAt)})
            .ToListAsync(ct);
        var completedSeries = (await db.UserSeriesStates.IgnoreQueryFilters().Where(u => u.UserId == userId && u.Status == ReadingStatus.Completed)
            .Select(u => u.SeriesId)
            .ToListAsync(ct)).ToHashSet();
        if (read.Count == 0 && completedSeries.Count == 0) return new Dictionary<int, SeriesReadSignal>();
        var readBySeries = read.Where(r => visible.Contains(r.SeriesId)).ToDictionary(r => r.SeriesId);
        completedSeries.IntersectWith(visible);
        var candidates = readBySeries.Keys.Union(completedSeries).ToList();
        if (candidates.Count == 0) return new Dictionary<int, SeriesReadSignal>();
        var downloaded = await db.Chapters.IgnoreQueryFilters()
            .Where(c => candidates.Contains(c.SeriesId) && (c.ChapterFileId != null || c.FileRemovedAt != null))
            .GroupBy(c => c.SeriesId)
            .Select(g => new { SeriesId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.SeriesId, x => x.Count, ct);

        var seriesMeta = await db.Series.IgnoreQueryFilters()
            .Where(s => candidates.Contains(s.Id) && s.MangaBakaId != null && s.Incognito != IncognitoMode.Full)
            .Select(s => new { s.Id, s.TotalChapters })
            .ToDictionaryAsync(x => x.Id, ct);
        Dictionary<int, SeriesReadSignal> signals = [];
        foreach (var seriesId in candidates) {
            if (!seriesMeta.TryGetValue(seriesId, out var meta)) continue;
            var hasRead = readBySeries.TryGetValue(seriesId, out var row);
            var completedCount = hasRead ? row!.Completed : 0;
            var seconds = hasRead ? row!.Seconds : 0L;
            var lastReadAt = hasRead ? row!.LastReadAt : null;
            var dl = downloaded.GetValueOrDefault(seriesId);
            var statusCompleted = completedSeries.Contains(seriesId);

            signals[seriesId] = new SeriesReadSignal(completedCount, dl, seconds, lastReadAt, statusCompleted, statusCompleted ? meta.TotalChapters : null);
        }
        return signals;
    }

    public static Dictionary<long, SeriesReadSignal> CollapseByMangaBakaId(IEnumerable<(int SeriesId, long MangaBakaId)> rows, IReadOnlyDictionary<int, SeriesReadSignal> bySeries) {
        Dictionary<long, SeriesReadSignal> signals = [];
        foreach (var (seriesId, mangaBakaId) in rows) {
            if (!bySeries.TryGetValue(seriesId, out var signal)) continue;
            if (!signals.TryGetValue(mangaBakaId, out var existing) || Stronger(signal, existing)) signals[mangaBakaId] = signal;
        }
        return signals;
    }

    public async Task<IReadOnlyDictionary<long, double>> WeightsAsync(MakiDbContext db, int userId, IReadOnlyCollection<long> visibleIds, CancellationToken ct = default) {
        if (tuning.IsUniform) return new Dictionary<long, double>();
        return Weights(await ReadSignalsAsync(db, userId, visibleIds, ct));
    }

    public IReadOnlyDictionary<long, double> Weights(IReadOnlyDictionary<long, SeriesReadSignal> signals, IReadOnlySet<long>? population = null) {
        if (tuning.IsUniform) return new Dictionary<long, double>();
        var today = DateOnly.FromDateTime(UtcNow);
        Dictionary<long, double> weights = [];
        foreach (var (id, signal) in signals) {
            if (population is not null && !population.Contains(id)) continue;
            var weight = TasteWeights.Weight(signal, today, tuning);
            if (Abs(weight - TasteWeights.Neutral) < 1e-9) continue;
            weights[id] = weight;
        }
        return weights;
    }

    static bool Stronger(SeriesReadSignal candidate, SeriesReadSignal existing) {
        var candidateDepth = TasteWeights.EffectiveDepth(candidate);
        var existingDepth = TasteWeights.EffectiveDepth(existing);
        if (candidateDepth != existingDepth) return candidateDepth > existingDepth;
        if (candidate.Completed != existing.Completed) return candidate.Completed > existing.Completed;
        if (candidate.StatusCompleted != existing.StatusCompleted) return candidate.StatusCompleted;
        if (candidate.Seconds != existing.Seconds) return candidate.Seconds > existing.Seconds;
        return Nullable.Compare(candidate.LastReadAt, existing.LastReadAt) > 0;
    }
}
