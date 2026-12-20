namespace Maki.Api.Services;

public record DiscoverRail(
    string Key, string Title, string Feed, string? Genre, IReadOnlyList<MangaBakaRecommendation> Items, string? Subtitle = null,
    IReadOnlyList<long>? SeedIds = null, RecommendationFilters? Filters = null, [property: JsonIgnore] object? TitleArgs = null,
    [property: JsonIgnore] object? SubtitleArgs = null, IReadOnlyList<string>? SubtitleTitles = null,
    [property: JsonIgnore] int SubtitleMore = 0) {
    public IReadOnlyList<DiscoverCohortGroup>? Groups { get; init; }
}

public record DiscoverCohortGroup(int Key, double Weight, IReadOnlyList<long> SeedIds, int Shared, IReadOnlyList<DiscoverCohortMember> Members);
public record DiscoverCohortMember(string Id, double Share);

public sealed class UnknownFeedException(string feed) : InvalidOperationException(feed) {
    public string Feed { get; } = feed;
}

public sealed class LocalCatalogueUnavailableException(string key) : InvalidOperationException(key) {
    public string Key { get; } = key;
}

public static class BrowseSort {
    public const string Popular = "popular";
    public const string Rating = "rating";
    public const string Newest = "newest";
    public const string Oldest = "oldest";
}

public record DiscoverFeedRequest(
    string Feed, string? Genre = null, RecommendationFilters? Filters = null, int Limit = 120, int Offset = 0,
    string Sort = BrowseSort.Popular, bool ExcludeOwned = false, bool ExcludeInteracted = false, int? ReleasedWithinMonths = null);

public record CreatorRequest(
    string Name, string? Role = null, RecommendationFilters? Filters = null, string Sort = BrowseSort.Popular, int Offset = 0,
    int Limit = 60);

public record CreatorProfile(string Name, IReadOnlyList<string> Roles, int WorkCount, IReadOnlyList<MangaBakaRecommendation> Items);

public record DiscoverSearchRequest(string Query, RecommendationFilters? Filters = null, int Limit = 60, string Engine = DiscoverSearchRequest.AutoEngine) {
    public const string AutoEngine = "auto";
    public const string SemanticEngine = "semantic";
    public const string TitleEngine = "title";
    public bool WantsTitleOnly => string.Equals(Engine, TitleEngine, StringComparison.OrdinalIgnoreCase);
}

public record DiscoverSearchResponse(
    string Mode, IReadOnlyList<MangaBakaRecommendation> Items, string? CorrectedQuery = null,
    IReadOnlyList<ResolvedCredit>? Credits = null, string? Fallback = null);

public class DiscoverService(
    MangaBakaLocalStore store, SemanticSearcher searcher, VectorIndexCache vectorIndex, CatalogueIndexCache catalogueIndex,
    ILogger<DiscoverService> logger) {
    public const int RailSize = 40;
    public const int RefillRailSize = RailSize * 2;
    internal const int TrendingLeadDescriptions = 3;
    internal const int GenreLeadRails = 8;
    internal const int GenreLeadDescriptions = 6;
    internal const int DescriptionRefillHeadroom = RefillRailSize - RailSize;
    private const int MaxSearchLimit = 200;
    internal const int MaxQueryLength = 2000;
    private static readonly TimeSpan QuickReloadWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(12);
    private static (string Key, RecommendationFilters Filters) Ceiling(string? maxContentRating) {
        var allowed = ContentRating.Allowed(maxContentRating);
        return (allowed[^1], new RecommendationFilters(ContentRatings: allowed));
    }

    // Order here is the order rails render on the browse tab. Title is a catalogue key, not display
    // text; see the DiscoverRail.Title doc.
    private static readonly (BrowseFeed Feed, string Key, string Title)[] Rails =
    [
        (BrowseFeed.Trending, "trending", "discover.rail.trending"), (BrowseFeed.Popular, "popular", "discover.rail.popular"),
        (BrowseFeed.New, "new", "discover.rail.new"), (BrowseFeed.TopRated, "top-rated", "discover.rail.topRated"),
        (BrowseFeed.PopularManhwa, "popular-manhwa", "discover.rail.popularManhwa"),
        (BrowseFeed.PopularManhua, "popular-manhua", "discover.rail.popularManhua")];
    // Genres from the MangaBaka vocabulary that reliably fill a popularity-ranked rail. Each gets
    // its own rail on the Genres tab, in this order.
    private static readonly string[] Genres =
    [
        "Action", "Adventure", "Fantasy", "Romance", "Comedy", "Drama", "Slice of Life", "Supernatural", "Mystery", "Horror",
        "Sci-Fi", "Thriller", "Psychological", "Sports", "Martial Arts", "Historical", "School Life", "Boys Love", "Girls Love"];
    // Bounds concurrent scans for the six browse rails. Capped at the rail count, so on a small
    // box this degrades to the old serial behaviour rather than oversubscribing a disk that is
    // already the bottleneck.
    private static readonly int FeedScanConcurrency = Math.Min(Rails.Length, Environment.ProcessorCount);
    private sealed record CachedRails(IReadOnlyList<DiscoverRail> Rails, DateTime GeneratedAt);
    private sealed class RailSet {
        public SemaphoreSlim Build { get; } = new(1, 1);
        public ConcurrentDictionary<string, CachedRails> Entries { get; } = new(StringComparer.Ordinal);
    }

    private readonly RailSet _feeds = new();
    private readonly RailSet _genreFeeds = new();
    public async Task<IReadOnlyList<DiscoverRail>> GetFeedsAsync(bool refresh, string? maxContentRating, CancellationToken ct = default, int depth = RailSize) {
        await EnsureAvailableAsync(ct);
        var (ceiling, filters) = Ceiling(maxContentRating);
        return await CachedAsync(_feeds, ceiling, refresh, depth, async () => {
            var started = DateTime.UtcNow;
            // Bounded-concurrent, same as the genre set below: each rail is an independent query on
            // its own connection. These ran serially until the browse indexes landed, which made a
            // cold cache cost the sum of six full scans rather than the slowest one.
            using var gate = new SemaphoreSlim(FeedScanConcurrency);
            var tasks = Rails.Select(rail => Task.Run(async () => {
                var (feed, key, title) = rail;
                await gate.WaitAsync(ct);
                try {
                    var items = await store.GetBrowseAsync(feed, RefillRailSize, filters: filters, ct: ct);
                    if (items.Count == 0) return null;
                    var keepDescriptions = key == "trending" ? items.Count : 0;
                    return new DiscoverRail(key, title, feed.ToString(), null, SlimForCache(items, keepDescriptions));
                } finally { gate.Release(); }
            }, ct));
            // Preserve the declared rail order (WhenAll keeps input order).
            var rails = (await Task.WhenAll(tasks)).Where(r => r is not null).Cast<DiscoverRail>().ToList();
            logger.LogInformation(
                "Computed {Count} Discover rail(s) for ceiling {Ceiling} in {Elapsed:F1}s",
                rails.Count, ceiling, (DateTime.UtcNow - started).TotalSeconds);
            return rails;
        }, ct);
    }

    private async Task<IReadOnlyList<DiscoverRail>> CachedAsync(
        RailSet set, string ceiling, bool refresh, int depth, Func<Task<IReadOnlyList<DiscoverRail>>> build, CancellationToken ct) {
        set.Entries.TryGetValue(ceiling, out var hit);
        if (hit is not null && !refresh && (Fresh(hit) || set.Build.CurrentCount == 0)) return Slice(hit.Rails, depth);
        await set.Build.WaitAsync(ct);
        try {
            if (set.Entries.TryGetValue(ceiling, out var raced) && Fresh(raced) && (!refresh || !ReferenceEquals(raced, hit)))
                return Slice(raced.Rails, depth);
            var rails = await build();
            set.Entries[ceiling] = new CachedRails(rails, DateTime.UtcNow);
            ScheduleScanCacheDrop();
            return Slice(rails, depth);
        } finally { set.Build.Release(); }
    }

    private static bool Fresh(CachedRails entry) => DateTime.UtcNow - entry.GeneratedAt < CacheFor;
    private static IReadOnlyList<MangaBakaRecommendation> SlimForCache(IReadOnlyList<MangaBakaRecommendation> items, int keepDescriptions) {
        var slim = new List<MangaBakaRecommendation>(items.Count);
        for (var i = 0; i < items.Count; i++) slim.Add(items[i].SlimForWire(keepDescription: i < keepDescriptions));
        return slim;
    }

    private static IReadOnlyList<DiscoverRail> Slice(IReadOnlyList<DiscoverRail> rails, int depth) =>
        depth >= RefillRailSize ? rails : rails.Select(r => r with { Items = r.Items.Take(depth).ToList() }).ToList();
    private static readonly TimeSpan DropQuietPeriod = TimeSpan.FromMinutes(2);
    private readonly object _dropLock = new();
    private CancellationTokenSource? _dropPending;
    private void ScheduleScanCacheDrop() {
        var armed = new CancellationTokenSource();
        CancellationTokenSource? previous;
        lock (_dropLock) {
            previous = _dropPending;
            _dropPending = armed;
        }
        try { previous?.Cancel(); } catch (ObjectDisposedException) {
            // It fired and cleaned itself up between the swap above and here.
        }
        _ = Task.Run(async () => {
            try {
                await Task.Delay(DropQuietPeriod, armed.Token);
                store.DropScanCache();
            } catch (OperationCanceledException) {
                // Another batch arrived; that one owns the drop now.
            } catch (Exception ex) {
                // The rails are built and cached either way; this only hints the kernel.
                logger.LogDebug(ex, "Could not drop the dump from the page cache");
            } finally { armed.Dispose(); }
        });
    }

    public async Task<IReadOnlyList<DiscoverRail>> GetGenreFeedsAsync(bool refresh, string? maxContentRating, CancellationToken ct = default, int depth = RailSize) {
        await EnsureAvailableAsync(ct);
        var (ceiling, filters) = Ceiling(maxContentRating);
        return await CachedAsync(_genreFeeds, ceiling, refresh, depth, async () => {
            var started = DateTime.UtcNow;
            var byGenre = await store.GetGenreBrowseBatchAsync(Genres, RefillRailSize, filters, ct);
            var rails = new List<DiscoverRail>(Genres.Length);
            foreach (var genre in Genres)
                if (byGenre.TryGetValue(genre, out var items) && items.Count > 0) {
                    var keepDescriptions = rails.Count < GenreLeadRails ? items.Count : 0;
                    rails.Add(
                        new DiscoverRail(
                        $"genre-{genre.ToLowerInvariant().Replace(' ', '-')}", "discover.rail.popularInGenre",
                        BrowseFeed.GenreSpotlight.ToString(), genre, SlimForCache(items, keepDescriptions),
                        TitleArgs: new { genre }));
                }
            logger.LogInformation(
                "Computed {Count} Discover genre rail(s) for ceiling {Ceiling} in {Elapsed:F1}s",
                rails.Count, ceiling, (DateTime.UtcNow - started).TotalSeconds);
            return rails;
        }, ct);
    }

    public async Task<IReadOnlyList<MangaBakaRecommendation>> GetFeedAsync(DiscoverFeedRequest request, CancellationToken ct = default, IReadOnlyCollection<long>? exclude = null) {
        await EnsureAvailableAsync(ct);
        if (!Enum.TryParse<BrowseFeed>(request.Feed, ignoreCase: true, out var feed))
            throw new UnknownFeedException(request.Feed);
        // 600 rather than 300: the in-memory path already scans and sorts the whole index whatever
        // the page size is, so the only cost of a deeper page is the hydration query, and browsing a
        // filtered catalogue is exactly the case where people keep pressing Load more.
        var limit = Math.Clamp(request.Limit, 1, 600);
        var offset = Math.Max(0, request.Offset);
        var wantsTags = request.Filters?.NeedsTags == true;
        if (OrderableInIndex(feed) || wantsTags || offset > 0) {
            if (await vectorIndex.GetAsync(ct) is { } index) {
                var ids = SelectRows(index, feed, request, offset, limit, exclude);
                return await store.GetByIdsAsync(ids, request.Filters?.ContentRatings, ct);
            }
            if (wantsTags) logger.LogDebug("Tag filter dropped: the search index is not built, and the dump cannot express it");
        }
        // The dump has its own ordering per feed and no sort parameter, so a sorted Popular request
        // borrows the feed that orders the same way. Oldest has no such feed.
        var sqlFeed = feed != BrowseFeed.Popular ? feed : request.Sort switch {
            BrowseSort.Rating => BrowseFeed.TopRated,
            BrowseSort.Newest => BrowseFeed.New,
            _ => feed,
        };
        if (exclude is not { Count: > 0 })
            return await store.GetBrowseAsync(sqlFeed, limit, request.Genre, request.Filters, ct, ReleasedSince(request));
        // Each excluded id can remove at most one row, so this is enough to fill the page however
        // many of the head rows the caller already owns. The scan costs the same at any LIMIT.
        var fetched = await store.GetBrowseAsync(sqlFeed, limit + exclude.Count, request.Genre, request.Filters, ct, ReleasedSince(request));
        return fetched.Where(r => !long.TryParse(r.ProviderId, out var id) || !exclude.Contains(id)).Take(limit).ToList();
    }

    public async Task<CreatorProfile?> GetCreatorAsync(CreatorRequest request, CancellationToken ct = default, string? maxContentRating = null) {
        await EnsureAvailableAsync(ct);
        if (await catalogueIndex.GetAsync(ct) is not { } catalogue || catalogue.Credits.IsEmpty) return null;
        var role = CreditIndex.ParseRole(request.Role);
        if (!catalogue.Credits.TryResolveFuzzy(request.Name, role, maxDistance: 1, out var nameId)) return null;
        var works = catalogue.Credits.WorksOf(nameId, role);
        var vector = await vectorIndex.GetAsync(ct);
        var visibleWorks = works.Length;
        var allowed = ContentRating.Allowed(maxContentRating);
        if (allowed.Count < ContentRating.All.Length) {
            visibleWorks = await VisibleWorkCountAsync(vector, works, allowed, ct);
            if (visibleWorks == 0) return null;
        }
        // 600 rather than 300: the in-memory path already scans and sorts the whole index whatever
        // the page size is, so the only cost of a deeper page is the hydration query, and browsing a
        // filtered catalogue is exactly the case where people keep pressing Load more.
        var limit = Math.Clamp(request.Limit, 1, 600);
        var offset = Math.Max(0, request.Offset);
        // Ordering and the structured filters both need the index; without it the works still list,
        // in the popularity order CreditIndex stores them in. The content-rating ceiling is the one
        // filter that must not degrade with it — it is what the caller is allowed to see, not how
        // they asked to narrow it — so it is applied during hydration on both paths instead.
        IReadOnlyList<long> page;
        if (vector is { } index) {
            var plan = index.Plan(request.Filters).RestrictTo(index.BuildRowMask(works));
            page = OrderRows(index, plan, request.Sort, offset, limit);
        } else page = works.Skip(offset).Take(limit).ToList();
        return new CreatorProfile(
            catalogue.Credits.NameAt(nameId), catalogue.Credits.RoleLabelsAt(nameId), visibleWorks,
            await store.GetByIdsAsync(page, request.Filters?.ContentRatings, ct));
    }

    public async Task<IReadOnlyList<ResolvedCredit>> SuggestCreditsAsync(string query, string? role, int limit, CancellationToken ct = default, string? maxContentRating = null) {
        if (await catalogueIndex.GetAsync(ct) is not { } catalogue) return [];
        var wanted = CreditIndex.ParseRole(role);
        var take = Math.Clamp(limit, 1, 50);
        var allowed = ContentRating.Allowed(maxContentRating);
        if (allowed.Count == ContentRating.All.Length)
            return catalogue.Credits.Suggest(query, wanted, take)
                .Select(m => new ResolvedCredit(catalogue.Credits.NameAt(m.NameId), catalogue.Credits.RoleLabelsAt(m.NameId), m.WorkCount))
                .ToList();
        var index = await vectorIndex.GetAsync(ct);
        var suggestions = new List<ResolvedCredit>();
        foreach (var match in catalogue.Credits.Suggest(query, wanted, 50)) {
            var visible = await VisibleWorkCountAsync(index, catalogue.Credits.WorksOf(match.NameId, wanted), allowed, ct);
            if (visible > 0) {
                suggestions.Add(new ResolvedCredit(catalogue.Credits.NameAt(match.NameId), catalogue.Credits.RoleLabelsAt(match.NameId), visible));
                if (suggestions.Count == take) break;
            }
        }
        return suggestions;
    }

    internal async Task<int> VisibleWorkCountAsync(VectorIndex? index, IReadOnlyList<long> works, IReadOnlyList<string> ratings, CancellationToken ct) {
        var count = 0;
        var missing = new List<long>();
        var plan = index?.Plan(new RecommendationFilters(ContentRatings: ratings));
        foreach (var id in works)
            if (index is not null && index.TryGetRow(id, out var row)) {
                if (!plan!.Impossible && index.Matches(row, plan)) count++;
            } else missing.Add(id);
        return missing.Count == 0 ? count : count + await store.CountWithinRatingsAsync(missing, ratings, ct);
    }

    private static bool OrderableInIndex(BrowseFeed feed) => feed is
        BrowseFeed.Popular or BrowseFeed.TopRated or
        BrowseFeed.PopularManhwa or BrowseFeed.PopularManhua or BrowseFeed.GenreSpotlight;
    public async Task<int?> CountAsync(DiscoverFeedRequest request, CancellationToken ct = default, IReadOnlyCollection<long>? exclude = null) {
        if (!Enum.TryParse<BrowseFeed>(request.Feed, ignoreCase: true, out var feed) ||
            await vectorIndex.GetAsync(ct) is not { } index)
            return null;
        if (ComposeFilters(feed, request) is not { } filters) return 0;
        var plan = PlanFor(index, filters, request, exclude);
        if (plan.Impossible) return 0;
        var count = 0;
        for (var row = 0; row < index.Count; row++)
            if (index.Matches(row, plan)) count++;
        return count;
    }

    private static IReadOnlyList<long> SelectRows(
        VectorIndex index, BrowseFeed feed, DiscoverFeedRequest request, int offset, int limit, IReadOnlyCollection<long>? exclude) {
        if (ComposeFilters(feed, request) is not { } filters) return [];
        var sort = request.Sort;
        if (feed == BrowseFeed.TopRated) sort = BrowseSort.Rating;
        else if (feed == BrowseFeed.New) sort = BrowseSort.Newest;
        return OrderRows(index, PlanFor(index, filters, request, exclude), sort, offset, limit);
    }

    private static FilterPlan PlanFor(VectorIndex index, RecommendationFilters filters, DiscoverFeedRequest request, IReadOnlyCollection<long>? exclude) {
        var plan = index.Plan(filters) with { MinStartDay = ReleasedSince(request)?.DayNumber };
        return exclude is { Count: > 0 } ? plan with { Exclude = index.BuildRowMask(exclude.ToArray()) } : plan;
    }

    private const int MaxReleasedWithinMonths = 120;
    private static DateOnly? ReleasedSince(DiscoverFeedRequest request) =>
        request.ReleasedWithinMonths is int months and > 0
            ? DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(-Math.Min(months, MaxReleasedWithinMonths))
            : null;
    private const int RatingPopularityGate = 15000;
    private static RecommendationFilters? ComposeFilters(BrowseFeed feed, DiscoverFeedRequest request) {
        var filters = request.Filters ?? RecommendationFilters.None;
        if (feed == BrowseFeed.GenreSpotlight && !string.IsNullOrWhiteSpace(request.Genre))
            filters = filters with { Genres = [.. filters.Genres ?? [], request.Genre] };
        var railType = feed switch {
            BrowseFeed.PopularManhwa => "manhwa",
            BrowseFeed.PopularManhua => "manhua",
            _ => null,
        };
        if (railType is not null) {
            // Intersect rather than overwrite: the rail's own type is part of what was asked for,
            // and a user narrowing it further must not widen it back out.
            filters = filters with {
                Types = filters.Types is { Count: > 0 } chosen
                    ? chosen.Where(t => string.Equals(t, railType, StringComparison.OrdinalIgnoreCase)).ToList()
                    : [railType],
            };
            if (filters.Types.Count == 0) return null;
        }
        return filters;
    }

    internal static IReadOnlyList<long> OrderRows(VectorIndex index, FilterPlan plan, string sort, int offset, int limit, int? today = null) {
        if (plan.Impossible || limit <= 0) return [];
        // Unknown is stored as -1, which a plain ascending compare would rank as the most popular
        // series in the catalogue and the oldest title in it.
        int Rank(int row) => index.PopularityAt(row) == VectorIndex.Unknown ? int.MaxValue : index.PopularityAt(row);
        // An announced title the dump dates in the future has not been released, so it sorts with
        // the undated rows at the end rather than heading "newest".
        var cutoff = today ?? DateOnly.FromDateTime(DateTime.UtcNow).DayNumber;
        int? Released(int row) => index.StartDayAt(row) is var day && day != VectorIndex.Unknown && day <= cutoff ? day : null;
        bool Gated(int row) => Rank(row) < RatingPopularityGate;
        Comparison<int> order = sort switch {
            BrowseSort.Rating => (a, b) => {
                var byGate = Gated(b).CompareTo(Gated(a));
                if (byGate != 0) return byGate;
                var byRating = index.RatingAt(b).CompareTo(index.RatingAt(a));
                return byRating != 0 ? byRating : Rank(a).CompareTo(Rank(b));
            },
            BrowseSort.Newest => (a, b) => {
                var byDate = (Released(b) ?? int.MinValue).CompareTo(Released(a) ?? int.MinValue);
                return byDate != 0 ? byDate : Rank(a).CompareTo(Rank(b));
            },
            BrowseSort.Oldest => (a, b) => {
                var byDate = (Released(a) ?? int.MaxValue).CompareTo(Released(b) ?? int.MaxValue);
                return byDate != 0 ? byDate : Rank(a).CompareTo(Rank(b));
            },
            _ => (a, b) => {
                var byPopularity = Rank(a).CompareTo(Rank(b));
                return byPopularity != 0 ? byPopularity : index.RatingAt(b).CompareTo(index.RatingAt(a));
            },
        };
        // Tie-break by ascending row so bounded pages and deep-page fallbacks agree across the cutoff.
        Comparison<int> totalOrder = (a, b) => {
            var cmp = order(a, b);
            return cmp != 0 ? cmp : a.CompareTo(b);
        };
        // Keep only the top offset+limit rows in a bounded heap for normal pages so concurrent
        // browse requests avoid allocating catalogue-sized LOH lists and sorting every survivor.
        const int BoundedSelectionLimit = 4096;
        var needed = (long)offset + limit;
        if (needed <= BoundedSelectionLimit) {
            var cap = (int)Math.Min(needed, index.Count);
            if (cap == 0) return [];
            // Reversed comparer so the root of the PriorityQueue is the worst kept row.
            var worstFirst = Comparer<int>.Create((a, b) => totalOrder(b, a));
            var heap = new PriorityQueue<int, int>(cap, worstFirst);
            for (var row = 0; row < index.Count; row++) {
                if (!index.Matches(row, plan)) continue;
                if (heap.Count < cap) heap.Enqueue(row, row);
                else if (heap.TryPeek(out var worst, out _) && worstFirst.Compare(row, worst) > 0) heap.DequeueEnqueue(row, row);
            }
            if (heap.Count <= offset) return [];
            var top = new int[heap.Count];
            for (var i = top.Length - 1; i >= 0; i--) top[i] = heap.Dequeue();
            var take = Math.Min(limit, top.Length - offset);
            var ids = new List<long>(take);
            for (var i = offset; i < offset + take; i++) ids.Add(index.IdAt(top[i]));
            return ids;
        }
        var rows = new List<int>(Math.Min(index.Count, 8192));
        for (var row = 0; row < index.Count; row++)
            if (index.Matches(row, plan)) rows.Add(row);
        rows.Sort(totalOrder);
        return rows.Skip(offset).Take(limit).Select(index.IdAt).ToList();
    }

    public async Task<DiscoverSearchResponse> SearchAsync(DiscoverSearchRequest request, CancellationToken ct = default) {
        await EnsureAvailableAsync(ct);
        var query = request.Query?.Trim() ?? string.Empty;
        if (query.Length == 0) return new DiscoverSearchResponse("semantic", []);
        if (query.Length > MaxQueryLength) query = query[..MaxQueryLength].TrimEnd();
        // The semantic searcher clamps its own limit; the title index would take this straight into
        // SQL, so one request could pull the whole catalogue through memory and JSON.
        var limit = Math.Clamp(request.Limit, 1, MaxSearchLimit);
        // The title index honours only the content-rating ceiling, so a query that narrows further
        // waits for the semantic engine to warm rather than answering with titles the filters
        // exclude. Only while the model can load, though: waiting on one that can't answers nothing.
        var narrowed = Narrows(request.Filters);
        if (!request.WantsTitleOnly &&
            ((narrowed && searcher.IsAvailable() && searcher.CanEmbed())
                || await searcher.IsReadyWithinAsync(QuickReloadWait, ct))) {
            var outcome = await searcher.SearchAsync(query, request.Filters, limit, ct);
            if (outcome.Items.Count > 0)
                return new DiscoverSearchResponse("semantic", outcome.Items, outcome.CorrectedQuery, outcome.Credits);
            // A resolved credit that matched nothing is a real answer ("no such author", or nobody
            // whose work fits the filters), not a reason to go looking for title hits that would
            // ignore the credit entirely.
            if (!outcome.Unavailable && (request.Filters is not null || outcome.Credits.Count > 0))
                return new DiscoverSearchResponse("semantic", [], null, outcome.Credits);
        }
        logger.LogDebug("Answering a Discover query from the title index");
        // store.SearchAsync takes a single ceiling rather than a list; recover it from the already
        // ceiling-resolved Filters.ContentRatings (Allowed/Clamp always produce a prefix of
        // ContentRating.All, so its highest member is the ceiling) so this fallback stays in step
        // with the semantic path it stands in for instead of using a different rule.
        //
        // An empty list is a ceiling that admits nothing, not an absent one, and a missing or
        // unreadable list falls back to Safe: this fallback must not be the one path that fails open.
        if (request.Filters?.ContentRatings is { Count: 0 }) return new DiscoverSearchResponse("title", []);
        var maxAllowed = request.Filters?.ContentRatings is { Count: > 0 } allowedRatings
            ? ContentRating.All.LastOrDefault(allowedRatings.Contains) ?? ContentRating.Safe
            : ContentRating.Safe;
        // Filters are applied after the title index answers, so a narrowed query reads deeper first.
        var titleHits = await store.SearchWithCorrectionAsync(query, maxAllowed, limit: narrowed ? MaxSearchLimit : limit, ct: ct);
        var items = await WithinFiltersAsync(titleHits.Items, request.Filters, ct);
        return new DiscoverSearchResponse("title", items.Take(limit).Select(ToRecommendation).ToList(), titleHits.CorrectedQuery, titleHits.Credits);
    }

    private static bool Narrows(RecommendationFilters? f) =>
        f is not null && (
            f.YearMin is not null || f.YearMax is not null || f.MinRating is not null || f.MinChapters is not null || f.MaxChapters is not null ||
            f.Types is { Count: > 0 } || f.Statuses is { Count: > 0 } || f.Genres is { Count: > 0 } ||
            f.Tags is { Count: > 0 } || f.Rules is { Count: > 0 } || f.Hidden is { Count: > 0 } ||
            f.Credits is { Count: > 0 } || f.CreditIds is not null);
    private async Task<IReadOnlyList<MetadataSearchResult>> WithinFiltersAsync(IReadOnlyList<MetadataSearchResult> hits, RecommendationFilters? filters, CancellationToken ct) {
        if (filters is null || !Narrows(filters) || hits.Count == 0) return hits;
        var ids = hits
            .Select(h => long.TryParse(h.ProviderId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
            .ToList();
        var index = await vectorIndex.GetAsync(ct);
        var plan = index?.Plan(filters);
        var unindexed = ids.Where(id => id > 0 && (index is null || !index.TryGetRow(id, out _))).ToList();
        var passing = await store.FilterIdsAsync(unindexed, filters, ct);
        var rows = await store.GetProfileRowsAsync(passing.ToList(), ct);
        return hits
            .Where(
            (_, i) => index is not null && index.TryGetRow(ids[i], out var row) ? index.Matches(row, plan!) : rows.TryGetValue(ids[i], out var profile) && MatchesByName(filters, profile))
            .ToList();
    }

    private static bool MatchesByName(RecommendationFilters filters, MangaBakaProfileRow row) {
        var tags = row.Tags.Select(t => t.Name).ToList();
        return filters.MatchesNames(row.Genres, tags) &&
               (filters.Tags ?? []).All(wanted => tags.Contains(wanted, StringComparer.OrdinalIgnoreCase));
    }

    private static MangaBakaRecommendation ToRecommendation(MetadataSearchResult hit) =>
        new(hit.ProviderId, hit.Title, hit.CoverUrl, hit.Year, hit.Description,
            hit.Status, null, hit.TotalChapters, [], [], false, null, null);
    private async Task EnsureAvailableAsync(CancellationToken ct) {
        if (!await store.IsAvailableAsync(ct))
            throw new LocalCatalogueUnavailableException("error.recommendation.discoverNeedsLocalDb");
    }
}
