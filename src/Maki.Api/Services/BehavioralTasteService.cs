using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Derives per-series seed weights from what a user has actually read, for the recommender to use on
/// seeds they never rated. Explicit ratings are sparse; completed chapters, time banked and how
/// recently they were read are not, and they say much the same thing.
/// <para>
/// Returns MangaBaka ids because that is the seed space the recommender works in — a library series
/// with no <c>MangaBakaId</c> cannot be a seed and so cannot carry a weight either. Series the user
/// has never opened produce no entry at all and stay at the implicit neutral weight: an unread
/// series is a backlog, not a dislike.
/// </para>
/// </summary>
public class BehavioralTasteService(TasteTuning tuning)
{
    /// <summary>
    /// Every series the user has actually read, as a raw signal, before the weight function and the
    /// neutral-drop in <see cref="WeightsAsync"/> run.
    /// <para>
    /// Split out because "read at all" and "read enough to move a seed" are different questions off
    /// the same query, and <c>TasteProfileService</c> needs the first: a series whose signal happens
    /// to land at neutral was still read, and belongs in the profile's read population. Sharing the
    /// query is what stops the two answers drifting on incognito or visibility rules.
    /// </para>
    /// </summary>
    /// <param name="db">
    /// The caller's context. Passed in rather than resolved because every caller already opened a
    /// child scope and narrowed it, and a second context would read the library twice.
    /// </param>
    /// <param name="userId">
    /// Whose reading to read. Explicit, because every query below bypasses the global filter — see
    /// <see cref="ReadCounts.ReadFor"/> for why that is the right shape here and why dropping the
    /// predicate would return everybody's rows rather than nobody's.
    /// </param>
    /// <param name="visibleIds">
    /// MangaBaka ids of the library as the caller can see it, already read under the scoped query.
    /// Intersecting against it is what puts root-folder visibility back, since the reading queries
    /// themselves run with filters off.
    /// </param>
    public async Task<IReadOnlyDictionary<long, SeriesReadSignal>> ReadSignalsAsync(
        MakiDbContext db, int userId, IReadOnlyCollection<long> visibleIds, CancellationToken ct = default)
    {
        if (userId <= 0 || visibleIds.Count == 0)
        {
            return new Dictionary<long, SeriesReadSignal>();
        }

        var visible = visibleIds as IReadOnlySet<long> ?? visibleIds.ToHashSet();
        // Resolve visible local series through the scoped query so an inaccessible root-folder copy
        // sharing a MangaBakaId can never contribute reading evidence to a visible duplicate.
        var visibleSeries = await db.Series
            .Where(s => s.MangaBakaId != null && s.Incognito != IncognitoMode.Full)
            .Select(s => new { s.Id, MangaBakaId = (long)s.MangaBakaId!.Value })
            .ToListAsync(ct);

        var scoped = visibleSeries.Where(s => visible.Contains(s.MangaBakaId)).ToList();
        if (scoped.Count == 0)
        {
            return new Dictionary<long, SeriesReadSignal>();
        }

        var bySeries = await ReadSignalsBySeriesAsync(db, userId, [.. scoped.Select(s => s.Id)], ct);
        return CollapseByMangaBakaId(scoped.Select(s => (s.Id, s.MangaBakaId)), bySeries);
    }

    /// <summary>
    /// Raw read signals keyed by local <c>Series.Id</c> for the caller's already-visible local
    /// series rows. Preserving local identity lets callers evaluate per-copy visibility, Dropped
    /// status, and multi-user interaction before aggregating surviving evidence by MangaBaka id.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, SeriesReadSignal>> ReadSignalsBySeriesAsync(
        MakiDbContext db, int userId, IReadOnlyCollection<int> visibleSeriesIds, CancellationToken ct = default)
    {
        if (userId <= 0 || visibleSeriesIds.Count == 0)
        {
            return new Dictionary<int, SeriesReadSignal>();
        }

        var visible = visibleSeriesIds as IReadOnlySet<int> ?? visibleSeriesIds.ToHashSet();

        // Bulk-marked chapters count toward read depth, never toward recency: marking an old back
        // catalogue read today must not make it look freshly read.
        var read = await ReadCounts.ReadFor(db, userId)
            .GroupBy(p => p.SeriesId)
            .Select(g => new
            {
                SeriesId = g.Key,
                Completed = g.Count(),
                Seconds = g.Sum(p => (long)p.ReadSeconds),
                LastReadAt = g.Max(p => p.BulkMarked ? (DateTime?)null : p.UpdatedAt),
            })
            .ToListAsync(ct);

        var completedSeries = (await db.UserSeriesStates.IgnoreQueryFilters()
            .Where(u => u.UserId == userId && u.Status == ReadingStatus.Completed)
            .Select(u => u.SeriesId)
            .ToListAsync(ct)).ToHashSet();

        if (read.Count == 0 && completedSeries.Count == 0)
        {
            return new Dictionary<int, SeriesReadSignal>();
        }

        var readBySeries = read.Where(r => visible.Contains(r.SeriesId)).ToDictionary(r => r.SeriesId);
        completedSeries.IntersectWith(visible);
        var candidates = readBySeries.Keys.Union(completedSeries).ToList();
        if (candidates.Count == 0)
        {
            return new Dictionary<int, SeriesReadSignal>();
        }

        var downloaded = await db.Chapters.IgnoreQueryFilters()
            .Where(c => candidates.Contains(c.SeriesId) && (c.ChapterFileId != null || c.FileRemovedAt != null))
            .GroupBy(c => c.SeriesId)
            .Select(g => new { SeriesId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.SeriesId, x => x.Count, ct);

        // Fully-incognito series are dropped here as a defence in depth even when the caller already
        // filtered db.Series. ScrobbleOnly is deliberately kept: it already counts in Rewind and read history.
        var seriesMeta = await db.Series.IgnoreQueryFilters()
            .Where(s => candidates.Contains(s.Id)
                        && s.MangaBakaId != null
                        && s.Incognito != IncognitoMode.Full)
            .Select(s => new { s.Id, s.TotalChapters })
            .ToDictionaryAsync(x => x.Id, ct);

        var signals = new Dictionary<int, SeriesReadSignal>();

        foreach (var seriesId in candidates)
        {
            if (!seriesMeta.TryGetValue(seriesId, out var meta))
            {
                continue;
            }

            var hasRead = readBySeries.TryGetValue(seriesId, out var row);
            var completedCount = hasRead ? row!.Completed : 0;
            var seconds = hasRead ? row!.Seconds : 0L;
            var lastReadAt = hasRead ? row!.LastReadAt : null;
            var dl = downloaded.GetValueOrDefault(seriesId);
            var statusCompleted = completedSeries.Contains(seriesId);

            // Keep actual chapter counts separate from StatusCompleted so explanations and
            // provisional-rating confidence never fabricate reading history; depth imputation stays
            // inside TasteWeights.Weight.
            signals[seriesId] = new SeriesReadSignal(
                completedCount,
                dl,
                seconds,
                lastReadAt,
                statusCompleted,
                statusCompleted ? meta.TotalChapters : null);
        }

        return signals;
    }

    /// <summary>
    /// Collapses per-copy signals to one signal per MangaBaka id across <paramref name="rows"/>,
    /// keeping the strongest evidence and the latest read regardless of row order.
    /// </summary>
    public static Dictionary<long, SeriesReadSignal> CollapseByMangaBakaId(
        IEnumerable<(int SeriesId, long MangaBakaId)> rows,
        IReadOnlyDictionary<int, SeriesReadSignal> bySeries)
    {
        var signals = new Dictionary<long, SeriesReadSignal>();
        foreach (var (seriesId, mangaBakaId) in rows)
        {
            if (!bySeries.TryGetValue(seriesId, out var signal))
            {
                continue;
            }

            if (!signals.TryGetValue(mangaBakaId, out var existing))
            {
                signals[mangaBakaId] = signal;
                continue;
            }

            // The deeper copy says how much was read, but a later read of any copy is a read of the title.
            signals[mangaBakaId] = (Stronger(signal, existing) ? signal : existing) with
            {
                LastReadAt = Nullable.Compare(signal.LastReadAt, existing.LastReadAt) > 0
                    ? signal.LastReadAt
                    : existing.LastReadAt,
            };
        }

        return signals;
    }

    /// <summary>
    /// Seed weights, keyed by MangaBaka id. Series whose reading implies nothing (a weight that
    /// rounds to <see cref="TasteWeights.Neutral"/>) are left out entirely: they would change no
    /// score, and leaving them in lengthens <c>RecommendationService</c>'s pool cache key for
    /// nothing.
    /// </summary>
    public async Task<IReadOnlyDictionary<long, double>> WeightsAsync(
        MakiDbContext db, int userId, IReadOnlyCollection<long> visibleIds, CancellationToken ct = default)
    {
        if (tuning.IsUniform)
        {
            return new Dictionary<long, double>();
        }

        return Weights(await ReadSignalsAsync(db, userId, visibleIds, ct));
    }

    /// <summary>
    /// The same weights from signals already in hand, optionally narrowed to <paramref name="population"/>.
    /// <para>
    /// Callers that need two populations off one library — the observed shelf and the seeds left
    /// after ignored sources are dropped — read the signals once and narrow here. The second
    /// population is a subset of the first, so re-querying would fetch the same rows to discard some.
    /// </para>
    /// </summary>
    public IReadOnlyDictionary<long, double> Weights(
        IReadOnlyDictionary<long, SeriesReadSignal> signals, IReadOnlySet<long>? population = null)
    {
        if (tuning.IsUniform)
        {
            return new Dictionary<long, double>();
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var weights = new Dictionary<long, double>();

        foreach (var (id, signal) in signals)
        {
            if (population is not null && !population.Contains(id))
            {
                continue;
            }

            var weight = TasteWeights.Weight(signal, today, tuning);
            if (Math.Abs(weight - TasteWeights.Neutral) < 1e-9)
            {
                continue; // nothing to say about this seed
            }

            weights[id] = weight;
        }

        return weights;
    }

    /// <summary>
    /// Which of two signals for the same catalogue entry is the better evidence. Depth first, then
    /// banked time, then recency — the order <see cref="TasteWeights.Weight"/> itself weights them.
    /// </summary>
    private static bool Stronger(SeriesReadSignal candidate, SeriesReadSignal existing)
    {
        var candidateDepth = TasteWeights.EffectiveDepth(candidate);
        var existingDepth = TasteWeights.EffectiveDepth(existing);
        if (candidateDepth != existingDepth)
        {
            return candidateDepth > existingDepth;
        }

        if (candidate.Completed != existing.Completed)
        {
            return candidate.Completed > existing.Completed;
        }

        if (candidate.StatusCompleted != existing.StatusCompleted)
        {
            return candidate.StatusCompleted;
        }

        if (candidate.Seconds != existing.Seconds)
        {
            return candidate.Seconds > existing.Seconds;
        }

        return Nullable.Compare(candidate.LastReadAt, existing.LastReadAt) > 0;
    }
}
