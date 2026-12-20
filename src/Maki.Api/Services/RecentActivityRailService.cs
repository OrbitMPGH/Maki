namespace Maki.Api.Services;

public class RecentActivityRailService(
    IServiceScopeFactory scopeFactory, RecommendationService recommendations, SeedWeightService seedWeights,
    ILogger<RecentActivityRailService> logger) {
    public const string RailKey = "recent-activity";
    public const string RailFeed = "RecentActivity";
    internal const int SeedCount = 6;
    internal const int RailSize = 40;
    internal const int MaxRelated = 6;
    internal const int MaxRelatedPerFranchise = 2;
    record CachedRecentSeeds(string Key, DateTime BuiltAt, IReadOnlyList<RecentSeed> Seeds);
    static readonly TimeSpan SeedsCacheFor = Secs(60);
    readonly ConcurrentDictionary<long, CachedRecentSeeds> _seedsCache = new();
    public async Task<DiscoverRail?> GetAsync(ICurrentUser scope, bool refresh, CancellationToken ct = default) {
        var seeds = await GetSeedsCachedAsync(scope, refresh, ct);
        if (seeds.Count == 0) return null;
        var seedIds = seeds.Select(s => s.MangaBakaId).ToList();
        var result = await recommendations.GetAsync(new RecommendationRequest(SeedIds: seedIds, Refresh: refresh), scope, ct);

        var items = LeadingRelations(result.Related).Concat(result.Similar).Take(RailSize).ToList();
        if (items.Count == 0) return null;
        logger.LogDebug("Recent-activity rail for user {UserId}: {Seeds} seed(s), {Items} item(s)", scope.UserId, seeds.Count, items.Count);
        var (subtitleKey, subtitleArgs, named, more) = Because(seeds);
        return new DiscoverRail(
            RailKey, "discover.rail.recentActivity", RailFeed, Genre: null, items, Subtitle: subtitleKey, SeedIds: seedIds,
            SubtitleArgs: subtitleArgs, SubtitleTitles: named, SubtitleMore: more);
    }

    static List<MangaBakaRecommendation> LeadingRelations(IReadOnlyList<MangaBakaRecommendation> related) {
        Dictionary<string, int> taken = [];
        var lead = new List<MangaBakaRecommendation>(MaxRelated);
        foreach (var pick in related) {
            var key = pick switch {
                { FranchiseId: int franchise } => $"f{franchise}",
                { RelatedToTitle: { Length: > 0 } seed } => $"s{seed}",
                _ => $"p{pick.ProviderId}",
            };
            var count = taken.GetValueOrDefault(key);
            if (count >= MaxRelatedPerFranchise) continue;
            taken[key] = count + 1;
            lead.Add(pick);
            if (lead.Count == MaxRelated) break;
        }
        return lead;
    }

    const int RecentProgressScan = 2000;
    static (string Key, object Args, IReadOnlyList<string> Titles, int More) Because(IReadOnlyList<RecentSeed> seeds) {
        var named = seeds.Take(3).Select(s => s.Title).ToList();
        return ("discover.rail.becauseYouRead", new { list = "{list}" }, named, seeds.Count - named.Count);
    }

    async Task<IReadOnlyList<RecentSeed>> GetSeedsCachedAsync(ICurrentUser scope, bool refresh, CancellationToken ct) {
        if (scope.UserId <= 0) return [];
        using var versionScope = scopeFactory.CreateScope();
        var versionDb = versionScope.ServiceProvider.GetRequiredService<MakiDbContext>();
        versionDb.Scope.SetUser(scope.UserId, scope.AllRootFolders);
        var versions = await RecommendationFeedbackService.VersionsAsync(versionDb, scope.UserId, ct);
        var multiUser = await Maki.Api.Auth.SingleUserMode.EnabledAccountsAsync(versionDb, ct) > 1;
        var folders = scope.AllRootFolders ? "all" : string.Join(',', scope.RootFolderIds.Order());
        var key = $"{scope.MaxContentRating}|{folders}|{versions.FeedbackRevision}|{versions.SignalRevision}|{StatsEventService.VisibilityVersion}|{multiUser}";
        if (!refresh && _seedsCache.TryGetValue(scope.UserId, out var cached)
            && Eq(cached.Key, key)
            && UtcNow - cached.BuiltAt < SeedsCacheFor)
            return cached.Seeds;
        var seeds = await RecentSeedsAsync(scope, ct);
        if (_seedsCache.Count >= 64) _seedsCache.Clear();
        _seedsCache[scope.UserId] = new CachedRecentSeeds(key, UtcNow, seeds);
        return seeds;
    }

    async Task<IReadOnlyList<RecentSeed>> RecentSeedsAsync(ICurrentUser scope, CancellationToken ct) {
        if (scope.UserId <= 0) return [];
        using var dbScope = scopeFactory.CreateScope();
        var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(scope.UserId, scope.AllRootFolders);

        var newest = await ReadCounts.ReadFor(db, scope.UserId).Where(p => !p.BulkMarked).OrderByDescending(p => p.UpdatedAt)
            .Take(RecentProgressScan)
            .Select(p => new { p.SeriesId, p.UpdatedAt })
            .ToListAsync(ct);
        var recent = newest.GroupBy(p => p.SeriesId).Select(g => new { SeriesId = g.Key, LastReadAt = g.Max(p => p.UpdatedAt) })
            .OrderByDescending(x => x.LastReadAt)
            .ToList();
        if (recent.Count == 0) return [];

        var snapshot = await seedWeights.SnapshotAsync(db, scope, ct);
        var eligible = snapshot.Effective.EligibleIds.ToHashSet();
        var effectiveSeriesIds = snapshot.EffectiveSeriesIds;
        if (eligible.Count == 0) return [];
        var seeds = new List<RecentSeed>(SeedCount);
        HashSet<long> seen = [];

        const int batchSize = SeedCount * 4;
        for (var offset = 0; offset < recent.Count && seeds.Count < SeedCount; offset += batchSize) {
            var batch = recent.Skip(offset).Take(batchSize).ToList();
            var candidates = batch.Select(r => r.SeriesId).ToList();

            var visible = await db.Series.Active()
                .Where(
        s => candidates.Contains(s.Id) && s.MangaBakaId != null && s.Incognito != IncognitoMode.Full && !db.UserSeriesStates.Any(u => u.UserId == scope.UserId && u.SeriesId == s.Id && (u.Status == ReadingStatus.Dropped || u.Status == ReadingStatus.OnHold)))
                .Select(s => new { s.Id, MangaBakaId = (long)s.MangaBakaId!.Value, s.Title, })
                .ToListAsync(ct);
            var byId = visible.ToDictionary(s => s.Id);
            foreach (var row in batch) {
                if (!byId.TryGetValue(row.SeriesId, out var series) || !eligible.Contains(series.MangaBakaId)
                    || (effectiveSeriesIds is not null && !effectiveSeriesIds.Contains(series.Id)))
                    continue;

                if (!seen.Add(series.MangaBakaId)) continue;
                seeds.Add(new RecentSeed(series.MangaBakaId, series.Title));
                if (seeds.Count == SeedCount) break;
            }
        }
        return seeds;
    }

    record RecentSeed(long MangaBakaId, string Title);
}
