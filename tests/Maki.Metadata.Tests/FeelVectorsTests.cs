using Maki.Core.Recommendations;
using Maki.Metadata.Embedding;
using Xunit;

namespace Maki.Metadata.Tests;

public class FeelVectorsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"maki-feel-test-{Guid.NewGuid():N}");

    public FeelVectorsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void SearchIgnoresFeelLayerAndReadsTextVectors()
    {
        const int dims = 4;
        var ids = new long[] { 10, 20 };
        var textRaw = new float[][]
        {
            [1, 0, 0, 0],
            [0, 1, 0, 0],
        };
        var feelRaw = new float[][]
        {
            [0, 1, 0, 0],
            [1, 0, 0, 0],
        };

        var textData = new sbyte[ids.Length * dims];
        var textScales = new float[ids.Length];
        var feelData = new sbyte[ids.Length * dims];
        var feelScales = new float[ids.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            var tq = EmbeddingMath.QuantizeQuery(textRaw[i], out var ts);
            tq.CopyTo(textData, i * dims);
            textScales[i] = ts;

            var fq = EmbeddingMath.QuantizeQuery(feelRaw[i], out var fs);
            fq.CopyTo(feelData, i * dims);
            feelScales[i] = fs;
        }

        var feelLayer = TasteLayer.FromRows(feelData, feelScales, dims);
        var columns = new VectorIndexColumns(
            new[] { 2020, 2021 },
            new[] { 8.0f, 8.0f },
            new[] { 10, 10 },
            new byte[] { 0, 0 },
            new byte[] { 0, 0 },
            JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]),
            JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]),
            JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]),
            new[] { 100, 200 },
            new PackedTags([], new int[ids.Length + 1]),
            new byte[] { 0, 0 },
            new[] { VectorIndex.Unknown, VectorIndex.Unknown });
        var vocab = new VectorIndexVocabularies(
            new Dictionary<string, byte>(),
            new Dictionary<string, byte>(),
            new Dictionary<string, int>(),
            new NameMap([]),
            new Dictionary<string, int[]>(),
            new Dictionary<string, byte>());

        var index = VectorIndex.FromQuantized(ids, textData, textScales, dims, columns, vocab, feel: feelLayer);

        // Search must read text vectors (row 0 = [1,0,0,0]), NOT feel vectors (row 1 = [1,0,0,0])
        var hits = index.Search([1, 0, 0, 0], FilterPlan.None, 2);
        Assert.Equal(2, hits.Count);
        Assert.Equal(0, hits[0].Row);
        Assert.True(hits[0].Cosine > 0.9f);

        // Feel helpers must read feel vectors (row 1 = [1,0,0,0])
        var q = EmbeddingMath.QuantizeQuery([1, 0, 0, 0], out var qs);
        Assert.True(index.FeelCosineAt(1, q, qs) > 0.9f);
        Assert.True(index.FeelCosineAt(0, q, qs) < 0.1f);
        Assert.True(index.FeelCosineBetween(0, 1) < 0.1f);
    }

    [Fact]
    public void SnapshotRoundTripsFeelLayer()
    {
        const int dims = 4;
        var ids = new long[] { 1, 2 };
        var packedStride = EmbeddingMath.PackedStride(dims);
        var data = new byte[ids.Length * packedStride];
        var scales = new float[] { 0.01f, 0.01f };
        var feelData = new sbyte[] { 100, 0, 0, 0, 0, 100, 0, 0 };
        var feelScales = new float[] { 0.01f, 0.01f };
        var feel = TasteLayer.FromRows(feelData, feelScales, dims);

        var parts = new VectorIndexParts(
            ids,
            data,
            scales,
            dims,
            new VectorIndexColumns(
                new[] { 2020, 2021 },
                new[] { 7.5f, 8.0f },
                new[] { 12, 24 },
                new byte[] { 0, 0 },
                new byte[] { 0, 0 },
                JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]),
                JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]),
                JaggedInts.From([Array.Empty<int>(), Array.Empty<int>()]),
                new[] { 50, 60 },
                new PackedTags([], new int[ids.Length + 1]),
                new byte[] { 0, 0 },
                [],
                new[] { 1, 2 }),
            new Dictionary<string, byte>(),
            new Dictionary<string, byte>(),
            new Dictionary<string, int>(),
            [],
            new Dictionary<string, byte>(),
            Taste: null,
            Feel: feel);

        var snap = Path.Combine(_dir, "test.vecindex");
        VectorIndexSnapshot.Write(snap, "key-v1", parts);
        var loaded = VectorIndexSnapshot.TryRead(snap, "key-v1");

        Assert.NotNull(loaded);
        Assert.NotNull(loaded!.Feel);
        Assert.Equal(dims, loaded.Feel!.Dimensions);
        Assert.True(loaded.Feel.Has(0));
        Assert.True(loaded.Feel.Has(1));
        Assert.Equal(100, loaded.Feel.VectorAt(0)[0]);
        Assert.Equal(100, loaded.Feel.VectorAt(1)[1]);
    }
}
