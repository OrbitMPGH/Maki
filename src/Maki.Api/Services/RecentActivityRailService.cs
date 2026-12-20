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
    private sealed record CachedRecentSeeds(string Key, DateTime BuiltAt, IReadOnlyList<RecentSeed> Seeds);
    private static readonly TimeSpan SeedsCacheFor = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<long, CachedRecentSeeds> _seedsCache = new();
    public async Task<DiscoverRail?> GetAsync(ICurrentUser scope, bool refresh, CancellationToken ct = default) {
        var seeds = await GetSeedsCachedAsync(scope, refresh, ct);
        if (seeds.Count == 0) return null;
        var seedIds = seeds.Select(s => s.MangaBakaId).ToList();
        var result = await recommendations.GetAsync(new RecommendationRequest(SeedIds: seedIds, Refresh: refresh), scope, ct);
        // Relations first: a sequel to something finished last week is the most actionable pick on
        // the rail, and there are rarely many. Similar picks fill the rest. The two sets cannot
        // overlap — RecommendationService excludes everything it returned as related from the
        // similarity scan — so this needs no dedupe.
        var items = LeadingRelations(result.Related).Concat(result.Similar).Take(RailSize).ToList();
        if (items.Count == 0) return null;
        logger.LogDebug("Recent-activity rail for user {UserId}: {Seeds} seed(s), {Items} item(s)", scope.UserId, seeds.Count, items.Count);
        var (subtitleKey, subtitleArgs, named, more) = Because(seeds);
        return new DiscoverRail(
            RailKey, "discover.rail.recentActivity", RailFeed, Genre: null, items, Subtitle: subtitleKey, SeedIds: seedIds,
            SubtitleArgs: subtitleArgs, SubtitleTitles: named, SubtitleMore: more);
    }

    private static List<MangaBakaRecommendation> LeadingRelations(IReadOnlyList<MangaBakaRecommendation> related) {
        var taken = new Dictionary<string, int>();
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

    private const int RecentProgressScan = 2000;
    private static (string Key, object Args, IReadOnlyList<string> Titles, int More) Because(IReadOnlyList<RecentSeed> seeds) {
        var named = seeds.Take(3).Select(s => s.Title).ToList();
        return ("discover.rail.becauseYouRead", new { list = "{list}" }, named, seeds.Count - named.Count);
    }

    private async Task<IReadOnlyList<RecentSeed>> GetSeedsCachedAsync(ICurrentUser scope, bool refresh, CancellationToken ct) {
        if (scope.UserId <= 0) return [];
        using var versionScope = scopeFactory.CreateScope();
        var versionDb = versionScope.ServiceProvider.GetRequiredService<MakiDbContext>();
        versionDb.Scope.SetUser(scope.UserId, scope.AllRootFolders);
        var versions = await RecommendationFeedbackService.VersionsAsync(versionDb, scope.UserId, ct);
        var multiUser = await Maki.Api.Auth.SingleUserMode.EnabledAccountsAsync(versionDb, ct) > 1;
        var folders = scope.AllRootFolders ? "all" : string.Join(',', scope.RootFolderIds.Order());
        var key = $"{scope.MaxContentRating}|{folders}|{versions.FeedbackRevision}|{versions.SignalRevision}|{StatsEventService.VisibilityVersion}|{multiUser}";
        if (!refresh && _seedsCache.TryGetValue(scope.UserId, out var cached)
            && string.Equals(cached.Key, key, StringComparison.Ordinal)
            && DateTime.UtcNow - cached.BuiltAt < SeedsCacheFor)
            return cached.Seeds;
        var seeds = await RecentSeedsAsync(scope, ct);
        if (_seedsCache.Count >= 64) _seedsCache.Clear();
        _seedsCache[scope.UserId] = new CachedRecentSeeds(key, DateTime.UtcNow, seeds);
        return seeds;
    }

    private async Task<IReadOnlyList<RecentSeed>> RecentSeedsAsync(ICurrentUser scope, CancellationToken ct) {
        if (scope.UserId <= 0) return [];
        using var dbScope = scopeFactory.CreateScope();
        var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(scope.UserId, scope.AllRootFolders);
        // Over-fetch: the rows dropped below (no MangaBaka id, fully incognito, out of scope,
        // dropped or on hold) are only knowable after the join, and taking exactly SeedCount here
        // would hand back fewer seeds than asked for whenever any of them applies.
        // Bulk-marked chapters are skipped: ticking off a back catalogue must not take over recent reading.
        var newest = await ReadCounts.ReadFor(db, scope.UserId).Where(p => !p.BulkMarked).OrderByDescending(p => p.UpdatedAt)
            .Take(RecentProgressScan)
            .Select(p => new { p.SeriesId, p.UpdatedAt })
            .ToListAsync(ct);
        var recent = newest.GroupBy(p => p.SeriesId).Select(g => new { SeriesId = g.Key, LastReadAt = g.Max(p => p.UpdatedAt) })
            .OrderByDescending(x => x.LastReadAt)
            .ToList();
        if (recent.Count == 0) return [];
        // Ignored, thumbed-down, low-rated, over-ceiling and dropped copies are out of the
        // effective population, and this rail seeds automatically, so it must not steer by them or
        // name them in its subtitle (even when a duplicate copy shares the MangaBaka id).
        var snapshot = await seedWeights.SnapshotAsync(db, scope, ct);
        var eligible = snapshot.Effective.EligibleIds.ToHashSet();
        var effectiveSeriesIds = snapshot.EffectiveSeriesIds;
        if (eligible.Count == 0) return [];
        var seeds = new List<RecentSeed>(SeedCount);
        var seen = new HashSet<long>();
        // Walk recency batches until SeedCount eligible seeds are found so a stretch of Dropped,
        // OnHold, incognito or out-of-scope series cannot crowd out older eligible reads.
        const int batchSize = SeedCount * 4;
        for (var offset = 0; offset < recent.Count && seeds.Count < SeedCount; offset += batchSize) {
            var batch = recent.Skip(offset).Take(batchSize).ToList();
            var candidates = batch.Select(r => r.SeriesId).ToList();
            // Fully-incognito series are excluded for the same reason BehavioralTasteService excludes
            // them, only more visibly: their ChapterProgress rows exist, and a rail that says "because
            // you read X" would put a title the user asked to leave no trace of on the front page.
            // ScrobbleOnly is kept because it already counts in Rewind and read history.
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
                // MangaBakaId carries no unique index, so two local series can map to one catalogue
                // entry; keep the more recently read of the pair rather than seeding it twice.
                if (!seen.Add(series.MangaBakaId)) continue;
                seeds.Add(new RecentSeed(series.MangaBakaId, series.Title));
                if (seeds.Count == SeedCount) break;
            }
        }
        return seeds;
    }

    private record RecentSeed(long MangaBakaId, string Title);
}
