namespace Maki.Metadata.Tests;
public class TasteVectorTests {
    private const int Dim = 8;
    [Fact] public void NoLayer_MeansNoTasteAnywhere() { var index = Build([[1f, 0, 0, 0, 0, 0, 0, 0], [0, 1f, 0, 0, 0, 0, 0, 0]]); Null(index.Taste); False(index.HasTasteAt(0)); Null(index.TasteVectorAt(0)); Equal(0, index.TasteCosineAt(0, new sbyte[Dim], 1f)); }
    [Fact] public void ARowTheArtifactDoesNotCover_ScoresZeroRatherThanBeingPenalised() {
        var taste = Layer([[1f, 0, 0, 0], null]);
        var index = Build([[1f, 0, 0, 0, 0, 0, 0, 0], [0, 1f, 0, 0, 0, 0, 0, 0]], taste: taste);
        True(index.HasTasteAt(0));
        False(index.HasTasteAt(1));
        var query = EmbeddingMath.QuantizeQuery([1f, 0, 0, 0], out var scale);
        True(index.TasteCosineAt(0, query, scale) > 0.9);
        Equal(0, index.TasteCosineAt(1, query, scale));
    }
    [Fact] public void HybridScore_AddsTheBehaviouralTermSeparately() {
        var w = new EmbeddingMath.Weights(Semantic: 1, Genre: 0, Tag: 0, Author: 0, Quality: 0, Obscurity: 0, Taste: 2);
        var without = EmbeddingMath.HybridScore(0.5, 0, 0, false, 0, 0, 0.5, w);
        var with = EmbeddingMath.HybridScore(0.5, 0, 0, false, 0, 0, 0.5, w, tasteCosine: 0.25);
        Equal(0.5, without, 6);
        Equal(without + (w.Taste * 0.25), with, 6);
    }
    [Fact] public void HybridScore_IgnoresTheBehaviouralTermAtWeightZero() { var w = new EmbeddingMath.Weights(Semantic: 1, Genre: 0, Tag: 0, Author: 0, Quality: 0, Obscurity: 0, Taste: 0); Equal(EmbeddingMath.HybridScore(0.5, 0, 0, false, 0, 0, 0.5, w), EmbeddingMath.HybridScore(0.5, 0, 0, false, 0, 0, 0.5, w, tasteCosine: 0.9), 6); }
    [Fact] public void Injection_RequiresCorroboration() {
        var cosines = new[] { new[] { 0.1f, 0.1f, 0.1f, 0.1f } };
        var pooled = new List<int> { 0 };
        var taste = new[] { 0f, 1.0f, 0.5f, 0.9f };
        var injected = SemanticRecommender.InjectTasteCandidates(cosines, pooled, [], taste, TasteVectorTuning.Default with { MinInjectedScore = 0.7 });
        Equal([1, 3], injected);
    }
    [Fact] public void Injection_NeverAdmitsARowTheFilterRejected() {
        var cosines = new[] { new[] { 0.1f, float.NegativeInfinity } };
        var taste = new[] { 0.1f, 1.0f };
        Empty(SemanticRecommender.InjectTasteCandidates(cosines, [0], [], taste, TasteVectorTuning.Default));
    }
    [Fact] public void Injection_IsOffWhenTheChannelIs() {
        var cosines = new[] { new[] { 0.1f, 0.1f } };
        var taste = new[] { 0f, 1.0f };
        Empty(SemanticRecommender.InjectTasteCandidates(cosines, [0], [], taste, TasteVectorTuning.Default with { Weight = 0 }));
        Empty(SemanticRecommender.InjectTasteCandidates(cosines, [0], [], taste, TasteVectorTuning.Default with { MaxInjected = 0 }));
    }
    [Fact] public void Injection_SkipsRowsAnotherChannelAlreadyInjected() {
        var cosines = new[] { new[] { 0.1f, 0.1f, 0.1f } };
        var taste = new[] { 0f, 1.0f, 0.95f };
        Equal([2], SemanticRecommender.InjectTasteCandidates(cosines, [0], [1], taste, TasteVectorTuning.Default));
    }
    private static TasteLayer Layer(float[]?[] vectors) {
        const int dims = 4;
        var data = new sbyte[vectors.Length * dims];
        var scales = new float[vectors.Length];
        for (var i = 0; i < vectors.Length; i++) {
            if (vectors[i] is { } vec) { scales[i] = EmbeddingMath.Quantize(vec, data.AsSpan(i * dims, dims)); }
        }
        return TasteLayer.FromRows(data, scales, dims);
    }
    private static VectorIndex Build(float[][] vectors, TasteLayer? taste = null) {
        var count = vectors.Length;
        var data = new sbyte[count * Dim];
        var scales = new float[count];
        var ids = new long[count];
        for (var i = 0; i < count; i++) { ids[i] = 100 + i; scales[i] = EmbeddingMath.Quantize(vectors[i], data.AsSpan(i * Dim, Dim)); }
        var columns = new VectorIndexColumns(new int[count], new float[count], new int[count], new byte[count], new byte[count], JaggedInts.From(new int[count][]), JaggedInts.From(new int[count][]), JaggedInts.From(new int[count][]), new int[count], PackedTags.From(new byte[]?[count]), new byte[count], [.. Enumerable.Repeat(VectorIndex.Unknown, count)]);
        var vocabularies = new VectorIndexVocabularies(new Dictionary<string, byte>(), new Dictionary<string, byte>(), new Dictionary<string, int>(), new Dictionary<string, int>(), new Dictionary<string, int[]>(), new Dictionary<string, byte>());
        return VectorIndex.FromQuantized(ids, data, scales, Dim, columns, vocabularies, taste);
    }
}
