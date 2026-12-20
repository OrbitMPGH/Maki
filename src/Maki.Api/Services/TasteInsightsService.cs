namespace Maki.Api.Services;

public record TasteMember(int SeriesId, string Title, string? CoverUrl, long MangaBakaId);

public record TasteGroup(
    string Label, IReadOnlyList<string> Tags, int Size, double Share, double Coherence, IReadOnlyList<TasteMember> Examples,
    IReadOnlyList<long> SeedIds, IReadOnlyList<MangaBakaRecommendation> Picks);

public record TasteDriftPoint(
    string Bucket, int SeriesCount, double SimilarityToStart, double SimilarityToPrevious, IReadOnlyList<string> DistinctiveTags,
    TasteMember? Example, IReadOnlyList<TasteMember> Examples);

public record TasteShelfPick(
    int SeriesId, string Title, string? CoverUrl, long MangaBakaId, double Fit, string? Reason, int ReasonCount,
    bool FromRecommendation, bool OnHold, double? ResumeAt, bool Ready, int? NextChapterId = null);

public record TasteSideLane(string? Type, string Bucket, int Read, int Owned, IReadOnlyList<TasteMember> Examples, IReadOnlyList<long> SeedIds);

public record TasteInsights(
    IReadOnlyList<TasteGroup> Groups, string? GroupsUnavailable, TasteMember? OddOneOut, double? OddOneOutSimilarity,
    IReadOnlyList<TasteDriftPoint> Drift, string? DriftUnavailable, int Covered, int Total, string? Unavailable,
    DateTime GeneratedAt, [property: JsonIgnore] object? UnavailableArgs = null, IReadOnlyList<TasteShelfPick>? ShelfPicks = null,
    IReadOnlyList<TasteSideLane>? SideLanes = null);

public class TasteInsightsService(
    IServiceScopeFactory scopeFactory, SeedWeightService seedWeights, MangaBakaLocalStore store, VectorIndexCache vectorIndex,
    EmbeddingStore embeddings, ILogger<TasteInsightsService> logger) {
    const int MaxPoints = 1500;
    const int ExamplesPerGroup = 10;
    const int ExamplesPerQuarter = 5;
    const int ShelfPicksShown = 12;
    const int ShelfPicksRanked = 16;
    const int MinShelfSide = 3;
    const int MinReasonCount = 3;
    const int LaneExamples = 3;
    const int LabelTags = 3;
    internal const byte MinTagClass = TagMath.Defining;
    internal static readonly HashSet<string> GroupCategories = new(OrdIgnoreCase) { "Themes", "Settings", "Relationship", "Activities", "Occupations", "Species & Creatures", "World Building" };
    internal static readonly HashSet<string> DemographicGenres = new(OrdIgnoreCase) { "Shounen", "Shoujo", "Seinen", "Josei", "Kodomo", };
    const int GroupScan = 240;
    const int PicksPerGroup = 15;
    const int PickPool = 60;
    const int MinBucketSeries = 3;
    const int CacheSlots = 40;
    static readonly TimeSpan CacheFor = Mins(30);
    readonly SemaphoreSlim _lock = new(1, 1);
    readonly Dictionary<string, (TasteInsights Insights, DateTime GeneratedAt)> _cache = [];
    record Point(
        int SeriesId, string Title, string? CoverUrl, long MangaBakaId, int Row, float[] Vector, DateTime? FirstReadAt,
        IReadOnlyList<string> Genres);
    record Facet(string Key, string Name, bool IsTag, double Specificity);
    public async Task<TasteInsights> GetAsync(
        ICurrentUser scope, TasteView view, bool refresh, IReadOnlyList<CatalogueTerm>? hidden = null,
        CancellationToken ct = default) {

        SeedSnapshot snapshot;
        HashSet<long> suppressed;
        long feedbackRevision;
        long signalRevision;
        long nextDismissalExpiry;
        bool multiUser;
        using (var inputScope = scopeFactory.CreateScope()) {
            var inputDb = inputScope.ServiceProvider.GetRequiredService<MakiDbContext>();
            inputDb.Scope.SetUser(scope.UserId, scope.AllRootFolders);
            var versions = await RecommendationFeedbackService.VersionsAsync(inputDb, scope.UserId, ct);
            feedbackRevision = versions.FeedbackRevision;
            signalRevision = versions.SignalRevision;
            var now = UtcNow;
            nextDismissalExpiry = (await inputDb.RecommendationFeedback.AsNoTracking()
                .Where(x => x.UserId == scope.UserId && x.Suppression == RecommendationSuppression.Dismissed && x.DismissedUntilUtc > now)
                .OrderBy(x => x.DismissedUntilUtc)
                .Select(x => x.DismissedUntilUtc).FirstOrDefaultAsync(ct))?.Ticks ?? 0;
            snapshot = await seedWeights.SnapshotAsync(inputDb, scope, ct);
            suppressed = await RecommendationFeedbackService.SuppressedAsync(inputDb, scope.UserId, ct);
            multiUser = await Maki.Api.Auth.SingleUserMode.EnabledAccountsAsync(inputDb, ct) > 1;
        }
        var key = $"{scope.UserId}:{view}:{feedbackRevision}:{signalRevision}:{nextDismissalExpiry}:{scope.MaxContentRating}:" +
            $"{scope.AllRootFolders}:{string.Join(',', scope.RootFolderIds.Order())}:{multiUser}:{snapshot.Fingerprint()}:" +
            CatalogueRules.TermsKey(hidden);
        TasteInsights insights;
        await _lock.WaitAsync(ct);
        try {
            if (!refresh && _cache.TryGetValue(key, out var hit) && UtcNow - hit.GeneratedAt < CacheFor)
                insights = hit.Insights;
            else {
                insights = await BuildAsync(scope, snapshot, suppressed, view, hidden, ct);
                _cache[key] = (insights, UtcNow);
                foreach (var stale in _cache.Where(kv => UtcNow - kv.Value.GeneratedAt >= CacheFor).Select(kv => kv.Key).ToList())
                    _cache.Remove(stale);
                while (_cache.Count > CacheSlots) _cache.Remove(_cache.MinBy(kv => kv.Value.GeneratedAt).Key);
            }
        } finally { _lock.Release(); }

        return await WithShelfStateAsync(scope, insights, ct);
    }

    static TasteInsights Nothing(string why, object? args = null, int covered = 0, int total = 0) =>
        new([], null, null, null, [], null, covered, total, why, UtcNow, args);
    async Task<TasteInsights> BuildAsync(
        ICurrentUser scope, SeedSnapshot snapshot, HashSet<long> suppressed, TasteView view,
        IReadOnlyList<CatalogueTerm>? hidden, CancellationToken ct) {
        var index = await vectorIndex.GetAsync(ct);
        if (index is null || index.Count == 0) return Nothing("discover.tasteInsights.indexNotBuilt");
        var seeded = snapshot.Effective;
        var readIds = snapshot.Signals.Keys.ToHashSet();
        var effectiveReadIds = (snapshot.EffectiveSignals ?? snapshot.Signals).Keys.ToHashSet();
        List<LibraryRow> library;
        Dictionary<int, DateTime> firstReadAt;
        ShelfState shelfState;
        using (var dbScope = scopeFactory.CreateScope()) {
            var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
            db.Scope.SetUser(scope.UserId, scope.AllRootFolders);
            library = await LibraryRowsAsync(db, ct);
            firstReadAt = await FirstReadAtAsync(db, scope.UserId, ct);
            shelfState = await ShelfStateAsync(db, scope.UserId, ct);
        }

        var observedIds = snapshot.Observed.EligibleIds.ToHashSet();
        library = library.Where(r => observedIds.Contains(r.MangaBakaId)).ToList();
        var wanted = view == TasteView.Read ? library.Where(r => readIds.Contains(r.MangaBakaId)).ToList() : library;
        var points = new List<Point>(wanted.Count);
        HashSet<long> seen = [];
        foreach (var row in wanted.OrderByDescending(r => seeded.Weights.GetValueOrDefault(r.MangaBakaId, 1.0)).ThenBy(r => r.SeriesId)) {
            if (points.Count >= MaxPoints || !seen.Add(row.MangaBakaId)) continue;
            if (!index.TryGetRow(row.MangaBakaId, out var indexRow)) continue;
            points.Add(
        new Point(
                row.SeriesId, row.Title, SeriesDto.CoverUrlFor(row.SeriesId, row.CoverPath, row.LastMetadataRefresh),
                row.MangaBakaId, indexRow, index.VectorAt(indexRow),
                firstReadAt.TryGetValue(row.SeriesId, out var at) ? at : null, row.Genres));
        }
        var total = wanted.Count;
        var vocab = embeddings.GetVocab();

        var effectiveIds = seeded.EligibleIds.ToHashSet();
        var shelfPicks = ShelfPicks(index, vocab, library, readIds, effectiveReadIds, effectiveIds, shelfState);
        var sideLanes = SideLanes(library, effectiveReadIds, effectiveIds, seeded.Weights);
        if (points.Count < TasteGroupMining.MinPoints)
            return Nothing(
                "discover.tasteInsights.notEnoughSeries", new { min = TasteGroupMining.MinPoints, count = points.Count },
                points.Count, total) with { ShelfPicks = shelfPicks, SideLanes = sideLanes };
        var started = UtcNow;

        var tagsById = points.ToDictionary(p => p.MangaBakaId, p => LabelTagsOf(index, vocab, p.Row));

        var (drift, driftUnavailable) = Drift(points, tagsById);
        var facets = FacetsOf(index, vocab, points);
        var mined = TasteGroupMining.Mine(
            [.. points.Select((_, i) => (IReadOnlyList<TasteGroupMining.Facet>) [.. facets.PerPoint[i].Select(f => new TasteGroupMining.Facet(facets.KeyIds[f.Key], f.Specificity))])]);
        if (mined.Count == 0)
            return new TasteInsights(
                [], "discover.tasteInsights.noRecurringGroups", null, null, drift, driftUnavailable, points.Count, total, null,
                UtcNow, ShelfPicks: shelfPicks, SideLanes: sideLanes);
        var groupEffectiveIds = view == TasteView.Read ? effectiveIds.Where(effectiveReadIds.Contains).ToHashSet() : effectiveIds;
        var groups = await GroupsAsync(index, points, facets, mined, scope.MaxContentRating, seeded.LibraryIds, groupEffectiveIds, suppressed, hidden, ct);
        var (oddOneOut, oddSimilarity) = OddOneOut(points, mined, groups.Centroids);
        logger.LogInformation(
            "Built taste insights over {Points} series into {Groups} group(s) in {Elapsed:F1}s",
            points.Count, groups.Groups.Count, (UtcNow - started).TotalSeconds);
        return new TasteInsights(
            groups.Groups, null, oddOneOut, oddSimilarity, drift, driftUnavailable, points.Count, total, null, UtcNow,
            ShelfPicks: shelfPicks, SideLanes: sideLanes);
    }

    static IReadOnlyList<TasteShelfPick> ShelfPicks(
        VectorIndex index, IReadOnlyDictionary<int, TagInfo> vocab, List<LibraryRow> library,
        HashSet<long> readIds, HashSet<long> effectiveReadIds, HashSet<long> effectiveIds, ShelfState state) {
        List<Point> read = [];
        var candidates = new List<(Point Point, bool OnHold)>();
        HashSet<long> seen = [];
        foreach (var row in library.OrderBy(r => r.SeriesId)) {
            if (!seen.Add(row.MangaBakaId) || !index.TryGetRow(row.MangaBakaId, out var indexRow)) continue;
            var point = new Point(
                row.SeriesId, row.Title, SeriesDto.CoverUrlFor(row.SeriesId, row.CoverPath, row.LastMetadataRefresh),
                row.MangaBakaId, indexRow, index.VectorAt(indexRow), null, row.Genres);
            var status = state.Status.GetValueOrDefault(row.SeriesId);

            var wasRead = readIds.Contains(row.MangaBakaId);
            if (effectiveReadIds.Contains(row.MangaBakaId) && effectiveIds.Contains(row.MangaBakaId)) read.Add(point);
            if (status == ReadingStatus.OnHold) candidates.Add((point, true));
            else if (!wasRead && status is ReadingStatus.PlanToRead or ReadingStatus.Reading) candidates.Add((point, false));
        }
        if (read.Count < MinShelfSide || candidates.Count < MinShelfSide) return [];
        var centre = TasteClustering.Centroid([.. read.Select(p => p.Vector)]);
        if (centre is null) return [];
        var all = read.Concat(candidates.Select(c => c.Point)).ToList();
        var facets = FacetsOf(index, vocab, all);
        var readCounts = new Dictionary<string, int>(Ord);
        for (var i = 0; i < read.Count; i++)
            foreach (var facet in facets.PerPoint[i]) readCounts[facet.Key] = readCounts.GetValueOrDefault(facet.Key) + 1;
        var scored = candidates
            .Select((c, i) => (c.Point, c.OnHold, Cosine: TasteClustering.Dot(c.Point.Vector, centre),
                Facets: facets.PerPoint[read.Count + i]))
            .ToList();
        var top = scored.Max(x => x.Cosine);
        var bottom = scored.Min(x => x.Cosine);
        var span = top - bottom;
        return scored.OrderByDescending(x => x.Cosine).ThenBy(x => x.Point.SeriesId).Take(ShelfPicksRanked)
            .Select(x => {

                var reason = x.Facets.Select(f => (Facet: f, Count: readCounts.GetValueOrDefault(f.Key)))
                    .Where(f => f.Count >= MinReasonCount)
                    .OrderByDescending(f => f.Facet.IsTag)
                    .ThenByDescending(f => f.Count * f.Facet.Specificity)
                    .ThenBy(f => f.Facet.Key, Ord)
                    .FirstOrDefault();
                return new TasteShelfPick(
                    x.Point.SeriesId, x.Point.Title, x.Point.CoverUrl, x.Point.MangaBakaId,
                    span > 0 ? (x.Cosine - bottom) / span : 1, reason.Facet?.Name, reason.Count,
                    state.FromRecommendation.Contains(x.Point.SeriesId), x.OnHold, ResumeAt: null, Ready: false);
            })
            .ToList();
    }

    async Task<TasteInsights> WithShelfStateAsync(ICurrentUser scope, TasteInsights insights, CancellationToken ct) {
        if (insights.ShelfPicks is not { Count: > 0 } picks) return insights;
        var ids = picks.Select(p => p.SeriesId).ToList();
        using var dbScope = scopeFactory.CreateScope();
        var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(scope.UserId, scope.AllRootFolders);
        var status = (await db.UserSeriesStates.IgnoreQueryFilters().Where(s => s.UserId == scope.UserId && ids.Contains(s.SeriesId))
                .Select(s => new { s.SeriesId, s.Status })
                .ToListAsync(ct))
            .GroupBy(s => s.SeriesId)
            .ToDictionary(g => g.Key, g => g.First().Status);
        var withFiles = (await db.Chapters.Where(c => ids.Contains(c.SeriesId) && c.ChapterFileId != null).Select(c => c.SeriesId).Distinct()
                .ToListAsync(ct))
            .ToHashSet();
        var readTo = await db.ChapterProgress.IgnoreQueryFilters()
            .Where(p => p.UserId == scope.UserId && p.Completed && ids.Contains(p.SeriesId))
            .Join(db.Chapters.IgnoreQueryFilters().Where(c => c.Number != null),
                p => p.ChapterId, c => c.Id, (p, c) => new { c.SeriesId, c.Number })
            .GroupBy(x => x.SeriesId)
            .Select(g => new { SeriesId = g.Key, Max = g.Max(x => x.Number) })
            .ToDictionaryAsync(x => x.SeriesId, x => x.Max, ct);
        var next = await new ContinueReadingService(db).NextForAsync(ids, ct);
        var fresh = new List<TasteShelfPick>(ShelfPicksShown);
        foreach (var pick in picks) {

            var now = status.GetValueOrDefault(pick.SeriesId);
            if (now is not (ReadingStatus.OnHold or ReadingStatus.PlanToRead or ReadingStatus.Reading) ||
                (pick.OnHold && now != ReadingStatus.OnHold))
                continue;
            var onHold = now == ReadingStatus.OnHold;
            fresh.Add(
        pick with {
                OnHold = onHold, ResumeAt = onHold && readTo.GetValueOrDefault(pick.SeriesId) is { } to ? (double)to : null,
                Ready = withFiles.Contains(pick.SeriesId),
                NextChapterId = next.TryGetValue(pick.SeriesId, out var n) ? n.ChapterId : null});
            if (fresh.Count == ShelfPicksShown) break;
        }
        return insights with { ShelfPicks = fresh };
    }

    static IReadOnlyList<TasteSideLane> SideLanes(List<LibraryRow> library, HashSet<long> readIds, HashSet<long> effectiveIds, IReadOnlyDictionary<long, double> weights) {
        var types = new Dictionary<string, int>(OrdIgnoreCase);
        Dictionary<long, ShelfLanes.Key> keyOf = [];
        foreach (var row in library) {
            var type = (row.Type ?? "").Trim();
            if (!types.TryGetValue(type, out var typeId)) typeId = types[type] = types.Count;
            keyOf.TryAdd(row.MangaBakaId, new ShelfLanes.Key(typeId, BucketOf(row.Genres)));
        }
        var tuning = RecommenderTuning.Default;
        var sides = ShelfLanes.Sides(
        readIds.Where(id => effectiveIds.Contains(id) && keyOf.ContainsKey(id)).Order().Select(id => (id, (ShelfLanes.Key?)keyOf[id], weights.GetValueOrDefault(id, 1.0))),
        tuning.LanesMinShare, tuning.LanesMaxSides);
        var typeNames = types.ToDictionary(kv => kv.Value, kv => kv.Key);
        var byId = library.GroupBy(r => r.MangaBakaId).ToDictionary(g => g.Key, g => g.First());
        return sides
            .Select(side => {
                var owned = keyOf.Count(kv => kv.Value == side.Key);
                var examples = side.Ids.OrderByDescending(id => weights.GetValueOrDefault(id, 1.0)).ThenBy(id => id).Take(LaneExamples)
                    .Select(id => byId[id])
                    .Select(r => new TasteMember(r.SeriesId, r.Title, SeriesDto.CoverUrlFor(r.SeriesId, r.CoverPath, r.LastMetadataRefresh), r.MangaBakaId))
                    .ToList();
                var type = typeNames[side.Key.Type];
                return new TasteSideLane(
                    type.Length == 0 ? null : type.ToLowerInvariant(),
                    side.Key.Bucket switch { 1 => "action", 2 => "romance", _ => "other" },
                    side.Ids.Count,
                    owned,
                    examples,
                    side.Ids);
            })
            .ToList();
        static int BucketOf(List<string> genres) =>
            genres.Contains("Action", OrdIgnoreCase) ? 1
            : genres.Contains("Romance", OrdIgnoreCase) ? 2 : 0;
    }

    record FacetSet(
        IReadOnlyList<IReadOnlyList<Facet>> PerPoint, IReadOnlyDictionary<int, Facet> ById,
        IReadOnlyDictionary<string, int> KeyIds);
    static FacetSet FacetsOf(VectorIndex index, IReadOnlyDictionary<int, TagInfo> vocab, List<Point> points) {
        var names = new Dictionary<string, (string Name, bool IsTag, long Df)>(Ord);
        var perPointNames = new List<List<string>>(points.Count);
        var genreIds = GenreIdsOf(index, points.SelectMany(p => p.Genres));
        var genreDf = GenreDocumentFrequencies(index, genreIds);
        foreach (var point in points) {
            List<string> keys = [];
            foreach (var (id, cls) in TagMath.Unpack(index.TagsAt(point.Row))) {
                if (cls < MinTagClass || !vocab.TryGetValue(id, out var info) || info.IsSpoiler ||
                    !GroupCategories.Contains(info.Category) ||
                    Blank(info.Name))
                    continue;
                var key = "#" + info.Name.ToLowerInvariant();

                names[key] = names.TryGetValue(key, out var seenTag)
                    ? seenTag with { Df = Max(seenTag.Df, info.SeriesCount) }
                    : (info.Name, true, info.SeriesCount);
                keys.Add(key);
            }
            perPointNames.Add(keys);
        }

        var tagNames = names.Values.Where(v => v.IsTag).Select(v => v.Name).ToHashSet(OrdIgnoreCase);
        for (var i = 0; i < points.Count; i++)
            foreach (var genre in points[i].Genres) {
                var trimmed = genre.Trim();
                if (trimmed.Length == 0 || tagNames.Contains(trimmed) || DemographicGenres.Contains(trimmed) ||
                    !genreIds.TryGetValue(trimmed, out var genreId) ||
                    !genreDf.TryGetValue(genreId, out var df))
                    continue;
                var key = "@" + trimmed.ToLowerInvariant();
                names.TryAdd(key, (trimmed, false, df));
                perPointNames[i].Add(key);
            }

        var corpus = Max(index.Count, names.Values.Select(v => v.Df).DefaultIfEmpty(0).Max() + 1);

        var keyIds = names.Keys.Order(Ord).Select((key, i) => (key, i)).ToDictionary(x => x.key, x => x.i);
        var facets = names.ToDictionary(
            kv => kv.Key,
            kv => new Facet(kv.Key, kv.Value.Name, kv.Value.IsTag, Log((double)corpus / Clamp(kv.Value.Df, 1, corpus - 1))));
        return new FacetSet(
            [.. perPointNames.Select(keys => (IReadOnlyList<Facet>)[.. keys.Distinct(Ord).Select(k => facets[k])])],
            facets.Values.ToDictionary(f => keyIds[f.Key]), keyIds);
    }

    internal static Dictionary<string, int> GenreIdsOf(VectorIndex index, IEnumerable<string> genres) {
        var ids = new Dictionary<string, int>(OrdIgnoreCase);
        foreach (var name in genres.Select(g => g.Trim()).Distinct(OrdIgnoreCase))
            if (name.Length > 0 && index.TryGetGenreId(name, out var id)) ids[name] = id;
        return ids;
    }

    internal static Dictionary<int, long> GenreDocumentFrequencies(VectorIndex index, Dictionary<string, int> genreIds) {
        var counts = genreIds.Values.Distinct().ToDictionary(id => id, _ => 0L);
        if (counts.Count == 0) return counts;
        for (var row = 0; row < index.Count; row++)
            foreach (var id in index.GenresAt(row))
                if (counts.ContainsKey(id)) counts[id]++;
        return counts;
    }

    record BuiltGroups(IReadOnlyList<TasteGroup> Groups, IReadOnlyList<float[]> Centroids);
    async Task<BuiltGroups> GroupsAsync(
        VectorIndex index, List<Point> points, FacetSet facets, IReadOnlyList<TasteGroupMining.Group> mined,
        string? maxContentRating, IReadOnlyList<long> libraryIds, IReadOnlySet<long> effectiveIds, HashSet<long> suppressed,
        IReadOnlyList<CatalogueTerm>? hidden, CancellationToken ct) {
        var owned = points.Select(p => p.Row).ToHashSet();
        foreach (var id in libraryIds)
            if (index.TryGetRow(id, out var row)) owned.Add(row);
        var allowed = ContentRating.Allowed(maxContentRating);
        var scans = new List<(TasteGroupMining.Group Mined, float[] Centroid, List<int> Picks)>();
        foreach (var group in mined) {
            var members = group.Members.Select(i => points[i]).ToList();
            var observedCentroid = TasteClustering.Centroid([.. members.Select(m => m.Vector)]);
            if (observedCentroid is null) continue;
            var effectiveCentroid = TasteClustering.Centroid([.. members.Where(m => effectiveIds.Contains(m.MangaBakaId)).Select(m => m.Vector)]);
            var names = group.Keys.Select(k => facets.ById[k]).ToList();
            var plan = index.Plan(
        new RecommendationFilters(
                Genres: names.Where(f => !f.IsTag).Select(f => f.Name).ToList() is { Count: > 0 } genres ? genres : null,
                Tags: names.Where(f => f.IsTag).Select(f => f.Name).ToList() is { Count: > 0 } tags ? tags : null,
                ContentRatings: allowed, MinChapters: 5, Hidden: hidden));
            scans.Add((group, observedCentroid, plan.Impossible || effectiveCentroid is null
                ? [] : Scan(index, effectiveCentroid, plan, owned, suppressed, ct)));
        }

        var hydrated = (await store.GetByIdsAsync([.. scans.SelectMany(s => s.Picks).Select(index.IdAt).Distinct()], allowed, ct))
            .Where(item => long.TryParse(item.ProviderId, out _) && !Blank(item.Title))
            .ToDictionary(item => long.Parse(item.ProviderId, Inv));

        HashSet<long> claimed = [];
        var groups = new List<TasteGroup>(scans.Count);
        var centroids = new List<float[]>(scans.Count);
        foreach (var (group, centroid, picks) in scans) {
            var members = group.Members.Select(i => points[i]).ToList();
            var ranked = members.Select(m => (Member: m, Similarity: TasteClustering.Dot(m.Vector, centroid)))
                .OrderByDescending(x => x.Similarity)
                .ThenBy(x => x.Member.SeriesId)
                .ToList();
            var names = group.Keys.Select(k => facets.ById[k].Name).ToList();
            groups.Add(
        new TasteGroup(
                Label: string.Join(" + ", names), Tags: names, Size: members.Count, Share: (double)members.Count / points.Count,
                Coherence: ranked.Average(x => x.Similarity),
                Examples: [.. ranked.Take(ExamplesPerGroup).Select(x => new TasteMember(x.Member.SeriesId, x.Member.Title, x.Member.CoverUrl, x.Member.MangaBakaId))],
                SeedIds: [.. members.Where(m => effectiveIds.Contains(m.MangaBakaId)).Select(m => m.MangaBakaId)],
                Picks: Claim(picks, index, hydrated, claimed)));
            centroids.Add(centroid);
        }
        return new BuiltGroups(groups, centroids);
    }

    static List<MangaBakaRecommendation> Claim(List<int> picks, VectorIndex index, IReadOnlyDictionary<long, MangaBakaRecommendation> hydrated, HashSet<long> claimed) {
        var rail = new List<MangaBakaRecommendation>(PicksPerGroup);
        foreach (var row in picks) {
            var id = index.IdAt(row);
            if (claimed.Contains(id) || !hydrated.TryGetValue(id, out var item)) continue;
            claimed.Add(id);
            rail.Add(item);
            if (rail.Count == PicksPerGroup) break;
        }
        return rail;
    }

    static List<int> Scan(VectorIndex index, float[] centroid, FilterPlan plan, HashSet<int> owned, HashSet<long> suppressed, CancellationToken ct) {
        List<int> picks = [];
        foreach (var (row, _) in index.Search(centroid, plan, GroupScan, ct))
            if (!owned.Contains(row) && !suppressed.Contains(index.IdAt(row))) {
                picks.Add(row);
                if (picks.Count == PickPool) break;
            }
        return picks;
    }

    static (TasteMember?, double?) OddOneOut(List<Point> points, IReadOnlyList<TasteGroupMining.Group> mined, IReadOnlyList<float[]> centroids) {
        if (centroids.Count == 0) return (null, null);
        var claimed = mined.SelectMany(g => g.Members).ToHashSet();
        var pool = Enumerable.Range(0, points.Count).Where(i => !claimed.Contains(i)).ToList();
        if (pool.Count == 0) pool = [.. Enumerable.Range(0, points.Count)];
        var worst = pool.Select(i => (Index: i, Similarity: centroids.Max(c => TasteClustering.Dot(points[i].Vector, c))))
            .OrderBy(x => x.Similarity)
            .ThenBy(x => points[x.Index].SeriesId)
            .First();
        var point = points[worst.Index];
        return (new TasteMember(point.SeriesId, point.Title, point.CoverUrl, point.MangaBakaId), worst.Similarity);
    }

    static string[] LabelTagsOf(VectorIndex index, IReadOnlyDictionary<int, TagInfo> vocab, int row) =>
        [.. TagMath.Unpack(index.TagsAt(row)).Select(t => vocab.TryGetValue(t.Id, out var info) ? info : null)
            .Where(info => info is { IsSpoiler: false, Name.Length: > 0 })
            .Select(info => info!.Name)
            .Distinct(OrdIgnoreCase)];
    static (IReadOnlyList<TasteDriftPoint>, string?) Drift(List<Point> points, Dictionary<long, string[]> tagsById) {
        var dated = points.Where(p => p.FirstReadAt is not null).ToList();
        if (dated.Count < MinBucketSeries * 2) return ([], "discover.tasteInsights.driftNeedsHistory");
        var buckets = dated.GroupBy(p => Quarter(p.FirstReadAt!.Value)).Where(g => g.Count() >= MinBucketSeries).OrderBy(g => g.Key)
            .ToList();
        if (buckets.Count < 2) return ([], "discover.tasteInsights.driftNeedsSpread");
        var centres = buckets
            .Select(b => (Bucket: b.Key, Members: b.ToList(), Centre: TasteClustering.Centroid([.. b.Select(p => p.Vector)])))
            .Where(x => x.Centre is not null)
            .ToList();
        if (centres.Count < 2) return ([], "discover.tasteInsights.driftNeedsSpread");
        var drift = new List<TasteDriftPoint>(centres.Count);
        for (var i = 0; i < centres.Count; i++) {
            var (bucket, members, centre) = centres[i];
            var nearest = members.OrderByDescending(m => TasteClustering.Dot(m.Vector, centre!)).ThenBy(m => m.SeriesId)
                .Take(ExamplesPerQuarter)
                .Select(m => new TasteMember(m.SeriesId, m.Title, m.CoverUrl, m.MangaBakaId))
                .ToList();
            drift.Add(new TasteDriftPoint(
                Bucket: bucket,
                SeriesCount: members.Count,
                SimilarityToStart: TasteClustering.Dot(centre!, centres[0].Centre!),
                SimilarityToPrevious: i == 0 ? 1 : TasteClustering.Dot(centre!, centres[i - 1].Centre!),

                DistinctiveTags: Distinctive(
                    TagShares([.. members.Select(m => tagsById[m.MangaBakaId])]),
                    TagShares([.. centres.Where((_, other) => other != i).SelectMany(x => x.Members).Select(p => tagsById[p.MangaBakaId])])),
                Example: nearest[0],
                Examples: nearest));
        }
        return (drift, null);
    }

    static string Quarter(DateTime at) => $"{at.Year} Q{(at.Month - 1) / 3 + 1}";
    static Dictionary<string, double> TagShares(IReadOnlyList<string[]> perSeries) {
        var counts = new Dictionary<string, double>(OrdIgnoreCase);
        if (perSeries.Count == 0) return counts;
        foreach (var tags in perSeries)
            foreach (var tag in tags.Distinct(OrdIgnoreCase))
                counts[tag] = counts.GetValueOrDefault(tag) + 1;
        foreach (var tag in counts.Keys.ToList()) counts[tag] /= perSeries.Count;
        return counts;
    }

    static IReadOnlyList<string> Distinctive(Dictionary<string, double> subset, Dictionary<string, double> rest) {
        return [.. subset.Where(kv => kv.Value >= 0.34)
            .Select(kv => (kv.Key, Lift: kv.Value / Max(rest.GetValueOrDefault(kv.Key), 0.02)))
            .Where(x => x.Lift > 1.15)
            .OrderByDescending(x => x.Lift)
            .ThenBy(x => x.Key, OrdIgnoreCase)
            .Take(LabelTags)
            .Select(x => x.Key)];
    }

    record LibraryRow(
        int SeriesId, string Title, long MangaBakaId, string? CoverPath, DateTime? LastMetadataRefresh, List<string> Genres,
        string? Type);
    static async Task<List<LibraryRow>> LibraryRowsAsync(MakiDbContext db, CancellationToken ct) =>
        await db.Series.Where(s => s.MangaBakaId != null && s.Incognito != IncognitoMode.Full)
            .Select(s => new LibraryRow(s.Id, s.Title, (long)s.MangaBakaId!.Value, s.CoverPath, s.LastMetadataRefresh, s.Genres, s.Type))
            .ToListAsync(ct);
    record ShelfState(Dictionary<int, ReadingStatus> Status, HashSet<int> FromRecommendation);
    static async Task<ShelfState> ShelfStateAsync(MakiDbContext db, int userId, CancellationToken ct) {
        var states = await db.UserSeriesStates.IgnoreQueryFilters().Where(s => s.UserId == userId)
            .Select(s => new { s.SeriesId, s.Status, s.AddedFrom })
            .ToListAsync(ct);
        return new ShelfState(
            states.GroupBy(s => s.SeriesId).ToDictionary(g => g.Key, g => g.First().Status),
            [.. states.Where(s => s.AddedFrom == "recommendation").Select(s => s.SeriesId)]);
    }

    static async Task<Dictionary<int, DateTime>> FirstReadAtAsync(MakiDbContext db, int userId, CancellationToken ct) =>
        await db.ChapterProgress.IgnoreQueryFilters()
            .Where(p => p.UserId == userId && p.Completed && !p.Watched && p.PageCount > 0)
            .GroupBy(p => p.SeriesId)
            .Select(g => new { SeriesId = g.Key, At = g.Min(p => p.UpdatedAt) })
            .ToDictionaryAsync(x => x.SeriesId, x => x.At, ct);
}
