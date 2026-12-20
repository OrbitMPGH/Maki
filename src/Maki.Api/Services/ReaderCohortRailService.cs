namespace Maki.Api.Services;

public class ReaderCohortRailService(
    IServiceScopeFactory scopeFactory, SeedWeightService seedWeights, ReaderCohortService cohorts, VectorIndexCache vectorIndex,
    MangaBakaLocalStore store, ILogger<ReaderCohortRailService> logger) {
    public const string RailFeed = "ReaderCohorts";
    public const string RailKey = "reader-cohorts";
    const int RailSize = 40;
    public async Task<DiscoverRail?> GetAsync(ICurrentUser scope, RecommendationFilters? filters, int limit, CancellationToken ct = default, int? onlyCohort = null) {
        IReadOnlySet<long> owned;
        HashSet<long> suppressed;
        using (var dbScope = scopeFactory.CreateScope()) {
            var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();

            db.Scope.SetUser(scope.UserId, scope.AllRootFolders);
            owned = (await seedWeights.BuildAsync(db, scope, ct)).LibraryIds.ToHashSet();
            suppressed = await RecommendationFeedbackService.SuppressedAsync(db, scope.UserId, ct);
        }
        if (owned.Count == 0) return null;
        var allowed = ContentRating.Allowed(scope.MaxContentRating);
        var scoped = WithCeiling(filters, scope.MaxContentRating);
        var accept = await BuildFilterAsync(scoped, ct);
        var baseAccept = accept;
        accept = id => !suppressed.Contains(id) && (baseAccept?.Invoke(id) ?? true);
        var draw = await cohorts.GetDrawAsync(scope, owned, accept, limit, onlyCohort, ct);
        if (draw is null || draw.Picks.Count == 0) return null;
        var ids = draw.Picks.Select(p => p.Id).ToList();
        var items = await store.GetByIdsAsync(ids, scoped?.ContentRatings ?? allowed, ct);
        if (items.Count == 0) return null;
        logger.LogDebug("Reader-cohort rail for user {User}: {Ids} candidates, {Items} hydrated", scope.UserId, ids.Count, items.Count);
        var rail = new DiscoverRail(RailKey, "discover.rail.readerCohorts", RailFeed, Genre: null, Items: items) { Groups = GroupsOf(draw, items, owned), };
        return rail;
    }

    internal static IReadOnlyList<DiscoverCohortGroup> GroupsOf(CohortDraw draw, IReadOnlyList<MangaBakaRecommendation> items, IReadOnlySet<long> owned) {
        var shown = items.Select(i => i.ProviderId).ToHashSet(Ord);
        var members = draw.Picks.Select(p => (Pick: p, Id: p.Id.ToString(Inv)))
            .Where(x => shown.Contains(x.Id))
            .GroupBy(x => x.Pick.Cohort)
            .ToDictionary(g => g.Key, g => g.Select(x => new DiscoverCohortMember(x.Id, Round(x.Pick.Share, 4))).ToList());
        return draw.Groups.Where(g => members.ContainsKey(g.Cohort))
            .Select(g => new DiscoverCohortGroup(
            g.Cohort, Round(g.Weight, 4), g.Shared.Where(owned.Contains).Take(3).ToList(), g.Shared.Count, members[g.Cohort]))
            .ToList();
    }

    public Task<DiscoverRail?> GetAsync(ICurrentUser scope, CancellationToken ct = default) =>
        GetAsync(scope, filters: null, RailSize, ct);
    internal static RecommendationFilters? WithCeiling(RecommendationFilters? filters, string? max) {
        var allowed = ContentRating.Allowed(max);
        if (allowed.Count == ContentRating.All.Length) return filters;
        return (filters ?? RecommendationFilters.None) with { ContentRatings = ContentRating.Clamp(filters?.ContentRatings, max) ?? allowed, };
    }

    async Task<Func<long, bool>?> BuildFilterAsync(RecommendationFilters? filters, CancellationToken ct) {
        if (filters is null || (filters.ContentRatings is null && !filters.NarrowsBeyondContentRatings)) return null;
        var index = await vectorIndex.GetAsync(ct);
        if (index is null || index.Count == 0) {

            return filters.NarrowsBeyondContentRatings ? _ => false : null;
        }
        return AcceptFor(index, filters);
    }

    internal static Func<long, bool> AcceptFor(VectorIndex index, RecommendationFilters filters) {
        var plan = index.Plan(filters);
        if (plan.Impossible) return _ => false;
        return id => index.TryGetRow(id, out var row) && index.Matches(row, plan);
    }
}
