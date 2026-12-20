namespace Maki.Metadata.Tests;
public class TasteClustersTests {
    private static float[] Unit(params float[] values) { EmbeddingMath.NormalizeInPlace(values); return values; }
    [Fact] public void Two_orthogonal_tastes_split_cleanly_and_keep_their_weight_shares() {
        var seeds = new List<(long Id, float[] Vec, double Weight)>();
        for (var i = 1; i <= 16; i++) { seeds.Add((i, Unit(1f, 0.05f * (i % 3), 0f, 0f), 1.0)); }
        for (var i = 101; i <= 104; i++) { seeds.Add((i, Unit(0f, 0f, 1f, 0.05f * (i % 2)), 1.0)); }
        var clusters = TasteClusters.Build(seeds, maxClusters: 4, minSeeds: 3, minShare: 0.08, mergeCosine: 0.85);
        Equal(2, clusters.Count);
        Equal(16, clusters[0].SeedIds.Count);
        Equal(4, clusters[1].SeedIds.Count);
        InRange(clusters[0].Share, 0.79, 0.81);
        InRange(clusters[1].Share, 0.19, 0.21);
        True(EmbeddingMath.Cosine(clusters[0].Centroid, Unit(1f, 0f, 0f, 0f)) > 0.99f);
        True(EmbeddingMath.Cosine(clusters[1].Centroid, Unit(0f, 0f, 1f, 0f)) > 0.99f);
    }
    [Fact] public void Single_taste_shelf_collapses_to_one_cluster() {
        var seeds = Enumerable.Range(1, 12).Select(i => ((long)i, Unit(1f, 0.05f * i, 0f, 0f), 1.0)).ToList();
        var clusters = TasteClusters.Build(seeds, maxClusters: 4, minSeeds: 3, minShare: 0.08, mergeCosine: 0.85);
        Single(clusters);
        Equal(12, clusters[0].SeedIds.Count);
        Equal(1.0, clusters[0].Share, precision: 6);
    }
    [Fact] public void Small_outlier_group_below_min_seeds_folds_into_main_cluster() {
        var seeds = Enumerable.Range(1, 10).Select(i => ((long)i, Unit(1f, 0f, 0f, 0f), 1.0)).Concat(Enumerable.Range(100, 2).Select(i => ((long)i, Unit(0f, 0f, 1f, 0f), 1.0))).ToList();
        var clusters = TasteClusters.Build(seeds, maxClusters: 4, minSeeds: 3, minShare: 0.08, mergeCosine: 0.85);
        Single(clusters);
        Equal(12, clusters[0].SeedIds.Count);
    }
    [Fact] public void Mixture_lifts_minority_taste_while_keeping_majority_ahead_by_log_prior_odds() {
        float[][] channels =
        [[float.NegativeInfinity, 0f, 0.75f, 0.10f, 0.50f], [float.NegativeInfinity, 0f, 0.10f, 0.75f, 0.50f],];
        double[] shares = [0.80, 0.20];
        const double tau = 0.15;
        var combined = TasteClusters.CombineMixture(channels, shares, rows: 5, temperature: tau);
        True(float.IsNegativeInfinity(combined[0]));
        Equal(0f, combined[1]);
        Equal(0.50f, combined[4], precision: 4);
        InRange(combined[2], 0.70f, 0.73f);
        InRange(combined[3], 0.50f, 0.54f);
        True(combined[2] > combined[3]);
        True(combined[3] > 0.50f);
    }
    [Fact] public void Build_is_deterministic_regardless_of_input_order() {
        var seeds = new List<(long Id, float[] Vec, double Weight)>();
        for (var i = 1; i <= 10; i++) { seeds.Add((i, Unit(1f, 0.1f * (i % 4), 0f, 0f), 1.0 + (i % 3) * 0.2)); }
        for (var i = 50; i <= 54; i++) { seeds.Add((i, Unit(0f, 0f, 1f, 0.1f * (i % 3)), 1.0)); }
        var forward = TasteClusters.Build(seeds, 3, 3, 0.08, 0.85);
        var reversed = TasteClusters.Build(seeds.AsEnumerable().Reverse().ToList(), 3, 3, 0.08, 0.85);
        Equal(forward.Count, reversed.Count);
        for (var c = 0; c < forward.Count; c++) { Equal(forward[c].SeedIds, reversed[c].SeedIds); Equal(forward[c].Share, reversed[c].Share, precision: 6); }
    }
    [Fact] public void ClusterSides_discovers_minority_taste_in_vector_index_and_classifies_candidates() {
        const int count = 13;
        const int textDim = 8;
        const int tasteDim = 4;
        var textData = new sbyte[count * textDim];
        var textScales = new float[count];
        var tasteData = new sbyte[count * tasteDim];
        var tasteScales = new float[count];
        var ids = new long[count];
        for (var i = 0; i < count; i++) {
            ids[i] = 1000 + i;
            textScales[i] = EmbeddingMath.Quantize([1f, 0, 0, 0, 0, 0, 0, 0], textData.AsSpan(i * textDim, textDim));
            if (i < 8) { tasteScales[i] = EmbeddingMath.Quantize(Unit(1f, 0.05f * (i % 2), 0f, 0f), tasteData.AsSpan(i * tasteDim, tasteDim)); }
            else if (i < 12) { tasteScales[i] = EmbeddingMath.Quantize(Unit(0f, 0f, 1f, 0.05f * (i % 2)), tasteData.AsSpan(i * tasteDim, tasteDim)); }
        }
        var tasteLayer = TasteLayer.FromRows(tasteData, tasteScales, tasteDim);
        var columns = new VectorIndexColumns(new int[count], new float[count], new int[count], new byte[count], new byte[count], JaggedInts.From(new int[count][]), JaggedInts.From(new int[count][]), JaggedInts.From(new int[count][]), new int[count], PackedTags.From(new byte[]?[count]), new byte[count], [.. Enumerable.Repeat(VectorIndex.Unknown, count)]);
        var vocab = new VectorIndexVocabularies(new Dictionary<string, byte>(), new Dictionary<string, byte>(), new Dictionary<string, int>(), new Dictionary<string, int>(), new Dictionary<string, int[]>(), new Dictionary<string, byte>());
        var index = VectorIndex.FromQuantized(ids, textData, textScales, textDim, columns, vocab, tasteLayer);
        var seeds = ids.Take(7).Concat(ids.Skip(8).Take(3)).ToList();
        var (sides, keyOfRow) = ShelfLanes.ClusterSides(index, seeds, null, minShare: 0.05, maxSides: 3, mergeCosine: 0.78);
        var side = Single(sides);
        Equal([1008L, 1009L, 1010L], side.Ids);
        Equal(side.Key, keyOfRow(11));
        NotEqual(side.Key, keyOfRow(7));
        Null(keyOfRow(12));
    }
    [Fact] public void The_whole_shelf_page_ships_with_blind_spot_lanes_and_feel_vectors() { True(RecommenderTuning.Default.LanesHybrid); False(RecommenderTuning.Default.LanesCluster); True(RecommenderTuning.Default.UseFeelVectors); }
    [Fact] public void HybridSides_preserves_explicit_type_lanes_and_splits_dominant_bucket_by_taste() {
        const int count = 15;
        const int textDim = 8;
        const int tasteDim = 4;
        var textData = new sbyte[count * textDim];
        var textScales = new float[count];
        var tasteData = new sbyte[count * tasteDim];
        var tasteScales = new float[count];
        var ids = new long[count];
        var types = new byte[count];
        var genres = new int[count][];
        for (var i = 0; i < count; i++) {
            ids[i] = 2000 + i;
            if (i <= 6) { types[i] = 0; genres[i] = []; textScales[i] = EmbeddingMath.Quantize([1f, 0, 0, 0, 0, 0, 0, 0], textData.AsSpan(i * textDim, textDim)); tasteScales[i] = EmbeddingMath.Quantize(Unit(1f, 0.05f * (i % 2), 0f, 0f), tasteData.AsSpan(i * tasteDim, tasteDim)); }
            else if (i <= 9) { types[i] = 0; genres[i] = []; textScales[i] = EmbeddingMath.Quantize([0, 1f, 0, 0, 0, 0, 0, 0], textData.AsSpan(i * textDim, textDim)); tasteScales[i] = EmbeddingMath.Quantize(Unit(0f, 0f, 1f, 0.05f * (i % 2)), tasteData.AsSpan(i * tasteDim, tasteDim)); }
            else if (i <= 12) { types[i] = 1; genres[i] = [1]; textScales[i] = EmbeddingMath.Quantize([0, 0, 1f, 0, 0, 0, 0, 0], textData.AsSpan(i * textDim, textDim)); tasteScales[i] = EmbeddingMath.Quantize(Unit(0f, 1f, 0f, 0.05f * (i % 2)), tasteData.AsSpan(i * tasteDim, tasteDim)); }
            else if (i == 13) { types[i] = 0; genres[i] = []; textScales[i] = EmbeddingMath.Quantize([0, 1f, 0, 0, 0, 0, 0, 0], textData.AsSpan(i * textDim, textDim)); tasteScales[i] = EmbeddingMath.Quantize(Unit(0f, 0f, 1f, 0f), tasteData.AsSpan(i * tasteDim, tasteDim)); }
            else { types[i] = 0; genres[i] = []; textScales[i] = EmbeddingMath.Quantize([0, 1f, 0, 0, 0, 0, 0, 0], textData.AsSpan(i * textDim, textDim)); }
        }
        var tasteLayer = TasteLayer.FromRows(tasteData, tasteScales, tasteDim);
        var columns = new VectorIndexColumns(new int[count], new float[count], new int[count], types, new byte[count], JaggedInts.From(genres), JaggedInts.From(new int[count][]), JaggedInts.From(new int[count][]), new int[count], PackedTags.From(new byte[]?[count]), new byte[count], [.. Enumerable.Repeat(VectorIndex.Unknown, count)]);
        var vocab = new VectorIndexVocabularies(new Dictionary<string, byte> { ["manga"] = 0, ["manhwa"] = 1 }, new Dictionary<string, byte>(), new Dictionary<string, int> { ["Action"] = 0, ["Romance"] = 1 }, new Dictionary<string, int>(), new Dictionary<string, int[]>(), new Dictionary<string, byte>());
        var index = VectorIndex.FromQuantized(ids, textData, textScales, textDim, columns, vocab, tasteLayer);
        var mixedSeeds = ids.Take(13).ToList();
        var (mixedSides, mixedKeyOfRow) = ShelfLanes.HybridSides(index, mixedSeeds, null, minShare: 0.05, maxSides: 3, mergeCosine: 0.55);
        var explicitManhwa = Single(mixedSides);
        Equal(new ShelfLanes.Key(1, 2), explicitManhwa.Key);
        Equal([2010L, 2011L, 2012L], explicitManhwa.Ids);
        Equal(explicitManhwa.Key, mixedKeyOfRow(10));
        var blindSpotSeeds = ids.Take(10).ToList();
        var (blindSpotSides, blindSpotKeyOfRow) = ShelfLanes.HybridSides(index, blindSpotSeeds, null, minShare: 0.05, maxSides: 3, mergeCosine: 0.55);
        var blindSpotSub = Single(blindSpotSides);
        Equal(0, blindSpotSub.Key.Type);
        True(blindSpotSub.Key.Bucket >= 100);
        Equal([2007L, 2008L, 2009L], blindSpotSub.Ids);
        Equal(blindSpotSub.Key, blindSpotKeyOfRow(13));
        Equal(blindSpotSub.Key, blindSpotKeyOfRow(14));
        NotEqual(blindSpotSub.Key, blindSpotKeyOfRow(0));
        var tuning = RecommenderTuning.Default with { LanesMinShare = 0.05, LanesMaxSides = 3, LanesClusterMerge = 0.55 };
        var (withTaste, _) = SemanticRecommender.LaneSides(index, blindSpotSeeds, null, tuning, taste: true);
        var (withoutTaste, plainKeyOfRow) = SemanticRecommender.LaneSides(index, blindSpotSeeds, null, tuning, taste: false);
        Single(withTaste);
        Empty(withoutTaste);
        Equal(ShelfLanes.KeyOf(index, 13), plainKeyOfRow(13));
    }
}
