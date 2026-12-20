namespace Maki.Api.Services;

public class SimilarSeriesService(SemanticRecommender semantic, IAppSettings settings, ILogger<SimilarSeriesService> logger) {
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(12);
    private const int PoolSize = 60;
    private const int MaxEntries = 256;
    private const double Diversity = 0.15;
    private sealed class Entry {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public IReadOnlyList<MangaBakaRecommendation>? Results;
        public DateTime ComputedAt = DateTime.MinValue;
        public string? Stamp;
        public int VoteGraph;
        public long Generation;
        public long LastUsedTicks;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly SemaphoreSlim _scans = new(MaxConcurrentScans, MaxConcurrentScans);
    private const int MaxConcurrentScans = 2;
    public async Task<IReadOnlyList<MangaBakaRecommendation>> GetAsync(long mangaBakaId, IReadOnlyList<string> allowedRatings, CancellationToken ct = default) {
        if (!semantic.IsReady()) return [];
        var taste = !string.Equals(await settings.GetAsync(SettingKeys.RecommendationsTasteVectors, ct), "false", StringComparison.OrdinalIgnoreCase);
        var votes = !string.Equals(await settings.GetAsync(SettingKeys.RecommendationsCoGraph, ct), "false", StringComparison.OrdinalIgnoreCase);
        var feel = !string.Equals(await settings.GetAsync(SettingKeys.RecommendationsFeelVectors, ct), "false", StringComparison.OrdinalIgnoreCase);
        var entry = _entries.GetOrAdd(
            $"{mangaBakaId}|{string.Join(',', allowedRatings)}|t:{(taste ? 1 : 0)}|g:{(votes ? 1 : 0)}|f:{(feel ? 1 : 0)}",
            static _ => new Entry { LastUsedTicks = DateTime.UtcNow.Ticks });
        var now = DateTime.UtcNow;
        Volatile.Write(ref entry.LastUsedTicks, now.Ticks);
        if (IsFresh(entry, now)) return entry.Results!;
        await entry.Gate.WaitAsync(ct);
        try {
            // Somebody else computed it while this call waited for the gate.
            if (IsFresh(entry, DateTime.UtcNow)) return entry.Results!;
            // Read before the scan, so a graph installed while it runs leaves the entry stale. The
            // index generation likewise: a taste or feel install landing mid-scan must not leave old
            // picks cached under the new state.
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
                // The card reads TasteMatch as "Close to your taste" and CoRecommended as "Readers
                // like you also recommended this". This pool is shared by every viewer and is about
                // the seed, so both lines would be false here.
                results = picks.Select(p => p.TasteMatch || p.CoRecommended ? p with { TasteMatch = false, CoRecommended = false } : p)
                    .ToList();
            } finally { _scans.Release(); }
            entry.Results = results;
            entry.Stamp = stampBefore ?? semantic.IndexStamp;
            entry.VoteGraph = voteGraph;
            entry.Generation = generation;
            entry.ComputedAt = DateTime.UtcNow;
            logger.LogInformation("Computed {Count} similar series for MangaBaka {Id}", results.Count, mangaBakaId);
            Trim();
            return results;
        } finally { entry.Gate.Release(); }
    }

    private bool IsFresh(Entry entry, DateTime now) {
        var stamp = semantic.IndexStamp;
        return entry.Results is not null && now - entry.ComputedAt < Ttl &&
            (stamp is null || entry.Stamp is null || entry.Stamp == stamp) &&
            entry.VoteGraph == semantic.VoteGraphGeneration &&
            entry.Generation == semantic.IndexGeneration;
    }

    private void Trim() {
        if (_entries.Count <= MaxEntries) return;
        foreach (var oldest in _entries.OrderBy(kv => Volatile.Read(ref kv.Value.LastUsedTicks)).Take(_entries.Count - MaxEntries).ToList())
            _entries.TryRemove(oldest);
    }

    public int ReleaseIdle(TimeSpan idleFor) {
        var now = DateTime.UtcNow;
        var cutoff = (now - idleFor).Ticks;
        var removed = 0;
        bool Stale(Entry entry) =>
            entry.Gate.CurrentCount != 0
            && ((entry.Results is not null && now - entry.ComputedAt >= Ttl) || Volatile.Read(ref entry.LastUsedTicks) <= cutoff);
        foreach (var (key, entry) in _entries) {
            if (!Stale(entry) || !_entries.TryRemove(new KeyValuePair<string, Entry>(key, entry))) continue;
            // A caller that found the entry just before it went keeps it cached.
            if (Stale(entry) || !_entries.TryAdd(key, entry)) removed++;
        }
        return removed;
    }
}
