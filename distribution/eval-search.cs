#:project ../src/Maki.Metadata/Maki.Metadata.csproj
#:project EvalCommon/EvalCommon.csproj

using System.Diagnostics;
using System.Globalization;
using System.Text;
using EvalCommon;
using Maki.Core.Configuration;
using Maki.Core.Metadata;
using Maki.Metadata.Catalogue;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;

EvalEnv.Init(enableJsonReflection: true);

var configDir = EvalEnv.ConfigDir();
var queriesPath = Environment.GetEnvironmentVariable("MAKI_EVAL_QUERIES")
    ?? Path.Combine(Directory.GetCurrentDirectory(), "distribution", "eval-queries.tsv");
var (dumpPath, vectorPath) = (Path.Combine(configDir, "mangabaka.db"), Path.Combine(configDir, "embeddings.db"));

foreach (var (label, path) in new[] { ("dump", dumpPath), ("vector index", vectorPath), ("query set", queriesPath) })
    if (!File.Exists(path)) { Console.WriteLine($"error: no {label} at {path}"); return 2; }

int limit = 50;
string? explain = null, modelOverride = null;
string[]? filterTags = null;
string engine = "semantic";
bool facetPassage = false;
var variantArgs = new List<string>();
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--limit": limit = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--explain": explain = args[++i]; break;
        case "--tags": filterTags = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); break;
        case "--engine": engine = args[++i].ToLowerInvariant(); break;
        case "--facets": facetPassage = true; break;
        case "--model": modelOverride = args[++i]; break;
        default: variantArgs.Add(args[i]); break;
    }
}
if (engine is not ("semantic" or "title")) { Console.WriteLine($"error: --engine wants 'semantic' or 'title', not '{engine}'."); return 2; }

var variants = variantArgs.Count > 0 ? variantArgs.Select(Variants.Parse).ToList() : [Variants.Parse("baseline"), Variants.Parse("default")];
var modelKind = modelOverride ?? Db.ReadEmbeddingModel(Path.Combine(configDir, "maki.db")) ?? "base";
var modelProfile = EmbeddingModelProfile.Resolve(modelKind);
if (modelOverride is not null)
{
    if (!EmbeddingModelProfile.Candidates.TryGetValue(modelOverride, out var cand))
    {
        Console.WriteLine($"error: unknown --model '{modelOverride}'. Known: {string.Join(", ", EmbeddingModelProfile.Candidates.Keys)}");
        return 2;
    }
    modelProfile = cand;
}
if (facetPassage) modelProfile = modelProfile with { Version = modelProfile.Version + "-facets", PassageFacets = true };

var options = new EmbeddingOptions(Path.Combine(configDir, "models"), vectorPath, Path.Combine(configDir, "cache"), modelProfile) { Enabled = true };
var dumpOptions = new MangaBakaDumpOptions(dumpPath, Path.Combine(configDir, "cache"));

Console.WriteLine($"config   : {configDir}\nmodel    : {modelKind} ({options.Model.Version}, {options.Dimensions} dims)\nqueries  : {queriesPath}\nlimit    : top {limit} per query\nengine   : {engine}\n");

var embedder = new TextEmbedder(options, new EmbeddingModelStore(new SimpleHttpClientFactory(timeout: TimeSpan.FromMinutes(60)), options, new ConsoleLogger<EmbeddingModelStore>()), new ConsoleLogger<TextEmbedder>());
if (!await embedder.EnsureReadyAsync()) { Console.WriteLine("error: the embedding model failed to load."); return 1; }

var store = new EmbeddingStore(options);
var cache = new VectorIndexCache(options, dumpOptions, new ConsoleLogger<VectorIndexCache>());
var catalogueCache = new CatalogueIndexCache(dumpOptions, new ConsoleLogger<CatalogueIndexCache>());

var warm = Stopwatch.StartNew();
if (await cache.GetAsync() is not { } index) { Console.WriteLine("error: the vector index is empty - nothing embedded yet."); return 1; }
Console.WriteLine($"index    : {index.Count} series, built in {warm.Elapsed.TotalSeconds:F1}s\n");
await catalogueCache.GetAsync();

var items = EvalQueries.Load(queriesPath);
var filtered = items.Count(i => i.Filters is not null);
if (filtered > 0) Console.WriteLine($"filters  : {filtered} of {items.Length} queries carry their own filter set\n");

if (explain is not null)
{
    foreach (var v in variants) await Explain(v, explain);
    return 0;
}

var results = new List<(Variant Variant, Dictionary<string, Metrics> ByClass, Metrics Overall, double[] Rr)>();
foreach (var v in variants) results.Add(await Score(v));
Report(results, items);
return 0;

async Task<(Variant, Dictionary<string, Metrics>, Metrics, double[])> Score(Variant variant)
{
    var searcher = Build(variant);
    var titleStore = BuildStore(variant);
    var reciprocal = new double[items.Length];
    var ranks = new int[items.Length];
    var clock = Stopwatch.StartNew();
    for (var i = 0; i < items.Length; i++)
    {
        var hits = engine == "title"
            ? (await titleStore.SearchWithCorrectionAsync(items[i].Query, ContentRating.Default, limit: limit)).Items.Select(ToRec).ToList()
            : (await searcher.SearchAsync(items[i].Query, items[i].Filters, limit)).Items;
        ranks[i] = FirstMatch(hits, items[i].Expected);
        reciprocal[i] = ranks[i] > 0 ? 1.0 / ranks[i] : 0;
        if (i % 25 == 24 || i == items.Length - 1)
            Console.Write($"\r  {variant.Name}: {i + 1}/{items.Length} queries, {clock.Elapsed.TotalSeconds:F0}s   ");
    }
    Console.WriteLine();
    var byClass = items.Select((item, i) => (item.Class, Index: i)).GroupBy(x => x.Class)
        .ToDictionary(g => g.Key, g => Metrics.From(g.Select(x => ranks[x.Index]).ToArray()));
    WriteReciprocalRanks(variant.Name, items, reciprocal);
    return (variant, byClass, Metrics.From(ranks), reciprocal);
}

static void WriteReciprocalRanks(string variant, EvalQueries.Item[] items, double[] reciprocal)
{
    var dir = Path.Combine(".artifacts", "eval");
    Directory.CreateDirectory(dir);
    Write("search", Enumerable.Range(0, items.Length));
    foreach (var cls in items.Select(i => i.Class).Distinct())
        Write($"search-{cls}", Enumerable.Range(0, items.Length).Where(i => items[i].Class == cls));

    void Write(string mode, IEnumerable<int> idxs)
    {
        var sb = new StringBuilder();
        foreach (var i in idxs) sb.Append(items[i].Id).Append(',').Append(RankMetrics.Csv(reciprocal[i])).Append('\n');
        File.WriteAllText(Path.Combine(dir, $"rr-{variant}-{mode}.csv"), sb.ToString());
    }
}

static MangaBakaRecommendation ToRec(MetadataSearchResult h) =>
    new(h.ProviderId, h.Title, h.CoverUrl, h.Year, h.Description, h.Status, null, h.TotalChapters, [], [], false, null, null);

async Task Explain(Variant variant, string query)
{
    var filters = filterTags is null ? null : new RecommendationFilters(Tags: filterTags);
    var hits = engine == "title"
        ? (await BuildStore(variant).SearchWithCorrectionAsync(query, ContentRating.Default, limit: limit)).Items.Select(ToRec).ToList()
        : (await Build(variant).SearchAsync(query, filters, limit)).Items;
    Console.WriteLine($"=== {variant.Name}: \"{query}\"{(filterTags is null ? "" : $" tags={string.Join("+", filterTags)}")} ({hits.Count} hits)");
    for (var i = 0; i < hits.Count; i++) Console.WriteLine($"  {i + 1,3}. {hits[i].Title}");
    Console.WriteLine();
}

MangaBakaLocalStore BuildStore(Variant v) => new(dumpOptions, new ConsoleLogger<MangaBakaLocalStore>(), catalogueCache, v.Tuning.Catalogue);
SemanticSearcher Build(Variant v) => new(options, dumpOptions, store, cache, embedder, BuildStore(v), v.Tuning, catalogueCache, new ConsoleLogger<SemanticSearcher>());

static int FirstMatch(IReadOnlyList<MangaBakaRecommendation> hits, string expected)
{
    for (var i = 0; i < hits.Count; i++) if (TitleMatch.Matches(hits[i].Title, expected)) return i + 1;
    return 0;
}

static void Report(List<(Variant Variant, Dictionary<string, Metrics> ByClass, Metrics Overall, double[] Rr)> results, EvalQueries.Item[] items)
{
    var classes = items.Select(i => i.Class).Distinct().OrderBy(c => c, StringComparer.Ordinal).ToList();
    Console.WriteLine($"\n{"variant",-22}{"class",-10}{"n",5}{"MRR",9}{"R@1",8}{"R@5",8}{"R@10",8}{"R@50",8}\n{new string('-', 78)}");
    foreach (var (variant, byClass, overall, _) in results)
    {
        foreach (var cls in classes)
            if (byClass.TryGetValue(cls, out var m))
                Console.WriteLine($"{variant.Name,-22}{cls,-10}{m.Count,5}{m.Mrr,9:F3}{m.At1,8:F3}{m.At5,8:F3}{m.At10,8:F3}{m.At50,8:F3}");
        Console.WriteLine($"{variant.Name,-22}{"ALL",-10}{overall.Count,5}{overall.Mrr,9:F3}{overall.At1,8:F3}{overall.At5,8:F3}{overall.At10,8:F3}{overall.At50,8:F3}\n");
    }
    if (results.Count < 2) return;
    var baseline = results[0];
    Console.WriteLine($"paired against '{baseline.Variant.Name}'");
    foreach (var cls in classes)
    {
        var idxs = items.Select((item, i) => (item.Class, Index: i)).Where(x => x.Class == cls).Select(x => x.Index).ToList();
        if (idxs.Count == 0) continue;
        foreach (var cand in results.Skip(1))
        {
            var better = idxs.Count(i => cand.Rr[i] > baseline.Rr[i]);
            var worse = idxs.Count(i => cand.Rr[i] < baseline.Rr[i]);
            Console.WriteLine($"  {cls,-10}{cand.Variant.Name,-22} better on {better,3}, worse on {worse,3}, unchanged on {idxs.Count - better - worse,3}   mean ΔRR {idxs.Average(i => cand.Rr[i] - baseline.Rr[i]),+7:F3}");
        }
    }
    Console.WriteLine($"\n  Counts, not a test. Per-query reciprocal ranks written to .artifacts/eval/rr-<variant>-search[-<class>].csv:\n    python distribution/eval-compare.py {results[1].Variant.Name} {baseline.Variant.Name} search-premise\n");
}

file readonly record struct Metrics(int Count, double Mrr, double At1, double At5, double At10, double At50)
{
    public static Metrics From(int[] ranks)
    {
        double R(int k) => ranks.Count(r => r > 0 && r <= k) / (double)ranks.Length;
        return new(ranks.Length, ranks.Average(r => r > 0 ? 1.0 / r : 0), R(1), R(5), R(10), R(50));
    }
}

file sealed record Variant(string Name, SearchTuning Tuning);

file static class Variants
{
    public static Variant Parse(string spec)
    {
        var (name, overrides) = spec.Split(':', 2) is [var n, var rest] ? (n, rest) : (spec, "");
        var tuning = name.ToLowerInvariant() switch
        {
            "baseline" => SearchTuning.Default with { TagFloorAbsolute = 0.55, TagFloorRelative = 0, TagFloorMedianGap = 0, TagRrfK = 60, PopularityWeight = 0 },
            "pre-catalogue" => SearchTuning.Default with { CreditChannelWeight = 0, Catalogue = SearchTuning.Default.Catalogue with { Fuzzy = SearchTuning.Default.Catalogue.Fuzzy with { Enabled = false } } },
            _ => SearchTuning.Default,
        };
        foreach (var pair in overrides.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = pair.Split('=', 2);
            if (p.Length != 2) throw new InvalidOperationException($"Malformed override '{pair}' (want key=value).");
            tuning = Apply(tuning, p[0].Trim(), p[1].Trim());
        }
        return new(name, tuning);
    }

    private static SearchTuning Apply(SearchTuning t, string key, string val)
    {
        double D() => double.Parse(val, CultureInfo.InvariantCulture);
        int I() => int.Parse(val, CultureInfo.InvariantCulture);
        bool B() => bool.Parse(val);
        return key.ToLowerInvariant() switch
        {
            "rrfk" => t with { RrfK = D() },
            "tagrrfk" => t with { TagRrfK = D() },
            "tagchannelweight" => t with { TagChannelWeight = D() },
            "tagfloorabsolute" => t with { TagFloorAbsolute = D() },
            "tagfloorrelative" => t with { TagFloorRelative = D() },
            "tagfloormediangap" => t with { TagFloorMedianGap = D() },
            "maxquerytags" => t with { MaxQueryTags = I() },
            "popularityweight" => t with { PopularityWeight = D() },
            "popularityfloorrank" => t with { PopularityFloorRank = I() },
            "poolmultiplier" => t with { PoolMultiplier = I() },
            "poolmin" => t with { PoolMin = I() },
            "poolmax" => t with { PoolMax = I() },
            "creditchannelweight" => t with { CreditChannelWeight = D() },
            "creditchannelrrfk" => t with { CreditChannelRrfK = D() },
            "creditchannelmaxworks" => t with { CreditChannelMaxWorks = I() },
            "creditchannelminrunchars" => t with { CreditChannelMinRunChars = I() },
            "creditchannelminruntokens" => t with { CreditChannelMinRunTokens = I() },
            "credits.resolvemaxdistance" => t with { Catalogue = t.Catalogue with { CreditResolveMaxDistance = I() } },
            "credits.sqlidcap" => t with { Catalogue = t.Catalogue with { CreditSqlIdCap = I() } },
            "fuzzy.enabled" => t with { Catalogue = t.Catalogue with { Fuzzy = t.Catalogue.Fuzzy with { Enabled = B() } } },
            "fuzzy.minlengthfordistance1" => t with { Catalogue = t.Catalogue with { Fuzzy = t.Catalogue.Fuzzy with { MinLengthForDistance1 = I() } } },
            "fuzzy.minlengthfordistance2" => t with { Catalogue = t.Catalogue with { Fuzzy = t.Catalogue.Fuzzy with { MinLengthForDistance2 = I() } } },
            "fuzzy.maxexpansionspertoken" => t with { Catalogue = t.Catalogue with { Fuzzy = t.Catalogue.Fuzzy with { MaxExpansionsPerToken = I() } } },
            "fuzzy.maxtokens" => t with { Catalogue = t.Catalogue with { Fuzzy = t.Catalogue.Fuzzy with { MaxTokens = I() } } },
            "fuzzy.maxtermdocfrequency" => t with { Catalogue = t.Catalogue with { Fuzzy = t.Catalogue.Fuzzy with { MaxTermDocFrequency = I() } } },
            "fuzzy.rescuebelow" => t with { Catalogue = t.Catalogue with { Fuzzy = t.Catalogue.Fuzzy with { RescueBelow = I() } } },
            "fuzzy.mincorrectiondominance" => t with { Catalogue = t.Catalogue with { Fuzzy = t.Catalogue.Fuzzy with { MinCorrectionDominance = I() } } },
            _ => throw new InvalidOperationException($"Unknown tuning key '{key}'."),
        };
    }
}

file static class EvalQueries
{
    public sealed record Item(int Id, string Query, string Expected, string Class, RecommendationFilters? Filters);

    public static Item[] Load(string path)
    {
        var items = new List<Item>();
        var lineNumber = 0;
        foreach (var raw in File.ReadAllLines(path))
        {
            lineNumber++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var parts = raw.Split('\t');
            if (parts.Length is not (3 or 4))
                throw new InvalidOperationException($"Malformed line in {Path.GetFileName(path)} (want 3 or 4 tab-separated fields): {raw}");
            var filters = parts.Length == 4 && parts[3].Trim().Length > 0 ? ParseFilters(parts[3].Trim()) : null;
            items.Add(new(lineNumber, parts[0].Trim(), parts[1].Trim(), parts[2].Trim(), filters));
        }
        return [.. items];
    }

    private static RecommendationFilters ParseFilters(string spec)
    {
        var f = RecommendationFilters.None;
        foreach (var clause in spec.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = clause.Split('=', 2);
            if (p.Length != 2) throw new InvalidOperationException($"Malformed filter '{clause}' (want key=value).");
            var (key, val) = (p[0].Trim().ToLowerInvariant(), p[1].Trim());
            var list = val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            f = key switch
            {
                "genre" or "genres" => f with { Genres = list },
                "tag" or "tags" => f with { Tags = list },
                "type" or "types" => f with { Types = list },
                "status" or "statuses" => f with { Statuses = list },
                "rating" or "ratings" => f with { ContentRatings = list },
                "yearmin" => f with { YearMin = int.Parse(val, CultureInfo.InvariantCulture) },
                "yearmax" => f with { YearMax = int.Parse(val, CultureInfo.InvariantCulture) },
                "minrating" => f with { MinRating = double.Parse(val, CultureInfo.InvariantCulture) },
                "minchapters" => f with { MinChapters = int.Parse(val, CultureInfo.InvariantCulture) },
                "maxchapters" => f with { MaxChapters = int.Parse(val, CultureInfo.InvariantCulture) },
                _ => throw new InvalidOperationException($"Unknown filter key '{key}'."),
            };
        }
        return f;
    }
}
