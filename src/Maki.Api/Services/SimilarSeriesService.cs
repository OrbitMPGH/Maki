using System.Collections.Concurrent;
using Maki.Core.Configuration;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.RecoGraph;

namespace Maki.Api.Services;

/// <summary>
/// "More like this" for one series: the semantic recommender seeded by that series alone, for the
/// rail on the series page.
///
/// <para>
/// Deliberately <em>not</em> routed through <see cref="RecommendationService"/>, for the same reason
/// <c>SeriesController.Related</c> isn't: that service holds a single process-wide cached pool shared
/// with Discover's Recommended tab, so a per-series seed would evict it on every series page visit and
/// the next Discover load would pay seconds to rebuild it.
/// </para>
///
/// <para>
/// Semantic path only. The genre/tag fallback (<see cref="MangaBakaLocalStore.GetSimilarAsync"/>) is a
/// full scan of the ~3 GB dump — fine once behind Discover's 12-hour cache, not fine on a page load —
/// so an unbuilt index yields an empty rail instead, which is the same "supplementary section, stay
/// quiet" contract the related rail already has for a series with no MangaBaka id.
/// </para>
///
/// <para>
/// <b>Co-read and the EASE table are off; the taste vectors and the recommendation votes are
/// on.</b> Co-read and EASE answer "who else read this", which is the question Discover's rails
/// and the reader-cohort rail exist for, and they are off here whatever the instance settings
/// say. The other two were off as well until the rail was graded on its own, on a judged panel of
/// 300 seeds, for "similar story, tone and feel" on a 0 to 3 scale
/// (<c>distribution/history</c>, "v7"): content only 1.45 with 8% of picks unrelated, with the
/// taste vectors 1.57 and 3%, with the votes as well 1.65. A vote is a reader saying "if you
/// liked this, try that", a statement about two works, which is what this rail's heading claims.
/// Each follows its instance switch (<c>recommendations.tastevectors</c>,
/// <c>recommendations.cograph</c>), and the votes run at
/// <see cref="Maki.Metadata.RecoGraph.RecoGraphTuning.SingleSeedWeight"/>.
/// </para>
/// </summary>
public class SimilarSeriesService(
    SemanticRecommender semantic, IAppSettings settings, ILogger<SimilarSeriesService> logger) : ISimilarSeries
{
    /// <summary>
    /// Matches <c>RecommendationService.CacheFor</c>. The dump only changes when a new one is
    /// imported, and the vector index is rebuilt out of band, so there is nothing to go stale faster.
    /// </summary>
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(12);

    /// <summary>
    /// Deep enough that stripping the caller's owned titles still leaves a full rail, shallow enough
    /// that the pool is small to hold. Nothing pages through this, unlike Discover's.
    /// </summary>
    private const int PoolSize = 60;

    /// <summary>One entry per (series, content-rating ceiling, channel switches) actually being looked at.</summary>
    private const int MaxEntries = 256;

    /// <summary>
    /// A small MMR nudge, because one seed pulls hardest on its own author and its own other volumes,
    /// which is a rail of near-copies.
    ///
    /// <para>
    /// There used to be a reduced Genre/Author weight vector beside it, compensating for a genre
    /// channel whose scale moved with how concentrated the seed set was;
    /// <see cref="SemanticRecommender.GetSimilarAsync"/> normalizes that channel now, so it went
    /// away. Measured over 500 single-seed requests graded against the held-out vote graph, lowering
    /// Author on its own was <em>worse</em> than leaving it alone (nDCG@40 0.114 against 0.115 at one
    /// seed, 0.062 against 0.071 at three), so nothing replaced it on those channels.
    /// </para>
    ///
    /// <para>
    /// It is once again the only single-seed adjustment, having briefly not been. A reduced tag
    /// weight sat beside it for a while: at <c>TagCandidateNormPower</c> 1.0 the rail measurably
    /// wanted less of that channel than Discover did (-0.0063 nDCG@40 at the shared value, 95%
    /// [-0.0108, -0.0020]), because a tag profile built from one seed is that series' own tag list
    /// rather than an aggregate, and weighting it heavily made the rail chase tag overlap. Damping
    /// the candidate norm to 0.75 fixed that at the source, and re-swept over 800 single-seed
    /// requests the override stopped paying for itself: +0.0026 against simply using the default,
    /// 95% [-0.0007, +0.0061]. So it went away again, and the rail asks for the same weights
    /// Discover does, with the vote graph's coefficient as the one measured exception.
    /// </para>
    ///
    /// <para>
    /// This dial measured neutral on those labels — near-duplicate suppression is invisible to a
    /// graph of "readers paired these two" — and is kept for the failure the labels cannot see.
    /// </para>
    /// </summary>
    private const double Diversity = 0.15;

    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public IReadOnlyList<MangaBakaRecommendation>? Results;
        public DateTime ComputedAt = DateTime.MinValue;
        public string? Stamp;
        public int VoteGraph;
        public long Generation;
        public long LastUsedTicks;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    /// <summary>
    /// How many distinct series may scan the index at once. The per-entry gate only dedupes one key,
    /// so several series pages opened together would otherwise run that many full scans in parallel.
    /// </summary>
    private readonly SemaphoreSlim _scans = new(MaxConcurrentScans, MaxConcurrentScans);

    private const int MaxConcurrentScans = 2;

    /// <summary>
    /// The pool for one seed, computed at most once per <see cref="Ttl"/>; concurrent callers for the
    /// same key wait on the first rather than each starting their own scan.
    /// <para>
    /// Owned series are <b>not</b> excluded here and the caller must strip them itself. Library
    /// membership is per user, so folding it in would fragment the cache one way per person; leaving it
    /// out keeps a key that is shared by everyone with the same content-rating ceiling.
    /// </para>
    /// </summary>
    public async Task<IReadOnlyList<MangaBakaRecommendation>> GetAsync(
        long mangaBakaId, IReadOnlyList<string> allowedRatings, CancellationToken ct = default)
    {
        if (!semantic.IsReady())
        {
            return [];
        }

        var channels = await ChannelsAsync(ct);
        var entry = _entries.GetOrAdd(
            $"{mangaBakaId}|{string.Join(',', allowedRatings)}|t:{(channels.Taste ? 1 : 0)}|g:{(channels.Votes ? 1 : 0)}|f:{(channels.Feel ? 1 : 0)}",
            static _ => new Entry { LastUsedTicks = DateTime.UtcNow.Ticks });
        var now = DateTime.UtcNow;
        Volatile.Write(ref entry.LastUsedTicks, now.Ticks);

        if (IsFresh(entry, now))
        {
            return entry.Results!;
        }

        await entry.Gate.WaitAsync(ct);
        try
        {
            // Somebody else computed it while this call waited for the gate.
            if (IsFresh(entry, DateTime.UtcNow))
            {
                return entry.Results!;
            }

            // Read before the scan, so a graph installed while it runs leaves the entry stale. The
            // index generation likewise: a taste or feel install landing mid-scan must not leave old
            // picks cached under the new state.
            var voteGraph = semantic.VoteGraphGeneration;
            var generation = semantic.IndexGeneration;
            var stampBefore = semantic.IndexStamp;
            var results = await ScanAsync(
                [mangaBakaId], RecommendationFilters.None with { ContentRatings = allowedRatings }, PoolSize, channels, ct);

            entry.Results = results;
            entry.Stamp = stampBefore ?? semantic.IndexStamp;
            entry.VoteGraph = voteGraph;
            entry.Generation = generation;
            entry.ComputedAt = DateTime.UtcNow;
            logger.LogInformation(
                "Computed {Count} similar series for MangaBaka {Id}", results.Count, mangaBakaId);
            Trim();
            return results;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>
    /// The same ranking for a search that asks for "something like X", with the conditions it states.
    /// Not cached: every wording has its own conditions.
    /// </summary>
    public async Task<IReadOnlyList<MangaBakaRecommendation>> LikeAsync(
        IReadOnlyList<long> seriesIds, RecommendationFilters filters, int limit, CancellationToken ct = default) =>
        semantic.IsReady() ? await ScanAsync(seriesIds, filters, limit, await ChannelsAsync(ct), ct) : [];

    private readonly record struct Channels(bool Taste, bool Votes, bool Feel);

    private async Task<Channels> ChannelsAsync(CancellationToken ct)
    {
        async Task<bool> On(string key) =>
            !string.Equals(await settings.GetAsync(key, ct), "false", StringComparison.OrdinalIgnoreCase);

        return new Channels(
            await On(SettingKeys.RecommendationsTasteVectors),
            await On(SettingKeys.RecommendationsCoGraph),
            await On(SettingKeys.RecommendationsFeelVectors));
    }

    private async Task<IReadOnlyList<MangaBakaRecommendation>> ScanAsync(
        IReadOnlyList<long> seeds, RecommendationFilters filters, int limit, Channels channels, CancellationToken ct)
    {
        await _scans.WaitAsync(ct);
        try
        {
            var picks = await semantic.GetSimilarAsync(
                [.. seeds],
                [],
                limit,
                filters,
                obscurity: 0,
                seedWeights: null,
                diversity: Diversity,
                weights: EmbeddingMath.Weights.SeriesRail,
                coGraph: channels.Votes,
                coRead: false,
                taste: channels.Taste,
                ease: false,
                graphWeight: RecoGraphTuning.SingleSeedWeight,
                feel: channels.Feel,
                ct: ct);

            // The card reads TasteMatch as "Close to your taste" and CoRecommended as "Readers
            // like you also recommended this". This pool is about the seed and not about the
            // viewer, so both lines would be false here.
            return picks
                .Select(p => p.TasteMatch || p.CoRecommended
                    ? p with { TasteMatch = false, CoRecommended = false }
                    : p)
                .ToList();
        }
        finally
        {
            _scans.Release();
        }
    }

    /// <summary>
    /// A pool goes stale with its age, with the vector index, and with the vote graph: a page
    /// opened before the graph's first download would otherwise keep a rail without votes for
    /// the whole <see cref="Ttl"/>. The index generation is compared even while the index is
    /// unloaded (when <see cref="SemanticRecommender.IndexStamp"/> is null), so a feel or taste
    /// install is never hidden behind an idle unload.
    /// </summary>
    private bool IsFresh(Entry entry, DateTime now)
    {
        var stamp = semantic.IndexStamp;
        return entry.Results is not null && now - entry.ComputedAt < Ttl &&
            (stamp is null || entry.Stamp is null || entry.Stamp == stamp) &&
            entry.VoteGraph == semantic.VoteGraphGeneration &&
            entry.Generation == semantic.IndexGeneration;
    }

    /// <summary>Evicts the least recently used entries once over capacity.</summary>
    private void Trim()
    {
        if (_entries.Count <= MaxEntries)
        {
            return;
        }

        foreach (var oldest in _entries
                     .OrderBy(kv => Volatile.Read(ref kv.Value.LastUsedTicks))
                     .Take(_entries.Count - MaxEntries)
                     .ToList())
        {
            _entries.TryRemove(oldest);
        }
    }

    public int ReleaseIdle(TimeSpan idleFor)
    {
        var now = DateTime.UtcNow;
        var cutoff = (now - idleFor).Ticks;
        var removed = 0;
        bool Stale(Entry entry) =>
            entry.Gate.CurrentCount != 0
            && ((entry.Results is not null && now - entry.ComputedAt >= Ttl) || Volatile.Read(ref entry.LastUsedTicks) <= cutoff);

        foreach (var (key, entry) in _entries)
        {
            if (!Stale(entry) || !_entries.TryRemove(new KeyValuePair<string, Entry>(key, entry)))
            {
                continue;
            }

            // A caller that found the entry just before it went keeps it cached.
            if (Stale(entry) || !_entries.TryAdd(key, entry))
            {
                removed++;
            }
        }

        return removed;
    }
}
