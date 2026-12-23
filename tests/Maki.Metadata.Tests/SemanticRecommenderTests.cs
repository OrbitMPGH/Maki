using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.RecoGraph;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Maki.Metadata.Tests;

/// <summary>
/// End-to-end over a tiny fake dump plus a real vector store, so the retrieval shape is exercised
/// through the same code path the app uses (index build included) rather than against a stub.
/// </summary>
public abstract class SemanticRecommenderTestBase : IDisposable
{
    protected const int Dim = 16;

    protected readonly string _dir;
    protected readonly string _dumpPath;
    protected readonly string _vectorPath;
    protected readonly List<string> _rows = [];

    protected SemanticRecommenderTestBase()
    {
        _dir = Path.Combine(Path.GetTempPath(), "maki-semreco-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _dumpPath = Path.Combine(_dir, "mangabaka.db");
        _vectorPath = Path.Combine(_dir, "embeddings.db");
    }

    protected void Add(
        long id, string title, string type = "manga", string genres = """["Action"]""",
        string authors = """["Author"]""") =>
        _rows.Add(
            $"({id}, 'active', 80, 'safe', '{type}', 'completed', 2000, '{title}', " +
            $"'http://c/{id}.jpg', 'desc', '12', '{genres}', '{authors}', {id})");

    protected void WriteDump()
    {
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

    protected EmbeddingOptions Options() =>
        new(_dir, _vectorPath, _dir, EmbeddingModelProfile.Base with { Dimensions = Dim }) { Enabled = true };

    protected EmbeddingStore Store()
    {
        var store = new EmbeddingStore(Options());
        store.EnsureSchema();
        return store;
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
        PageShare.PageShareCache? pageShareCache = null,
        Ranking.RankerModel? ranker = null,
        string? vectorsPath = null)
    {
        var dump = new MangaBakaDumpOptions(_dumpPath, _dir);
        var graph = new RecoGraphOptions(graphPath ?? Path.Combine(_dir, "absent-reco-edges.db"), _dir);
        var coRead = new CoReadOptions(coReadPath ?? Path.Combine(_dir, "absent-coread-edges.db"), _dir);
        return new SemanticRecommender(
            Options(),
            dump,
            new EmbeddingStore(Options()),
            new VectorIndexCache(
                Options(), dump, NullLogger<VectorIndexCache>.Instance,
                tasteOptions: vectorsPath is null ? null : new Taste.TasteVectorOptions(vectorsPath, Path.Combine(_dir, "taste")),
                feelOptions: vectorsPath is null ? null : new Feel.FeelVectorOptions(vectorsPath, Path.Combine(_dir, "feel"))),
            new RecoGraphCache(graph, NullLogger<RecoGraphCache>.Instance),
            graphTuning ?? RecoGraphTuning.Default,
            new CoReadCache(coRead, NullLogger<CoReadCache>.Instance),
            coReadTuning ?? CoReadTuning.Default,
            NullLogger<SemanticRecommender>.Instance,
            tuning,
            easeCache: easePath is null ? null : new EaseCache(new EaseOptions(easePath), NullLogger<EaseCache>.Instance),
            easeTuning: easeTuning,
            pageFrequency: pageFrequency,
            pageShareCache: pageShareCache,
            ranker: ranker);
    }

    /// <summary>Adds a factor model of two dimensions to a table from <see cref="WriteEase"/>.</summary>
    protected static void WriteFactors(string easePath, params (long Id, float X, float Y)[] rows)
    {
        using var conn = new SqliteConnection($"Data Source={easePath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE factor (item_id INTEGER PRIMARY KEY, gain REAL NOT NULL, vec BLOB NOT NULL);
            INSERT INTO meta VALUES ('factorDims', '2'), ('factorUnobserved', '0.1'), ('factorRidge', '0.003'),
                                    ('factorTrainItems', '{rows.Length}'), ('factorSeedScale', '1');
            INSERT INTO factor VALUES
            {string.Join(",", rows.Select(r => $"({r.Id}, 1, x'{Convert.ToHexString([.. BitConverter.GetBytes((Half)r.X), .. BitConverter.GetBytes((Half)r.Y)])}')"))};
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Writes the vectors as a file that serves as taste and as feel vectors, which a ranked page needs.</summary>
    protected string WriteVectors(IEnumerable<(long Id, string Hash, float[] Vector)> rows)
    {
        var path = Path.Combine(_dir, "item-vectors.db");
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL);
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO meta VALUES ('dimensions', '{Dim}'), ('trainingFold', 'all'), ('schemaVersion', '1');
            INSERT INTO item_vectors VALUES
            {string.Join(",", rows.Select(r => FormattableString.Invariant(
                $"({r.Id}, {Scale(r.Vector, out var hex):R}, x'{hex}')")))};
            """;
        cmd.ExecuteNonQuery();
        return path;

        static float Scale(float[] vector, out string hex)
        {
            var quantized = EmbeddingMath.QuantizeQuery(vector, out var scale);
            hex = Convert.ToHexString(System.Runtime.InteropServices.MemoryMarshal.AsBytes<sbyte>(quantized));
            return scale;
        }
    }

    /// <summary>Writes an EASE table in the shape <c>distribution/build-ease-table.py</c> exports.</summary>
    protected string WriteEase(params (long Seed, long Item, float Weight)[] rows)
    {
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
        cmd.ExecuteNonQuery();
        return path;
    }

    /// <summary>Adds a factor model of one-dimensional vectors to a table <see cref="WriteEase"/> wrote.</summary>
    protected static void WriteFactors(string path, params (long Item, float Value)[] rows)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE factor (item_id INTEGER PRIMARY KEY, gain REAL NOT NULL, vec BLOB NOT NULL);
            INSERT INTO meta VALUES ('factorDims', '1'), ('factorUnobserved', '0.1'), ('factorRidge', '0.003'),
                                    ('factorTrainItems', '{rows.Length}'), ('factorSeedScale', '1');
            INSERT INTO factor VALUES
            {string.Join(",", rows.Select(r => $"({r.Item}, 1, x'{Convert.ToHexString(BitConverter.GetBytes((Half)r.Value))}')"))};
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Writes a <c>reco-edges.db</c> holding the given unordered pairs and returns its path. Same
    /// schema <c>distribution/fetch-reco-graph.cs</c> exports.
    /// </summary>
    protected string WriteGraph(params (long A, long B, int Votes)[] pairs)
    {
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
        cmd.ExecuteNonQuery();
        return path;
    }

    protected static float[] Axis(int i)
    {
        var v = new float[Dim];
        v[i] = 1f;
        return v;
    }

    /// <summary>A unit vector with equal weight on each named axis.</summary>
    protected static float[] Spread(params int[] axes)
    {
        var v = new float[Dim];
        foreach (var a in axes)
        {
            v[a] = 1f;
        }

        EmbeddingMath.NormalizeInPlace(v);
        return v;
    }

    protected static float[] Blend(float[] a, float[] b) => EmbeddingMath.Mean([a, b])!;

    protected static float[] Scaled(float[] v, float by) => v.Select(x => x * by).ToArray();

    /// <summary>The vector, tilted slightly onto one other axis, so candidates aren't identical.</summary>
    protected static float[] Nudge(float[] v, int axis, float amount)
    {
        var copy = (float[])v.Clone();
        copy[axis] += amount;
        EmbeddingMath.NormalizeInPlace(copy);
        return copy;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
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
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (10L, "h", Nudge(Axis(0), 2, 0.1f)),
            (11L, "h", Nudge(Axis(0), 3, 0.1f)),
            (12L, "h", Nudge(Axis(0), 4, 0.1f)),
        ]);
        using (var conn = new SqliteConnection($"Data Source={_dumpPath};Pooling=False"))
        {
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

        var defaults = await Recommender().GetSimilarAsync([1], [], limit: 10);
        Assert.Equal(["10", "11", "12"], defaults.Select(p => p.ProviderId).Order());

        var exclude = await Recommender(tuning: RecommenderTuning.Default with { ExcludeSeedFranchise = true })
            .GetSimilarAsync([1], [], limit: 10);
        Assert.Equal("12", Assert.Single(exclude).ProviderId);

        var capped = await Recommender(tuning: RecommenderTuning.Default with { MaxPerFranchise = 1 })
            .GetSimilarAsync([1], [], limit: 10);
        Assert.Equal(2, capped.Count);
        Assert.Contains(capped, p => p.ProviderId == "12");
        Assert.Single(capped, p => p.ProviderId is "10" or "11");
    }

    [Fact]
    public async Task ASeedWhoseTasteIsTwoThings_StillSurfacesAMatchForEitherHalf()
    {
        // Two seeds pointing in unrelated directions, so their centroid sits near neither. Twin is
        // a ~0.997 match for one seed but only ~0.70 against that centroid, while a crowd of
        // middling candidates sits at ~0.90 against the centroid and ~0.64 against either seed.
        // Ranked by the centroid alone — what a single mean-vector query does — every middling
        // candidate outranks Twin and it never makes the page, which is the dilution being fixed.
        var alpha = Axis(0);
        var beta = Axis(1);
        var centroid = Blend(alpha, beta);

        var vectors = new List<(long Id, string Hash, float[] Vector)>
        {
            (1, "h", alpha),
            (2, "h", beta),
            (10, "h", Nudge(alpha, 2, 0.08f)),
        };
        Add(1, "Alpha");
        Add(2, "Beta");
        Add(10, "Twin of Alpha");
        for (var i = 0; i < 8; i++)
        {
            Add(100 + i, $"Middling {i}");
            vectors.Add((100 + i, "h", Nudge(centroid, 3 + i, 0.48f)));
        }

        WriteDump();
        Store().UpsertBatch(vectors);

        var picks = await Recommender().GetSimilarAsync([1, 2], [], limit: 3);

        Assert.Equal("10", picks[0].ProviderId);
        // And the attribution names the seed that actually drove it, not the whole seed set.
        Assert.Equal("Alpha", picks[0].BecauseOfTitle);
        // The middlings are still recommendable, just no longer ahead of a better match.
        Assert.Equal(3, picks.Count);
        Assert.All(picks.Skip(1), p => Assert.StartsWith("Middling", p.Title));
    }

    [Fact]
    public async Task Seeds_AndExplicitExclusions_AreNeverRecommendedBack()
    {
        Add(1, "Alpha");
        Add(10, "Excluded");
        Add(11, "Wanted");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (10L, "h", Nudge(Axis(0), 2, 0.1f)),
            (11L, "h", Nudge(Axis(0), 3, 0.1f)),
        ]);

        var picks = await Recommender().GetSimilarAsync([1], [10], limit: 10);

        Assert.Equal(["11"], picks.Select(p => p.ProviderId));
    }

    [Fact]
    public async Task Diversity_SwapsANearDuplicateForSomethingElseThatMatches()
    {
        // Pair and PairTwin are all but the same vector; Other is a weaker match but unrelated to
        // both. At diversity 0 the pair takes both slots, which is the homogeneity complaint.
        var seed = Spread(0, 1, 2, 3);
        Add(1, "Seed");
        Add(10, "Pair");
        Add(11, "Pair Twin");
        Add(12, "Other");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", seed),
            (10L, "h", Spread(0, 1, 2)),
            (11L, "h", Nudge(Spread(0, 1, 2), 8, 0.02f)),
            (12L, "h", Blend(Axis(3), Scaled(Axis(0), 0.3f))),
        ]);

        var packed = await Recommender().GetSimilarAsync([1], [], limit: 2);
        var spread = await Recommender().GetSimilarAsync([1], [], limit: 2, diversity: 0.6);

        Assert.Equal(["10", "11"], packed.Select(p => p.ProviderId));
        Assert.Equal(["10", "12"], spread.Select(p => p.ProviderId));
    }

    [Fact]
    public async Task FiltersAreAppliedBeforeTheTopK_SoAFilteredQueryIsNotTruncatedToNothing()
    {
        // Every close match is a manhwa; the one manga is the distant candidate. A filter applied
        // to an already-chosen top-K would leave nothing.
        Add(1, "Seed");
        for (var i = 0; i < 6; i++)
        {
            Add(10 + i, $"Near {i}", type: "manhwa");
        }

        Add(50, "Distant Manga");
        WriteDump();
        var vectors = new List<(long, string, float[])> { (1L, "h", Axis(0)), (50L, "h", Spread(0, 1, 2)) };
        for (var i = 0; i < 6; i++)
        {
            vectors.Add((10 + i, "h", Nudge(Axis(0), 4 + i, 0.05f)));
        }

        Store().UpsertBatch(vectors);

        var picks = await Recommender().GetSimilarAsync(
            [1], [], limit: 3, new RecommendationFilters(Types: ["manga"]));

        Assert.Equal(["50"], picks.Select(p => p.ProviderId));
    }

    [Fact]
    public async Task TheGenreChannelDoesNotGetLouderAsTheSeedSetNarrows()
    {
        // The bug this pins used to be structural: BuildProfileAsync spreads 1/seedCount over each
        // seed's genres, so a genre EVERY seed carries scores 1.0 whether that is one seed or a
        // hundred, and the old raw-sum channel then paid a three-genre candidate ~3.0 — as much as
        // the semantic term pays for a perfect cosine. Feel lost to genre on exactly the requests
        // where feel is all there is: the "More like this" rail and a two-seed Discover.
        //
        // GenreTwin is a poor feel match (~0.45) sharing all three genres and the author; FeelMatch
        // is an excellent one (~0.95) sharing neither. The ordering between them must not depend on
        // how many seeds asked, which is what "the channel is a cosine now" means in practice.
        Add(1, "Seed", genres: """["Action","Drama","Fantasy"]""");
        Add(2, "Second Seed", genres: """["Action","Drama","Fantasy"]""");
        Add(3, "Third Seed", genres: """["Action","Drama","Fantasy"]""");
        Add(10, "Genre Twin", genres: """["Action","Drama","Fantasy"]""");
        Add(11, "Feel Match", genres: """["Sports"]""", authors: """["Someone Else"]""");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (2L, "h", Nudge(Axis(0), 6, 0.05f)),
            (3L, "h", Nudge(Axis(0), 7, 0.05f)),
            (10L, "h", Spread(0, 1, 2, 3, 4)),
            (11L, "h", Nudge(Axis(0), 5, 0.33f)),
        ]);

        // The other two seeds stay excluded from the single-seed call, so both requests choose from
        // the identical candidate set and the only thing that differs is how wide the profile is.
        var one = await Recommender().GetSimilarAsync([1], [2, 3], limit: 2);
        var three = await Recommender().GetSimilarAsync([1, 2, 3], [], limit: 2);

        Assert.Equal(one.Select(p => p.ProviderId), three.Select(p => p.ProviderId));
    }

    [Fact]
    public async Task APerfectGenreMatchCannotOutpayAPerfectFeelMatch()
    {
        // The ceiling the normalization buys. A candidate sharing the seed's entire genre list
        // scores 1.0 on that channel and no more, so with Genre at 1.0 and Semantic at 3.0 genre is
        // a tiebreak between comparable matches rather than a second ranking that overrides the
        // first. Author is deliberately held equal here: it is a flat 0.75 either way, and lowering
        // it measured worse, so it is not part of what this asserts.
        Add(1, "Seed", genres: """["Action","Drama","Fantasy"]""");
        Add(10, "Genre Twin", genres: """["Action","Drama","Fantasy"]""");
        Add(11, "Feel Match", genres: """["Sports"]""");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            // Far enough away that the ~1.0 of genre it collects cannot close the semantic gap.
            (10L, "h", Spread(0, 1, 2, 3, 4, 5, 6, 7)),
            (11L, "h", Nudge(Axis(0), 5, 0.10f)),
        ]);

        var picks = await Recommender().GetSimilarAsync([1], [], limit: 2);

        Assert.Equal(["11", "10"], picks.Select(p => p.ProviderId));
    }

    [Fact]
    public async Task SeedWeightsReachTheGenreProfile_NotJustTheCentroid()
    {
        // Rating and reading history used to steer only which query vectors got built. Genre and Tag
        // carry 2.5 of the hybrid score's ~7 points between them, so half the ranking was blind to
        // the taste the rest of it was weighted by.
        //
        // Two seeds with disjoint genres, sitting on the same axis so the centroid is the same
        // whichever one is favoured and the semantic channel cannot be what moves the answer. The
        // candidates share one genre each; whichever seed is weighted up should bring its own.
        Add(1, "Sports Seed", genres: """["Sports"]""", authors: """["A"]""");
        Add(2, "Horror Seed", genres: """["Horror"]""", authors: """["B"]""");
        Add(10, "Sports Candidate", genres: """["Sports"]""", authors: """["C"]""");
        Add(11, "Horror Candidate", genres: """["Horror"]""", authors: """["D"]""");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (2L, "h", Axis(0)),
            (10L, "h", Nudge(Axis(0), 3, 0.20f)),
            (11L, "h", Nudge(Axis(0), 4, 0.20f)),
        ]);

        var favouringSports = await Recommender().GetSimilarAsync(
            [1, 2], [], limit: 2, seedWeights: new Dictionary<long, double> { [1] = 1.8, [2] = 0.4 });
        var favouringHorror = await Recommender().GetSimilarAsync(
            [1, 2], [], limit: 2, seedWeights: new Dictionary<long, double> { [1] = 0.4, [2] = 1.8 });

        Assert.Equal("10", favouringSports[0].ProviderId);
        Assert.Equal("11", favouringHorror[0].ProviderId);
    }

    [Fact]
    public async Task NoIndexYet_ReturnsNothingSoTheCallerCanFallBack()
    {
        Add(1, "Seed");
        WriteDump();
        Store(); // schema only — no vectors

        Assert.Empty(await Recommender().GetSimilarAsync([1], [], limit: 5));
    }

    [Fact]
    public async Task ACoRecommendedCandidate_OutranksACloserFeelMatch()
    {
        // The point of the whole channel, in one case. Vagabond is not what Berserk's *description*
        // is nearest to, which is exactly why the embeddings rank it below something blander and
        // why readers do not. Closer wins on cosine (~0.86 against ~0.74); the vote graph wins anyway,
        // because the seed's readers overwhelmingly went on to it.
        Add(1, "Seed");
        Add(10, "Closer by feel");
        Add(11, "Co-read");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (10L, "h", Nudge(Axis(0), 2, 0.6f)),
            (11L, "h", Nudge(Axis(0), 3, 0.9f)),
        ]);

        var withoutGraph = await Recommender().GetSimilarAsync([1], [], limit: 5);
        var withGraph = await Recommender(WriteGraph((1, 11, 500))).GetSimilarAsync([1], [], limit: 5);

        Assert.Equal(["10", "11"], withoutGraph.Select(p => p.ProviderId));
        Assert.Equal(["11", "10"], withGraph.Select(p => p.ProviderId));
        // And it says so, since a pick that reads as the weaker match needs explaining.
        Assert.True(withGraph[0].CoRecommended);
        Assert.False(withGraph[1].CoRecommended);
    }

    [Fact]
    public async Task ACallCanSetTheVoteWeight_AndZeroIsTheChannelOff()
    {
        // The series page asks for RecoGraphTuning.SingleSeedWeight; everything else leaves it null.
        // The voted pick sits far enough from the seed that the default coefficient does not lift
        // it past the closer one and the single-seed coefficient does.
        Add(1, "Seed");
        Add(10, "Closer by feel");
        Add(11, "Co-read");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (10L, "h", Nudge(Axis(0), 2, 0.6f)),
            (11L, "h", Nudge(Axis(0), 3, 1.5f)),
        ]);
        var graph = WriteGraph((1, 11, 500));

        var off = await Recommender(graph).GetSimilarAsync([1], [], limit: 5, graphWeight: 0);
        var standard = await Recommender(graph).GetSimilarAsync([1], [], limit: 5);
        var heavier = await Recommender(graph).GetSimilarAsync(
            [1], [], limit: 5, graphWeight: RecoGraphTuning.SingleSeedWeight);

        Assert.Equal(["10", "11"], off.Select(p => p.ProviderId));
        Assert.All(off, p => Assert.False(p.CoRecommended));
        Assert.Equal(["10", "11"], standard.Select(p => p.ProviderId));
        Assert.True(standard[1].CoRecommended);
        Assert.Equal(["11", "10"], heavier.Select(p => p.ProviderId));
        Assert.True(heavier[0].CoRecommended);
    }

    [Fact]
    public async Task TheSameCandidate_IsStillDroppedByAFilter_BecauseInjectionRespectsThePlan()
    {
        // The injection path reads the scan's own negative-infinity sentinel rather than re-testing
        // the filters, so a filter it never learned about must still bind. If this ever fails, the
        // channel has become a way to smuggle rows past RecommendationFilters.
        Add(1, "Seed");
        Add(10, "Co-read", type: "manhwa");
        WriteDump();
        Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Nudge(Axis(0), 3, 0.9f))]);

        var graph = WriteGraph((1, 10, 500));

        Assert.Empty(await Recommender(graph).GetSimilarAsync(
            [1], [], limit: 5, new RecommendationFilters(Types: ["manga"])));

        // Same series, same graph, no filter: proving the emptiness above is the filter's doing and
        // not the candidate quietly failing to qualify for some other reason.
        Assert.Equal(
            ["10"],
            (await Recommender(graph).GetSimilarAsync([1], [], limit: 5)).Select(p => p.ProviderId));
    }

    [Fact]
    public async Task ASeedIsNeverRecommendedBack_EvenWhenTheGraphPairsItWithAnotherSeed()
    {
        Add(1, "Alpha");
        Add(2, "Beta");
        Add(10, "Candidate");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (2L, "h", Axis(1)),
            (10L, "h", Nudge(Axis(0), 2, 0.1f)),
        ]);

        var picks = await Recommender(WriteGraph((1, 2, 900), (1, 10, 40)))
            .GetSimilarAsync([1, 2], [], limit: 5);

        Assert.Equal(["10"], picks.Select(p => p.ProviderId));
    }

    [Fact]
    public async Task AnEdgeUnderTheVoteFloor_IsNotEvidence()
    {
        // One person clicking "recommend" is noise, and the long tail of the real artifact is
        // single-vote pairs — median 2 against a maximum of 6008. Same setup as the reordering test
        // above, but the edge carries one vote, so the order must not move.
        Add(1, "Seed");
        Add(10, "Closer by feel");
        Add(11, "Barely paired");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (10L, "h", Nudge(Axis(0), 2, 0.6f)),
            (11L, "h", Nudge(Axis(0), 3, 0.9f)),
        ]);

        var graph = WriteGraph((1, 11, 1));

        var ignored = await Recommender(graph).GetSimilarAsync([1], [], limit: 5);
        var counted = await Recommender(graph, RecoGraphTuning.Default with { MinVotes = 1 })
            .GetSimilarAsync([1], [], limit: 5);

        Assert.Equal(["10", "11"], ignored.Select(p => p.ProviderId));
        Assert.All(ignored, p => Assert.False(p.CoRecommended));
        Assert.Equal(["11", "10"], counted.Select(p => p.ProviderId));
    }

    [Fact]
    public void Injection_CapsItself_AndTakesTheBestVouchedRowsFirst()
    {
        // Tested directly rather than through GetSimilarAsync: the RRF pool is 200 rows deep, so a
        // fixture would need a bigger catalogue than that before anything is *injected* at all
        // rather than simply pooled, and at that size the assertion stops being about the cap.
        // Row 3 is the sentinel case — it failed the filter plan, so the scan wrote negative
        // infinity and it must not come back however well the graph vouches for it.
        var cosines = new[] { new[] { 0.9f, 0.2f, 0.2f, float.NegativeInfinity, 0.2f, 0.2f } };
        var graph = new Dictionary<int, double>
        {
            [1] = 0.65, [2] = 0.90, [3] = 1.00, [4] = 0.10, [5] = 0.70,
        };

        var open = RecoGraphTuning.Default with { MaxInjected = 10, MinInjectedScore = 0 };
        var capped = SemanticRecommender.InjectGraphCandidates(cosines, [0], graph, open with { MaxInjected = 2 });
        var uncapped = SemanticRecommender.InjectGraphCandidates(cosines, [0], graph, open);
        var corroborated = SemanticRecommender.InjectGraphCandidates(cosines, [0], graph, open with { MinInjectedScore = 0.60 });

        Assert.Equal([2, 5], capped);
        Assert.Equal([1, 2, 4, 5], uncapped.Order());
        // Row 4 is the thin-evidence case the real library surfaced: real, but nowhere near enough
        // to earn a place the cosine ranking never gave it.
        Assert.Equal([1, 2, 5], corroborated.Order());
    }

    [Fact]
    public async Task ASecondDumpEntryForASeed_IsNotRecommendedBackAsItsOwnLookalike()
    {
        // MangaBaka carries genuine duplicates: two active rows for one work, different ids, and
        // merged_with null on both so the dump's own dedupe never fires. Found in production - "A
        // Couple of Cuckoos" is seed 543 and also id 67567, and seeding on it put the copy at rank
        // two labelled "feels like A Couple of Cuckoos".
        Add(1, "A Couple of Cuckoos");
        Add(2, "A Couple of Cuckoos");
        Add(10, "Something Else");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            // Not byte-identical, because a duplicate entry is a separate description of the same
            // work rather than a copy of the row. Excluding it cannot rely on the vectors matching.
            (2L, "h", Nudge(Axis(0), 1, 0.02f)),
            (10L, "h", Nudge(Axis(0), 2, 0.30f)),
        ]);

        var picks = await Recommender().GetSimilarAsync([1], [], limit: 5);

        Assert.DoesNotContain("2", picks.Select(p => p.ProviderId));
        Assert.Contains("10", picks.Select(p => p.ProviderId));
    }

    [Fact]
    public async Task DuplicateExclusion_MatchesOnNormalizedTitle_NotOnTheRawString()
    {
        // Casing and punctuation differences are what SeriesIdentity.NormalizeTitle exists to
        // absorb, and the dump is inconsistent about both. Id 3 differs only in case, which the SQL
        // prefilter catches; nothing here should reach the results but the genuinely different work.
        Add(1, "Blue Box");
        Add(2, "BLUE BOX");
        Add(10, "Blue Period");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (2L, "h", Nudge(Axis(0), 1, 0.02f)),
            (10L, "h", Nudge(Axis(0), 2, 0.30f)),
        ]);

        var picks = await Recommender().GetSimilarAsync([1], [], limit: 5);

        Assert.Equal(["10"], picks.Select(p => p.ProviderId));
    }

    [Fact]
    public async Task StandardizedLabelOnly_RenamesThePicksWithoutReorderingThem()
    {
        // The control's entire claim. It moves which query is credited and nothing else, so the
        // ranking has to come back byte for byte identical to the shipped mode - otherwise the eval
        // cannot separate "naming a seed is worth something" from "the score moved underneath it".
        SpreadFixture();

        var open = RecommenderTuning.Default with
        {
            AttributionMargin = 0, AttributionScale = AttributionScale.Absolute,
        };
        var baseline = await Recommender(tuning: open with
            {
                QueryAttribution = QueryAttribution.RawCosine,
            })
            .GetSimilarAsync([1, 2], [], limit: 12);
        var labelled = await Recommender(
                tuning: open with
                {
                    QueryAttribution = QueryAttribution.StandardizedLabelOnly,
                })
            .GetSimilarAsync([1, 2], [], limit: 12);

        Assert.Equal(baseline.Select(p => p.ProviderId), labelled.Select(p => p.ProviderId));
        // And it is not a no-op: something has to actually get named differently, or the fixture
        // stopped exercising the thing and the equality above is passing for the wrong reason.
        Assert.NotEqual(
            baseline.Select(p => p.BecauseOfTitle), labelled.Select(p => p.BecauseOfTitle));
    }

    [Fact]
    public async Task AttributionMargin_TurnsNamingDown_WithoutTouchingTheRanking()
    {
        // The two halves have to stay separable. The margin decides who may be named and nothing
        // else, so every margin has to return the same rows in the same order - otherwise tuning how
        // often the UI says "feels like X" quietly retunes what the UI shows, and the eval cannot
        // attribute a relevance change to either one.
        SpreadFixture();

        var picks = new List<IReadOnlyList<MangaBakaRecommendation>>();
        foreach (var margin in new[] { 0.0, 0.25, 0.75, 50.0 })
        {
            picks.Add(await Recommender(
                    tuning: RecommenderTuning.Default with
                    {
                        QueryAttribution = QueryAttribution.Standardized,
                        AttributionMargin = margin,
                    })
                .GetSimilarAsync([1, 2], [], limit: 12));
        }

        Assert.All(picks, p => Assert.Equal(
            picks[0].Select(x => x.ProviderId), p.Select(x => x.ProviderId)));

        var named = picks.Select(p => p.Count(x => x.BecauseOfTitle is not null)).ToList();
        // Monotone down, and an unreachable margin names nobody rather than falling back to a
        // best guess. "Nothing here is distinctively like one title" is a real answer.
        Assert.Equal(named.OrderByDescending(n => n), named);
        Assert.True(named[0] > named[^1], $"margin did not reduce naming: [{string.Join(", ", named)}]");
        Assert.Equal(0, named[^1]);
    }

    [Fact]
    public async Task TheDistinctWeight_PutsMoreNameableRowsOnThePage()
    {
        // The ranking half. At a fixed margin - so the bar for naming is held still - paying for
        // distinctiveness in the score has to surface more rows that clear it. This is the knob for
        // "show more of these" as opposed to "call more of them that".
        CrowdedFixture();

        // Margin 0, so "named" is exactly "some seed explains this better than the library does"
        // and the count is measuring the ranking rather than the gate.
        var tuning = RecommenderTuning.Default with
        {
            AttributionMargin = 0, AttributionScale = AttributionScale.Absolute,
        };

        async Task<int> NamedInTopTen(double distinct) =>
            (await Recommender(tuning: tuning).GetSimilarAsync(
                [1, 2], [], limit: 10, weights: new EmbeddingMath.Weights(Distinct: distinct)))
            .Count(p => p.BecauseOfTitle is not null);

        var flat = await NamedInTopTen(0);
        var boosted = await NamedInTopTen(3.0);

        Assert.True(
            boosted > flat,
            $"paying for distinctiveness should surface more single-seed rows: {flat} -> {boosted}");
    }

    [Fact]
    public async Task ASingleSeed_NamesNothing_HoweverLowTheMarginGoes()
    {
        // A single-seed request is centroid only - the centroid of one vector is that vector, so
        // BuildQueries drops the duplicate per-seed query. There is then no seed query to compare
        // against the centroid, and "feels like the series you are looking at" is not an
        // explanation. The margin must not be able to talk the recommender into printing it.
        SpreadFixture();

        var picks = await Recommender(
                tuning: RecommenderTuning.Default with
                {
                    QueryAttribution = QueryAttribution.Standardized,
                    AttributionMargin = -100,
                })
            .GetSimilarAsync([1], [], limit: 8);

        Assert.NotEmpty(picks);
        Assert.All(picks, p => Assert.Null(p.BecauseOfTitle));
    }

    [Fact]
    public async Task TheMarginGatesRawCosineToo_InItsOwnUnits()
    {
        // The margin is not a standardization feature. Under RawCosine it is a cosine difference
        // rather than a count of standard deviations, so the numbers that mean anything are far
        // smaller - which is the trap the tuning doc warns about, and worth a test rather than only
        // a comment.
        SpreadFixture();

        async Task<int> Named(double margin) =>
            (await Recommender(
                    tuning: RecommenderTuning.Default with
                    {
                        QueryAttribution = QueryAttribution.RawCosine,
                        AttributionMargin = margin,
                        AttributionScale = AttributionScale.Absolute,
                    })
                .GetSimilarAsync([1, 2], [], limit: 14)).Count(p => p.BecauseOfTitle is not null);

        var open = await Named(0);
        var gated = await Named(0.08);
        var shut = await Named(1);

        Assert.True(open > 0, "RawCosine at margin 0 should still name whatever beat the centroid");
        Assert.True(gated < open, $"a 0.08 cosine margin should gate something: {gated} vs {open}");
        Assert.True(gated > 0, "and should not gate everything - that is what margin 1 is for");
        // A margin of 1 is unreachable in cosine units and shuts naming off entirely, where under
        // Standardized 1 is a mild setting that still names most rows. Same number, different
        // question, which is why the tuning doc says a margin does not carry across modes.
        Assert.Equal(0, shut);
    }

    [Fact]
    public async Task TheDistinctWeight_NeverPenalisesARowNoSeedStandsBehind()
    {
        // Same contract the graph channel has: a bonus, never a gate. Distinctiveness is clamped at
        // zero, so a row the library as a whole explains better than any single seed does has to
        // score exactly where it scored before the weight existed. Otherwise turning the knob up
        // does not surface distinctive rows, it buries generic ones, and those are different
        // changes with different failure modes.
        SpreadFixture();

        // Margin 0 on purpose. The clamp applies to rows no seed beats the centroid on at all, and
        // at any higher margin "unattributed" is a wider set than that - a row can be distinctive
        // enough to earn the bonus and still not distinctive enough to claim a title, and it is
        // supposed to move. At margin 0 the two sets coincide, which is what makes this exact.
        // RawCosine because standardizing three channels leaves a seed ahead of the centroid on
        // nearly every row, so the clamped set is empty there and the assertion would be vacuous.
        // Absolute because the equivalence this rests on - unattributed exactly when the clamp bit -
        // only holds when the bar is the raw zero rather than a position in the pool's spread.
        var tuning = RecommenderTuning.Default with
        {
            QueryAttribution = QueryAttribution.RawCosine,
            AttributionMargin = 0,
            AttributionScale = AttributionScale.Absolute,
        };

        var flat = await Recommender(tuning: tuning).GetSimilarAsync(
            [1, 2], [], limit: 14, weights: new EmbeddingMath.Weights());
        var boosted = await Recommender(tuning: tuning).GetSimilarAsync(
            [1, 2], [], limit: 14, weights: new EmbeddingMath.Weights(Distinct: 3.0));

        // Every row still comes back; the weight reorders, it does not exclude.
        Assert.Equal(
            flat.Select(p => p.ProviderId).Order(),
            boosted.Select(p => p.ProviderId).Order());

        var clamped = (IReadOnlyList<MangaBakaRecommendation> picks) => picks
            .Where(p => p.BecauseOfTitle is null).Select(p => p.ProviderId).ToList();
        Assert.NotEmpty(clamped(flat));
        Assert.Equal(clamped(flat), clamped(boosted));
    }

    [Fact]
    public async Task TheDistinctWeight_DoesNotChangeWhoMayBeNamed()
    {
        // The two knobs have to stay orthogonal in both directions. The margin does not reorder
        // (pinned above) and the weight does not re-gate: a row either clears the bar or it does
        // not, and how heavily the score paid for distinctiveness is beside that question. Without
        // this, sweeping wdistinct silently moves the naming rate through two mechanisms at once and
        // the calibration in the eval means nothing.
        SpreadFixture();

        var tuning = RecommenderTuning.Default with
        {
            QueryAttribution = QueryAttribution.Standardized,
            AttributionMargin = 0.75,
        };

        var flat = await Recommender(tuning: tuning).GetSimilarAsync(
            [1, 2], [], limit: 14, weights: new EmbeddingMath.Weights());
        var boosted = await Recommender(tuning: tuning).GetSimilarAsync(
            [1, 2], [], limit: 14, weights: new EmbeddingMath.Weights(Distinct: 3.0));

        Dictionary<string, string?> Naming(IReadOnlyList<MangaBakaRecommendation> picks) =>
            picks.ToDictionary(p => p.ProviderId, p => p.BecauseOfTitle);

        Assert.Equal(Naming(flat), Naming(boosted));
    }

    /// <summary>
    /// Thirty rows hugging the seed centroid and ten sitting on one seed, which is the shape that
    /// makes the ranking question visible: the centroid-huggers are the more similar rows on any
    /// single cosine, so they take the whole top of the page by default and the single-seed rows sit
    /// below the cut until distinctiveness is worth paying for. <see cref="SpreadFixture"/> is too
    /// small to show this - at fourteen rows a top-ten is most of the catalogue and there is nothing
    /// for a reordering to promote.
    /// </summary>
    private void CrowdedFixture()
    {
        Add(1, "Seed A");
        Add(2, "Seed B");
        var vectors = new List<(long, string, float[])>
        {
            (1L, "h", Spread(0, 1, 2)),
            (2L, "h", Spread(0, 1, 3)),
        };

        for (var i = 0; i < 30; i++)
        {
            Add(100 + i, $"Generic {i}");
            vectors.Add((100L + i, "h", Nudge(Spread(0, 1, 2, 3), 4 + (i % 8), 0.02f + (i * 0.002f))));
        }

        for (var i = 0; i < 10; i++)
        {
            Add(200 + i, $"Distinctive {i}");
            vectors.Add((200L + i, "h", Nudge(Spread(0, 1, 2), 10 + (i % 6), 0.50f + (i * 0.02f))));
        }

        WriteDump();
        Store().UpsertBatch(vectors);
    }

    /// <summary>
    /// Two seeds, eight rows that sit near their centroid and six that sit on top of one seed. The
    /// split is the point. The generic rows are the more similar ones on any single number, so they
    /// take the ranking by default and the distinctive ones only surface if something pays for
    /// distinctiveness - which is exactly the arrangement the two knobs are for, and a fixture where
    /// every candidate is equally close to everything could not tell a naming rule from a coin toss.
    /// </summary>
    private void SpreadFixture()
    {
        Add(1, "Seed A");
        Add(2, "Seed B");
        var vectors = new List<(long, string, float[])>
        {
            (1L, "h", Spread(0, 1, 2)),
            (2L, "h", Spread(0, 1, 3)),
        };

        for (var i = 0; i < 8; i++)
        {
            Add(10 + i, $"Generic {i}");
            vectors.Add((10L + i, "h", Nudge(Spread(0, 1, 2, 3), 4 + i, 0.05f + (i * 0.01f))));
        }

        for (var i = 0; i < 6; i++)
        {
            Add(20 + i, $"Distinctive {i}");
            vectors.Add((20L + i, "h", Nudge(Spread(0, 1, 2), 10 + i, 0.15f + (i * 0.18f))));
        }

        WriteDump();
        Store().UpsertBatch(vectors);
    }
}

public class SemanticRecommenderChannelTests : SemanticRecommenderTestBase
{
    [Fact]
    public async Task ACandidateWithNoEdges_ScoresIdenticallyWhetherOrNotAGraphIsInstalled()
    {
        // The channel is a bonus, never a gate: three quarters of the catalogue has no edge at all,
        // and those series must rank exactly where they ranked before this existed.
        Add(1, "Seed");
        Add(10, "Unpaired A");
        Add(11, "Unpaired B");
        Add(12, "Paired elsewhere");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (10L, "h", Nudge(Axis(0), 2, 0.10f)),
            (11L, "h", Nudge(Axis(0), 3, 0.12f)),
            (12L, "h", Nudge(Axis(0), 4, 0.14f)),
        ]);

        var without = await Recommender().GetSimilarAsync([1], [], limit: 5);
        // An edge between two candidates, touching no seed, so nothing here should move.
        var with = await Recommender(WriteGraph((11, 12, 800))).GetSimilarAsync([1], [], limit: 5);

        Assert.Equal(without.Select(p => p.ProviderId), with.Select(p => p.ProviderId));
        Assert.All(with, p => Assert.False(p.CoRecommended));
    }

    [Fact]
    public async Task TheEaseChannel_ChangesNothing_WithoutATable_AtWeightZero_OrSwitchedOffPerCall()
    {
        Add(1, "Seed");
        Add(2, "Second seed");
        Add(10, "Closer by feel");
        Add(11, "Weighted by EASE");
        Add(12, "Weighted down by EASE");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (2L, "h", Nudge(Axis(0), 1, 0.2f)),
            (10L, "h", Nudge(Axis(0), 2, 0.5f)),
            (11L, "h", Nudge(Axis(0), 3, 0.7f)),
            (12L, "h", Nudge(Axis(0), 4, 0.6f)),
        ]);
        var table = WriteEase((1, 11, 0.08f), (2, 11, 0.02f), (1, 12, -0.05f));
        static string Json(IReadOnlyList<MangaBakaRecommendation> picks) => System.Text.Json.JsonSerializer.Serialize(picks);

        var baseline = Json(await Recommender().GetSimilarAsync([1, 2], [], limit: 5));
        var absent = Json(await Recommender(
                easePath: Path.Combine(_dir, "absent-ease.db"), easeTuning: EaseTuning.Default with { Weight = 2 })
            .GetSimilarAsync([1, 2], [], limit: 5));
        var zeroWeight = Json(await Recommender(easePath: table, easeTuning: EaseTuning.Default with { Weight = 0 })
            .GetSimilarAsync([1, 2], [], limit: 5));
        var switchedOff = Json(await Recommender(easePath: table).GetSimilarAsync([1, 2], [], limit: 5, ease: false));

        Assert.Equal(baseline, absent);
        Assert.Equal(baseline, zeroWeight);
        Assert.Equal(baseline, switchedOff);
    }

    [Fact]
    public async Task TheEaseChannel_RunsAtTheShippedWeight_AndExplainsItsPickWithTheSeedThatPushedIt()
    {
        Add(1, "Seed");
        Add(2, "Other seed");
        Add(10, "Closer by feel");
        Add(11, "Weighted by EASE");
        Add(12, "Weighted down by EASE");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (2L, "h", Nudge(Axis(0), 1, 0.2f)),
            (10L, "h", Nudge(Axis(0), 2, 0.5f)),
            (11L, "h", Nudge(Axis(0), 3, 0.7f)),
            (12L, "h", Nudge(Axis(0), 4, 0.3f)),
        ]);
        var table = WriteEase((1, 11, 0.02f), (2, 11, 0.08f), (1, 12, -0.08f));

        var off = await Recommender().GetSimilarAsync([1, 2], [], limit: 5);
        var on = await Recommender(easePath: table).GetSimilarAsync([1, 2], [], limit: 5);

        Assert.NotEqual(off.Select(p => p.ProviderId), on.Select(p => p.ProviderId));
        Assert.Equal("11", on[0].ProviderId);
        var pick = on[0];
        Assert.True(pick.CoRead);
        Assert.Equal("Other seed", pick.CoReadWithTitle);
        Assert.Equal("2", pick.CoReadWithId);
        // Seed 1 carries 20% of the pick, under RecommenderTuning.MinReasonShare, so the reason cap
        // has no weaker seed to fall back on.
        Assert.Equal(["2"], pick.CoReadSeeds!.Select(s => s.Id));
        Assert.False(on.Single(p => p.ProviderId == "12").CoRead);
    }

    [Fact]
    public async Task TheWholeShelfBlend_WeighsTheReaderTableMoreThanChosenSeedsDo()
    {
        Add(1, "Seed");
        Add(2, "Other seed");
        Add(10, "Closer by feel");
        Add(11, "Weighted by EASE");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (2L, "h", Nudge(Axis(0), 1, 0.2f)),
            (10L, "h", Axis(0)),
            (11L, "h", Nudge(Axis(0), 3, 1.5f)),
        ]);
        var table = WriteEase((1, 10, 0.02f), (2, 11, 0.05f));
        var shelf = EmbeddingMath.Weights.PersonalShelf;

        async Task<IEnumerable<string>> Rank(EmbeddingMath.Weights? weights, string? easePath, EaseTuning? tuning = null) =>
            (await Recommender(easePath: easePath, easeTuning: tuning).GetSimilarAsync([1, 2], [], limit: 5, weights: weights))
                .Select(p => p.ProviderId);

        Assert.Equal(["10", "11"], await Rank(null, table));
        Assert.Equal(["10", "11"], await Rank(shelf with { Ease = 0 }, table));
        Assert.Equal(["11", "10"], await Rank(shelf, table));
        // Without the table, or with the channel switched off, the coefficient does nothing.
        Assert.Equal(["10", "11"], await Rank(shelf, null));
        Assert.Equal(["10", "11"], await Rank(shelf, table, EaseTuning.Default with { Weight = 0 }));
    }

    /// <summary>Title 10 reads like the seeds, 11 is what the reader table's weights point at, 12 its factors.</summary>
    private string RowCase(bool factors)
    {
        Add(1, "Seed");
        Add(2, "Other seed");
        Add(10, "Closer by feel");
        Add(11, "Weighted by EASE");
        Add(12, "Close in the factors");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (2L, "h", Nudge(Axis(0), 1, 0.2f)),
            (10L, "h", Axis(0)),
            (11L, "h", Nudge(Axis(0), 3, 1.5f)),
            (12L, "h", Nudge(Axis(0), 4, 1.5f)),
        ]);
        var table = WriteEase((1, 10, 0.02f), (2, 11, 0.05f), (2, 12, 0.03f));
        if (factors)
        {
            WriteFactors(table, (1, 1f), (2, 1f), (10, 0.1f), (11, 0.5f), (12, 1f));
        }

        return table;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARowTheAppSeeds_WeighsTheReaderTableMore_OnlyWithFactors(bool factors)
    {
        var table = RowCase(factors);

        async Task<string> First(EmbeddingMath.Weights weights) =>
            (await Recommender(easePath: table, pageFrequency: OtherPages)
                .GetSimilarAsync([1, 2], [], limit: 5, weights: weights, common: true))[0].ProviderId;

        Assert.Equal("10", await First(EmbeddingMath.Weights.ChosenSeeds));
        Assert.Equal(factors ? "12" : "10", await First(EmbeddingMath.Weights.RecentRow));
        Assert.Equal(factors ? "12" : "10", await First(EmbeddingMath.Weights.PersonalShelfRow));
    }

    [Fact]
    public async Task ARequest_TakesItsOwnFactorShare()
    {
        var table = RowCase(factors: true);

        async Task<string> First(double share, double tuned = 0.05) =>
            (await Recommender(easePath: table, easeTuning: EaseTuning.Default with { FactorShare = tuned }, pageFrequency: OtherPages)
                .GetSimilarAsync(
                    [1, 2], [], limit: 5, weights: EmbeddingMath.Weights.RecentRow with { FactorShare = share }, common: true))[0].ProviderId;

        Assert.Equal("11", await First(0));
        Assert.Equal("12", await First(EaseTuning.RowFactorShare));
        // 0 in the tuning switches the factors off for every request.
        Assert.Equal("10", await First(EaseTuning.RowFactorShare, tuned: 0));
    }

    [Fact]
    public async Task ARowTheAppSeeds_PaysMoreForATitleOnManyPages()
    {
        var table = RowCase(factors: true);
        var pages = PageFrequency.From(new Dictionary<long, double> { [12] = 0.1 });

        async Task<string> First(EmbeddingMath.Weights weights) =>
            (await Recommender(easePath: table, pageFrequency: pages)
                .GetSimilarAsync([1, 2], [], limit: 5, weights: weights, common: true))[0].ProviderId;

        var row = EmbeddingMath.Weights.RecentRow;
        Assert.Equal("12", await First(row with { CommonWithFactors = 0 }));
        Assert.NotEqual("12", await First(row));
    }

    /// <summary>A page-share table that knows no title of <see cref="RowCase"/>.</summary>
    private static PageFrequency OtherPages => PageFrequency.From(new Dictionary<long, double> { [99] = 0.1 });

    [Theory]
    [InlineData(true, true, 0, true)]
    // The table has no factors: weight 1 and page-share weight 4, as for seeds picked by hand.
    [InlineData(false, true, 0, false)]
    // It knows two of nine seeds, under the quarter the factors need.
    [InlineData(true, true, 7, false)]
    // No page-share table, or its switch is off.
    [InlineData(true, false, 0, false)]
    [InlineData(true, null, 0, false)]
    public async Task ARowTheAppSeeds_ScoresLikeChosenSeeds_UnlessFactorsAndAPageShareTableTakePart(
        bool factors, bool? pageShare, int unknownSeeds, bool raised)
    {
        long[] seeds = [1, 2, .. Enumerable.Range(5_000, unknownSeeds).Select(i => (long)i)];
        await AssertRow(RowCase(factors), seeds, pageShare, raised);
    }

    [Theory]
    // One known title of four is a quarter of the shelf, and still only one title.
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ARowTheAppSeeds_NeedsTwoSeedsTheTableKnows(bool secondKnown, bool raised)
    {
        await AssertRow(RowCase(factors: true), [secondKnown ? 1 : 5_000, 2, 5_001, 5_002], pageShare: true, raised);
    }

    /// <summary>
    /// Compares a row's scores with those of the same seeds picked by hand.
    /// <paramref name="pageShare"/>: true with a table, false with none installed, null with the switch off.
    /// </summary>
    private async Task AssertRow(string table, long[] seeds, bool? pageShare, bool raised)
    {
        var pages = pageShare == false ? null : PageFrequency.From(new Dictionary<long, double> { [10] = 0.02, [12] = 0.1 });

        async Task<List<(long, double, double)>> Scores(EmbeddingMath.Weights weights)
        {
            var features = new List<EmbeddingMath.CandidateFeatures>();
            await Recommender(easePath: table, pageFrequency: pages).GetSimilarPoolAsync(
                seeds, [1, 2], limit: 5, depth: 5, weights: weights, common: pageShare is not null, features: features);
            return [.. features.OrderBy(f => f.Id).Select(f => (f.Id, f.Score, f.PageShareTerm))];
        }

        var chosen = await Scores(EmbeddingMath.Weights.ChosenSeeds);
        var row = await Scores(EmbeddingMath.Weights.RecentRow);
        Assert.Equal([10L, 11L, 12L], chosen.Select(s => s.Item1));
        if (raised)
        {
            Assert.NotEqual(chosen, row);
        }
        else
        {
            Assert.Equal(chosen, row);
        }
    }

    [Fact]
    public async Task OneKnownTitle_DoesNotDecideThePageOfAThousandUnknownOnes()
    {
        var seeds = Enumerable.Range(1_000, 1_000).Select(i => (long)i).ToArray();
        foreach (var id in seeds)
        {
            Add(id, $"Seed {id}");
        }

        Add(10, "Closer by feel");
        Add(11, "Weighted by EASE");
        WriteDump();
        Store().UpsertBatch([
            .. seeds.Select(id => (id, "h", Axis(0))),
            (10L, "h", Axis(0)),
            (11L, "h", Nudge(Axis(0), 3, 1.5f)),
        ]);
        var table = WriteEase((seeds[0], 11, 0.05f));

        async Task<string> Top(EaseTuning tuning) =>
            (await Recommender(easePath: table, easeTuning: tuning)
                .GetSimilarAsync(seeds, [], limit: 5, weights: EmbeddingMath.Weights.PersonalShelf))[0].ProviderId;

        Assert.Equal("11", await Top(EaseTuning.Default with { FullCoverage = 0 }));
        Assert.Equal("10", await Top(EaseTuning.Default));
    }

    [Fact]
    public async Task AWholeShelfPage_TakesTheHigherEaseWeight_OnlyWhenTheFactorsTookPart()
    {
        Add(1, "Seed");
        Add(2, "Other seed");
        Add(10, "Closer by feel");
        Add(11, "Weighted by EASE");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (2L, "h", Axis(0)),
            (10L, "h", Axis(0)),
            (11L, "h", Nudge(Axis(0), 3, 3f)),
        ]);
        var table = WriteEase((1, 10, 0.08f), (1, 11, 0.1f));
        WriteFactors(table, (1, 1, 1), (2, 1, 1), (10, 0.5f, 0.5f), (11, 1, 1));

        async Task<string> Top(EmbeddingMath.Weights weights, double share = 0.65) =>
            (await Recommender(easePath: table, easeTuning: EaseTuning.Default with { FactorShare = share })
                .GetSimilarAsync([1, 2], [], limit: 5, weights: weights))[0].ProviderId;

        var shelf = EmbeddingMath.Weights.PersonalShelf;
        Assert.Equal("11", await Top(shelf));
        Assert.Equal("10", await Top(shelf with { EaseWithFactors = shelf.Ease }));
        Assert.Equal("10", await Top(shelf, share: 0));
        Assert.Equal("11", await Top(shelf with { Ease = shelf.EaseWithFactors }, share: 0));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(10, false)]
    public async Task APoolDump_CountsATitleWithOnlyAVector_WhereTheFactorsTookPart(int unknownSeeds, bool expected)
    {
        Add(1, "Seed");
        Add(10, "In the weights");
        Add(11, "Only a vector");
        WriteDump();
        Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Axis(0)), (11L, "h", Axis(0))]);
        var table = WriteEase((1, 10, 0.05f));
        WriteFactors(table, (1, 1, 1), (10, 1, 1), (11, 1, 1));
        var features = new List<EmbeddingMath.CandidateFeatures>();

        await Recommender(easePath: table, easeTuning: EaseTuning.Default with { MinSeeds = 1 }).GetSimilarPoolAsync(
            [1, .. Enumerable.Range(5_000, unknownSeeds).Select(i => (long)i)], [], limit: 5, depth: 5, ease: true, features: features);

        Assert.True((features.Single(f => f.Id == 10).AvailabilityFlags & EmbeddingMath.AvailEase) != 0);
        Assert.Equal(expected, (features.Single(f => f.Id == 11).AvailabilityFlags & EmbeddingMath.AvailEase) != 0);
    }

    [Fact]
    public async Task TheEaseChannel_NamesNoSeed_WhenNoSeedCarriesEnoughOfThePick()
    {
        Add(1, "Seed");
        Add(2, "Other seed");
        Add(11, "Weighted by EASE");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (2L, "h", Nudge(Axis(0), 1, 0.2f)),
            (11L, "h", Nudge(Axis(0), 3, 0.7f)),
        ]);
        var table = WriteEase((1, 11, 0.05f), (2, 11, 0.05f));

        var picks = await Recommender(easePath: table, tuning: RecommenderTuning.Default with { MinReasonShare = 0.6 })
            .GetSimilarAsync([1, 2], [], limit: 5);

        var pick = picks.Single(p => p.ProviderId == "11");
        Assert.True(pick.CoRead);
        Assert.Null(pick.CoReadWithTitle);
        Assert.Null(pick.CoReadWithId);
    }

    [Fact]
    public async Task TheEaseChannel_ReordersByTheTablesSignedWeights_WhenSwitchedOn()
    {
        Add(1, "Seed");
        Add(10, "Closer by feel");
        Add(11, "Weighted by EASE");
        Add(12, "Weighted down by EASE");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (10L, "h", Nudge(Axis(0), 2, 0.5f)),
            (11L, "h", Nudge(Axis(0), 3, 0.7f)),
            (12L, "h", Nudge(Axis(0), 4, 0.3f)),
        ]);
        var table = WriteEase((1, 11, 0.08f), (1, 12, -0.08f));

        var off = await Recommender().GetSimilarAsync([1], [], limit: 5);
        var on = await Recommender(easePath: table, easeTuning: EaseTuning.Default with { Weight = 2, MinSeeds = 1 })
            .GetSimilarAsync([1], [], limit: 5);
        var shipped = await Recommender(easePath: table).GetSimilarAsync([1], [], limit: 5);

        Assert.Equal(["12", "10", "11"], off.Select(p => p.ProviderId));
        Assert.Equal(["11", "10", "12"], on.Select(p => p.ProviderId));
        // One seed is under the shipped MinSeeds, so the table stays out of it.
        Assert.Equal(off.Select(p => p.ProviderId), shipped.Select(p => p.ProviderId));
        Assert.DoesNotContain(shipped, p => p.CoRead);
    }

    [Fact]
    public async Task MatchedTags_hide_per_series_spoilers_even_when_vocabulary_marks_them_safe()
    {
        Add(1, "Seed");
        Add(2, "Spoiler here");
        Add(3, "Safe here");
        WriteDump();
        var store = Store();
        store.UpsertBatch([(1L, "h", Axis(0)), (2L, "h", Axis(0)), (3L, "h", Axis(0))]);
        store.UpsertVocab(new Dictionary<int, TagInfo>
        {
            [1] = new("Amnesia", 1, false),
            [2] = new("Pirates", 1, false),
        });
        var tags = TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]);
        store.UpsertTagsBatch([(1L, tags), (2L, tags), (3L, tags)]);
        using (var conn = new SqliteConnection($"Data Source={_dumpPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE series SET tags_v2 = '[{"name":"amnesia","is_spoiler":true}]' WHERE id = 2;
                """;
            cmd.ExecuteNonQuery();
        }
        var picks = await Recommender().GetSimilarAsync([1], [], 5);
        Assert.Equal(["Pirates"], picks.Single(p => p.ProviderId == "2").MatchedTags);
        Assert.Contains("Amnesia", picks.Single(p => p.ProviderId == "3").MatchedTags);
    }
}

public class SemanticRecommenderAvoidTests : SemanticRecommenderTestBase
{
    /// <summary>
    /// A recommender over this fixture's dump and vector store. <paramref name="graphPath"/> defaults
    /// to a file that does not exist, which is the shipping default state: no artifact installed, so
    /// the co-recommendation channel contributes nothing and every pre-existing assertion here is
    /// still testing the behaviour it was written for.
    /// </summary>
    [Fact]
    public async Task ACandidateThatLooksLikeAnAvoidedTitle_RanksBelowOneThatDoesNot()
    {
        // Ten is the better match on feel, so it leads by default. It is also a near-clone of a
        // title the reader said they wanted less of, which is the whole complaint the channel
        // answers: the flip is the measurement, not the absolute scores.
        //
        // Pinned to the Semantic blend, which is v1. It is the row the measurement reproduces, and
        // pinning it here proves the harness did not move underneath that comparison: this fixture
        // carries no tags at all, so the shipped Product blend correctly penalizes nothing.
        Add(1, "Seed");
        Add(10, "Close to the seed and to the dislike");
        Add(11, "Close to the seed only");
        WriteDump();
        var resented = Nudge(Axis(0), 2, 0.30f);
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (10L, "h", resented),
            (11L, "h", Nudge(Axis(0), 3, 0.34f)),
            // Only in the embedding store, never in the dump: an avoided title is usually not a
            // candidate and does not have to be one.
            (900L, "h", resented),
        ]);

        var penalizing = new EmbeddingMath.Weights(Avoid: 6.0);
        // Pinned to None as well as to Semantic. The shipped neutralization is Relative, and this
        // fixture's near-clone of the dislike is also the reader's best match, which is the case
        // Relative is built to cancel. The v1 numbers are what this test is for.
        var semantic = RecommenderTuning.Default with
        {
            AvoidBlend = AvoidBlend.Semantic,
            AvoidNeutralize = AvoidNeutralize.None,
        };
        var baseline = await Recommender(tuning: semantic).GetSimilarAsync(
            [1], [], limit: 10, weights: penalizing);
        var avoided = await Recommender(tuning: semantic).GetSimilarAsync(
            [1], [], limit: 10, avoidWeights: new Dictionary<long, double> { [900] = 1.0 },
            weights: penalizing);

        Assert.Equal(["10", "11"], baseline.Select(p => p.ProviderId));
        Assert.Equal(["11", "10"], avoided.Select(p => p.ProviderId));

        // The same fixture under the shipped blend: no tags anywhere means no contrast, so the
        // agreement the penalty needs is absent and nothing moves.
        var product = await Recommender().GetSimilarAsync(
            [1], [], limit: 10, avoidWeights: new Dictionary<long, double> { [900] = 1.0 },
            weights: penalizing);
        Assert.Equal(["10", "11"], product.Select(p => p.ProviderId));
    }

    /// <summary>
    /// The harem-lover case, which is the failure a tag-only penalty has and the reason the tag side
    /// is contrastive. Two avoided titles carry nothing the seed does not also carry, so however
    /// close a candidate sits to them there is no contrast to penalize it on.
    /// </summary>
    [Fact]
    public async Task ProductBlend_DoesNotPenalizeACloneThatSharesNoContrastiveTag()
    {
        Add(1, "Seed");
        Add(10, "Close to the seed and to the dislikes");
        Add(11, "Close to the seed only");
        WriteDump();
        var resented = Nudge(Axis(0), 2, 0.30f);
        var store = Store();
        store.UpsertBatch([
            (1L, "h", Axis(0)),
            (10L, "h", resented),
            (11L, "h", Nudge(Axis(0), 3, 0.34f)),
            (900L, "h", resented),
            (901L, "h", resented),
        ]);
        store.UpsertVocab(new Dictionary<int, TagInfo>
        {
            [1] = new("Harem", 1, false, "Themes"),
        });
        // Every title in play, avoided and kept, is a harem title. The reader reads the genre.
        var harem = TagMath.Pack([(1, TagMath.Core)]);
        store.UpsertTagsBatch([(1L, harem), (10L, harem), (11L, harem), (900L, harem), (901L, harem)]);

        var penalizing = new EmbeddingMath.Weights(Avoid: 6.0);
        var avoidWeights = new Dictionary<long, double> { [900] = 1.0, [901] = 1.0 };
        var baseline = await Recommender().GetSimilarAsync([1], [], limit: 10, weights: penalizing);
        var avoided = await Recommender().GetSimilarAsync(
            [1], [], limit: 10, avoidWeights: avoidWeights, weights: penalizing);

        Assert.Equal(baseline.Select(p => p.ProviderId), avoided.Select(p => p.ProviderId));

        // The Semantic blend is what v1 did here, and it demotes the harem title the reader would
        // have liked. That difference is the whole change.
        var v1 = await Recommender(
                tuning: RecommenderTuning.Default with
                {
                    AvoidBlend = AvoidBlend.Semantic,
                    AvoidNeutralize = AvoidNeutralize.None,
                })
            .GetSimilarAsync([1], [], limit: 10, avoidWeights: avoidWeights, weights: penalizing);
        Assert.Equal(["11", "10"], v1.Select(p => p.ProviderId));
    }

    [Fact]
    public async Task ProductBlend_PenalizesACloneThatDoesCarryAContrastiveTag()
    {
        Add(1, "Seed");
        Add(10, "Close to the seed and to the dislikes");
        Add(11, "Close to the seed only");
        WriteDump();
        var resented = Nudge(Axis(0), 2, 0.30f);
        var store = Store();
        store.UpsertBatch([
            (1L, "h", Axis(0)),
            (10L, "h", resented),
            (11L, "h", Nudge(Axis(0), 3, 0.34f)),
            (900L, "h", resented),
            (901L, "h", resented),
        ]);
        store.UpsertVocab(new Dictionary<int, TagInfo>
        {
            [1] = new("Harem", 1, false, "Themes"),
            [2] = new("Tournament", 1, false, "Themes"),
            [3] = new("Drama", 1, false, "Themes"),
        });
        // Both candidates carry the seed tag plus one the seed does not, so their tag cosines to
        // the profile are identical and the baseline order is the semantic one. The difference is
        // which second tag: Tournament is on both dislikes, Drama is on neither.
        store.UpsertTagsBatch([
            (1L, TagMath.Pack([(1, TagMath.Core)])),
            (10L, TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])),
            (11L, TagMath.Pack([(1, TagMath.Core), (3, TagMath.Core)])),
            (900L, TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])),
            (901L, TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])),
        ]);

        var penalizing = new EmbeddingMath.Weights(Avoid: 6.0);
        var avoidWeights = new Dictionary<long, double> { [900] = 1.0, [901] = 1.0 };
        // v2's numbers, so the semantic half is pinned to the raw cosine v2 used. Relative has its
        // own test below; here the candidate that carries the contrastive tag is also the reader's
        // closest match, so a mode that cancels for that would be measuring something else.
        var v2 = RecommenderTuning.Default with { AvoidNeutralize = AvoidNeutralize.None };
        var baseline = await Recommender(tuning: v2)
            .GetSimilarAsync([1], [], limit: 10, weights: penalizing);
        var avoided = await Recommender(tuning: v2).GetSimilarAsync(
            [1], [], limit: 10, avoidWeights: avoidWeights, weights: penalizing);

        Assert.Equal(["10", "11"], baseline.Select(p => p.ProviderId));
        Assert.Equal(["11", "10"], avoided.Select(p => p.ProviderId));
    }

    [Fact]
    public async Task PoolMembershipIsIdenticalAcrossEveryBlendAndNeutralization()
    {
        // The avoid channel is a scan-side buffer and never enters the pool, so whatever it scores
        // and however the two halves combine, the SET of candidates is the one the text queries
        // found. Ordering is a different claim and the shipped-configuration test above makes it.
        Add(1, "Seed");
        Add(10, "Close to the seed and to the dislikes");
        Add(11, "Close to the seed only");
        WriteDump();
        var resented = Nudge(Axis(0), 2, 0.30f);
        var store = Store();
        store.UpsertBatch([
            (1L, "h", Axis(0)),
            (10L, "h", resented),
            (11L, "h", Nudge(Axis(0), 3, 0.34f)),
            (900L, "h", resented),
            (901L, "h", resented),
        ]);
        store.UpsertVocab(new Dictionary<int, TagInfo>
        {
            [1] = new("Harem", 1, false, "Themes"),
            [2] = new("Tournament", 1, false, "Themes"),
        });
        store.UpsertTagsBatch([
            (1L, TagMath.Pack([(1, TagMath.Core)])),
            (10L, TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])),
            (11L, TagMath.Pack([(1, TagMath.Core)])),
            (900L, TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])),
            (901L, TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)])),
        ]);

        var avoidWeights = new Dictionary<long, double> { [900] = 1.0, [901] = 1.0 };
        var expected = (await Recommender().GetSimilarAsync([1], [], limit: 10))
            .Select(p => p.ProviderId).OrderBy(x => x).ToList();

        foreach (var blend in Enum.GetValues<AvoidBlend>())
        {
            foreach (var neutralize in Enum.GetValues<AvoidNeutralize>())
            {
                var picks = await Recommender(
                        tuning: RecommenderTuning.Default with
                        {
                            AvoidBlend = blend,
                            AvoidNeutralize = neutralize,
                        })
                    .GetSimilarAsync([1], [], limit: 10, avoidWeights: avoidWeights);
                Assert.Equal(expected, picks.Select(p => p.ProviderId).OrderBy(x => x));
            }
        }
    }

    [Fact]
    public void BlendAvoid_CombinesTheTwoHalvesAndClampsTheTagSide()
    {
        var product = RecommenderTuning.Default with { AvoidBlend = AvoidBlend.Product };
        var gate = RecommenderTuning.Default with { AvoidBlend = AvoidBlend.Gate, AvoidTagFloor = 0.25 };
        var semantic = RecommenderTuning.Default with { AvoidBlend = AvoidBlend.Semantic };
        var tag = RecommenderTuning.Default with { AvoidBlend = AvoidBlend.Tag };

        Assert.Equal(0.4, SemanticRecommender.BlendAvoid(0.8, 0.5, product), 6);
        // Either side at zero is no penalty, which is the agreement the blend exists to require.
        Assert.Equal(0, SemanticRecommender.BlendAvoid(0.9, 0.0, product));
        Assert.Equal(0, SemanticRecommender.BlendAvoid(0.0, 0.9, product));
        Assert.Equal(0.8, SemanticRecommender.BlendAvoid(0.8, 0.3, gate), 6);
        Assert.Equal(0, SemanticRecommender.BlendAvoid(0.8, 0.2, gate));
        Assert.Equal(0.8, SemanticRecommender.BlendAvoid(0.8, 0.0, semantic), 6);
        Assert.Equal(0.5, SemanticRecommender.BlendAvoid(0.0, 0.5, tag), 6);
        // TagCandidateNormPower ships below 1, so the tag score is not bounded by 1 on its own.
        Assert.Equal(0.8, SemanticRecommender.BlendAvoid(0.8, 1.9, product), 6);
        Assert.Equal(1.0, SemanticRecommender.BlendAvoid(0.0, 1.9, tag), 6);
    }

    /// <summary>
    /// The shipped configuration end to end: `Weights.Avoid` 12, `AvoidNeutralize.Relative`,
    /// `AvoidBlend.Product`. A candidate that sits closer to a dislike than to anything the reader
    /// kept, and carries the tag that made it a dislike, is pushed down. One closer to the seed is
    /// not, even carrying the same tag, which is the semantic half of the agreement doing its job.
    /// </summary>
    [Fact]
    public async Task TheShippedConfiguration_PushesDownWhatIsCloserToADislikeThanToASeed()
    {
        Add(1, "Seed");
        Add(10, "Closer to the dislikes than to the seed");
        Add(11, "Closest to the seed");
        Add(12, "Same tags as the dislikes, nowhere near them");
        WriteDump();
        var resented = Axis(5);
        var store = Store();
        store.UpsertBatch([
            (1L, "h", Axis(0)),
            // Cosine 0.45 to the seed and 0.89 to the avoided pair.
            (10L, "h", Nudge(resented, 0, 0.5f)),
            (11L, "h", Nudge(Axis(0), 3, 0.34f)),
            // Cosine 0.41 to the seed and 0 to the avoided pair, so only the tag half fires.
            (12L, "h", Nudge(Axis(6), 0, 0.45f)),
            (900L, "h", resented),
            (901L, "h", resented),
        ]);
        store.UpsertVocab(new Dictionary<int, TagInfo>
        {
            [1] = new("Harem", 1, false, "Themes"),
            [2] = new("Tournament", 1, false, "Themes"),
        });
        // Harem is on everything including the seed, so the contrast drops it. Tournament is on
        // both dislikes and on neither the seed nor 11, so it is what the avoided set is made of.
        var haremOnly = TagMath.Pack([(1, TagMath.Core)]);
        var both = TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]);
        store.UpsertTagsBatch([
            (1L, haremOnly), (10L, both), (11L, haremOnly), (12L, both),
            (900L, both), (901L, both),
        ]);

        var avoidWeights = new Dictionary<long, double> { [900] = 1.0, [901] = 1.0 };
        var without = await Recommender().GetSimilarAsync([1], [], limit: 10);
        var with = await Recommender().GetSimilarAsync([1], [], limit: 10, avoidWeights: avoidWeights);

        Assert.Equal(["11", "10", "12"], without.Select(p => p.ProviderId));
        Assert.Equal(["11", "12", "10"], with.Select(p => p.ProviderId));
    }

    [Fact]
    public async Task AnAvoidedIdWithNoVector_IsANoOp()
    {
        Add(1, "Seed");
        Add(10, "Candidate");
        WriteDump();
        Store().UpsertBatch([(1L, "h", Axis(0)), (10L, "h", Nudge(Axis(0), 2, 0.30f))]);

        var penalizing = new EmbeddingMath.Weights(Avoid: 6.0);
        var without = await Recommender().GetSimilarAsync([1], [], limit: 10, weights: penalizing);
        var with = await Recommender().GetSimilarAsync(
            [1], [], limit: 10, avoidWeights: new Dictionary<long, double> { [424242] = 1.0 },
            weights: penalizing);

        Assert.Equal(without.Select(p => p.ProviderId), with.Select(p => p.ProviderId));
    }

    [Fact]
    public void AnAvoidedSetPastTheCap_IsRepresentedByASpreadRatherThanByTheStrongestFew()
    {
        // 32 near-identical clones at full strength and 8 outliers at a quarter of it. Taking the
        // strongest 32 would spend every query on one book; the representative walk has to reach
        // the outliers, which is the case a long low-rated shelf actually produces.
        var store = Store();
        var vectors = new List<(long, string, float[])>();
        var weights = new Dictionary<long, double>();
        for (var i = 0; i < 32; i++)
        {
            vectors.Add((100 + i, "h", Nudge(Axis(0), 1, 0.001f * (i + 1))));
            weights[100 + i] = 1.0;
        }

        for (var i = 0; i < 8; i++)
        {
            vectors.Add((200 + i, "h", Axis(2 + i)));
            weights[200 + i] = 0.25;
        }

        store.UpsertBatch(vectors);

        var (queries, strengths) = SemanticRecommender.BuildAvoidQueries(
            store, weights, RecommenderTuning.Default);

        Assert.Equal(RecommenderTuning.Default.MaxAvoidQueries, queries.Count);
        Assert.Equal(queries.Count, strengths.Length);
        Assert.True(strengths.Count(s => s == 0.25) >= 4,
            "the walk should reach the outliers rather than 32 copies of one title");
    }

    [Fact]
    public void AvoidScore_IsZeroBelowTheFloorAndScaledAbove()
    {
        var avoid = new[]
        {
            new[] { 1.0f, 0.70f, 0.40f, float.NegativeInfinity },
            new[] { 0.50f, 0.50f, 0.50f, float.NegativeInfinity },
        };
        var strengths = new[] { 1.0, 0.5 };

        // An exact clone of a fully-avoided title is 1.0; 0.70 is halfway up the band above 0.45;
        // 0.40 is under the floor on the first channel, so only the weaker one contributes.
        Assert.Equal(1.0, SemanticRecommender.AvoidScore(avoid, strengths, 0, 0.45), 6);
        Assert.Equal((0.70 - 0.45) / 0.55, SemanticRecommender.AvoidScore(avoid, strengths, 1, 0.45), 4);
        Assert.Equal(0.5 * (0.50 - 0.45) / 0.55, SemanticRecommender.AvoidScore(avoid, strengths, 2, 0.45), 4);
        // A filtered row is negative infinity in every channel and must never become a penalty.
        Assert.Equal(0, SemanticRecommender.AvoidScore(avoid, strengths, 3, 0.45));
        Assert.Equal(0, SemanticRecommender.AvoidScore([], [], 0, 0.45));
    }

    [Fact]
    public void RelativeAvoid_CancelsWhatTheReadersOwnSeedsAlreadyExplain()
    {
        var tuning = RecommenderTuning.Default with
        {
            AvoidNeutralize = AvoidNeutralize.Relative,
            AvoidRelativeMargin = 1.0,
        };
        double OnTheFloorScale(double cosine) =>
            (cosine - tuning.AvoidFloor) / (1.0 - tuning.AvoidFloor);

        // The v1 value for a row sitting at cosine 0.9 to something the reader rejected.
        var raw = OnTheFloorScale(0.9);

        // A hub: as close to the reader's shelf as it is to the dislike, so it pays nothing.
        Assert.Equal(0, SemanticRecommender.RelativeAvoid(raw, 0.9, tuning), 6);
        // Close to the dislike and to nothing the reader kept, so it pays the whole v1 penalty.
        Assert.Equal(raw, SemanticRecommender.RelativeAvoid(raw, tuning.AvoidFloor - 0.1, tuning), 6);

        // The closer the row sits to the reader's shelf, the less it pays, and never a negative
        // amount or more than v1 would have charged.
        var previous = double.MaxValue;
        foreach (var seedCosine in new[] { 0.0, 0.45, 0.6, 0.75, 0.9, 1.0 })
        {
            var penalty = SemanticRecommender.RelativeAvoid(raw, seedCosine, tuning);
            Assert.InRange(penalty, 0, raw);
            Assert.True(penalty <= previous);
            previous = penalty;
        }

        // Margin 0 is None by arithmetic, which is what makes the mode a superset of v1.
        Assert.Equal(
            raw,
            SemanticRecommender.RelativeAvoid(raw, 0.9, tuning with { AvoidRelativeMargin = 0 }),
            6);
    }

    [Fact]
    public void PopResidualAvoid_PenalizesOnlyWhatStandsOutInItsOwnFameBand()
    {
        var tuning = RecommenderTuning.Default with
        {
            AvoidNeutralize = AvoidNeutralize.PopResidual,
            AvoidPopBuckets = 10,
            AvoidPopMinBucket = 10,
        };

        // Twelve rows in the same famous bucket, all equally close to the avoided set. Every one of
        // them is near a dislike because every famous row is near everything, which is the failure
        // this mode exists for, so none of them may pay.
        var flat = Enumerable.Repeat(0.6, 12).ToList();
        var famous = Enumerable.Repeat(0.05, 12).ToList();
        Assert.All(
            SemanticRecommender.PopResidualAvoid(flat, famous, tuning),
            v => Assert.Equal(0, v, 6));

        // One of them is closer than its band. It pays the gap, less the pull it has on its own
        // bucket's mean: the residual is against the bucket it is in, outlier included.
        var withOutlier = new List<double>(flat) { 0.9 };
        var ranks = new List<double>(famous) { 0.05 };
        var residual = SemanticRecommender.PopResidualAvoid(withOutlier, ranks, tuning);
        var bucketMean = withOutlier.Average();
        Assert.Equal(0.9 - bucketMean, residual[^1], 6);
        Assert.All(residual[..12], v => Assert.Equal(0, v, 6));

        // A bucket under the minimum is not a fame band, it is a handful of rows, so the pool mean
        // is what gets subtracted instead. Here the lone obscure row is the pool's high scorer.
        var mixed = Enumerable.Repeat(0.2, 20).Append(0.9).ToList();
        var spread = Enumerable.Repeat(0.05, 20).Append(0.95).ToList();
        var fallback = SemanticRecommender.PopResidualAvoid(mixed, spread, tuning);
        Assert.Equal(0.9 - mixed.Average(), fallback[^1], 6);
    }

    [Fact]
    public void StandardizedAvoid_PricesHowUnusualTheResemblanceIsForThatQuery()
    {
        var tuning = RecommenderTuning.Default with
        {
            AvoidNeutralize = AvoidNeutralize.Standardized,
            AvoidZFloor = 1.0,
            AvoidZSpan = 2.0,
        };
        // One query whose cosines over the scan average 0.20 with a deviation of 0.10.
        var scales = new[] { new SemanticRecommender.QueryScale(0.20, 0.10) };
        var avoid = new[] { new[] { 0.40f, 0.20f, 0.50f, float.NegativeInfinity } };
        var strengths = new[] { 1.0 };

        // Two deviations up: one past the floor, out of a two-deviation span.
        Assert.Equal(0.5, SemanticRecommender.StandardizedAvoid(avoid, strengths, scales, 0, tuning), 6);
        // At the mean the row is ordinary for this query and pays nothing.
        Assert.Equal(0, SemanticRecommender.StandardizedAvoid(avoid, strengths, scales, 1, tuning), 6);
        // Three deviations up is the full penalty, and further up stays there.
        Assert.Equal(1.0, SemanticRecommender.StandardizedAvoid(avoid, strengths, scales, 2, tuning), 6);
        // A filtered row, and a query with no spread, are both silent rather than a division.
        Assert.Equal(0, SemanticRecommender.StandardizedAvoid(avoid, strengths, scales, 3, tuning), 6);
        Assert.Equal(
            0,
            SemanticRecommender.StandardizedAvoid(
                avoid, strengths, [new SemanticRecommender.QueryScale(0.20, 0)], 0, tuning),
            6);
    }

    /// <summary>
    /// The Relative mode end to end. The dislike sits exactly where the reader's own shelf sits, so
    /// every candidate's resemblance to it is resemblance to the shelf and nothing may be penalized
    /// for it. v1 penalized the closest match hardest and reordered the page, which is the fame
    /// failure in miniature: near a famous dislike is near everything the reader liked.
    /// </summary>
    [Fact]
    public async Task RelativeNeutralization_LeavesAHubAloneWhereV1DemotedIt()
    {
        Add(1, "Seed");
        Add(10, "Closest to the seed");
        Add(11, "Next closest");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (10L, "h", Nudge(Axis(0), 2, 0.30f)),
            (11L, "h", Nudge(Axis(0), 3, 0.34f)),
            (900L, "h", Axis(0)),
        ]);

        var penalizing = new EmbeddingMath.Weights(Avoid: 6.0);
        var avoidWeights = new Dictionary<long, double> { [900] = 1.0 };
        var relative = RecommenderTuning.Default with
        {
            AvoidBlend = AvoidBlend.Semantic,
            AvoidNeutralize = AvoidNeutralize.Relative,
        };

        var picks = await Recommender(tuning: relative).GetSimilarAsync(
            [1], [], limit: 10, avoidWeights: avoidWeights, weights: penalizing);
        Assert.Equal(["10", "11"], picks.Select(p => p.ProviderId));

        // And the same fixture under v1, which is the row the comparison is against.
        var v1 = await Recommender(
                tuning: relative with { AvoidNeutralize = AvoidNeutralize.None })
            .GetSimilarAsync([1], [], limit: 10, avoidWeights: avoidWeights, weights: penalizing);
        Assert.Equal(["11", "10"], v1.Select(p => p.ProviderId));
    }

    [Fact]
    public async Task ADemotedTitle_RanksLowerAndStaysOnThePage()
    {
        Add(1, "Seed");
        Add(10, "Closest to the seed");
        Add(11, "Next closest");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (10L, "h", Nudge(Axis(0), 2, 0.30f)),
            (11L, "h", Nudge(Axis(0), 3, 0.34f)),
        ]);

        var plain = await Recommender().GetSimilarAsync([1], [], limit: 10);
        Assert.Equal(["10", "11"], plain.Select(p => p.ProviderId));

        var demoted = await Recommender().GetSimilarAsync(
            [1], [], limit: 10, demote: new Dictionary<long, double> { [10] = 1.0 });
        Assert.Equal(["11", "10"], demoted.Select(p => p.ProviderId));
    }

    [Fact]
    public async Task ThePageSharePenalty_NeedsATableAWeightAndACallerThatAsks()
    {
        Add(1, "Seed");
        Add(10, "On every page");
        Add(11, "Next closest");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (10L, "h", Nudge(Axis(0), 2, 0.30f)),
            (11L, "h", Nudge(Axis(0), 3, 0.34f)),
        ]);
        var table = PageFrequency.From(new Dictionary<long, double> { [10] = 0.5 });
        var weighted = RecommenderTuning.Default with { CommonWeight = 2 };
        var unweighted = RecommenderTuning.Default with { CommonWeight = 0 };

        var asked = await Recommender(tuning: weighted, pageFrequency: table)
            .GetSimilarAsync([1], [], limit: 10, common: true);
        Assert.Equal(["11", "10"], asked.Select(p => p.ProviderId));

        // The series-page rail never asks, a weight of 0 is off, and no table means nothing to apply.
        var rail = await Recommender(tuning: weighted, pageFrequency: table).GetSimilarAsync([1], [], limit: 10);
        var off = await Recommender(tuning: unweighted, pageFrequency: table).GetSimilarAsync([1], [], limit: 10, common: true);
        var noTable = await Recommender(tuning: weighted).GetSimilarAsync([1], [], limit: 10, common: true);
        Assert.All(
            new[] { rail, off, noTable },
            picks => Assert.Equal(["10", "11"], picks.Select(p => p.ProviderId)));
    }

    [Fact]
    public async Task ThePageSharePenalty_ReadsTheInstalledTable_AtTheShippedWeight()
    {
        Add(1, "Seed");
        Add(10, "On every page");
        Add(11, "Next closest");
        WriteDump();
        Store().UpsertBatch([
            (1L, "h", Axis(0)),
            (10L, "h", Nudge(Axis(0), 2, 0.30f)),
            (11L, "h", Nudge(Axis(0), 3, 0.34f)),
        ]);
        var path = Path.Combine(_dir, "page-share.db");
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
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

        SqliteConnection.ClearAllPools();
        var installed = new PageShare.PageShareCache(
            new PageShare.PageShareOptions(path), NullLogger<PageShare.PageShareCache>.Instance);

        var personal = await Recommender(pageShareCache: installed).GetSimilarAsync([1], [], limit: 10, common: true);
        var rail = await Recommender(pageShareCache: installed).GetSimilarAsync([1], [], limit: 10);

        Assert.Equal(4.0, RecommenderTuning.Default.CommonWeight);
        Assert.Equal(["11", "10"], personal.Select(p => p.ProviderId));
        Assert.Equal(["10", "11"], rail.Select(p => p.ProviderId));
    }

    [Fact]
    public async Task TheFameCap_CountsOnlyWhatTheCallerLetsThrough()
    {
        // Ids are popularity ranks in this fixture. One famous seed and one niche one allow half of
        // any prefix inside the top 100. The two famous candidates outscore the niche ones.
        Add(50, "Famous seed");
        Add(5000, "Niche seed");
        Add(20, "Watched");
        Add(30, "Famous");
        Add(6001, "Niche one");
        Add(6002, "Niche two");
        WriteDump();
        Store().UpsertBatch([
            (50L, "h", Axis(0)),
            (5000L, "h", Nudge(Axis(0), 1, 0.05f)),
            (20L, "h", Nudge(Axis(0), 2, 0.10f)),
            (30L, "h", Nudge(Axis(0), 3, 0.15f)),
            (6001L, "h", Nudge(Axis(0), 4, 0.20f)),
            (6002L, "h", Nudge(Axis(0), 5, 0.25f)),
        ]);
        var tuning = RecommenderTuning.Default with { FameCapRatio = 1.0, FameCapPseudoSeeds = 0, CommonWeight = 0 };

        var thenFiltered = (await Recommender(tuning: tuning).GetSimilarAsync([50, 5000], [], limit: 10))
            .Where(p => p.ProviderId != "20");
        var excluded = await Recommender(tuning: tuning).GetSimilarAsync([50, 5000], [20], limit: 10);

        // Removed after the cap ran, the watched title spent the one famous slot and pushed Famous down.
        Assert.Equal(["6001", "30", "6002"], thenFiltered.Select(p => p.ProviderId));
        Assert.Equal(["30", "6001", "6002"], excluded.Select(p => p.ProviderId));
    }

    /// <summary>
    /// Nine action manga seeds and three romance manhwa ones. The whole-shelf page fills with action
    /// manga, so the side taste falls short of its share and the lanes top it up.
    /// </summary>
    private List<(long, string, float[])> TwoTasteFixture()
    {
        var vectors = new List<(long, string, float[])>();
        for (var i = 1; i <= 9; i++)
        {
            Add(i, $"Action seed {i}");
            vectors.Add((i, "h", Nudge(Axis(0), i, 0.1f)));
        }

        for (var i = 1; i <= 3; i++)
        {
            Add(100 + i, $"Romance seed {i}", type: "manhwa", genres: """["Romance"]""");
            vectors.Add((100 + i, "h", Nudge(Axis(12), 12 + i, 0.1f)));
        }

        for (var i = 1; i <= 20; i++)
        {
            Add(1000 + i, $"Action pick {i}");
            vectors.Add((1000 + i, "h", Nudge(Axis(0), 1 + (i % 9), 0.05f + (0.01f * i))));
        }

        for (var i = 1; i <= 6; i++)
        {
            Add(2000 + i, $"Romance pick {i}", type: "manhwa", genres: """["Romance"]""");
            vectors.Add((2000 + i, "h", Nudge(Axis(12), 12 + (i % 3) + 1, 0.3f + (0.05f * i))));
        }

        WriteDump();
        Store().UpsertBatch(vectors);
        return vectors;
    }

    private static readonly RecommenderTuning SmallLanes =
        RecommenderTuning.Default with { Lanes = 1.0, LanesPage = 10, LanesFrom = 2, CommonWeight = 0 };

    [Fact]
    public async Task TheLanes_TopUpAShortSideTaste_BelowTheTop_WithPicksNamedForItsOwnSeeds()
    {
        TwoTasteFixture();
        long[] seeds = [1, 2, 3, 4, 5, 6, 7, 8, 9, 101, 102, 103];

        var plain = await Recommender(tuning: SmallLanes).GetSimilarAsync(seeds, [], limit: 10);
        var topped = await Recommender(tuning: SmallLanes).GetSimilarAsync(seeds, [], limit: 10, lanes: true);

        Assert.True(plain.Count(p => p.ProviderId.StartsWith('2')) < 2);
        Assert.Equal(10, topped.Count);
        Assert.Equal(plain.Take(2).Select(p => p.ProviderId), topped.Take(2).Select(p => p.ProviderId));
        var inserted = topped.Where(p => plain.All(q => q.ProviderId != p.ProviderId)).ToList();
        Assert.NotEmpty(inserted);
        Assert.Equal(2, topped.Count(p => p.ProviderId.StartsWith('2')));
        Assert.All(inserted, p => Assert.StartsWith("200", p.ProviderId));
        var named = inserted
            .SelectMany(p => (p.FeelSeeds ?? []).Concat(p.CoReadSeeds ?? []).Select(r => r.Id)
                .Append(p.BecauseOfId).Append(p.CoReadWithId))
            .OfType<string>()
            .ToList();
        Assert.All(named, id => Assert.Contains(id, new[] { "101", "102", "103" }));
    }

    /// <summary>
    /// The table knows two of the twelve seeds, too few for its factors, and both are in the side taste,
    /// where they would be enough. The lane still reads the weights alone, at the weight of a chosen-seed row.
    /// </summary>
    [Fact]
    public async Task TheLanes_OfARankedPage_KeepTheSmallEaseWeightAndNoFactors()
    {
        var vectors = WriteVectors(TwoTasteFixture());
        long[] seeds = [1, 2, 3, 4, 5, 6, 7, 8, 9, 101, 102, 103];
        var ranker = Ranking.RankerModel.LoadFromBytes(RankerModelTests.BuildPayload(
            linearBias: 0f, outputScale: 1f, outputIntercept: 0f,
            linearTerms: [(Ranking.RankerFeatureSchema.Semantic, 10f)], trees: []));
        // 2006 is the lane's farthest title and leads its table score by a little: enough at weight 8, not at 1.
        var table = WriteEase((101, 2001, 0.09f), (102, 2002, 0.09f), (101, 2006, 0.1f));

        async Task<List<string>> Page(EmbeddingMath.Weights weights)
        {
            var recommender = Recommender(tuning: SmallLanes, easePath: table, ranker: ranker, vectorsPath: vectors);
            var pool = await recommender.GetSimilarPoolAsync(
                seeds, [], limit: 10, depth: 10, weights: weights, taste: true, ease: true, feel: true, lanes: true, useRanker: true);
            Assert.Equal(1, recommender.RankedRequests);
            return [.. pool.Picks.Select(p => p.SeriesId.ToString())];
        }

        var graded = await Page(EmbeddingMath.Weights.PersonalShelf with { Ease = 0, EaseWithFactors = 0 });
        Assert.Contains(graded, id => id.StartsWith('2'));
        Assert.Equal(graded, await Page(EmbeddingMath.Weights.PersonalShelf));

        WriteFactors(table, [(101, 1, 0), (102, 1, 0), .. Enumerable.Range(2001, 6).Select(i => ((long)i, i == 2002 ? -1f : 0.5f, 0f))]);
        Assert.Equal(graded, await Page(EmbeddingMath.Weights.PersonalShelf));
    }

    [Fact]
    public async Task TheLanes_LeaveThePageAlone_ForOneSeed_ForNoQualifyingSideTaste_AndWhenOff()
    {
        TwoTasteFixture();
        long[] twoSideSeeds = [1, 2, 3, 4, 5, 6, 7, 8, 9, 101, 102];
        long[] seeds = [.. twoSideSeeds, 103];

        static List<string> Ids(IReadOnlyList<MangaBakaRecommendation> picks) => [.. picks.Select(p => p.ProviderId)];

        Assert.Equal(
            Ids(await Recommender(tuning: SmallLanes).GetSimilarAsync([1], [], limit: 10)),
            Ids(await Recommender(tuning: SmallLanes).GetSimilarAsync([1], [], limit: 10, lanes: true)));
        Assert.Equal(
            Ids(await Recommender(tuning: SmallLanes).GetSimilarAsync(twoSideSeeds, [], limit: 10)),
            Ids(await Recommender(tuning: SmallLanes).GetSimilarAsync(twoSideSeeds, [], limit: 10, lanes: true)));
        Assert.Equal(
            Ids(await Recommender(tuning: SmallLanes).GetSimilarAsync(seeds, [], limit: 10)),
            Ids(await Recommender(tuning: SmallLanes with { Lanes = 0 }).GetSimilarAsync(seeds, [], limit: 10, lanes: true)));
    }

    [Fact]
    public async Task GetSimilarPoolAsync_AtDeeperDepth_PreservesCalibratedFeaturesAndHead()
    {
        var vectors = new List<(long, string, float[])>
        {
            (501, "h", Axis(0)),
            (502, "h", Axis(1)),
        };
        Add(501, "Seed One", genres: """["Action"]""");
        Add(502, "Seed Two", genres: """["Adventure"]""");

        for (var i = 1; i <= 30; i++)
        {
            // Ids 10..60 sit inside the famous band (popularity = id) and 2001..2024 sit outside,
            // exercising ShelfFame.Defer alongside MMR diversity.
            var id = i <= 6 ? i * 10 : 2000 + i;
            Add(id, $"Pick {i}", genres: """["Action","Adventure"]""");
            vectors.Add((id, "h", Nudge(Blend(Axis(0), Axis(1)), 2 + (i % 8), 0.05f + (0.02f * i))));
        }

        WriteDump();
        Store().UpsertBatch(vectors);

        var tuning = RecommenderTuning.Default with { CommonWeight = 0 };
        var shallowFeatures = new List<EmbeddingMath.CandidateFeatures>();
        var deepFeatures = new List<EmbeddingMath.CandidateFeatures>();
        var recommender = Recommender(tuning: tuning);

        var shallow = await recommender.GetSimilarPoolAsync(
            [501, 502], [], limit: 6, depth: 6, diversity: 0.4, features: shallowFeatures);
        var deep = await recommender.GetSimilarPoolAsync(
            [501, 502], [], limit: 6, depth: 20, diversity: 0.4, features: deepFeatures);

        // Fusion budget, injections, and hybrid scores must stay identical when only `depth` grows.
        Assert.Equal(shallowFeatures, deepFeatures);
        Assert.Equal(6, shallow.Picks.Count);
        Assert.Equal(20, deep.Picks.Count);
        Assert.Equal(
            shallow.Picks.Select(p => p.SeriesId),
            deep.Picks.Take(6).Select(p => p.SeriesId));
        Assert.Equal(
            shallow.Picks.Select(p => p.PrimaryFeelSeedId),
            deep.Picks.Take(6).Select(p => p.PrimaryFeelSeedId));
    }

    [Fact]
    public async Task HydratePicksAsync_WorksAfterVectorIndexUnload_AndStripsPerSeriesSpoilers()
    {
        Add(1, "Seed", genres: """["Fantasy"]""");
        Add(2, "Candidate", genres: """["Fantasy","Drama"]""");
        WriteDump();
        using (var conn = new SqliteConnection($"Data Source={_dumpPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE series
                SET tags_v2 = '[{"name":"Time Loop","is_spoiler":false},{"name":"Secret Twist","is_spoiler":true}]'
                WHERE id = 2;
                """;
            cmd.ExecuteNonQuery();
        }

        var embeddingStore = Store();
        embeddingStore.UpsertBatch([(1L, "h", Axis(0)), (2L, "h", Nudge(Axis(0), 1, 0.1f))]);
        embeddingStore.UpsertVocab(new Dictionary<int, TagInfo>
        {
            [1] = new("Time Loop", 10, false),
            [2] = new("Secret Twist", 5, false),
        });
        var tagBlob = TagMath.Pack([(1, TagMath.Core), (2, TagMath.Core)]);
        embeddingStore.UpsertTagsBatch([(1L, tagBlob), (2L, tagBlob)]);

        var dump = new MangaBakaDumpOptions(_dumpPath, _dir);
        var indexCache = new VectorIndexCache(Options(), dump, NullLogger<VectorIndexCache>.Instance);
        var graph = new RecoGraphOptions(Path.Combine(_dir, "absent-reco-edges.db"), _dir);
        var coRead = new CoReadOptions(Path.Combine(_dir, "absent-coread-edges.db"), _dir);
        var recommender = new SemanticRecommender(
            Options(), dump, embeddingStore, indexCache,
            new RecoGraphCache(graph, NullLogger<RecoGraphCache>.Instance), RecoGraphTuning.Default,
            new CoReadCache(coRead, NullLogger<CoReadCache>.Instance), CoReadTuning.Default,
            NullLogger<SemanticRecommender>.Instance,
            RecommenderTuning.Default with { CommonWeight = 0 });

        var pool = await recommender.GetSimilarPoolAsync([1], [], limit: 10, depth: 10);
        Assert.Single(pool.Picks);

        // Simulate MAKI_VECTOR_IDLE_MINUTES unloading the vector index before a later page hydrates.
        indexCache.Invalidate();
        Assert.Null(indexCache.TryGetLoaded());

        var localStore = new MangaBakaLocalStore(dump, NullLogger<MangaBakaLocalStore>.Instance);
        var hydrated = await localStore.HydratePicksAsync(pool.Picks, pool.Seeds);

        Assert.Null(indexCache.TryGetLoaded());
        var pick = Assert.Single(hydrated);
        Assert.Equal("Candidate", pick.Title);
        Assert.Equal(["Fantasy"], pick.MatchedGenres);
        Assert.Equal(["Time Loop"], pick.MatchedTags);
    }

    [Fact]
    public async Task GetSimilarPoolAsync_CappedHeadStaysIdenticalWhenFameCapExhaustsWindow()
    {
        var vectors = new List<(long, string, float[])>
        {
            (5001, "h", Axis(0)),
            (5002, "h", Axis(1)),
        };
        Add(5001, "Obscure Seed One", genres: """["Action"]""");
        Add(5002, "Obscure Seed Two", genres: """["Adventure"]""");

        // 18 famous candidates (ids 1..18 -> popularity rank 1..18) fill the entire `limit * 3`
        // window (limit = 6), forcing ShelfFame.Defer to fall back to deferred famous picks inside
        // the head. Obscure tail candidates (6001..6012) sit past rank 18 and must not displace
        // the calibrated head when `depth` grows.
        var centroid = Blend(Axis(0), Axis(1));
        for (var i = 1; i <= 18; i++)
        {
            Add(i, $"Famous {i}", genres: """["Action","Adventure"]""");
            vectors.Add((i, "h", Nudge(centroid, 2 + (i % 6), 0.02f * i)));
        }

        for (var i = 1; i <= 12; i++)
        {
            var id = 6000 + i;
            Add(id, $"Obscure Tail {i}", genres: """["Action","Adventure"]""");
            vectors.Add((id, "h", Nudge(centroid, 8 + (i % 6), 0.70f + (0.01f * i))));
        }

        WriteDump();
        Store().UpsertBatch(vectors);

        var tuning = RecommenderTuning.Default with { CommonWeight = 0, FameCapPseudoSeeds = 0.01 };
        var recommender = Recommender(tuning: tuning);

        var shallow = await recommender.GetSimilarPoolAsync([5001, 5002], [], limit: 6, depth: 6);
        var deep = await recommender.GetSimilarPoolAsync([5001, 5002], [], limit: 6, depth: 20);

        Assert.Equal(6, shallow.Picks.Count);
        Assert.Equal(20, deep.Picks.Count);
        Assert.Equal(
            shallow.Picks.Select(p => p.SeriesId),
            deep.Picks.Take(6).Select(p => p.SeriesId));
        Assert.Equal(
            shallow.Picks.Select(p => p.PrimaryFeelSeedId),
            deep.Picks.Take(6).Select(p => p.PrimaryFeelSeedId));
    }

    [Fact]
    public async Task GetSimilarPoolAsync_WithLanesAndDeeperDepth_MergesLaneSeedsAndExtendsTail()
    {
        TwoTasteFixture();
        long[] seeds = [1, 2, 3, 4, 5, 6, 7, 8, 9, 101, 102, 103];

        var pool = await Recommender(tuning: SmallLanes).GetSimilarPoolAsync(
            seeds, [], limit: 10, depth: 16, lanes: true);
        var localStore = new MangaBakaLocalStore(
            new MangaBakaDumpOptions(_dumpPath, _dir), NullLogger<MangaBakaLocalStore>.Instance);
        var hydrated = await localStore.HydratePicksAsync(pool.Picks, pool.Seeds);

        Assert.Equal(16, hydrated.Count);
        var inserted = hydrated.Take(10).Where(p => p.LaneFloor > 0).ToList();
        Assert.NotEmpty(inserted);
        Assert.All(inserted, p => Assert.StartsWith("200", p.ProviderId));
        var named = inserted
            .SelectMany(p => (p.FeelSeeds ?? []).Select(r => r.Id).Append(p.BecauseOfId))
            .OfType<string>()
            .ToList();
        Assert.All(named, id => Assert.Contains(id, new[] { "101", "102", "103" }));
    }

    [Fact]
    public async Task HydratePicksAsync_KeepsSafeTagPastSixteenPerSeriesSpoilers()
    {
        Add(1, "Seed", genres: """["Fantasy"]""");
        Add(2, "Spoiler Heavy", genres: """["Fantasy"]""");
        WriteDump();

        var tagsV2 = "[" + string.Join(",",
            Enumerable.Range(1, 17).Select(i => $$"""{"name":"Spoiler {{i}}","is_spoiler":true}""")
                .Append("""{"name":"Safe Tag 18","is_spoiler":false}""")) + "]";
        using (var conn = new SqliteConnection($"Data Source={_dumpPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE series SET tags_v2 = $tags WHERE id = 2;";
            cmd.Parameters.AddWithValue("$tags", tagsV2);
            cmd.ExecuteNonQuery();
        }

        var embeddingStore = Store();
        embeddingStore.UpsertBatch([(1L, "h", Axis(0)), (2L, "h", Nudge(Axis(0), 1, 0.1f))]);
        var vocab = Enumerable.Range(1, 17).ToDictionary(i => i, i => new TagInfo($"Spoiler {i}", 1, false));
        vocab[18] = new TagInfo("Safe Tag 18", 500, false);
        embeddingStore.UpsertVocab(vocab);
        var blob = TagMath.Pack([.. Enumerable.Range(1, 18).Select(i => (i, TagMath.Core))]);
        embeddingStore.UpsertTagsBatch([(1L, blob), (2L, blob)]);

        var pool = await Recommender(tuning: RecommenderTuning.Default with { CommonWeight = 0 })
            .GetSimilarPoolAsync([1], [], limit: 5, depth: 5);
        var localStore = new MangaBakaLocalStore(
            new MangaBakaDumpOptions(_dumpPath, _dir), NullLogger<MangaBakaLocalStore>.Instance);
        var hydrated = await localStore.HydratePicksAsync(pool.Picks, pool.Seeds);

        var pick = Assert.Single(hydrated);
        Assert.Equal(["Safe Tag 18"], pick.MatchedTags);
    }

    [Fact]
    public async Task Diversity_with_fame_cap_runs_MMR_over_full_window_so_deferred_replacements_stay_diversified()
    {
        // Add() uses id as popularity_global_current: seeds 10001/10002 are niche, capping famous
        // ranks (<= 1,000) to at most 1 slot on a limit=3 head. Candidates 10, 20, 30 are famous and
        // top-3 by relevance, so ShelfFame.Defer keeps only 10 and draws 2 replacements from rows
        // past `limit = 3`. Candidates 5020 and 5021 are near-duplicate vectors; 5022 is slightly
        // lower relevance but orthogonal. Running MMR over the full `limit * 3` window puts 5022
        // ahead of 5021, so the fame-capped head gets [10, 5020, 5022] rather than [10, 5020, 5021].
        var seedVec = Spread(0, 1, 2, 3);
        Add(10_001, "Seed A");
        Add(10_002, "Seed B");
        Add(10, "Famous 1");
        Add(20, "Famous 2");
        Add(30, "Famous 3");
        Add(5020, "Niche Pair A");
        Add(5021, "Niche Pair B");
        Add(5022, "Niche Diverse");
        WriteDump();

        var pairVec = Spread(0, 1, 2);
        Store().UpsertBatch([
            (10_001L, "h", seedVec),
            (10_002L, "h", Nudge(seedVec, 9, 0.01f)),
            (10L, "h", Nudge(seedVec, 4, 0.01f)),
            (20L, "h", Nudge(seedVec, 5, 0.02f)),
            (30L, "h", Nudge(seedVec, 8, 0.03f)),
            (5020L, "h", Nudge(pairVec, 6, 0.05f)),
            (5021L, "h", Nudge(pairVec, 7, 0.06f)),
            (5022L, "h", Blend(Axis(3), Scaled(Axis(0), 0.35f))),
        ]);

        var tuning = RecommenderTuning.Default with { CommonWeight = 0, FameCapPseudoSeeds = 0.01 };
        var picks = await Recommender(tuning: tuning).GetSimilarAsync(
            [10_001L, 10_002L], [], limit: 3, diversity: 0.7, coGraph: false, coRead: false, taste: false, ease: false);

        Assert.Equal(["10", "5020", "5022"], picks.Select(p => p.ProviderId));
    }

    [Fact]
    public async Task ReleaseIdleTagTables_respects_idle_window_and_clears_cached_tables()
    {
        var vec = Spread(0, 1, 2, 3);
        Add(1, "Seed", genres: """["Action"]""");
        Add(2, "Candidate", genres: """["Action"]""");
        WriteDump();
        var embeddingStore = Store();
        embeddingStore.UpsertBatch([(1L, "h", vec), (2L, "h", Nudge(vec, 4, 0.01f))]);
        embeddingStore.UpsertVocab(new Dictionary<int, TagInfo> { [1] = new("Action", 10, false) });
        var blob = TagMath.Pack([(1, TagMath.Core)]);
        embeddingStore.UpsertTagsBatch([(1L, blob), (2L, blob)]);

        var recommender = Recommender();
        var picks = await recommender.GetSimilarAsync(
            [1L], [], limit: 1, coGraph: false, coRead: false, taste: false, ease: false);
        Assert.Single(picks);
        Assert.True(recommender.HasCachedTagTables);

        Assert.False(recommender.ReleaseIdleTagTables(TimeSpan.FromMinutes(2)));
        Assert.True(recommender.HasCachedTagTables);

        Assert.True(recommender.ReleaseIdleTagTables(TimeSpan.Zero));
        Assert.False(recommender.HasCachedTagTables);
        Assert.False(recommender.ReleaseIdleTagTables(TimeSpan.Zero));
    }
}
