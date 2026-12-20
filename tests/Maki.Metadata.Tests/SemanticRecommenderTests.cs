namespace Maki.Metadata.Tests;
public abstract class SemanticRecommenderTestBase : IDisposable {
    protected const int Dim = 16;
    protected readonly string _dir;
    protected readonly string _dumpPath;
    protected readonly string _vectorPath;
    protected readonly List<string> _rows = [];
    protected SemanticRecommenderTestBase() { _dir = Path.Combine(Path.GetTempPath(), "maki-semreco-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_dir); _dumpPath = Path.Combine(_dir, "mangabaka.db"); _vectorPath = Path.Combine(_dir, "embeddings.db"); }
    protected void Add(long id, string title, string type = "manga", string genres = """["Action"]""", string authors = """["Author"]""") => _rows.Add($"({id}, 'active', 80, 'safe', '{type}', 'completed', 2000, '{title}', " + $"'http://c/{id}.jpg', 'desc', '12', '{genres}', '{authors}', {id})");
    protected void WriteDump() {
        using var conn = new SqliteConnection($"Data Source={_dumpPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA synchronous = OFF;
            PRAGMA journal_mode = MEMORY;
            CREATE TABLE series (
                id INTEGER PRIMARY KEY, state TEXT, rating REAL, content_rating TEXT, type TEXT,
                status TEXT, year INTEGER, title TEXT, titles TEXT, cover_raw_url TEXT, description TEXT,
                total_chapters TEXT, genres TEXT, authors TEXT, artists TEXT, popularity_global_current INTEGER,
                cover_x250_x1 TEXT, cover_x250_x2 TEXT, tags_v2 TEXT, cover_raw_thumbhash TEXT);
            """ + $"""
            INSERT INTO series (
                id, state, rating, content_rating, type, status, year, title, cover_raw_url,
                description, total_chapters, genres, authors, popularity_global_current)
            VALUES {string.Join(",", _rows)};
            """;
        cmd.ExecuteNonQuery();
    }
    protected EmbeddingOptions Options() => new(_dir, _vectorPath, _dir, EmbeddingModelProfile.Base with { Dimensions = Dim }) { Enabled = true };
    protected EmbeddingStore Store() { var store = new EmbeddingStore(Options()); store.EnsureSchema(); return store; }
    protected SemanticRecommender Recommender(string? graphPath = null, RecoGraphTuning? graphTuning = null, string? coReadPath = null, CoReadTuning? coReadTuning = null, RecommenderTuning? tuning = null, string? easePath = null, EaseTuning? easeTuning = null, PageFrequency? pageFrequency = null, PageShare.PageShareCache? pageShareCache = null) {
        var dump = new MangaBakaDumpOptions(_dumpPath, _dir); var graph = new RecoGraphOptions(graphPath ?? Path.Combine(_dir, "absent-reco-edges.db"), _dir);
        var coRead = new CoReadOptions(coReadPath ?? Path.Combine(_dir, "absent-coread-edges.db"), _dir);
        return new SemanticRecommender(Options(), dump, new EmbeddingStore(Options()), new VectorIndexCache(Options(), dump, NullLogger<VectorIndexCache>.Instance), new RecoGraphCache(graph, NullLogger<RecoGraphCache>.Instance), graphTuning ?? RecoGraphTuning.Default, new CoReadCache(coRead, NullLogger<CoReadCache>.Instance), coReadTuning ?? CoReadTuning.Default,
            NullLogger<SemanticRecommender>.Instance,
            tuning,
            easeCache: easePath is null ? null : new EaseCache(new EaseOptions(easePath), NullLogger<EaseCache>.Instance),
            easeTuning: easeTuning,
            pageFrequency: pageFrequency,
            pageShareCache: pageShareCache);
    }
    protected string WriteEase(params (long Seed, long Item, float Weight)[] rows) {
        var path = Path.Combine(_dir, "ease-weights.db");
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA synchronous = OFF;
            PRAGMA journal_mode = MEMORY;
            CREATE TABLE weight (
                seed_id INTEGER NOT NULL, item_id INTEGER NOT NULL, weight REAL NOT NULL,
                PRIMARY KEY (seed_id, item_id)) WITHOUT ROWID;
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            """ + $"""
            INSERT INTO weight VALUES
            {string.Join(",", rows.Select(r => FormattableString.Invariant($"({r.Seed}, {r.Item}, {r.Weight})")))};
            """;
        cmd.ExecuteNonQuery(); return path;
    }
    protected string WriteGraph(params (long A, long B, int Votes)[] pairs) {
        var path = Path.Combine(_dir, "reco-edges.db");
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA synchronous = OFF;
            PRAGMA journal_mode = MEMORY;
            CREATE TABLE pair (
                a_id INTEGER NOT NULL, b_id INTEGER NOT NULL,
                anilist_votes INTEGER NOT NULL DEFAULT 0, mal_votes INTEGER NOT NULL DEFAULT 0,
                directions INTEGER NOT NULL DEFAULT 1, PRIMARY KEY (a_id, b_id)) WITHOUT ROWID;
            """ + $"""
            INSERT INTO pair (a_id, b_id, anilist_votes) VALUES
            {string.Join(",", pairs.Select(p => $"({p.A}, {p.B}, {p.Votes})"))};
            """;
        cmd.ExecuteNonQuery(); return path;
    }
    protected static float[] Axis(int i) { var v = new float[Dim]; v[i] = 1f; return v; }
    protected static float[] Spread(params int[] axes) {
        var v = new float[Dim];
        foreach (var a in axes) { v[a] = 1f; }
        EmbeddingMath.NormalizeInPlace(v); return v;
    }
    protected static float[] Blend(float[] a, float[] b) => EmbeddingMath.Mean([a, b])!;
    protected static float[] Scaled(float[] v, float by) => v.Select(x => x * by).ToArray();
    protected static float[] Nudge(float[] v, int axis, float amount) { var copy = (float[])v.Clone(); copy[axis] += amount; EmbeddingMath.NormalizeInPlace(copy); return copy; }
    public void Dispose() {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) {
        }
    }
}
public class SemanticRecommenderTests : SemanticRecommenderTestBase {
    [Fact] public async Task FranchiseSuppression_RemainsOptionalWithDeferredGraphLoading() {
        Add(1, "Seed"); Add(10, "Sequel"); Add(11, "Another volume"); Add(12, "Unrelated match"); WriteDump();
        Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Nudge(Axis(0), 2, 0.1f)), (11L, "h", Nudge(Axis(0), 3, 0.1f)), (12L, "h", Nudge(Axis(0), 4, 0.1f)),]);
        using (var conn = new SqliteConnection($"Data Source={_dumpPath};Pooling=False")) {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                ALTER TABLE series ADD COLUMN relationships_v2 TEXT;
                ALTER TABLE series ADD COLUMN relationships_sequel TEXT;
                ALTER TABLE series ADD COLUMN relationships_prequel TEXT;
                ALTER TABLE series ADD COLUMN relationships_spin_off TEXT;
                ALTER TABLE series ADD COLUMN relationships_side_story TEXT;
                ALTER TABLE series ADD COLUMN relationships_main_story TEXT;
                UPDATE series SET relationships_sequel = '[10,11]' WHERE id = 1;
                """;
            cmd.ExecuteNonQuery();
        }
        var defaults = await Recommender().GetSimilarAsync([1], [], limit: 10); Assert.Equal(["10", "11", "12"], defaults.Select(p => p.ProviderId).Order());
        var exclude = await Recommender(tuning: RecommenderTuning.Default with { ExcludeSeedFranchise = true }).GetSimilarAsync([1], [], limit: 10);
        Assert.Equal("12", Assert.Single(exclude).ProviderId);
        var capped = await Recommender(tuning: RecommenderTuning.Default with { MaxPerFranchise = 1 }).GetSimilarAsync([1], [], limit: 10);
        Assert.Equal(2, capped.Count); Assert.Contains(capped, p => p.ProviderId == "12"); Assert.Single(capped, p => p.ProviderId is "10" or "11");
    }
    [Fact] public async Task ASeedWhoseTasteIsTwoThings_StillSurfacesAMatchForEitherHalf() {
        var alpha = Axis(0); var beta = Axis(1); var centroid = Blend(alpha, beta);
        var vectors = new List<(long Id, string Hash, float[] Vector)> { (1, "h", alpha), (2, "h", beta), (10, "h", Nudge(alpha, 2, 0.08f)), };
        Add(1, "Alpha"); Add(2, "Beta"); Add(10, "Twin of Alpha");
        for (var i = 0; i < 8; i++) {
            Add(100 + i, $"Middling {i}");
            vectors.Add((100 + i, "h", Nudge(centroid, 3 + i, 0.48f)));
        }
        WriteDump(); Store().UpsertBatch(vectors); var picks = await Recommender().GetSimilarAsync([1, 2], [], limit: 3); Assert.Equal("10", picks[0].ProviderId); Assert.Equal("Alpha", picks[0].BecauseOfTitle); Assert.Equal(3, picks.Count);
        Assert.All(picks.Skip(1), p => Assert.StartsWith("Middling", p.Title));
    }
    [Fact] public async Task Seeds_AndExplicitExclusions_AreNeverRecommendedBack() {
        Add(1, "Alpha"); Add(10, "Excluded"); Add(11, "Wanted"); WriteDump(); Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Nudge(Axis(0), 2, 0.1f)), (11L, "h", Nudge(Axis(0), 3, 0.1f)),]);
        var picks = await Recommender().GetSimilarAsync([1], [10], limit: 10); Assert.Equal(["11"], picks.Select(p => p.ProviderId));
    }
    [Fact] public async Task Diversity_SwapsANearDuplicateForSomethingElseThatMatches() {
        var seed = Spread(0, 1, 2, 3); Add(1, "Seed"); Add(10, "Pair"); Add(11, "Pair Twin"); Add(12, "Other"); WriteDump();
        Store().UpsertBatch([(1L, "h", seed), (10L, "h", Spread(0, 1, 2)), (11L, "h", Nudge(Spread(0, 1, 2), 8, 0.02f)), (12L, "h", Blend(Axis(3), Scaled(Axis(0), 0.3f))),]);
        var packed = await Recommender().GetSimilarAsync([1], [], limit: 2); var spread = await Recommender().GetSimilarAsync([1], [], limit: 2, diversity: 0.6); Assert.Equal(["10", "11"], packed.Select(p => p.ProviderId));
        Assert.Equal(["10", "12"], spread.Select(p => p.ProviderId));
    }
    [Fact] public async Task FiltersAreAppliedBeforeTheTopK_SoAFilteredQueryIsNotTruncatedToNothing() {
        Add(1, "Seed");
        for (var i = 0; i < 6; i++) {
            Add(10 + i, $"Near {i}", type: "manhwa");
        }
        Add(50, "Distant Manga"); WriteDump();
        var vectors = new List<(long, string, float[])> { (1L, "h", Axis(0)), (50L, "h", Spread(0, 1, 2)) };
        for (var i = 0; i < 6; i++) { vectors.Add((10 + i, "h", Nudge(Axis(0), 4 + i, 0.05f))); }
        Store().UpsertBatch(vectors); var picks = await Recommender().GetSimilarAsync([1], [], limit: 3, new RecommendationFilters(Types: ["manga"])); Assert.Equal(["50"], picks.Select(p => p.ProviderId));
    }
    [Fact] public async Task TheGenreChannelDoesNotGetLouderAsTheSeedSetNarrows() {
        Add(1, "Seed", genres: """["Action","Drama","Fantasy"]"""); Add(2, "Second Seed", genres: """["Action","Drama","Fantasy"]"""); Add(3, "Third Seed", genres: """["Action","Drama","Fantasy"]""");
        Add(10, "Genre Twin", genres: """["Action","Drama","Fantasy"]"""); Add(11, "Feel Match", genres: """["Sports"]""", authors: """["Someone Else"]"""); WriteDump();
        Store().UpsertBatch([(1L, "h", Axis(0)), (2L, "h", Nudge(Axis(0), 6, 0.05f)), (3L, "h", Nudge(Axis(0), 7, 0.05f)), (10L, "h", Spread(0, 1, 2, 3, 4)), (11L, "h", Nudge(Axis(0), 5, 0.33f)),]);
        var one = await Recommender().GetSimilarAsync([1], [2, 3], limit: 2); var three = await Recommender().GetSimilarAsync([1, 2, 3], [], limit: 2); Assert.Equal(one.Select(p => p.ProviderId), three.Select(p => p.ProviderId));
    }
    [Fact] public async Task APerfectGenreMatchCannotOutpayAPerfectFeelMatch() {
        Add(1, "Seed", genres: """["Action","Drama","Fantasy"]"""); Add(10, "Genre Twin", genres: """["Action","Drama","Fantasy"]"""); Add(11, "Feel Match", genres: """["Sports"]"""); WriteDump();
        Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Spread(0, 1, 2, 3, 4, 5, 6, 7)), (11L, "h", Nudge(Axis(0), 5, 0.10f)),]); var picks = await Recommender().GetSimilarAsync([1], [], limit: 2);
        Assert.Equal(["11", "10"], picks.Select(p => p.ProviderId));
    }
    [Fact] public async Task SeedWeightsReachTheGenreProfile_NotJustTheCentroid() {
        Add(1, "Sports Seed", genres: """["Sports"]""", authors: """["A"]"""); Add(2, "Horror Seed", genres: """["Horror"]""", authors: """["B"]"""); Add(10, "Sports Candidate", genres: """["Sports"]""", authors: """["C"]""");
        Add(11, "Horror Candidate", genres: """["Horror"]""", authors: """["D"]"""); WriteDump(); Store().UpsertBatch([(1L, "h", Axis(0)), (2L, "h", Axis(0)), (10L, "h", Nudge(Axis(0), 3, 0.20f)), (11L, "h", Nudge(Axis(0), 4, 0.20f)),]);
        var favouringSports = await Recommender().GetSimilarAsync([1, 2], [], limit: 2, seedWeights: new Dictionary<long, double> { [1] = 1.8, [2] = 0.4 });
        var favouringHorror = await Recommender().GetSimilarAsync([1, 2], [], limit: 2, seedWeights: new Dictionary<long, double> { [1] = 0.4, [2] = 1.8 });
        Assert.Equal("10", favouringSports[0].ProviderId); Assert.Equal("11", favouringHorror[0].ProviderId);
    }
    [Fact] public async Task NoIndexYet_ReturnsNothingSoTheCallerCanFallBack() { Add(1, "Seed"); WriteDump(); Store(); Assert.Empty(await Recommender().GetSimilarAsync([1], [], limit: 5)); }
    [Fact] public async Task ACoRecommendedCandidate_OutranksACloserFeelMatch() {
        Add(1, "Seed"); Add(10, "Closer by feel"); Add(11, "Co-read"); WriteDump(); Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Nudge(Axis(0), 2, 0.6f)), (11L, "h", Nudge(Axis(0), 3, 0.9f)),]);
        var withoutGraph = await Recommender().GetSimilarAsync([1], [], limit: 5); var withGraph = await Recommender(WriteGraph((1, 11, 500))).GetSimilarAsync([1], [], limit: 5);
        Assert.Equal(["10", "11"], withoutGraph.Select(p => p.ProviderId)); Assert.Equal(["11", "10"], withGraph.Select(p => p.ProviderId)); Assert.True(withGraph[0].CoRecommended); Assert.False(withGraph[1].CoRecommended);
    }
    [Fact] public async Task ACallCanSetTheVoteWeight_AndZeroIsTheChannelOff() {
        Add(1, "Seed"); Add(10, "Closer by feel"); Add(11, "Co-read"); WriteDump(); Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Nudge(Axis(0), 2, 0.6f)), (11L, "h", Nudge(Axis(0), 3, 1.5f)),]); var graph = WriteGraph((1, 11, 500));
        var off = await Recommender(graph).GetSimilarAsync([1], [], limit: 5, graphWeight: 0); var standard = await Recommender(graph).GetSimilarAsync([1], [], limit: 5);
        var heavier = await Recommender(graph).GetSimilarAsync([1], [], limit: 5, graphWeight: RecoGraphTuning.SingleSeedWeight); Assert.Equal(["10", "11"], off.Select(p => p.ProviderId));
        Assert.All(off, p => Assert.False(p.CoRecommended)); Assert.Equal(["10", "11"], standard.Select(p => p.ProviderId)); Assert.True(standard[1].CoRecommended); Assert.Equal(["11", "10"], heavier.Select(p => p.ProviderId));
        Assert.True(heavier[0].CoRecommended);
    }
    [Fact] public async Task TheSameCandidate_IsStillDroppedByAFilter_BecauseInjectionRespectsThePlan() {
        Add(1, "Seed"); Add(10, "Co-read", type: "manhwa"); WriteDump(); Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Nudge(Axis(0), 3, 0.9f))]); var graph = WriteGraph((1, 10, 500));
        Assert.Empty(await Recommender(graph).GetSimilarAsync([1], [], limit: 5, new RecommendationFilters(Types: ["manga"]))); Assert.Equal(["10"], (await Recommender(graph).GetSimilarAsync([1], [], limit: 5)).Select(p => p.ProviderId));
    }
    [Fact] public async Task ASeedIsNeverRecommendedBack_EvenWhenTheGraphPairsItWithAnotherSeed() {
        Add(1, "Alpha"); Add(2, "Beta"); Add(10, "Candidate"); WriteDump(); Store().UpsertBatch([(1L, "h", Axis(0)), (2L, "h", Axis(1)), (10L, "h", Nudge(Axis(0), 2, 0.1f)),]);
        var picks = await Recommender(WriteGraph((1, 2, 900), (1, 10, 40))).GetSimilarAsync([1, 2], [], limit: 5); Assert.Equal(["10"], picks.Select(p => p.ProviderId));
    }
    [Fact] public async Task AnEdgeUnderTheVoteFloor_IsNotEvidence() {
        Add(1, "Seed"); Add(10, "Closer by feel"); Add(11, "Barely paired"); WriteDump(); Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Nudge(Axis(0), 2, 0.6f)), (11L, "h", Nudge(Axis(0), 3, 0.9f)),]);
        var graph = WriteGraph((1, 11, 1)); var ignored = await Recommender(graph).GetSimilarAsync([1], [], limit: 5);
        var counted = await Recommender(graph, RecoGraphTuning.Default with { MinVotes = 1 }).GetSimilarAsync([1], [], limit: 5);
        Assert.Equal(["10", "11"], ignored.Select(p => p.ProviderId)); Assert.All(ignored, p => Assert.False(p.CoRecommended)); Assert.Equal(["11", "10"], counted.Select(p => p.ProviderId));
    }
    [Fact] public void Injection_CapsItself_AndTakesTheBestVouchedRowsFirst() {
        var cosines = new[] { new[] { 0.9f, 0.2f, 0.2f, float.NegativeInfinity, 0.2f, 0.2f } };
        var graph = new Dictionary<int, double> { [1] = 0.65, [2] = 0.90, [3] = 1.00, [4] = 0.10, [5] = 0.70, };
        var open = RecoGraphTuning.Default with { MaxInjected = 10, MinInjectedScore = 0 };
        var capped = SemanticRecommender.InjectGraphCandidates(cosines, [0], graph, open with { MaxInjected = 2 });
        var uncapped = SemanticRecommender.InjectGraphCandidates(cosines, [0], graph, open);
        var corroborated = SemanticRecommender.InjectGraphCandidates(cosines, [0], graph, open with { MinInjectedScore = 0.60 });
        Assert.Equal([2, 5], capped); Assert.Equal([1, 2, 4, 5], uncapped.Order()); Assert.Equal([1, 2, 5], corroborated.Order());
    }
    [Fact] public async Task ASecondDumpEntryForASeed_IsNotRecommendedBackAsItsOwnLookalike() {
        Add(1, "A Couple of Cuckoos"); Add(2, "A Couple of Cuckoos"); Add(10, "Something Else"); WriteDump(); Store().UpsertBatch([(1L, "h", Axis(0)), (2L, "h", Nudge(Axis(0), 1, 0.02f)), (10L, "h", Nudge(Axis(0), 2, 0.30f)),]);
        var picks = await Recommender().GetSimilarAsync([1], [], limit: 5); Assert.DoesNotContain("2", picks.Select(p => p.ProviderId)); Assert.Contains("10", picks.Select(p => p.ProviderId));
    }
    [Fact] public async Task DuplicateExclusion_MatchesOnNormalizedTitle_NotOnTheRawString() {
        Add(1, "Blue Box"); Add(2, "BLUE BOX"); Add(10, "Blue Period"); WriteDump(); Store().UpsertBatch([(1L, "h", Axis(0)), (2L, "h", Nudge(Axis(0), 1, 0.02f)), (10L, "h", Nudge(Axis(0), 2, 0.30f)),]);
        var picks = await Recommender().GetSimilarAsync([1], [], limit: 5); Assert.Equal(["10"], picks.Select(p => p.ProviderId));
    }
    [Fact] public async Task StandardizedLabelOnly_RenamesThePicksWithoutReorderingThem() {
        SpreadFixture();
        var open = RecommenderTuning.Default with { AttributionMargin = 0, AttributionScale = AttributionScale.Absolute, };
        var baseline = await Recommender(tuning: open with { QueryAttribution = QueryAttribution.RawCosine, }).GetSimilarAsync([1, 2], [], limit: 12);
        var labelled = await Recommender(tuning: open with { QueryAttribution = QueryAttribution.StandardizedLabelOnly, }).GetSimilarAsync([1, 2], [], limit: 12);
        Assert.Equal(baseline.Select(p => p.ProviderId), labelled.Select(p => p.ProviderId)); Assert.NotEqual(baseline.Select(p => p.BecauseOfTitle), labelled.Select(p => p.BecauseOfTitle));
    }
    [Fact] public async Task AttributionMargin_TurnsNamingDown_WithoutTouchingTheRanking() {
        SpreadFixture(); var picks = new List<IReadOnlyList<MangaBakaRecommendation>>();
        foreach (var margin in new[] { 0.0, 0.25, 0.75, 50.0 }) {
            picks.Add(await Recommender(tuning: RecommenderTuning.Default with { QueryAttribution = QueryAttribution.Standardized, AttributionMargin = margin, }).GetSimilarAsync([1, 2], [], limit: 12));
        }
        Assert.All(picks, p => Assert.Equal(picks[0].Select(x => x.ProviderId), p.Select(x => x.ProviderId))); var named = picks.Select(p => p.Count(x => x.BecauseOfTitle is not null)).ToList();
        Assert.Equal(named.OrderByDescending(n => n), named);
        Assert.True(named[0] > named[^1], $"margin did not reduce naming: [{string.Join(", ", named)}]");
        Assert.Equal(0, named[^1]);
    }
    [Fact] public async Task TheDistinctWeight_PutsMoreNameableRowsOnThePage() {
        CrowdedFixture();
        var tuning = RecommenderTuning.Default with { AttributionMargin = 0, AttributionScale = AttributionScale.Absolute, };
        async Task<int> NamedInTopTen(double distinct) => (await Recommender(tuning: tuning).GetSimilarAsync([1, 2], [], limit: 10, weights: new EmbeddingMath.Weights(Distinct: distinct))).Count(p => p.BecauseOfTitle is not null);
        var flat = await NamedInTopTen(0); var boosted = await NamedInTopTen(3.0);
        Assert.True(boosted > flat, $"paying for distinctiveness should surface more single-seed rows: {flat} -> {boosted}");
    }
    [Fact] public async Task ASingleSeed_NamesNothing_HoweverLowTheMarginGoes() {
        SpreadFixture();
        var picks = await Recommender(tuning: RecommenderTuning.Default with { QueryAttribution = QueryAttribution.Standardized, AttributionMargin = -100, }).GetSimilarAsync([1], [], limit: 8);
        Assert.NotEmpty(picks); Assert.All(picks, p => Assert.Null(p.BecauseOfTitle));
    }
    [Fact] public async Task TheMarginGatesRawCosineToo_InItsOwnUnits() {
        SpreadFixture();
        async Task<int> Named(double margin) => (await Recommender(tuning: RecommenderTuning.Default with { QueryAttribution = QueryAttribution.RawCosine, AttributionMargin = margin, AttributionScale = AttributionScale.Absolute, }).GetSimilarAsync([1, 2], [], limit: 14)).Count(p => p.BecauseOfTitle is not null);
        var open = await Named(0); var gated = await Named(0.08); var shut = await Named(1); Assert.True(open > 0, "RawCosine at margin 0 should still name whatever beat the centroid");
        Assert.True(gated < open, $"a 0.08 cosine margin should gate something: {gated} vs {open}");
        Assert.True(gated > 0, "and should not gate everything - that is what margin 1 is for"); Assert.Equal(0, shut);
    }
    [Fact] public async Task TheDistinctWeight_NeverPenalisesARowNoSeedStandsBehind() {
        SpreadFixture();
        var tuning = RecommenderTuning.Default with { QueryAttribution = QueryAttribution.RawCosine, AttributionMargin = 0, AttributionScale = AttributionScale.Absolute, };
        var flat = await Recommender(tuning: tuning).GetSimilarAsync([1, 2], [], limit: 14, weights: new EmbeddingMath.Weights());
        var boosted = await Recommender(tuning: tuning).GetSimilarAsync([1, 2], [], limit: 14, weights: new EmbeddingMath.Weights(Distinct: 3.0));
        Assert.Equal(flat.Select(p => p.ProviderId).Order(), boosted.Select(p => p.ProviderId).Order());
        var clamped = (IReadOnlyList<MangaBakaRecommendation> picks) => picks.Where(p => p.BecauseOfTitle is null).Select(p => p.ProviderId).ToList(); Assert.NotEmpty(clamped(flat)); Assert.Equal(clamped(flat), clamped(boosted));
    }
    [Fact] public async Task TheDistinctWeight_DoesNotChangeWhoMayBeNamed() {
        SpreadFixture();
        var tuning = RecommenderTuning.Default with { QueryAttribution = QueryAttribution.Standardized, AttributionMargin = 0.75, };
        var flat = await Recommender(tuning: tuning).GetSimilarAsync([1, 2], [], limit: 14, weights: new EmbeddingMath.Weights());
        var boosted = await Recommender(tuning: tuning).GetSimilarAsync([1, 2], [], limit: 14, weights: new EmbeddingMath.Weights(Distinct: 3.0));
        Dictionary<string, string?> Naming(IReadOnlyList<MangaBakaRecommendation> picks) => picks.ToDictionary(p => p.ProviderId, p => p.BecauseOfTitle); Assert.Equal(Naming(flat), Naming(boosted));
    }
    private void CrowdedFixture() {
        Add(1, "Seed A"); Add(2, "Seed B");
        var vectors = new List<(long, string, float[])> { (1L, "h", Spread(0, 1, 2)), (2L, "h", Spread(0, 1, 3)), };
        for (var i = 0; i < 30; i++) {
            Add(100 + i, $"Generic {i}");
            vectors.Add((100L + i, "h", Nudge(Spread(0, 1, 2, 3), 4 + (i % 8), 0.02f + (i * 0.002f))));
        }
        for (var i = 0; i < 10; i++) {
            Add(200 + i, $"Distinctive {i}");
            vectors.Add((200L + i, "h", Nudge(Spread(0, 1, 2), 10 + (i % 6), 0.50f + (i * 0.02f))));
        }
        WriteDump(); Store().UpsertBatch(vectors);
    }
    private void SpreadFixture() {
        Add(1, "Seed A"); Add(2, "Seed B");
        var vectors = new List<(long, string, float[])> { (1L, "h", Spread(0, 1, 2)), (2L, "h", Spread(0, 1, 3)), };
        for (var i = 0; i < 8; i++) {
            Add(10 + i, $"Generic {i}");
            vectors.Add((10L + i, "h", Nudge(Spread(0, 1, 2, 3), 4 + i, 0.05f + (i * 0.01f))));
        }
        for (var i = 0; i < 6; i++) {
            Add(20 + i, $"Distinctive {i}");
            vectors.Add((20L + i, "h", Nudge(Spread(0, 1, 2), 10 + i, 0.15f + (i * 0.18f))));
        }
        WriteDump(); Store().UpsertBatch(vectors);
    }
}
public class SemanticRecommenderChannelTests : SemanticRecommenderTestBase {
    [Fact] public async Task ACandidateWithNoEdges_ScoresIdenticallyWhetherOrNotAGraphIsInstalled() {
        Add(1, "Seed"); Add(10, "Unpaired A"); Add(11, "Unpaired B"); Add(12, "Paired elsewhere"); WriteDump();
        Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Nudge(Axis(0), 2, 0.10f)), (11L, "h", Nudge(Axis(0), 3, 0.12f)), (12L, "h", Nudge(Axis(0), 4, 0.14f)),]); var without = await Recommender().GetSimilarAsync([1], [], limit: 5);
        var with = await Recommender(WriteGraph((11, 12, 800))).GetSimilarAsync([1], [], limit: 5); Assert.Equal(without.Select(p => p.ProviderId), with.Select(p => p.ProviderId)); Assert.All(with, p => Assert.False(p.CoRecommended));
    }
    [Fact] public async Task TheEaseChannel_ChangesNothing_WithoutATable_AtWeightZero_OrSwitchedOffPerCall() {
        Add(1, "Seed"); Add(2, "Second seed"); Add(10, "Closer by feel"); Add(11, "Weighted by EASE"); Add(12, "Weighted down by EASE"); WriteDump();
        Store().UpsertBatch([(1L, "h", Axis(0)), (2L, "h", Nudge(Axis(0), 1, 0.2f)), (10L, "h", Nudge(Axis(0), 2, 0.5f)), (11L, "h", Nudge(Axis(0), 3, 0.7f)), (12L, "h", Nudge(Axis(0), 4, 0.6f)),]);
        var table = WriteEase((1, 11, 0.08f), (2, 11, 0.02f), (1, 12, -0.05f));
        static string Json(IReadOnlyList<MangaBakaRecommendation> picks) => System.Text.Json.JsonSerializer.Serialize(picks);
        var baseline = Json(await Recommender().GetSimilarAsync([1, 2], [], limit: 5));
        var absent = Json(await Recommender(easePath: Path.Combine(_dir, "absent-ease.db"), easeTuning: EaseTuning.Default with { Weight = 2 }).GetSimilarAsync([1, 2], [], limit: 5));
        var zeroWeight = Json(await Recommender(easePath: table, easeTuning: EaseTuning.Default with { Weight = 0 }).GetSimilarAsync([1, 2], [], limit: 5));
        var switchedOff = Json(await Recommender(easePath: table).GetSimilarAsync([1, 2], [], limit: 5, ease: false)); Assert.Equal(baseline, absent); Assert.Equal(baseline, zeroWeight); Assert.Equal(baseline, switchedOff);
    }
    [Fact] public async Task TheEaseChannel_RunsAtTheShippedWeight_AndExplainsItsPickWithTheSeedThatPushedIt() {
        Add(1, "Seed"); Add(2, "Other seed"); Add(10, "Closer by feel"); Add(11, "Weighted by EASE"); Add(12, "Weighted down by EASE"); WriteDump();
        Store().UpsertBatch([(1L, "h", Axis(0)), (2L, "h", Nudge(Axis(0), 1, 0.2f)), (10L, "h", Nudge(Axis(0), 2, 0.5f)), (11L, "h", Nudge(Axis(0), 3, 0.7f)), (12L, "h", Nudge(Axis(0), 4, 0.3f)),]);
        var table = WriteEase((1, 11, 0.02f), (2, 11, 0.08f), (1, 12, -0.08f)); var off = await Recommender().GetSimilarAsync([1, 2], [], limit: 5); var on = await Recommender(easePath: table).GetSimilarAsync([1, 2], [], limit: 5);
        Assert.NotEqual(off.Select(p => p.ProviderId), on.Select(p => p.ProviderId)); Assert.Equal("11", on[0].ProviderId); var pick = on[0]; Assert.True(pick.CoRead); Assert.Equal("Other seed", pick.CoReadWithTitle);
        Assert.Equal("2", pick.CoReadWithId); Assert.Equal(["2"], pick.CoReadSeeds!.Select(s => s.Id)); Assert.False(on.Single(p => p.ProviderId == "12").CoRead);
    }
    [Fact] public async Task TheEaseChannel_NamesNoSeed_WhenNoSeedCarriesEnoughOfThePick() {
        Add(1, "Seed"); Add(2, "Other seed"); Add(11, "Weighted by EASE"); WriteDump(); Store().UpsertBatch([(1L, "h", Axis(0)), (2L, "h", Nudge(Axis(0), 1, 0.2f)), (11L, "h", Nudge(Axis(0), 3, 0.7f)),]);
        var table = WriteEase((1, 11, 0.05f), (2, 11, 0.05f));
        var picks = await Recommender(easePath: table, tuning: RecommenderTuning.Default with { MinReasonShare = 0.6 }).GetSimilarAsync([1, 2], [], limit: 5);
        var pick = picks.Single(p => p.ProviderId == "11"); Assert.True(pick.CoRead); Assert.Null(pick.CoReadWithTitle); Assert.Null(pick.CoReadWithId);
    }
    [Fact] public async Task TheEaseChannel_ReordersByTheTablesSignedWeights_WhenSwitchedOn() {
        Add(1, "Seed"); Add(10, "Closer by feel"); Add(11, "Weighted by EASE"); Add(12, "Weighted down by EASE"); WriteDump();
        Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Nudge(Axis(0), 2, 0.5f)), (11L, "h", Nudge(Axis(0), 3, 0.7f)), (12L, "h", Nudge(Axis(0), 4, 0.3f)),]); var table = WriteEase((1, 11, 0.08f), (1, 12, -0.08f));
        var off = await Recommender().GetSimilarAsync([1], [], limit: 5);
        var on = await Recommender(easePath: table, easeTuning: EaseTuning.Default with { Weight = 2, MinSeeds = 1 }).GetSimilarAsync([1], [], limit: 5);
        var shipped = await Recommender(easePath: table).GetSimilarAsync([1], [], limit: 5); Assert.Equal(["12", "10", "11"], off.Select(p => p.ProviderId)); Assert.Equal(["11", "10", "12"], on.Select(p => p.ProviderId));
        Assert.Equal(off.Select(p => p.ProviderId), shipped.Select(p => p.ProviderId)); Assert.DoesNotContain(shipped, p => p.CoRead);
    }
    [Fact] public async Task MatchedTags_hide_per_series_spoilers_even_when_vocabulary_marks_them_safe() {
        Add(1, "Seed"); Add(2, "Spoiler here"); Add(3, "Safe here"); WriteDump(); var store = Store(); store.UpsertBatch([(1L, "h", Axis(0)), (2L, "h", Axis(0)), (3L, "h", Axis(0))]);
        store.UpsertVocab(new Dictionary<int, TagInfo> { [1] = new("Amnesia", 1, false), [2] = new("Pirates", 1, false), });
        var tags = TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]); store.UpsertTagsBatch([(1L, tags), (2L, tags), (3L, tags)]);
        using (var conn = new SqliteConnection($"Data Source={_dumpPath};Pooling=False")) {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE series SET tags_v2 = '[{"name":"amnesia","is_spoiler":true}]' WHERE id = 2;
                """;
            cmd.ExecuteNonQuery();
        }
        var picks = await Recommender().GetSimilarAsync([1], [], 5); Assert.Equal(["Pirates"], picks.Single(p => p.ProviderId == "2").MatchedTags); Assert.Contains("Amnesia", picks.Single(p => p.ProviderId == "3").MatchedTags);
    }
}
public class SemanticRecommenderAvoidTests : SemanticRecommenderTestBase {
    [Fact] public async Task ACandidateThatLooksLikeAnAvoidedTitle_RanksBelowOneThatDoesNot() {
        Add(1, "Seed"); Add(10, "Close to the seed and to the dislike"); Add(11, "Close to the seed only"); WriteDump(); var resented = Nudge(Axis(0), 2, 0.30f);
        Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", resented), (11L, "h", Nudge(Axis(0), 3, 0.34f)), (900L, "h", resented),]); var penalizing = new EmbeddingMath.Weights(Avoid: 6.0);
        var semantic = RecommenderTuning.Default with { AvoidBlend = AvoidBlend.Semantic, AvoidNeutralize = AvoidNeutralize.None, };
        var baseline = await Recommender(tuning: semantic).GetSimilarAsync([1], [], limit: 10, weights: penalizing);
        var avoided = await Recommender(tuning: semantic).GetSimilarAsync([1], [], limit: 10, avoidWeights: new Dictionary<long, double> { [900] = 1.0 }, weights: penalizing);
        Assert.Equal(["10", "11"], baseline.Select(p => p.ProviderId)); Assert.Equal(["11", "10"], avoided.Select(p => p.ProviderId));
        var product = await Recommender().GetSimilarAsync([1], [], limit: 10, avoidWeights: new Dictionary<long, double> { [900] = 1.0 }, weights: penalizing);
        Assert.Equal(["10", "11"], product.Select(p => p.ProviderId));
    }
    [Fact] public async Task ProductBlend_DoesNotPenalizeACloneThatSharesNoContrastiveTag() {
        Add(1, "Seed"); Add(10, "Close to the seed and to the dislikes"); Add(11, "Close to the seed only"); WriteDump(); var resented = Nudge(Axis(0), 2, 0.30f); var store = Store();
        store.UpsertBatch([(1L, "h", Axis(0)), (10L, "h", resented), (11L, "h", Nudge(Axis(0), 3, 0.34f)), (900L, "h", resented), (901L, "h", resented),]);
        store.UpsertVocab(new Dictionary<int, TagInfo> { [1] = new("Harem", 1, false, "Themes"), });
        var harem = TagMath.Pack([(1, TagMath.Core)]); store.UpsertTagsBatch([(1L, harem), (10L, harem), (11L, harem), (900L, harem), (901L, harem)]); var penalizing = new EmbeddingMath.Weights(Avoid: 6.0);
        var avoidWeights = new Dictionary<long, double> { [900] = 1.0, [901] = 1.0 };
        var baseline = await Recommender().GetSimilarAsync([1], [], limit: 10, weights: penalizing); var avoided = await Recommender().GetSimilarAsync([1], [], limit: 10, avoidWeights: avoidWeights, weights: penalizing);
        Assert.Equal(baseline.Select(p => p.ProviderId), avoided.Select(p => p.ProviderId));
        var v1 = await Recommender(tuning: RecommenderTuning.Default with { AvoidBlend = AvoidBlend.Semantic, AvoidNeutralize = AvoidNeutralize.None, }).GetSimilarAsync([1], [], limit: 10, avoidWeights: avoidWeights, weights: penalizing);
        Assert.Equal(["11", "10"], v1.Select(p => p.ProviderId));
    }
    [Fact] public async Task ProductBlend_PenalizesACloneThatDoesCarryAContrastiveTag() {
        Add(1, "Seed"); Add(10, "Close to the seed and to the dislikes"); Add(11, "Close to the seed only"); WriteDump(); var resented = Nudge(Axis(0), 2, 0.30f); var store = Store();
        store.UpsertBatch([(1L, "h", Axis(0)), (10L, "h", resented), (11L, "h", Nudge(Axis(0), 3, 0.34f)), (900L, "h", resented), (901L, "h", resented),]);
        store.UpsertVocab(new Dictionary<int, TagInfo> { [1] = new("Harem", 1, false, "Themes"), [2] = new("Tournament", 1, false, "Themes"), [3] = new("Drama", 1, false, "Themes"), });
        store.UpsertTagsBatch([(1L, TagMath.Pack([(1, TagMath.Core)])), (10L, TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])), (11L, TagMath.Pack([(1, TagMath.Core), (3, TagMath.Core)])), (900L, TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])), (901L, TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])),]);
        var penalizing = new EmbeddingMath.Weights(Avoid: 6.0);
        var avoidWeights = new Dictionary<long, double> { [900] = 1.0, [901] = 1.0 };
        var v2 = RecommenderTuning.Default with { AvoidNeutralize = AvoidNeutralize.None };
        var baseline = await Recommender(tuning: v2).GetSimilarAsync([1], [], limit: 10, weights: penalizing); var avoided = await Recommender(tuning: v2).GetSimilarAsync([1], [], limit: 10, avoidWeights: avoidWeights, weights: penalizing);
        Assert.Equal(["10", "11"], baseline.Select(p => p.ProviderId)); Assert.Equal(["11", "10"], avoided.Select(p => p.ProviderId));
    }
    [Fact] public async Task PoolMembershipIsIdenticalAcrossEveryBlendAndNeutralization() {
        Add(1, "Seed"); Add(10, "Close to the seed and to the dislikes"); Add(11, "Close to the seed only"); WriteDump(); var resented = Nudge(Axis(0), 2, 0.30f); var store = Store();
        store.UpsertBatch([(1L, "h", Axis(0)), (10L, "h", resented), (11L, "h", Nudge(Axis(0), 3, 0.34f)), (900L, "h", resented), (901L, "h", resented),]);
        store.UpsertVocab(new Dictionary<int, TagInfo> { [1] = new("Harem", 1, false, "Themes"), [2] = new("Tournament", 1, false, "Themes"), });
        store.UpsertTagsBatch([(1L, TagMath.Pack([(1, TagMath.Core)])), (10L, TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])), (11L, TagMath.Pack([(1, TagMath.Core)])), (900L, TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])), (901L, TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])),]);
        var avoidWeights = new Dictionary<long, double> { [900] = 1.0, [901] = 1.0 };
        var expected = (await Recommender().GetSimilarAsync([1], [], limit: 10)).Select(p => p.ProviderId).OrderBy(x => x).ToList();
        foreach (var blend in Enum.GetValues<AvoidBlend>()) {
            foreach (var neutralize in Enum.GetValues<AvoidNeutralize>()) {
                var picks = await Recommender(tuning: RecommenderTuning.Default with { AvoidBlend = blend, AvoidNeutralize = neutralize, }).GetSimilarAsync([1], [], limit: 10, avoidWeights: avoidWeights);
                Assert.Equal(expected, picks.Select(p => p.ProviderId).OrderBy(x => x));
            }
        }
    }
    [Fact] public void BlendAvoid_CombinesTheTwoHalvesAndClampsTheTagSide() {
        var product = RecommenderTuning.Default with { AvoidBlend = AvoidBlend.Product };
        var gate = RecommenderTuning.Default with { AvoidBlend = AvoidBlend.Gate, AvoidTagFloor = 0.25 };
        var semantic = RecommenderTuning.Default with { AvoidBlend = AvoidBlend.Semantic };
        var tag = RecommenderTuning.Default with { AvoidBlend = AvoidBlend.Tag };
        Assert.Equal(0.4, SemanticRecommender.BlendAvoid(0.8, 0.5, product), 6); Assert.Equal(0, SemanticRecommender.BlendAvoid(0.9, 0.0, product)); Assert.Equal(0, SemanticRecommender.BlendAvoid(0.0, 0.9, product));
        Assert.Equal(0.8, SemanticRecommender.BlendAvoid(0.8, 0.3, gate), 6); Assert.Equal(0, SemanticRecommender.BlendAvoid(0.8, 0.2, gate)); Assert.Equal(0.8, SemanticRecommender.BlendAvoid(0.8, 0.0, semantic), 6);
        Assert.Equal(0.5, SemanticRecommender.BlendAvoid(0.0, 0.5, tag), 6); Assert.Equal(0.8, SemanticRecommender.BlendAvoid(0.8, 1.9, product), 6); Assert.Equal(1.0, SemanticRecommender.BlendAvoid(0.0, 1.9, tag), 6);
    }
    [Fact] public async Task TheShippedConfiguration_PushesDownWhatIsCloserToADislikeThanToASeed() {
        Add(1, "Seed"); Add(10, "Closer to the dislikes than to the seed"); Add(11, "Closest to the seed"); Add(12, "Same tags as the dislikes, nowhere near them"); WriteDump(); var resented = Axis(5); var store = Store();
        store.UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Nudge(resented, 0, 0.5f)), (11L, "h", Nudge(Axis(0), 3, 0.34f)), (12L, "h", Nudge(Axis(6), 0, 0.45f)), (900L, "h", resented), (901L, "h", resented),]);
        store.UpsertVocab(new Dictionary<int, TagInfo> { [1] = new("Harem", 1, false, "Themes"), [2] = new("Tournament", 1, false, "Themes"), });
        var haremOnly = TagMath.Pack([(1, TagMath.Core)]); var both = TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]); store.UpsertTagsBatch([(1L, haremOnly), (10L, both), (11L, haremOnly), (12L, both), (900L, both), (901L, both),]);
        var avoidWeights = new Dictionary<long, double> { [900] = 1.0, [901] = 1.0 };
        var without = await Recommender().GetSimilarAsync([1], [], limit: 10); var with = await Recommender().GetSimilarAsync([1], [], limit: 10, avoidWeights: avoidWeights);
        Assert.Equal(["11", "10", "12"], without.Select(p => p.ProviderId)); Assert.Equal(["11", "12", "10"], with.Select(p => p.ProviderId));
    }
    [Fact] public async Task AnAvoidedIdWithNoVector_IsANoOp() {
        Add(1, "Seed"); Add(10, "Candidate"); WriteDump(); Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Nudge(Axis(0), 2, 0.30f))]); var penalizing = new EmbeddingMath.Weights(Avoid: 6.0);
        var without = await Recommender().GetSimilarAsync([1], [], limit: 10, weights: penalizing);
        var with = await Recommender().GetSimilarAsync([1], [], limit: 10, avoidWeights: new Dictionary<long, double> { [424242] = 1.0 }, weights: penalizing);
        Assert.Equal(without.Select(p => p.ProviderId), with.Select(p => p.ProviderId));
    }
    [Fact] public void AnAvoidedSetPastTheCap_IsRepresentedByASpreadRatherThanByTheStrongestFew() {
        var store = Store(); var vectors = new List<(long, string, float[])>(); var weights = new Dictionary<long, double>();
        for (var i = 0; i < 32; i++) { vectors.Add((100 + i, "h", Nudge(Axis(0), 1, 0.001f * (i + 1)))); weights[100 + i] = 1.0; }
        for (var i = 0; i < 8; i++) { vectors.Add((200 + i, "h", Axis(2 + i))); weights[200 + i] = 0.25; }
        store.UpsertBatch(vectors); var (queries, strengths) = SemanticRecommender.BuildAvoidQueries(store, weights, RecommenderTuning.Default); Assert.Equal(RecommenderTuning.Default.MaxAvoidQueries, queries.Count);
        Assert.Equal(queries.Count, strengths.Length); Assert.True(strengths.Count(s => s == 0.25) >= 4, "the walk should reach the outliers rather than 32 copies of one title");
    }
    [Fact] public void AvoidScore_IsZeroBelowTheFloorAndScaledAbove() {
        var avoid = new[] {
            new[] { 1.0f, 0.70f, 0.40f, float.NegativeInfinity },
            new[] { 0.50f, 0.50f, 0.50f, float.NegativeInfinity },
        };
        var strengths = new[] { 1.0, 0.5 };
        Assert.Equal(1.0, SemanticRecommender.AvoidScore(avoid, strengths, 0, 0.45), 6); Assert.Equal((0.70 - 0.45) / 0.55, SemanticRecommender.AvoidScore(avoid, strengths, 1, 0.45), 4);
        Assert.Equal(0.5 * (0.50 - 0.45) / 0.55, SemanticRecommender.AvoidScore(avoid, strengths, 2, 0.45), 4); Assert.Equal(0, SemanticRecommender.AvoidScore(avoid, strengths, 3, 0.45));
        Assert.Equal(0, SemanticRecommender.AvoidScore([], [], 0, 0.45));
    }
    [Fact] public void RelativeAvoid_CancelsWhatTheReadersOwnSeedsAlreadyExplain() {
        var tuning = RecommenderTuning.Default with { AvoidNeutralize = AvoidNeutralize.Relative, AvoidRelativeMargin = 1.0, };
        double OnTheFloorScale(double cosine) => (cosine - tuning.AvoidFloor) / (1.0 - tuning.AvoidFloor); var raw = OnTheFloorScale(0.9); Assert.Equal(0, SemanticRecommender.RelativeAvoid(raw, 0.9, tuning), 6);
        Assert.Equal(raw, SemanticRecommender.RelativeAvoid(raw, tuning.AvoidFloor - 0.1, tuning), 6); var previous = double.MaxValue;
        foreach (var seedCosine in new[] { 0.0, 0.45, 0.6, 0.75, 0.9, 1.0 }) { var penalty = SemanticRecommender.RelativeAvoid(raw, seedCosine, tuning); Assert.InRange(penalty, 0, raw); Assert.True(penalty <= previous); previous = penalty; }
        Assert.Equal(raw, SemanticRecommender.RelativeAvoid(raw, 0.9, tuning with { AvoidRelativeMargin = 0 }), 6);
    }
    [Fact] public void PopResidualAvoid_PenalizesOnlyWhatStandsOutInItsOwnFameBand() {
        var tuning = RecommenderTuning.Default with { AvoidNeutralize = AvoidNeutralize.PopResidual, AvoidPopBuckets = 10, AvoidPopMinBucket = 10, };
        var flat = Enumerable.Repeat(0.6, 12).ToList(); var famous = Enumerable.Repeat(0.05, 12).ToList(); Assert.All(SemanticRecommender.PopResidualAvoid(flat, famous, tuning), v => Assert.Equal(0, v, 6));
        var withOutlier = new List<double>(flat) { 0.9 };
        var ranks = new List<double>(famous) { 0.05 };
        var residual = SemanticRecommender.PopResidualAvoid(withOutlier, ranks, tuning); var bucketMean = withOutlier.Average(); Assert.Equal(0.9 - bucketMean, residual[^1], 6); Assert.All(residual[..12], v => Assert.Equal(0, v, 6));
        var mixed = Enumerable.Repeat(0.2, 20).Append(0.9).ToList(); var spread = Enumerable.Repeat(0.05, 20).Append(0.95).ToList(); var fallback = SemanticRecommender.PopResidualAvoid(mixed, spread, tuning);
        Assert.Equal(0.9 - mixed.Average(), fallback[^1], 6);
    }
    [Fact] public void StandardizedAvoid_PricesHowUnusualTheResemblanceIsForThatQuery() {
        var tuning = RecommenderTuning.Default with { AvoidNeutralize = AvoidNeutralize.Standardized, AvoidZFloor = 1.0, AvoidZSpan = 2.0, };
        var scales = new[] { new SemanticRecommender.QueryScale(0.20, 0.10) };
        var avoid = new[] { new[] { 0.40f, 0.20f, 0.50f, float.NegativeInfinity } };
        var strengths = new[] { 1.0 };
        Assert.Equal(0.5, SemanticRecommender.StandardizedAvoid(avoid, strengths, scales, 0, tuning), 6); Assert.Equal(0, SemanticRecommender.StandardizedAvoid(avoid, strengths, scales, 1, tuning), 6);
        Assert.Equal(1.0, SemanticRecommender.StandardizedAvoid(avoid, strengths, scales, 2, tuning), 6); Assert.Equal(0, SemanticRecommender.StandardizedAvoid(avoid, strengths, scales, 3, tuning), 6);
        Assert.Equal(0, SemanticRecommender.StandardizedAvoid(avoid, strengths, [new SemanticRecommender.QueryScale(0.20, 0)], 0, tuning), 6);
    }
    [Fact] public async Task RelativeNeutralization_LeavesAHubAloneWhereV1DemotedIt() {
        Add(1, "Seed"); Add(10, "Closest to the seed"); Add(11, "Next closest"); WriteDump(); Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Nudge(Axis(0), 2, 0.30f)), (11L, "h", Nudge(Axis(0), 3, 0.34f)), (900L, "h", Axis(0)),]);
        var penalizing = new EmbeddingMath.Weights(Avoid: 6.0);
        var avoidWeights = new Dictionary<long, double> { [900] = 1.0 };
        var relative = RecommenderTuning.Default with { AvoidBlend = AvoidBlend.Semantic, AvoidNeutralize = AvoidNeutralize.Relative, };
        var picks = await Recommender(tuning: relative).GetSimilarAsync([1], [], limit: 10, avoidWeights: avoidWeights, weights: penalizing); Assert.Equal(["10", "11"], picks.Select(p => p.ProviderId));
        var v1 = await Recommender(tuning: relative with { AvoidNeutralize = AvoidNeutralize.None }).GetSimilarAsync([1], [], limit: 10, avoidWeights: avoidWeights, weights: penalizing);
        Assert.Equal(["11", "10"], v1.Select(p => p.ProviderId));
    }
    [Fact] public async Task ADemotedTitle_RanksLowerAndStaysOnThePage() {
        Add(1, "Seed"); Add(10, "Closest to the seed"); Add(11, "Next closest"); WriteDump(); Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Nudge(Axis(0), 2, 0.30f)), (11L, "h", Nudge(Axis(0), 3, 0.34f)),]);
        var plain = await Recommender().GetSimilarAsync([1], [], limit: 10); Assert.Equal(["10", "11"], plain.Select(p => p.ProviderId));
        var demoted = await Recommender().GetSimilarAsync([1], [], limit: 10, demote: new Dictionary<long, double> { [10] = 1.0 });
        Assert.Equal(["11", "10"], demoted.Select(p => p.ProviderId));
    }
    [Fact] public async Task ThePageSharePenalty_NeedsATableAWeightAndACallerThatAsks() {
        Add(1, "Seed"); Add(10, "On every page"); Add(11, "Next closest"); WriteDump(); Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Nudge(Axis(0), 2, 0.30f)), (11L, "h", Nudge(Axis(0), 3, 0.34f)),]);
        var table = PageFrequency.From(new Dictionary<long, double> { [10] = 0.5 });
        var weighted = RecommenderTuning.Default with { CommonWeight = 2 };
        var unweighted = RecommenderTuning.Default with { CommonWeight = 0 };
        var asked = await Recommender(tuning: weighted, pageFrequency: table).GetSimilarAsync([1], [], limit: 10, common: true); Assert.Equal(["11", "10"], asked.Select(p => p.ProviderId));
        var rail = await Recommender(tuning: weighted, pageFrequency: table).GetSimilarAsync([1], [], limit: 10); var off = await Recommender(tuning: unweighted, pageFrequency: table).GetSimilarAsync([1], [], limit: 10, common: true);
        var noTable = await Recommender(tuning: weighted).GetSimilarAsync([1], [], limit: 10, common: true);
        Assert.All(new[] { rail, off, noTable }, picks => Assert.Equal(["10", "11"], picks.Select(p => p.ProviderId)));
    }
    [Fact] public async Task ThePageSharePenalty_ReadsTheInstalledTable_AtTheShippedWeight() {
        Add(1, "Seed"); Add(10, "On every page"); Add(11, "Next closest"); WriteDump(); Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Nudge(Axis(0), 2, 0.30f)), (11L, "h", Nudge(Axis(0), 3, 0.34f)),]);
        var path = Path.Combine(_dir, "page-share.db");
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False")) {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE share (series_id INTEGER PRIMARY KEY, share REAL NOT NULL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO share VALUES (10, 0.5);
                INSERT INTO meta VALUES ('trainingFold', 'all');
                """;
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools(); var installed = new PageShare.PageShareCache(new PageShare.PageShareOptions(path), NullLogger<PageShare.PageShareCache>.Instance);
        var personal = await Recommender(pageShareCache: installed).GetSimilarAsync([1], [], limit: 10, common: true); var rail = await Recommender(pageShareCache: installed).GetSimilarAsync([1], [], limit: 10);
        Assert.Equal(4.0, RecommenderTuning.Default.CommonWeight); Assert.Equal(["11", "10"], personal.Select(p => p.ProviderId)); Assert.Equal(["10", "11"], rail.Select(p => p.ProviderId));
    }
    [Fact] public async Task TheFameCap_CountsOnlyWhatTheCallerLetsThrough() {
        Add(50, "Famous seed"); Add(5000, "Niche seed"); Add(20, "Watched"); Add(30, "Famous"); Add(6001, "Niche one"); Add(6002, "Niche two"); WriteDump();
        Store().UpsertBatch([(50L, "h", Axis(0)), (5000L, "h", Nudge(Axis(0), 1, 0.05f)), (20L, "h", Nudge(Axis(0), 2, 0.10f)), (30L, "h", Nudge(Axis(0), 3, 0.15f)), (6001L, "h", Nudge(Axis(0), 4, 0.20f)), (6002L, "h", Nudge(Axis(0), 5, 0.25f)),]);
        var tuning = RecommenderTuning.Default with { FameCapRatio = 1.0, FameCapPseudoSeeds = 0, CommonWeight = 0 };
        var thenFiltered = (await Recommender(tuning: tuning).GetSimilarAsync([50, 5000], [], limit: 10)).Where(p => p.ProviderId != "20"); var excluded = await Recommender(tuning: tuning).GetSimilarAsync([50, 5000], [20], limit: 10);
        Assert.Equal(["6001", "30", "6002"], thenFiltered.Select(p => p.ProviderId)); Assert.Equal(["30", "6001", "6002"], excluded.Select(p => p.ProviderId));
    }
    private void TwoTasteFixture() {
        var vectors = new List<(long, string, float[])>();
        for (var i = 1; i <= 9; i++) {
            Add(i, $"Action seed {i}");
            vectors.Add((i, "h", Nudge(Axis(0), i, 0.1f)));
        }
        for (var i = 1; i <= 3; i++) {
            Add(100 + i, $"Romance seed {i}", type: "manhwa", genres: """["Romance"]""");
            vectors.Add((100 + i, "h", Nudge(Axis(12), 12 + i, 0.1f)));
        }
        for (var i = 1; i <= 20; i++) {
            Add(1000 + i, $"Action pick {i}");
            vectors.Add((1000 + i, "h", Nudge(Axis(0), 1 + (i % 9), 0.05f + (0.01f * i))));
        }
        for (var i = 1; i <= 6; i++) {
            Add(2000 + i, $"Romance pick {i}", type: "manhwa", genres: """["Romance"]""");
            vectors.Add((2000 + i, "h", Nudge(Axis(12), 12 + (i % 3) + 1, 0.3f + (0.05f * i))));
        }
        WriteDump(); Store().UpsertBatch(vectors);
    }
    private static readonly RecommenderTuning SmallLanes =
        RecommenderTuning.Default with { Lanes = 1.0, LanesPage = 10, LanesFrom = 2, CommonWeight = 0 };
    [Fact] public async Task TheLanes_TopUpAShortSideTaste_BelowTheTop_WithPicksNamedForItsOwnSeeds() {
        TwoTasteFixture(); long[] seeds = [1, 2, 3, 4, 5, 6, 7, 8, 9, 101, 102, 103]; var plain = await Recommender(tuning: SmallLanes).GetSimilarAsync(seeds, [], limit: 10);
        var topped = await Recommender(tuning: SmallLanes).GetSimilarAsync(seeds, [], limit: 10, lanes: true); Assert.True(plain.Count(p => p.ProviderId.StartsWith('2')) < 2); Assert.Equal(10, topped.Count);
        Assert.Equal(plain.Take(2).Select(p => p.ProviderId), topped.Take(2).Select(p => p.ProviderId)); var inserted = topped.Where(p => plain.All(q => q.ProviderId != p.ProviderId)).ToList(); Assert.NotEmpty(inserted);
        Assert.Equal(2, topped.Count(p => p.ProviderId.StartsWith('2'))); Assert.All(inserted, p => Assert.StartsWith("200", p.ProviderId));
        var named = inserted.SelectMany(p => (p.FeelSeeds ?? []).Concat(p.CoReadSeeds ?? []).Select(r => r.Id).Append(p.BecauseOfId).Append(p.CoReadWithId)).OfType<string>().ToList();
        Assert.All(named, id => Assert.Contains(id, new[] { "101", "102", "103" }));
    }
    [Fact] public async Task TheLanes_LeaveThePageAlone_ForOneSeed_ForNoQualifyingSideTaste_AndWhenOff() {
        TwoTasteFixture(); long[] twoSideSeeds = [1, 2, 3, 4, 5, 6, 7, 8, 9, 101, 102]; long[] seeds = [.. twoSideSeeds, 103];
        static List<string> Ids(IReadOnlyList<MangaBakaRecommendation> picks) => [.. picks.Select(p => p.ProviderId)];
        Assert.Equal(Ids(await Recommender(tuning: SmallLanes).GetSimilarAsync([1], [], limit: 10)), Ids(await Recommender(tuning: SmallLanes).GetSimilarAsync([1], [], limit: 10, lanes: true)));
        Assert.Equal(Ids(await Recommender(tuning: SmallLanes).GetSimilarAsync(twoSideSeeds, [], limit: 10)), Ids(await Recommender(tuning: SmallLanes).GetSimilarAsync(twoSideSeeds, [], limit: 10, lanes: true)));
        Assert.Equal(Ids(await Recommender(tuning: SmallLanes).GetSimilarAsync(seeds, [], limit: 10)), Ids(await Recommender(tuning: SmallLanes with { Lanes = 0 }).GetSimilarAsync(seeds, [], limit: 10, lanes: true)));
    }
    [Fact] public async Task GetSimilarPoolAsync_AtDeeperDepth_PreservesCalibratedFeaturesAndHead() {
        var vectors = new List<(long, string, float[])> { (501, "h", Axis(0)), (502, "h", Axis(1)), };
        Add(501, "Seed One", genres: """["Action"]"""); Add(502, "Seed Two", genres: """["Adventure"]""");
        for (var i = 1; i <= 30; i++) {
            var id = i <= 6 ? i * 10 : 2000 + i;
            Add(id, $"Pick {i}", genres: """["Action","Adventure"]""");
            vectors.Add((id, "h", Nudge(Blend(Axis(0), Axis(1)), 2 + (i % 8), 0.05f + (0.02f * i))));
        }
        WriteDump(); Store().UpsertBatch(vectors);
        var tuning = RecommenderTuning.Default with { CommonWeight = 0 };
        var shallowFeatures = new List<EmbeddingMath.CandidateFeatures>(); var deepFeatures = new List<EmbeddingMath.CandidateFeatures>(); var recommender = Recommender(tuning: tuning);
        var shallow = await recommender.GetSimilarPoolAsync([501, 502], [], limit: 6, depth: 6, diversity: 0.4, features: shallowFeatures);
        var deep = await recommender.GetSimilarPoolAsync([501, 502], [], limit: 6, depth: 20, diversity: 0.4, features: deepFeatures); Assert.Equal(shallowFeatures, deepFeatures); Assert.Equal(6, shallow.Picks.Count);
        Assert.Equal(20, deep.Picks.Count); Assert.Equal(shallow.Picks.Select(p => p.SeriesId), deep.Picks.Take(6).Select(p => p.SeriesId));
        Assert.Equal(shallow.Picks.Select(p => p.PrimaryFeelSeedId), deep.Picks.Take(6).Select(p => p.PrimaryFeelSeedId));
    }
    [Fact] public async Task HydratePicksAsync_WorksAfterVectorIndexUnload_AndStripsPerSeriesSpoilers() {
        Add(1, "Seed", genres: """["Fantasy"]"""); Add(2, "Candidate", genres: """["Fantasy","Drama"]"""); WriteDump();
        using (var conn = new SqliteConnection($"Data Source={_dumpPath};Pooling=False")) {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE series
                SET tags_v2 = '[{"name":"Time Loop","is_spoiler":false},{"name":"Secret Twist","is_spoiler":true}]'
                WHERE id = 2;
                """;
            cmd.ExecuteNonQuery();
        }
        var embeddingStore = Store(); embeddingStore.UpsertBatch([(1L, "h", Axis(0)), (2L, "h", Nudge(Axis(0), 1, 0.1f))]);
        embeddingStore.UpsertVocab(new Dictionary<int, TagInfo> { [1] = new("Time Loop", 10, false), [2] = new("Secret Twist", 5, false), });
        var tagBlob = TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]); embeddingStore.UpsertTagsBatch([(1L, tagBlob), (2L, tagBlob)]); var dump = new MangaBakaDumpOptions(_dumpPath, _dir);
        var indexCache = new VectorIndexCache(Options(), dump, NullLogger<VectorIndexCache>.Instance); var graph = new RecoGraphOptions(Path.Combine(_dir, "absent-reco-edges.db"), _dir);
        var coRead = new CoReadOptions(Path.Combine(_dir, "absent-coread-edges.db"), _dir);
        var recommender = new SemanticRecommender(Options(), dump, embeddingStore, indexCache, new RecoGraphCache(graph, NullLogger<RecoGraphCache>.Instance), RecoGraphTuning.Default, new CoReadCache(coRead, NullLogger<CoReadCache>.Instance), CoReadTuning.Default, NullLogger<SemanticRecommender>.Instance, RecommenderTuning.Default with { CommonWeight = 0 });
        var pool = await recommender.GetSimilarPoolAsync([1], [], limit: 10, depth: 10); Assert.Single(pool.Picks); indexCache.Invalidate(); Assert.Null(indexCache.TryGetLoaded());
        var localStore = new MangaBakaLocalStore(dump, NullLogger<MangaBakaLocalStore>.Instance); var hydrated = await localStore.HydratePicksAsync(pool.Picks, pool.Seeds); Assert.Null(indexCache.TryGetLoaded());
        var pick = Assert.Single(hydrated); Assert.Equal("Candidate", pick.Title); Assert.Equal(["Fantasy"], pick.MatchedGenres); Assert.Equal(["Time Loop"], pick.MatchedTags);
    }
    [Fact] public async Task GetSimilarPoolAsync_CappedHeadStaysIdenticalWhenFameCapExhaustsWindow() {
        var vectors = new List<(long, string, float[])> { (5001, "h", Axis(0)), (5002, "h", Axis(1)), };
        Add(5001, "Obscure Seed One", genres: """["Action"]"""); Add(5002, "Obscure Seed Two", genres: """["Adventure"]"""); var centroid = Blend(Axis(0), Axis(1));
        for (var i = 1; i <= 18; i++) {
            Add(i, $"Famous {i}", genres: """["Action","Adventure"]""");
            vectors.Add((i, "h", Nudge(centroid, 2 + (i % 6), 0.02f * i)));
        }
        for (var i = 1; i <= 12; i++) {
            var id = 6000 + i;
            Add(id, $"Obscure Tail {i}", genres: """["Action","Adventure"]""");
            vectors.Add((id, "h", Nudge(centroid, 8 + (i % 6), 0.70f + (0.01f * i))));
        }
        WriteDump(); Store().UpsertBatch(vectors);
        var tuning = RecommenderTuning.Default with { CommonWeight = 0, FameCapPseudoSeeds = 0.01 };
        var recommender = Recommender(tuning: tuning); var shallow = await recommender.GetSimilarPoolAsync([5001, 5002], [], limit: 6, depth: 6); var deep = await recommender.GetSimilarPoolAsync([5001, 5002], [], limit: 6, depth: 20);
        Assert.Equal(6, shallow.Picks.Count); Assert.Equal(20, deep.Picks.Count); Assert.Equal(shallow.Picks.Select(p => p.SeriesId), deep.Picks.Take(6).Select(p => p.SeriesId));
        Assert.Equal(shallow.Picks.Select(p => p.PrimaryFeelSeedId), deep.Picks.Take(6).Select(p => p.PrimaryFeelSeedId));
    }
    [Fact] public async Task GetSimilarPoolAsync_WithLanesAndDeeperDepth_MergesLaneSeedsAndExtendsTail() {
        TwoTasteFixture(); long[] seeds = [1, 2, 3, 4, 5, 6, 7, 8, 9, 101, 102, 103]; var pool = await Recommender(tuning: SmallLanes).GetSimilarPoolAsync(seeds, [], limit: 10, depth: 16, lanes: true);
        var localStore = new MangaBakaLocalStore(new MangaBakaDumpOptions(_dumpPath, _dir), NullLogger<MangaBakaLocalStore>.Instance); var hydrated = await localStore.HydratePicksAsync(pool.Picks, pool.Seeds);
        Assert.Equal(16, hydrated.Count); var inserted = hydrated.Take(10).Where(p => p.LaneFloor > 0).ToList(); Assert.NotEmpty(inserted); Assert.All(inserted, p => Assert.StartsWith("200", p.ProviderId));
        var named = inserted.SelectMany(p => (p.FeelSeeds ?? []).Select(r => r.Id).Append(p.BecauseOfId)).OfType<string>().ToList();
        Assert.All(named, id => Assert.Contains(id, new[] { "101", "102", "103" }));
    }
    [Fact] public async Task HydratePicksAsync_KeepsSafeTagPastSixteenPerSeriesSpoilers() {
        Add(1, "Seed", genres: """["Fantasy"]"""); Add(2, "Spoiler Heavy", genres: """["Fantasy"]"""); WriteDump();
        var tagsV2 = "[" + string.Join(",", Enumerable.Range(1, 17).Select(i => $$"""{"name":"Spoiler {{i}}","is_spoiler":true}""").Append("""{"name":"Safe Tag 18","is_spoiler":false}""")) + "]";
        using (var conn = new SqliteConnection($"Data Source={_dumpPath};Pooling=False")) { conn.Open(); using var cmd = conn.CreateCommand(); cmd.CommandText = "UPDATE series SET tags_v2 = $tags WHERE id = 2;"; cmd.Parameters.AddWithValue("$tags", tagsV2); cmd.ExecuteNonQuery(); }
        var embeddingStore = Store(); embeddingStore.UpsertBatch([(1L, "h", Axis(0)), (2L, "h", Nudge(Axis(0), 1, 0.1f))]);
        var vocab = Enumerable.Range(1, 17).ToDictionary(i => i, i => new TagInfo($"Spoiler {i}", 1, false));
        vocab[18] = new TagInfo("Safe Tag 18", 500, false); embeddingStore.UpsertVocab(vocab); var blob = TagMath.Pack([.. Enumerable.Range(1, 18).Select(i => (i, TagMath.Core))]); embeddingStore.UpsertTagsBatch([(1L, blob), (2L, blob)]);
        var pool = await Recommender(tuning: RecommenderTuning.Default with { CommonWeight = 0 }).GetSimilarPoolAsync([1], [], limit: 5, depth: 5);
        var localStore = new MangaBakaLocalStore(new MangaBakaDumpOptions(_dumpPath, _dir), NullLogger<MangaBakaLocalStore>.Instance); var hydrated = await localStore.HydratePicksAsync(pool.Picks, pool.Seeds);
        var pick = Assert.Single(hydrated); Assert.Equal(["Safe Tag 18"], pick.MatchedTags);
    }
    [Fact] public async Task Diversity_with_fame_cap_runs_MMR_over_full_window_so_deferred_replacements_stay_diversified() {
        var seedVec = Spread(0, 1, 2, 3); Add(10_001, "Seed A"); Add(10_002, "Seed B"); Add(10, "Famous 1"); Add(20, "Famous 2"); Add(30, "Famous 3"); Add(5020, "Niche Pair A"); Add(5021, "Niche Pair B"); Add(5022, "Niche Diverse");
        WriteDump(); var pairVec = Spread(0, 1, 2);
        Store().UpsertBatch([(10_001L, "h", seedVec), (10_002L, "h", Nudge(seedVec, 9, 0.01f)), (10L, "h", Nudge(seedVec, 4, 0.01f)), (20L, "h", Nudge(seedVec, 5, 0.02f)), (30L, "h", Nudge(seedVec, 8, 0.03f)), (5020L, "h", Nudge(pairVec, 6, 0.05f)), (5021L, "h", Nudge(pairVec, 7, 0.06f)), (5022L, "h", Blend(Axis(3), Scaled(Axis(0), 0.35f))),]);
        var tuning = RecommenderTuning.Default with { CommonWeight = 0, FameCapPseudoSeeds = 0.01 };
        var picks = await Recommender(tuning: tuning).GetSimilarAsync([10_001L, 10_002L], [], limit: 3, diversity: 0.7, coGraph: false, coRead: false, taste: false, ease: false);
        Assert.Equal(["10", "5020", "5022"], picks.Select(p => p.ProviderId));
    }
    [Fact] public async Task ReleaseIdleTagTables_respects_idle_window_and_clears_cached_tables() {
        var vec = Spread(0, 1, 2, 3); Add(1, "Seed", genres: """["Action"]"""); Add(2, "Candidate", genres: """["Action"]"""); WriteDump(); var embeddingStore = Store();
        embeddingStore.UpsertBatch([(1L, "h", vec), (2L, "h", Nudge(vec, 4, 0.01f))]);
        embeddingStore.UpsertVocab(new Dictionary<int, TagInfo> { [1] = new("Action", 10, false) });
        var blob = TagMath.Pack([(1, TagMath.Core)]); embeddingStore.UpsertTagsBatch([(1L, blob), (2L, blob)]); var recommender = Recommender();
        var picks = await recommender.GetSimilarAsync([1L], [], limit: 1, coGraph: false, coRead: false, taste: false, ease: false); Assert.Single(picks); Assert.True(recommender.HasCachedTagTables);
        Assert.False(recommender.ReleaseIdleTagTables(TimeSpan.FromMinutes(2))); Assert.True(recommender.HasCachedTagTables); Assert.True(recommender.ReleaseIdleTagTables(TimeSpan.Zero)); Assert.False(recommender.HasCachedTagTables);
        Assert.False(recommender.ReleaseIdleTagTables(TimeSpan.Zero));
    }
}
