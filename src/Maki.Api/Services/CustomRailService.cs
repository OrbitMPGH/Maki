namespace Maki.Api.Services;

public record CustomRailItems(string Source, IReadOnlyList<MangaBakaRecommendation> Items, IReadOnlyList<int> SeriesIds, string? Unavailable = null);

public class CustomRailService(
    MakiDbContext db, ICurrentUser user, RecommendationService recommendations, DiscoverService discover,
    HiddenContentService hidden, MangaBakaLocalStore store, VectorIndexCache vectorIndex, IMemoryCache? cache = null,
    SourceAvailability? sourceAvailability = null, IAppSettings? appSettings = null, IUserSettings? userSettings = null,
    ILogger<CustomRailService>? logger = null, CoverAccentCache? coverAccents = null) {
    private static readonly TimeSpan LibraryRowsFor = TimeSpan.FromSeconds(10);
    private const int RecentProgressScan = 2000;
    public const string CatalogueUnavailable = "catalogue";
    public const string FilterDeleted = "filterDeleted";
    private static readonly JsonSerializerOptions LibrarySpecJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, };
    public async Task<CustomRailItems> ItemsAsync(CustomRailSpec spec, int limit, CancellationToken ct = default) {
        spec = spec.Normalize();
        switch (spec.Source) {
            case CustomRailSources.Library when spec.LibraryFilterId is int filterId:
                return await SavedLibraryFilterAsync(filterId, ct) is { } saved
                    ? new CustomRailItems(spec.Source, [], saved.Take(limit).ToList())
                    : new CustomRailItems(spec.Source, [], [], FilterDeleted);
            case CustomRailSources.Library:
                return new CustomRailItems(spec.Source, [], (await LibraryAsync(spec, ct)).Take(limit).ToList());
            case CustomRailSources.Recommendations:
                if (!await store.IsAvailableAsync(ct)) return new CustomRailItems(spec.Source, [], [], CatalogueUnavailable);
                var filters = await hidden.ApplyAsync(HiddenContentService.Sanitize(RecommendationFilters.FromSpec(spec.Filters)), ct);
                var seeds = spec.Seeds is { Count: > 0 } chosen ? chosen.Select(s => (long)s.Id).ToList() : null;
                var result = await recommendations.GetAsync(
                    new RecommendationRequest(seeds, filters, spec.Obscurity, Diversity: spec.Diversity),
                    user, ct, PoolOrigin.Rail);
                return new CustomRailItems(spec.Source, result.Similar.Take(limit).ToList(), []);
            default:
                try {
                    var scoped = await hidden.ScopeAsync(RecommendationFilters.FromSpec(spec.Filters), user.MaxContentRating, ct);
                    var exclude = await ExclusionsAsync(spec.ExcludeOwned, excludeInteracted: false, ct);
                    var items = await discover.GetFeedAsync(
                        new DiscoverFeedRequest(nameof(BrowseFeed.Popular), Filters: scoped, Limit: limit, Sort: spec.Sort ?? BrowseSort.Popular),
                        ct, exclude);
                    return new CustomRailItems(spec.Source, items, []);
                } catch (InvalidOperationException) { return new CustomRailItems(spec.Source, [], [], CatalogueUnavailable); }
        }
    }

    public async Task<int?> CountAsync(CustomRailSpec spec, CancellationToken ct = default) {
        spec = spec.Normalize();
        if (spec.Source == CustomRailSources.Library)
            return spec.LibraryFilterId is int filterId
                ? (await SavedLibraryFilterAsync(filterId, ct))?.Count
                : (await LibraryAsync(spec, ct)).Count;
        if (spec.Source == CustomRailSources.Recommendations) return null;
        var scoped = await hidden.ScopeAsync(RecommendationFilters.FromSpec(spec.Filters), user.MaxContentRating, ct);
        var exclude = await ExclusionsAsync(spec.ExcludeOwned, excludeInteracted: false, ct);
        return await discover.CountAsync(new DiscoverFeedRequest(nameof(BrowseFeed.Popular), Filters: scoped), ct, exclude);
    }

    public async Task<HashSet<long>> ExclusionsAsync(bool excludeOwned, bool excludeInteracted, CancellationToken ct = default) {
        var excluded = await RecommendationFeedbackService.SuppressedAsync(db, user.UserId, ct);
        if (excludeInteracted)
            excluded.UnionWith(
        await db.RecommendationFeedback.AsNoTracking().Where(x => x.UserId == user.UserId && x.Sentiment != RecommendationSentiment.None).Select(x => x.ProviderId).ToListAsync(ct));
        if (excludeOwned || excludeInteracted)
            excluded.UnionWith(await db.Series.AsNoTracking().Where(s => s.MangaBakaId != null).Select(s => (long)s.MangaBakaId!.Value).ToListAsync(ct));
        return excluded;
    }

    private async Task<IReadOnlyList<int>> LibraryAsync(CustomRailSpec spec, CancellationToken ct) {
        var filters = HiddenContentService.Sanitize(RecommendationFilters.FromSpec(spec.Filters));
        var rows = await LibraryRowsAsync(ct);
        // The index answers tags with their subtags and weights, and knows each title's score and
        // rank. It is only worth loading for a filter or sort that needs one of those; genres, years
        // and the rest are on the series already.
        var needsIndex = filters.NeedsTags || filters.MinRating is not null || spec.Sort == CustomRailSorts.Popular;
        var index = needsIndex && await store.IsAvailableAsync(ct) ? await vectorIndex.GetAsync(ct) : null;
        var plan = index?.Plan(filters);
        int? RowOf(LibraryRailRow r) =>
            index is not null && r.MangaBakaId is long id && index.TryGetRow(id, out var row) ? row : null;
        var matching = rows
            .Where(r => LibraryRailFilter.MatchesCredits(r, filters) &&
                (RowOf(r) is int row ? index!.Matches(row, plan!) : LibraryRailFilter.MatchesLocal(r, filters)))
            .ToList();
        var lastRead = spec.Sort == CustomRailSorts.Read ? await LastReadAsync(ct) : new Dictionary<int, DateTime>();
        return LibraryRailFilter.Order(matching, spec.Sort, lastRead, r =>
            RowOf(r) is int row && index!.PopularityAt(row) is var rank && rank != VectorIndex.Unknown ? rank : null);
    }

    private async Task<IReadOnlyList<int>?> SavedLibraryFilterAsync(int filterId, CancellationToken ct) {
        var stored = await db.SavedFilters.AsNoTracking()
            .Where(f => f.Id == filterId && f.UserId == user.UserId && f.Scope == SavedFilter.LibraryScope)
            .Select(f => f.Spec)
            .FirstOrDefaultAsync(ct);
        if (stored is null) return null;
        LibraryFilterSpec filter;
        try { filter = JsonSerializer.Deserialize<LibraryFilterSpec>(stored, LibrarySpecJson) ?? new LibraryFilterSpec(); } catch (JsonException) { filter = new LibraryFilterSpec(); }
        var (rows, readTracking) = await LibraryListAsync(ct);
        var context = new LibraryFilterContext(readTracking, user.MaxContentRating, DateTime.UtcNow);
        return LibraryFilterEvaluator.Apply(rows, filter, context).Select(s => s.Id).ToList();
    }

    private static readonly KeyedAsyncLock<string> LibraryListBuilds = new();
    private async Task<(IReadOnlyList<SeriesDto> Rows, bool ReadTracking)> LibraryListAsync(CancellationToken ct) {
        var key = (Kind: "library-list-rows", user.UserId, user.AllRootFolders,
            Folders: string.Join(',', user.RootFolderIds.Order()));
        if (cache is not null && cache.TryGetValue(key, out (IReadOnlyList<SeriesDto>, bool) hit) && hit.Item1 is not null)
            return hit;
        // Several rails on Home load at once, and each would otherwise build the whole list.
        using var building = await LibraryListBuilds.AcquireAsync(key.ToString(), ct);
        if (cache is not null && cache.TryGetValue(key, out hit) && hit.Item1 is not null) return hit;
        if (sourceAvailability is null || appSettings is null)
            throw new InvalidOperationException("Saved Library filter rails need SourceAvailability and IAppSettings.");
        var titleLanguage = userSettings is null ? null : await userSettings.GetAsync(SettingKeys.UiTitleLanguage, ct);
        var rows = await LibraryListRows.BuildAsync(
            db, sourceAvailability, store, appSettings, titleLanguage,
            (ILogger?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, null, ct, coverAccents);
        // The client's useReadTracking: the built-in reader has been used, or Kavita is connected.
        var readTracking = await db.ChapterProgress.AnyAsync(ct) ||
                           (!string.IsNullOrWhiteSpace(await appSettings.GetAsync(SettingKeys.KavitaUrl, ct)) &&
                            !string.IsNullOrWhiteSpace(await appSettings.GetAsync(SettingKeys.KavitaApiKey, ct)));
        (IReadOnlyList<SeriesDto>, bool) result = (rows, readTracking);
        cache?.Set(key, result, LibraryRowsFor);
        return result;
    }

    private async Task<IReadOnlyList<LibraryRailRow>> LibraryRowsAsync(CancellationToken ct) {
        var key = (Kind: "library-rail-rows", user.UserId, user.AllRootFolders,
            Folders: string.Join(',', user.RootFolderIds.Order()));
        if (cache is not null && cache.TryGetValue(key, out IReadOnlyList<LibraryRailRow>? hit) && hit is not null) return hit;
        var rows = await db.Series.AsNoTracking().Active()
            .Select(
            s => new LibraryRailRow(
            s.Id, s.MangaBakaId, s.Title, s.SortTitle, s.Genres, s.Tags, s.ContentRating, s.Year, s.Status, s.Type,
            s.TotalChapters, s.Added, s.AuthorStory, s.AuthorArt, s.Publisher))
            .ToListAsync(ct);
        cache?.Set(key, (IReadOnlyList<LibraryRailRow>)rows, LibraryRowsFor);
        return rows;
    }

    private async Task<Dictionary<int, DateTime>> LastReadAsync(CancellationToken ct) {
        var recent = await db.ChapterProgress.AsNoTracking().OwnedByScopeUser(db).OrderByDescending(p => p.UpdatedAt)
            .Take(RecentProgressScan)
            .Select(p => new { p.SeriesId, p.UpdatedAt })
            .ToListAsync(ct);
        return recent.GroupBy(p => p.SeriesId).ToDictionary(g => g.Key, g => g.Max(p => p.UpdatedAt));
    }
}
