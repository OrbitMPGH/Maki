namespace Maki.Metadata.Tests;

public abstract class SemanticRecommenderTestBase : IDisposable
{
    protected const int Dim = 16;
    protected static readonly RecommenderTuning Tune = RecommenderTuning.Default;
    protected readonly TempDir _dir = new("maki-semreco-");
    protected readonly string _dumpPath;
    protected readonly string _vectorPath;
    protected readonly List<string> _rows = [];

    protected SemanticRecommenderTestBase()
    {
        _dumpPath = _dir.File("mangabaka.db");
        _vectorPath = _dir.File("embeddings.db");
    }

    protected void Add(long id, string title, string type = "manga", string genres = """["Action"]""", string authors = """["Author"]""") =>
        _rows.Add($"({id},'active',80,'safe','{type}','completed',2000,'{title}','http://c/{id}.jpg','desc','12','{genres}','{authors}',{id})");

    protected void WriteDump() => ExecSqlite(_dumpPath, $"""
        CREATE TABLE series (id INTEGER PRIMARY KEY,state TEXT,rating REAL,content_rating TEXT,type TEXT,status TEXT,year INTEGER,title TEXT,titles TEXT,cover_raw_url TEXT,description TEXT,total_chapters TEXT,genres TEXT,authors TEXT,artists TEXT,popularity_global_current INTEGER,cover_x250_x1 TEXT,cover_x250_x2 TEXT,tags_v2 TEXT,cover_raw_thumbhash TEXT);
        INSERT INTO series (id,state,rating,content_rating,type,status,year,title,cover_raw_url,description,total_chapters,genres,authors,popularity_global_current) VALUES {string.Join(",", _rows)};
        """);

    protected EmbeddingOptions Options() => new(_dir, _vectorPath, _dir, EmbeddingModelProfile.Base with { Dimensions = Dim }) { Enabled = true };

    protected EmbeddingStore Store()
    {
        var store = new EmbeddingStore(Options());
        store.EnsureSchema();
        return store;
    }

    protected EmbeddingStore Seed(params (long Id, float[] Vec)[] vecs)
    {
        WriteDump();
        var s = Store();
        s.UpsertBatch(vecs.Select(v => (v.Id, "h", v.Vec)).ToList());
        return s;
    }

    protected SemanticRecommender Recommender(
        string? graphPath = null,
        RecoGraphTuning? graphTuning = null,
        string? coReadPath = null,
        CoReadTuning? coReadTuning = null,
        RecommenderTuning? tuning = null,
        string? easePath = null,
        EaseTuning? easeTuning = null,
        PageFrequency? pageFrequency = null,
        PageShare.PageShareCache? pageShareCache = null)
    {
        var dump = new MangaBakaDumpOptions(_dumpPath, _dir);
        return new SemanticRecommender(
            Options(), dump, new EmbeddingStore(Options()),
            new VectorIndexCache(Options(), dump, NullLogger<VectorIndexCache>.Instance),
            new RecoGraphCache(new RecoGraphOptions(graphPath ?? _dir.File("absent-reco.db"), _dir), NullLogger<RecoGraphCache>.Instance),
            graphTuning ?? RecoGraphTuning.Default,
            new CoReadCache(new CoReadOptions(coReadPath ?? _dir.File("absent-coread.db"), _dir), NullLogger<CoReadCache>.Instance),
            coReadTuning ?? CoReadTuning.Default,
            NullLogger<SemanticRecommender>.Instance,
            tuning,
            easeCache: easePath is null ? null : new EaseCache(new EaseOptions(easePath), NullLogger<EaseCache>.Instance),
            easeTuning: easeTuning,
            pageFrequency: pageFrequency,
            pageShareCache: pageShareCache);
    }

    protected string WriteEase(params (long Seed, long Item, float Weight)[] rows) => ExecSqlite(_dir.File("ease-weights.db"), $"""
        CREATE TABLE weight (seed_id INTEGER NOT NULL,item_id INTEGER NOT NULL,weight REAL NOT NULL,PRIMARY KEY (seed_id,item_id)) WITHOUT ROWID;
        CREATE TABLE meta (key TEXT PRIMARY KEY,value TEXT NOT NULL);
        INSERT INTO weight VALUES {string.Join(",", rows.Select(r => FormattableString.Invariant($"({r.Seed},{r.Item},{r.Weight})")))};
        """);

    protected string WriteGraph(params (long A, long B, int Votes)[] pairs) => ExecSqlite(_dir.File("reco-edges.db"), $"""
        CREATE TABLE pair (a_id INTEGER NOT NULL,b_id INTEGER NOT NULL,anilist_votes INTEGER NOT NULL DEFAULT 0,mal_votes INTEGER NOT NULL DEFAULT 0,directions INTEGER NOT NULL DEFAULT 1,PRIMARY KEY (a_id,b_id)) WITHOUT ROWID;
        INSERT INTO pair (a_id,b_id,anilist_votes) VALUES {string.Join(",", pairs.Select(p => $"({p.A},{p.B},{p.Votes})"))};
        """);

    protected static IEnumerable<string> Ids(IReadOnlyList<MangaBakaRecommendation> picks) => picks.Select(p => p.ProviderId);
    protected static Dictionary<long, double> Map(params (long Id, double W)[] items) => items.ToDictionary(x => x.Id, x => x.W);
    protected static float[] Axis(int i) { var v = new float[Dim]; v[i] = 1f; return v; }
    protected static float[] Spread(params int[] axes) { var v = new float[Dim]; foreach (var a in axes) v[a] = 1f; EmbeddingMath.NormalizeInPlace(v); return v; }
    protected static float[] Blend(float[] a, float[] b) => EmbeddingMath.Mean([a, b])!;
    protected static float[] Scaled(float[] v, float by) => [.. v.Select(x => x * by)];
    protected static float[] Nudge(float[] v, int axis, float amount) { var c = (float[])v.Clone(); c[axis] += amount; EmbeddingMath.NormalizeInPlace(c); return c; }
    public void Dispose() => _dir.Dispose();
}

public class SemanticRecommenderTests : SemanticRecommenderTestBase
{
    [Fact]
    public async Task FranchiseSuppression_RemainsOptionalWithDeferredGraphLoading()
    {
        Add(1, "Seed");
        Add(10, "Sequel");
        Add(11, "Another volume");
        Add(12, "Unrelated match");
        Seed((1, Axis(0)), (10, Nudge(Axis(0), 2, 0.1f)), (11, Nudge(Axis(0), 3, 0.1f)), (12, Nudge(Axis(0), 4, 0.1f)));
        ExecSqlite(_dumpPath, """
            ALTER TABLE series ADD COLUMN relationships_v2 TEXT;
            ALTER TABLE series ADD COLUMN relationships_sequel TEXT;
            ALTER TABLE series ADD COLUMN relationships_prequel TEXT;
            ALTER TABLE series ADD COLUMN relationships_spin_off TEXT;
            ALTER TABLE series ADD COLUMN relationships_side_story TEXT;
            ALTER TABLE series ADD COLUMN relationships_main_story TEXT;
            UPDATE series SET relationships_sequel = '[10,11]' WHERE id = 1;
            """);
        Equal(["10", "11", "12"], Ids(await Recommender().GetSimilarAsync([1], [], 10)).Order());
        Equal("12", Single(await Recommender(tuning: Tune with { ExcludeSeedFranchise = true }).GetSimilarAsync([1], [], 10)).ProviderId);
        var capped = await Recommender(tuning: Tune with { MaxPerFranchise = 1 }).GetSimilarAsync([1], [], 10);
        Equal(2, capped.Count);
        Contains(capped, p => p.ProviderId == "12");
        Single(capped, p => p.ProviderId is "10" or "11");
    }

    [Fact]
    public async Task ASeedWhoseTasteIsTwoThings_StillSurfacesAMatchForEitherHalf()
    {
        var (alpha, beta) = (Axis(0), Axis(1));
        var centroid = Blend(alpha, beta);
        var vecs = new List<(long, float[])> { (1, alpha), (2, beta), (10, Nudge(alpha, 2, 0.08f)) };
        Add(1, "Alpha");
        Add(2, "Beta");
        Add(10, "Twin of Alpha");
        for (var i = 0; i < 8; i++)
        {
            Add(100 + i, $"Middling {i}");
            vecs.Add((100 + i, Nudge(centroid, 3 + i, 0.48f)));
        }
        Seed([.. vecs]);
        var picks = await Recommender().GetSimilarAsync([1, 2], [], 3);
        Equal(("10", "Alpha", 3), (picks[0].ProviderId, picks[0].BecauseOfTitle, picks.Count));
        All(picks.Skip(1), p => StartsWith("Middling", p.Title));
    }

    [Fact]
    public async Task Seeds_AndExplicitExclusions_AreNeverRecommendedBack()
    {
        Add(1, "Alpha");
        Add(10, "Excluded");
        Add(11, "Wanted");
        Seed((1, Axis(0)), (10, Nudge(Axis(0), 2, 0.1f)), (11, Nudge(Axis(0), 3, 0.1f)));
        Equal(["11"], Ids(await Recommender().GetSimilarAsync([1], [10], 10)));
    }

    [Fact]
    public async Task Diversity_SwapsANearDuplicateForSomethingElseThatMatches()
    {
        Add(1, "Seed");
        Add(10, "Pair");
        Add(11, "Pair Twin");
        Add(12, "Other");
        Seed((1, Spread(0, 1, 2, 3)), (10, Spread(0, 1, 2)), (11, Nudge(Spread(0, 1, 2), 8, 0.02f)), (12, Blend(Axis(3), Scaled(Axis(0), 0.3f))));
        Equal(["10", "11"], Ids(await Recommender().GetSimilarAsync([1], [], 2)));
        Equal(["10", "12"], Ids(await Recommender().GetSimilarAsync([1], [], 2, diversity: 0.6)));
    }

    [Fact]
    public async Task FiltersAreAppliedBeforeTheTopK_SoAFilteredQueryIsNotTruncatedToNothing()
    {
        Add(1, "Seed");
        var vecs = new List<(long, float[])> { (1, Axis(0)), (50, Spread(0, 1, 2)) };
        for (var i = 0; i < 6; i++)
        {
            Add(10 + i, $"Near {i}", type: "manhwa");
            vecs.Add((10 + i, Nudge(Axis(0), 4 + i, 0.05f)));
        }
        Add(50, "Distant Manga");
        Seed([.. vecs]);
        Equal(["50"], Ids(await Recommender().GetSimilarAsync([1], [], 3, new RecommendationFilters(Types: ["manga"]))));
    }

    [Fact]
    public async Task TheGenreChannelDoesNotGetLouderAsTheSeedSetNarrows()
    {
        const string g = """["Action","Drama","Fantasy"]""";
        Add(1, "Seed", genres: g);
        Add(2, "Second", genres: g);
        Add(3, "Third", genres: g);
        Add(10, "Genre Twin", genres: g);
        Add(11, "Feel Match", genres: """["Sports"]""", authors: """["Other"]""");
        Seed((1, Axis(0)), (2, Nudge(Axis(0), 6, 0.05f)), (3, Nudge(Axis(0), 7, 0.05f)), (10, Spread(0, 1, 2, 3, 4)), (11, Nudge(Axis(0), 5, 0.33f)));
        Equal(Ids(await Recommender().GetSimilarAsync([1], [2, 3], 2)), Ids(await Recommender().GetSimilarAsync([1, 2, 3], [], 2)));
    }

    [Fact]
    public async Task APerfectGenreMatchCannotOutpayAPerfectFeelMatch()
    {
        const string g = """["Action","Drama","Fantasy"]""";
        Add(1, "Seed", genres: g);
        Add(10, "Genre Twin", genres: g);
        Add(11, "Feel Match", genres: """["Sports"]""");
        Seed((1, Axis(0)), (10, Spread(0, 1, 2, 3, 4, 5, 6, 7)), (11, Nudge(Axis(0), 5, 0.10f)));
        Equal(["11", "10"], Ids(await Recommender().GetSimilarAsync([1], [], 2)));
    }

    [Fact]
    public async Task SeedWeightsReachTheGenreProfile_NotJustTheCentroid()
    {
        Add(1, "S1", genres: """["Sports"]""", authors: """["A"]""");
        Add(2, "S2", genres: """["Horror"]""", authors: """["B"]""");
        Add(10, "C1", genres: """["Sports"]""", authors: """["C"]""");
        Add(11, "C2", genres: """["Horror"]""", authors: """["D"]""");
        Seed((1, Axis(0)), (2, Axis(0)), (10, Nudge(Axis(0), 3, 0.20f)), (11, Nudge(Axis(0), 4, 0.20f)));
        Equal("10", (await Recommender().GetSimilarAsync([1, 2], [], 2, seedWeights: Map((1, 1.8), (2, 0.4))))[0].ProviderId);
        Equal("11", (await Recommender().GetSimilarAsync([1, 2], [], 2, seedWeights: Map((1, 0.4), (2, 1.8))))[0].ProviderId);
    }

    [Fact]
    public async Task NoIndexYet_ReturnsNothingSoTheCallerCanFallBack()
    {
        Add(1, "Seed");
        WriteDump();
        Store();
        Empty(await Recommender().GetSimilarAsync([1], [], 5));
    }

    [Fact]
    public async Task ACoRecommendedCandidate_OutranksACloserFeelMatch()
    {
        Add(1, "Seed");
        Add(10, "Feel");
        Add(11, "Co-read");
        Seed((1, Axis(0)), (10, Nudge(Axis(0), 2, 0.6f)), (11, Nudge(Axis(0), 3, 0.9f)));
        Equal(["10", "11"], Ids(await Recommender().GetSimilarAsync([1], [], 5)));
        var with = await Recommender(WriteGraph((1, 11, 500))).GetSimilarAsync([1], [], 5);
        Equal(["11", "10"], Ids(with));
        True(with[0].CoRecommended);
        False(with[1].CoRecommended);
    }

    [Fact]
    public async Task ACallCanSetTheVoteWeight_AndZeroIsTheChannelOff()
    {
        Add(1, "Seed");
        Add(10, "Feel");
        Add(11, "Co-read");
        Seed((1, Axis(0)), (10, Nudge(Axis(0), 2, 0.6f)), (11, Nudge(Axis(0), 3, 1.5f)));
        var g = WriteGraph((1, 11, 500));
        var off = await Recommender(g).GetSimilarAsync([1], [], 5, graphWeight: 0);
        var std = await Recommender(g).GetSimilarAsync([1], [], 5);
        var heavy = await Recommender(g).GetSimilarAsync([1], [], 5, graphWeight: RecoGraphTuning.SingleSeedWeight);
        Equal(["10", "11"], Ids(off));
        All(off, p => False(p.CoRecommended));
        Equal(["10", "11"], Ids(std));
        True(std[1].CoRecommended);
        Equal(["11", "10"], Ids(heavy));
        True(heavy[0].CoRecommended);
    }

    [Fact]
    public async Task TheSameCandidate_IsStillDroppedByAFilter_BecauseInjectionRespectsThePlan()
    {
        Add(1, "Seed");
        Add(10, "Co-read", type: "manhwa");
        Seed((1, Axis(0)), (10, Nudge(Axis(0), 3, 0.9f)));
        var g = WriteGraph((1, 10, 500));
        Empty(await Recommender(g).GetSimilarAsync([1], [], 5, new RecommendationFilters(Types: ["manga"])));
        Equal(["10"], Ids(await Recommender(g).GetSimilarAsync([1], [], 5)));
    }

    [Fact]
    public async Task ASeedIsNeverRecommendedBack_EvenWhenTheGraphPairsItWithAnotherSeed()
    {
        Add(1, "Alpha");
        Add(2, "Beta");
        Add(10, "Candidate");
        Seed((1, Axis(0)), (2, Axis(1)), (10, Nudge(Axis(0), 2, 0.1f)));
        Equal(["10"], Ids(await Recommender(WriteGraph((1, 2, 900), (1, 10, 40))).GetSimilarAsync([1, 2], [], 5)));
    }

    [Fact]
    public async Task AnEdgeUnderTheVoteFloor_IsNotEvidence()
    {
        Add(1, "Seed");
        Add(10, "Feel");
        Add(11, "Barely");
        Seed((1, Axis(0)), (10, Nudge(Axis(0), 2, 0.6f)), (11, Nudge(Axis(0), 3, 0.9f)));
        var g = WriteGraph((1, 11, 1));
        var ignored = await Recommender(g).GetSimilarAsync([1], [], 5);
        Equal(["10", "11"], Ids(ignored));
        All(ignored, p => False(p.CoRecommended));
        Equal(["11", "10"], Ids(await Recommender(g, RecoGraphTuning.Default with { MinVotes = 1 }).GetSimilarAsync([1], [], 5)));
    }

    [Fact]
    public void Injection_CapsItself_AndTakesTheBestVouchedRowsFirst()
    {
        float[][] cos = [[0.9f, 0.2f, 0.2f, float.NegativeInfinity, 0.2f, 0.2f]];
        var g = new Dictionary<int, double> { [1] = 0.65, [2] = 0.90, [3] = 1.00, [4] = 0.10, [5] = 0.70 };
        var open = RecoGraphTuning.Default with { MaxInjected = 10, MinInjectedScore = 0 };
        Equal([2, 5], SemanticRecommender.InjectGraphCandidates(cos, [0], g, open with { MaxInjected = 2 }));
        Equal([1, 2, 4, 5], SemanticRecommender.InjectGraphCandidates(cos, [0], g, open).Order());
        Equal([1, 2, 5], SemanticRecommender.InjectGraphCandidates(cos, [0], g, open with { MinInjectedScore = 0.60 }).Order());
    }

    [Theory]
    [InlineData("A Couple of Cuckoos", "A Couple of Cuckoos", "Something Else")]
    [InlineData("Blue Box", "BLUE BOX", "Blue Period")]
    public async Task DuplicateTitleIsNotRecommendedBack(string seedTitle, string dupTitle, string otherTitle)
    {
        Add(1, seedTitle);
        Add(2, dupTitle);
        Add(10, otherTitle);
        Seed((1, Axis(0)), (2, Nudge(Axis(0), 1, 0.02f)), (10, Nudge(Axis(0), 2, 0.30f)));
        Equal(["10"], Ids(await Recommender().GetSimilarAsync([1], [], 5)));
    }

    [Fact]
    public async Task StandardizedLabelOnly_RenamesThePicksWithoutReorderingThem()
    {
        SpreadFixture();
        var open = Tune with { AttributionMargin = 0, AttributionScale = AttributionScale.Absolute };
        var raw = await Recommender(tuning: open with { QueryAttribution = QueryAttribution.RawCosine }).GetSimilarAsync([1, 2], [], 12);
        var std = await Recommender(tuning: open with { QueryAttribution = QueryAttribution.StandardizedLabelOnly }).GetSimilarAsync([1, 2], [], 12);
        Equal(Ids(raw), Ids(std));
        NotEqual(raw.Select(p => p.BecauseOfTitle), std.Select(p => p.BecauseOfTitle));
    }

    [Fact]
    public async Task AttributionMargin_TurnsNamingDown_WithoutTouchingTheRanking()
    {
        SpreadFixture();
        var picks = new List<IReadOnlyList<MangaBakaRecommendation>>();
        foreach (var m in new[] { 0.0, 0.25, 0.75, 50.0 })
            picks.Add(await Recommender(tuning: Tune with { QueryAttribution = QueryAttribution.Standardized, AttributionMargin = m }).GetSimilarAsync([1, 2], [], 12));
        All(picks, p => Equal(Ids(picks[0]), Ids(p)));
        var named = picks.Select(p => p.Count(x => x.BecauseOfTitle is not null)).ToList();
        Equal(named.OrderByDescending(n => n), named);
        True(named[0] > named[^1]);
        Equal(0, named[^1]);
    }

    [Fact]
    public async Task TheDistinctWeight_PutsMoreNameableRowsOnThePage()
    {
        SpreadFixture(genericCount: 30, distinctCount: 10, genericStart: 100, distinctStart: 200, crowded: true);
        var t = Tune with { AttributionMargin = 0, AttributionScale = AttributionScale.Absolute };
        async Task<int> Named(double d) => (await Recommender(tuning: t).GetSimilarAsync([1, 2], [], 10, weights: new EmbeddingMath.Weights(Distinct: d))).Count(p => p.BecauseOfTitle is not null);
        True(await Named(3.0) > await Named(0));
    }

    [Fact]
    public async Task ASingleSeed_NamesNothing_HoweverLowTheMarginGoes()
    {
        SpreadFixture();
        var picks = await Recommender(tuning: Tune with { QueryAttribution = QueryAttribution.Standardized, AttributionMargin = -100 }).GetSimilarAsync([1], [], 8);
        NotEmpty(picks);
        All(picks, p => Null(p.BecauseOfTitle));
    }

    [Fact]
    public async Task TheMarginGatesRawCosineToo_InItsOwnUnits()
    {
        SpreadFixture();
        async Task<int> Named(double m) => (await Recommender(tuning: Tune with { QueryAttribution = QueryAttribution.RawCosine, AttributionMargin = m, AttributionScale = AttributionScale.Absolute }).GetSimilarAsync([1, 2], [], 14)).Count(p => p.BecauseOfTitle is not null);
        var (open, gated, shut) = (await Named(0), await Named(0.08), await Named(1));
        True(open > 0 && gated < open && gated > 0);
        Equal(0, shut);
    }

    [Fact]
    public async Task TheDistinctWeight_NeverPenalisesARowNoSeedStandsBehind()
    {
        SpreadFixture();
        var t = Tune with { QueryAttribution = QueryAttribution.RawCosine, AttributionMargin = 0, AttributionScale = AttributionScale.Absolute };
        var flat = await Recommender(tuning: t).GetSimilarAsync([1, 2], [], 14, weights: new EmbeddingMath.Weights());
        var boosted = await Recommender(tuning: t).GetSimilarAsync([1, 2], [], 14, weights: new EmbeddingMath.Weights(Distinct: 3.0));
        Equal(Ids(flat).Order(), Ids(boosted).Order());
        var clamped = (IReadOnlyList<MangaBakaRecommendation> p) => p.Where(x => x.BecauseOfTitle is null).Select(x => x.ProviderId).ToList();
        NotEmpty(clamped(flat));
        Equal(clamped(flat), clamped(boosted));
    }

    [Fact]
    public async Task TheDistinctWeight_DoesNotChangeWhoMayBeNamed()
    {
        SpreadFixture();
        var t = Tune with { QueryAttribution = QueryAttribution.Standardized, AttributionMargin = 0.75 };
        var flat = await Recommender(tuning: t).GetSimilarAsync([1, 2], [], 14, weights: new EmbeddingMath.Weights());
        var boosted = await Recommender(tuning: t).GetSimilarAsync([1, 2], [], 14, weights: new EmbeddingMath.Weights(Distinct: 3.0));
        Equal(flat.ToDictionary(p => p.ProviderId, p => p.BecauseOfTitle), boosted.ToDictionary(p => p.ProviderId, p => p.BecauseOfTitle));
    }

    private void SpreadFixture(int genericCount = 8, int distinctCount = 6, int genericStart = 10, int distinctStart = 20, bool crowded = false)
    {
        Add(1, "Seed A");
        Add(2, "Seed B");
        var vecs = new List<(long, float[])> { (1, Spread(0, 1, 2)), (2, Spread(0, 1, 3)) };
        for (var i = 0; i < genericCount; i++)
        {
            Add(genericStart + i, $"Generic {i}");
            vecs.Add((genericStart + i, Nudge(Spread(0, 1, 2, 3), 4 + (crowded ? i % 8 : i), (crowded ? 0.02f : 0.05f) + (i * (crowded ? 0.002f : 0.01f)))));
        }
        for (var i = 0; i < distinctCount; i++)
        {
            Add(distinctStart + i, $"Distinctive {i}");
            vecs.Add((distinctStart + i, Nudge(Spread(0, 1, 2), 10 + (crowded ? i % 6 : i), (crowded ? 0.50f : 0.15f) + (i * (crowded ? 0.02f : 0.18f)))));
        }
        Seed([.. vecs]);
    }
}

public class SemanticRecommenderChannelTests : SemanticRecommenderTestBase
{
    [Fact]
    public async Task ACandidateWithNoEdges_ScoresIdenticallyWhetherOrNotAGraphIsInstalled()
    {
        Add(1, "Seed");
        Add(10, "A");
        Add(11, "B");
        Add(12, "C");
        Seed((1, Axis(0)), (10, Nudge(Axis(0), 2, 0.10f)), (11, Nudge(Axis(0), 3, 0.12f)), (12, Nudge(Axis(0), 4, 0.14f)));
        var without = await Recommender().GetSimilarAsync([1], [], 5);
        var with = await Recommender(WriteGraph((11, 12, 800))).GetSimilarAsync([1], [], 5);
        Equal(Ids(without), Ids(with));
        All(with, p => False(p.CoRecommended));
    }

    [Fact]
    public async Task TheEaseChannel_ChangesNothing_WithoutATable_AtWeightZero_OrSwitchedOffPerCall()
    {
        Add(1, "S1");
        Add(2, "S2");
        Add(10, "Feel");
        Add(11, "Up");
        Add(12, "Down");
        Seed((1, Axis(0)), (2, Nudge(Axis(0), 1, 0.2f)), (10, Nudge(Axis(0), 2, 0.5f)), (11, Nudge(Axis(0), 3, 0.7f)), (12, Nudge(Axis(0), 4, 0.6f)));
        var table = WriteEase((1, 11, 0.08f), (2, 11, 0.02f), (1, 12, -0.05f));
        static string J(IReadOnlyList<MangaBakaRecommendation> p) => JsonSerializer.Serialize(p);
        var baseJson = J(await Recommender().GetSimilarAsync([1, 2], [], 5));
        Equal(baseJson, J(await Recommender(easePath: _dir.File("absent-ease.db"), easeTuning: EaseTuning.Default with { Weight = 2 }).GetSimilarAsync([1, 2], [], 5)));
        Equal(baseJson, J(await Recommender(easePath: table, easeTuning: EaseTuning.Default with { Weight = 0 }).GetSimilarAsync([1, 2], [], 5)));
        Equal(baseJson, J(await Recommender(easePath: table).GetSimilarAsync([1, 2], [], 5, ease: false)));
    }

    [Fact]
    public async Task TheEaseChannel_RunsAtTheShippedWeight_AndExplainsItsPickWithTheSeedThatPushedIt()
    {
        Add(1, "Seed");
        Add(2, "Other seed");
        Add(10, "Feel");
        Add(11, "Up");
        Add(12, "Down");
        Seed((1, Axis(0)), (2, Nudge(Axis(0), 1, 0.2f)), (10, Nudge(Axis(0), 2, 0.5f)), (11, Nudge(Axis(0), 3, 0.7f)), (12, Nudge(Axis(0), 4, 0.3f)));
        var table = WriteEase((1, 11, 0.02f), (2, 11, 0.08f), (1, 12, -0.08f));
        var off = await Recommender().GetSimilarAsync([1, 2], [], 5);
        var on = await Recommender(easePath: table).GetSimilarAsync([1, 2], [], 5);
        NotEqual(Ids(off), Ids(on));
        var pick = on[0];
        Equal(("11", true, "Other seed", "2"), (pick.ProviderId, pick.CoRead, pick.CoReadWithTitle, pick.CoReadWithId));
        Equal(["2"], pick.CoReadSeeds!.Select(s => s.Id));
        False(on.Single(p => p.ProviderId == "12").CoRead);
    }

    [Fact]
    public async Task TheEaseChannel_NamesNoSeed_WhenNoSeedCarriesEnoughOfThePick()
    {
        Add(1, "S1");
        Add(2, "S2");
        Add(11, "Up");
        Seed((1, Axis(0)), (2, Nudge(Axis(0), 1, 0.2f)), (11, Nudge(Axis(0), 3, 0.7f)));
        var picks = await Recommender(easePath: WriteEase((1, 11, 0.05f), (2, 11, 0.05f)), tuning: Tune with { MinReasonShare = 0.6 }).GetSimilarAsync([1, 2], [], 5);
        var pick = picks.Single(p => p.ProviderId == "11");
        True(pick.CoRead);
        Null(pick.CoReadWithTitle);
        Null(pick.CoReadWithId);
    }

    [Fact]
    public async Task TheEaseChannel_ReordersByTheTablesSignedWeights_WhenSwitchedOn()
    {
        Add(1, "Seed");
        Add(10, "Feel");
        Add(11, "Up");
        Add(12, "Down");
        Seed((1, Axis(0)), (10, Nudge(Axis(0), 2, 0.5f)), (11, Nudge(Axis(0), 3, 0.7f)), (12, Nudge(Axis(0), 4, 0.3f)));
        var table = WriteEase((1, 11, 0.08f), (1, 12, -0.08f));
        var off = await Recommender().GetSimilarAsync([1], [], 5);
        var on = await Recommender(easePath: table, easeTuning: EaseTuning.Default with { Weight = 2, MinSeeds = 1 }).GetSimilarAsync([1], [], 5);
        var shipped = await Recommender(easePath: table).GetSimilarAsync([1], [], 5);
        Equal(["12", "10", "11"], Ids(off));
        Equal(["11", "10", "12"], Ids(on));
        Equal(Ids(off), Ids(shipped));
        DoesNotContain(shipped, p => p.CoRead);
    }

    [Fact]
    public async Task MatchedTags_hide_per_series_spoilers_even_when_vocabulary_marks_them_safe()
    {
        Add(1, "Seed");
        Add(2, "Spoiler");
        Add(3, "Safe");
        var store = Seed((1, Axis(0)), (2, Axis(0)), (3, Axis(0)));
        store.UpsertVocab(new Dictionary<int, TagInfo> { [1] = new("Amnesia", 1, false), [2] = new("Pirates", 1, false) });
        var tags = TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]);
        store.UpsertTagsBatch([(1, tags), (2, tags), (3, tags)]);
        ExecSqlite(_dumpPath, """UPDATE series SET tags_v2 = '[{"name":"amnesia","is_spoiler":true}]' WHERE id = 2;""");
        var picks = await Recommender().GetSimilarAsync([1], [], 5);
        Equal(["Pirates"], picks.Single(p => p.ProviderId == "2").MatchedTags);
        Contains("Amnesia", picks.Single(p => p.ProviderId == "3").MatchedTags);
    }
}

public class SemanticRecommenderAvoidTests : SemanticRecommenderTestBase
{
    private static readonly EmbeddingMath.Weights Penalizing = new(Avoid: 6.0);
    private static readonly Dictionary<long, double> AvoidTwo = Map((900, 1.0), (901, 1.0));
    private static readonly RecommenderTuning SmallLanes = Tune with { Lanes = 1.0, LanesPage = 10, LanesFrom = 2, CommonWeight = 0 };

    private EmbeddingStore SeedAvoidPair(bool withSecondDislike = true)
    {
        Add(1, "Seed");
        Add(10, "Close");
        Add(11, "Seed only");
        var resented = Nudge(Axis(0), 2, 0.30f);
        return withSecondDislike
            ? Seed((1, Axis(0)), (10, resented), (11, Nudge(Axis(0), 3, 0.34f)), (900, resented), (901, resented))
            : Seed((1, Axis(0)), (10, resented), (11, Nudge(Axis(0), 3, 0.34f)), (900, resented));
    }

    [Fact]
    public async Task ACandidateThatLooksLikeAnAvoidedTitle_RanksBelowOneThatDoesNot()
    {
        SeedAvoidPair(withSecondDislike: false);
        var sem = Tune with { AvoidBlend = AvoidBlend.Semantic, AvoidNeutralize = AvoidNeutralize.None };
        Equal(["10", "11"], Ids(await Recommender(tuning: sem).GetSimilarAsync([1], [], 10, weights: Penalizing)));
        Equal(["11", "10"], Ids(await Recommender(tuning: sem).GetSimilarAsync([1], [], 10, avoidWeights: Map((900, 1.0)), weights: Penalizing)));
        Equal(["10", "11"], Ids(await Recommender().GetSimilarAsync([1], [], 10, avoidWeights: Map((900, 1.0)), weights: Penalizing)));
    }

    [Fact]
    public async Task ProductBlend_DoesNotPenalizeACloneThatSharesNoContrastiveTag()
    {
        var store = SeedAvoidPair();
        store.UpsertVocab(new Dictionary<int, TagInfo> { [1] = new("Harem", 1, false, "Themes") });
        var harem = TagMath.Pack([(1, TagMath.Core)]);
        store.UpsertTagsBatch([(1, harem), (10, harem), (11, harem), (900, harem), (901, harem)]);
        Equal(Ids(await Recommender().GetSimilarAsync([1], [], 10, weights: Penalizing)), Ids(await Recommender().GetSimilarAsync([1], [], 10, avoidWeights: AvoidTwo, weights: Penalizing)));
        var v1 = Tune with { AvoidBlend = AvoidBlend.Semantic, AvoidNeutralize = AvoidNeutralize.None };
        Equal(["11", "10"], Ids(await Recommender(tuning: v1).GetSimilarAsync([1], [], 10, avoidWeights: AvoidTwo, weights: Penalizing)));
    }

    [Fact]
    public async Task ProductBlend_PenalizesACloneThatDoesCarryAContrastiveTag()
    {
        var store = SeedAvoidPair();
        store.UpsertVocab(new Dictionary<int, TagInfo> { [1] = new("Harem", 1, false, "Themes"), [2] = new("Tournament", 1, false, "Themes"), [3] = new("Drama", 1, false, "Themes") });
        var (t1, t12, t13) = (TagMath.Pack([(1, TagMath.Core)]), TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]), TagMath.Pack([(1, TagMath.Core), (3, TagMath.Core)]));
        store.UpsertTagsBatch([(1, t1), (10, t12), (11, t13), (900, t12), (901, t12)]);
        var v2 = Tune with { AvoidNeutralize = AvoidNeutralize.None };
        Equal(["10", "11"], Ids(await Recommender(tuning: v2).GetSimilarAsync([1], [], 10, weights: Penalizing)));
        Equal(["11", "10"], Ids(await Recommender(tuning: v2).GetSimilarAsync([1], [], 10, avoidWeights: AvoidTwo, weights: Penalizing)));
    }

    [Fact]
    public async Task PoolMembershipIsIdenticalAcrossEveryBlendAndNeutralization()
    {
        var store = SeedAvoidPair();
        store.UpsertVocab(new Dictionary<int, TagInfo> { [1] = new("Harem", 1, false, "Themes"), [2] = new("Tournament", 1, false, "Themes") });
        var (t1, t12) = (TagMath.Pack([(1, TagMath.Core)]), TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]));
        store.UpsertTagsBatch([(1, t1), (10, t12), (11, t1), (900, t12), (901, t12)]);
        var expected = Ids(await Recommender().GetSimilarAsync([1], [], 10)).Order().ToList();
        foreach (var b in Enum.GetValues<AvoidBlend>())
            foreach (var n in Enum.GetValues<AvoidNeutralize>())
                Equal(expected, Ids(await Recommender(tuning: Tune with { AvoidBlend = b, AvoidNeutralize = n }).GetSimilarAsync([1], [], 10, avoidWeights: AvoidTwo)).Order());
    }

    [Fact]
    public void BlendAvoid_CombinesTheTwoHalvesAndClampsTheTagSide()
    {
        var (prod, gate, sem, tag) = (Tune with { AvoidBlend = AvoidBlend.Product }, Tune with { AvoidBlend = AvoidBlend.Gate, AvoidTagFloor = 0.25 }, Tune with { AvoidBlend = AvoidBlend.Semantic }, Tune with { AvoidBlend = AvoidBlend.Tag });
        Equal(0.4, SemanticRecommender.BlendAvoid(0.8, 0.5, prod), 6);
        Equal(0, SemanticRecommender.BlendAvoid(0.9, 0.0, prod));
        Equal(0, SemanticRecommender.BlendAvoid(0.0, 0.9, prod));
        Equal(0.8, SemanticRecommender.BlendAvoid(0.8, 0.3, gate), 6);
        Equal(0, SemanticRecommender.BlendAvoid(0.8, 0.2, gate));
        Equal(0.8, SemanticRecommender.BlendAvoid(0.8, 0.0, sem), 6);
        Equal(0.5, SemanticRecommender.BlendAvoid(0.0, 0.5, tag), 6);
        Equal(0.8, SemanticRecommender.BlendAvoid(0.8, 1.9, prod), 6);
        Equal(1.0, SemanticRecommender.BlendAvoid(0.0, 1.9, tag), 6);
    }

    [Fact]
    public async Task TheShippedConfiguration_PushesDownWhatIsCloserToADislikeThanToASeed()
    {
        Add(1, "Seed");
        Add(10, "Near dislike");
        Add(11, "Closest seed");
        Add(12, "Far tags");
        var resented = Axis(5);
        var store = Seed((1, Axis(0)), (10, Nudge(resented, 0, 0.5f)), (11, Nudge(Axis(0), 3, 0.34f)), (12, Nudge(Axis(6), 0, 0.45f)), (900, resented), (901, resented));
        store.UpsertVocab(new Dictionary<int, TagInfo> { [1] = new("Harem", 1, false, "Themes"), [2] = new("Tournament", 1, false, "Themes") });
        var (h, b) = (TagMath.Pack([(1, TagMath.Core)]), TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]));
        store.UpsertTagsBatch([(1, h), (10, b), (11, h), (12, b), (900, b), (901, b)]);
        Equal(["11", "10", "12"], Ids(await Recommender().GetSimilarAsync([1], [], 10)));
        Equal(["11", "12", "10"], Ids(await Recommender().GetSimilarAsync([1], [], 10, avoidWeights: AvoidTwo)));
    }

    [Fact]
    public async Task AnAvoidedIdWithNoVector_IsANoOp()
    {
        Add(1, "Seed");
        Add(10, "Candidate");
        Seed((1, Axis(0)), (10, Nudge(Axis(0), 2, 0.30f)));
        Equal(Ids(await Recommender().GetSimilarAsync([1], [], 10, weights: Penalizing)), Ids(await Recommender().GetSimilarAsync([1], [], 10, avoidWeights: Map((424242, 1.0)), weights: Penalizing)));
    }

    [Fact]
    public void AnAvoidedSetPastTheCap_IsRepresentedByASpreadRatherThanByTheStrongestFew()
    {
        var store = Store();
        var vecs = new List<(long, string, float[])>();
        var weights = new Dictionary<long, double>();
        for (var i = 0; i < 32; i++) { vecs.Add((100 + i, "h", Nudge(Axis(0), 1, 0.001f * (i + 1)))); weights[100 + i] = 1.0; }
        for (var i = 0; i < 8; i++) { vecs.Add((200 + i, "h", Axis(2 + i))); weights[200 + i] = 0.25; }
        store.UpsertBatch(vecs);
        var (q, s) = SemanticRecommender.BuildAvoidQueries(store, weights, Tune);
        Equal((Tune.MaxAvoidQueries, q.Count), (q.Count, s.Length));
        True(s.Count(x => x == 0.25) >= 4);
    }

    [Fact]
    public void AvoidScore_IsZeroBelowTheFloorAndScaledAbove()
    {
        float[][] avoid = [[1.0f, 0.70f, 0.40f, float.NegativeInfinity], [0.50f, 0.50f, 0.50f, float.NegativeInfinity]];
        double[] st = [1.0, 0.5];
        Equal(1.0, SemanticRecommender.AvoidScore(avoid, st, 0, 0.45), 6);
        Equal((0.70 - 0.45) / 0.55, SemanticRecommender.AvoidScore(avoid, st, 1, 0.45), 4);
        Equal(0.5 * (0.50 - 0.45) / 0.55, SemanticRecommender.AvoidScore(avoid, st, 2, 0.45), 4);
        Equal(0, SemanticRecommender.AvoidScore(avoid, st, 3, 0.45));
        Equal(0, SemanticRecommender.AvoidScore([], [], 0, 0.45));
    }

    [Fact]
    public void RelativeAvoid_CancelsWhatTheReadersOwnSeedsAlreadyExplain()
    {
        var t = Tune with { AvoidNeutralize = AvoidNeutralize.Relative, AvoidRelativeMargin = 1.0 };
        var raw = (0.9 - t.AvoidFloor) / (1.0 - t.AvoidFloor);
        Equal(0, SemanticRecommender.RelativeAvoid(raw, 0.9, t), 6);
        Equal(raw, SemanticRecommender.RelativeAvoid(raw, t.AvoidFloor - 0.1, t), 6);
        var prev = double.MaxValue;
        foreach (var sc in new[] { 0.0, 0.45, 0.6, 0.75, 0.9, 1.0 })
        {
            var p = SemanticRecommender.RelativeAvoid(raw, sc, t);
            InRange(p, 0, raw);
            True(p <= prev);
            prev = p;
        }
        Equal(raw, SemanticRecommender.RelativeAvoid(raw, 0.9, t with { AvoidRelativeMargin = 0 }), 6);
    }

    [Fact]
    public void PopResidualAvoid_PenalizesOnlyWhatStandsOutInItsOwnFameBand()
    {
        var t = Tune with { AvoidNeutralize = AvoidNeutralize.PopResidual, AvoidPopBuckets = 10, AvoidPopMinBucket = 10 };
        var flat = Enumerable.Repeat(0.6, 12).ToList();
        var famous = Enumerable.Repeat(0.05, 12).ToList();
        All(SemanticRecommender.PopResidualAvoid(flat, famous, t), v => Equal(0, v, 6));
        List<double> withOut = [.. flat, 0.9], ranks = [.. famous, 0.05];
        var res = SemanticRecommender.PopResidualAvoid(withOut, ranks, t);
        Equal(0.9 - withOut.Average(), res[^1], 6);
        All(res[..12], v => Equal(0, v, 6));
        List<double> mixed = [.. Enumerable.Repeat(0.2, 20), 0.9], spread = [.. Enumerable.Repeat(0.05, 20), 0.95];
        Equal(0.9 - mixed.Average(), SemanticRecommender.PopResidualAvoid(mixed, spread, t)[^1], 6);
    }

    [Fact]
    public void StandardizedAvoid_PricesHowUnusualTheResemblanceIsForThatQuery()
    {
        var t = Tune with { AvoidNeutralize = AvoidNeutralize.Standardized, AvoidZFloor = 1.0, AvoidZSpan = 2.0 };
        SemanticRecommender.QueryScale[] sc = [new(0.20, 0.10)];
        float[][] avoid = [[0.40f, 0.20f, 0.50f, float.NegativeInfinity]];
        double[] st = [1.0];
        Equal(0.5, SemanticRecommender.StandardizedAvoid(avoid, st, sc, 0, t), 6);
        Equal(0, SemanticRecommender.StandardizedAvoid(avoid, st, sc, 1, t), 6);
        Equal(1.0, SemanticRecommender.StandardizedAvoid(avoid, st, sc, 2, t), 6);
        Equal(0, SemanticRecommender.StandardizedAvoid(avoid, st, sc, 3, t), 6);
        Equal(0, SemanticRecommender.StandardizedAvoid(avoid, st, [new(0.20, 0)], 0, t), 6);
    }

    [Fact]
    public async Task RelativeNeutralization_LeavesAHubAloneWhereV1DemotedIt()
    {
        Add(1, "Seed");
        Add(10, "C1");
        Add(11, "C2");
        Seed((1, Axis(0)), (10, Nudge(Axis(0), 2, 0.30f)), (11, Nudge(Axis(0), 3, 0.34f)), (900, Axis(0)));
        var rel = Tune with { AvoidBlend = AvoidBlend.Semantic, AvoidNeutralize = AvoidNeutralize.Relative };
        Equal(["10", "11"], Ids(await Recommender(tuning: rel).GetSimilarAsync([1], [], 10, avoidWeights: Map((900, 1.0)), weights: Penalizing)));
        Equal(["11", "10"], Ids(await Recommender(tuning: rel with { AvoidNeutralize = AvoidNeutralize.None }).GetSimilarAsync([1], [], 10, avoidWeights: Map((900, 1.0)), weights: Penalizing)));
    }

    [Fact]
    public async Task ADemotedTitle_RanksLowerAndStaysOnThePage()
    {
        Add(1, "Seed");
        Add(10, "C1");
        Add(11, "C2");
        Seed((1, Axis(0)), (10, Nudge(Axis(0), 2, 0.30f)), (11, Nudge(Axis(0), 3, 0.34f)));
        Equal(["10", "11"], Ids(await Recommender().GetSimilarAsync([1], [], 10)));
        Equal(["11", "10"], Ids(await Recommender().GetSimilarAsync([1], [], 10, demote: Map((10, 1.0)))));
    }

    [Fact]
    public async Task ThePageSharePenalty_NeedsATableAWeightAndACallerThatAsks()
    {
        Add(1, "Seed");
        Add(10, "Common");
        Add(11, "Next");
        Seed((1, Axis(0)), (10, Nudge(Axis(0), 2, 0.30f)), (11, Nudge(Axis(0), 3, 0.34f)));
        var table = PageFrequency.From(Map((10, 0.5)));
        var weighted = Tune with { CommonWeight = 2 };
        Equal(["11", "10"], Ids(await Recommender(tuning: weighted, pageFrequency: table).GetSimilarAsync([1], [], 10, common: true)));
        var rail = await Recommender(tuning: weighted, pageFrequency: table).GetSimilarAsync([1], [], 10);
        var off = await Recommender(tuning: Tune with { CommonWeight = 0 }, pageFrequency: table).GetSimilarAsync([1], [], 10, common: true);
        var noTable = await Recommender(tuning: weighted).GetSimilarAsync([1], [], 10, common: true);
        All([rail, off, noTable], picks => Equal(["10", "11"], Ids(picks)));
    }

    [Fact]
    public async Task ThePageSharePenalty_ReadsTheInstalledTable_AtTheShippedWeight()
    {
        Add(1, "Seed");
        Add(10, "Common");
        Add(11, "Next");
        Seed((1, Axis(0)), (10, Nudge(Axis(0), 2, 0.30f)), (11, Nudge(Axis(0), 3, 0.34f)));
        var path = ExecSqlite(_dir.File("page-share.db"), """
            CREATE TABLE share (series_id INTEGER PRIMARY KEY, share REAL NOT NULL);
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO share VALUES (10, 0.5);
            INSERT INTO meta VALUES ('trainingFold', 'all');
            """);
        SqliteConnection.ClearAllPools();
        var installed = new PageShare.PageShareCache(new PageShare.PageShareOptions(path), NullLogger<PageShare.PageShareCache>.Instance);
        Equal(4.0, Tune.CommonWeight);
        Equal(["11", "10"], Ids(await Recommender(pageShareCache: installed).GetSimilarAsync([1], [], 10, common: true)));
        Equal(["10", "11"], Ids(await Recommender(pageShareCache: installed).GetSimilarAsync([1], [], 10)));
    }

    [Fact]
    public async Task TheFameCap_CountsOnlyWhatTheCallerLetsThrough()
    {
        Add(50, "Famous seed");
        Add(5000, "Niche seed");
        Add(20, "Watched");
        Add(30, "Famous");
        Add(6001, "N1");
        Add(6002, "N2");
        Seed((50, Axis(0)), (5000, Nudge(Axis(0), 1, 0.05f)), (20, Nudge(Axis(0), 2, 0.10f)), (30, Nudge(Axis(0), 3, 0.15f)), (6001, Nudge(Axis(0), 4, 0.20f)), (6002, Nudge(Axis(0), 5, 0.25f)));
        var t = Tune with { FameCapRatio = 1.0, FameCapPseudoSeeds = 0, CommonWeight = 0 };
        Equal(["6001", "30", "6002"], Ids(await Recommender(tuning: t).GetSimilarAsync([50, 5000], [], 10)).Where(id => id != "20"));
        Equal(["30", "6001", "6002"], Ids(await Recommender(tuning: t).GetSimilarAsync([50, 5000], [20], 10)));
    }

    private void TwoTasteFixture()
    {
        var vecs = new List<(long, float[])>();
        for (var i = 1; i <= 9; i++) { Add(i, $"Act {i}"); vecs.Add((i, Nudge(Axis(0), i, 0.1f))); }
        for (var i = 1; i <= 3; i++) { Add(100 + i, $"Rom {i}", "manhwa", """["Romance"]"""); vecs.Add((100 + i, Nudge(Axis(12), 12 + i, 0.1f))); }
        for (var i = 1; i <= 20; i++) { Add(1000 + i, $"AP {i}"); vecs.Add((1000 + i, Nudge(Axis(0), 1 + (i % 9), 0.05f + (0.01f * i)))); }
        for (var i = 1; i <= 6; i++) { Add(2000 + i, $"RP {i}", "manhwa", """["Romance"]"""); vecs.Add((2000 + i, Nudge(Axis(12), 12 + (i % 3) + 1, 0.3f + (0.05f * i)))); }
        Seed([.. vecs]);
    }

    [Fact]
    public async Task TheLanes_TopUpAShortSideTaste_BelowTheTop_WithPicksNamedForItsOwnSeeds()
    {
        TwoTasteFixture();
        long[] seeds = [1, 2, 3, 4, 5, 6, 7, 8, 9, 101, 102, 103];
        var plain = await Recommender(tuning: SmallLanes).GetSimilarAsync(seeds, [], 10);
        var topped = await Recommender(tuning: SmallLanes).GetSimilarAsync(seeds, [], 10, lanes: true);
        True(plain.Count(p => p.ProviderId.StartsWith('2')) < 2);
        Equal((10, 2), (topped.Count, topped.Count(p => p.ProviderId.StartsWith('2'))));
        Equal(Ids(plain).Take(2), Ids(topped).Take(2));
        var inserted = topped.Where(p => plain.All(q => q.ProviderId != p.ProviderId)).ToList();
        NotEmpty(inserted);
        All(inserted, p => StartsWith("200", p.ProviderId));
        var named = inserted.SelectMany(p => (p.FeelSeeds ?? []).Concat(p.CoReadSeeds ?? []).Select(r => r.Id).Append(p.BecauseOfId).Append(p.CoReadWithId)).OfType<string>();
        All(named, id => Contains(id, new[] { "101", "102", "103" }));
    }

    [Fact]
    public async Task TheLanes_LeaveThePageAlone_ForOneSeed_ForNoQualifyingSideTaste_AndWhenOff()
    {
        TwoTasteFixture();
        long[] twoSide = [1, 2, 3, 4, 5, 6, 7, 8, 9, 101, 102], all = [.. twoSide, 103];
        Equal(Ids(await Recommender(tuning: SmallLanes).GetSimilarAsync([1], [], 10)), Ids(await Recommender(tuning: SmallLanes).GetSimilarAsync([1], [], 10, lanes: true)));
        Equal(Ids(await Recommender(tuning: SmallLanes).GetSimilarAsync(twoSide, [], 10)), Ids(await Recommender(tuning: SmallLanes).GetSimilarAsync(twoSide, [], 10, lanes: true)));
        Equal(Ids(await Recommender(tuning: SmallLanes).GetSimilarAsync(all, [], 10)), Ids(await Recommender(tuning: SmallLanes with { Lanes = 0 }).GetSimilarAsync(all, [], 10, lanes: true)));
    }

    [Fact]
    public async Task GetSimilarPoolAsync_AtDeeperDepth_PreservesCalibratedFeaturesAndHead()
    {
        var vecs = new List<(long, float[])> { (501, Axis(0)), (502, Axis(1)) };
        Add(501, "S1", genres: """["Action"]""");
        Add(502, "S2", genres: """["Adventure"]""");
        for (var i = 1; i <= 30; i++)
        {
            var id = i <= 6 ? i * 10 : 2000 + i;
            Add(id, $"P{i}", genres: """["Action","Adventure"]""");
            vecs.Add((id, Nudge(Blend(Axis(0), Axis(1)), 2 + (i % 8), 0.05f + (0.02f * i))));
        }
        Seed([.. vecs]);
        List<EmbeddingMath.CandidateFeatures> sf = [], df = [];
        var rec = Recommender(tuning: Tune with { CommonWeight = 0 });
        var shallow = await rec.GetSimilarPoolAsync([501, 502], [], 6, 6, diversity: 0.4, features: sf);
        var deep = await rec.GetSimilarPoolAsync([501, 502], [], 6, 20, diversity: 0.4, features: df);
        Equal(sf, df);
        Equal((6, 20), (shallow.Picks.Count, deep.Picks.Count));
        Equal(shallow.Picks.Select(p => p.SeriesId), deep.Picks.Take(6).Select(p => p.SeriesId));
        Equal(shallow.Picks.Select(p => p.PrimaryFeelSeedId), deep.Picks.Take(6).Select(p => p.PrimaryFeelSeedId));
    }

    [Fact]
    public async Task HydratePicksAsync_WorksAfterVectorIndexUnload_AndStripsPerSeriesSpoilers()
    {
        Add(1, "Seed", genres: """["Fantasy"]""");
        Add(2, "Candidate", genres: """["Fantasy","Drama"]""");
        var store = Seed((1, Axis(0)), (2, Nudge(Axis(0), 1, 0.1f)));
        ExecSqlite(_dumpPath, """UPDATE series SET tags_v2 = '[{"name":"Time Loop","is_spoiler":false},{"name":"Secret Twist","is_spoiler":true}]' WHERE id = 2;""");
        store.UpsertVocab(new Dictionary<int, TagInfo> { [1] = new("Time Loop", 10, false), [2] = new("Secret Twist", 5, false) });
        var blob = TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]);
        store.UpsertTagsBatch([(1, blob), (2, blob)]);
        var dump = new MangaBakaDumpOptions(_dumpPath, _dir);
        var indexCache = new VectorIndexCache(Options(), dump, NullLogger<VectorIndexCache>.Instance);
        var rec = new SemanticRecommender(
            Options(), dump, store, indexCache,
            new RecoGraphCache(new RecoGraphOptions(_dir.File("absent-reco.db"), _dir), NullLogger<RecoGraphCache>.Instance), RecoGraphTuning.Default,
            new CoReadCache(new CoReadOptions(_dir.File("absent-coread.db"), _dir), NullLogger<CoReadCache>.Instance), CoReadTuning.Default,
            NullLogger<SemanticRecommender>.Instance, Tune with { CommonWeight = 0 });
        var pool = await rec.GetSimilarPoolAsync([1], [], 10, 10);
        Single(pool.Picks);
        indexCache.Invalidate();
        Null(indexCache.TryGetLoaded());
        var pick = Single(await new MangaBakaLocalStore(dump, NullLogger<MangaBakaLocalStore>.Instance).HydratePicksAsync(pool.Picks, pool.Seeds));
        Null(indexCache.TryGetLoaded());
        Equal("Candidate", pick.Title);
        Equal(["Fantasy"], pick.MatchedGenres);
        Equal(["Time Loop"], pick.MatchedTags);
    }

    [Fact]
    public async Task GetSimilarPoolAsync_CappedHeadStaysIdenticalWhenFameCapExhaustsWindow()
    {
        var vecs = new List<(long, float[])> { (5001, Axis(0)), (5002, Axis(1)) };
        Add(5001, "S1", genres: """["Action"]""");
        Add(5002, "S2", genres: """["Adventure"]""");
        var c = Blend(Axis(0), Axis(1));
        for (var i = 1; i <= 18; i++) { Add(i, $"F{i}", genres: """["Action","Adventure"]"""); vecs.Add((i, Nudge(c, 2 + (i % 6), 0.02f * i))); }
        for (var i = 1; i <= 12; i++) { Add(6000 + i, $"O{i}", genres: """["Action","Adventure"]"""); vecs.Add((6000 + i, Nudge(c, 8 + (i % 6), 0.70f + (0.01f * i)))); }
        Seed([.. vecs]);
        var rec = Recommender(tuning: Tune with { CommonWeight = 0, FameCapPseudoSeeds = 0.01 });
        var shallow = await rec.GetSimilarPoolAsync([5001, 5002], [], 6, 6);
        var deep = await rec.GetSimilarPoolAsync([5001, 5002], [], 6, 20);
        Equal((6, 20), (shallow.Picks.Count, deep.Picks.Count));
        Equal(shallow.Picks.Select(p => p.SeriesId), deep.Picks.Take(6).Select(p => p.SeriesId));
        Equal(shallow.Picks.Select(p => p.PrimaryFeelSeedId), deep.Picks.Take(6).Select(p => p.PrimaryFeelSeedId));
    }

    [Fact]
    public async Task GetSimilarPoolAsync_WithLanesAndDeeperDepth_MergesLaneSeedsAndExtendsTail()
    {
        TwoTasteFixture();
        long[] seeds = [1, 2, 3, 4, 5, 6, 7, 8, 9, 101, 102, 103];
        var pool = await Recommender(tuning: SmallLanes).GetSimilarPoolAsync(seeds, [], 10, 16, lanes: true);
        var hydrated = await new MangaBakaLocalStore(new MangaBakaDumpOptions(_dumpPath, _dir), NullLogger<MangaBakaLocalStore>.Instance).HydratePicksAsync(pool.Picks, pool.Seeds);
        Equal(16, hydrated.Count);
        var inserted = hydrated.Take(10).Where(p => p.LaneFloor > 0).ToList();
        NotEmpty(inserted);
        All(inserted, p => StartsWith("200", p.ProviderId));
        All(inserted.SelectMany(p => (p.FeelSeeds ?? []).Select(r => r.Id).Append(p.BecauseOfId)).OfType<string>(), id => Contains(id, new[] { "101", "102", "103" }));
    }

    [Fact]
    public async Task HydratePicksAsync_KeepsSafeTagPastSixteenPerSeriesSpoilers()
    {
        Add(1, "Seed", genres: """["Fantasy"]""");
        Add(2, "Spoiler Heavy", genres: """["Fantasy"]""");
        var store = Seed((1, Axis(0)), (2, Nudge(Axis(0), 1, 0.1f)));
        var tagsV2 = "[" + string.Join(",", Enumerable.Range(1, 17).Select(i => $$"""{"name":"Spoiler {{i}}","is_spoiler":true}""").Append("""{"name":"Safe Tag 18","is_spoiler":false}""")) + "]";
        ExecSqlite(_dumpPath, $"UPDATE series SET tags_v2 = '{tagsV2}' WHERE id = 2;");
        var vocab = Enumerable.Range(1, 17).ToDictionary(i => i, i => new TagInfo($"Spoiler {i}", 1, false));
        vocab[18] = new("Safe Tag 18", 500, false);
        store.UpsertVocab(vocab);
        var blob = TagMath.Pack([.. Enumerable.Range(1, 18).Select(i => (i, TagMath.Core))]);
        store.UpsertTagsBatch([(1, blob), (2, blob)]);
        var pool = await Recommender(tuning: Tune with { CommonWeight = 0 }).GetSimilarPoolAsync([1], [], 5, 5);
        var pick = Single(await new MangaBakaLocalStore(new MangaBakaDumpOptions(_dumpPath, _dir), NullLogger<MangaBakaLocalStore>.Instance).HydratePicksAsync(pool.Picks, pool.Seeds));
        Equal(["Safe Tag 18"], pick.MatchedTags);
    }

    [Fact]
    public async Task Diversity_with_fame_cap_runs_MMR_over_full_window_so_deferred_replacements_stay_diversified()
    {
        var sv = Spread(0, 1, 2, 3);
        var pv = Spread(0, 1, 2);
        Add(10_001, "S1");
        Add(10_002, "S2");
        Add(10, "F1");
        Add(20, "F2");
        Add(30, "F3");
        Add(5020, "N1");
        Add(5021, "N2");
        Add(5022, "N3");
        Seed((10_001, sv), (10_002, Nudge(sv, 9, 0.01f)), (10, Nudge(sv, 4, 0.01f)), (20, Nudge(sv, 5, 0.02f)), (30, Nudge(sv, 8, 0.03f)), (5020, Nudge(pv, 6, 0.05f)), (5021, Nudge(pv, 7, 0.06f)), (5022, Blend(Axis(3), Scaled(Axis(0), 0.35f))));
        var rec = Recommender(tuning: Tune with { CommonWeight = 0, FameCapPseudoSeeds = 0.01 });
        Equal(["10", "5020", "5022"], Ids(await rec.GetSimilarAsync([10_001, 10_002], [], 3, diversity: 0.7, coGraph: false, coRead: false, taste: false, ease: false)));
    }

    [Fact]
    public async Task ReleaseIdleTagTables_respects_idle_window_and_clears_cached_tables()
    {
        var vec = Spread(0, 1, 2, 3);
        Add(1, "Seed");
        Add(2, "Cand");
        var store = Seed((1, vec), (2, Nudge(vec, 4, 0.01f)));
        store.UpsertVocab(new Dictionary<int, TagInfo> { [1] = new("Action", 10, false) });
        var blob = TagMath.Pack([(1, TagMath.Core)]);
        store.UpsertTagsBatch([(1, blob), (2, blob)]);
        var rec = Recommender();
        Single(await rec.GetSimilarAsync([1], [], 1, coGraph: false, coRead: false, taste: false, ease: false));
        True(rec.HasCachedTagTables);
        False(rec.ReleaseIdleTagTables(Mins(2)));
        True(rec.HasCachedTagTables);
        True(rec.ReleaseIdleTagTables(TimeSpan.Zero));
        False(rec.HasCachedTagTables);
        False(rec.ReleaseIdleTagTables(TimeSpan.Zero));
    }
}
