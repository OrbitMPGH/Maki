namespace Maki.Metadata.Embedding;

public class EmbeddingModelStore(IHttpClientFactory httpClientFactory, EmbeddingOptions options, ILogger<EmbeddingModelStore> logger) {
    public const string HttpClientName = "embedding-model";
    const long MinModelBytes = 20_000_000;
    const long MinVocabBytes = 100_000;
    const long MinMergesBytes = 100_000;
    const long MinGraphBytes = 100_000;
    readonly SemaphoreSlim _lock = new(1, 1);
    int _retiredRemoved;
    long MinModelFileBytes => options.Model.ModelDataUrl is null ? MinModelBytes : MinGraphBytes;
    public bool IsPresent() =>
        FileAtLeast(options.ModelPath, MinModelFileBytes) && FileAtLeast(options.VocabPath, MinVocabBytes) &&
        (options.Model.ModelDataUrl is null || FileAtLeast(options.ModelDataPath, MinModelBytes)) &&
        (options.Model.MergesUrl is null || FileAtLeast(options.MergesPath, MinMergesBytes));
    public async Task EnsureAsync(CancellationToken ct = default) {
        if (IsPresent()) {
            RemoveRetiredModels();
            return;
        }
        await _lock.WaitAsync(ct);
        try {
            if (IsPresent()) return;
            Directory.CreateDirectory(options.ModelDirectory);
            var client = httpClientFactory.CreateClient(HttpClientName);
            if (!FileAtLeast(options.ModelPath, MinModelFileBytes))
                await DownloadAsync(
                    client, options.ModelUrl, options.ModelPath, MinModelFileBytes,
                    $"embedding model ({options.Model.FolderName}, {options.Precision})", ct);

            if (options.Model.ModelDataUrlFor(options.Precision) is { } dataUrl &&
                !FileAtLeast(options.ModelDataPath, MinModelBytes))
                await DownloadAsync(
                    client, dataUrl, options.ModelDataPath, MinModelBytes,
                    $"embedding model weights ({options.Model.FolderName})", ct);
            if (!FileAtLeast(options.VocabPath, MinVocabBytes))
                await DownloadAsync(client, options.VocabUrl, options.VocabPath, MinVocabBytes, "tokenizer vocab", ct);
            if (options.Model.MergesUrl is { } mergesUrl && !FileAtLeast(options.MergesPath, MinMergesBytes))
                await DownloadAsync(client, mergesUrl, options.MergesPath, MinMergesBytes, "tokenizer merges", ct);
        } finally { _lock.Release(); }
        RemoveRetiredModels();
    }

    internal void RemoveRetiredModels() {
        if (!ReferenceEquals(options.Model, EmbeddingModelProfile.Base) || Interlocked.Exchange(ref _retiredRemoved, 1) != 0)
            return;
        foreach (var name in EmbeddingModelProfile.RetiredFolderNames) {
            var folder = Path.Combine(options.ModelsRootDirectory, name);
            if (EqI(name, options.Model.FolderName) || !Directory.Exists(folder))
                continue;
            try {
                Directory.Delete(folder, recursive: true);
                logger.LogInformation("Removed the retired embedding model folder {Folder}", name);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                logger.LogDebug(ex, "Could not remove the retired embedding model folder {Folder}", name);
            }
        }
    }

    public bool DeleteModelFiles() {
        TryDelete(options.ModelPath);
        TryDelete(options.ModelDataPath);
        return !File.Exists(options.ModelPath) && !File.Exists(options.ModelDataPath);
    }

    async Task DownloadAsync(HttpClient client, string url, string destination, long minBytes, string label, CancellationToken ct) {
        logger.LogInformation("Downloading {Label}…", label);
        var staging = destination + ".partial";
        try {
            using (var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)) {
                response.EnsureSuccessStatusCode();
                await using var source = new StallTimeoutStream(await response.Content.ReadAsStreamAsync(ct));
                await using var output = File.Create(staging);
                await source.CopyToAsync(output, ct);
            }
            var size = new FileInfo(staging).Length;
            if (size < minBytes)
                throw new InvalidOperationException($"Downloaded {label} is too small ({size} bytes), expected at least {minBytes}");
            File.Move(staging, destination, overwrite: true);
            logger.LogInformation("Installed {Label} at {Path} ({Size} bytes)", label, destination, size);
        } catch {
            TryDelete(staging);
            throw;
        }
    }

    static bool FileAtLeast(string path, long bytes) => File.Exists(path) && new FileInfo(path).Length >= bytes;
    static void TryDelete(string path) {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
