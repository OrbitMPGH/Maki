using System.Security.Cryptography;
using System.Text;
using Maki.Metadata.Embedding;
using Maki.Metadata.SearchProfiles;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Metadata.Tests;

/// <summary>A damaged word list of plausible size is fetched again: it used to be kept for good, since only its size was checked.</summary>
public sealed class ModelDownloadTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maki-model-download-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private (EmbeddingModelStore Store, EmbeddingOptions Options) Embedding(byte[] good, byte[] served)
    {
        var profile = EmbeddingModelProfile.Base with { VocabSha256 = Hash(good) };
        var options = new EmbeddingOptions(_root, Path.Combine(_root, "e.db"), _root, profile);
        Directory.CreateDirectory(options.ModelDirectory);
        using (var model = File.Create(options.ModelPath))
        {
            model.SetLength(20_000_000);
        }

        var http = new FakeDumpHttpClientFactory(new() { ["vocab.txt"] = served });
        return (new EmbeddingModelStore(http, options, NullLogger<EmbeddingModelStore>.Instance), options);
    }

    private static byte[] Words(int count) => Encoding.UTF8.GetBytes(string.Join('\n', Enumerable.Range(0, count).Select(i => $"word{i}")));

    [Fact]
    public async Task A_shortened_vocabulary_is_replaced()
    {
        var good = Words(20_000);
        var (store, options) = Embedding(good, good);
        await File.WriteAllBytesAsync(options.VocabPath, good[..120_000]);

        await store.EnsureAsync();

        Assert.Equal(good, await File.ReadAllBytesAsync(options.VocabPath));
    }

    [Fact]
    public async Task A_damaged_download_is_never_installed()
    {
        var good = Words(20_000);
        var (store, options) = Embedding(good, good[..150_000]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.EnsureAsync());
        Assert.False(File.Exists(options.VocabPath));

        // With a file in place that differs, search goes on with it until a whole one can be had.
        var old = good[..120_000];
        await File.WriteAllBytesAsync(options.VocabPath, old);
        await store.EnsureAsync();
        Assert.Equal(old, await File.ReadAllBytesAsync(options.VocabPath));
        Assert.Empty(Directory.GetFiles(options.ModelDirectory, "*.partial"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_shortened_reranker_word_list_is_replaced_or_deleted(bool hashKnown)
    {
        var (vocab, merges) = WordLists();
        var options = new RerankerOptions(_root)
        {
            ModelUrl = "https://fixture.test/model.onnx",
            VocabUrl = "https://fixture.test/vocab.json",
            MergesUrl = "https://fixture.test/merges.txt",
            VocabSha256 = hashKnown ? Hash(vocab) : null,
            MergesSha256 = hashKnown ? Hash(merges) : null,
        };
        Directory.CreateDirectory(options.ModelDirectory);
        await File.WriteAllBytesAsync(options.ModelPath, new byte[10_000_001]);
        await File.WriteAllBytesAsync(options.VocabPath, vocab[..200_000]);
        await File.WriteAllBytesAsync(options.MergesPath, merges);
        var embedding = new EmbeddingOptions(_root, Path.Combine(_root, "e.db"), _root, EmbeddingModelProfile.Base) { Enabled = true };
        using var reranker = new CrossEncoderReranker(
            options, embedding, new FakeDumpHttpClientFactory(new() { ["vocab.json"] = vocab }), NullLogger<CrossEncoderReranker>.Instance);

        // The model here is no model, so the reranker never gets ready; the word lists come before it.
        Assert.False(await reranker.EnsureReadyAsync());

        if (hashKnown)
        {
            Assert.Equal(vocab, await File.ReadAllBytesAsync(options.VocabPath));
            CrossEncoderReranker.CreateTokenizer(options.VocabPath, options.MergesPath);
        }
        else
        {
            // Missing, so the next try downloads both.
            Assert.False(File.Exists(options.VocabPath));
            Assert.False(File.Exists(options.MergesPath));
        }
    }

    [Fact]
    public void Files_from_another_address_are_not_held_to_the_shipped_hashes()
    {
        Assert.NotNull(new RerankerOptions(_root) { VocabUrl = RerankerOptions.DefaultVocabUrl }.VocabSha256);
        Assert.Null(new RerankerOptions(_root) { VocabUrl = "https://mirror.test/vocab.json" }.VocabSha256);
    }

    /// <summary>Every word of up to three letters, which makes both files as large as the size check wants.</summary>
    private static (byte[] Vocab, byte[] Merges) WordLists()
    {
        var letters = Enumerable.Range('a', 26).Select(c => ((char)c).ToString()).ToList();
        var pairs = letters.SelectMany(a => letters.Select(b => (Left: a, Right: b))).ToList();
        var triples = pairs.SelectMany(p => letters.Select(c => (Left: p.Left + p.Right, Right: c))).ToList();
        var words = new[] { "<s>", "<pad>", "</s>", "<unk>" }.Concat(letters).Concat(pairs.Concat(triples).Select(m => m.Left + m.Right));
        var vocab = "{" + string.Join(',', words.Select((w, i) => $"\"{w}\":{i}")) + "}";
        var merges = "#version: 0.2" + new string(' ', 20_000) + "\n" + string.Join('\n', pairs.Concat(triples).Select(m => $"{m.Left} {m.Right}")) + "\n";
        return (Encoding.UTF8.GetBytes(vocab), Encoding.UTF8.GetBytes(merges));
    }
}
