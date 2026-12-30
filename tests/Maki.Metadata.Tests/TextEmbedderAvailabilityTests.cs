using Maki.Metadata.Embedding;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Metadata.Tests;

/// <summary>
/// Discover waits on the semantic engine for a narrowed query only while the model can load. An
/// offline instance whose model download fails must say so, or every such search answers empty.
/// </summary>
public class TextEmbedderAvailabilityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"maki-embedder-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private TextEmbedder Embedder(bool enabled = true)
    {
        var options = new EmbeddingOptions(_root, "", "", EmbeddingModelProfile.Base) { Enabled = enabled };
        var store = new EmbeddingModelStore(
            new FakeDumpHttpClientFactory([]), options, NullLogger<EmbeddingModelStore>.Instance);
        return new TextEmbedder(options, store, NullLogger<TextEmbedder>.Instance);
    }

    [Fact]
    public async Task A_model_that_failed_to_load_cannot_load_until_its_backoff_ends()
    {
        using var embedder = Embedder();
        Assert.True(embedder.CanLoad);

        Assert.False(await embedder.EnsureReadyAsync());

        Assert.False(embedder.CanLoad);
    }

    [Fact]
    public void Embeddings_turned_off_cannot_load()
    {
        using var embedder = Embedder(enabled: false);
        Assert.False(embedder.CanLoad);
    }

    [Fact]
    public async Task ReleaseIfIdle_and_Reset_clear_recent_query_cache()
    {
        var options = new EmbeddingOptions(_root, "", "", EmbeddingModelProfile.Base)
        {
            Enabled = true,
            MapWeights = false,
            Provider = EmbeddingProvider.Cpu,
            PrecisionOverride = EmbeddingPrecision.Fp32,
        };
        Directory.CreateDirectory(options.ModelDirectory);
        WriteTinyVocab(options.VocabPath);
        File.WriteAllBytes(options.ModelPath, TinyEmbedderModel(options.Dimensions));

        var store = new PreloadedModelStore(options);
        using var embedder = new TextEmbedder(options, store, NullLogger<TextEmbedder>.Instance);

        Assert.True(await embedder.EnsureReadyAsync());
        Assert.Equal(0, embedder.RecentCount);

        var vec = embedder.Embed("boxing manga");
        Assert.Equal(options.Dimensions, vec.Length);
        Assert.Equal(1, embedder.RecentCount);

        Assert.True(embedder.ReleaseIfIdle(TimeSpan.Zero));
        Assert.Equal(0, embedder.RecentCount);

        Assert.True(await embedder.EnsureReadyAsync());
        _ = embedder.Embed("boxing manga");
        Assert.Equal(1, embedder.RecentCount);

        embedder.Reset();
        Assert.Equal(0, embedder.RecentCount);
    }

    [Fact]
    public async Task Concurrent_reset_or_idle_unload_prevents_in_flight_query_from_repopulating_recent_cache()
    {
        var options = new EmbeddingOptions(_root, "", "", EmbeddingModelProfile.Base)
        {
            Enabled = true,
            MapWeights = false,
            Provider = EmbeddingProvider.Cpu,
            PrecisionOverride = EmbeddingPrecision.Fp32,
        };
        Directory.CreateDirectory(options.ModelDirectory);
        WriteTinyVocab(options.VocabPath);
        File.WriteAllBytes(options.ModelPath, TinyEmbedderModel(options.Dimensions));

        var store = new PreloadedModelStore(options);
        using var embedder = new TextEmbedder(options, store, NullLogger<TextEmbedder>.Instance);

        Assert.True(await embedder.EnsureReadyAsync());

        // Simulate Reset landing after EmbedBatch completes but before EmbedQueries inserts into _recent.
        embedder.BeforeCacheInsertForTest = () => embedder.Reset();
        var afterReset = embedder.Embed("boxing manga");
        Assert.Equal(options.Dimensions, afterReset.Length);
        Assert.Equal(0, embedder.RecentCount);

        // Simulate ReleaseIfIdle landing in the same window.
        Assert.True(await embedder.EnsureReadyAsync());
        embedder.BeforeCacheInsertForTest = () => Assert.True(embedder.ReleaseIfIdle(TimeSpan.Zero));
        var afterUnload = embedder.Embed("boxing manga");
        Assert.Equal(options.Dimensions, afterUnload.Length);
        Assert.Equal(0, embedder.RecentCount);

        // Without an intervening reset or unload, caching works normally.
        embedder.BeforeCacheInsertForTest = null;
        Assert.True(await embedder.EnsureReadyAsync());
        _ = embedder.Embed("boxing manga");
        Assert.Equal(1, embedder.RecentCount);
    }

    private sealed class PreloadedModelStore(EmbeddingOptions options)
        : EmbeddingModelStore(new FakeDumpHttpClientFactory([]), options, NullLogger<EmbeddingModelStore>.Instance)
    {
        public override Task EnsureAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private static void WriteTinyVocab(string path)
    {
        var lines = new List<string> { "[PAD]" };
        while (lines.Count < 100)
        {
            lines.Add($"[unused{lines.Count}]");
        }

        lines.AddRange(["[UNK]", "[CLS]", "[SEP]", "[MASK]", "boxing", "manga"]);
        File.WriteAllLines(path, lines);
    }

    /// <summary>Minimal ONNX graph accepting input_ids and attention_mask [batch, seq] and outputting sentence_embedding [batch, dim].</summary>
    private static byte[] TinyEmbedderModel(int dim)
    {
        var ones = Enumerable.Repeat(1f, dim).ToArray();
        var onesBytes = new byte[ones.Length * sizeof(float)];
        Buffer.BlockCopy(ones, 0, onesBytes, 0, onesBytes.Length);

        var graph = new Proto()
            .Message(1, new Proto().Text(1, "input_ids").Text(2, "f_ids").Text(4, "Cast")
                .Message(5, new Proto().Text(1, "to").Varint(3, 1).Varint(20, 2)))
            .Message(1, new Proto().Text(1, "attention_mask").Text(2, "f_mask").Text(4, "Cast")
                .Message(5, new Proto().Text(1, "to").Varint(3, 1).Varint(20, 2)))
            .Message(1, new Proto().Text(1, "f_ids").Text(1, "f_mask").Text(2, "sum").Text(4, "Add"))
            .Message(1, new Proto().Text(1, "sum").Text(2, "pooled").Text(4, "ReduceMean")
                .Message(5, new Proto().Text(1, "axes").Varint(7, 1).Varint(20, 7))
                .Message(5, new Proto().Text(1, "keepdims").Varint(3, 1).Varint(20, 2)))
            .Message(1, new Proto().Text(1, "pooled").Text(1, "bias").Text(2, "sentence_embedding").Text(4, "Add"))
            .Text(2, "tiny_embedder")
            .Message(5, new Proto().Varint(1, 1).Varint(1, (ulong)dim).Varint(2, 1).Text(8, "bias").Bytes(9, onesBytes))
            .Message(11, DynamicValueInfo("input_ids", elemType: 7, "batch", "seq"))
            .Message(11, DynamicValueInfo("attention_mask", elemType: 7, "batch", "seq"))
            .Message(12, PooledValueInfo("sentence_embedding", elemType: 1, "batch", dim));

        return new Proto()
            .Varint(1, 8)
            .Message(8, new Proto().Varint(2, 13))
            .Message(7, graph)
            .ToArray();
    }

    private static Proto DynamicValueInfo(string name, ulong elemType, params string[] dimParams)
    {
        var shape = new Proto();
        foreach (var p in dimParams)
        {
            shape.Message(1, new Proto().Text(2, p));
        }

        var tensorType = new Proto().Varint(1, elemType).Message(2, shape);
        return new Proto().Text(1, name).Message(2, new Proto().Message(1, tensorType));
    }

    private static Proto PooledValueInfo(string name, ulong elemType, string d0, int d1)
    {
        var shape = new Proto()
            .Message(1, new Proto().Text(2, d0))
            .Message(1, new Proto().Varint(1, (ulong)d1));
        var tensorType = new Proto().Varint(1, elemType).Message(2, shape);
        return new Proto().Text(1, name).Message(2, new Proto().Message(1, tensorType));
    }

    private sealed class Proto
    {
        private readonly MemoryStream _buffer = new();

        public Proto Varint(int field, ulong value)
        {
            Write(((ulong)field << 3) | 0);
            Write(value);
            return this;
        }

        public Proto Bytes(int field, byte[] value)
        {
            Write(((ulong)field << 3) | 2);
            Write((ulong)value.Length);
            _buffer.Write(value);
            return this;
        }

        public Proto Text(int field, string value) => Bytes(field, System.Text.Encoding.UTF8.GetBytes(value));

        public Proto Message(int field, Proto child) => Bytes(field, child.ToArray());

        public byte[] ToArray() => _buffer.ToArray();

        private void Write(ulong value)
        {
            while (value >= 0x80)
            {
                _buffer.WriteByte((byte)((value & 0x7F) | 0x80));
                value >>= 7;
            }

            _buffer.WriteByte((byte)value);
        }
    }
}
