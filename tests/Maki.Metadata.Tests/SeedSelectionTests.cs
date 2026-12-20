namespace Maki.Metadata.Tests;
public class SeedSelectionTests {
    private const int Dim = 8;
    private static Dictionary<long, float[]> Library() {
        var seeds = new Dictionary<long, float[]> { [1] = Axis(5), [2] = Axis(6), };
        for (var i = 0; i < 8; i++) { seeds[10 + i] = Nudge(Axis(0), 1 + (i % 3), 0.05f + (i * 0.01f)); }
        return seeds;
    }
    [Fact] public void Farthest_SpendsBothQueriesOnTheOutliers_AndNoneOnWhatTheLibraryIsAbout() {
        var picked = SemanticRecommender.PickRepresentativeSeeds(Library(), null, new RecommenderTuning { MaxSeedQueries = 2, SeedSelection = SeedSelection.Farthest });
        Assert.Equal([1L, 2L], picked);
    }
    [Fact] public void Medoid_PicksTheClusterTheLibraryActuallyIs() {
        var picked = SemanticRecommender.PickRepresentativeSeeds(Library(), null, new RecommenderTuning { MaxSeedQueries = 2, SeedSelection = SeedSelection.Medoid });
        Assert.Equal(2, picked.Count); Assert.Contains(picked, id => id >= 10);
    }
    [Fact] public void Weight_SpendsEveryQueryOnNearDuplicates_WhichIsWhyFarthestExists() {
        var weights = Library().Keys.ToDictionary(id => id, id => id >= 10 ? 1.8 : 0.4);
        var picked = SemanticRecommender.PickRepresentativeSeeds(Library(), weights, new RecommenderTuning { MaxSeedQueries = 4, SeedSelection = SeedSelection.Weight });
        Assert.All(picked, id => Assert.True(id >= 10));
    }
    [Fact] public void WeightedFarthest_LetsTasteSteerTheWholeWalk_NotOnlyItsStart() {
        var seeds = new Dictionary<long, float[]> { [1] = Axis(0), [2] = Axis(6) };
        for (var i = 0; i < 6; i++) { seeds[10 + i] = Nudge(Axis(0), 1 + (i % 3), 0.5f + (i * 0.05f)); }
        var weights = seeds.Keys.ToDictionary(id => id, id => id == 2 ? 0.05 : 1.8);
        var plain = SemanticRecommender.PickRepresentativeSeeds(seeds, weights, new RecommenderTuning { MaxSeedQueries = 2 });
        var weighted = SemanticRecommender.PickRepresentativeSeeds(seeds, weights, new RecommenderTuning { MaxSeedQueries = 2, SeedSelection = SeedSelection.WeightedFarthest });
        Assert.Contains(2L, plain); Assert.DoesNotContain(2L, weighted);
    }
    [Theory] [InlineData(SeedSelection.Farthest)]
    [InlineData(SeedSelection.Weight)]
    [InlineData(SeedSelection.Medoid)]
    [InlineData(SeedSelection.WeightedFarthest)]
    public void EverySeedIsQueriedBelowTheCap_SoTheStrategyCannotMatterThere(SeedSelection selection) {
        var seeds = Library();
        var picked = SemanticRecommender.PickRepresentativeSeeds(seeds, null, new RecommenderTuning { MaxSeedQueries = 32, SeedSelection = selection });
        Assert.Equal(seeds.Count, picked.Count); Assert.Equal(seeds.Keys.Order(), picked.Order());
    }
    [Theory] [InlineData(SeedSelection.Farthest)]
    [InlineData(SeedSelection.Medoid)]
    [InlineData(SeedSelection.WeightedFarthest)]
    public void SelectionIsDeterministic_BecauseAPoolCacheKeyPromisesItIs(SeedSelection selection) {
        var tuning = new RecommenderTuning { MaxSeedQueries = 3, SeedSelection = selection };
        Assert.Equal(SemanticRecommender.PickRepresentativeSeeds(Library(), null, tuning), SemanticRecommender.PickRepresentativeSeeds(Library(), null, tuning));
    }
    [Fact] public void Medoid_StillReturnsAFullBudget_WhenAClusterComesOutEmpty() {
        var seeds = new Dictionary<long, float[]> { [1] = Axis(0), [2] = Nudge(Axis(0), 1, 0.01f), [3] = Nudge(Axis(0), 1, 0.02f), [4] = Nudge(Axis(0), 1, 0.03f), [5] = Nudge(Axis(0), 1, 0.04f), };
        var picked = SemanticRecommender.PickRepresentativeSeeds(seeds, null, new RecommenderTuning { MaxSeedQueries = 4, SeedSelection = SeedSelection.Medoid });
        Assert.Equal(4, picked.Count); Assert.Equal(4, picked.Distinct().Count());
    }
    private static float[] Axis(int i) { var v = new float[Dim]; v[i] = 1f; return v; }
    private static float[] Nudge(float[] v, int axis, float amount) { var copy = (float[])v.Clone(); copy[axis] += amount; EmbeddingMath.NormalizeInPlace(copy); return copy; }
}
