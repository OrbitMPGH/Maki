#:project ../src/Maki.Metadata/Maki.Metadata.csproj
#:project EvalCommon/EvalCommon.csproj

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using EvalCommon;
using Maki.Metadata.Embedding;

EvalEnv.Init();

var dumpPath = Environment.GetEnvironmentVariable("MAKI_EVAL_DUMP")
    ?? Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), ".artifacts/mangabaka.full.db"));
var candidateName = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "base";
var modelName = candidateName;
if (candidateName.IndexOf('@') is > 0 and var at)
{
    Truncation.To = int.Parse(candidateName[(at + 1)..], CultureInfo.InvariantCulture);
    modelName = candidateName[..at];
}

var modeArg = args.Length > 1 ? args[1].Trim().ToLowerInvariant() : "";
bool pairsMode = modeArg == "pairs", titlesMode = modeArg == "titles", queriesMode = modeArg == "queries", dualMode = modeArg == "dual";
bool namedMode = pairsMode || titlesMode || queriesMode || dualMode;
var poolSize = namedMode
    ? (args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 200000)
    : (args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 200000);
var queryCount = args.Length > (namedMode ? 3 : 2) ? int.Parse(args[namedMode ? 3 : 2], CultureInfo.InvariantCulture) : 1000;

if (!Candidates.All.TryGetValue(modelName, out var profile))
{
    Console.WriteLine($"unknown candidate '{modelName}'. Known: {string.Join(", ", Candidates.All.Keys)}");
    return 2;
}
if (Truncation.To > 0 && (Truncation.To > profile.Dimensions || dualMode || pairsMode))
{
    Console.WriteLine($"error: cannot truncate {profile.Dimensions} dims to {Truncation.To}{(dualMode || pairsMode ? " in this mode" : "")}.");
    return 2;
}
if (!File.Exists(dumpPath))
{
    Console.WriteLine($"error: no MangaBaka full dump at {dumpPath}. Set MAKI_EVAL_DUMP or run publish-embeddings.ps1 first.");
    return 2;
}

var workDir = Path.Combine(Path.GetTempPath(), "maki-eval");
Directory.CreateDirectory(workDir);
var resultsDir = Path.Combine(Directory.GetCurrentDirectory(), ".artifacts", "eval");
var options = new EmbeddingOptions(Path.Combine(workDir, "models"), Path.Combine(workDir, "unused.db"), workDir, profile) { Enabled = true };

Console.WriteLine($"candidate : {candidateName} ({profile.Version}, {profile.Dimensions} dims{(Truncation.To > 0 ? $", scored at {Truncation.To}" : "")})\nruntime   : {options.Precision} on {options.Provider}, batch {options.BatchSize}\npool      : {poolSize} series, {queryCount} queries\n");

const int Seed = 20260803;
var pool = new List<(long Id, string Title, string Passage, string Body, string HeldOut, string[] AltTitles, bool Distinct)>(poolSize);
using (var conn = Db.OpenReadOnly(dumpPath))
using (var cmd = conn.CreateCommand())
{
    cmd.CommandTimeout = 600;
    cmd.CommandText = $"SELECT id, title, source_manga_updates_response_description, description, titles FROM series WHERE state = 'active' AND rating IS NOT NULL AND type != 'novel' AND description IS NOT NULL AND length(description) > 20 ORDER BY id LIMIT {poolSize}";
    using var r = cmd.ExecuteReader();
    while (r.Read())
    {
        var title = r.IsDBNull(1) ? "" : r.GetString(1);
        var mu = r.IsDBNull(2) ? null : Text.Clean(r.GetString(2));
        var indexed = mu is { Length: > 30 } ? mu : Text.Clean(r.GetString(3));
        var heldOut = r.IsDBNull(3) ? "" : Text.Clean(r.GetString(3));
        var alts = titlesMode && !r.IsDBNull(4) ? AltTitles.Parse(r.GetString(4), title) : [];
        pool.Add((r.GetInt64(0), title, profile.PassagePrefix + $"{title}. {indexed}", indexed, heldOut, alts, mu is { Length: > 200 }));
    }
}
Console.WriteLine($"loaded {pool.Count} series with two descriptions.");
if (pool.Count < queryCount) { Console.WriteLine($"error: pool of {pool.Count} is smaller than the {queryCount} queries asked for."); return 2; }

var embedder = new TextEmbedder(options, new EmbeddingModelStore(new SimpleHttpClientFactory(timeout: TimeSpan.FromMinutes(60)), options, new ConsoleLogger<EmbeddingModelStore>()), new ConsoleLogger<TextEmbedder>());
if (!await embedder.EnsureReadyAsync()) { Console.WriteLine("error: embedder failed to initialize."); return 1; }
if (options.Provider == EmbeddingProvider.Cuda && embedder.ActiveProvider != EmbeddingProvider.Cuda)
{
    Console.WriteLine("error: CUDA requested but the session fell back to CPU; the timings would be meaningless.");
    return 1;
}

Directory.CreateDirectory(resultsDir);
const int CacheVersion = 3;
var vectorCache = Path.Combine(resultsDir, $"vec{CacheVersion}-{modelName}-{pool.Count}x{profile.Dimensions}.bin");
float[][] passages;
if (File.Exists(vectorCache))
{
    passages = ReadVectors(vectorCache, pool.Count, profile.Dimensions);
    Console.WriteLine($"  reused cached passage vectors ({Path.GetFileName(vectorCache)})");
}
else
{
    var sw = Stopwatch.StartNew();
    passages = Embed(pool.Select(p => p.Passage).ToList(), "passages");
    Console.WriteLine($"  embedded {pool.Count} passages in {sw.Elapsed.TotalSeconds:F0}s ({pool.Count / sw.Elapsed.TotalSeconds:F0}/s)");
    WriteVectors(vectorCache, passages);
}
Console.WriteLine();

if (titlesMode)
{
    var elig = Enumerable.Range(0, pool.Count).Where(i => pool[i].AltTitles.Length > 0).ToArray();
    Console.WriteLine($"  {elig.Length} of {pool.Count} series carry a usable alternate name.");
    if (elig.Length < queryCount) { Console.WriteLine($"error: only {elig.Length} usable alternates, {queryCount} asked for."); return 2; }
    var pickRng = new Random(Seed);
    var chosen = elig.OrderBy(_ => pickRng.Next()).Take(queryCount).ToArray();
    var altRng = new Random(Seed);
    var altQueries = chosen.Select(i => pool[i].AltTitles[altRng.Next(pool[i].AltTitles.Length)]).ToArray();
    var altVectors = Embed(altQueries.Select(q => profile.QueryPrefix + q).ToList(), "alt-title queries");
    Console.Write($"  titles: scoring {chosen.Length} x {passages.Length} ...");
    var clock = Stopwatch.StartNew();
    var (mrr, se, r1, r10, r20, per) = Score(altVectors, passages, chosen);
    Console.WriteLine($" {clock.Elapsed:mm\\:ss}");
    File.WriteAllLines(Path.Combine(resultsDir, $"rr-{candidateName}-titles.csv"), per.Select((r, i) => $"{chosen[i]},{r.ToString(CultureInfo.InvariantCulture)}"));
    Console.WriteLine($"titles  MRR@10 {mrr:F4} +/-{1.96 * se:F4}   recall@1 {r1:P1}   recall@10 {r10:P1}   recall@20 {r20:P1}");
    var shortIdx = Enumerable.Range(0, chosen.Length).Where(i => altQueries[i].Length <= 8).ToArray();
    if (shortIdx.Length > 20)
        Console.WriteLine($"        of which {shortIdx.Length} are <=8 chars (abbreviations): MRR {shortIdx.Average(i => per[i]):F4}, recall@10 {(double)shortIdx.Count(i => per[i] >= 0.1) / shortIdx.Length:P1}");
    Console.WriteLine();
    foreach (var i in Enumerable.Range(0, Math.Min(8, chosen.Length)))
        Console.WriteLine($"  {(per[i] > 0 ? $"rank {(int)Math.Round(1 / per[i])}" : "MISS"),-7} \"{altQueries[i]}\"  ->  {pool[chosen[i]].Title}");
    return 0;
}

if (pairsMode)
{
    var pairVectors = Embed(QueryPairs.All.Select(p => profile.QueryPrefix + p.Query).ToList(), "pair queries");
    double total = 0; int found = 0;
    for (var q = 0; q < QueryPairs.All.Length; q++)
    {
        var (qText, targets) = QueryPairs.All[q];
        var ranked = Enumerable.Range(0, passages.Length).Select(i => (Index: i, Score: EmbeddingMath.Cosine(pairVectors[q], passages[i]))).OrderByDescending(x => x.Score).Take(10).ToArray();
        var rank = Array.FindIndex(ranked, x => QueryPairs.Matches(pool[x.Index].Title, targets));
        if (rank >= 0) { total += 1.0 / (rank + 1); found++; }
        Console.WriteLine($"  {(rank >= 0 ? $"rank {rank + 1}" : "MISS"),-7} \"{qText}\"\n          top3: {string.Join(" | ", ranked.Take(3).Select(x => pool[x.Index].Title))}");
    }
    Console.WriteLine($"\npairs   MRR@10 {total / QueryPairs.All.Length:F4}   found {found}/{QueryPairs.All.Length}\n        (n=12, so the interval is roughly +/-0.25; read this as a cross-check, not a verdict)");
    return 0;
}

if (dualMode)
{
    float[][] LoadOrEmbed(string kind, IReadOnlyList<string> texts)
    {
        var path = Path.Combine(resultsDir, $"vec{CacheVersion}-{modelName}-{kind}-{pool.Count}x{profile.Dimensions}.bin");
        if (File.Exists(path)) { Console.WriteLine($"  reused cached {kind} vectors ({Path.GetFileName(path)})"); return ReadVectors(path, pool.Count, profile.Dimensions); }
        var v = Embed(texts, $"{kind} passages");
        WriteVectors(path, v);
        return v;
    }

    var titleVectors = LoadOrEmbed("title", pool.Select(p => profile.PassagePrefix + p.Title).ToList());
    var bodyVectors = LoadOrEmbed("body", pool.Select(p => profile.PassagePrefix + p.Body).ToList());
    var dualElig = Enumerable.Range(0, pool.Count).Where(i => pool[i].Distinct && pool[i].HeldOut.Length > 200).ToArray();
    if (dualElig.Length < queryCount) { Console.WriteLine($"error: only {dualElig.Length} eligible queries, {queryCount} asked for."); return 2; }
    var dualRng = new Random(Seed);
    var dualIdx = dualElig.OrderBy(_ => dualRng.Next()).Take(queryCount).ToArray();
    var spanSeed = new Random(Seed);
    var dualVecs = Embed(dualIdx.Select(i => profile.QueryPrefix + Text.RandomSpan(Text.StripTitleWords(pool[i].HeldOut, pool[i].Title), spanSeed)).ToList(), "clean queries");
    var sweeps = new List<(string Name, float[][] Queries, int[][] Accepts, string[] Classes)> { ("held-out clean", dualVecs, [.. dualIdx.Select(i => new[] { i })], [.. dualIdx.Select(_ => "all")]) };

    if (File.Exists(EvalQueries.DefaultPath))
    {
        var (hItems, hAccepts) = EvalQueries.Resolve(EvalQueries.DefaultPath, [.. pool.Select(p => p.Title)]);
        if (hAccepts.All(a => a.Length > 0))
            sweeps.Add(("hand-written", Embed(hItems.Select(i => profile.QueryPrefix + i.Query).ToList(), "hand-written queries"), hAccepts, [.. hItems.Select(i => i.Class)]));
        else Console.WriteLine("  (skipping the hand-written sweep: some labels do not resolve)");
    }

    foreach (var (sName, sQueries, sAccepts, sClasses) in sweeps)
    {
        Console.WriteLine($"\n--- {sName} ({sQueries.Length} queries)");
        var (baseMrr, baseSe, baseR1, _, _, basePer) = ScoreSets(sQueries, passages, sAccepts);
        Console.WriteLine($"combined (what ships)  MRR@10 {baseMrr:F4} +/-{1.96 * baseSe:F4}   recall@1 {baseR1:P1}");
        ReportByClass("  combined", basePer, sClasses);
        Console.WriteLine();
        var wideQ = sQueries.Select(q => { var v = new float[profile.Dimensions * 2]; Array.Copy(q, 0, v, 0, profile.Dimensions); Array.Copy(q, 0, v, profile.Dimensions, profile.Dimensions); return v; }).ToArray();
        foreach (var alpha in new[] { 0.0, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 1.0 })
        {
            var blended = new float[pool.Count][];
            for (var i = 0; i < pool.Count; i++)
            {
                var v = new float[profile.Dimensions * 2];
                for (var d = 0; d < profile.Dimensions; d++) { v[d] = (float)(alpha * titleVectors[i][d]); v[profile.Dimensions + d] = (float)((1 - alpha) * bodyVectors[i][d]); }
                blended[i] = v;
            }
            var (m, se, r1, r10, _, per) = ScoreSets(wideQ, blended, sAccepts);
            var lbl = alpha == 0 ? "description only" : alpha == 1 ? "title only" : $"alpha {alpha:F1}";
            Console.WriteLine($"  {lbl,-18} MRR@10 {m:F4} +/-{1.96 * se:F4}   recall@1 {r1:P1}   recall@10 {r10:P1}   vs combined {m - baseMrr:+0.0000;-0.0000}");
            ReportByClass($"    {lbl}", per, sClasses);
        }
    }
    return 0;
}

if (queriesMode)
{
    var tsv = EvalQueries.DefaultPath;
    if (!File.Exists(tsv)) { Console.WriteLine($"error: no query set at {tsv}. Set MAKI_EVAL_QUERIES to point at one."); return 2; }
    var (items, accepts) = EvalQueries.Resolve(tsv, [.. pool.Select(p => p.Title)]);
    var unresolved = Enumerable.Range(0, items.Length).Where(i => accepts[i].Length == 0).ToArray();
    if (unresolved.Length > 0)
    {
        Console.WriteLine($"error: {unresolved.Length} label(s) match no row in the pool:");
        foreach (var i in unresolved.DistinctBy(i => items[i].Expected)) Console.WriteLine($"  \"{items[i].Expected}\"  (first seen in query \"{items[i].Query}\")");
        return 2;
    }
    Console.WriteLine($"  {items.Length} queries; {items.Select(i => i.Expected).Distinct(StringComparer.Ordinal).Count()} distinct labels, all resolved ({accepts.Sum(a => a.Length) / (double)accepts.Length:F1} acceptable rows each on average).");
    var qVecs = Embed(items.Select(i => profile.QueryPrefix + i.Query).ToList(), "hand-written queries");
    Console.Write($"  queries: scoring {items.Length} x {passages.Length} ...");
    var clock = Stopwatch.StartNew();
    var (mrr, se, r1, r10, r20, per) = ScoreSets(qVecs, passages, accepts);
    Console.WriteLine($" {clock.Elapsed:mm\\:ss}");
    File.WriteAllLines(Path.Combine(resultsDir, $"rr-{candidateName}-queries.csv"), per.Select((r, i) => $"{i},{r.ToString(CultureInfo.InvariantCulture)}"));
    Console.WriteLine($"\nqueries MRR@10 {mrr:F4} +/-{1.96 * se:F4}   recall@1 {r1:P1}   recall@10 {r10:P1}   recall@20 {r20:P1}");
    foreach (var cls in items.Select(i => i.Class).Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal))
    {
        var idx = Enumerable.Range(0, items.Length).Where(i => items[i].Class == cls).ToArray();
        var cm = idx.Average(i => per[i]);
        var v = idx.Sum(i => (per[i] - cm) * (per[i] - cm)) / Math.Max(idx.Length - 1, 1);
        Console.WriteLine($"  {cls,-8} n={idx.Length,3}  MRR@10 {cm:F4} +/-{1.96 * Math.Sqrt(v / idx.Length):F4}   recall@1 {idx.Count(i => per[i] == 1.0) / (double)idx.Length:P1}   recall@10 {idx.Count(i => per[i] >= 0.1) / (double)idx.Length:P1}   recall@20 {idx.Count(i => per[i] > 0) / (double)idx.Length:P1}");
        File.WriteAllLines(Path.Combine(resultsDir, $"rr-{candidateName}-queries-{cls}.csv"), idx.Select(i => $"{i},{per[i].ToString(CultureInfo.InvariantCulture)}"));
    }
    Console.WriteLine();
    foreach (var i in Enumerable.Range(0, items.Length).Where(i => items[i].Class == "premise").Take(10))
        Console.WriteLine($"  {(per[i] > 0 ? $"rank {(int)Math.Round(1 / per[i])}" : "MISS"),-7} \"{items[i].Query}\"  ->  {items[i].Expected}");
    return 0;
}

var rng = new Random(Seed);
var eligible = Enumerable.Range(0, pool.Count).Where(i => pool[i].Distinct && pool[i].HeldOut.Length > 200).ToArray();
if (eligible.Length < queryCount) { Console.WriteLine($"error: only {eligible.Length} series carry a usable second description, {queryCount} asked for."); return 2; }
var queryIndices = eligible.OrderBy(_ => rng.Next()).Take(queryCount).ToArray();
Console.WriteLine($"  {eligible.Length} of {pool.Count} series are eligible as queries; sampled {queryCount}.");

foreach (var mode in new[] { "full", "short", "clean" })
{
    var spanRng = new Random(Seed);
    var texts = queryIndices.Select(i => profile.QueryPrefix + (mode switch
    {
        "full" => pool[i].HeldOut,
        "short" => Text.RandomSpan(pool[i].HeldOut, spanRng),
        _ => Text.RandomSpan(Text.StripTitleWords(pool[i].HeldOut, pool[i].Title), spanRng),
    })).ToList();
    var qVecs = Embed(texts, $"{mode} queries");
    Console.Write($"  {mode}: scoring {queryIndices.Length} x {passages.Length} ...");
    var sc = Stopwatch.StartNew();
    var (mrr, se, r1, r10, r20, per) = Score(qVecs, passages, queryIndices);
    Console.WriteLine($" {sc.Elapsed:mm\\:ss}");
    File.WriteAllLines(Path.Combine(resultsDir, $"rr-{candidateName}-{mode}.csv"), per.Select((r, i) => $"{queryIndices[i]},{r.ToString(CultureInfo.InvariantCulture)}"));
    Console.WriteLine($"{mode,-6}  MRR@10 {mrr:F4} +/-{1.96 * se:F4}   recall@1 {r1:P1}   recall@10 {r10:P1}   recall@20 {r20:P1}");
}
return 0;

static void ReportByClass(string prefix, double[] per, string[] classes)
{
    var distinct = classes.Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal).ToArray();
    if (distinct.Length < 2) return;
    var parts = distinct.Select(c => $"{c} {Enumerable.Range(0, classes.Length).Where(i => classes[i] == c).Average(i => per[i]):F4}");
    Console.WriteLine($"{prefix,-24} {string.Join("   ", parts)}");
}

static void WriteVectors(string path, float[][] vectors)
{
    var staging = path + ".partial";
    using (var w = new BinaryWriter(File.Create(staging)))
        foreach (var vec in vectors) foreach (var val in vec) w.Write(val);
    File.Move(staging, path, overwrite: true);
}

static float[][] ReadVectors(string path, int count, int dims)
{
    var expected = (long)count * dims * sizeof(float);
    if (new FileInfo(path).Length != expected)
        throw new InvalidOperationException($"Cached vectors at {path} are {new FileInfo(path).Length} bytes, expected {expected}. Delete it and re-run.");
    using var r = new BinaryReader(File.OpenRead(path));
    var vecs = new float[count][];
    for (var i = 0; i < count; i++) { var v = new float[dims]; for (var d = 0; d < dims; d++) v[d] = r.ReadSingle(); vecs[i] = v; }
    return vecs;
}

float[][] Embed(IReadOnlyList<string> texts, string label)
{
    var result = new float[texts.Count][];
    var done = 0;
    var clock = Stopwatch.StartNew();
    var lastReport = TimeSpan.Zero;
    for (var i = 0; i < texts.Count; i += options.BatchSize)
    {
        var slice = texts.Skip(i).Take(options.BatchSize).ToList();
        var vecs = embedder.EmbedBatch(slice);
        for (var j = 0; j < slice.Count; j++) result[i + j] = vecs[j];
        done += slice.Count;
        if (clock.Elapsed - lastReport < TimeSpan.FromSeconds(2) && done != texts.Count) continue;
        lastReport = clock.Elapsed;
        var rate = done / Math.Max(clock.Elapsed.TotalSeconds, 0.001);
        var rem = TimeSpan.FromSeconds((texts.Count - done) / Math.Max(rate, 0.001));
        Console.Write($"\r  {label}: {done,7}/{texts.Count} ({(double)done / texts.Count,5:P0})  {rate,5:F0}/s  elapsed {clock.Elapsed:mm\\:ss}  eta {rem:mm\\:ss}    ");
    }
    Console.WriteLine($"\n  {label}: done in {clock.Elapsed:mm\\:ss}");
    return result;
}

static (double Mrr, double StdErr, double R1, double R10, double R20, double[] PerQuery) Score(float[][] queries, float[][] passages, int[] truth) =>
    ScoreSets(queries, passages, [.. truth.Select(t => new[] { t })]);

static (double Mrr, double StdErr, double R1, double R10, double R20, double[] PerQuery) ScoreSets(float[][] queries, float[][] passages, int[][] truth)
{
    const int Depth = 20;
    queries = Truncation.Apply(queries);
    passages = Truncation.Apply(passages);
    var rrs = new double[queries.Length];
    Parallel.For(0, queries.Length, () => new (int Index, float Score)[passages.Length], (q, _, scores) =>
    {
        for (var p = 0; p < passages.Length; p++) scores[p] = (p, EmbeddingMath.Cosine(queries[q], passages[p]));
        var top = new (int Index, float Score)[Depth];
        for (var i = 0; i < Depth; i++)
        {
            var best = -1;
            for (var p = 0; p < scores.Length; p++)
                if (scores[p].Score > float.MinValue && (best < 0 || scores[p].Score > scores[best].Score)) best = p;
            top[i] = scores[best];
            scores[best].Score = float.MinValue;
        }
        var rank = Array.FindIndex(top, s => Array.IndexOf(truth[q], s.Index) >= 0);
        rrs[q] = rank >= 0 ? 1.0 / (rank + 1) : 0;
        for (var i = 0; i < Depth; i++) scores[top[i].Index].Score = top[i].Score;
        return scores;
    }, _ => { });
    var mean = rrs.Average();
    var variance = rrs.Sum(r => (r - mean) * (r - mean)) / Math.Max(queries.Length - 1, 1);
    return (mean, Math.Sqrt(variance / queries.Length), rrs.Count(r => r == 1.0) / (double)queries.Length,
        rrs.Count(r => r >= 0.1) / (double)queries.Length, rrs.Count(r => r > 0) / (double)queries.Length, rrs);
}

file static class QueryPairs
{
    public static readonly (string Query, string[] Targets)[] All =
    [
        ("revenge story where the hero slowly loses his humanity", ["Berserk"]),
        ("a quiet story about a girl and her motorcycle", ["Jyajya", "One Off", "Bakuon"]),
        ("cooking in another world with a magic skill", ["Campfire Cooking in Another World with My Absurd Skill"]),
        ("an underdog boxing manga", ["Hajime no Ippo"]),
        ("two girls travelling through a ruined empty world", ["Girls' Last Tour", "Touring After the Apocalypse"]),
        ("an unlicensed genius surgeon", ["Black Jack"]),
        ("office worker reincarnated as a slime in a fantasy world", ["That Time I Got Reincarnated as a Slime"]),
        ("high school girls camping outdoors", ["Laid-Back Camp", "Yuru Camp"]),
        ("a wandering swordsman in feudal Japan seeking strength", ["Vagabond"]),
        ("a boy detective shrunk by a poison", ["Detective Conan", "Case Closed"]),
        ("high school volleyball team underdogs", ["Haikyu"]),
        ("giant humanoids devour people inside walled cities", ["Attack on Titan"]),
    ];

    public static bool Matches(string title, string[] targets) => targets.Any(t => TitleMatch.Matches(title, t));
}

file static class EvalQueries
{
    public sealed record Item(string Query, string Expected, string Class);
    public static string DefaultPath => Environment.GetEnvironmentVariable("MAKI_EVAL_QUERIES") ?? Path.Combine(Directory.GetCurrentDirectory(), "distribution", "eval-queries.tsv");

    public static (Item[] Items, int[][] Accepts) Resolve(string path, IReadOnlyList<string> titles)
    {
        var items = Load(path);
        var byLabel = items.Select(i => i.Expected).Distinct(StringComparer.Ordinal)
            .ToDictionary(lbl => lbl, lbl => Enumerable.Range(0, titles.Count).Where(i => TitleMatch.Matches(titles[i], lbl)).ToArray(), StringComparer.Ordinal);
        return (items, [.. items.Select(i => byLabel[i.Expected])]);
    }

    public static Item[] Load(string path)
    {
        var items = new List<Item>();
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var parts = raw.Split('\t');
            if (parts.Length is not (3 or 4)) throw new InvalidOperationException($"Malformed line in {Path.GetFileName(path)} (want 3 or 4 tab-separated fields): {raw}");
            items.Add(new(parts[0].Trim(), parts[1].Trim(), parts[2].Trim()));
        }
        return [.. items];
    }
}

file static class AltTitles
{
    private static readonly HashSet<string> Languages = new(StringComparer.OrdinalIgnoreCase) { "en", "ja-Latn", "ko-Latn", "zh-Latn" };

    public static string[] Parse(string json, string primaryTitle)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var primary = TitleMatch.Normalize(primaryTitle);
            var found = new List<string>();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("title", out var t) || t.GetString() is not { Length: > 1 } name
                    || !e.TryGetProperty("language", out var l) || !Languages.Contains(l.GetString() ?? "")) continue;
                if (TitleMatch.Normalize(name) == primary || name.Length > 60 || !name.All(c => c < 128)) continue;
                found.Add(name);
            }
            return found.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }
        catch (JsonException) { return []; }
    }
}

file static class Text
{
    public static string Clean(string t) => Regex.Replace(Regex.Replace(t, "<[^>]+>", " ").Replace("&nbsp;", " "), @"\s+", " ").Trim();

    public static string StripTitleWords(string text, string title)
    {
        var words = Regex.Matches(title, "[A-Za-z]{4,}").Select(m => m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return words.Count == 0 ? text : string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !words.Contains(w.Trim('.', ',', '!', '?', '"', '\'', ':', ';', '(', ')'))));
    }

    public static string RandomSpan(string text, Random rng)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var len = Math.Min(rng.Next(8, 17), words.Length);
        return string.Join(' ', words.Skip(Math.Max(0, rng.Next(0, Math.Max(1, words.Length - len)))).Take(len));
    }
}

file static class Candidates
{
    private static EmbeddingModelProfile Hf(string kind, string folder, int dims, string ver, string repo, string? vocabRepo = null,
        string onnx = "onnx/model_quantized.onnx", string vocab = "vocab.txt", string tag = "unpublished") =>
        new(kind, folder, dims, ver, $"https://huggingface.co/{repo}/resolve/main/{onnx}", $"https://huggingface.co/{vocabRepo ?? repo}/resolve/main/{vocab}", tag);

    public static readonly Dictionary<string, EmbeddingModelProfile> All = new(StringComparer.OrdinalIgnoreCase)
    {
        ["base"] = EmbeddingModelProfile.Base,
        ["large"] = Hf("large", "bge-large-en-v1.5", 1024, "bge-large-en-v1.5-q4", "Xenova/bge-large-en-v1.5", "BAAI/bge-large-en-v1.5", tag: "embeddings-large-latest"),
        ["mxbai"] = Hf("mxbai", "mxbai-embed-large-v1", 1024, "mxbai-embed-large-v1-eval", "mixedbread-ai/mxbai-embed-large-v1"),
        ["arctic"] = Hf("arctic", "snowflake-arctic-embed-l", 1024, "snowflake-arctic-embed-l-eval", "Snowflake/snowflake-arctic-embed-l"),
        ["arctic-m"] = Hf("arctic-m", "snowflake-arctic-embed-m", 768, "snowflake-arctic-embed-m-eval", "Snowflake/snowflake-arctic-embed-m"),
        ["arctic-m15"] = Hf("arctic-m15", "snowflake-arctic-embed-m-v1.5", 768, "snowflake-arctic-embed-m-v1.5-eval", "Snowflake/snowflake-arctic-embed-m-v1.5") with { Pooling = EmbeddingPooling.Pooled },
        ["arctic-m2"] = Hf("arctic-m2", "snowflake-arctic-embed-m-v2.0", 768, "snowflake-arctic-embed-m-v2.0-eval", "Snowflake/snowflake-arctic-embed-m-v2.0", "FacebookAI/xlm-roberta-base", vocab: "sentencepiece.bpe.model") with
        {
            Pooling = EmbeddingPooling.Pooled, TokenizerKind = EmbeddingTokenizer.SentencePiece, FairseqTokenIds = true,
            BeginOfSequenceToken = 0, EndOfSequenceToken = 2, QueryPrefix = "query: ", PassagePrefix = "",
        },
        ["qwen"] = Hf("qwen", "qwen3-embedding-0.6b", 1024, "qwen3-embedding-0.6b-eval", "onnx-community/Qwen3-Embedding-0.6B-ONNX", onnx: "onnx/model.onnx", vocab: "vocab.json") with
        {
            Pooling = EmbeddingPooling.LastToken, TokenizerKind = EmbeddingTokenizer.ByteLevelBpe,
            Decoder = new DecoderGraph(28, 8, 128),
            MergesUrl = "https://huggingface.co/onnx-community/Qwen3-Embedding-0.6B-ONNX/resolve/main/merges.txt",
            ModelDataUrl = "https://huggingface.co/onnx-community/Qwen3-Embedding-0.6B-ONNX/resolve/main/onnx/model.onnx_data",
            QueryPrefix = "Instruct: Given a web search query, retrieve relevant passages that answer the query\nQuery:", PassagePrefix = "",
        },
        ["gemma"] = Hf("gemma", "embeddinggemma-300m", 768, "embeddinggemma-300m-eval", "onnx-community/embeddinggemma-300m-ONNX", vocab: "tokenizer.model") with
        {
            Pooling = EmbeddingPooling.Pooled, TokenizerKind = EmbeddingTokenizer.SentencePiece,
            ModelDataUrl = "https://huggingface.co/onnx-community/embeddinggemma-300m-ONNX/resolve/main/onnx/model_quantized.onnx_data",
            BeginOfSequenceToken = 2, EndOfSequenceToken = 1, QueryPrefix = "task: search result | query: ", PassagePrefix = "title: none | text: ",
        },
        ["e5"] = Hf("e5", "e5-large-v2", 1024, "e5-large-v2-eval", "Xenova/e5-large-v2") with { Pooling = EmbeddingPooling.Mean, QueryPrefix = "query: ", PassagePrefix = "passage: " },
        ["gte"] = Hf("gte", "gte-large", 1024, "gte-large-eval", "Xenova/gte-large") with { Pooling = EmbeddingPooling.Mean, QueryPrefix = "", PassagePrefix = "" },
    };
}

file static class Truncation
{
    public static int To;

    public static float[][] Apply(float[][] vectors)
    {
        if (To <= 0 || vectors.Length == 0 || vectors[0].Length <= To) return vectors;
        var result = new float[vectors.Length][];
        for (var i = 0; i < vectors.Length; i++)
        {
            var cut = vectors[i].AsSpan(0, To).ToArray();
            var norm = MathF.Sqrt(cut.Sum(v => v * v));
            if (norm > 0) for (var d = 0; d < cut.Length; d++) cut[d] /= norm;
            result[i] = cut;
        }
        return result;
    }
}
