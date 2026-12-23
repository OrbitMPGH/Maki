using Maki.Metadata.Embedding;
using Maki.Metadata.Taste;
using Xunit;

namespace Maki.Metadata.Tests;

public class TasteClustersTests
{
    private static float[] Unit(params float[] values)
    {
        EmbeddingMath.NormalizeInPlace(values);
        return values;
    }

    [Fact]
    public void Two_orthogonal_tastes_split_cleanly_and_keep_their_weight_shares()
    {
        var seeds = new List<(long Id, float[] Vec, double Weight)>();
        for (var i = 1; i <= 16; i++)
        {
            seeds.Add((i, Unit(1f, 0.05f * (i % 3), 0f, 0f), 1.0));
        }

        for (var i = 101; i <= 104; i++)
        {
            seeds.Add((i, Unit(0f, 0f, 1f, 0.05f * (i % 2)), 1.0));
        }

        var clusters = TasteClusters.Build(seeds, maxClusters: 4, minSeeds: 3, minShare: 0.08, mergeCosine: 0.85);

        Assert.Equal(2, clusters.Count);
        Assert.Equal(16, clusters[0].SeedIds.Count);
        Assert.Equal(4, clusters[1].SeedIds.Count);
        Assert.InRange(clusters[0].Share, 0.79, 0.81);
        Assert.InRange(clusters[1].Share, 0.19, 0.21);
        Assert.True(EmbeddingMath.Cosine(clusters[0].Centroid, Unit(1f, 0f, 0f, 0f)) > 0.99f);
        Assert.True(EmbeddingMath.Cosine(clusters[1].Centroid, Unit(0f, 0f, 1f, 0f)) > 0.99f);
    }

    [Fact]
    public void Single_taste_shelf_collapses_to_one_cluster()
    {
        var seeds = Enumerable.Range(1, 12)
            .Select(i => ((long)i, Unit(1f, 0.05f * i, 0f, 0f), 1.0))
            .ToList();

        var clusters = TasteClusters.Build(seeds, maxClusters: 4, minSeeds: 3, minShare: 0.08, mergeCosine: 0.85);

        Assert.Single(clusters);
        Assert.Equal(12, clusters[0].SeedIds.Count);
        Assert.Equal(1.0, clusters[0].Share, precision: 6);
    }

    [Fact]
    public void Small_outlier_group_below_min_seeds_folds_into_main_cluster()
    {
        var seeds = Enumerable.Range(1, 10)
            .Select(i => ((long)i, Unit(1f, 0f, 0f, 0f), 1.0))
            .Concat(Enumerable.Range(100, 2).Select(i => ((long)i, Unit(0f, 0f, 1f, 0f), 1.0)))
            .ToList();

        var clusters = TasteClusters.Build(seeds, maxClusters: 4, minSeeds: 3, minShare: 0.08, mergeCosine: 0.85);

        Assert.Single(clusters);
        Assert.Equal(12, clusters[0].SeedIds.Count);
    }

    [Fact]
    public void Mixture_lifts_minority_taste_while_keeping_majority_ahead_by_log_prior_odds()
    {
        // Row 0: filtered (-inf), Row 1: uncovered (0, 0), Row 2: main taste match, Row 3: side taste match, Row 4: equal
        float[][] channels =
        [
            [float.NegativeInfinity, 0f, 0.75f, 0.10f, 0.50f],
            [float.NegativeInfinity, 0f, 0.10f, 0.75f, 0.50f],
        ];
        double[] shares = [0.80, 0.20];
        const double tau = 0.15;

        var combined = TasteClusters.CombineMixture(channels, shares, rows: 5, temperature: tau);

        Assert.True(float.IsNegativeInfinity(combined[0]));
        Assert.Equal(0f, combined[1]);
        Assert.Equal(0.50f, combined[4], precision: 4);
        Assert.InRange(combined[2], 0.70f, 0.73f);
        Assert.InRange(combined[3], 0.50f, 0.54f);
        Assert.True(combined[2] > combined[3]);
        Assert.True(combined[3] > 0.50f);
    }

    [Fact]
    public void Build_is_deterministic_regardless_of_input_order()
    {
        var seeds = new List<(long Id, float[] Vec, double Weight)>();
        for (var i = 1; i <= 10; i++)
        {
            seeds.Add((i, Unit(1f, 0.1f * (i % 4), 0f, 0f), 1.0 + (i % 3) * 0.2));
        }

        for (var i = 50; i <= 54; i++)
        {
            seeds.Add((i, Unit(0f, 0f, 1f, 0.1f * (i % 3)), 1.0));
        }

        var forward = TasteClusters.Build(seeds, 3, 3, 0.08, 0.85);
        var reversed = TasteClusters.Build(seeds.AsEnumerable().Reverse().ToList(), 3, 3, 0.08, 0.85);

        Assert.Equal(forward.Count, reversed.Count);
        for (var c = 0; c < forward.Count; c++)
        {
            Assert.Equal(forward[c].SeedIds, reversed[c].SeedIds);
            Assert.Equal(forward[c].Share, reversed[c].Share, precision: 6);
        }
    }

    [Fact]
    public void ClusterSides_discovers_minority_taste_in_vector_index_and_classifies_candidates()
    {
        // Rows 0..7: main taste [1,0,0,0]; Rows 8..11: side taste [0,0,1,0]; Row 12: uncovered candidate
        const int count = 13;
        const int textDim = 8;
        const int tasteDim = 4;
        var textData = new sbyte[count * textDim];
        var textScales = new float[count];
        var tasteData = new sbyte[count * tasteDim];
        var tasteScales = new float[count];
        var ids = new long[count];
        for (var i = 0; i < count; i++)
        {
            ids[i] = 1000 + i;
            textScales[i] = EmbeddingMath.Quantize([1f, 0, 0, 0, 0, 0, 0, 0], textData.AsSpan(i * textDim, textDim));
            if (i < 8)
            {
                tasteScales[i] = EmbeddingMath.Quantize(Unit(1f, 0.05f * (i % 2), 0f, 0f), tasteData.AsSpan(i * tasteDim, tasteDim));
            }
            else if (i < 12)
            {
                tasteScales[i] = EmbeddingMath.Quantize(Unit(0f, 0f, 1f, 0.05f * (i % 2)), tasteData.AsSpan(i * tasteDim, tasteDim));
            }
        }

        var tasteLayer = TasteLayer.FromRows(tasteData, tasteScales, tasteDim);
        var columns = new VectorIndexColumns(
            new int[count], new float[count], new int[count], new byte[count], new byte[count],
            JaggedInts.From(new int[count][]),
            JaggedInts.From(new int[count][]),
            JaggedInts.From(new int[count][]),
            new int[count], PackedTags.From(new byte[]?[count]), new byte[count],
            [.. Enumerable.Repeat(VectorIndex.Unknown, count)]);
        var vocab = new VectorIndexVocabularies(
            new Dictionary<string, byte>(), new Dictionary<string, byte>(),
            new Dictionary<string, int>(), new Dictionary<string, int>(),
            new Dictionary<string, int[]>(), new Dictionary<string, byte>());
        var index = VectorIndex.FromQuantized(ids, textData, textScales, textDim, columns, vocab, tasteLayer);

        // Seed on rows 0..6 (7 main) and rows 8..10 (3 side); rows 7, 11, 12 are candidate picks.
        var seeds = ids.Take(7).Concat(ids.Skip(8).Take(3)).ToList();
        var (sides, keyOfRow) = ShelfLanes.ClusterSides(index, seeds, null, minShare: 0.05, maxSides: 3, mergeCosine: 0.78);

        var side = Assert.Single(sides);
        Assert.Equal([1008L, 1009L, 1010L], side.Ids);
        Assert.Equal(side.Key, keyOfRow(11));
        Assert.NotEqual(side.Key, keyOfRow(7));
        Assert.Null(keyOfRow(12));
    }

    [Fact]
    public void The_whole_shelf_page_ships_with_blind_spot_lanes_and_feel_vectors()
    {
        Assert.True(RecommenderTuning.Default.LanesHybrid);
        Assert.False(RecommenderTuning.Default.LanesCluster);
        Assert.True(RecommenderTuning.Default.UseFeelVectors);
    }

    [Fact]
    public void HybridSides_preserves_explicit_type_lanes_and_splits_dominant_bucket_by_taste()
    {
        // Rows 0..6: manga neither, taste A [1,0,0,0]
        // Rows 7..9: manga neither, taste B [0,0,1,0] (blind spot for ShelfLanes.Sides)
        // Rows 10..12: manhwa Romance, taste C [0,1,0,0] (explicit side taste)
        // Row 13: candidate in manga neither, taste B (covered)
        // Row 14: candidate in manga neither, taste B (cold/uncovered in taste, text near taste B)
        // Row 15: candidate in manga neither, taste B, text near taste A
        const int count = 16;
        const int textDim = 8;
        const int tasteDim = 4;
        var textData = new sbyte[count * textDim];
        var textScales = new float[count];
        var tasteData = new sbyte[count * tasteDim];
        var tasteScales = new float[count];
        var ids = new long[count];
        var types = new byte[count];
        var genres = new int[count][];

        for (var i = 0; i < count; i++)
        {
            ids[i] = 2000 + i;
            if (i <= 6)
            {
                types[i] = 0; // manga
                genres[i] = [];
                textScales[i] = EmbeddingMath.Quantize([1f, 0, 0, 0, 0, 0, 0, 0], textData.AsSpan(i * textDim, textDim));
                tasteScales[i] = EmbeddingMath.Quantize(Unit(1f, 0.05f * (i % 2), 0f, 0f), tasteData.AsSpan(i * tasteDim, tasteDim));
            }
            else if (i <= 9)
            {
                types[i] = 0; // manga (same type/bucket as dominant, orthogonal taste)
                genres[i] = [];
                textScales[i] = EmbeddingMath.Quantize([0, 1f, 0, 0, 0, 0, 0, 0], textData.AsSpan(i * textDim, textDim));
                tasteScales[i] = EmbeddingMath.Quantize(Unit(0f, 0f, 1f, 0.05f * (i % 2)), tasteData.AsSpan(i * tasteDim, tasteDim));
            }
            else if (i <= 12)
            {
                types[i] = 1; // manhwa Romance
                genres[i] = [1];
                textScales[i] = EmbeddingMath.Quantize([0, 0, 1f, 0, 0, 0, 0, 0], textData.AsSpan(i * textDim, textDim));
                tasteScales[i] = EmbeddingMath.Quantize(Unit(0f, 1f, 0f, 0.05f * (i % 2)), tasteData.AsSpan(i * tasteDim, tasteDim));
            }
            else if (i == 13)
            {
                types[i] = 0;
                genres[i] = [];
                textScales[i] = EmbeddingMath.Quantize([0, 1f, 0, 0, 0, 0, 0, 0], textData.AsSpan(i * textDim, textDim));
                tasteScales[i] = EmbeddingMath.Quantize(Unit(0f, 0f, 1f, 0f), tasteData.AsSpan(i * tasteDim, tasteDim));
            }
            else
            {
                types[i] = 0;
                genres[i] = [];
                textScales[i] = EmbeddingMath.Quantize([0, 1f, 0, 0, 0, 0, 0, 0], textData.AsSpan(i * textDim, textDim));
                // Row 14 has no taste vector (scale 0) -> should classify via fallback text centroid.
                if (i == 15)
                {
                    textScales[i] = EmbeddingMath.Quantize([1f, 0, 0, 0, 0, 0, 0, 0], textData.AsSpan(i * textDim, textDim));
                    tasteScales[i] = EmbeddingMath.Quantize(Unit(0f, 0f, 1f, 0f), tasteData.AsSpan(i * tasteDim, tasteDim));
                }
            }
        }

        var tasteLayer = TasteLayer.FromRows(tasteData, tasteScales, tasteDim);
        var columns = new VectorIndexColumns(
            new int[count], new float[count], new int[count], types, new byte[count],
            JaggedInts.From(genres),
            JaggedInts.From(new int[count][]),
            JaggedInts.From(new int[count][]),
            new int[count], PackedTags.From(new byte[]?[count]), new byte[count],
            [.. Enumerable.Repeat(VectorIndex.Unknown, count)]);
        var vocab = new VectorIndexVocabularies(
            new Dictionary<string, byte> { ["manga"] = 0, ["manhwa"] = 1 },
            new Dictionary<string, byte>(),
            new Dictionary<string, int> { ["Action"] = 0, ["Romance"] = 1 },
            new Dictionary<string, int>(),
            new Dictionary<string, int[]>(),
            new Dictionary<string, byte>());
        var index = VectorIndex.FromQuantized(ids, textData, textScales, textDim, columns, vocab, tasteLayer);

        // With an explicit manhwa Romance side taste present, HybridSides keeps explicit lanes untouched.
        var mixedSeeds = ids.Take(13).ToList();
        var (mixedSides, mixedKeyOfRow) = ShelfLanes.HybridSides(index, mixedSeeds, null, minShare: 0.05, maxSides: 3, mergeCosine: 0.55);

        var explicitManhwa = Assert.Single(mixedSides);
        Assert.Equal(new ShelfLanes.Key(1, 2), explicitManhwa.Key);
        Assert.Equal([2010L, 2011L, 2012L], explicitManhwa.Ids);
        Assert.Equal(explicitManhwa.Key, mixedKeyOfRow(10));

        // When no explicit side taste exists (single-type, single-bucket blind spot), HybridSides
        // splits the dominant bucket by taste and classifies both covered and cold candidates.
        var blindSpotSeeds = ids.Take(10).ToList();
        var (blindSpotSides, blindSpotKeyOfRow) = ShelfLanes.HybridSides(index, blindSpotSeeds, null, minShare: 0.05, maxSides: 3, mergeCosine: 0.55);

        var blindSpotSub = Assert.Single(blindSpotSides);
        Assert.Equal(0, blindSpotSub.Key.Type);
        Assert.True(blindSpotSub.Key.Bucket >= 100);
        Assert.Equal([2007L, 2008L, 2009L], blindSpotSub.Ids);
        Assert.Equal(blindSpotSub.Key, blindSpotKeyOfRow(13));
        Assert.Equal(blindSpotSub.Key, blindSpotKeyOfRow(14));
        Assert.NotEqual(blindSpotSub.Key, blindSpotKeyOfRow(0));

        // A candidate scored as on its release day is placed by its text, whatever its taste vector says.
        var (_, coldKeyOfRow) = ShelfLanes.HybridSides(
            index, blindSpotSeeds, null, minShare: 0.05, maxSides: 3, mergeCosine: 0.55, coldCandidates: true);
        Assert.Equal(blindSpotSub.Key, blindSpotKeyOfRow(15));
        Assert.NotEqual(blindSpotSub.Key, coldKeyOfRow(15));

        // recommendations.tastevectors off reaches the lanes too: the same shelf gets only the
        // plain type x (Action, Romance, neither) lanes, of which it has none.
        var tuning = RecommenderTuning.Default with { LanesMinShare = 0.05, LanesMaxSides = 3, LanesClusterMerge = 0.55 };
        var (withTaste, _) = SemanticRecommender.LaneSides(index, blindSpotSeeds, null, tuning, taste: true);
        var (withoutTaste, plainKeyOfRow) = SemanticRecommender.LaneSides(index, blindSpotSeeds, null, tuning, taste: false);
        Assert.Single(withTaste);
        Assert.Empty(withoutTaste);
        Assert.Equal(ShelfLanes.KeyOf(index, 13), plainKeyOfRow(13));
    }
}
