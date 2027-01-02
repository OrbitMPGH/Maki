using System.Buffers;
using System.Collections.Concurrent;
using Maki.Core.Io;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace Maki.Metadata.Embedding;

/// <summary>
/// Turns text into a unit-normalized embedding vector using the configured local ONNX model.
/// Tokenize → ONNX forward pass → pool → L2 normalize, where the tokenizer and the pooling both come
/// from <see cref="EmbeddingModelProfile"/> rather than being assumed (the shipped models are
/// WordPiece + CLS, but the eval harness scores byte-level BPE decoders and SentencePiece encoders
/// through this same class).
/// Runs in-process on CPU by default; <see cref="EmbeddingOptions.Provider"/> can ask for CUDA on
/// a machine built against the GPU package, which is how the published index is generated.
/// Thread-safe once initialized.
/// </summary>
public sealed class TextEmbedder(
    EmbeddingOptions options,
    EmbeddingModelStore modelStore,
    ILogger<TextEmbedder> logger) : IDisposable
{
    private const long ClsToken = 101;
    private const long SepToken = 102;

    /// <summary>Qwen's end-of-text id, used only as the stand-in for empty input on a decoder.</summary>
    private const long EosToken = 151643;

    private const string TokenTypeIdsInput = "token_type_ids";

    /// <summary>The pooled output of a graph that pools itself. See <see cref="EmbeddingPooling.Pooled"/>.</summary>
    private const string PooledOutput = "sentence_embedding";

    private const string HiddenStateOutput = "last_hidden_state";

    private static readonly string[] PooledOutputNames = [PooledOutput];
    private static readonly string[] HiddenStateOutputNames = [HiddenStateOutput];
    private static readonly string[] TwoInputNames = ["input_ids", "attention_mask"];
    private static readonly string[] ThreeInputNames = ["input_ids", "attention_mask", TokenTypeIdsInput];
    private static readonly RunOptions DefaultRunOptions = new();

    /// <summary>Upper bound for ArrayPool&lt;long&gt; rentals so batch tensors never pin LOH arrays in the shared pool.</summary>
    private const int MaxPooledLongs = 8192; // 64 KB < 85 KB LOH threshold

    private readonly SemaphoreSlim _initLock = new(1, 1);

    /// <summary>
    /// Held for reading by every pass and for writing by an idle unload, so a session can never be
    /// disposed out from under a native <c>Run</c>. Writing is always attempted without blocking:
    /// a busy embedder simply keeps its session until the next tick.
    /// </summary>
    private readonly ReaderWriterLockSlim _sessionLock = new();

    private long _lastUsedTicks = DateTime.UtcNow.Ticks;
    private long _sessionGeneration;
    private volatile InferenceSession? _session;
    private Tokenizer? _tokenizer;
    private bool _usesTokenTypeIds;
    private string[] _allOutputNames = [];

    public int Dimensions => options.Dimensions;
    public bool IsReady => _session is not null;

    internal event Action? Unloaded;

    /// <summary>
    /// False when embeddings are off or the last load failed and is still in its backoff, so a
    /// caller can tell a cold model it may wait for from one that will not load.
    /// </summary>
    public bool CanLoad => options.Enabled && (_session is not null || !InFailureBackoff());

    /// <summary>
    /// What the loaded session actually runs on, which is not always what was asked for: a CUDA
    /// request falls back to CPU rather than failing. Null until a session is loaded. The build tool
    /// checks this and refuses to start a pass that would silently take the slow path.
    /// </summary>
    public EmbeddingProvider? ActiveProvider { get; private set; }

    /// <summary>Downloads the model if needed and loads the session/tokenizer. Idempotent.</summary>
    public async Task<bool> EnsureReadyAsync(CancellationToken ct = default)
    {
        // Embeddings turned off: never load a session, so search/recs fall back to lexical/genre.
        if (!options.Enabled)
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

            // Another caller may have failed while this one waited on the lock.
            if (InFailureBackoff())
            {
                return false;
            }

            await modelStore.EnsureAsync(ct);
            try
            {
                _tokenizer ??= await CreateTokenizerAsync();
            }
            catch (Exception ex) when (ModelDownload.IsBadContent(ex) && !DeletedCorruptModels.ContainsKey(options.VocabPath))
            {
                if (modelStore.DeleteVocabFiles())
                {
                    DeletedCorruptModels.TryAdd(options.VocabPath, 0);
                }

                throw;
            }

            using var sessionOptions = CreateSessionOptions(out var provider);
            var mapped = provider == EmbeddingProvider.Cpu && options.MapWeights && options.Model.ModelDataUrl is null
                ? new MappedEmbeddingModel(options.ModelPath)
                : null;
            var session = loading = mapped is null ? null : TryLoadMapped(mapped);
            try
            {
                session ??= new InferenceSession(options.ModelPath, sessionOptions);
                loading = session;
            }
            catch (OnnxRuntimeException ex) when (IsCorruptModel(ex) &&
                                                  !DeletedCorruptModels.ContainsKey(options.ModelPath))
            {
                // The store only checks sizes, so a corrupt file would fail here on every attempt.
                // Provider and allocation failures are not the file's fault and must not cost a
                // re-download, and a file that parses badly twice will not be fixed by a third.
                // Remembered per model, and only once the files are actually gone.
                if (modelStore.DeleteModelFiles())
                {
                    DeletedCorruptModels.TryAdd(options.ModelPath, 0);
                }

                throw;
            }

            if (_mappedDataPath is null)
            {
                // The session holds its own copy of the weights, so the file's pages would only sit
                // in the container's page cache (about 110 MB) until the next load. A mapped
                // session's pages ARE its weights, and go when it unloads (DropMappedPages).
                PageCache.DropAfterScan(options.ModelPath);
                PageCache.DropAfterScan(options.ModelDataPath);
                if (mapped is not null)
                {
                    ScheduleMappedBuild(mapped);
                }
            }

            // Read the graph rather than assume it. token_type_ids is a BERT-family input that the
            // Gemma export simply does not declare, and ONNX Runtime rejects a run that feeds an
            // input the graph never asked for just as hard as one that omits a required input.
            // Published last: EmbedBatch and EnsureReadyAsync treat a non-null session as ready
            // without taking the init lock, so everything they depend on has to be set by then.
            _usesTokenTypeIds = session.InputMetadata.ContainsKey(TokenTypeIdsInput);
            _allOutputNames = [.. session.OutputMetadata.Keys];
            ActiveProvider = provider;
            _session = session;
            Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
            logger.LogInformation(
                "Text embedder ready ({Dim}-dim, model {Version}, {Precision} on {Provider}, weights {Weights})",
                Dimensions, options.ModelVersion, options.Precision, provider,
                _mappedDataPath is null ? "loaded" : "mapped");
            return true;
        }
        catch (Exception ex)
        {
            // Nothing was published, so a later plain load must not read as mapped.
            if (loading is not null && !ReferenceEquals(_session, loading))
            {
                loading.Dispose();
                _mappedDataPath = null;
            }

            if (ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Text embedder initialization cancelled");
                return false;
            }

            Interlocked.Exchange(ref _failedUntilTicks, (DateTime.UtcNow + FailureBackoff).Ticks);
            logger.LogError(ex, "Failed to initialize the text embedder; not retrying for {Minutes} minute(s)",
                FailureBackoff.TotalMinutes);
            return false;
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>
    /// How long a failed init is remembered. Without it an offline instance retried the model download
    /// on every search, each one queueing behind the last on the init lock and logging an error.
    /// </summary>
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(5);

    private long _failedUntilTicks;

    private static readonly ConcurrentDictionary<string, byte> DeletedCorruptModels =
        new(StringComparer.OrdinalIgnoreCase);

    private static bool IsCorruptModel(OnnxRuntimeException ex) =>
        ex.Message.Contains("InvalidProtobuf", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("InvalidGraph", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("NoModel", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("Protobuf parsing failed", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("external data", StringComparison.OrdinalIgnoreCase);

    private bool InFailureBackoff() => DateTime.UtcNow.Ticks < Interlocked.Read(ref _failedUntilTicks);

    /// <summary>The weights file the loaded session maps, or null for a session holding its own copy.</summary>
    private string? _mappedDataPath;

    private Task? _mappedBuild;

    /// <summary>The background conversion started by the last load, for tests to await.</summary>
    internal Task MappedBuildForTest => _mappedBuild ?? Task.CompletedTask;

    internal bool WeightsMapped => _mappedDataPath is not null;

    /// <summary>
    /// Pairs that failed to convert or to load in this process, keyed by path and source identity so
    /// a re-downloaded model gets a fresh attempt. Each failure is logged once and then skipped.
    /// </summary>
    private static readonly ConcurrentDictionary<string, byte> MappedFailures = new(StringComparer.OrdinalIgnoreCase);

    private static string FailureKey(MappedEmbeddingModel mapped)
    {
        try
        {
            var source = new FileInfo(mapped.SourcePath);
            return $"{mapped.SourcePath}|{source.Length}|{source.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return mapped.SourcePath;
        }
    }

    /// <summary>
    /// Loads the mapped pair when a current one is on disk. Prepacking is off for this session only:
    /// a prepacked kernel copies the weights it reads into its own buffers, which is the copy mapping
    /// exists to avoid. The upscaler keeps it, where it was measured to matter.
    /// Any failure falls back to the plain model; search must never depend on the pair.
    /// </summary>
    private InferenceSession? TryLoadMapped(MappedEmbeddingModel mapped)
    {
        if (!mapped.IsCurrent() || MappedFailures.ContainsKey(FailureKey(mapped)))
        {
            return null;
        }

        try
        {
            using var sessionOptions = CpuSessionOptions();
            sessionOptions.AddSessionConfigEntry("session.disable_prepacking", "1");
            var session = new InferenceSession(mapped.GraphPath, sessionOptions);
            _mappedDataPath = mapped.DataPath;
            PageCache.DropAfterScan(mapped.GraphPath);
            return session;
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or IOException or UnauthorizedAccessException)
        {
            MappedFailures.TryAdd(FailureKey(mapped), 0);
            mapped.Delete();
            logger.LogWarning(ex, "Could not load the memory-mapped embedding model; using {Path}", mapped.SourcePath);
            return null;
        }
    }

    /// <summary>
    /// Converts the plain model in the background after it loaded, so the first search after an
    /// upgrade waits for nothing new and the next load maps the weights.
    /// </summary>
    private void ScheduleMappedBuild(MappedEmbeddingModel mapped)
    {
        if (_mappedBuild is { IsCompleted: false } || mapped.IsCurrent() || MappedFailures.ContainsKey(FailureKey(mapped)))
        {
            return;
        }

        _mappedBuild = Task.Run(() =>
        {
            var key = FailureKey(mapped);
            try
            {
                var started = System.Diagnostics.Stopwatch.StartNew();
                mapped.Build();
                logger.LogInformation(
                    "Prepared the memory-mapped copy of the embedding model in {Ms} ms ({Bytes} bytes); it is used from the next load",
                    started.ElapsedMilliseconds, new FileInfo(mapped.DataPath).Length);
            }
            catch (Exception ex)
            {
                MappedFailures.TryAdd(key, 0);
                logger.LogInformation(
                    "Could not prepare the memory-mapped copy of the embedding model; the plain model stays in use: {Reason}",
                    ex.Message);
            }
        });
    }

    /// <summary>
    /// After a mapped session is disposed its weights are clean page cache nothing maps any more,
    /// so they go like any other scanned file's. Must never run while the session is alive: the
    /// kernel skips mapped pages anyway, but the next pass would fault them straight back in.
    /// </summary>
    private void DropMappedPages()
    {
        if (_mappedDataPath is { } path)
        {
            _mappedDataPath = null;
            PageCache.DropAfterScan(path);
        }
    }

    /// <summary>
    /// Drops the loaded session and tokenizer so the next <see cref="EnsureReadyAsync"/> reloads
    /// from the currently-configured model. Called after a live model switch, where
    /// <see cref="EmbeddingOptions.Model"/> now points at a different model (and dimensionality)
    /// than the session in memory. Serialized against init so it can't race a concurrent load.
    /// </summary>
    public void Reset()
    {
        _initLock.Wait();
        try
        {
            // Blocking, unlike the idle unload: a model switch has to take effect, so it waits for
            // an in-flight pass rather than giving up and leaving the old weights loaded.
            _sessionLock.EnterWriteLock();
            try
            {
                _session?.Dispose();
                _session = null;
                _tokenizer = null;
                ActiveProvider = null;
                DropMappedPages();
                Interlocked.Increment(ref _sessionGeneration);
                ClearRecent();
                Interlocked.Exchange(ref _failedUntilTicks, 0);
                logger.LogInformation("Text embedder reset; will reload on next use");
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

        Unloaded?.Invoke();
    }

    /// <summary>
    /// Drops the session when nothing has embedded anything for <paramref name="idleFor"/>, and
    /// reports whether it did.
    ///
    /// <para>
    /// The default model is ~140 MB resident and was held for the life of the process once anything
    /// touched it — a single natural-language search, or one local indexing pass — even though a
    /// self-hosted instance spends nearly all its time embedding nothing. Recommendations do not
    /// need it at all: they score seed vectors that already sit in the index, so only a typed query
    /// or a re-index pays the reload.
    /// </para>
    ///
    /// <para>
    /// Both locks are taken without blocking. An in-flight pass or a concurrent load means the
    /// session is in use, and the caller ticks again later rather than waiting on it.
    /// </para>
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

        var unloaded = false;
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
                ActiveProvider = null;
                DropMappedPages();
                Interlocked.Increment(ref _sessionGeneration);
                ClearRecent();
                logger.LogInformation(
                    "Unloaded the text embedder after {Minutes:F0} idle minute(s); it reloads on next use",
                    idle.TotalMinutes);
                unloaded = true;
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

        if (unloaded)
        {
            Unloaded?.Invoke();
        }

        return unloaded;
    }

    /// <summary>
    /// Session options for the configured provider. A CUDA request that cannot be satisfied — no
    /// GPU build of ONNX Runtime, no CUDA 13.x runtime, no cuDNN 9.x, no visible device — is a
    /// warning and a CPU session, not a failed pass: the whole point of the GPU path is that it
    /// only ever changes how long the same work takes.
    /// </summary>
    private SessionOptions CreateSessionOptions(out EmbeddingProvider provider)
    {
        provider = EmbeddingProvider.Cpu;
        if (options.Provider != EmbeddingProvider.Cuda)
        {
            return CpuSessionOptions();
        }

        if (options.Precision == EmbeddingPrecision.Int8)
        {
            // Measured on an RTX 5080 over 2,000 real passages: 31 rows/s this way against 39 on the
            // CPU and 281 for fp32 on the same card. ONNX Runtime cannot keep a quantized graph on
            // the device (it inserts ~168 Memcpy nodes), so this combination is slower than not
            // using the GPU at all. Still permitted rather than rejected, because it is the honest
            // way to re-check the claim after an ONNX Runtime upgrade.
            logger.LogWarning(
                "CUDA was requested with the int8 model. Measured slower than plain CPU, because the " +
                "quantized graph cannot stay on the device; set {Variable}=fp32 for the GPU to help.",
                EmbeddingRuntime.PrecisionVariable);
        }

        var sessionOptions = new SessionOptions();
        try
        {
            sessionOptions.AppendExecutionProvider_CUDA(0);
            logger.LogInformation("Embedding session using the CUDA execution provider");
            provider = EmbeddingProvider.Cuda;
            return sessionOptions;
        }
        catch (Exception ex)
        {
            // Discard the half-configured options rather than reusing them; the append failed
            // somewhere inside the native call and its state is not ours to reason about.
            sessionOptions.Dispose();

            // Two failures that look alike and are fixed in completely different places. A missing
            // entry point means the CPU onnxruntime.dll was loaded and no amount of CUDA installing
            // will help; anything else means the GPU build is present but could not reach a device.
            var cause = ex is EntryPointNotFoundException or DllNotFoundException
                ? "this is the CPU build of ONNX Runtime, so the binary has no CUDA provider at all. " +
                  "Rebuild with -p:MakiOnnxGpu=true (an environment variable will not do it)."
                : "the GPU build is loaded but no CUDA device was reached. Check that CUDA 13.x and " +
                  "cuDNN 9.x are on PATH and that the driver sees the card.";
            logger.LogWarning(ex, "CUDA execution provider unavailable; falling back to CPU: {Cause}", cause);
            return CpuSessionOptions();
        }
    }

    /// <summary>
    /// No arena (see <see cref="OnnxMemoryOptions"/>) and up to four threads. With prepacking off
    /// for mapped weights, four threads recover ~25-35% of single-query and batch latency on
    /// multi-core hosts at &lt;1 MB RSS, while 2-core NAS boxes stay capped at two.
    /// </summary>
    private static SessionOptions CpuSessionOptions() =>
        OnnxMemoryOptions.Create(Math.Min(4, Environment.ProcessorCount), fixedShapes: false);

    /// <summary>
    /// Builds the tokenizer the model's vocabulary needs. Three families, none interchangeable: the
    /// wrong one still produces ids, they just mean nothing, so the model returns confident garbage.
    /// </summary>
    private async Task<Tokenizer> CreateTokenizerAsync()
    {
        switch (options.Model.TokenizerKind)
        {
            case EmbeddingTokenizer.ByteLevelBpe:
                // Qwen and the GPT-2 lineage. CodeGenTokenizer is the byte-level implementation in
                // Microsoft.ML.Tokenizers; BpeTokenizer is not, and would mangle any non-ASCII input.
                // No [CLS]/[SEP] are added: a causal model has no such tokens.
                using (var vocab = OpenBpeVocab(options.VocabPath))
                await using (var merges = File.OpenRead(options.MergesPath))
                {
                    return CodeGenTokenizer.Create(
                        vocab, merges, addPrefixSpace: false, addBeginOfSentence: false, addEndOfSentence: false);
                }

            case EmbeddingTokenizer.SentencePiece:
                // Gemma wraps every sequence in <bos>…<eos>, and its tokenizer_config asks for both.
                // Letting the tokenizer add them is the point: doing it by hand in Tokenize would put
                // the ids outside the truncation budget and past the graph's position limit.
                await using (var model = File.OpenRead(options.VocabPath))
                {
                    return SentencePieceTokenizer.Create(
                        model, addBeginningOfSentence: true, addEndOfSentence: true);
                }

            default:
                return BertTokenizer.Create(options.VocabPath);
        }
    }

    /// <summary>
    /// Opens a byte-level BPE vocabulary, adding the end-of-text token if the file lacks it.
    ///
    /// <c>CodeGenTokenizer.Create</c> hardcodes <c>&lt;|endoftext|&gt;</c> as its unknown/BOS/EOS
    /// token and throws if the vocabulary does not contain it, while Qwen keeps its specials in
    /// <c>added_tokens</c> rather than in vocab.json, so the two disagree out of the box. Adding the
    /// entry at its real id (151643, matching <c>eos_token_id</c> in the model's config) satisfies
    /// the tokenizer without shifting any existing id, which is the part that would silently corrupt
    /// every embedding.
    /// </summary>
    private static Stream OpenBpeVocab(string path)
    {
        var json = File.ReadAllText(path);
        if (json.Contains("<|endoftext|>", StringComparison.Ordinal))
        {
            return File.OpenRead(path);
        }

        using var document = System.Text.Json.JsonDocument.Parse(json);
        var buffer = new MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var entry in document.RootElement.EnumerateObject())
            {
                entry.WriteTo(writer);
            }

            writer.WriteNumber("<|endoftext|>", EosToken);
            writer.WriteEndObject();
        }

        buffer.Position = 0;
        return buffer;
    }

    private const int RememberedBatches = 8;

    private readonly Queue<(string Key, float[][] Vectors)> _recent = new();

    internal int RecentCount
    {
        get
        {
            lock (_recent)
            {
                return _recent.Count;
            }
        }
    }

    private void ClearRecent()
    {
        lock (_recent)
        {
            _recent.Clear();
        }
    }

    internal Action? BeforeCacheInsertForTest { get; set; }

    /// <summary>Embeds one text, typically a search query.</summary>
    public float[] Embed(string text) => EmbedQueries([text])[0];

    /// <summary>
    /// <see cref="EmbedBatch"/> for search text, remembering the last few answers: a changed filter asks for the
    /// same batch again, and a description of one clause is embedded by both halves of the search. Only a
    /// whole batch counts, because a vector depends a little on what it was batched with. Not to be modified.
    /// </summary>
    internal float[][] EmbedQueries(IReadOnlyList<string> texts)
    {
        var key = BatchKey(texts.Prepend(options.ModelVersion));
        lock (_recent)
        {
            foreach (var (known, vectors) in _recent)
            {
                if (known == key)
                {
                    return vectors;
                }
            }
        }

        var fresh = EmbedBatch(texts, out var generation);
        BeforeCacheInsertForTest?.Invoke();
        lock (_recent)
        {
            if (Volatile.Read(ref _sessionGeneration) == generation)
            {
                _recent.Enqueue((key, fresh));
                if (_recent.Count > RememberedBatches)
                {
                    _recent.Dequeue();
                }
            }
        }

        return fresh;
    }

    /// <summary>With each text's length, so that no character in a text can pass for the end of one.</summary>
    internal static string BatchKey(IEnumerable<string> texts) => string.Concat(texts.Select(t => $"{t.Length}:{t}"));

    /// <summary>Embeds a batch in one forward pass; sequences are padded to the batch's longest.</summary>
    public float[][] EmbedBatch(IReadOnlyList<string> texts) => EmbedBatch(texts, out _);

    private float[][] EmbedBatch(IReadOnlyList<string> texts, out long generation)
    {
        // The read lock is what makes ReleaseIfIdle safe: the session cannot be disposed while any
        // pass holds it. Stamping on the way out rather than the way in means a long indexing pass
        // is measured from when it finished, not from when it started.
        //
        // A miss reloads once rather than throwing. Callers call EnsureReadyAsync first, but the
        // idle unload can land in the gap between that returning true and this taking the read lock,
        // and an indexing pass can spend longer than the idle window on DB work before its first
        // batch. Both would otherwise surface as a failed search on an embedder that is merely cold.
        for (var attempt = 0; ; attempt++)
        {
            _sessionLock.EnterReadLock();
            try
            {
                if (_session is not null && _tokenizer is not null)
                {
                    generation = Volatile.Read(ref _sessionGeneration);
                    return EmbedBatchCore(texts);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
                _sessionLock.ExitReadLock();
            }

            if (attempt > 0 || !EnsureReadyAsync().GetAwaiter().GetResult())
            {
                throw new InvalidOperationException("Embedder not initialized; call EnsureReadyAsync first");
            }
        }
    }

    private float[][] EmbedBatchCore(IReadOnlyList<string> texts)
    {
        if (_session is null || _tokenizer is null)
        {
            throw new InvalidOperationException("Embedder not initialized; call EnsureReadyAsync first");
        }

        var batch = texts.Count;
        if (batch == 0)
        {
            return [];
        }

        var rows = new long[batch][];
        var maxLen = 0;
        for (var b = 0; b < batch; b++)
        {
            var row = Tokenize(texts[b]);
            rows[b] = row;
            if (row.Length > maxLen)
            {
                maxLen = row.Length;
            }
        }

        if (options.Model.Decoder is { } decoder)
        {
            return EmbedDecoderBatch(rows, batch, maxLen, decoder);
        }

        var total = batch * maxLen;
        var poolable = total <= MaxPooledLongs;
        var inputIdsBuf = poolable ? ArrayPool<long>.Shared.Rent(total) : new long[total];
        var maskBuf = poolable ? ArrayPool<long>.Shared.Rent(total) : new long[total];
        var typesBuf = _usesTokenTypeIds
            ? (poolable ? ArrayPool<long>.Shared.Rent(total) : new long[total])
            : null;
        try
        {
            Array.Clear(inputIdsBuf, 0, total);
            Array.Clear(maskBuf, 0, total);
            if (typesBuf is not null)
            {
                Array.Clear(typesBuf, 0, total);
            }

            for (var b = 0; b < batch; b++)
            {
                var row = rows[b];
                var rowOffset = b * maxLen;
                row.AsSpan().CopyTo(inputIdsBuf.AsSpan(rowOffset, row.Length));
                maskBuf.AsSpan(rowOffset, row.Length).Fill(1L);
            }

            long[] shape = [batch, maxLen];
            using var inputIdsVal = OrtValue.CreateTensorValueFromMemory(
                OrtMemoryInfo.DefaultInstance, inputIdsBuf.AsMemory(0, total), shape);
            using var maskVal = OrtValue.CreateTensorValueFromMemory(
                OrtMemoryInfo.DefaultInstance, maskBuf.AsMemory(0, total), shape);
            using var typesVal = typesBuf is not null
                ? OrtValue.CreateTensorValueFromMemory(
                    OrtMemoryInfo.DefaultInstance, typesBuf.AsMemory(0, total), shape)
                : null;

            var inputNames = typesVal is not null ? ThreeInputNames : TwoInputNames;
            OrtValue[] inputValues = typesVal is not null
                ? [inputIdsVal, maskVal, typesVal]
                : [inputIdsVal, maskVal];

            var pooled = options.Model.Pooling == EmbeddingPooling.Pooled;
            var outputName = pooled ? PooledOutput : HiddenStateOutput;
            var outputNames = ActiveProvider == EmbeddingProvider.Cpu
                ? (pooled ? PooledOutputNames : HiddenStateOutputNames)
                : _allOutputNames;
            using var results = _session.Run(DefaultRunOptions, inputNames, inputValues, outputNames);
            var outputIndex = outputNames.Length == 1 ? 0 : Array.IndexOf(outputNames, outputName);
            var output = results[outputIndex >= 0 ? outputIndex : 0];
            var dims = output.GetTensorTypeAndShape().Shape;
            var dim = (int)dims[^1];
            var seq = dims.Length > 2 ? (int)dims[1] : 1;
            return ExtractVectors(output.GetTensorDataAsSpan<float>(), rows, batch, seq, dim, pooled);
        }
        finally
        {
            if (poolable)
            {
                ArrayPool<long>.Shared.Return(inputIdsBuf);
                ArrayPool<long>.Shared.Return(maskBuf);
                if (typesBuf is not null)
                {
                    ArrayPool<long>.Shared.Return(typesBuf);
                }
            }
        }
    }

    private float[][] EmbedDecoderBatch(long[][] rows, int batch, int maxLen, DecoderGraph decoder)
    {
        var inputIds = new DenseTensor<long>([batch, maxLen]);
        var mask = new DenseTensor<long>([batch, maxLen]);
        for (var b = 0; b < batch; b++)
        {
            var row = rows[b];
            for (var t = 0; t < row.Length; t++)
            {
                inputIds[b, t] = row[t];
                mask[b, t] = 1;
            }
        }

        var inputs = new List<NamedOnnxValue>(3 + (decoder.Layers * 2))
        {
            NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
            NamedOnnxValue.CreateFromTensor("attention_mask", mask),
        };

        // A causal export wants position_ids and a zero-length key/value pair per layer. The
        // empty tensors are not optional: ONNX Runtime fails the run if a declared input is
        // absent, and a prefill pass is exactly "no history yet", so length 0 is the correct
        // value rather than a placeholder.
        var positions = new DenseTensor<long>([batch, maxLen]);
        for (var b = 0; b < batch; b++)
        {
            for (var t = 0; t < maxLen; t++)
            {
                positions[b, t] = t;
            }
        }

        inputs.Add(NamedOnnxValue.CreateFromTensor("position_ids", positions));
        for (var layer = 0; layer < decoder.Layers; layer++)
        {
            var empty = new DenseTensor<float>([batch, decoder.KeyValueHeads, 0, decoder.HeadDimension]);
            inputs.Add(NamedOnnxValue.CreateFromTensor($"past_key_values.{layer}.key", empty));
            inputs.Add(NamedOnnxValue.CreateFromTensor($"past_key_values.{layer}.value", empty));
        }

        var pooled = options.Model.Pooling == EmbeddingPooling.Pooled;
        var outputName = pooled ? PooledOutput : HiddenStateOutput;
        var outputNames = pooled ? PooledOutputNames : HiddenStateOutputNames;
        using var results = ActiveProvider == EmbeddingProvider.Cpu
            ? _session!.Run(inputs, outputNames)
            : _session!.Run(inputs);
        // Both supported precisions emit a float tensor: int8 models are QDQ graphs that dequantize
        // before the output, and fp32 is float by definition. See EmbeddingPrecision for why there
        // is no half-precision case to handle here.
        var output = results.First(r => r.Name == outputName).AsTensor<float>();
        var dim = output.Dimensions[^1];
        ReadOnlySpan<float> data = output is DenseTensor<float> dense ? dense.Buffer.Span : output.ToArray();
        var seq = output.Dimensions.Length > 2 ? output.Dimensions[1] : 1;
        return ExtractVectors(data, rows, batch, seq, dim, pooled);
    }

    private float[][] ExtractVectors(
        ReadOnlySpan<float> data, long[][] rows, int batch, int seq, int dim, bool pooled)
    {
        // A Matryoshka-trained model keeps its leading dimensions meaningful on their own, so a
        // profile narrower than the graph takes those and renormalizes.
        var width = Math.Min(dim, options.Dimensions);
        var mean = options.Model.Pooling == EmbeddingPooling.Mean;

        if (pooled)
        {
            // Already [batch, dim] and unit length, so the normalize below only matters when the
            // profile truncates. Masking happened inside the graph, so padding is handled there
            // and the row lengths are not needed here.
            var done = new float[batch][];
            for (var b = 0; b < batch; b++)
            {
                var vec = new float[width];
                data.Slice(b * dim, width).CopyTo(vec);
                EmbeddingMath.NormalizeInPlace(vec);
                done[b] = vec;
            }

            return done;
        }

        var vectors = new float[batch][];
        for (var b = 0; b < batch; b++)
        {
            var vec = new float[width];
            if (options.Model.Pooling == EmbeddingPooling.LastToken)
            {
                // The final REAL token, not the final padded one. Sequences are right-padded to the
                // batch maximum, so reading maxLen-1 would read padding for every row but the
                // longest - and in a causal model only the last real position has attended to the
                // whole sequence, which is the entire reason this pooling exists.
                var last = rows[b].Length - 1;
                data.Slice(((b * seq) + last) * dim, width).CopyTo(vec);
            }
            else if (mean)
            {
                // Average over the row's real tokens only. rows[b].Length is exactly the unpadded
                // length, so this is the mask-weighted mean without needing to read the mask back:
                // including the padding would drag every short text toward the pad embedding.
                var length = rows[b].Length;
                for (var t = 0; t < length; t++)
                {
                    var tokenSlice = data.Slice(((b * seq) + t) * dim, width);
                    for (var h = 0; h < width; h++)
                    {
                        vec[h] += tokenSlice[h];
                    }
                }

                for (var h = 0; h < width; h++)
                {
                    vec[h] /= length;
                }
            }
            else
            {
                data.Slice(b * seq * dim, width).CopyTo(vec); // CLS token = position 0
            }

            EmbeddingMath.NormalizeInPlace(vec);
            vectors[b] = vec;
        }

        return vectors;
    }

    /// <summary>
    /// Encodes to raw token ids, with the special tokens the model expects.
    ///
    /// The cast is load-bearing and must not be "simplified" back to <c>_tokenizer.EncodeToIds(text)</c>.
    /// <see cref="BertTokenizer"/> HIDES the base <see cref="Tokenizer.EncodeToIds(string, bool, bool)"/>
    /// with an overload of its own whose second parameter is <c>addSpecialTokens</c>, defaulting to
    /// true. Through a <see cref="Tokenizer"/>-typed reference the call binds to the BASE method,
    /// which wraps nothing around the text - so every sequence loses its [CLS] and [SEP], CLS pooling
    /// then reads the first real word instead of [CLS], and the vectors come out plausible-looking
    /// and badly wrong. It fails silently in the worst way: the model loads, embeds, normalizes and
    /// returns unit vectors that simply do not rank. Measured cost when this was live: bge-base fell
    /// from 9/12 to 0/12 on the twelve-query set, with the same text and the same graph.
    ///
    /// The field is typed <see cref="Tokenizer"/> because three unrelated families have to live in
    /// it, so the dispatch has to be explicit here rather than resolved by the compiler.
    /// </summary>
    internal static IReadOnlyList<int> Encode(Tokenizer tokenizer, string text) => tokenizer switch
    {
        BertTokenizer bert => bert.EncodeToIds(text, addSpecialTokens: true),
        _ => tokenizer.EncodeToIds(text),
    };

    /// <summary>A SentencePiece id in XLM-R's fairseq layout. See <see cref="EmbeddingModelProfile.FairseqTokenIds"/>.</summary>
    internal static long FairseqId(int id) => id switch
    {
        0 => 3,
        1 => 0,
        2 => 2,
        _ => id + 1L,
    };

    private IReadOnlyList<int> Encode(string text) => _tokenizer is { } t
        ? Encode(t, text)
        : throw new InvalidOperationException("Embedder not initialized; call EnsureReadyAsync first");

    /// <summary>
    /// Encodes to token ids, truncated to MaxTokens. The two special-token fixups are WordPiece-only:
    /// 101 and 102 are [CLS]/[SEP] in a WordPiece vocabulary and arbitrary words in Qwen's 151k
    /// byte-level one or Gemma's 262k SentencePiece one, so stamping them elsewhere would embed
    /// noise. A causal model needs no sentinel either side, and SentencePiece adds its own bos/eos
    /// during encoding, so truncation in both cases is a plain cut.
    /// </summary>
    private long[] Tokenize(string text)
    {
        var isDecoder = options.Model.Decoder is not null;
        var isWordPiece = options.Model.TokenizerKind == EmbeddingTokenizer.WordPiece;
        var ids = Encode(text ?? string.Empty);
        var count = Math.Min(ids.Count, options.MaxTokens);

        if (ids.Count == 0)
        {
            // Never zero-length: the graph needs at least one position, and last-token pooling needs
            // a token to read. EOS is the neutral choice for a decoder, [CLS]+[SEP] for BERT, and
            // the model's own bos/eos pair for SentencePiece, whose ids are not conventional.
            return isDecoder ? [EosToken]
                : isWordPiece ? [ClsToken, SepToken]
                : [options.Model.BeginOfSequenceToken, options.Model.EndOfSequenceToken];
        }

        // A decoder embedder's vector is the hidden state at an explicitly appended end-of-text
        // token, not at the last word of the text. Qwen3-Embedding is trained that way, and omitting
        // it does not fail loudly - it reads whatever the final content token happened to be, which
        // measured MRR 0.043 against 0.36 for a model a fifth its size before this was added.
        // The budget is reserved before truncation so the sentinel survives a long passage.
        if (isDecoder)
        {
            count = Math.Min(ids.Count, options.MaxTokens - 1);
        }

        var fairseq = options.Model.FairseqTokenIds;
        var tokens = new long[isDecoder ? count + 1 : Math.Max(count, 2)];
        for (var i = 0; i < count; i++)
        {
            tokens[i] = fairseq ? FairseqId(ids[i]) : ids[i];
        }

        if (fairseq && ids.Count > options.MaxTokens)
        {
            tokens[count - 1] = options.Model.EndOfSequenceToken;
        }

        if (isDecoder)
        {
            tokens[count] = EosToken;
        }

        if (isWordPiece && ids.Count > options.MaxTokens)
        {
            tokens[count - 1] = SepToken; // keep a terminating [SEP] after truncation
        }

        return tokens;
    }

    /// <summary>
    /// Disposes the session only. <c>_sessionLock</c> is deliberately left alone: disposing a
    /// ReaderWriterLockSlim another thread still holds throws, and this runs at shutdown, where a
    /// pass may still be unwinding. It owns nothing the process exit does not already reclaim.
    /// </summary>
    public void Dispose() => _session?.Dispose();
}
