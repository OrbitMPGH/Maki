using System.Collections.Concurrent;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// The Discover page's one personalised rail: recommendations seeded from the handful of series the
/// caller read most recently, rather than from their whole library.
///
/// <para>
/// It is a thin front end for <see cref="RecommendationService"/> — the seeds are narrowed, nothing
/// else is. That is deliberate: scoring, the owned-series exclusion, the content-rating clamp, the
/// behavioural seed weights and the 12-hour pool cache all already live there, and a second scan
/// with its own copy of those rules is exactly how the two would drift apart. It also means the rail
/// costs nothing on a warm pool, since <see cref="RecommendationService"/> keys its cache on the
/// seed set and the rail asks for the same seeds every time until the caller reads something new.
/// </para>
///
/// <para>
/// Distinct from the whole-library picks on the Recommended tab, and worth having alongside them: a
/// library accumulates over years and its centroid barely moves, so those picks are stable to the
/// point of being static. Seeding on the last few things somebody actually read is what makes the
/// rail respond to what they are into this week.
/// </para>
/// </summary>
public class RecentActivityRailService(
    IServiceScopeFactory scopeFactory,
    RecommendationService recommendations,
    SeedWeightService seedWeights,
    ILogger<RecentActivityRailService> logger)
{
    public const string RailKey = "recent-activity";

    /// <summary>
    /// The rail's <see cref="DiscoverRail.Feed"/>. Deliberately not a <c>BrowseFeed</c>
    /// name — this rail has no catalogue-browse ordering to re-query, and
    /// <see cref="DiscoverService.GetFeedAsync"/> rejects it. The client branches on
    /// <see cref="DiscoverRail.SeedIds"/> instead, so the value here is only ever a label.
    /// </summary>
    public const string RailFeed = "RecentActivity";

    /// <summary>
    /// How many recently-read series seed the rail. Small on purpose: the point is to answer "what
    /// have you been reading lately", and a seed set large enough to average out is the whole-library
    /// behaviour the Recommended tab already provides.
    /// </summary>
    internal const int SeedCount = 6;

    /// <summary>
    /// The rail's length. Matches <c>DiscoverService.RailSize</c> and, not coincidentally,
    /// <c>RecommendationService.PageSize</c> — page 0 of the pool fills the rail exactly.
    /// </summary>
    internal const int RailSize = 40;

    /// <summary>
    /// How many direct relations (sequels, spin-offs) of the seeds may lead the rail. Capped because
    /// finishing one long-running series can produce a dozen of them, and a rail that is nothing but
    /// one franchise's side stories isn't discovery.
    /// </summary>
    internal const int MaxRelated = 6;

    /// <summary>
    /// How many of those <see cref="MaxRelated"/> slots any one franchise may hold.
    ///
    /// <para>
    /// The cap alone was not enough. Relations come back rated best first across every seed at once,
    /// so one seed with a lot of well-rated side stories takes the whole block: the reported case was
    /// four Nagatoro spin-offs sitting at positions three to six of a rail seeded by six different
    /// series. Two is what a sequel and one side story need, and it leaves four slots for the other
    /// five seeds.
    /// </para>
    ///
    /// <para>
    /// The surplus is dropped from the rail rather than pushed down it, since the relations that do
    /// not lead are not in the similar pool either (<c>RecommendationService</c> excludes them from
    /// the scan). They are still one tap away: the expanded view pages the recommender on the rail's
    /// own <see cref="DiscoverRail.SeedIds"/> and gets the full relation list back.
    /// </para>
    /// </summary>
    internal const int MaxRelatedPerFranchise = 2;

    /// <returns>
    /// The rail, or null when there is nothing to build it from: an unauthenticated caller, nobody
    /// who has finished a chapter yet, or no recently-read series that carries a MangaBaka id. Null
    /// rather than an empty rail so the client can leave the row out entirely instead of rendering a
    /// heading over nothing.
    /// </returns>
    private sealed record CachedRecentSeeds(string Key, DateTime BuiltAt, IReadOnlyList<RecentSeed> Seeds);
    private static readonly TimeSpan SeedsCacheFor = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<long, CachedRecentSeeds> _seedsCache = new();

    public async Task<DiscoverRail?> GetAsync(
        ICurrentUser scope, bool refresh, CancellationToken ct = default)
    {
        var seeds = await GetSeedsCachedAsync(scope, refresh, ct);
        if (seeds.Count == 0)
        {
            return null;
        }

        var seedIds = seeds.Select(s => s.MangaBakaId).ToList();
        var result = await recommendations.GetAsync(
            new RecommendationRequest(SeedIds: seedIds, Refresh: refresh, Row: SeedSource.Recent), scope, ct);

        // Relations first: a sequel to something finished last week is the most actionable pick on
        // the rail, and there are rarely many. Similar picks fill the rest. The two sets cannot
        // overlap — RecommendationService excludes everything it returned as related from the
        // similarity scan — so this needs no dedupe.
        var items = LeadingRelations(result.Related).Concat(result.Similar).Take(RailSize).ToList();
        if (items.Count == 0)
        {
            return null;
        }

        logger.LogDebug(
            "Recent-activity rail for user {UserId}: {Seeds} seed(s), {Items} item(s)",
            scope.UserId, seeds.Count, items.Count);

        var (subtitleKey, subtitleArgs, named, more) = Because(seeds);
        return new DiscoverRail(
            RailKey,
            "discover.rail.recentActivity",
            RailFeed,
            Genre: null,
            items,
            Subtitle: subtitleKey,
            SeedIds: seedIds,
            SubtitleArgs: subtitleArgs,
            SubtitleTitles: named,
            SubtitleMore: more);
    }

    /// <summary>
    /// The relations that lead the rail: the best-rated <see cref="MaxRelated"/> of them, no more
    /// than <see cref="MaxRelatedPerFranchise"/> from any one franchise.
    ///
    /// <para>
    /// Franchise first because two seeds can sit in the same one (somebody who read Nagatoro and one
    /// of its spin-offs seeds both), and their relations are then the same pile of side stories under
    /// two different headings. It falls back to the seed a relation hangs off when the vector index
    /// has no component for it, and to the pick's own id when there is no seed title either, which
    /// means "cannot tell": an unknown franchise must not group with another unknown one.
    /// </para>
    /// </summary>
    private static List<MangaBakaRecommendation> LeadingRelations(
        IReadOnlyList<MangaBakaRecommendation> related)
    {
        var taken = new Dictionary<string, int>();
        var lead = new List<MangaBakaRecommendation>(MaxRelated);
        foreach (var pick in related)
        {
            var key = pick switch
            {
                { FranchiseId: int franchise } => $"f{franchise}",
                { RelatedToTitle: { Length: > 0 } seed } => $"s{seed}",
                _ => $"p{pick.ProviderId}",
            };
            var count = taken.GetValueOrDefault(key);
            if (count >= MaxRelatedPerFranchise)
            {
                continue;
            }

            taken[key] = count + 1;
            lead.Add(pick);
            if (lead.Count == MaxRelated)
            {
                break;
            }
        }

        return lead;
    }

    /// <summary>
    /// How many of the newest completed progress rows to group for the seed list. A bounded,
    /// index-ordered scan like <c>HomeController</c>'s reading rails: an unbounded GROUP BY after a
    /// Kavita import aggregates every read chapter on each Discover visit.
    /// </summary>
    private const int RecentProgressScan = 2000;

    /// <summary>
    /// "Because you read A, B and C"; the seeds, most recent first, at most three named.
    /// <para>
    /// The message carries a literal <c>{list}</c> marker and the titles travel separately, so the
    /// client joins them with <c>Intl.ListFormat</c> in the reader's language; the server has no
    /// list-format primitive. <c>More</c> is how many further seeds were left unnamed.
    /// </para>
    /// </summary>
    private static (string Key, object Args, IReadOnlyList<string> Titles, int More) Because(
        IReadOnlyList<RecentSeed> seeds)
    {
        var named = seeds.Take(3).Select(s => s.Title).ToList();
        return ("discover.rail.becauseYouRead", new { list = "{list}" }, named, seeds.Count - named.Count);
    }

    /// <summary>
    /// The caller's most recently read series that can seed the recommender, newest first.
    ///
    /// <para>
    /// "Read" is <see cref="ReadCounts.ReadFor"/> — a completed chapter that is actually downloaded —
    /// so the rail agrees with every other read count in the app rather than inventing a second
    /// definition. That query runs with the global filters off and a named user, so visibility is put
    /// back by resolving the series through the *scoped* <c>db.Series</c> below: a series in a root
    /// folder the caller can no longer see must neither seed the rail nor be named in its subtitle.
    /// </para>
    /// </summary>
    private async Task<IReadOnlyList<RecentSeed>> GetSeedsCachedAsync(
        ICurrentUser scope, bool refresh, CancellationToken ct)
    {
        if (scope.UserId <= 0)
        {
            return [];
        }

        using var versionScope = scopeFactory.CreateScope();
        var versionDb = versionScope.ServiceProvider.GetRequiredService<MakiDbContext>();
        versionDb.Scope.SetUser(scope.UserId, scope.AllRootFolders);
        var versions = await RecommendationFeedbackService.VersionsAsync(versionDb, scope.UserId, ct);
        var multiUser = await Maki.Api.Auth.SingleUserMode.EnabledAccountsAsync(versionDb, ct) > 1;

        var folders = scope.AllRootFolders
            ? "all"
            : string.Join(',', scope.RootFolderIds.Order());
        var key = $"{scope.MaxContentRating}|{folders}|{versions.FeedbackRevision}|{versions.SignalRevision}|{StatsEventService.VisibilityVersion}|{multiUser}";
        if (!refresh
            && _seedsCache.TryGetValue(scope.UserId, out var cached)
            && string.Equals(cached.Key, key, StringComparison.Ordinal)
            && DateTime.UtcNow - cached.BuiltAt < SeedsCacheFor)
        {
            return cached.Seeds;
        }

        var seeds = await RecentSeedsAsync(scope, ct);
        if (_seedsCache.Count >= 64)
        {
            _seedsCache.Clear();
        }

        _seedsCache[scope.UserId] = new CachedRecentSeeds(key, DateTime.UtcNow, seeds);
        return seeds;
    }

    private async Task<IReadOnlyList<RecentSeed>> RecentSeedsAsync(
        ICurrentUser scope, CancellationToken ct)
    {
        if (scope.UserId <= 0)
        {
            return [];
        }

        using var dbScope = scopeFactory.CreateScope();
        var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(scope.UserId, scope.AllRootFolders);

        // Over-fetch: the rows dropped below (no MangaBaka id, fully incognito, out of scope,
        // dropped or on hold) are only knowable after the join, and taking exactly SeedCount here
        // would hand back fewer seeds than asked for whenever any of them applies.
        // Bulk-marked chapters are skipped: ticking off a back catalogue must not take over recent reading.
        var newest = await ReadCounts.ReadFor(db, scope.UserId)
            .Where(p => !p.BulkMarked)
            .OrderByDescending(p => p.UpdatedAt)
            .Take(RecentProgressScan)
            .Select(p => new { p.SeriesId, p.UpdatedAt })
            .ToListAsync(ct);

        var recent = newest
            .GroupBy(p => p.SeriesId)
            .Select(g => new { SeriesId = g.Key, LastReadAt = g.Max(p => p.UpdatedAt) })
            .OrderByDescending(x => x.LastReadAt)
            .ToList();

        if (recent.Count == 0)
        {
            return [];
        }

        // Ignored, thumbed-down, low-rated, over-ceiling and dropped copies are out of the
        // effective population, and this rail seeds automatically, so it must not steer by them or
        // name them in its subtitle (even when a duplicate copy shares the MangaBaka id).
        var snapshot = await seedWeights.SnapshotAsync(db, scope, ct);
        var eligible = snapshot.Effective.EligibleIds.ToHashSet();
        var effectiveSeriesIds = snapshot.EffectiveSeriesIds;
        if (eligible.Count == 0)
        {
            return [];
        }

        var seeds = new List<RecentSeed>(SeedCount);
        var seen = new HashSet<long>();
        // Walk recency batches until SeedCount eligible seeds are found so a stretch of Dropped,
        // OnHold, incognito or out-of-scope series cannot crowd out older eligible reads.
        const int batchSize = SeedCount * 4;
        for (var offset = 0; offset < recent.Count && seeds.Count < SeedCount; offset += batchSize)
        {
            var batch = recent.Skip(offset).Take(batchSize).ToList();
            var candidates = batch.Select(r => r.SeriesId).ToList();
            // Fully-incognito series are excluded for the same reason BehavioralTasteService excludes
            // them, only more visibly: their ChapterProgress rows exist, and a rail that says "because
            // you read X" would put a title the user asked to leave no trace of on the front page.
            // ScrobbleOnly is kept because it already counts in Rewind and read history.
            var visible = await db.Series
                .Active()
                .Where(s => candidates.Contains(s.Id)
                            && s.MangaBakaId != null
                            && s.Incognito != IncognitoMode.Full
                            && !db.UserSeriesStates.Any(u => u.UserId == scope.UserId && u.SeriesId == s.Id
                                && (u.Status == ReadingStatus.Dropped || u.Status == ReadingStatus.OnHold)))
                .Select(s => new
                {
                    s.Id,
                    MangaBakaId = (long)s.MangaBakaId!.Value,
                    s.Title,
                })
                .ToListAsync(ct);
            var byId = visible.ToDictionary(s => s.Id);

            foreach (var row in batch)
            {
                if (!byId.TryGetValue(row.SeriesId, out var series)
                    || !eligible.Contains(series.MangaBakaId)
                    || (effectiveSeriesIds is not null && !effectiveSeriesIds.Contains(series.Id)))
                {
                    continue;
                }

                // MangaBakaId carries no unique index, so two local series can map to one catalogue
                // entry; keep the more recently read of the pair rather than seeding it twice.
                if (!seen.Add(series.MangaBakaId))
                {
                    continue;
                }

                seeds.Add(new RecentSeed(series.MangaBakaId, series.Title));
                if (seeds.Count == SeedCount)
                {
                    break;
                }
            }
        }

        return seeds;
    }

    private record RecentSeed(long MangaBakaId, string Title);
}
