namespace Maki.Metadata.Tests;
public class TextEmbedderCorruptModelTests : IDisposable {
    private readonly string _root = Combine(GetTempPath(), $"maki-corrupt-model-{Guid.NewGuid():N}");
    public void Dispose() {
        if (Directory.Exists(_root)) { Directory.Delete(_root, recursive: true); }
    }
    private (TextEmbedder Embedder, EmbeddingOptions Options) CorruptModel(string name) {
        var options = new EmbeddingOptions(Combine(_root, name), "", "", EmbeddingModelProfile.Base);
        Directory.CreateDirectory(options.ModelDirectory);
        var garbage = new byte[21_000_000];
        new Random(1).NextBytes(garbage);
        File.WriteAllBytes(options.ModelPath, garbage);
        var vocab = new List<string> { "[PAD]", "[UNK]", "[CLS]", "[SEP]", "[MASK]" };
        vocab.AddRange(Enumerable.Range(0, 12_000).Select(i => $"word{i}"));
        File.WriteAllLines(options.VocabPath, vocab);
        var store = new EmbeddingModelStore(new FakeDumpHttpClientFactory([]), options, NullLogger<EmbeddingModelStore>.Instance);
        return (new TextEmbedder(options, store, NullLogger<TextEmbedder>.Instance), options);
    }
    [Fact] public async Task Each_corrupt_model_is_deleted_not_only_the_first() {
        var (first, firstOptions) = CorruptModel("one");
        var (second, secondOptions) = CorruptModel("two");
        using (first)
        using (second) { False(await first.EnsureReadyAsync()); False(await second.EnsureReadyAsync()); }
        False(File.Exists(firstOptions.ModelPath));
        False(File.Exists(secondOptions.ModelPath));
    }
}
