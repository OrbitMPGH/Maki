namespace Maki.Metadata.Tests;
public class CoReadGraphTests : IDisposable {
    private readonly string _dir;
    public CoReadGraphTests() { _dir = Path.Combine(Path.GetTempPath(), "maki-coread-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_dir); }
    [Fact] public async Task NoFile_IsNotAnError_ItIsJustNoGraph() { var cache = new CoReadCache(new CoReadOptions(Path.Combine(_dir, "nothing-here.db"), _dir), NullLogger<CoReadCache>.Instance); Assert.Null(await cache.GetAsync()); }
    [Fact] public async Task AnUnreadableFile_DegradesToNoGraph() { var path = Path.Combine(_dir, "corrupt.db"); await File.WriteAllTextAsync(path, "this is not a database"); Assert.Null(await Cache(path).GetAsync()); }
    [Fact] public async Task PairsAreLoadedInBothDirections() { var graph = await Load((1, 2, 0.5f), (1, 3, 0.25f)); Assert.Equal(3, graph!.Count); Assert.Equal(4, graph.EdgeCount); Assert.Equal(2, graph.DegreeAt(Node(graph, 1))); Assert.Equal([1L], Neighbours(graph, 2)); }
    [Fact] public async Task StrengthSurvivesTheRoundTripAsAFloat() { var graph = await Load((1, 2, 0.0125f)); var node = Node(graph!, 1); Assert.Equal(0.0125f, graph!.EdgesAt(node).Weight(0), 5); }
    [Fact] public async Task SelfPairsAreDropped() { var graph = await Load((1, 1, 0.9f), (1, 2, 0.4f)); Assert.Equal(2, graph!.Count); Assert.Equal([2L], Neighbours(graph, 1)); }
    [Fact] public async Task NonFiniteAndZeroStrengthsAreDropped() { var graph = await Load((1, 2, float.NaN), (1, 3, 0f), (1, 4, 0.3f)); Assert.Equal([4L], Neighbours(graph!, 1)); }
    [Fact] public async Task ScoresSumAcrossSeedsAndNormalizeToTheBest() { var graph = await Load((1, 5, 0.4f), (2, 5, 0.4f), (1, 4, 0.4f)); var scores = CoReadScorer.Score(graph!, [1L, 2L], null, CoReadTuning.Default); Assert.Equal(1.0, scores[5], 5); Assert.Equal(0.5, scores[4], 5); }
    [Fact] public async Task SeedsAreNeverScoredAsCandidates() { var graph = await Load((1, 2, 0.9f), (1, 3, 0.2f)); var scores = CoReadScorer.Score(graph!, [1L, 2L], null, CoReadTuning.Default); Assert.DoesNotContain(1L, scores.Keys); Assert.DoesNotContain(2L, scores.Keys); Assert.Contains(3L, scores.Keys); }
    [Fact] public async Task SeedWeightsScaleContributions() {
        var graph = await Load((1, 10, 0.5f), (2, 20, 0.5f));
        var scores = CoReadScorer.Score(graph!, [1L, 2L], new Dictionary<long, double> { [1] = 1.0, [2] = 0.25 }, CoReadTuning.Default);
        Assert.Equal(1.0, scores[10], 5); Assert.Equal(0.25, scores[20], 5);
    }
    [Fact] public async Task StrongestSeedIsTheLargestWeightedContribution() {
        var graph = await Load((1, 5, 0.6f), (2, 5, 0.3f), (1, 4, 0.4f)); var strongest = new Dictionary<long, long>();
        CoReadScorer.Score(graph!, [1L, 2L], new Dictionary<long, double> { [1] = 0.5, [2] = 2.0 }, CoReadTuning.Default, strongest);
        Assert.Equal(2L, strongest[5]); Assert.Equal(1L, strongest[4]);
    }
    [Fact] public async Task SeedsForListsEverySupportingSeedStrongestFirst() {
        var graph = await Load((1, 5, 0.6f), (2, 5, 0.3f), (3, 5, 0.2f), (1, 4, 0.4f));
        var weights = new Dictionary<long, double> { [1] = 0.5, [2] = 2.0, [3] = 1.0 };
        var strongest = new Dictionary<long, long>(); CoReadScorer.Score(graph!, [1L, 2L, 3L], weights, CoReadTuning.Default, strongest);
        var seeds = CoReadScorer.SeedsFor(graph!, [1L, 2L, 3L], weights, CoReadTuning.Default, new HashSet<long> { 5 });
        Assert.Equal([2L, 1L, 3L], seeds[5]); Assert.Equal(strongest[5], seeds[5][0]); Assert.DoesNotContain(4L, seeds.Keys);
    }
    [Fact] public async Task SeedsForKeepsOnlySeedsCarryingTheMinimumShare() {
        var graph = await Load((1, 5, 0.6f), (2, 5, 0.3f), (3, 5, 0.2f));
        var weights = new Dictionary<long, double> { [1] = 0.5, [2] = 2.0, [3] = 1.0 };
        var quarter = CoReadScorer.SeedsFor(graph!, [1L, 2L, 3L], weights, CoReadTuning.Default, new HashSet<long> { 5 }, minShare: 0.25);
        var most = CoReadScorer.SeedsFor(graph!, [1L, 2L, 3L], weights, CoReadTuning.Default, new HashSet<long> { 5 }, minShare: 0.6);
        Assert.Equal([2L, 1L], quarter[5]); Assert.Empty(most[5]);
    }
    [Fact] public async Task DegreeDoesNotPenalize_BecauseTheStrengthAlreadyDividedByPopularity() {
        var pairs = new List<(long, long, float)> { (1, 100, 0.5f), (1, 200, 0.5f) };
        for (var i = 0; i < 200; i++) { pairs.Add((100, 1000 + i, 0.1f)); }
        var graph = await Load([.. pairs]); var scores = CoReadScorer.Score(graph!, [1L], null, CoReadTuning.Default); Assert.True(graph!.DegreeAt(Node(graph, 100)) > 200); Assert.Equal(1, graph.DegreeAt(Node(graph, 200)));
        Assert.Equal(scores[100], scores[200], 5);
    }
    [Fact] public async Task MinStrengthExcludesWeakEdges() {
        var graph = await Load((1, 2, 0.5f), (1, 3, 0.01f));
        var scores = CoReadScorer.Score(graph!, [1L], null, CoReadTuning.Default with { MinStrength = 0.1 });
        Assert.Contains(2L, scores.Keys); Assert.DoesNotContain(3L, scores.Keys);
    }
    [Fact] public async Task NoSeedInTheGraph_ScoresNothing() { var graph = await Load((1, 2, 0.5f)); Assert.Empty(CoReadScorer.Score(graph!, [999L], null, CoReadTuning.Default)); }
    [Fact] public void Injection_RespectsTheCorroborationFloorAndTheCap() {
        var cosines = new[] { new float[10] };
        Array.Fill(cosines[0], 0.5f);
        var byRow = new Dictionary<int, double> { [1] = 1.0, [2] = 0.9, [3] = 0.5, [4] = 0.8 };
        var tuning = CoReadTuning.Default with { MinInjectedScore = 0.7, MaxInjected = 2 };
        var injected = SemanticRecommender.InjectCoReadCandidates(cosines, [], [], byRow, tuning); Assert.Equal(2, injected.Count); Assert.Contains(1, injected); Assert.Contains(2, injected);
    }
    [Fact] public void Injection_SkipsRowsThatFailedTheFilters() {
        var cosines = new[] { new float[5] };
        Array.Fill(cosines[0], 0.5f); cosines[0][2] = float.NegativeInfinity;
        var byRow = new Dictionary<int, double> { [2] = 1.0, [3] = 1.0 };
        var injected = SemanticRecommender.InjectCoReadCandidates(cosines, [], [], byRow, CoReadTuning.Default); Assert.Equal([3], injected);
    }
    [Fact] public void Injection_DoesNotSpendItsCapOnRowsAnotherChannelAlreadyBroughtIn() {
        var cosines = new[] { new float[10] };
        Array.Fill(cosines[0], 0.5f);
        var byRow = new Dictionary<int, double> { [1] = 1.0, [2] = 1.0, [3] = 1.0 };
        var injected = SemanticRecommender.InjectCoReadCandidates(cosines, pooled: [1], alreadyInjected: [2], byRow, CoReadTuning.Default); Assert.Equal([3], injected);
    }
    [Fact] public void HybridScore_AddsTheTwoCrowdTermsSeparately() {
        var w = new EmbeddingMath.Weights(Graph: 0.6, CoRead: 0.4); var neither = EmbeddingMath.HybridScore(0.5, 0, 0, false, 0, 0, 0.5, w); var both = EmbeddingMath.HybridScore(0.5, 0, 0, false, 0, 0, 0.5, w, 1.0, 1.0);
        var graphOnly = EmbeddingMath.HybridScore(0.5, 0, 0, false, 0, 0, 0.5, w, 1.0, 0); var coReadOnly = EmbeddingMath.HybridScore(0.5, 0, 0, false, 0, 0, 0.5, w, 0, 1.0); Assert.True(graphOnly > neither);
        Assert.True(coReadOnly > neither); Assert.Equal((graphOnly - neither) + (coReadOnly - neither), both - neither, 5);
    }
    [Fact] public void HybridScore_CostsNothingWhenThereIsNoEvidence() { var w = new EmbeddingMath.Weights(Graph: 0.6, CoRead: 0.4); Assert.Equal(EmbeddingMath.HybridScore(0.5, 0.2, 0.3, true, 70, 0, 0.5, w), EmbeddingMath.HybridScore(0.5, 0.2, 0.3, true, 70, 0, 0.5, w, 0, 0), 10); }
    private CoReadCache Cache(string path) => new(new CoReadOptions(path, _dir), NullLogger<CoReadCache>.Instance);
    private async Task<PairGraphIndex?> Load(params (long A, long B, float Strength)[] pairs) {
        var path = Path.Combine(_dir, "coread-edges.db");
        if (File.Exists(path)) { SqliteConnection.ClearAllPools(); File.Delete(path); }
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False")) {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE pair (
                    a_id INTEGER NOT NULL, b_id INTEGER NOT NULL,
                    support INTEGER NOT NULL DEFAULT 3, strength REAL NOT NULL,
                    PRIMARY KEY (a_id, b_id)) WITHOUT ROWID;
                """ + $"""
                INSERT INTO pair (a_id, b_id, strength) VALUES
                {string.Join(",", pairs.Select(p =>
                    $"({p.A}, {p.B}, {(float.IsNaN(p.Strength) ? "'nan'" : p.Strength.ToString("R", System.Globalization.CultureInfo.InvariantCulture))})"))};
                """;
            cmd.ExecuteNonQuery();
        }
        return await Cache(path).GetAsync();
    }
    private static int Node(PairGraphIndex graph, long id) {
        Assert.True(graph.TryGetNode(id, out var node), $"series {id} is not in the graph");
        return node;
    }
    private static long[] Neighbours(PairGraphIndex graph, long id) {
        var edges = graph.EdgesAt(Node(graph, id)); var ids = new long[edges.Length];
        for (var i = 0; i < edges.Length; i++) { ids[i] = graph.IdAt(edges.Neighbour(i)); }
        return ids;
    }
    public void Dispose() {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) {
        }
    }
}
