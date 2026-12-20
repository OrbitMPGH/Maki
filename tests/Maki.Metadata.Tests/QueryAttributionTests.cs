namespace Maki.Metadata.Tests;
public class QueryAttributionTests {
    private const int Dim = 32;
    [Fact] public void MeasureQueries_MeasuresSurvivorsOnly() {
        var cosines = new[] {
            new[] { 0.2f, float.NegativeInfinity, 0.4f, 0.6f, float.NegativeInfinity },
        };
        var scale = SemanticRecommender.MeasureQueries(cosines, cosines[0].Length)[0]; Assert.Equal(0.4, scale.Mean, 6); Assert.Equal(Math.Sqrt(((0.2 - 0.4) * (0.2 - 0.4)) + ((0.6 - 0.4) * (0.6 - 0.4))) / Math.Sqrt(3), scale.Deviation, 6);
    }
    [Fact] public void MeasureQueries_ReportsNoDeviation_ForAChannelThatSaysNothing() {
        var flat = SemanticRecommender.MeasureQueries([[0.5f, 0.5f, 0.5f]], 3)[0]; var empty = SemanticRecommender.MeasureQueries([[float.NegativeInfinity, float.NegativeInfinity]], 2)[0]; Assert.Equal(0.5, flat.Mean, 6);
        Assert.Equal(0, flat.Deviation); Assert.Equal(0, empty.Mean); Assert.Equal(0, empty.Deviation);
    }
    [Fact] public void TheCentroidChannelOutscoresEverySeedChannelOnAverage_WhichIsTheWholeProblem() {
        var rng = new Random(7);
        var seeds = new[] { Cone(rng), Cone(rng), Cone(rng), Cone(rng) };
        var candidates = new float[400][];
        for (var i = 0; i < candidates.Length; i++) { candidates[i] = Cone(rng); }
        var centroid = EmbeddingMath.WeightedMean([.. seeds.Select(s => (s, 1.0))])!;
        var queries = new[] { centroid }.Concat(seeds).ToArray();
        var cosines = new float[queries.Length][];
        for (var q = 0; q < queries.Length; q++) {
            cosines[q] = new float[candidates.Length];
            for (var i = 0; i < candidates.Length; i++) { cosines[q][i] = EmbeddingMath.Cosine(queries[q], candidates[i]); }
        }
        var scales = SemanticRecommender.MeasureQueries(cosines, candidates.Length);
        Assert.All(scales.Skip(1), seed => Assert.True(scales[0].Mean > seed.Mean, $"centroid mean {scales[0].Mean:F3} should sit above seed mean {seed.Mean:F3}"));
        var ratio = scales[0].Mean / scales.Skip(1).Average(s => s.Mean); Assert.InRange(ratio, 1.05, 1.60);
    }
    [Fact] public void AttributionCutoff_PassesTheMarginThrough_WhenItIsAbsolute() {
        var tuning = RecommenderTuning.Default with { AttributionScale = AttributionScale.Absolute, AttributionMargin = 1.25, };
        Assert.Equal(1.25, SemanticRecommender.AttributionCutoff([0.1, 5.0, -2.0], tuning)); Assert.Equal(1.25, SemanticRecommender.AttributionCutoff([], tuning));
    }
    [Fact] public void AttributionCutoff_ReadsTheMarginAsStandardDeviations_WhenItIsPoolRelative() {
        var pool = new[] { 0.0, 1.0, 2.0, 3.0, 4.0 };
        var tuning = RecommenderTuning.Default with { AttributionScale = AttributionScale.PoolRelative };
        Assert.Equal(2.0, SemanticRecommender.AttributionCutoff(pool, tuning with { AttributionMargin = 0 }), 6);
        Assert.Equal(2 + Math.Sqrt(2), SemanticRecommender.AttributionCutoff(pool, tuning with { AttributionMargin = 1 }), 6);
    }
    [Fact] public void AttributionCutoff_NeverDropsBelowZero_AndNamesNobodyWhenNothingStandsOut() {
        var tuning = RecommenderTuning.Default with { AttributionScale = AttributionScale.PoolRelative };
        Assert.Equal(0, SemanticRecommender.AttributionCutoff([-5.0, -4.0, -3.0, -2.0], tuning with { AttributionMargin = 0 }));
        Assert.Equal(double.PositiveInfinity, SemanticRecommender.AttributionCutoff([1.5, 1.5, 1.5], tuning with { AttributionMargin = 0 }));
        Assert.Equal(double.PositiveInfinity, SemanticRecommender.AttributionCutoff([], tuning));
    }
    [Fact] public void FeelQueries_LeadWithTheChosenSeed_ThenOtherTitledSeedsThatClearTheCutoff() {
        List<SemanticRecommender.SeedQuery> queries =
        [new([], 1, null, IsCentroid: true), new([], 1, "A", IsCentroid: false, SeedId: 1), new([], 1, "B", IsCentroid: false, SeedId: 2), new([], 1, null, IsCentroid: false, SeedId: 3), new([], 1, "D", IsCentroid: false, SeedId: 4), new([], 1, "E", IsCentroid: false, SeedId: 5),];
        float[][] cosines = [[0.5f], [0.9f], [0.65f], [0.95f], [0.55f], [0.75f]]; Assert.Equal([1, 5, 2], SemanticRecommender.FeelQueries(cosines, null, queries, 0, 1, 0.4, 0.1));
        Assert.Empty(SemanticRecommender.FeelQueries(cosines, null, queries, 0, 1, 0.4, 0.4));
    }
    private static float[] Cone(Random rng) {
        var v = new float[Dim];
        for (var i = 0; i < Dim; i++) { v[i] = (float)(rng.NextDouble() - 0.5); }
        v[0] += 1.4f; v[1] += 1.0f; EmbeddingMath.NormalizeInPlace(v); return v;
    }
}
