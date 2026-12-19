#:project ../src/Maki.Metadata/Maki.Metadata.csproj
#:project EvalCommon/EvalCommon.csproj

using System.Text.Json.Nodes;
using EvalCommon;
using Maki.Core.Configuration;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Microsoft.Extensions.Logging;

if (args.Length < 2)
{
    Console.WriteLine("usage: build-embeddings.cs <base|base-facets|candidate> <artifactsDir> [--keep-dump]");
    return 2;
}

var keepDump = args.Contains("--keep-dump", StringComparer.OrdinalIgnoreCase);
var modelArg = args[0].Trim().ToLowerInvariant();
if (modelArg is not ("base" or "base-facets") && !EmbeddingModelProfile.Candidates.ContainsKey(modelArg))
{
    Console.WriteLine($"error: unknown model '{args[0]}' (expected base, base-facets or one of {string.Join(", ", EmbeddingModelProfile.Candidates.Keys)})");
    return 2;
}

var profile = modelArg == "base-facets"
    ? EmbeddingModelProfile.Base with { Version = EmbeddingModelProfile.Base.Version + "-facets", PassageFacets = true }
    : EmbeddingModelProfile.Candidates.GetValueOrDefault(modelArg) ?? EmbeddingModelProfile.Base;
var artifactsDir = Path.GetFullPath(args[1]);
Directory.CreateDirectory(artifactsDir);

var dumpPath = Path.Combine(artifactsDir, "mangabaka.full.db");
var stagingDir = Path.Combine(artifactsDir, "staging");
var embeddingsDb = Path.Combine(artifactsDir, $"embeddings-{modelArg}.db");
var embeddingOptions = new EmbeddingOptions(Path.Combine(artifactsDir, "models"), embeddingsDb, stagingDir, profile) { Enabled = true };

Console.WriteLine($"model       : {modelArg} ({profile.Version}, {profile.Dimensions} dims)");
Console.WriteLine($"runtime     : {embeddingOptions.Precision} on {embeddingOptions.Provider}, batch {embeddingOptions.BatchSize}");
Console.WriteLine($"artifacts   : {artifactsDir}");
Console.WriteLine($"dump        : {dumpPath}");
Console.WriteLine($"embeddings  : {embeddingsDb}");
Console.WriteLine($"onnx file   : {embeddingOptions.ModelPath}");
if (embeddingOptions.Provider == EmbeddingProvider.Cuda)
    Console.WriteLine("              (a CUDA fallback to CPU is logged as a warning, not a failure; watch for it)");
Console.WriteLine();

var http = new SimpleHttpClientFactory(timeout: TimeSpan.FromMinutes(60), configure: (name, c) =>
{
    if (name == MangaBakaDumpService.HttpClientName) c.BaseAddress = new Uri("https://api.mangabaka.org/");
});
var settings = new FileAppSettings(Path.Combine(artifactsDir, "settings.json"));
await settings.SetAsync(SettingKeys.MangaBakaUseFullDump, "true");

var dumpOptions = new MangaBakaDumpOptions(dumpPath, stagingDir);
var dumpService = new MangaBakaDumpService(http, dumpOptions, settings, new MangaBakaDumpStatus(), Log<MangaBakaDumpService>());
var modelStore = new EmbeddingModelStore(http, embeddingOptions, Log<EmbeddingModelStore>());
var embedder = new TextEmbedder(embeddingOptions, modelStore, Log<TextEmbedder>());
var indexer = new SeriesEmbeddingIndexer(dumpOptions, embeddingOptions, new EmbeddingStore(embeddingOptions), embedder, new EmbeddingIndexStatus(), Log<SeriesEmbeddingIndexer>());

try
{
    Console.WriteLine("== 1/3 MangaBaka full dump ==");
    if (keepDump && File.Exists(dumpPath))
        Console.WriteLine("--keep-dump: using the dump already on disk, no freshness check.");
    else
        Console.WriteLine(await dumpService.RefreshAsync() ? "dump refreshed." : "dump already current.");

    Console.WriteLine("\n== 2/3 embedding model ==");
    await modelStore.EnsureAsync();
    Console.WriteLine("model ready.\n\n== 3/3 embedding pass ==");

    if (embeddingOptions.Provider == EmbeddingProvider.Cuda)
    {
        await embedder.EnsureReadyAsync();
        if (embedder.ActiveProvider != EmbeddingProvider.Cuda)
        {
            Console.WriteLine("error: CUDA was requested but the session fell back to CPU.\n       The warning above says which of the two causes it was: the CPU build of ONNX\n       Runtime (rebuild with -p:MakiOnnxGpu=true), or no reachable CUDA device.");
            return 1;
        }
    }

    var result = await indexer.RunAsync();
    Console.WriteLine($"indexed: scanned {result.Scanned}, embedded {result.Embedded}, unchanged {result.Skipped}.");

    if (embeddingOptions.Provider == EmbeddingProvider.Cuda && result.Embedded == 0 && result.Skipped > 0)
        Console.WriteLine($"\nwarning: nothing was re-embedded. The content hash does not include the precision,\n         so an index built at another precision looks current. Delete {Path.GetFileName(embeddingsDb)}\n         and re-run if you meant to rebuild it at this one.");

    Console.WriteLine($"\ndone -> {embeddingsDb}");
    return 0;
}
catch (Exception ex)
{
    Console.WriteLine($"error: {ex.Message}\n{ex}");
    return 1;
}

static ILogger<T> Log<T>() => new ConsoleLogger<T>(LogLevel.Information, withTimestamp: true);

file sealed class FileAppSettings : IAppSettings
{
    private readonly string _path;
    private readonly Dictionary<string, string?> _values = new();

    public FileAppSettings(string path)
    {
        _path = path;
        if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject obj)
            foreach (var kv in obj) _values[kv.Key] = kv.Value?.GetValue<string>();
    }

    public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult(_values.GetValueOrDefault(key));

    public Task SetAsync(string key, string? value, CancellationToken ct = default)
    {
        _values[key] = value;
        var obj = new JsonObject();
        foreach (var kv in _values) obj[kv.Key] = kv.Value is null ? null : JsonValue.Create(kv.Value);
        EvalEnv.WriteJson(_path, obj);
        return Task.CompletedTask;
    }
}
