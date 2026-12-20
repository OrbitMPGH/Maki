namespace Maki.Metadata.Tests;
public class RecoGraphTests : IDisposable {
    private readonly TempDir _dir = new();
    [Fact] public async Task NoFile_IsNotAnError_ItIsJustNoGraph() { var cache = Cache(Combine(_dir, "nothing-here.db")); Null(await cache.GetAsync()); }
    [Fact] public async Task AnUnreadableFile_DegradesToNoGraph_RatherThanTakingRecommendationsDown() { var path = Combine(_dir, "corrupt.db"); await File.WriteAllTextAsync(path, "this is not a database"); Null(await Cache(path).GetAsync()); }
    [Fact] public async Task PairsAreLoadedInBothDirections() {
        var graph = await Load((1, 2, 10), (1, 3, 20));
        Equal(3, graph!.Count);
        Equal(4, graph.EdgeCount);
        Equal(2, graph.DegreeAt(Node(graph, 1)));
        Equal(1, graph.DegreeAt(Node(graph, 2)));
        Equal([1L], Neighbours(graph, 2));
        Equal([2L, 3L], Neighbours(graph, 1).Order());
    }
    [Fact] public async Task VotesTravelWithTheEdge_InBothDirections() { var graph = await Load((1, 2, 42)); Equal(42, graph!.EdgesAt(Node(graph, 1)).Weight(0)); Equal(42, graph.EdgesAt(Node(graph, 2)).Weight(0)); }
    [Fact] public async Task SeedsAreNeverScoredAsTheirOwnCandidates() { var graph = await Load((1, 2, 50), (1, 3, 50)); var scores = RecoGraphScorer.Score(graph!, [1, 2], null, RecoGraphTuning.Default); Equal([3L], scores.Keys); }
    [Fact] public async Task EdgesUnderTheVoteFloor_DoNotCount() { var graph = await Load((1, 2, 1), (1, 3, 5)); var scores = RecoGraphScorer.Score(graph!, [1], null, RecoGraphTuning.Default); Equal([3L], scores.Keys); }
    [Fact] public async Task TheTopScoreIsAlwaysOne_AndNothingRealIsEverZero() {
        var graph = await Load((1, 2, 500), (1, 3, 20), (1, 4, 3));
        var scores = RecoGraphScorer.Score(graph!, [1], null, RecoGraphTuning.Default);
        Equal(1.0, scores.Values.Max(), 6);
        All(scores.Values, v => True(v > 0, $"expected a positive score, got {v}"));
    }
    [Fact] public async Task AHub_IsPenalisedAgainstAFocusedTitle_WhichIsWhatStopsTheChannelBecomingAPopularityChart() {
        var pairs = new List<(long, long, int)> { (1, 2, 120), (1, 3, 60) };
        for (var other = 100; other < 250; other++) { pairs.Add((2, other, 120)); }
        var graph = await Load([.. pairs]);
        var scores = RecoGraphScorer.Score(graph!, [1], null, RecoGraphTuning.Default);
        True(scores[3] > scores[2], $"focused title scored {scores[3]:F3}, hub scored {scores[2]:F3} \u2014 the hub penalty is not biting");
        var unpenalised = RecoGraphScorer.Score(graph!, [1], null, RecoGraphTuning.Default with { DegreePenalty = 0 });
        True(unpenalised[2] > unpenalised[3]);
    }
    [Fact] public async Task SeedWeightsScaleAContribution_SoAFavouritePullsHarderThanSomethingAbandoned() {
        var graph = await Load((1, 10, 100), (2, 11, 100));
        var scores = RecoGraphScorer.Score(graph!, [1, 2], new Dictionary<long, double> { [1] = 2.0, [2] = 0.5 }, RecoGraphTuning.Default);
        True(scores[10] > scores[11]);
    }
    [Fact] public async Task ASeedTheGraphHasNeverHeardOf_ScoresNothingRatherThanThrowing() { var graph = await Load((1, 2, 50)); Empty(RecoGraphScorer.Score(graph!, [999], null, RecoGraphTuning.Default)); }
    [Fact] public async Task ProvidersAreRescaledBeforeBeingCombined_SoTheSmallerCrowdIsNotDrownedOut() {
        var pairs = new List<(long, long, int, int)>();
        for (var i = 0; i < 10; i++) { pairs.Add((1, 100 + i, 100 * (i + 1), 0)); pairs.Add((2, 200 + i, 0, i + 1)); }
        var graph = await LoadSplit([.. pairs]);
        var aniList = VotesBetween(graph!, 1, 109);
        var mal = VotesBetween(graph!, 2, 209);
        Equal(1000, aniList);
        InRange(mal, (int)(aniList * 0.8), (int)(aniList * 1.2));
    }
    [Fact] public async Task AnArtifactFromOneProviderIsUnaffectedByTheRescaling() { var graph = await Load((1, 2, 40), (1, 3, 8)); Equal(40, VotesBetween(graph!, 1, 2)); Equal(8, VotesBetween(graph!, 1, 3)); }
    [Fact] public async Task AMalOnlyArtifactKeepsItsVotes() { var graph = await LoadSplit((1, 2, 0, 12), (1, 3, 0, 4)); Equal(12, VotesBetween(graph!, 1, 2)); Equal(4, VotesBetween(graph!, 1, 3)); }
    private static int VotesBetween(PairGraphIndex graph, long from, long to) {
        var edges = graph.EdgesAt(Node(graph, from));
        for (var i = 0; i < edges.Length; i++) {
            if (graph.IdAt(edges.Neighbour(i)) == to) { return (int)edges.Weight(i); }
        }
        Fail($"no edge from {from} to {to}");
        return 0;
    }
    private RecoGraphCache Cache(string path) => new(new RecoGraphOptions(path, _dir), NullLogger<RecoGraphCache>.Instance);
    private async Task<PairGraphIndex?> Load(params (long A, long B, int Votes)[] pairs) => await LoadSplit([.. pairs.Select(p => (p.A, p.B, p.Votes, 0))]);
    private async Task<PairGraphIndex?> LoadSplit(params (long A, long B, int AniList, int Mal)[] pairs) {
        var path = Combine(_dir, "reco-edges.db");
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False")) {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE pair (
                    a_id INTEGER NOT NULL, b_id INTEGER NOT NULL,
                    anilist_votes INTEGER NOT NULL DEFAULT 0, mal_votes INTEGER NOT NULL DEFAULT 0,
                    directions INTEGER NOT NULL DEFAULT 1, PRIMARY KEY (a_id, b_id)) WITHOUT ROWID;
                """ + $"""
                INSERT INTO pair (a_id, b_id, anilist_votes, mal_votes) VALUES
                {string.Join(",", pairs.Select(p => $"({p.A}, {p.B}, {p.AniList}, {p.Mal})"))};
                """;
            cmd.ExecuteNonQuery();
        }
        return await Cache(path).GetAsync();
    }
    private static int Node(PairGraphIndex graph, long id) {
        True(graph.TryGetNode(id, out var node), $"series {id} is not in the graph");
        return node;
    }
    private static long[] Neighbours(PairGraphIndex graph, long id) {
        var edges = graph.EdgesAt(Node(graph, id));
        var ids = new long[edges.Length];
        for (var i = 0; i < edges.Length; i++) { ids[i] = graph.IdAt(edges.Neighbour(i)); }
        return ids;
    }
    public void Dispose() {
        SqliteConnection.ClearAllPools();
        _dir.Dispose();}
}
