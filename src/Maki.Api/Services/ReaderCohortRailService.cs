using System.Collections.Concurrent;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.ReaderCohorts;

namespace Maki.Api.Services;

/// <summary>
/// "Readers like you also finished": what the reader's own cohorts read that they have not.
///
/// <para>
/// The second per-user rail on Discover, and unlike
/// <see cref="RecentActivityRailService"/> it does not delegate its ranking. That rail narrows the
/// recommender's seeds and lets it do everything else; this one answers a question the recommender
/// cannot ask, since "which group of readers does this person belong with" is not a similarity in
/// the vector space. What it does reuse is every seam that decides <em>which</em> series may be
/// shown at all: the owned-series exclusion, the caller's content-rating ceiling, the vector
/// index's filter plan, and <see cref="MangaBakaLocalStore.GetByIdsAsync"/> for hydration.
/// </para>
///
/// <para>
/// <b>Ranked by damped lift, not by how much a cohort read something.</b> A title most people
/// finish has a high completion rate in every cohort, so the raw rate returns the same famous list
/// to everybody: measured, median popularity rank 183 of 128,116. Dividing the overall rate back
/// out fixes that and overshoots if taken all the way — pure lift returns titles almost nobody goes
/// on to finish (recall 0.005). <see cref="ReaderCohortTuning.PopularityDamping"/> is the dial and
/// carries the sweep.
/// </para>
/// </summary>
public class ReaderCohortRailService(
    IServiceScopeFactory scopeFactory,
    SeedWeightService seedWeights,
    ReaderCohortService cohorts,
    VectorIndexCache vectorIndex,
    MangaBakaLocalStore store,
    ILogger<ReaderCohortRailService> logger)
{
    /// <summary>
    /// Deliberately not a <c>BrowseFeed</c> name. <c>DiscoverService.GetFeedAsync</c> rejects it,
    /// which is what stops the "Show more" view paging this rail as though it were a catalogue
    /// browse — it has its own endpoint, because its ordering exists nowhere else.
    /// </summary>
    public const string RailFeed = "ReaderCohorts";

    public const string RailKey = "reader-cohorts";

    private const int RailSize = 40;
    private static readonly TimeSpan RailCacheFor = TimeSpan.FromSeconds(60);

    private sealed record CachedCohortRail(string Key, DateTime BuiltAt, DiscoverRail? Rail);
    private readonly ConcurrentDictionary<long, CachedCohortRail> _railCache = new();

    /// <summary>
    /// The rail, or null when there is nothing to show: the artifact is absent or off, the reader
    /// has no library, or they finished too little for any cohort to claim them. Null rather than
    /// an empty rail, so the client leaves the row out entirely instead of rendering a heading over
    /// nothing.
    /// </summary>
    public async Task<DiscoverRail?> GetAsync(
        ICurrentUser scope, RecommendationFilters? filters, int limit, CancellationToken ct = default,
        int? onlyCohort = null)
    {
        var cacheable = filters is null && onlyCohort is null && limit == RailSize && scope.UserId > 0;
        var cacheKey = cacheable ? $"{scope.MaxContentRating}|{(scope.AllRootFolders ? 1 : 0)}|{store.DumpStamp()}" : null;
        if (cacheable
            && _railCache.TryGetValue(scope.UserId, out var cached)
            && string.Equals(cached.Key, cacheKey, StringComparison.Ordinal)
            && DateTime.UtcNow - cached.BuiltAt < RailCacheFor)
        {
            return cached.Rail;
        }

        IReadOnlySet<long> owned;
        HashSet<long> suppressed;
        using (var dbScope = scopeFactory.CreateScope())
        {
            var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
            // A singleton opening its own scope gets an unrestricted DataScope, which would exclude
            // series from root folders the caller cannot see and leak their existence by omission.
            db.Scope.SetUser(scope.UserId, scope.AllRootFolders);
            owned = (await seedWeights.BuildAsync(db, scope, ct)).LibraryIds.ToHashSet();
            suppressed = await RecommendationFeedbackService.SuppressedAsync(db, scope.UserId, ct);
        }

        if (owned.Count == 0)
        {
            if (cacheable)
            {
                CacheCohortRail(scope.UserId, cacheKey!, null);
            }

            return null;
        }

        var allowed = ContentRating.Allowed(scope.MaxContentRating);
        var accept = await BuildFilterAsync(WithCeiling(filters, scope.MaxContentRating), ct);
        var baseAccept = accept;
        accept = id => !suppressed.Contains(id) && (baseAccept?.Invoke(id) ?? true);

        var draw = await cohorts.GetDrawAsync(scope, owned, accept, limit, onlyCohort, ct);
        if (draw is null || draw.Picks.Count == 0)
        {
            if (cacheable)
            {
                CacheCohortRail(scope.UserId, cacheKey!, null);
            }

            return null;
        }

        var ids = draw.Picks.Select(p => p.Id).ToList();
        var items = await store.GetByIdsAsync(ids, allowed, ct);
        if (items.Count == 0)
        {
            if (cacheable)
            {
                CacheCohortRail(scope.UserId, cacheKey!, null);
            }

            return null;
        }

        logger.LogDebug(
            "Reader-cohort rail for user {User}: {Ids} candidates, {Items} hydrated",
            scope.UserId, ids.Count, items.Count);

        var rail = new DiscoverRail(
            RailKey,
            "discover.rail.readerCohorts",
            RailFeed,
            Genre: null,
            Items: items)
        {
            Groups = GroupsOf(draw, items, owned),
        };
        if (cacheable)
        {
            CacheCohortRail(scope.UserId, cacheKey!, rail);
        }

        return rail;
    }

    private void CacheCohortRail(long userId, string key, DiscoverRail? rail)
    {
        if (_railCache.Count >= 64)
        {
            _railCache.Clear();
        }

        _railCache[userId] = new CachedCohortRail(key, DateTime.UtcNow, rail);
    }

    /// <summary>
    /// The picks sorted into the cohorts they were drawn from, in rail order, each with the reader's
    /// own series that put them in that cohort. Only series still on the shelf are named, since the
    /// client draws them from the library; the count is every finished series behind the cohort.
    /// A cohort none of whose picks survived hydration is left out.
    /// </summary>
    internal static IReadOnlyList<DiscoverCohortGroup> GroupsOf(
        CohortDraw draw, IReadOnlyList<MangaBakaRecommendation> items, IReadOnlySet<long> owned)
    {
        var shown = items.Select(i => i.ProviderId).ToHashSet(StringComparer.Ordinal);
        var members = draw.Picks
            .Select(p => (Pick: p, Id: p.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .Where(x => shown.Contains(x.Id))
            .GroupBy(x => x.Pick.Cohort)
            .ToDictionary(g => g.Key, g => g.Select(x => new DiscoverCohortMember(x.Id, Math.Round(x.Pick.Share, 4))).ToList());

        return draw.Groups
            .Where(g => members.ContainsKey(g.Cohort))
            .Select(g => new DiscoverCohortGroup(
                g.Cohort,
                Math.Round(g.Weight, 4),
                g.Shared.Where(owned.Contains).Take(3).ToList(),
                g.Shared.Count,
                members[g.Cohort]))
            .ToList();
    }

    public Task<DiscoverRail?> GetAsync(ICurrentUser scope, CancellationToken ct = default) =>
        GetAsync(scope, filters: null, RailSize, ct);

    /// <summary>
    /// The request filters with the caller's content-rating ceiling folded in, so the draw skips
    /// over-ceiling titles instead of spending slots on rows hydration then drops. Left alone for
    /// an unrestricted ceiling, which would otherwise start excluding unrated titles.
    /// </summary>
    internal static RecommendationFilters? WithCeiling(RecommendationFilters? filters, string? max)
    {
        var allowed = ContentRating.Allowed(max);
        if (allowed.Count == ContentRating.All.Length)
        {
            return filters;
        }

        return (filters ?? RecommendationFilters.None) with
        {
            ContentRatings = ContentRating.Clamp(filters?.ContentRatings, max) ?? allowed,
        };
    }

    /// <summary>
    /// Turns the caller's filters into a per-candidate predicate through the vector index's own
    /// filter plan, so a genre or year narrows the ranking rather than deleting rows out of a page
    /// that was already cut. Duplicating <c>RecommendationFilters</c>' logic here would be a third
    /// copy to keep in step and a way to smuggle rows past a filter.
    /// <para>
    /// Null when there is nothing to apply, or when the index is not built — in which case the
    /// content-rating ceiling still runs, inside
    /// <see cref="MangaBakaLocalStore.GetByIdsAsync"/>, because a ceiling that silently stops
    /// applying when an unrelated index is missing is the kind of hole nobody notices.
    /// </para>
    /// </summary>
    private async Task<Func<long, bool>?> BuildFilterAsync(
        RecommendationFilters? filters, CancellationToken ct)
    {
        if (filters is null || filters == RecommendationFilters.None)
        {
            return null;
        }

        var index = await vectorIndex.GetAsync(ct);
        if (index is null || index.Count == 0)
        {
            return null;
        }

        return AcceptFor(index, filters);
    }

    internal static Func<long, bool> AcceptFor(VectorIndex index, RecommendationFilters filters)
    {
        var plan = index.Plan(filters);
        if (plan.Impossible)
        {
            return _ => false;
        }

        return id => index.TryGetRow(id, out var row) && index.Matches(row, plan);
    }
}
