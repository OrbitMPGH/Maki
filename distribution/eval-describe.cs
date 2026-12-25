#:project ../src/Maki.Metadata/Maki.Metadata.csproj

// Runs the shipped Describe search (DescriptiveSearcher) in process over a query file and writes
// the ranked ids per query. Queries run in parallel, so do not read latency from it.
//
//   dotnet run distribution/eval-describe.cs -- <queries.tsv> <out.json> [--trace <features.jsonl>] [--depth 40] [--smart] [--jobs 4] [--quick-first --jobs 1: the quick answer, then the refined one, as the app asks] [--query-tokens 128] [--logits <score cache.json>]
//
// queries.tsv: id TAB query TAB allow-erotica (0 or 1). Needs MAKI_CONFIG_DIR and, when the dump is
// elsewhere, MAKI_SHARED_DUMP_DIR.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Maki.Core.Metadata;
using Maki.Metadata.Catalogue;
using Maki.Metadata.Embedding;
using Maki.Metadata.CoRead;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.RecoGraph;
using Maki.Metadata.SearchProfiles;
using Microsoft.Extensions.Logging;

AppContext.SetSwitch("System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault", true);

string? Arg(string name) => Array.IndexOf(args, name) is >= 0 and var i ? args[i + 1] : null;
var configDir = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR") ?? throw new InvalidOperationException("Set MAKI_CONFIG_DIR.");
var dumpDir = Environment.GetEnvironmentVariable("MAKI_SHARED_DUMP_DIR") ?? configDir;
var cacheDir = Path.Combine(configDir, "cache");

var options = new EmbeddingOptions(Path.Combine(configDir, "models"), Path.Combine(configDir, "embeddings.db"), cacheDir, EmbeddingModelProfile.Resolve("base")) { Enabled = true };
// Shared, so the catalogue snapshot goes to the config dir instead of overwriting the one beside the dump.
var dump = new MangaBakaDumpOptions(Path.Combine(dumpDir, "mangabaka.db"), cacheDir, true, configDir);
var embedder = new TextEmbedder(options, new EmbeddingModelStore(new Factory(), options, new Quiet<EmbeddingModelStore>()), new Quiet<TextEmbedder>());
var store = new EmbeddingStore(options);
var cache = new VectorIndexCache(options, dump, new Quiet<VectorIndexCache>());
var catalogue = new CatalogueIndexCache(dump, new Quiet<CatalogueIndexCache>());
var profiles = new SearchProfileCache(new SearchProfileOptions(Path.Combine(configDir, args.Contains("--no-profiles") ? "no-profiles.db" : "search-profiles.db"), cacheDir), options, new Quiet<SearchProfileCache>());
var tuning = new SearchTuning();
var smart = new SemanticSearcher(options, dump, store, cache, embedder, new MangaBakaLocalStore(dump, new Quiet<MangaBakaLocalStore>(), catalogue, tuning.Catalogue), tuning, catalogue, new Quiet<SemanticSearcher>(), profiles);
var rerank = new RerankerOptions(Path.Combine(configDir, "models")) { RerankDepth = int.Parse(Arg("--depth") ?? "40") };
if (Arg("--model") is { } folder)
{
    rerank = rerank with { FolderName = folder };
}

if (Arg("--query-tokens") is { } queryTokens)
{
    rerank = rerank with { MaxQueryTokens = int.Parse(queryTokens) };
}

using var reranker = new CachedReranker(Arg("--logits"), rerank, options, new Factory(), new Quiet<CrossEncoderReranker>());
var synopses = new SynopsisIndex(dump, new Quiet<SynopsisIndex>());
var searcher = new DescriptiveSearcher(options, store, cache, embedder, smart, profiles, new Quiet<DescriptiveSearcher>(), reranker, synopses, new Similar(new SemanticRecommender(
    options, dump, store, cache, new RecoGraphCache(new RecoGraphOptions(Path.Combine(configDir, "reco-edges.db"), cacheDir), new Quiet<RecoGraphCache>()), RecoGraphTuning.Default,
    new CoReadCache(new CoReadOptions(Path.Combine(configDir, "coread-edges.db"), cacheDir), new Quiet<CoReadCache>()), CoReadTuning.Default, new Quiet<SemanticRecommender>()), !args.Contains("--no-votes")));

if (!await embedder.EnsureReadyAsync() || !await reranker.EnsureReadyAsync() || await cache.GetAsync() is null || (!args.Contains("--no-profiles") && await profiles.GetAsync() is null))
{
    Console.WriteLine("error: a model or index failed to load.");
    return 1;
}

await catalogue.GetAsync();
// The first call only starts the build; the second waits for it.
var index = (await cache.GetAsync())!;
await synopses.SearchAsync(["warm"], 1, id => index.TryGetRow(id, out _), index.Count);
await synopses.Building;
await profiles.SearchFtsAsync(["warm"], 1);
await profiles.BuildingPostings;
if (Arg("--correction") is { } matrix)
{
    searcher.Correction = QueryCorrection.Read(File.ReadAllBytes(matrix));
}

var traces = new ConcurrentDictionary<string, object>();
if (Arg("--trace") is not null)
{
    searcher.Trace = (q, rows) => traces[q] = rows;
}

var pools = new ConcurrentDictionary<string, object>();
if (Arg("--pool") is not null)
{
    searcher.TracePool = (q, rows) => pools[q] = rows.Select(r => new { r.Id, S = r.Signals });
}

var queries = File.ReadLines(args[0]).Where(l => l.Length > 0).Select(l => l.Split('\t')).ToList();
var results = new ConcurrentDictionary<string, object>();
var clock = Stopwatch.StartNew();
await Parallel.ForEachAsync(queries, new ParallelOptions { MaxDegreeOfParallelism = int.Parse(Arg("--jobs") ?? "4") }, async (q, ct) =>
{
    var began = Stopwatch.GetTimestamp();
    var filters = new RecommendationFilters(ContentRatings: q.Length > 2 && q[2] == "1" ? ["safe", "suggestive", "erotica"] : ["safe", "suggestive"]);
    if (args.Contains("--smart"))
    {
        var s = await smart.SearchAsync(q[1], filters, 60, ct);
        results[q[0]] = new { items = s.Items.Select(i => i.ProviderId), tropes = Array.Empty<string>(), excluded = Array.Empty<string>(), ms = Stopwatch.GetElapsedTime(began).TotalMilliseconds };
        return;
    }

    if (args.Contains("--quick-first"))
    {
        await searcher.SearchAnyAsync(q[1], filters, 60, refine: false, ct);
    }

    var o = args.Contains("--describe")
        ? await searcher.SearchAsync(q[1], filters, 60, ct)
        : await searcher.SearchAnyAsync(q[1], filters, 60, refine: !args.Contains("--quick"), ct);
    results[q[0]] = new { items = o.Items.Select(i => i.ProviderId), tropes = o.Tropes.Select(t => t.Name), excluded = o.ExcludedTerms, named = o.Named, ms = Stopwatch.GetElapsedTime(began).TotalMilliseconds };
});

File.WriteAllText(args[1], JsonSerializer.Serialize(queries.ToDictionary(q => q[0], q => results[q[0]])));
if (Arg("--trace") is { } tracePath)
{
    File.WriteAllLines(tracePath, queries.Where(q => traces.ContainsKey(q[1])).Select(q => JsonSerializer.Serialize(new { id = q[0], rows = traces[q[1]] })));
}

if (Arg("--pool") is { } poolPath)
{
    File.WriteAllLines(poolPath, queries.Where(q => pools.ContainsKey(q[1])).Select(q => JsonSerializer.Serialize(new { id = q[0], rows = pools[q[1]] })));
}

reranker.Save();
Console.WriteLine($"{queries.Count} queries in {clock.Elapsed.TotalSeconds:F1}s");
return 0;

/// <summary>Keeps scores between runs (--logits), so a ranking change only pays for new query-document pairs.</summary>
file sealed class CachedReranker(string? path, RerankerOptions options, EmbeddingOptions embedding, IHttpClientFactory http, ILogger<CrossEncoderReranker> logger)
    : CrossEncoderReranker(options, embedding, http, logger)
{
    private readonly ConcurrentDictionary<string, float> _scores = path is not null && File.Exists(path)
        ? JsonSerializer.Deserialize<ConcurrentDictionary<string, float>>(File.ReadAllText(path))!
        : new();

    private string Key(string query, string doc) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{options.FolderName}|{options.MaxTokens}|{options.MaxQueryTokens}|{query}|{doc}")), 0, 12);

    public void Save()
    {
        if (path is not null)
        {
            File.WriteAllText(path, JsonSerializer.Serialize(_scores));
        }
    }

    public override async Task<float[]?> ScoreAsync(string query, IReadOnlyList<string> documents, CancellationToken ct = default)
    {
        if (Environment.GetCommandLineArgs().Contains("--no-score"))
        {
            // Only the candidates and their cards are wanted, for training data.
            return new float[documents.Count];
        }

        var missing = documents.Where(d => !_scores.ContainsKey(Key(query, d))).Distinct().ToList();
        if (missing.Count > 0)
        {
            if (await base.ScoreAsync(query, missing, ct) is not { } fresh)
            {
                return null;
            }

            for (var i = 0; i < missing.Count; i++)
            {
                _scores[Key(query, missing[i])] = fresh[i];
            }
        }

        return [.. documents.Select(d => _scores[Key(query, d)])];
    }
}

/// <summary>The call SimilarSeriesService makes. --no-votes leaves the vote graph out, for labels made from votes.</summary>
file sealed class Similar(SemanticRecommender recommender, bool votes) : ISimilarSeries
{
    public Task<IReadOnlyList<MangaBakaRecommendation>> LikeAsync(
        IReadOnlyList<long> seriesIds, RecommendationFilters filters, int limit, CancellationToken ct = default) =>
        recommender.GetSimilarAsync([.. seriesIds], [], limit, filters, diversity: 0.15, weights: EmbeddingMath.Weights.SeriesRail,
            coGraph: votes, coRead: false, ease: false, graphWeight: RecoGraphTuning.SingleSeedWeight, ct: ct);
}

file sealed class Factory : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new() { Timeout = TimeSpan.FromMinutes(10) };
}

file sealed class Quiet<T> : ILogger<T>
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;

    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(level))
        {
            Console.WriteLine($"  [{level}] {formatter(state, ex)} {ex?.Message}");
        }
    }
}
