using Maki.Metadata.Embedding;
using Xunit;

namespace Maki.Metadata.Tests;

public class EmbeddingMathTests
{
    [Fact]
    public void NormalizeInPlace_MakesUnitLength()
    {
        var v = new[] { 3f, 4f };
        EmbeddingMath.NormalizeInPlace(v);
        Assert.Equal(0.6f, v[0], 3);
        Assert.Equal(0.8f, v[1], 3);
        Assert.Equal(1f, MathF.Sqrt((v[0] * v[0]) + (v[1] * v[1])), 3);
    }

    [Fact]
    public void NormalizeInPlace_ZeroVector_IsUnchanged()
    {
        var v = new[] { 0f, 0f, 0f };
        EmbeddingMath.NormalizeInPlace(v);
        Assert.Equal([0f, 0f, 0f], v);
    }

    [Fact]
    public void Cosine_IdenticalUnitVectors_IsOne()
    {
        var a = new[] { 0.6f, 0.8f };
        Assert.Equal(1f, EmbeddingMath.Cosine(a, a), 3);
    }

    [Fact]
    public void Cosine_MismatchedLengths_IsZero() =>
        Assert.Equal(0f, EmbeddingMath.Cosine([1f, 0f], [1f, 0f, 0f]));

    [Fact]
    public void Mean_ReturnsRenormalizedAverageDirection()
    {
        // Two unit vectors 90° apart average to the 45° direction, re-normalized.
        var mean = EmbeddingMath.Mean([[1f, 0f], [0f, 1f]]);
        Assert.NotNull(mean);
        var inv = 1f / MathF.Sqrt(2f);
        Assert.Equal(inv, mean![0], 3);
        Assert.Equal(inv, mean[1], 3);
    }

    [Fact]
    public void Mean_Empty_IsNull() => Assert.Null(EmbeddingMath.Mean([]));

    [Fact]
    public void MostSimilar_PicksHighestCosineSeed()
    {
        var candidate = new[] { 0.9f, 0.1f };
        // Seed 1 points almost the same way as the candidate; seed 0 is orthogonal.
        var seeds = new List<float[]> { new[] { 0f, 1f }, new[] { 1f, 0f } };
        Assert.Equal(1, EmbeddingMath.MostSimilar(candidate, seeds));
    }

    [Fact]
    public void MostSimilar_NoSeeds_IsNegativeOne() =>
        Assert.Equal(-1, EmbeddingMath.MostSimilar([1f, 0f], []));

    [Fact]
    public void Blob_RoundTrips()
    {
        var v = new[] { 0.1f, -0.2f, 3.14159f, 0f, 42f };
        var back = EmbeddingMath.FromBlob(EmbeddingMath.ToBlob(v));
        Assert.Equal(v, back);
    }

    [Fact]
    public void FromBlob_BadLength_IsNull()
    {
        Assert.Null(EmbeddingMath.FromBlob(new byte[] { 1, 2, 3 })); // not a multiple of 4
        Assert.Null(EmbeddingMath.FromBlob([]));
    }

    [Fact]
    public void FromQuantizedBlob_RoundTrips()
    {
        var original = new[] { -0.75f, -0.1f, 0f, 0.4f, 1f };
        var packed = new sbyte[original.Length];
        var scale = EmbeddingMath.Quantize(original, packed);
        var restored = EmbeddingMath.FromQuantizedBlob(
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(packed.AsSpan()).ToArray(), scale);

        Assert.NotNull(restored);
        Assert.Equal(original.Length, restored!.Length);
        for (var i = 0; i < original.Length; i++)
        {
            Assert.InRange(MathF.Abs(original[i] - restored[i]), 0f, scale);
        }
    }

    [Fact]
    public void HybridScore_SemanticDominatesWhenStructuredEqual()
    {
        var w = new EmbeddingMath.Weights();
        var strong = EmbeddingMath.HybridScore(0.9, 0, 0, false, 70, 0, 0.5, w);
        var weak = EmbeddingMath.HybridScore(0.4, 0, 0, false, 70, 0, 0.5, w);
        Assert.True(strong > weak);
    }

    [Fact]
    public void HybridScore_StructuredSignalsAddOnTop()
    {
        var w = new EmbeddingMath.Weights();
        var bare = EmbeddingMath.HybridScore(0.6, 0, 0, false, 50, 0, 0.5, w);
        var withGenre = EmbeddingMath.HybridScore(0.6, 1.0, 0, false, 50, 0, 0.5, w);
        var withAuthor = EmbeddingMath.HybridScore(0.6, 0, 0, true, 50, 0, 0.5, w);
        Assert.True(withGenre > bare);
        Assert.True(withAuthor > bare);
    }

    [Fact]
    public void HybridScore_DefaultAvoidPenaltyOutweighsASemanticLead()
    {
        // The Product blend leaves the score at zero on all but a handful of rows, so a row that
        // does fire has to be able to fall below a clean row with a clearly weaker match.
        var w = new EmbeddingMath.Weights();
        var nearCloneOfADislike = EmbeddingMath.HybridScore(
            0.9, 0, 0, false, 50, 0, 0.5, w, avoidScore: 1.0);
        var cleanButWeaker = EmbeddingMath.HybridScore(0.4, 0, 0, false, 50, 0, 0.5, w);
        var cleanSame = EmbeddingMath.HybridScore(0.9, 0, 0, false, 50, 0, 0.5, w);

        Assert.True(w.Avoid > 0);
        Assert.True(nearCloneOfADislike < cleanButWeaker);
        Assert.True(nearCloneOfADislike < cleanSame);
    }

    [Fact]
    public void HybridScore_AvoidPenaltyGrowsWithTheAvoidScoreAndIsZeroAtZero()
    {
        var w = new EmbeddingMath.Weights();
        double Score(double avoid) => EmbeddingMath.HybridScore(
            0.6, 0, 0, false, 50, 0, 0.5, w, avoidScore: avoid);

        // A zero score is exactly no penalty, which is what the blend's agreement buys.
        Assert.Equal(EmbeddingMath.HybridScore(0.6, 0, 0, false, 50, 0, 0.5, w), Score(0), 6);
        Assert.True(Score(0.25) < Score(0));
        Assert.True(Score(0.5) < Score(0.25));
        Assert.True(Score(1.0) < Score(0.5));
    }

    [Fact]
    public void HybridScore_ObscurityDial_BiasesByPopularity()
    {
        var w = new EmbeddingMath.Weights();
        // An obscure title (percentile 0.9) vs a mainstream one (0.1), all else equal.
        double obscure(double slider) => EmbeddingMath.HybridScore(0.6, 0, 0, false, 50, slider, 0.9, w);
        double mainstream(double slider) => EmbeddingMath.HybridScore(0.6, 0, 0, false, 50, slider, 0.1, w);

        // Slider = 0: no effect, both equal.
        Assert.Equal(obscure(0), mainstream(0), 6);
        // Slider = +1 (hidden gems): the obscure title scores higher.
        Assert.True(obscure(1) > mainstream(1));
        // Slider = -1 (mainstream): the popular title scores higher.
        Assert.True(mainstream(-1) > obscure(-1));
    }

    [Fact]
    public void SelectDiverse_ZeroLambda_IsThePlainRelevanceOrder()
    {
        // The default has to be inert, or turning MMR on would silently reorder every existing
        // user's recommendations.
        var relevance = new[] { 0.2, 0.9, 0.5 };

        var picked = EmbeddingMath.SelectDiverse(relevance, (_, _) => 1.0, take: 3, lambda: 0);

        Assert.Equal([1, 2, 0], picked);
    }

    [Fact]
    public void SelectDiverse_DemotesNearDuplicatesOfWhatIsAlreadyPicked()
    {
        // 0 and 1 are near-identical; 2 is slightly less relevant than 1 but unrelated to both.
        var relevance = new[] { 1.0, 0.9, 0.8 };
        double similarity(int a, int b) => (a, b) switch
        {
            (0, 1) or (1, 0) => 0.98,
            _ => 0.05,
        };

        Assert.Equal([0, 1, 2], EmbeddingMath.SelectDiverse(relevance, similarity, 3, lambda: 0));
        Assert.Equal([0, 2, 1], EmbeddingMath.SelectDiverse(relevance, similarity, 3, lambda: 0.5));
    }

    [Fact]
    public void SelectDiverse_HonoursTake_AndHandlesEmptyPools()
    {
        Assert.Equal([0], EmbeddingMath.SelectDiverse([1.0, 0.5], (_, _) => 0, take: 1, lambda: 0.5));
        Assert.Equal([0, 1], EmbeddingMath.SelectDiverse([1.0, 0.5], (_, _) => 0, take: 9, lambda: 0.5));
        Assert.Empty(EmbeddingMath.SelectDiverse([], (_, _) => 0, take: 5, lambda: 0.5));
        Assert.Empty(EmbeddingMath.SelectDiverse([1.0], (_, _) => 0, take: 0, lambda: 0.5));
    }

    [Fact]
    public void SelectDiverse_FullLambda_StillReturnsEveryRequestedPick()
    {
        // λ=1 ignores relevance after the first pick; it must not stall or drop candidates.
        var picked = EmbeddingMath.SelectDiverse([1.0, 0.9, 0.8], (_, _) => 0.5, take: 3, lambda: 1);

        Assert.Equal(3, picked.Count);
        Assert.Equal([0, 1, 2], picked.Order());
    }

    /// <summary>
    /// Widths chosen around the vector lane boundary: 256 is the narrowest that packs at all and
    /// what ships, 512 and 768 are whole lanes, and 520 and 1025 land mid-lane and odd so the scalar
    /// tail and the odd-element case are both exercised rather than assumed.
    /// </summary>
    [Theory]
    [InlineData(256)]
    [InlineData(520)]
    [InlineData(768)]
    [InlineData(1025)]
    public void PackQuantized_RoundTripsEveryLevel(int dimensions)
    {
        var rng = new Random(20260912);
        var row = new sbyte[dimensions];
        for (var i = 0; i < dimensions; i++)
        {
            row[i] = (sbyte)rng.Next(-127, 128);
        }

        var packed = new byte[EmbeddingMath.PackedStride(dimensions)];
        var step = EmbeddingMath.PackQuantized(row, packed);
        var unpacked = new sbyte[dimensions];
        EmbeddingMath.UnpackQuantized(packed, unpacked);

        Assert.Equal(127f / EmbeddingMath.PackedLevels, step);
        for (var i = 0; i < dimensions; i++)
        {
            // The level a round trip returns is the one the packer chose for that element, and the
            // value it stands for is within half a step of the int8 it replaced. Asserting the
            // level rather than the value is what makes this a test of the CODEC rather than of the
            // quantization error, which the eval measures instead.
            var expected = Math.Clamp((int)MathF.Round(row[i] / step), -EmbeddingMath.PackedLevels, EmbeddingMath.PackedLevels);
            Assert.Equal(expected, unpacked[i]);
            Assert.True(Math.Abs((unpacked[i] * step) - row[i]) <= (step / 2) + 0.001f);
        }
    }

    /// <summary>
    /// Below <see cref="EmbeddingMath.PackMinimumDimensions"/> nothing is packed, because the error
    /// only averages out across a wide dot product. A narrow row has to survive the round trip
    /// exactly, not approximately.
    /// </summary>
    [Fact]
    public void PackQuantized_LeavesNarrowRowsAlone()
    {
        var row = new sbyte[] { 127, -127, 1, 0, -64, 63, 100, -3 };
        var packed = new byte[EmbeddingMath.PackedStride(row.Length)];

        Assert.Equal(row.Length, packed.Length);
        Assert.Equal(1f, EmbeddingMath.PackQuantized(row, packed));

        var unpacked = new sbyte[row.Length];
        EmbeddingMath.UnpackQuantized(packed, unpacked);
        Assert.Equal(row, unpacked);
    }

    [Fact]
    public void PackQuantized_LutMatchesExactFormulaForAllSbyteValuesIncludingOddLength()
    {
        var row = new sbyte[257];
        for (var i = 0; i < 256; i++)
        {
            row[i] = (sbyte)(i - 128);
        }

        row[256] = 127;
        var packed = new byte[EmbeddingMath.PackedStride(row.Length)];
        var step = EmbeddingMath.PackQuantized(row, packed);
        var unpacked = new sbyte[row.Length];
        EmbeddingMath.UnpackQuantized(packed, unpacked);

        for (var i = 0; i < row.Length; i++)
        {
            var expected = (sbyte)Math.Clamp((int)MathF.Round(row[i] / step), -EmbeddingMath.PackedLevels, EmbeddingMath.PackedLevels);
            Assert.Equal(expected, unpacked[i]);
        }
    }

    [Theory]
    [InlineData(256, 127)]
    [InlineData(256, 129)]
    [InlineData(257, 128)]
    [InlineData(8, 7)]
    [InlineData(8, 9)]
    public void PackQuantized_ThrowsWhenDestinationLengthDoesNotMatchPackedStride(int dimensions, int destLength)
    {
        var row = new sbyte[dimensions];
        var dest = new byte[destLength];

        Assert.Throws<ArgumentException>(() => EmbeddingMath.PackQuantized(row, dest));
    }

    /// <summary>
    /// The whole justification for packing: the per-element error averages out of a dot product
    /// this wide. Measured over 200 random unit pairs rather than asserted on one, because a single
    /// pair says nothing about a distribution - and the bound is on the MEAN, since ranking depends
    /// on how candidates compare to each other rather than on any one cosine being exact.
    ///
    /// <para>
    /// The real numbers on this seed are a mean absolute error around 0.005 and a worst case around
    /// 0.012, against int8 on the same pairs. That is far coarser than int8's own error and is why
    /// this is pinned by measurement rather than by a round number: the eval is what established
    /// that the ranking does not care (nDCG@40 within [-0.0013, +0.0002] of int8 over 400 requests
    /// on an independent grader), and this only has to catch a codec change that made it worse.
    /// The averaged error grows as one over the square root of the width, so the bounds scale with
    /// it; 256 is the width that ships and measured free in the eval as well.
    /// </para>
    /// </summary>
    [Theory]
    [InlineData(768)]
    [InlineData(256)]
    public void PackQuantized_KeepsTheCosineCloseEnoughToRank(int Dimensions)
    {
        var rng = new Random(7);
        var widen = MathF.Sqrt(768f / Dimensions);
        var errors = new List<float>();

        for (var pair = 0; pair < 200; pair++)
        {
            var a = new float[Dimensions];
            var b = new float[Dimensions];
            for (var i = 0; i < Dimensions; i++)
            {
                a[i] = (float)((rng.NextDouble() * 2) - 1);
                b[i] = (float)((rng.NextDouble() * 2) - 1);
            }

            EmbeddingMath.NormalizeInPlace(a);
            EmbeddingMath.NormalizeInPlace(b);

            var rowInt8 = new sbyte[Dimensions];
            var rowScale = EmbeddingMath.Quantize(a, rowInt8);
            var query = EmbeddingMath.QuantizeQuery(b, out var queryScale);
            var int8Cosine = EmbeddingMath.QuantizedDot(query, queryScale, rowInt8, rowScale);

            var packed = new byte[EmbeddingMath.PackedStride(Dimensions)];
            var step = EmbeddingMath.PackQuantized(rowInt8, packed);
            var unpacked = new sbyte[Dimensions];
            EmbeddingMath.UnpackQuantized(packed, unpacked);
            var packedCosine = EmbeddingMath.QuantizedDot(query, queryScale, unpacked, rowScale * step);

            errors.Add(Math.Abs(packedCosine - int8Cosine));
        }

        Assert.True(errors.Average() < 0.008f * widen, $"mean absolute cosine error {errors.Average()}");
        Assert.True(errors.Max() < 0.02f * widen, $"worst absolute cosine error {errors.Max()}");
    }

    [Theory]
    [InlineData(5)]
    [InlineData(16)]
    [InlineData(256)]
    [InlineData(773)]
    [InlineData(1100)]
    public void DotFloatSbyte_MatchesCosineOverDequantizedVector(int dimensions)
    {
        var rng = new Random(1234 + dimensions);
        var query = new float[dimensions];
        var raw = new float[dimensions];
        for (var i = 0; i < dimensions; i++)
        {
            query[i] = (float)((rng.NextDouble() * 2) - 1);
            raw[i] = (float)((rng.NextDouble() * 2) - 1);
        }

        EmbeddingMath.NormalizeInPlace(query);
        EmbeddingMath.NormalizeInPlace(raw);

        var packed = new sbyte[dimensions];
        var scale = EmbeddingMath.Quantize(raw, packed);
        var restored = EmbeddingMath.FromQuantizedBlob(
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(packed.AsSpan()).ToArray(), scale)!;

        var expected = EmbeddingMath.Cosine(query, restored);
        var actual = EmbeddingMath.DotFloatSbyte(query, packed, scale);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(39)]
    [InlineData(256)]
    public void DotFloatSbyte_IsBitIdenticalToConvertingOneByOne(int dimensions)
    {
        var random = new Random(3);
        var query = Enumerable.Range(0, dimensions).Select(_ => random.NextSingle() - 0.5f).ToArray();
        var quantized = Enumerable.Range(0, dimensions).Select(_ => (sbyte)random.Next(-128, 128)).ToArray();
        const float scale = 0.00731f;

        var expected = System.Numerics.Tensors.TensorPrimitives.Dot(query, quantized.Select(v => v * scale).ToArray());

        Assert.Equal(expected, EmbeddingMath.DotFloatSbyte(query, quantized, scale));
    }

    [Fact]
    public void DotFloatSbyte_MismatchedOrEmpty_ReturnsZero()
    {
        Assert.Equal(0f, EmbeddingMath.DotFloatSbyte([1f, 0f], [127], 1f));
        Assert.Equal(0f, EmbeddingMath.DotFloatSbyte([], [], 1f));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(768)]
    public void SimdIntegerDots_MatchScalarReferenceAcrossLengths(int dimensions)
    {
        var rng = new Random(9001 + dimensions);
        var row = new sbyte[dimensions];
        var queries = new sbyte[4][];
        for (var q = 0; q < 4; q++)
        {
            queries[q] = new sbyte[dimensions];
        }

        for (var i = 0; i < dimensions; i++)
        {
            row[i] = i == 0 ? sbyte.MinValue : i == 1 ? sbyte.MaxValue : (sbyte)rng.Next(-128, 128);
            for (var q = 0; q < 4; q++)
            {
                queries[q][i] = i == 0 ? sbyte.MinValue : i == 1 ? sbyte.MaxValue : (sbyte)rng.Next(-128, 128);
            }
        }

        var rowWide = new short[dimensions];
        EmbeddingMath.WidenSbytesToShorts(row, rowWide);
        var qWide = new short[4][];
        var expected = new int[4];
        for (var q = 0; q < 4; q++)
        {
            qWide[q] = new short[dimensions];
            EmbeddingMath.WidenSbytesToShorts(queries[q], qWide[q]);
            var sum = 0;
            for (var i = 0; i < dimensions; i++)
            {
                Assert.Equal(row[i], rowWide[i]);
                Assert.Equal(queries[q][i], qWide[q][i]);
                sum += row[i] * queries[q][i];
            }

            expected[q] = sum;
            Assert.Equal(expected[q], EmbeddingMath.IntegerDot(queries[q], row));
            Assert.Equal(expected[q], EmbeddingMath.IntegerDotShort(qWide[q], rowWide));
            Assert.Equal(expected[q], EmbeddingMath.IntegerDotShortSbyte(qWide[q], row));
        }

        EmbeddingMath.IntegerDotShort4(
            rowWide, qWide[0], qWide[1], qWide[2], qWide[3],
            out var d0, out var d1, out var d2, out var d3);
        Assert.Equal(expected[0], d0);
        Assert.Equal(expected[1], d1);
        Assert.Equal(expected[2], d2);
        Assert.Equal(expected[3], d3);

        if (System.Runtime.Intrinsics.X86.Sse2.IsSupported)
        {
            for (var q = 0; q < 4; q++)
            {
                Assert.Equal(expected[q], EmbeddingMath.IntegerDotShortSse2(qWide[q], rowWide));
            }

            EmbeddingMath.IntegerDotShort4Sse2(
                rowWide, qWide[0], qWide[1], qWide[2], qWide[3],
                out var sd0, out var sd1, out var sd2, out var sd3);
            Assert.Equal(expected[0], sd0);
            Assert.Equal(expected[1], sd1);
            Assert.Equal(expected[2], sd2);
            Assert.Equal(expected[3], sd3);
        }

        if (System.Runtime.Intrinsics.X86.Sse41.IsSupported)
        {
            var sseWide = new short[dimensions];
            EmbeddingMath.WidenSbytesToShortsSse41(row, sseWide);
            Assert.Equal(rowWide, sseWide);
            for (var q = 0; q < 4; q++)
            {
                Assert.Equal(expected[q], EmbeddingMath.IntegerDotSse41(queries[q], row));
                Assert.Equal(expected[q], EmbeddingMath.IntegerDotShortSbyteSse41(qWide[q], row));
            }
        }
    }
}
