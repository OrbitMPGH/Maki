using System.Collections.Concurrent;
using Maki.Core.Io;
using Maki.Metadata.Embedding;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.Tokenizers;

namespace Maki.Metadata.SearchProfiles;

/// <summary>
/// Optional local ONNX cross-encoder reranker (<c>jina-reranker-v1-turbo-en</c> int8, ~38 MB)
/// used strictly as Stage 2 of descriptive search. Downloads lazily on first Describe search,
/// scores up to <see cref="RerankerOptions.RerankDepth"/> query-document pairs, and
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
    private const long EndToken = 2;    // </s>
    private const string UnknownToken = "<unk>";
    private const long MinModelBytes = 10_000_000; // ~38 MB
    private const long MinVocabBytes = 100_000;    // ~854 KB
    private const long MinMergesBytes = 100_000;   // ~336 KB

    private static readonly int Workers = Math.Min(4, Environment.ProcessorCount);
    private static readonly string[] InputNames = ["input_ids", "attention_mask"];
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(5);

    private static readonly ConcurrentDictionary<string, byte> DeletedCorruptModels =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly ReaderWriterLockSlim _sessionLock = new();

    private readonly CancellationTokenSource _stopping = new();
    private volatile bool _disposed;
    private int _warming;
    private bool _filesChecked;
    private long _lastUsedTicks = DateTime.UtcNow.Ticks;
    private long _failedUntilTicks;
    private volatile InferenceSession? _session;
    private BpeTokenizer? _tokenizer;
    private OrtCpuArena? _arena;
    private string[] _outputNames = ["logits"];

    public int RerankDepth => options.RerankDepth;

    public bool IsReady => _session is not null;

    public bool IsEnabled => options.Enabled && embeddingOptions.Enabled;

    /// <summary>A rerank asked for now can run: the files are here and loading them has not just failed.</summary>
    public bool CanRerank => IsEnabled && (IsReady || (!InFailureBackoff() && IsPresent()));

    public bool IsPresent() => Files.All(f => f.IsPresent);

    /// <summary>
    /// Downloads and loads the model in the background, for a rerank about to be asked for. A download never
    /// belongs to a search: the next keystroke cancels that, and 38 MB would start from nothing every time.
    /// </summary>
    public void Warm()
    {
        if (!IsEnabled || _disposed || _session is not null || InFailureBackoff() || Interlocked.Exchange(ref _warming, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await EnsureReadyAsync(_stopping.Token);
            }
            finally
            {
                Volatile.Write(ref _warming, 0);
            }
        });
    }

    /// <summary>Downloads the reranker files if needed and loads the ONNX session. Idempotent.</summary>
    public virtual async Task<bool> EnsureReadyAsync(CancellationToken ct = default)
    {
        if (!IsEnabled || _disposed)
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
        OrtCpuArena? arena = null;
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

            BpeTokenizer tokenizer;
            try
            {
                tokenizer = CreateTokenizer(options.VocabPath, options.MergesPath);
            }
            catch (Exception ex) when (ModelDownload.IsBadContent(ex) && !DeletedCorruptModels.ContainsKey(options.VocabPath))
            {
                if (Delete(options.VocabPath, options.MergesPath))
                {
                    DeletedCorruptModels.TryAdd(options.VocabPath, 0);
                }

                throw;
            }

            using var sessionOptions = OnnxMemoryOptions.Create(1, fixedShapes: false);

            // Without an arena half the time went to the kernel mapping and unmapping attention tensors
            // of up to 100 MB each. Shrinking after every card keeps nothing resident between them.
            sessionOptions.EnableCpuMemArena = true;
            arena = OrtCpuArena.TryAcquire();
            if (arena is not null)
            {
                sessionOptions.AddSessionConfigEntry("session.use_env_allocators", "1");
            }

            try
            {
                loading = new InferenceSession(options.ModelPath, sessionOptions);
            }
            catch (OnnxRuntimeException ex) when (IsCorruptModel(ex) &&
                                                  !DeletedCorruptModels.ContainsKey(options.ModelPath))
            {
                if (Delete(options.ModelPath))
                {
                    DeletedCorruptModels.TryAdd(options.ModelPath, 0);
                }

                throw;
            }

            PageCache.DropAfterScan(options.ModelPath);

            ObjectDisposedException.ThrowIf(_disposed, this);
            _outputNames = loading.OutputMetadata.ContainsKey("logits")
                ? ["logits"]
                : [loading.OutputMetadata.Keys.First()];
            _tokenizer = tokenizer;
            _arena = arena;
            _session = loading;
            Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
            logger.LogInformation("Cross-encoder reranker ready ({Model})", options.FolderName);
            return true;
        }
        catch (Exception ex)
        {
            if (loading is null || !ReferenceEquals(_session, loading))
            {
                loading?.Dispose();
                arena?.Dispose();
            }

            if (ct.IsCancellationRequested || _disposed)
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
            var pairs = documents
                .Select((document, at) => (At: at, Ids: BuildPair(
                    queryIds, Encode(tokenizer, document), options.MaxTokens, options.MaxQueryTokens)))
                .OrderByDescending(p => p.Ids.Length)
                .ToArray();
            var scores = new float[pairs.Length];

            // The next keystroke cancels a rerank, which is seconds of CPU on a small machine.
            using var runOptions = OrtCpuArena.CreateShrinkRunOptions();
            using var stop = ct.Register(static o => ((RunOptions)o!).Terminate = true, runOptions);

            // One card at a time on one thread each. The quantised model scales by everything in a batch, so cards
            // batched together changed each other's scores, and padding them to one length cost time and memory.
            var next = -1;
            Parallel.For(0, Workers, _ =>
            {
                for (int i; !ct.IsCancellationRequested && (i = Interlocked.Increment(ref next)) < pairs.Length;)
                {
                    try
                    {
                        scores[pairs[i].At] = Score(session, runOptions, pairs[i].Ids);
                    }
                    catch (OnnxRuntimeException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                }
            });
            ct.ThrowIfCancellationRequested();

            Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
            return scores;
        }
        finally
        {
            _sessionLock.ExitReadLock();
        }
    }

    private float Score(InferenceSession session, RunOptions runOptions, long[] ids)
    {
        var mask = new long[ids.Length];
        Array.Fill(mask, 1L);
        long[] shape = [1, ids.Length];
        using var inputIds = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, ids.AsMemory(), shape);
        using var attention = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, mask.AsMemory(), shape);
        using var results = session.Run(runOptions, InputNames, [inputIds, attention], _outputNames);
        return results[0].GetTensorDataAsSpan<float>()[0];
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
                _arena?.Dispose();
                _arena = null;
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

    private ModelFile[] Files =>
    [
        new(options.ModelPath, options.ModelUrl, MinModelBytes, $"reranker model ({options.FolderName})", options.ModelSha256),
        new(options.VocabPath, options.VocabUrl, MinVocabBytes, "reranker vocab", options.VocabSha256),
        new(options.MergesPath, options.MergesUrl, MinMergesBytes, "reranker merges", options.MergesSha256),
    ];

    /// <summary>
    /// Downloads what is missing, and the word lists again when they are damaged, asked for once. The model is not
    /// hashed on a load: at 38 MB that takes longer than the lists, and a broken one mostly fails to load and is deleted.
    /// </summary>
    private async Task EnsureFilesAsync(CancellationToken ct)
    {
        if (_filesChecked && IsPresent())
        {
            return;
        }

        Directory.CreateDirectory(options.ModelDirectory);
        HttpClient Client() => httpClientFactory.CreateClient(HttpClientName);
        foreach (var file in Files.Where(f => !f.IsPresent))
        {
            await ModelDownload.DownloadAsync(Client(), file, logger, ct);
        }

        if (!_filesChecked)
        {
            foreach (var list in Files.Skip(1))
            {
                await ModelDownload.RepairAsync(Client, list, logger, ct);
            }

            _filesChecked = true;
        }
    }

    private bool InFailureBackoff() => DateTime.UtcNow.Ticks < Interlocked.Read(ref _failedUntilTicks);

    private static bool IsCorruptModel(OnnxRuntimeException ex) =>
        ex.Message.Contains("InvalidProtobuf", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("InvalidGraph", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("NoModel", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("Protobuf parsing failed", StringComparison.OrdinalIgnoreCase);

    private static bool Delete(params string[] paths)
    {
        foreach (var path in paths)
        {
            ModelDownload.TryDelete(path);
        }

        return !paths.Any(File.Exists);
    }

    /// <summary>
    /// Waits for a load and for running reranks, which use the native session. One that outlasts the wait
    /// keeps its session: the process is ending, and freeing it under a running card would crash it.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stopping.Cancel();
        if (!_initLock.Wait(DisposeWait))
        {
            return;
        }

        try
        {
            if (!_sessionLock.TryEnterWriteLock(DisposeWait))
            {
                return;
            }

            try
            {
                _session?.Dispose();
                _session = null;
                _arena?.Dispose();
                _arena = null;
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
}
