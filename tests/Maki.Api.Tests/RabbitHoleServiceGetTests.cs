using Maki.Api.Services;
using Maki.Metadata.Catalogue;
using Maki.Metadata.CoRead;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.PageShare;
using Maki.Metadata.RecoGraph;
using Maki.Metadata.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// <see cref="RabbitHoleService.GetAsync"/> end to end on a small dump and vector index: what is
/// left out per request, and when the cached lanes are built again.
/// </summary>
public class RabbitHoleServiceGetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maki-rabbit-" + Guid.NewGuid().ToString("N"));
    private readonly DumpDbBuilder _dump = new();
    private readonly LaneRecommender _semantic = new();
    private readonly CoReadCache _coRead;
    private readonly PageShareCache _pageShare;
    private readonly PageShareCache _feelPageShare;
    private readonly RabbitHoleService _service;

    private static readonly IReadOnlyList<string> UpToErotica = ContentRating.Allowed(ContentRating.Erotica);

    public RabbitHoleServiceGetTests()
    {
        Directory.CreateDirectory(_dir);
        _dump.AddSeries(1, "Seed", rating: 80)
            .AddSeries(2, "Kept", rating: 80)
            .AddSeries(3, "Sequel of a stop", rating: 80)
            .AddSeries(4, "Hidden", rating: 80)
            .AddSeries(5, "Owned", rating: 80)
            .AddSeries(6, "Kept too", rating: 80)
            .AddSeries(7, "Too explicit", rating: 80, contentRating: ContentRating.Pornographic)
            .AddSeries(8, "Deep", rating: 80)
            .AddSeries(20, "Earlier stop", rating: 80, sequels: "[3]")
            .AddSeries(30, "Explicit seed", rating: 80, contentRating: ContentRating.Pornographic);

        var options = new EmbeddingOptions(_dir, Path.Combine(_dir, "embeddings.db"), _dir,
            EmbeddingModelProfile.Base with { Dimensions = 4 });
        var store = new EmbeddingStore(options);
        store.EnsureSchema();
        store.UpsertBatch(new long[] { 1, 2, 3, 4, 5, 6, 7, 8, 20, 30 }
            .Select(id => (id, "h", new[] { 1f, id, 0f, 0f })).ToList());
        var dumpOptions = new MangaBakaDumpOptions(_dump.Path, _dir);
        var vectors = new VectorIndexCache(options, dumpOptions, NullLogger<VectorIndexCache>.Instance);

        _coRead = new CoReadCache(new CoReadOptions(Path.Combine(_dir, "coread.db"), _dir), NullLogger<CoReadCache>.Instance);
        _pageShare = new PageShareCache(new PageShareOptions(Path.Combine(_dir, "ps.db")), NullLogger<PageShareCache>.Instance);
        _feelPageShare = new PageShareCache(
            new PageShareOptions(Path.Combine(_dir, "psf.db"), Feel: true), NullLogger<PageShareCache>.Instance);
        _service = new RabbitHoleService(
            _semantic,
            vectors,
            new RecoGraphCache(new RecoGraphOptions(Path.Combine(_dir, "reco.db"), _dir), NullLogger<RecoGraphCache>.Instance),
            _coRead,
            _pageShare,
            new FeelPageShare(_feelPageShare, null!),
            new CatalogueIndexCache(dumpOptions, NullLogger<CatalogueIndexCache>.Instance),
            new MangaBakaLocalStore(dumpOptions, NullLogger<MangaBakaLocalStore>.Instance),
            new FakeAppSettings(),
            NullLogger<RabbitHoleService>.Instance);
    }

    public void Dispose()
    {
        _dump.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Answers the two scans from fixed lists and counts them.</summary>
    private sealed class LaneRecommender() : SemanticRecommender(
        new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base),
        new MangaBakaDumpOptions("", ""),
        new EmbeddingStore(new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base)),
        null!,
        null!,
        RecoGraphTuning.Default,
        null!,
        CoReadTuning.Default,
        NullLogger<SemanticRecommender>.Instance)
    {
        public int Scans;
        public string? Stamp = "a";
        public long[] Feel = [2, 3, 4, 5, 6, 7];
        public long[] Deeper = [8];

        public override bool IsReady() => true;

        public override string? IndexStamp => Stamp;

        public override long IndexGeneration => 1;

        public override int VoteGraphGeneration => 0;

        public override Task<RankedRecommendationPool> GetSimilarPoolAsync(
            IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
            int limit, int depth, RecommendationFilters? filters = null, double obscurity = 0,
            IReadOnlyDictionary<long, double>? seedWeights = null,
            IReadOnlyDictionary<long, double>? avoidWeights = null, double diversity = 0,
            EmbeddingMath.Weights? weights = null, bool coGraph = true, bool coRead = true,
            bool taste = true, bool ease = true, ICollection<EmbeddingMath.CandidateFeatures>? features = null,
            double? graphWeight = null, IReadOnlyDictionary<long, double>? demote = null, bool common = false,
            bool lanes = false, bool stampFranchises = true, bool? feel = null, CancellationToken ct = default,
            bool useRanker = false, bool rankerOnLanes = false)
        {
            Interlocked.Increment(ref Scans);
            var ids = filters?.MinRating is null ? Feel : Deeper;
            return Task.FromResult(new RankedRecommendationPool(
                ids.Select(id => new RankedRecommendationPick(id, 80, [], [], false, false, false, false)).ToList(),
                new Dictionary<long, ReasonSeed>()));
        }
    }

    private Task<RabbitHoleResult> Get(
        long seed, IReadOnlyCollection<long>? visited = null, IReadOnlyList<string>? ratings = null,
        IReadOnlySet<long>? excluded = null, Func<long, bool>? hidden = null) =>
        _service.GetAsync(
            seed, visited ?? [], ratings ?? UpToErotica,
            (_, _) => Task.FromResult(excluded ?? new HashSet<long>()),
            (_, _) => Task.FromResult(hidden));

    private static List<long> Ids(RabbitHoleResult result, string lens) =>
        result.Lanes.Single(l => l.Lens == lens).Items.Select(i => long.Parse(i.ProviderId)).ToList();

    [Fact]
    public async Task Hidden_owned_dismissed_visited_franchises_and_too_explicit_picks_are_left_out()
    {
        var result = await Get(1, visited: [20], excluded: new HashSet<long> { 5 }, hidden: id => id == 4);

        Assert.Equal([2L, 6L], Ids(result, RabbitHoleLens.Feel));
        Assert.Equal([8L], Ids(result, RabbitHoleLens.Deeper));
        Assert.DoesNotContain(result.Mixed, p => p.Item.ProviderId is "3" or "4" or "5" or "7");
    }

    [Fact]
    public async Task A_seed_above_the_ceiling_gets_nothing_and_never_scans()
    {
        var result = await Get(30);

        Assert.Empty(result.Lanes);
        Assert.Empty(result.Mixed);
        Assert.Equal(0, _semantic.Scans);
    }

    [Fact]
    public async Task Repeats_come_from_the_cache()
    {
        await Get(1);
        var scans = _semantic.Scans;

        await Get(1, visited: [2]);

        Assert.Equal(2, scans);
        Assert.Equal(scans, _semantic.Scans);
    }

    public static TheoryData<string> Changes => ["stamp", "coread", "pageshare", "feelpageshare"];

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task A_new_index_co_read_graph_or_page_share_table_builds_the_lanes_again(string change)
    {
        await Get(1);
        var scans = _semantic.Scans;

        switch (change)
        {
            case "stamp":
                _semantic.Stamp = "b";
                break;
            case "coread":
                _coRead.Invalidate();
                break;
            case "pageshare":
                _pageShare.Invalidate();
                break;
            default:
                _feelPageShare.Invalidate();
                break;
        }

        await Get(1);

        Assert.Equal(scans * 2, _semantic.Scans);
    }
}
