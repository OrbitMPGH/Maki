using System.Buffers;
using System.Collections.Concurrent;
using Maki.Core.Io;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.Tokenizers;

namespace Maki.Metadata.SearchProfiles;

/// <summary>
/// Optional local ONNX cross-encoder reranker (<c>jina-reranker-v1-turbo-en</c> int8, ~38 MB)
/// used strictly as Stage 2 of descriptive search. Downloads lazily on first Describe search,
/// scores up to <see cref="RerankerOptions.RerankDepth"/> query-document pairs in batches, and
/// unloads when idle alongside <see cref="TextEmbedder"/>. Any load, download, or inference
/// failure returns null so callers fall back silently to Stage-1 ranking.
/// </summary>
public class CrossEncoderReranker(
    RerankerOptions options,
    EmbeddingOptions embeddingOptions,
    IHttpClientFactory httpClientFactory,
    ILogger<CrossEncoderReranker> logger) : IDisposable
{
    public const string HttpClientName = "reranker-model";

    private const long StartToken = 0;  // <s>
    private const long PadToken = 1;    // <pad>
    private const long EndToken = 2;    // </s>
    private const string UnknownToken = "<unk>";
    private const long MinModelBytes = 10_000_000; // ~38 MB
    private const long MinVocabBytes = 100_000;    // ~854 KB
    private const long MinMergesBytes = 100_000;   // ~336 KB
    private const int MaxPooledLongs = 8192;       // 64 KB < 85 KB LOH threshold

    private static readonly string[] InputNames = ["input_ids", "attention_mask"];
    private static readonly RunOptions DefaultRunOptions = new();
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(5);

    private static readonly ConcurrentDictionary<string, byte> DeletedCorruptModels =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly ReaderWriterLockSlim _sessionLock = new();

    private long _lastUsedTicks = DateTime.UtcNow.Ticks;
    private long _failedUntilTicks;
    private volatile InferenceSession? _session;
    private BpeTokenizer? _tokenizer;
    private string[] _outputNames = ["logits"];

    public int RerankDepth => options.RerankDepth;

    public bool IsReady => _session is not null;

    public bool IsEnabled => options.Enabled && embeddingOptions.Enabled;

    public bool IsPresent() =>
        FileAtLeast(options.ModelPath, MinModelBytes) &&
        FileAtLeast(options.VocabPath, MinVocabBytes) &&
        FileAtLeast(options.MergesPath, MinMergesBytes);

    /// <summary>Downloads the reranker files if needed and loads the ONNX session. Idempotent.</summary>
    public virtual async Task<bool> EnsureReadyAsync(CancellationToken ct = default)
    {
        if (!IsEnabled)
        {
            return false;
        }

        if (_session is not null)
        {
            Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
            return true;
        }

        if (InFailureBackoff())
        {
            return false;
        }

        await _initLock.WaitAsync(ct);
        InferenceSession? loading = null;
        try
        {
            if (_session is not null)
            {
                Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
                return true;
            }

            if (InFailureBackoff())
            {
                return false;
            }

            await EnsureFilesAsync(ct);

            var tokenizer = CreateTokenizer(options.VocabPath, options.MergesPath);
            using var sessionOptions = OnnxMemoryOptions.Create(
                Math.Min(4, Environment.ProcessorCount), fixedShapes: false);
            try
            {
                loading = new InferenceSession(options.ModelPath, sessionOptions);
            }
            catch (OnnxRuntimeException ex) when (IsCorruptModel(ex) &&
                                                  !DeletedCorruptModels.ContainsKey(options.ModelPath))
            {
                if (DeleteModelFiles())
                {
                    DeletedCorruptModels.TryAdd(options.ModelPath, 0);
                }

                throw;
            }

            PageCache.DropAfterScan(options.ModelPath);

            _outputNames = loading.OutputMetadata.ContainsKey("logits")
                ? ["logits"]
                : [loading.OutputMetadata.Keys.First()];
            _tokenizer = tokenizer;
            _session = loading;
            Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
            logger.LogInformation("Cross-encoder reranker ready ({Model})", options.FolderName);
            return true;
        }
        catch (Exception ex)
        {
            if (loading is not null && !ReferenceEquals(_session, loading))
            {
                loading.Dispose();
            }

            if (ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Cross-encoder reranker initialization cancelled");
                return false;
            }

            Interlocked.Exchange(ref _failedUntilTicks, (DateTime.UtcNow + FailureBackoff).Ticks);
            logger.LogWarning(
                ex,
                "Failed to initialize the cross-encoder reranker; falling back to Stage 1 for {Minutes} minute(s)",
                FailureBackoff.TotalMinutes);
            return false;
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>
    /// Scores each document against <paramref name="query"/> and returns raw cross-encoder logits
    /// in the same order, or null when the reranker is disabled, unavailable, or fails.
    /// </summary>
    public virtual async Task<float[]?> ScoreAsync(
        string query, IReadOnlyList<string> documents, CancellationToken ct = default)
    {
        if (documents.Count == 0 || !await EnsureReadyAsync(ct))
        {
            return null;
        }

        try
        {
            return await Task.Run(() => ScoreCore(query, documents, ct), ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Cross-encoder reranking failed; falling back to Stage 1");
            return null;
        }
    }

    private float[]? ScoreCore(string query, IReadOnlyList<string> documents, CancellationToken ct)
    {
        _sessionLock.EnterReadLock();
        try
        {
            var session = _session;
            var tokenizer = _tokenizer;
            if (session is null || tokenizer is null)
            {
                return null;
            }

            var queryIds = Encode(tokenizer, query);
            var n = documents.Count;
            var allPairs = new (int OrigIdx, long[] InputIds)[n];
            for (var i = 0; i < n; i++)
            {
                allPairs[i] = (i, BuildPair(
                    queryIds, Encode(tokenizer, documents[i]), options.MaxTokens, options.MaxQueryTokens));
            }

            // Group similar sequence lengths into the same batch so one long card does not force
            // short cards to pad out to MaxTokens.
            Array.Sort(allPairs, (a, b) => a.InputIds.Length.CompareTo(b.InputIds.Length));

            var batchSize = Math.Max(1, options.BatchSize);
            var scores = new float[n];
            var batchLogits = new float[Math.Min(batchSize, n)];

            for (var start = 0; start < n; start += batchSize)
            {
                ct.ThrowIfCancellationRequested();
                var count = Math.Min(batchSize, n - start);
                var batchPairs = new long[count][];
                for (var i = 0; i < count; i++)
                {
                    batchPairs[i] = allPairs[start + i].InputIds;
                }

                var maxLen = allPairs[start + count - 1].InputIds.Length;
                RunBatch(session, batchPairs, maxLen, batchLogits.AsSpan(0, count));
                for (var i = 0; i < count; i++)
                {
                    scores[allPairs[start + i].OrigIdx] = batchLogits[i];
                }
            }

            Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
            return scores;
        }
        finally
        {
            _sessionLock.ExitReadLock();
        }
    }

    private void RunBatch(
        InferenceSession session,
        long[][] pairs,
        int maxLen,
        Span<float> dest)
    {
        var batch = pairs.Length;
        var total = batch * maxLen;
        var poolable = total <= MaxPooledLongs;
        var inputIdsBuf = poolable ? ArrayPool<long>.Shared.Rent(total) : new long[total];
        var maskBuf = poolable ? ArrayPool<long>.Shared.Rent(total) : new long[total];

        try
        {
            Array.Fill(inputIdsBuf, PadToken, 0, total);
            Array.Clear(maskBuf, 0, total);

            for (var b = 0; b < batch; b++)
            {
                var ids = pairs[b];
                var rowOffset = b * maxLen;
                ids.CopyTo(inputIdsBuf.AsSpan(rowOffset));
                maskBuf.AsSpan(rowOffset, ids.Length).Fill(1L);
            }

            long[] shape = [batch, maxLen];
            using var inputIdsVal = OrtValue.CreateTensorValueFromMemory(
                OrtMemoryInfo.DefaultInstance, inputIdsBuf.AsMemory(0, total), shape);
            using var maskVal = OrtValue.CreateTensorValueFromMemory(
                OrtMemoryInfo.DefaultInstance, maskBuf.AsMemory(0, total), shape);

            using var results = session.Run(DefaultRunOptions, InputNames, [inputIdsVal, maskVal], _outputNames);
            var output = results[0];
            var dims = output.GetTensorTypeAndShape().Shape;
            var stride = dims.Length >= 2 ? (int)dims[^1] : 1;
            var data = output.GetTensorDataAsSpan<float>();
            for (var b = 0; b < batch; b++)
            {
                dest[b] = data[b * stride];
            }
        }
        finally
        {
            if (poolable)
            {
                ArrayPool<long>.Shared.Return(inputIdsBuf);
                ArrayPool<long>.Shared.Return(maskBuf);
            }
        }
    }

    /// <summary>
    /// The model's own tokenizer: plain character BPE over lower-cased words and punctuation runs, not
    /// the byte-level kind <see cref="TextEmbedder"/> uses for Qwen. Checked against the reference
    /// tokenizer over 11,000 cards and queries (research/descriptive-search/eval).
    /// </summary>
    internal static BpeTokenizer CreateTokenizer(string vocabPath, string mergesPath)
    {
        using var vocab = File.OpenRead(vocabPath);
        using var merges = File.OpenRead(mergesPath);
        return BpeTokenizer.Create(
            vocab, merges, PreTokenizer.CreateWordOrNonWord(), normalizer: null, unknownToken: UnknownToken);
    }

    internal static IReadOnlyList<int> Encode(BpeTokenizer tokenizer, string? text)
    {
        text ??= string.Empty;
        try
        {
            text = text.Normalize();
        }
        catch (ArgumentException)
        {
            // A character cut in half by truncation. The rest of the text still scores.
        }

        return tokenizer.EncodeToIds(text.ToLowerInvariant());
    }

    /// <summary>
    /// Builds <c>&lt;s&gt; query &lt;/s&gt;&lt;/s&gt; card &lt;/s&gt;</c>, truncated to fit <paramref name="maxTokens"/>.
    /// </summary>
    internal static long[] BuildPair(
        IReadOnlyList<int> queryIds,
        IReadOnlyList<int> docIds,
        int maxTokens,
        int maxQueryTokens)
    {
        var budget = Math.Max(0, maxTokens - 4);
        var qLen = Math.Min(queryIds.Count, Math.Clamp(maxQueryTokens, 0, budget));
        var dLen = Math.Min(docIds.Count, budget - qLen);

        var ids = new long[qLen + dLen + 4];
        ids[0] = StartToken;
        for (var i = 0; i < qLen; i++)
        {
            ids[1 + i] = queryIds[i];
        }

        ids[1 + qLen] = EndToken;
        ids[2 + qLen] = EndToken;
        for (var i = 0; i < dLen; i++)
        {
            ids[3 + qLen + i] = docIds[i];
        }

        ids[^1] = EndToken;
        return ids;
    }

    /// <summary>
    /// Drops the session when nothing has reranked for <paramref name="idleFor"/>, and reports
    /// whether it did. Takes both locks without blocking so an in-flight search is never stalled.
    /// </summary>
    public bool ReleaseIfIdle(TimeSpan idleFor)
    {
        if (_session is null)
        {
            return false;
        }

        var idle = DateTime.UtcNow - new DateTime(Interlocked.Read(ref _lastUsedTicks), DateTimeKind.Utc);
        if (idle < idleFor)
        {
            return false;
        }

        if (!_initLock.Wait(0))
        {
            return false;
        }

        try
        {
            if (!_sessionLock.TryEnterWriteLock(0))
            {
                return false;
            }

            try
            {
                if (_session is null)
                {
                    return false;
                }

                _session.Dispose();
                _session = null;
                _tokenizer = null;
                logger.LogInformation(
                    "Unloaded the cross-encoder reranker after {Minutes:F0} idle minute(s); it reloads on next use",
                    idle.TotalMinutes);
                return true;
            }
            finally
            {
                _sessionLock.ExitWriteLock();
            }
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task EnsureFilesAsync(CancellationToken ct)
    {
        if (IsPresent())
        {
            return;
        }

        Directory.CreateDirectory(options.ModelDirectory);
        var client = httpClientFactory.CreateClient(HttpClientName);

        if (!FileAtLeast(options.ModelPath, MinModelBytes))
        {
            await DownloadAsync(
                client, options.ModelUrl, options.ModelPath, MinModelBytes,
                $"reranker model ({options.FolderName})", ct);
        }

        if (!FileAtLeast(options.VocabPath, MinVocabBytes))
        {
            await DownloadAsync(
                client, options.VocabUrl, options.VocabPath, MinVocabBytes,
                "reranker vocab", ct);
        }

        if (!FileAtLeast(options.MergesPath, MinMergesBytes))
        {
            await DownloadAsync(
                client, options.MergesUrl, options.MergesPath, MinMergesBytes,
                "reranker merges", ct);
        }
    }

    private async Task DownloadAsync(
        HttpClient client, string url, string destination, long minBytes, string label, CancellationToken ct)
    {
        logger.LogInformation("Downloading {Label}...", label);
        var staging = destination + ".partial";
        try
        {
            using (var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var source = new StallTimeoutStream(await response.Content.ReadAsStreamAsync(ct));
                await using var output = File.Create(staging);
                await source.CopyToAsync(output, ct);
            }

            var size = new FileInfo(staging).Length;
            if (size < minBytes)
            {
                throw new InvalidOperationException(
                    $"Downloaded {label} is too small ({size} bytes), expected at least {minBytes}");
            }

            File.Move(staging, destination, overwrite: true);
            logger.LogInformation("Installed {Label} at {Path} ({Size} bytes)", label, destination, size);
        }
        catch
        {
            TryDelete(staging);
            throw;
        }
    }

    private bool InFailureBackoff() => DateTime.UtcNow.Ticks < Interlocked.Read(ref _failedUntilTicks);

    private static bool IsCorruptModel(OnnxRuntimeException ex) =>
        ex.Message.Contains("InvalidProtobuf", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("InvalidGraph", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("NoModel", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("Protobuf parsing failed", StringComparison.OrdinalIgnoreCase);

    private bool DeleteModelFiles()
    {
        TryDelete(options.ModelPath);
        return !File.Exists(options.ModelPath);
    }

    private static bool FileAtLeast(string path, long bytes) =>
        File.Exists(path) && new FileInfo(path).Length >= bytes;

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose() => _session?.Dispose();
}
