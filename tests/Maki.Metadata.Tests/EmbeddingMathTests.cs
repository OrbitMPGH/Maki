namespace Maki.Metadata.Tests;
public class EmbeddingMathTests {
    [Fact] public void NormalizeInPlace_MakesUnitLength() {
        var v = new[] { 3f, 4f };
        EmbeddingMath.NormalizeInPlace(v);
        Equal(0.6f, v[0], 3);
        Equal(0.8f, v[1], 3);
        Equal(1f, MathF.Sqrt((v[0] * v[0]) + (v[1] * v[1])), 3);
    }
    [Fact] public void NormalizeInPlace_ZeroVector_IsUnchanged() {
        var v = new[] { 0f, 0f, 0f };
        EmbeddingMath.NormalizeInPlace(v);
        Equal([0f, 0f, 0f], v);
    }
    [Fact] public void Cosine_IdenticalUnitVectors_IsOne() {
        var a = new[] { 0.6f, 0.8f };
        Equal(1f, EmbeddingMath.Cosine(a, a), 3);
    }
    [Fact] public void Cosine_MismatchedLengths_IsZero() => Equal(0f, EmbeddingMath.Cosine([1f, 0f], [1f, 0f, 0f]));
    [Fact] public void Mean_ReturnsRenormalizedAverageDirection() { var mean = EmbeddingMath.Mean([[1f, 0f], [0f, 1f]]); NotNull(mean); var inv = 1f / MathF.Sqrt(2f); Equal(inv, mean![0], 3); Equal(inv, mean[1], 3); }
    [Fact] public void Mean_Empty_IsNull() => Null(EmbeddingMath.Mean([]));
    [Fact] public void MostSimilar_PicksHighestCosineSeed() {
        var candidate = new[] { 0.9f, 0.1f };
        var seeds = new List<float[]> { new[] { 0f, 1f }, new[] { 1f, 0f } };
        Equal(1, EmbeddingMath.MostSimilar(candidate, seeds));
    }
    [Fact] public void MostSimilar_NoSeeds_IsNegativeOne() => Equal(-1, EmbeddingMath.MostSimilar([1f, 0f], []));
    [Fact] public void Blob_RoundTrips() {
        var v = new[] { 0.1f, -0.2f, 3.14159f, 0f, 42f };
        Equal(v, EmbeddingMath.FromBlob(EmbeddingMath.ToBlob(v)));
    }
    [Fact] public void FromBlob_BadLength_IsNull() {
        Null(EmbeddingMath.FromBlob(new byte[] { 1, 2, 3 }));
        Null(EmbeddingMath.FromBlob([]));
    }
    [Fact] public void FromQuantizedBlob_RoundTrips() {
        var original = new[] { -0.75f, -0.1f, 0f, 0.4f, 1f };
        var packed = new sbyte[original.Length];
        var scale = EmbeddingMath.Quantize(original, packed);
        var restored = EmbeddingMath.FromQuantizedBlob(System.Runtime.InteropServices.MemoryMarshal.AsBytes(packed.AsSpan()).ToArray(), scale);
        NotNull(restored);
        Equal(original.Length, restored!.Length);
        for (var i = 0; i < original.Length; i++) { InRange(MathF.Abs(original[i] - restored[i]), 0f, scale); }
    }
    [Fact] public void HybridScore_SemanticDominatesWhenStructuredEqual() { var w = new EmbeddingMath.Weights(); var strong = EmbeddingMath.HybridScore(0.9, 0, 0, false, 70, 0, 0.5, w); var weak = EmbeddingMath.HybridScore(0.4, 0, 0, false, 70, 0, 0.5, w); True(strong > weak); }
    [Fact] public void HybridScore_StructuredSignalsAddOnTop() {
        var w = new EmbeddingMath.Weights();
        var bare = EmbeddingMath.HybridScore(0.6, 0, 0, false, 50, 0, 0.5, w);
        var withGenre = EmbeddingMath.HybridScore(0.6, 1.0, 0, false, 50, 0, 0.5, w);
        var withAuthor = EmbeddingMath.HybridScore(0.6, 0, 0, true, 50, 0, 0.5, w);
        True(withGenre > bare);
        True(withAuthor > bare);
    }
    [Fact] public void HybridScore_DefaultAvoidPenaltyOutweighsASemanticLead() {
        var w = new EmbeddingMath.Weights();
        var nearCloneOfADislike = EmbeddingMath.HybridScore(0.9, 0, 0, false, 50, 0, 0.5, w, avoidScore: 1.0);
        var cleanButWeaker = EmbeddingMath.HybridScore(0.4, 0, 0, false, 50, 0, 0.5, w);
        var cleanSame = EmbeddingMath.HybridScore(0.9, 0, 0, false, 50, 0, 0.5, w);
        True(w.Avoid > 0);
        True(nearCloneOfADislike < cleanButWeaker);
        True(nearCloneOfADislike < cleanSame);
    }
    [Fact] public void HybridScore_AvoidPenaltyGrowsWithTheAvoidScoreAndIsZeroAtZero() {
        var w = new EmbeddingMath.Weights();
        double Score(double avoid) => EmbeddingMath.HybridScore(0.6, 0, 0, false, 50, 0, 0.5, w, avoidScore: avoid);
        Equal(EmbeddingMath.HybridScore(0.6, 0, 0, false, 50, 0, 0.5, w), Score(0), 6);
        True(Score(0.25) < Score(0));
        True(Score(0.5) < Score(0.25));
        True(Score(1.0) < Score(0.5));
    }
    [Fact] public void HybridScore_ObscurityDial_BiasesByPopularity() {
        var w = new EmbeddingMath.Weights();
        double obscure(double slider) => EmbeddingMath.HybridScore(0.6, 0, 0, false, 50, slider, 0.9, w);
        double mainstream(double slider) => EmbeddingMath.HybridScore(0.6, 0, 0, false, 50, slider, 0.1, w);
        Equal(obscure(0), mainstream(0), 6);
        True(obscure(1) > mainstream(1));
        True(mainstream(-1) > obscure(-1));
    }
    [Fact] public void SelectDiverse_ZeroLambda_IsThePlainRelevanceOrder() {
        var relevance = new[] { 0.2, 0.9, 0.5 };
        var picked = EmbeddingMath.SelectDiverse(relevance, (_, _) => 1.0, take: 3, lambda: 0);
        Equal([1, 2, 0], picked);
    }
    [Fact] public void SelectDiverse_DemotesNearDuplicatesOfWhatIsAlreadyPicked() {
        var relevance = new[] { 1.0, 0.9, 0.8 };
        double similarity(int a, int b) => (a, b) switch { (0, 1) or (1, 0) => 0.98, _ => 0.05, };
        Equal([0, 1, 2], EmbeddingMath.SelectDiverse(relevance, similarity, 3, lambda: 0));
        Equal([0, 2, 1], EmbeddingMath.SelectDiverse(relevance, similarity, 3, lambda: 0.5));
    }
    [Fact] public void SelectDiverse_HonoursTake_AndHandlesEmptyPools() {
        Equal([0], EmbeddingMath.SelectDiverse([1.0, 0.5], (_, _) => 0, take: 1, lambda: 0.5));
        Equal([0, 1], EmbeddingMath.SelectDiverse([1.0, 0.5], (_, _) => 0, take: 9, lambda: 0.5));
        Empty(EmbeddingMath.SelectDiverse([], (_, _) => 0, take: 5, lambda: 0.5));
        Empty(EmbeddingMath.SelectDiverse([1.0], (_, _) => 0, take: 0, lambda: 0.5));
    }
    [Fact] public void SelectDiverse_FullLambda_StillReturnsEveryRequestedPick() { var picked = EmbeddingMath.SelectDiverse([1.0, 0.9, 0.8], (_, _) => 0.5, take: 3, lambda: 1); Equal(3, picked.Count); Equal([0, 1, 2], picked.Order()); }
    [Theory] [InlineData(256)]
    [InlineData(520)]
    [InlineData(768)]
    [InlineData(1025)]
    public void PackQuantized_RoundTripsEveryLevel(int dimensions) {
        var rng = new Random(20260912);
        var row = new sbyte[dimensions];
        for (var i = 0; i < dimensions; i++) { row[i] = (sbyte)rng.Next(-127, 128); }
        var packed = new byte[EmbeddingMath.PackedStride(dimensions)];
        var step = EmbeddingMath.PackQuantized(row, packed);
        var unpacked = new sbyte[dimensions];
        EmbeddingMath.UnpackQuantized(packed, unpacked);
        Equal(127f / EmbeddingMath.PackedLevels, step);
        for (var i = 0; i < dimensions; i++) { var expected = Math.Clamp((int)MathF.Round(row[i] / step), -EmbeddingMath.PackedLevels, EmbeddingMath.PackedLevels); Equal(expected, unpacked[i]); True(Math.Abs((unpacked[i] * step) - row[i]) <= (step / 2) + 0.001f); }
    }
    [Fact] public void PackQuantized_LeavesNarrowRowsAlone() {
        var row = new sbyte[] { 127, -127, 1, 0, -64, 63, 100, -3 };
        var packed = new byte[EmbeddingMath.PackedStride(row.Length)];
        Equal(row.Length, packed.Length);
        Equal(1f, EmbeddingMath.PackQuantized(row, packed));
        var unpacked = new sbyte[row.Length];
        EmbeddingMath.UnpackQuantized(packed, unpacked);
        Equal(row, unpacked);
    }
    [Fact] public void PackQuantized_LutMatchesExactFormulaForAllSbyteValuesIncludingOddLength() {
        var row = new sbyte[257];
        for (var i = 0; i < 256; i++) { row[i] = (sbyte)(i - 128); }
        row[256] = 127;
        var packed = new byte[EmbeddingMath.PackedStride(row.Length)];
        var step = EmbeddingMath.PackQuantized(row, packed);
        var unpacked = new sbyte[row.Length];
        EmbeddingMath.UnpackQuantized(packed, unpacked);
        for (var i = 0; i < row.Length; i++) { var expected = (sbyte)Math.Clamp((int)MathF.Round(row[i] / step), -EmbeddingMath.PackedLevels, EmbeddingMath.PackedLevels); Equal(expected, unpacked[i]); }
    }
    [Theory] [InlineData(256, 127)]
    [InlineData(256, 129)]
    [InlineData(257, 128)]
    [InlineData(8, 7)]
    [InlineData(8, 9)]
    public void PackQuantized_ThrowsWhenDestinationLengthDoesNotMatchPackedStride(int dimensions, int destLength) { var row = new sbyte[dimensions]; var dest = new byte[destLength]; Throws<ArgumentException>(() => EmbeddingMath.PackQuantized(row, dest)); }
    [Theory] [InlineData(768)]
    [InlineData(256)]
    public void PackQuantized_KeepsTheCosineCloseEnoughToRank(int Dimensions) {
        var rng = new Random(7);
        var widen = MathF.Sqrt(768f / Dimensions);
        var errors = new List<float>();
        for (var pair = 0; pair < 200; pair++) {
            var a = new float[Dimensions];
            var b = new float[Dimensions];
            for (var i = 0; i < Dimensions; i++) { a[i] = (float)((rng.NextDouble() * 2) - 1); b[i] = (float)((rng.NextDouble() * 2) - 1); }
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
        True(errors.Average() < 0.008f * widen, $"mean absolute cosine error {errors.Average()}");
        True(errors.Max() < 0.02f * widen, $"worst absolute cosine error {errors.Max()}");
    }
    [Theory] [InlineData(5)]
    [InlineData(16)]
    [InlineData(256)]
    [InlineData(773)]
    [InlineData(1100)]
    public void DotFloatSbyte_MatchesCosineOverDequantizedVector(int dimensions) {
        var rng = new Random(1234 + dimensions);
        var query = new float[dimensions];
        var raw = new float[dimensions];
        for (var i = 0; i < dimensions; i++) { query[i] = (float)((rng.NextDouble() * 2) - 1); raw[i] = (float)((rng.NextDouble() * 2) - 1); }
        EmbeddingMath.NormalizeInPlace(query);
        EmbeddingMath.NormalizeInPlace(raw);
        var packed = new sbyte[dimensions];
        var scale = EmbeddingMath.Quantize(raw, packed);
        var restored = EmbeddingMath.FromQuantizedBlob(System.Runtime.InteropServices.MemoryMarshal.AsBytes(packed.AsSpan()).ToArray(), scale)!;
        var expected = EmbeddingMath.Cosine(query, restored);
        Equal(expected, EmbeddingMath.DotFloatSbyte(query, packed, scale));
    }
    [Fact] public void DotFloatSbyte_MismatchedOrEmpty_ReturnsZero() { Equal(0f, EmbeddingMath.DotFloatSbyte([1f, 0f], [127], 1f)); Equal(0f, EmbeddingMath.DotFloatSbyte([], [], 1f)); }
    [Theory] [InlineData(0)]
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
    public void SimdIntegerDots_MatchScalarReferenceAcrossLengths(int dimensions) {
        var rng = new Random(9001 + dimensions);
        var row = new sbyte[dimensions];
        var queries = new sbyte[4][];
        for (var q = 0; q < 4; q++) { queries[q] = new sbyte[dimensions]; }
        for (var i = 0; i < dimensions; i++) {
            row[i] = i == 0 ? sbyte.MinValue : i == 1 ? sbyte.MaxValue : (sbyte)rng.Next(-128, 128);
            for (var q = 0; q < 4; q++) { queries[q][i] = i == 0 ? sbyte.MinValue : i == 1 ? sbyte.MaxValue : (sbyte)rng.Next(-128, 128); }
        }
        var rowWide = new short[dimensions];
        EmbeddingMath.WidenSbytesToShorts(row, rowWide);
        var qWide = new short[4][];
        var expected = new int[4];
        for (var q = 0; q < 4; q++) {
            qWide[q] = new short[dimensions];
            EmbeddingMath.WidenSbytesToShorts(queries[q], qWide[q]);
            var sum = 0;
            for (var i = 0; i < dimensions; i++) { Equal(row[i], rowWide[i]); Equal(queries[q][i], qWide[q][i]); sum += row[i] * queries[q][i]; }
            expected[q] = sum;
            Equal(expected[q], EmbeddingMath.IntegerDot(queries[q], row));
            Equal(expected[q], EmbeddingMath.IntegerDotShort(qWide[q], rowWide));
            Equal(expected[q], EmbeddingMath.IntegerDotShortSbyte(qWide[q], row));
        }
        EmbeddingMath.IntegerDotShort4(rowWide, qWide[0], qWide[1], qWide[2], qWide[3], out var d0, out var d1, out var d2, out var d3);
        Equal(expected[0], d0);
        Equal(expected[1], d1);
        Equal(expected[2], d2);
        Equal(expected[3], d3);
        if (System.Runtime.Intrinsics.X86.Sse2.IsSupported) {
            for (var q = 0; q < 4; q++) { Equal(expected[q], EmbeddingMath.IntegerDotShortSse2(qWide[q], rowWide)); }
            EmbeddingMath.IntegerDotShort4Sse2(rowWide, qWide[0], qWide[1], qWide[2], qWide[3], out var sd0, out var sd1, out var sd2, out var sd3);
            Equal(expected[0], sd0);
            Equal(expected[1], sd1);
            Equal(expected[2], sd2);
            Equal(expected[3], sd3);
        }
        if (System.Runtime.Intrinsics.X86.Sse41.IsSupported) {
            var sseWide = new short[dimensions];
            EmbeddingMath.WidenSbytesToShortsSse41(row, sseWide);
            Equal(rowWide, sseWide);
            for (var q = 0; q < 4; q++) { Equal(expected[q], EmbeddingMath.IntegerDotSse41(queries[q], row)); Equal(expected[q], EmbeddingMath.IntegerDotShortSbyteSse41(qWide[q], row)); }
        }
    }
}
