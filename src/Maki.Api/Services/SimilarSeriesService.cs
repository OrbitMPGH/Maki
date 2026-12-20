namespace Maki.Api.Services;

public class SimilarSeriesService(SemanticRecommender semantic, IAppSettings settings, ILogger<SimilarSeriesService> logger) {
    static readonly TimeSpan Ttl = Hours(12);
    const int PoolSize = 60;
    const int MaxEntries = 256;
    const double Diversity = 0.15;
    class Entry {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public IReadOnlyList<MangaBakaRecommendation>? Results;
        public DateTime ComputedAt = DateTime.MinValue;
        public string? Stamp;
        public int VoteGraph;
        public long Generation;
        public long LastUsedTicks;
    }

    readonly ConcurrentDictionary<string, Entry> _entries = new();
    readonly SemaphoreSlim _scans = new(MaxConcurrentScans, MaxConcurrentScans);
    const int MaxConcurrentScans = 2;
    public async Task<IReadOnlyList<MangaBakaRecommendation>> GetAsync(long mangaBakaId, IReadOnlyList<string> allowedRatings, CancellationToken ct = default) {
        if (!semantic.IsReady()) return [];
        var taste = !string.Equals(await settings.GetAsync(RecommendationsTasteVectors, ct), "false", OrdinalIgnoreCase);
        var votes = !string.Equals(await settings.GetAsync(RecommendationsCoGraph, ct), "false", OrdinalIgnoreCase);
        var feel = !string.Equals(await settings.GetAsync(RecommendationsFeelVectors, ct), "false", OrdinalIgnoreCase);
        var entry = _entries.GetOrAdd(
            $"{mangaBakaId}|{string.Join(',', allowedRatings)}|t:{(taste ? 1 : 0)}|g:{(votes ? 1 : 0)}|f:{(feel ? 1 : 0)}",
            static _ => new Entry { LastUsedTicks = UtcNow.Ticks });
        var now = UtcNow;
        Volatile.Write(ref entry.LastUsedTicks, now.Ticks);
        if (IsFresh(entry, now)) return entry.Results!;
        await entry.Gate.WaitAsync(ct);
        try {

            if (IsFresh(entry, UtcNow)) return entry.Results!;

            var voteGraph = semantic.VoteGraphGeneration;
            var generation = semantic.IndexGeneration;
            var stampBefore = semantic.IndexStamp;
            IReadOnlyList<MangaBakaRecommendation> results;
            await _scans.WaitAsync(ct);
            try {
                var picks = await semantic.GetSimilarAsync(
                    [mangaBakaId], [], PoolSize, RecommendationFilters.None with { ContentRatings = allowedRatings },
                    obscurity: 0, seedWeights: null, diversity: Diversity, coGraph: votes, coRead: false, taste: taste,
                    ease: false, graphWeight: RecoGraphTuning.SingleSeedWeight, feel: feel, ct: ct);

                results = picks.Select(p => p.TasteMatch || p.CoRecommended ? p with { TasteMatch = false, CoRecommended = false } : p)
                    .ToList();
            } finally { _scans.Release(); }
            entry.Results = results;
            entry.Stamp = stampBefore ?? semantic.IndexStamp;
            entry.VoteGraph = voteGraph;
            entry.Generation = generation;
            entry.ComputedAt = UtcNow;
            logger.LogInformation("Computed {Count} similar series for MangaBaka {Id}", results.Count, mangaBakaId);
            Trim();
            return results;
        } finally { entry.Gate.Release(); }
    }

    bool IsFresh(Entry entry, DateTime now) {
        var stamp = semantic.IndexStamp;
        return entry.Results is not null && now - entry.ComputedAt < Ttl &&
            (stamp is null || entry.Stamp is null || entry.Stamp == stamp) &&
            entry.VoteGraph == semantic.VoteGraphGeneration &&
            entry.Generation == semantic.IndexGeneration;
    }

    void Trim() {
        if (_entries.Count <= MaxEntries) return;
        foreach (var oldest in _entries.OrderBy(kv => Volatile.Read(ref kv.Value.LastUsedTicks)).Take(_entries.Count - MaxEntries).ToList())
            _entries.TryRemove(oldest);
    }

    public int ReleaseIdle(TimeSpan idleFor) {
        var now = UtcNow;
        var cutoff = (now - idleFor).Ticks;
        var removed = 0;
        bool Stale(Entry entry) =>
            entry.Gate.CurrentCount != 0
            && ((entry.Results is not null && now - entry.ComputedAt >= Ttl) || Volatile.Read(ref entry.LastUsedTicks) <= cutoff);
        foreach (var (key, entry) in _entries) {
            if (!Stale(entry) || !_entries.TryRemove(new KeyValuePair<string, Entry>(key, entry))) continue;

            if (Stale(entry) || !_entries.TryAdd(key, entry)) removed++;
        }
        return removed;
    }
}
