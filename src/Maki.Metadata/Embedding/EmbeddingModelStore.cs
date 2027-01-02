using Microsoft.Extensions.Logging;

namespace Maki.Metadata.Embedding;

/// <summary>
/// Downloads the ONNX embedding model and its tokenizer vocab into the config dir on first
/// use (~110 MB one-time, like the MangaBaka dump). Files are streamed to a .partial staging
/// path, size-checked, then moved into place so a half-written file is never loaded.
/// </summary>
public class EmbeddingModelStore(
    IHttpClientFactory httpClientFactory,
    EmbeddingOptions options,
    ILogger<EmbeddingModelStore> logger)
{
    public const string HttpClientName = "embedding-model";

    private const long MinModelBytes = 20_000_000; // quantized base model is ~110 MB
    private const long MinVocabBytes = 100_000;     // real vocab is ~231 KB
    private const long MinMergesBytes = 100_000;    // byte-level BPE merges are ~1.6 MB

    /// <summary>
    /// The floor for the .onnx of an external-data model, where the weights live in the companion
    /// file and the graph on its own is small. EmbeddingGemma's is 480 KB, so applying the
    /// single-file floor to it rejects a perfectly good download as truncated.
    /// </summary>
    private const long MinGraphBytes = 100_000;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private int _retiredRemoved;
    private volatile string? _checkedVocab;

    /// <summary>
    /// Size floor for the .onnx itself. Split from <see cref="MinModelBytes"/> because "the model
    /// file is at least 20 MB" is a single-file assumption: with external data, the size lives in
    /// the companion, which is checked separately.
    /// </summary>
    private long MinModelFileBytes => options.Model.ModelDataUrl is null ? MinModelBytes : MinGraphBytes;

    private ModelFile Model => new(
        options.ModelPath, options.ModelUrl, MinModelFileBytes, $"embedding model ({options.Model.FolderName}, {options.Precision})");

    // The weights half of an external-data graph. ONNX Runtime resolves it by the name baked into the .onnx,
    // relative to that file, so it must sit beside it under exactly that name or the session fails to load
    // with no useful message.
    private ModelFile? ModelData => options.Model.ModelDataUrlFor(options.Precision) is { } url
        ? new(options.ModelDataPath, url, MinModelBytes, $"embedding model weights ({options.Model.FolderName})")
        : null;

    private ModelFile Vocab => new(options.VocabPath, options.VocabUrl, MinVocabBytes, "tokenizer vocab", options.VocabSha256);

    private ModelFile? Merges => options.Model.MergesUrl is { } url
        ? new(options.MergesPath, url, MinMergesBytes, "tokenizer merges")
        : null;

    private IEnumerable<ModelFile> Files => new[] { Model, ModelData, Vocab, Merges }.OfType<ModelFile>();

    public bool IsPresent() => Files.All(f => f.IsPresent);

    /// <summary>
    /// Ensures all files are present, downloading whichever is missing or truncated. A damaged vocabulary
    /// is fetched again too, asked for once per process.
    /// </summary>
    public virtual async Task EnsureAsync(CancellationToken ct = default)
    {
        if (!IsPresent() || _checkedVocab != options.VocabPath)
        {
            await _lock.WaitAsync(ct);
            try
            {
                Directory.CreateDirectory(options.ModelDirectory);
                HttpClient Client() => httpClientFactory.CreateClient(HttpClientName);
                foreach (var file in Files.Where(f => !f.IsPresent).ToList())
                {
                    await ModelDownload.DownloadAsync(Client(), file, logger, ct);
                }

                if (_checkedVocab != options.VocabPath)
                {
                    await ModelDownload.RepairAsync(Client, Vocab, logger, ct);
                    _checkedVocab = options.VocabPath;
                }
            }
            finally
            {
                _lock.Release();
            }
        }

        RemoveRetiredModels();
    }

    /// <summary>
    /// Deletes the folders of models this release no longer uses (<see cref="EmbeddingModelProfile.RetiredFolderNames"/>),
    /// once per process and only for the shipped profile, so a distribution tool scoring a candidate
    /// never deletes another candidate's files. A folder still in use stays for the next start.
    /// </summary>
    internal void RemoveRetiredModels()
    {
        if (!ReferenceEquals(options.Model, EmbeddingModelProfile.Base) || Interlocked.Exchange(ref _retiredRemoved, 1) != 0)
        {
            return;
        }

        foreach (var name in EmbeddingModelProfile.RetiredFolderNames)
        {
            var folder = Path.Combine(options.ModelsRootDirectory, name);
            if (string.Equals(name, options.Model.FolderName, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(folder))
            {
                continue;
            }

            try
            {
                Directory.Delete(folder, recursive: true);
                logger.LogInformation("Removed the retired embedding model folder {Folder}", name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not remove the retired embedding model folder {Folder}", name);
            }
        }
    }

    /// <summary>
    /// Deletes the model graph and weights so the next <see cref="EnsureAsync"/> fetches them again.
    /// Presence is only a size check, so a corrupt file of plausible size is otherwise never replaced.
    /// </summary>
    /// <returns>False when either file is still there, for example held open by another process.</returns>
    public bool DeleteModelFiles()
    {
        ModelDownload.TryDelete(options.ModelPath);
        ModelDownload.TryDelete(options.ModelDataPath);
        return !File.Exists(options.ModelPath) && !File.Exists(options.ModelDataPath);
    }

    /// <summary>As <see cref="DeleteModelFiles"/>, for word lists the tokenizer cannot read.</summary>
    public bool DeleteVocabFiles()
    {
        ModelDownload.TryDelete(options.VocabPath);
        ModelDownload.TryDelete(options.MergesPath);
        return !File.Exists(options.VocabPath) && !File.Exists(options.MergesPath);
    }
}
