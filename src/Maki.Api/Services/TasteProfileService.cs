namespace Maki.Api.Services;

public enum TasteView { Read, Shelf }
public record TasteFacet(string Name, double Weight, double Share, int Support, double? OverIndexShelf, double? OverIndexCatalogue);
public record TasteYearFacet(int Year, double Weight, double Share);
public record TasteSeriesRef(int SeriesId, string Title, string? CoverUrl);
public record TasteUnderFacet(string Name, bool IsGenre, int Owned, int Read, double Ratio, int Unread, IReadOnlyList<TasteSeriesRef> Examples);
public record TasteDeepCut(int SeriesId, string Title, string? CoverUrl, int Rank);

public record TastePopularity(
    IReadOnlyList<double> Read, IReadOnlyList<double> Shelf, int ReadRanked, int ShelfRanked, IReadOnlyList<TasteDeepCut> DeepCuts);

public record TasteProfile(
    IReadOnlyList<TasteFacet> Creators, IReadOnlyList<TasteFacet> Genres, IReadOnlyList<TasteFacet> Tags,
    IReadOnlyList<TasteFacet> Types, IReadOnlyList<TasteYearFacet> Years, int SeriesCount, int LibraryCount,
    bool CatalogueBaselineAvailable, string? CatalogueBaselineSource, DateTime GeneratedAt,
    IReadOnlyList<TasteUnderFacet>? UnderRead = null, TastePopularity? Popularity = null);

public class TasteProfileService(
    IServiceScopeFactory scopeFactory, SeedWeightService seedWeights, MangaBakaLocalStore store, VectorIndexCache vectorIndex,
    ReaderCohortCache readerCohorts, ILogger<TasteProfileService> logger) {
    const int MinSupport = 3;
    const int TopN = 20;
    const int MinUnderOwned = 5;
    const double UnderRatio = 0.65;
    const int MinUnderRead = 5;
    const int UnderShown = 3;
    const int UnderExamples = 5;
    const int DeepCutsShown = 6;
    static readonly int[] PopularityBands = [100, 1_000, 10_000];
    static readonly HashSet<string> AdultGenres = new(OrdIgnoreCase) { "Erotica", "Hentai", "Smut", "Adult", "Pornographic", };
    const int CacheSlots = 40;
    static readonly TimeSpan CacheFor = Mins(30);
    static readonly TimeSpan CatalogueBaselineFor = Hours(24);
    readonly SemaphoreSlim _lock = new(1, 1);
    readonly Dictionary<string, (TasteProfile Profile, DateTime GeneratedAt)> _cache = [];

    readonly SemaphoreSlim _catalogueLock = new(1, 1);
    (CatalogueBaseline Baseline, DateTime BuiltAt, WeakReference<VectorIndex> Index)? _catalogue;
    public async Task<TasteProfile> GetAsync(ICurrentUser scope, TasteView view, bool refresh, CancellationToken ct = default) {

        SeedSnapshot snapshot;
        long signalRevision;
        using (var dbScope = scopeFactory.CreateScope()) {
            var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
            db.Scope.SetUser(scope.UserId, scope.AllRootFolders);
            snapshot = await seedWeights.SnapshotAsync(db, scope, ct);
            signalRevision = (await RecommendationFeedbackService.VersionsAsync(db, scope.UserId, ct)).SignalRevision;
        }
        var key = $"{scope.UserId}:{view}:{scope.MaxContentRating}:{signalRevision}:" +
                  $"{scope.AllRootFolders}:{string.Join(',', scope.RootFolderIds.Order())}:{snapshot.Fingerprint()}";
        await _lock.WaitAsync(ct);
        try {
            if (!refresh && _cache.TryGetValue(key, out var hit) && UtcNow - hit.GeneratedAt < CacheFor)
                return hit.Profile;
            var profile = await BuildAsync(scope, snapshot, view, ct);
            _cache[key] = (profile, UtcNow);
            Evict();
            return profile;
        } finally { _lock.Release(); }
    }

    void Evict() {
        foreach (var stale in _cache.Where(kv => UtcNow - kv.Value.GeneratedAt >= CacheFor).Select(kv => kv.Key).ToList())
            _cache.Remove(stale);
        while (_cache.Count > CacheSlots) _cache.Remove(_cache.MinBy(kv => kv.Value.GeneratedAt).Key);
    }

    async Task<TasteProfile> BuildAsync(ICurrentUser scope, SeedSnapshot snapshot, TasteView view, CancellationToken ct) {

        var seeded = snapshot.Observed;

        var readIds = snapshot.Signals.Keys.ToHashSet();
        if (seeded.EligibleIds.Count == 0) return new TasteProfile([], [], [], [], [], 0, 0, false, null, UtcNow);

        var rows = await store.GetProfileRowsAsync(seeded.EligibleIds, ct);
        var population = view == TasteView.Read ? seeded.EligibleIds.Where(readIds.Contains).ToList() : seeded.EligibleIds.ToList();
        var profile = Aggregate(population, rows, seeded.Weights);

        var baseline = Aggregate(seeded.EligibleIds, rows, weights: null);
        var catalogue = await GetCatalogueBaselineAsync(ct);

        var readEligible = seeded.EligibleIds.Where(readIds.Contains).ToList();
        var under = UnderRead(seeded.EligibleIds, readEligible, rows);
        var popularity = Popularity(await store.GetPopularityRanksAsync(seeded.EligibleIds, ct), seeded.EligibleIds, readEligible);
        var refs = await SeriesRefsAsync(scope, [.. under.SelectMany(u => u.Examples), .. popularity?.DeepCuts.Select(d => d.Id) ?? []], ct);
        return new TasteProfile(

            Creators: Facets(profile.Creators, profile.CreatorSupport, baseline.Creators, null),
            Genres: Facets(profile.Genres, profile.GenreSupport, baseline.Genres, catalogue?.GenreShare),
            Tags: Facets(profile.Tags, profile.TagSupport, baseline.Tags, catalogue?.TagShare),

            Types: Facets(profile.Types, profile.TypeSupport, baseline.Types, null),
            Years: Years(profile.Years),
            SeriesCount: profile.SeriesCount,
            LibraryCount: seeded.EligibleIds.Count,
            CatalogueBaselineAvailable: catalogue is not null,
            CatalogueBaselineSource: catalogue?.Source,
            GeneratedAt: UtcNow,
            UnderRead: [.. under.Select(u => new TasteUnderFacet(
            u.Name, u.IsGenre, u.Owned, u.Read, u.Ratio, u.Unread, [.. u.Examples.Where(refs.ContainsKey).Select(id => refs[id])]))],
            Popularity: popularity is null ? null : new TastePopularity(
            popularity.Read, popularity.Shelf, popularity.ReadRanked, popularity.ShelfRanked,
            [.. popularity.DeepCuts.Where(d => refs.ContainsKey(d.Id)).Select(d => new TasteDeepCut(refs[d.Id].SeriesId, refs[d.Id].Title, refs[d.Id].CoverUrl, d.Rank))]));
    }

    record Under(string Name, bool IsGenre, int Owned, int Read, double Ratio, int Unread, IReadOnlyList<long> Examples);
    static IReadOnlyList<Under> UnderRead(IReadOnlyList<long> shelf, IReadOnlyList<long> read, IReadOnlyDictionary<long, MangaBakaProfileRow> rows) {
        var readSet = read.ToHashSet();
        var shelfRows = shelf.Distinct().Where(rows.ContainsKey).ToList();
        var readCount = shelfRows.Count(readSet.Contains);
        if (readCount < MinUnderRead || shelfRows.Count - readCount < MinUnderOwned) return [];

        var genreNames = shelfRows.SelectMany(id => rows[id].Genres).Where(g => !Blank(g)).Select(g => g.Trim())
            .ToHashSet(OrdIgnoreCase);
        var facets = new Dictionary<string, (string Name, bool IsGenre, List<long> Ids)>(OrdIgnoreCase);
        foreach (var id in shelfRows) {
            var row = rows[id];
            foreach (var genre in row.Genres.Where(g => !Blank(g) && !AdultGenres.Contains(g))
                         .Distinct(OrdIgnoreCase))
                Add(genre, true, id);

            foreach (var tag in row.Tags.Where(t => !t.IsSpoiler && t.Weight is "core" or "defining").Select(t => t.Name)
                         .Where(t => !Blank(t) && !AdultGenres.Contains(t) && !genreNames.Contains(t.Trim()))
                         .Distinct(OrdIgnoreCase))
                Add(tag, false, id);
        }
        return facets.Values
            .Select(f => {
                var owned = f.Ids.Count;
                var readHere = f.Ids.Count(readSet.Contains);
                var ratio = (double)readHere / readCount / ((double)owned / shelfRows.Count);
                var unread = f.Ids.Where(id => !readSet.Contains(id)).ToList();
                return new Under(f.Name, f.IsGenre, owned, readHere, ratio, unread.Count, [.. unread.Take(UnderExamples)]);
            })
            .Where(u => u.Owned >= MinUnderOwned && u.Ratio <= UnderRatio && u.Unread > 0)

            .OrderBy(u => u.Ratio)
            .ThenByDescending(u => u.Owned)
            .ThenBy(u => u.Name, OrdIgnoreCase)
            .Take(UnderShown)
            .ToList();
        void Add(string name, bool isGenre, long id) {
            var key = name.Trim();
            if (!facets.TryGetValue(key, out var facet)) facet = facets[key] = (key, isGenre, []);
            if (facet.Ids.Count == 0 || facet.Ids[^1] != id) facet.Ids.Add(id);
        }
    }

    record BandShares(
        IReadOnlyList<double> Read, IReadOnlyList<double> Shelf, int ReadRanked, int ShelfRanked,
        IReadOnlyList<(long Id, int Rank)> DeepCuts);
    static BandShares? Popularity(IReadOnlyDictionary<long, int> stored, IReadOnlyList<long> shelf, IReadOnlyList<long> read) {
        var ranks = shelf.Distinct().Where(stored.ContainsKey).ToDictionary(id => id, id => stored[id]);
        var readRanks = read.Distinct().Where(ranks.ContainsKey).Select(id => (Id: id, Rank: ranks[id])).ToList();
        if (readRanks.Count < MinUnderRead) return null;
        return new BandShares(
        Shares(readRanks.Select(x => x.Rank).ToList()), Shares([.. ranks.Values]), readRanks.Count, ranks.Count,
        [.. readRanks.Where(x => x.Rank > PopularityBands[^1] / 10).OrderByDescending(x => x.Rank).Take(DeepCutsShown)]);
        static IReadOnlyList<double> Shares(List<int> ranks) {
            var counts = new double[PopularityBands.Length + 1];
            foreach (var rank in ranks) {
                var band = Array.FindIndex(PopularityBands, limit => rank <= limit);
                counts[band < 0 ? PopularityBands.Length : band]++;
            }
            return [.. counts.Select(c => ranks.Count == 0 ? 0 : c / ranks.Count)];
        }
    }

    async Task<Dictionary<long, TasteSeriesRef>> SeriesRefsAsync(ICurrentUser scope, IReadOnlyCollection<long> ids, CancellationToken ct) {
        if (ids.Count == 0) return [];
        using var dbScope = scopeFactory.CreateScope();
        var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(scope.UserId, scope.AllRootFolders);
        var wanted = ids.Select(id => (int?)id).ToHashSet();
        var rows = await db.Series
            .Where(s => s.MangaBakaId != null && wanted.Contains(s.MangaBakaId) && s.Incognito != IncognitoMode.Full)
            .Select(s => new { s.Id, s.Title, s.MangaBakaId, s.CoverPath, s.LastMetadataRefresh })
            .ToListAsync(ct);
        return rows.GroupBy(r => (long)r.MangaBakaId!.Value)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(r => r.Id).Select(r => new TasteSeriesRef(r.Id, r.Title, SeriesDto.CoverUrlFor(r.Id, r.CoverPath, r.LastMetadataRefresh))).First());
    }

    static IReadOnlyList<TasteFacet> Facets(
        Dictionary<string, double> weights, Dictionary<string, int> support, Dictionary<string, double> shelfWeights,
        IReadOnlyDictionary<string, double>? catalogueShare) {
        var total = weights.Values.Sum();
        var shelfTotal = shelfWeights.Values.Sum();
        if (total <= 0) return [];
        return weights
            .Select(kv => {
                var share = kv.Value / total;
                var enoughSupport = support.GetValueOrDefault(kv.Key) >= MinSupport;
                double? shelf = null;
                if (enoughSupport && shelfTotal > 0) {
                    var shelfShare = shelfWeights.GetValueOrDefault(kv.Key) / shelfTotal;
                    shelf = shelfShare > 0 ? share / shelfShare : null;
                }
                double? catalogue = null;
                if (enoughSupport && catalogueShare is not null && catalogueShare.TryGetValue(kv.Key, out var catShare) && catShare > 0)
                    catalogue = share / catShare;
                return new TasteFacet(kv.Key, kv.Value, share, support.GetValueOrDefault(kv.Key), shelf, catalogue);
            })
            .OrderByDescending(f => f.Weight)
            .ThenBy(f => f.Name, OrdIgnoreCase)
            .Take(TopN)
            .ToList();
    }

    static IReadOnlyList<TasteYearFacet> Years(Dictionary<string, double> years) {
        var total = years.Values.Sum();
        if (total <= 0) return [];
        return years.Select(kv => new TasteYearFacet(int.Parse(kv.Key), kv.Value, kv.Value / total)).OrderBy(y => y.Year)
            .ToList();
    }

    static Aggregated Aggregate(IReadOnlyList<long> ids, IReadOnlyDictionary<long, MangaBakaProfileRow> rows, IReadOnlyDictionary<long, double>? weights) {
        var result = new Aggregated();
        var total = 0.0;
        var counted = new List<(MangaBakaProfileRow Row, double Weight)>();
        foreach (var id in ids) {
            if (!rows.TryGetValue(id, out var row)) continue;
            var weight = weights is null ? 1.0 : Max(0, weights.GetValueOrDefault(id, 1.0));
            counted.Add((row, weight));
            total += weight;
        }
        result.SeriesCount = counted.Count;
        if (total <= 0) return result;
        foreach (var (row, weight) in counted) {
            var share = weight / total;
            foreach (var genre in Distinct(row.Genres)) Add(result.Genres, result.GenreSupport, genre, share);
            foreach (var tag in row.Tags) {

                if (tag.IsSpoiler) continue;
                Add(result.Tags, result.TagSupport, tag.Name, share * BucketWeight(tag.Weight));
            }

            foreach (var credit in Distinct(row.Authors.Concat(row.Artists)).Where(CreditNames.IsPerson))
                Add(result.Creators, result.CreatorSupport, credit, share);
            if (!Blank(row.Type)) Add(result.Types, result.TypeSupport, row.Type, share);
            if (row.Year is > 0) Add(result.Years, null, row.Year.Value.ToString(), share);
        }
        return result;
        static void Add(Dictionary<string, double> bucket, Dictionary<string, int>? support, string key, double share) {
            bucket[key] = bucket.GetValueOrDefault(key) + share;
            if (support is not null) support[key] = support.GetValueOrDefault(key) + 1;
        }
        static IEnumerable<string> Distinct(IEnumerable<string> values) =>
            values.Where(v => !Blank(v)).Distinct(OrdIgnoreCase);
    }

    static double BucketWeight(string bucket) => bucket.ToLowerInvariant() switch {
        "core" => 1.0,
        "defining" => 0.75,
        "recurrent" => 0.5,
        _ => 0.25,
    };
    async Task<CatalogueBaseline?> GetCatalogueBaselineAsync(CancellationToken ct) {
        var cohorts = await readerCohorts.GetAsync(ct);
        await _catalogueLock.WaitAsync(ct);
        try {

            if (_catalogue is { } cached && UtcNow - cached.BuiltAt < CatalogueBaselineFor
                && cached.Baseline.CohortsAt == cohorts?.GeneratedAt
                && (vectorIndex.TryGetLoaded() is not { } live
                    || cached.Index.TryGetTarget(out var source) && ReferenceEquals(source, live)))
                return cached.Baseline;
            var index = await vectorIndex.GetAsync(ct);
            if (index is null || index.Count == 0) return null;
            var started = UtcNow;
            var built = BuildCatalogueBaseline(index, cohorts);
            _catalogue = (built, UtcNow, new WeakReference<VectorIndex>(index));
            logger.LogInformation(
                "Built taste catalogue baseline over {Rows} rows from {Source} in {Elapsed:F1}s",
                index.Count, built.Source, (UtcNow - started).TotalSeconds);
            return built;
        } finally { _catalogueLock.Release(); }
    }

    static CatalogueBaseline BuildCatalogueBaseline(VectorIndex index, ReaderCohortIndex? cohorts) {
        Dictionary<int, double> genres = [];
        Dictionary<int, double> tags = [];
        var total = 0.0;
        var scale = cohorts is null ? 0 : Log(1 + Max(1, cohorts.CompletionP99));
        for (var row = 0; row < index.Count; row++) {
            var weight = cohorts is null
                ? PopularityWeight(index.PopularityAt(row), index.Count)
                : ReaderWeight(cohorts, index.IdAt(row), scale);
            total += weight;
            foreach (var genre in index.GenresAt(row)) genres[genre] = genres.GetValueOrDefault(genre) + weight;
            foreach (var (id, _) in TagMath.Unpack(index.TagsAt(row)))
                tags[id] = tags.GetValueOrDefault(id) + weight;
        }
        var genreShares = new Dictionary<string, double>(OrdIgnoreCase);
        foreach (var (name, id) in index.GenreVocabulary)
            if (genres.TryGetValue(id, out var weight)) genreShares[name] = weight / total;

        var tagShares = new Dictionary<string, double>(OrdIgnoreCase);
        foreach (var (name, ids) in index.TagVocabulary) {
            var sum = ids.Sum(id => tags.GetValueOrDefault(id));
            if (sum > 0) tagShares[name] = sum / total;
        }
        return new CatalogueBaseline(genreShares, tagShares, cohorts is null ? "popularity" : "readers", cohorts?.GeneratedAt);
    }

    static double PopularityWeight(int popularity, int count) {
        if (popularity == VectorIndex.Unknown || count <= 1) return 0.15 + 0.85 * 0.5;
        var percentile = 1.0 - (popularity - 1) / (double)(count - 1);
        return 0.15 + 0.85 * Clamp(percentile, 0, 1);
    }

    static double ReaderWeight(ReaderCohortIndex cohorts, long mangaBakaId, double scale) {
        if (!cohorts.TryGetSlot(mangaBakaId, out var slot)) return 0.15;
        var completions = cohorts.GlobalCompletionsAt(slot);
        return completions <= 0 || scale <= 0 ? 0.15 : 0.15 + (0.85 * Clamp(Log(1 + completions) / scale, 0, 1));
    }

    class Aggregated {
        public Dictionary<string, double> Genres { get; } = new(OrdIgnoreCase);
        public Dictionary<string, double> Tags { get; } = new(OrdIgnoreCase);
        public Dictionary<string, double> Creators { get; } = new(OrdIgnoreCase);
        public Dictionary<string, double> Types { get; } = new(OrdIgnoreCase);
        public Dictionary<string, double> Years { get; } = new(OrdIgnoreCase);
        public Dictionary<string, int> GenreSupport { get; } = new(OrdIgnoreCase);
        public Dictionary<string, int> TagSupport { get; } = new(OrdIgnoreCase);
        public Dictionary<string, int> CreatorSupport { get; } = new(OrdIgnoreCase);
        public Dictionary<string, int> TypeSupport { get; } = new(OrdIgnoreCase);
        public int SeriesCount { get; set; }
    }

    class CatalogueBaseline(
        IReadOnlyDictionary<string, double> genreShare, IReadOnlyDictionary<string, double> tagShare, string source,
        DateTime? cohortsAt) {
        public string Source { get; } = source;
        public DateTime? CohortsAt { get; } = cohortsAt;
        public IReadOnlyDictionary<string, double> GenreShare { get; } = genreShare;
        public IReadOnlyDictionary<string, double> TagShare { get; } = tagShare;
    }
}
