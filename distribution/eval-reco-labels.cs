#:project ../src/Maki.Metadata/Maki.Metadata.csproj
#:project EvalCommon/EvalCommon.csproj

using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EvalCommon;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.Embedding;
using Maki.Metadata.Feel;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.RecoGraph;
using Maki.Metadata.Taste;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

EvalEnv.Init(enableJsonReflection: true);

var configDir = EvalEnv.ConfigDir();
var artifactsDir = EvalEnv.ArtifactsDir();

string mode = "single", labelKind = "reco", shelfStatus = "COMPLETED", anchorMode = "consensus", csvMetric = "rr", split = "dev", panelSet = "dev", rubric = "v1";
string workPath = Path.Combine(artifactsDir, "coread-graph.db"), reserveSpec = "none", excludeReserveSpec = "none";
string? muPathOverride = null, tastePathOverride = null, coReadPathOverride = null, easePathOverride = null, feelPathOverride = null;
string? dumpFeatures = null, dumpPicks = null, dumpCaptions = null, commonPathOverride = null, dumpPool = null, normAuditOut = null;
string? modelOverride = null, panelPath = null, syntheticPath = null, exportIndexMetaPath = null, requestsJsonlPath = null, judge = null;
int requestCount = 500, seedsPerRequest = 3, limit = 40, minLabels = 5, minLibrary = 20, maxLibrary = 300, rngSeed = 20260827;
int pageSize = 20, foldIndex = -1, foldCount = 0, quantBits = 0, depth = 10;
double holdout = 0.2, householdShare = 0.10;
bool strata = false, negatives = false, feel = false, shelfJudged = false, nextRead = false, buildPages = false, commonUnchecked = false;
bool excludeReserveExplicit = false, allowLegacyUnreservedArtifacts = false, appParity = false, lossReport = false, normAuditEnabled = false;
bool useNextCache = true, facetPassage = false, quantTaste = false, splitExplicit = false;
(string Salt, int Bps)? reserveParsed = null, excludeReserveParsed = null;
List<string>? filterTypes = null;
var variantArgs = new List<string>();

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "single" or "small" or "library": mode = args[i]; break;
        case "--labels": labelKind = args[++i].ToLowerInvariant(); break;
        case "--requests" or "--seeds": requestCount = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--per-request": seedsPerRequest = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--limit": limit = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-labels": minLabels = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--holdout": holdout = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-library": minLibrary = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--max-library": maxLibrary = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--work": workPath = args[++i]; break;
        case "--mu": muPathOverride = args[++i]; break;
        case "--taste": tastePathOverride = args[++i]; break;
        case "--coread": coReadPathOverride = args[++i]; break;
        case "--ease": easePathOverride = args[++i]; break;
        case "--feel-vectors": feelPathOverride = args[++i]; break;
        case "--rng": rngSeed = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--strata": strata = true; break;
        case "--negatives": negatives = true; break;
        case "--feel": feel = true; break;
        case "--shelf-judged": shelfJudged = true; break;
        case "--next": nextRead = true; break;
        case "--page": pageSize = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--household": householdShare = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--dump-features": dumpFeatures = args[++i]; break;
        case "--dump-picks": dumpPicks = args[++i]; break;
        case "--dump-captions": dumpCaptions = args[++i]; break;
        case "--build-pages": buildPages = true; break;
        case "--common": commonPathOverride = args[++i]; break;
        case "--common-unchecked": commonUnchecked = true; break;
        case "--shelf-status":
            shelfStatus = args[++i].ToUpperInvariant();
            if (!shelfStatus.Split(',').All(s => s.Length > 0 && s.All(char.IsAsciiLetterUpper)))
            { Console.WriteLine("error: --shelf-status takes list statuses, comma separated."); return 1; }
            break;
        case "--dump-pool": dumpPool = args[++i]; break;
        case "--fold-users":
            if (!EvalCli.TryParseFold(args[++i], out foldIndex, out foldCount))
            { Console.WriteLine($"error: --fold-users wants k/n with n >= 2 and 0 <= k < n, not '{args[i]}'."); return 2; }
            break;
        case "--facets": facetPassage = true; break;
        case "--model": modelOverride = args[++i]; break;
        case "--csv": csvMetric = args[++i].ToLowerInvariant(); break;
        case "--quant": quantBits = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--quant-taste": quantTaste = true; break;
        case "--split": split = args[++i].ToLowerInvariant(); splitExplicit = true; break;
        case "--panel": panelPath = args[++i]; break;
        case "--synthetic": syntheticPath = args[++i]; break;
        case "--export-index-meta": exportIndexMetaPath = args[++i]; break;
        case "--requests-jsonl": requestsJsonlPath = args[++i]; break;
        case "--panel-set": panelSet = args[++i].ToLowerInvariant(); break;
        case "--depth": depth = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--judge": judge = args[++i]; break;
        case "--rubric": rubric = args[++i]; break;
        case "--reserve":
            if (!UserReserve.TryParse(args[++i], out reserveParsed, out reserveSpec))
            { Console.WriteLine($"error: --reserve wants '<salt>:<bps>', 'default', or 'none', not '{args[i]}'."); return 2; }
            break;
        case "--exclude-reserve":
            if (!UserReserve.TryParse(args[++i], out excludeReserveParsed, out excludeReserveSpec))
            { Console.WriteLine($"error: --exclude-reserve wants '<salt>:<bps>', 'default', or 'none', not '{args[i]}'."); return 2; }
            excludeReserveExplicit = true;
            break;
        case "--allow-legacy-unreserved-artifacts": allowLegacyUnreservedArtifacts = true; break;
        case "--app-parity": appParity = true; break;
        case "--loss-report": lossReport = true; break;
        case "--norm-audit": normAuditEnabled = true; break;
        case "--norm-audit-out": normAuditOut = args[++i]; normAuditEnabled = true; break;
        case "--filter-type":
            filterTypes = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(s => s.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
            if (filterTypes.Count == 0) { Console.WriteLine("error: --filter-type requires at least one non-empty type name."); return 2; }
            break;
        case "--no-next-cache": useNextCache = false; break;
        case "--anchor-mode":
            anchorMode = args[++i].ToLowerInvariant();
            if (anchorMode is not ("consensus" or "content")) { Console.WriteLine($"error: --anchor-mode wants 'consensus' or 'content', not '{anchorMode}'."); return 2; }
            break;
        case var flag when flag.StartsWith("--", StringComparison.Ordinal):
            Console.WriteLine($"error: unknown option '{flag}'."); return 2;
        default: variantArgs.Add(args[i]); break;
    }
}

int Err(string msg, int code = 2, bool stderr = false) { (stderr ? Console.Error : Console.Out).WriteLine(msg); return code; }

if (split is not ("dev" or "confirm" or "all" or "reserve")) return Err($"error: --split wants 'dev', 'confirm', 'reserve' or 'all', not '{split}'.");
if (split == "reserve")
{
    if (mode != "library") return Err("error: --split reserve is for `library` mode only.");
    if (foldCount > 0) return Err("error: --split reserve cannot be combined with --fold-users; the outer reserve spans all folds.");
    if (excludeReserveParsed is not null) return Err("error: --split reserve cannot be combined with --exclude-reserve.");
    if (reserveParsed is null) UserReserve.TryParse(UserReserve.DefaultSpec, out reserveParsed, out reserveSpec);
}
if (mode == "library" && split != "reserve" && !buildPages && syntheticPath is null && !excludeReserveExplicit)
    UserReserve.TryParse(UserReserve.DefaultSpec, out excludeReserveParsed, out excludeReserveSpec);
if (allowLegacyUnreservedArtifacts && (split == "reserve" || buildPages)) return Err("error: --allow-legacy-unreserved-artifacts cannot be used with --split reserve or --build-pages.");
if (commonUnchecked && (split == "reserve" || buildPages)) return Err("error: --common-unchecked cannot be used with --split reserve or --build-pages.");

var activeReserveSpec = split == "reserve" ? reserveSpec : excludeReserveSpec;
var activeReserveParsed = split == "reserve" ? reserveParsed : excludeReserveParsed;
var reserveMode = split == "reserve";

if (foldCount == 5 && split != "all") return Err("error: --fold-users k/5 selects the same buckets --split does. Use another fold count, or --split all.");
if (panelPath is not null)
{
    if (depth > limit) return Err($"error: --depth {depth} is deeper than the {limit} picks each request asks for (--limit).");
    if (mode != "single") return Err("error: --panel is single-seed only. The panel is a list of seeds, one request each.");
    if (panelSet is not ("dev" or "holdout" or "all")) return Err($"error: --panel-set wants 'dev', 'holdout' or 'all', not '{panelSet}'.");
    if (!File.Exists(panelPath)) return Err($"error: no panel at {panelPath}. Build it: python distribution/build-eval-panel.py");
    labelKind = "judged";
}
if (shelfJudged && (mode != "library" || panelPath is not null)) return Err("error: --shelf-judged is library mode only, and replaces --panel there.");
if (dumpCaptions is not null && !shelfJudged) return Err("error: --dump-captions needs --shelf-judged.");
if (nextRead && mode != "library") return Err("error: --next is library mode only. It grades against whole reading lists.");
if (nextRead && (pageSize < 1 || pageSize > limit)) return Err($"error: --page {pageSize} has to be between 1 and the {limit} picks each request asks for (--limit).");
if (shelfJudged && depth > limit) return Err($"error: --depth {depth} is deeper than the {limit} picks each request asks for (--limit).");
if (labelKind == "judged" && panelPath is null) return Err("error: --labels judged needs --panel. Judgements only exist for the panel's seeds.");
if (labelKind is not ("reco" or "coread" or "mu" or "mu-human" or "judged")) return Err($"error: --labels wants 'reco', 'coread', 'mu' or 'mu-human', not '{labelKind}'.");
if (csvMetric is not ("rr" or "ndcg" or "r40" or "neg")) return Err($"error: --csv wants 'rr', 'ndcg', 'r40' or 'neg', not '{csvMetric}'.");
if (negatives && mode != "library") return Err("error: --negatives only means anything in `library` mode.");
if (csvMetric == "neg" && !negatives) return Err("error: --csv neg needs --negatives, which is what produces that column.");
if (mode == "single") seedsPerRequest = 1;

var dumpPath = Path.Combine(configDir, "mangabaka.db");
if (!File.Exists(dumpPath) && Environment.GetEnvironmentVariable("MAKI_SHARED_DUMP_DIR") is { Length: > 0 } sharedDumpDir)
    dumpPath = Path.Combine(sharedDumpDir, "mangabaka.db");
string vectorPath = Path.Combine(configDir, "embeddings.db"), graphPath = Path.Combine(configDir, "reco-edges.db");
string coReadPath = coReadPathOverride ?? Path.Combine(configDir, "coread-edges.db");
string muInstalled = Path.Combine(configDir, "mu-edges.db");
string muPath = muPathOverride ?? (File.Exists(muInstalled) ? muInstalled : Path.Combine(artifactsDir, "mu-edges.db"));
string tastePath = tastePathOverride ?? Path.Combine(configDir, "taste-vectors.db");
string feelPath = feelPathOverride ?? Path.Combine(configDir, "feel-vectors.db");
if (feelPathOverride is not null && !File.Exists(feelPathOverride)) return Err($"error: no feel vectors at {feelPathOverride}");
string easePath = easePathOverride ?? Path.Combine(configDir, "ease-table.db");

foreach (var (name, path) in new[] { ("dump", dumpPath), ("vector index", vectorPath) })
    if (!File.Exists(path)) return Err($"error: no {name} at {path}");

var labelPath = labelKind switch { "reco" => graphPath, "coread" => coReadPath, _ => muPath };
if (mode != "library" && panelPath is null && syntheticPath is null && !File.Exists(labelPath))
    return Err($"error: no {labelKind} graph at {labelPath} - that file IS the label set here." + (labelKind.StartsWith("mu", StringComparison.Ordinal) ? "\n  Build it first: dotnet run distribution/build-mu-graph.cs" : ""));
if (mode == "library" && syntheticPath is null && !File.Exists(workPath))
    return Err($"error: no co-read working database at {workPath}. Pass --work.");

var variants = variantArgs.Count > 0 ? variantArgs.Select(Variants.Parse).ToList() : [Variants.Parse("nocrowd"), Variants.Parse("default")];
if (labelKind == "judged" && variants.Find(v => v.Baseline is not null) is { } ctrl)
    return Err($"error: `{ctrl.Name}` is a control that never calls the recommender. The judged panel reads card reasons, so it runs in the plain modes only.");

for (var v = 0; v < variants.Count; v++)
    if (variants[v].Ease.Weight > 0 && variants[v].EasePath is null)
        variants[v] = File.Exists(easePath) ? variants[v] with { EasePath = easePath } : variants[v] with { Ease = variants[v].Ease with { Weight = 0 } };

if (variants.Any(v => v.Ease.Weight > 0 && v.EasePath == easePath)) Console.WriteLine($"ease     : {easePath}");
else if (easePathOverride is null && variants.Any(v => Variants.RunsEase(v.Name))) Console.WriteLine($"note     : no EASE table at {easePath}, so 'default' runs without that channel.");

var modelKind = modelOverride ?? Db.ReadEmbeddingModel(Path.Combine(configDir, "maki.db")) ?? "base";
var modelProfile = EmbeddingModelProfile.Resolve(modelKind);
if (modelOverride is not null)
{
    if (!EmbeddingModelProfile.Candidates.TryGetValue(modelOverride, out var cand))
        return Err($"error: unknown --model '{modelOverride}'. Known: {string.Join(", ", EmbeddingModelProfile.Candidates.Keys)}");
    modelProfile = cand;
}
if (facetPassage) modelProfile = modelProfile with { Version = modelProfile.Version + "-facets", PassageFacets = true };

var cacheDir = Path.Combine(configDir, "cache");
var options = new EmbeddingOptions(Path.Combine(configDir, "models"), vectorPath, cacheDir, modelProfile) { Enabled = true };
var dumpOptions = new MangaBakaDumpOptions(dumpPath, cacheDir);

Console.WriteLine($"config   : {configDir}\nmodel    : {modelKind} ({options.Model.Version}, {options.Dimensions} dims)\nmode     : {mode}\nlimit    : top {limit} per request");
Console.WriteLine(panelPath is not null
    ? $"panel    : {panelPath}, set '{panelSet}', judged at depth {depth}"
    : split switch
    {
        "dev" => "split    : dev (four buckets of five). Sweep and fit here; confirm once with --split confirm.",
        "confirm" => "split    : CONFIRM (the held-back fifth). One look per decision, never a sweep.",
        _ => "split    : all (the request sets every row before v7 was scored on)",
    });

var store = new EmbeddingStore(options);
var dumpStore = new MangaBakaLocalStore(dumpOptions, Quiet<MangaBakaLocalStore>());

bool KeepLayer(string path, bool ranked)
{
    if (mode != "library" || buildPages || syntheticPath is not null || !File.Exists(path)) return true;
    if (reserveMode) return ranked || string.Equals(Db.ReadReserveSpec(path), reserveSpec, StringComparison.Ordinal);
    if (foldCount == 0) return false;
    var foldOk = Db.ReadTrainingFolds(path) is { Count: > 0 } folds && Db.HoldsOut(folds, foldIndex, foldCount);
    var resOk = allowLegacyUnreservedArtifacts || excludeReserveParsed is null || string.Equals(Db.ReadReserveSpec(path), excludeReserveSpec, StringComparison.Ordinal);
    return ranked || (foldOk && resOk);
}

bool keepTaste = KeepLayer(tastePath, variants.Any(v => v.Taste.Weight > 0));
bool keepFeel = KeepLayer(feelPath, variants.Any(v => v.Recommender.UseFeelVectors));
var absentLayer = Path.Combine(cacheDir, "layer-left-out.db");
foreach (var (name, kept, path) in new[] { ("taste", keepTaste, tastePath), ("feel", keepFeel, feelPath) })
    if (!kept) Console.WriteLine($"note     : {name} vectors at {path} are left out of the index: nothing shows they held out the graded readers.");

var cache = new VectorIndexCache(options, dumpOptions, Quiet<VectorIndexCache>(), new TasteVectorOptions(keepTaste ? tastePath : absentLayer, cacheDir), new FeelVectorOptions(keepFeel ? feelPath : absentLayer, cacheDir));
var graphCache = new RecoGraphCache(new RecoGraphOptions(graphPath, cacheDir), Quiet<RecoGraphCache>());
var coReadCache = new CoReadCache(new CoReadOptions(coReadPath, cacheDir), Quiet<CoReadCache>());

var warm = Stopwatch.StartNew();
if (await cache.GetAsync() is not { } index) return Err("error: the vector index is empty - nothing embedded yet.", 1);
Console.WriteLine($"index    : {index.Count} series, built in {warm.Elapsed.TotalSeconds:F1}s");

if (exportIndexMetaPath is not null)
{
    if (Path.GetDirectoryName(Path.GetFullPath(exportIndexMetaPath)) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
    var metaSb = new StringBuilder("id\tfranchise\ttype_id\tauthors\tartists\tpopularity\n");
    for (var row = 0; row < index.Count; row++)
        metaSb.Append(index.IdAt(row)).Append('\t').Append(index.FranchiseAt(row)).Append('\t').Append(index.TypeAt(row)).Append('\t')
            .AppendJoin(',', index.AuthorsAt(row).ToArray()).Append('\t').AppendJoin(',', index.ArtistsAt(row).ToArray()).Append('\t').Append(index.PopularityAt(row)).Append('\n');
    File.WriteAllText(exportIndexMetaPath, metaSb.ToString());
    Console.WriteLine($"exported : {index.Count} index metadata rows to {exportIndexMetaPath}");
    return 0;
}

if (quantBits is > 0 and < 8)
{
    if (EmbeddingMath.ShouldPack(index.Dimensions))
        return Err($"error: --quant prices int8 rows, and this {index.Dimensions}-dim index already stores 4-bit levels.");
    index = index.Requantized(quantBits, quantTaste, out var text, out var taste);
    cache.ReplaceLoadedForEval(index);
    Console.WriteLine($"quant    : {quantBits}-bit grid, {text.Changed * 100.0 / text.Total:F1}% of text elements moved{(quantTaste ? $", {taste.Changed * 100.0 / Math.Max(1, taste.Total):F1}% of behavioural" : "")} (text vectors would be {index.Count * (long)index.Dimensions * quantBits / 8 / 1048576.0:F0} MB packed against {index.Count * (long)index.Dimensions / 1048576.0:F0} MB)");
}

if (foldCount > 0)
{
    if (mode != "library") return Err("error: --fold-users only means anything in `library` mode.");
    Console.WriteLine($"fold     : evaluating on user fold {foldIndex} of {foldCount}");
    foreach (var (name, path) in new[] { ("reco", graphPath), ("coread", coReadPath), ("mu", muPath), ("taste", tastePath), ("feel", feelPath) })
    {
        if (Db.ReadTrainingFolds(path) is not { Count: > 0 } trained || Db.HoldsOut(trained, foldIndex, foldCount)) continue;
        return Err($"error: {name} artifact at {path} was trained on folds {string.Join(',', trained.Order())}, not every fold of {foldCount} but {foldIndex}.\n       Rebuild it with --fold-out {foldIndex}/{foldCount}.");
    }
    var readerTrained = new List<(string Name, string Path)>();
    if (variants.Any(v => v.Taste.Weight > 0)) readerTrained.Add(("taste", tastePath));
    if (variants.Any(v => v.Recommender.UseFeelVectors)) readerTrained.Add(("feel", feelPath));
    readerTrained.AddRange(variants.Where(v => v.EasePath is not null && v.Ease.Weight > 0).Select(v => v.EasePath!).Distinct().Select(p => ("ease", p)));
    foreach (var (name, path) in readerTrained)
    {
        if (!File.Exists(path)) continue;
        if (Db.ReadTrainingFolds(path) is not { Count: > 0 } trained)
            return Err($"error: {name} artifact at {path} records no training fold, so it learned from every reader.\n       Build it with fold {foldIndex} held out{(name == "taste" ? " and pass it with --taste" : "")}.");
        if (!Db.HoldsOut(trained, foldIndex, foldCount))
            return Err($"error: {name} artifact at {path} was trained on folds {string.Join(',', trained.Order())}, not every fold of {foldCount} but {foldIndex}.\n       Rebuild it with --fold-out {foldIndex}/{foldCount}.");
    }
}

if (mode == "library" && syntheticPath is null && activeReserveParsed is not null)
{
    Console.WriteLine(reserveMode
        ? $"reserve  : evaluating on outer reserved test set '{reserveSpec}' (every look is logged)"
        : $"reserve  : excluding outer reserved test set '{excludeReserveSpec}' from {(buildPages ? "page-share build" : "dev/cross-fit")} pool");
    if (allowLegacyUnreservedArtifacts)
        Console.WriteLine("WARNING  : --allow-legacy-unreserved-artifacts active; reserved readers are excluded from evaluation/reference sets,\n           but upstream artifacts are not checked for reserveSpec (diagnostic baseline only).");
    else
    {
        var reserveChecked = new List<(string Name, string Path)>();
        if (variants.Any(v => v.Taste.Weight > 0)) reserveChecked.Add(("taste", tastePath));
        if (variants.Any(v => v.Recommender.UseFeelVectors)) reserveChecked.Add(("feel", feelPath));
        if (variants.Any(v => v.CoRead) && (reserveMode || buildPages || (foldCount > 0 && Db.ReadTrainingFolds(coReadPath) is { Count: > 0 } cf && Db.HoldsOut(cf, foldIndex, foldCount))))
            reserveChecked.Add(("coread", coReadPath));
        reserveChecked.AddRange(variants.Where(v => v.EasePath is not null && v.Ease.Weight > 0).Select(v => v.EasePath!).Distinct().Select(p => ("ease", p)));
        foreach (var (name, path) in reserveChecked)
        {
            if (!File.Exists(path)) continue;
            var actual = Db.ReadReserveSpec(path);
            if (!string.Equals(actual, activeReserveSpec, StringComparison.Ordinal))
                return Err($"error: {name} artifact at {path} declares reserveSpec '{actual}', expected '{activeReserveSpec}'.\n       Rebuild it with --exclude-reserve {activeReserveSpec} so reserved test readers never enter training.");
        }
    }
}

var feelIndex = feel ? FeelIndex.Build(dumpPath, index) : null;
var recommenders = new Dictionary<(RecoGraphTuning, CoReadTuning, RecommenderTuning, TasteVectorTuning, EaseTuning, string?, string?), SemanticRecommender>();
var easeCaches = new Dictionary<string, EaseCache>(StringComparer.OrdinalIgnoreCase);
var pageFrequencies = new Dictionary<string, PageFrequency>(StringComparer.OrdinalIgnoreCase);
SemanticRecommender RecommenderFor(RecoGraphTuning g, CoReadTuning cr, RecommenderTuning r, TasteVectorTuning t, EaseTuning? e = null, string? ep = null, string? cp = null)
{
    if (r.CommonWeight <= 0) cp = null;
    e ??= EaseTuning.Default;
    if (e.Weight <= 0) ep = null;
    var key = (g, cr, r, t, e, ep, cp);
    if (!recommenders.TryGetValue(key, out var found))
    {
        PageFrequency? pf = cp is null ? null : pageFrequencies.TryGetValue(cp, out var p) ? p : pageFrequencies[cp] = PageFrequency.Load(cp);
        EaseCache? ec = ep is null ? null : easeCaches.TryGetValue(ep, out var c) ? c : easeCaches[ep] = new EaseCache(new EaseOptions(ep), Quiet<EaseCache>());
        found = recommenders[key] = new SemanticRecommender(options, dumpOptions, store, cache, graphCache, g, coReadCache, cr, Quiet<SemanticRecommender>(), r, t, ec, e, pf);
    }
    return found;
}

var forbidGraph = mode == "library" || syntheticPath is not null ? false : labelKind == "reco";
var coReadFoldLimited = mode == "library"
    && ((reserveMode && string.Equals(Db.ReadReserveSpec(coReadPath), reserveSpec, StringComparison.Ordinal))
        || (foldCount > 0 && Db.ReadTrainingFolds(coReadPath) is { Count: > 0 } coF && Db.HoldsOut(coF, foldIndex, foldCount)
            && (allowLegacyUnreservedArtifacts || excludeReserveParsed is null || string.Equals(Db.ReadReserveSpec(coReadPath), excludeReserveSpec, StringComparison.Ordinal))));
var forbidCoRead = !buildPages && ((mode == "library" && !coReadFoldLimited) || labelKind == "coread");
if (coReadFoldLimited) Console.WriteLine("note     : the co-read graph was built without the graded readers, so it stays on.");

var forbidTaste = !buildPages && syntheticPath is null && (labelKind == "coread" || (mode == "library" && foldCount == 0 && !reserveMode));
var forbidFeel = !buildPages && syntheticPath is null && ((mode != "library" && labelKind is "reco" or "coread") || (mode == "library" && foldCount == 0 && !reserveMode));
if (buildPages)
{
    if (mode != "library" || dumpPicks is null || foldCount > 0) return Err("error: --build-pages is for `library --dump-picks` over every reader (no --fold-users).");
    Console.WriteLine("note     : --build-pages lifts the leakage guard; every column below reads its own training data and is NOT a result.\nnote     : --build-pages holds nothing out: each reader's whole shelf seeds and is excluded from their page.");
}
foreach (var v in variants)
{
    if ((forbidGraph && v.CoGraph) || (forbidCoRead && v.CoRead))
        Console.WriteLine($"note     : forcing the {(forbidGraph && v.CoGraph ? "vote" : "co-read")} channel off for '{v.Name}' - it provides the labels.");
    if (v.EasePath is not null && !File.Exists(v.EasePath)) return Err($"error: no EASE table at {v.EasePath}.");
    if (forbidTaste && v.Ease.Weight > 0) Console.WriteLine($"note     : forcing the EASE channel off for '{v.Name}': it is trained on the reading lists these labels come from.");
    if (forbidTaste && v.Taste.Weight > 0) Console.WriteLine($"note     : forcing the behavioural channel off for '{v.Name}' - it is trained on the reading lists these labels come from.");
    if (forbidFeel && v.Recommender.UseFeelVectors) Console.WriteLine($"note     : forcing feel vectors off for '{v.Name}': they are trained on the pairs or reading lists these labels come from.");
}
if (labelKind == "reco" && variants.Any(v => v.Taste.Weight > 0))
    Console.WriteLine("note     : these labels come from the same AniList population the behavioural channel trains on. Different signal, shared readers - read mu-human beside it.");

var csvSuffix = mode == "library" ? "library" : labelKind;
var rng = new Random(split == "confirm" ? rngSeed + 7919 : rngSeed);
const int MinScoredForMean = 5;
long[] TargetBounds = [1_000L, 20_000L, long.MaxValue];
static double AvoidStrength(double gap) => Math.Clamp(0.25 + (0.75 * (gap - 15.0) / 25.0), 0.25, 1.0);

if (requestsJsonlPath is not null)
{
    if (panelPath is not null) return Err("error: --panel and --requests-jsonl cannot be used together.", stderr: true);
    if (foldCount == 0) return Err("error: --requests-jsonl requires --fold-users <k>/<n> so artifact fold checks are enforced.", stderr: true);
    if (splitExplicit && split != "all") return Err($"error: --requests-jsonl uses its own prepared cohort and does not support --split {split} (use --split all or omit --split).", stderr: true);
    split = "all";
}
if (normAuditOut is not null && variants.Count > 1) return Err("error: --norm-audit-out writes a single JSON file and requires exactly one variant (omit --norm-audit-out to write per-variant files).");
if (normAuditEnabled && (syntheticPath is not null || labelKind == "judged" || shelfJudged)) return Err("error: --norm-audit is not supported in --synthetic, --labels judged, or --shelf-judged modes.");
if (filterTypes is { Count: > 0 })
{
    if (!normAuditEnabled) return Err("error: --filter-type filters pages without filtering held-out labels and requires --norm-audit.");
    if (syntheticPath is not null || labelKind == "judged" || shelfJudged) return Err("error: --filter-type is not supported in --synthetic, --labels judged, or --shelf-judged modes.");
    if (dumpPicks is not null || reserveMode) return Err("error: --filter-type is diagnostic only and cannot be combined with --dump-picks or --split reserve.");
    if (variants.Any(v => v.Baseline is not null)) return Err("error: --filter-type cannot be combined with baseline variants.");
    var unknownTypes = filterTypes.Where(t => !index.TryGetTypeId(t, out _)).ToList();
    if (unknownTypes.Count > 0) return Err($"error: unknown --filter-type value(s): {string.Join(", ", unknownTypes)}.");
}

if (syntheticPath is not null)
{
    var synDir = dumpPicks ?? Path.Combine(artifactsDir, "eval", "synthetic");
    Directory.CreateDirectory(synDir);
    var synShelves = File.ReadAllLines(syntheticPath).Skip(1).Where(l => !string.IsNullOrWhiteSpace(l))
        .Select(line => { var c = line.Split('\t'); return (Id: c[0], Seeds: c[4].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => long.Parse(s, CultureInfo.InvariantCulture)).ToList()); }).ToList();
    Console.WriteLine($"synthetic: {synShelves.Count} public shelves from {syntheticPath}");
    List<long>? synPopular = null;
    foreach (var v in variants)
    {
        var rec = RecommenderFor(v.Graph, v.CoReadTuning, v.Recommender, v.Taste, v.Ease, v.EasePath, v.CommonPath ?? commonPathOverride);
        var sb = new StringBuilder("shelf_id\tpicks\n");
        var sw = Stopwatch.StartNew();
        foreach (var (shelfId, seeds) in synShelves)
        {
            List<long> ids;
            if (v.Baseline == "popular")
            {
                synPopular ??= Enumerable.Range(0, index.Count).Where(r => index.PopularityAt(r) > 0).OrderBy(r => index.PopularityAt(r)).Select(r => index.IdAt(r)).ToList();
                var seedSet = seeds.ToHashSet();
                ids = synPopular.Where(id => !seedSet.Contains(id)).Take(limit).ToList();
            }
            else
                ids = (await rec.GetSimilarAsync(seeds, seeds, limit, RecommendationFilters.None, obscurity: v.Obscurity, diversity: v.Diversity, weights: v.Weights, coGraph: v.CoGraph, coRead: v.CoRead, common: true, lanes: true)).Select(p => long.Parse(p.ProviderId, CultureInfo.InvariantCulture)).ToList();
            sb.Append(shelfId).Append('\t').AppendJoin(',', ids).Append('\n');
        }
        var outPath = Path.Combine(synDir, $"pages-{v.Name}.tsv");
        File.WriteAllText(outPath, sb.ToString());
        Console.WriteLine($"  {v.Name,-24} wrote {outPath} ({sw.Elapsed.TotalSeconds:F1}s)");
    }
    return 0;
}

var requests = panelPath is not null ? BuildPanelRequests() : requestsJsonlPath is not null ? BuildJsonlRequests() : mode == "library" ? BuildLibraryRequests() : BuildPairRequests();
if (requests.Count == 0) return Err("error: no scorable requests - nothing has enough labels.", 1);
Console.WriteLine($"requests : {requests.Count}");

if ((appParity || lossReport || normAuditEnabled) && variants.Any(v => v.Lanes > 0))
    return Err("error: --app-parity, --loss-report and --norm-audit use the engine's compact pool and cannot be combined with legacy harness `lanes=` overrides (use `lanes2=` instead).");

if (mode == "library" && panelPath is null)
{
    var graded = requests.Select(r => r.User).ToHashSet();
    foreach (var path in variants.Where(v => v.Recommender.CommonWeight > 0).Select(v => v.CommonPath ?? commonPathOverride).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
    {
        if (CommonTableLeak(path, graded, activeReserveParsed is not null && !allowLegacyUnreservedArtifacts ? activeReserveSpec : null, foldIndex, foldCount) is not { } problem) continue;
        if (commonUnchecked) { Console.WriteLine($"note     : --common-unchecked: {problem}"); continue; }
        return Err($"error: {problem}\n       Build it from readers outside the graded set, or pass --common-unchecked for a deliberate research run.");
    }
}
if (requestsJsonlPath is not null && variants.Any(v => v.ScoreWeights))
    return Err("error: score-weighted seeds (seedweights=score) are forbidden with --requests-jsonl because snapshot ratings can postdate the temporal cutoff.", stderr: true);

string? requestsJsonlSha256 = requestsJsonlPath is not null ? EvalEnv.Sha256(requestsJsonlPath) : null;
string? cachedIndexIdDigest = null, cachedIndexMetaDigest = null, cachedDumpSeriesDigest = null;
var requestDigest = RequestDigest.Of(requests, mode, labelKind, shelfStatus, split, foldCount == 0 ? "all" : $"{foldIndex}/{foldCount}", buildPages ? 0 : holdout, panelPath, activeReserveSpec, appParity, limit, pageSize);
var next = nextRead || (appParity && requestsJsonlPath is null) ? LoadNextData() : null;
Console.WriteLine();
Directory.CreateDirectory(Path.Combine(artifactsDir, "eval"));

var rows = new List<ResultRow>();
List<long>? popularOrder = null, recencyOrder = null;
Dictionary<long, DateOnly>? publishDates = null;
Dictionary<DateOnly, HashSet<long>> futureCensorCache = [];
var shelfWantQueue = new SortedDictionary<(long Shelf, long Candidate), List<long>>();

if (panelPath is not null)
{
    var judgements = Judgements.Load(Path.Combine(artifactsDir, "judgements.db"), rubric, ref judge);
    Console.WriteLine(judgements.Count == 0 ? "judge    : no judgements stored yet. This run only builds the judging queue.\n" : $"judge    : {judge}, rubric {rubric}, {judgements.Count} judged pairs\n");
    var judgedRows = new List<JudgedRow>();
    var queue = new SortedSet<(long Seed, long Candidate)>();
    foreach (var v in variants) judgedRows.Add(await ScoreJudged(v, judgements, queue));
    ReportJudged(judgedRows, queue);
    return 0;
}

var reserveRunId = reserveMode ? Guid.NewGuid().ToString("N") : null;
var reserveCompleted = false;
string? reserveError = null;
if (reserveMode) AppendReserveLookLog(reserveRunId!, "start", null);

try
{
    if (shelfJudged)
    {
        var judgements = Judgements.Load(Path.Combine(artifactsDir, "judgements.db"), rubric, ref judge);
        Console.WriteLine($"judge    : {judge ?? "none yet"}, rubric {rubric}, {judgements.Count} judged pairs\n");
        var shelfRows = new List<ShelfRow>();
        var shelfQueue = new SortedSet<(long Seed, long Candidate)>();
        foreach (var v in variants) shelfRows.Add(await ScoreShelf(v, judgements, shelfQueue));
        ReportShelf(shelfRows, shelfQueue);
        reserveCompleted = true;
        return 0;
    }
    foreach (var v in variants) rows.Add(await Score(v));
    Report();
    reserveCompleted = true;
    return 0;
}
catch (Exception ex) { reserveError = $"{ex.GetType().Name}: {ex.Message}"; throw; }
finally { if (reserveMode) AppendReserveLookLog(reserveRunId!, reserveCompleted ? "complete" : "aborted", reserveError); }

static ILogger<T> Quiet<T>() => new ConsoleLogger<T>(LogLevel.Error);

static bool TryParseEffectivePublishDate(string? raw, int? year, out DateOnly parsed)
{
    if (!string.IsNullOrWhiteSpace(raw))
    {
        var s = raw.Trim();
        if (s.Length >= 10 && s[4] == '-' && s[7] == '-' && DateOnly.TryParseExact(s.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d10) && d10.Year is >= 1900 and <= 2100) { parsed = d10; return true; }
        if (s.Length == 7 && s[4] == '-' && int.TryParse(s.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var y7) && int.TryParse(s.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var m7) && y7 is >= 1900 and <= 2100 && m7 is >= 1 and <= 12) { parsed = new(y7, m7, 1); return true; }
        if (s.Length == 4 && int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var y4) && y4 is >= 1900 and <= 2100) { parsed = new(y4, 1, 1); return true; }
    }
    if (year is >= 1900 and <= 2100) { parsed = new(year.Value, 1, 1); return true; }
    parsed = default;
    return false;
}

Dictionary<long, DateOnly> LoadPublishDates()
{
    if (publishDates is not null) return publishDates;
    publishDates = new Dictionary<long, DateOnly>(index.Count);
    using var conn = Db.OpenReadOnly(dumpPath);
    var hasPubStart = Db.HasColumn(conn, "series", "published_start_date");
    if (!hasPubStart && requestsJsonlPath is not null)
        throw new InvalidOperationException($"dump {dumpPath} is missing required column series.published_start_date for temporal evaluation.");
    using var cmd = conn.CreateCommand();
    cmd.CommandText = hasPubStart ? "SELECT id, published_start_date, year FROM series WHERE state = 'active' AND type != 'novel'" : "SELECT id, NULL, year FROM series WHERE state = 'active' AND type != 'novel'";
    using var r = cmd.ExecuteReader();
    while (r.Read())
    {
        var id = r.GetInt64(0);
        if (!index.TryGetRow(id, out _)) continue;
        if (TryParseEffectivePublishDate(r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetInt32(2), out var d)) publishDates[id] = d;
    }
    return publishDates;
}

static string Sha256Utf8(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

string IndexIdDigest() => cachedIndexIdDigest ??= Sha256Utf8(string.Concat(Enumerable.Range(0, index.Count).Select(index.IdAt).Order().Select(id => $"{id}\n")));

string IndexMetaDigest()
{
    if (cachedIndexMetaDigest is not null) return cachedIndexMetaDigest;
    var sb = new StringBuilder(index.Count * 32);
    foreach (var (id, row) in Enumerable.Range(0, index.Count).Select(r => (Id: index.IdAt(r), Row: r)).OrderBy(x => x.Id))
        sb.Append(id).Append('\t').Append(index.FranchiseAt(row)).Append('\t').Append(index.TypeAt(row)).Append('\t')
            .AppendJoin(',', index.AuthorsAt(row).ToArray()).Append('\t').AppendJoin(',', index.ArtistsAt(row).ToArray()).Append('\t').Append(index.PopularityAt(row)).Append('\n');
    return cachedIndexMetaDigest = Sha256Utf8(sb.ToString());
}

string DumpSeriesDigest()
{
    if (cachedDumpSeriesDigest is not null) return cachedDumpSeriesDigest;
    var dates = LoadPublishDates();
    var sb = new StringBuilder(dates.Count * 18);
    foreach (var kv in dates.OrderBy(k => k.Key)) sb.Append(kv.Key).Append('\t').Append(kv.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('\n');
    return cachedDumpSeriesDigest = Sha256Utf8(sb.ToString());
}

HashSet<long>? FutureCensorSet(DateOnly? maxPublishDate)
{
    if (maxPublishDate is not { } ceiling) return null;
    if (futureCensorCache.TryGetValue(ceiling, out var cached)) return cached;
    return futureCensorCache[ceiling] = LoadPublishDates().Where(kv => kv.Value > ceiling).Select(kv => kv.Key).ToHashSet();
}

void AppendReserveLookLog(string runId, string phase, string? error)
{
    static JsonObject ArtifactFp(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return new() { ["present"] = false };
        var fi = new FileInfo(path);
        var folds = Db.ReadTrainingFolds(path);
        return new()
        {
            ["present"] = true, ["path"] = Path.GetFullPath(path), ["reserveSpec"] = Db.ReadReserveSpec(path),
            ["trainingFold"] = folds is { Count: > 0 } ? string.Join(',', folds.Order()) : "all",
            ["sizeBytes"] = fi.Length, ["lastWriteUtc"] = fi.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture),
        };
    }

    var logPath = Path.Combine(artifactsDir, "eval", "reserve-looks.jsonl");
    var entry = new JsonObject
    {
        ["runId"] = runId, ["phase"] = phase, ["timestampUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        ["reserveSpec"] = reserveSpec, ["mode"] = mode, ["shelfJudged"] = shelfJudged, ["shelfStatus"] = shelfStatus,
        ["requests"] = requests.Count, ["appParity"] = appParity, ["requestDigest"] = requestDigest.Digest,
        ["variants"] = new JsonArray(variants.Select(v => (JsonNode?)v.Name).ToArray()),
        ["variantSpecs"] = new JsonArray(variantArgs.Select(a => (JsonNode?)a).ToArray()),
        ["artifacts"] = new JsonObject
        {
            ["taste"] = ArtifactFp(tastePath), ["feel"] = ArtifactFp(feelPath), ["coread"] = ArtifactFp(coReadPath),
            ["ease"] = ArtifactFp(easePathOverride ?? Path.Combine(configDir, "ease-table.db")), ["common"] = ArtifactFp(commonPathOverride),
            ["variantEase"] = new JsonArray(variants.Select(v => v.EasePath).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Select(p => (JsonNode?)ArtifactFp(p)).ToArray()),
            ["variantCommon"] = new JsonArray(variants.Select(v => v.CommonPath).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Select(p => (JsonNode?)ArtifactFp(p)).ToArray()),
        },
    };
    if (error is not null) entry["error"] = error;
    File.AppendAllText(logPath, entry.ToJsonString() + "\n");
    Console.WriteLine($"reserve  : logged look ({phase}, run {runId[..8]}) to {logPath}");
}

bool InSplit(long id) => split switch
{
    "reserve" => reserveParsed is { } r && UserReserve.IsReserved(id, r.Salt, r.Bps),
    "confirm" => (excludeReserveParsed is not { } er || !UserReserve.IsReserved(id, er.Salt, er.Bps)) && UserFold.Of(id, 5) == 4,
    "dev" => (excludeReserveParsed is not { } er || !UserReserve.IsReserved(id, er.Salt, er.Bps)) && UserFold.Of(id, 5) != 4,
    _ => excludeReserveParsed is not { } er || !UserReserve.IsReserved(id, er.Salt, er.Bps),
};

string ShelfStatusList() => string.Join(",", shelfStatus.Split(',').Select(s => $"'{s}'"));

List<Request> BuildPairRequests()
{
    var labels = new Dictionary<long, List<(long Id, double Gain)>>();
    using (var conn = Db.OpenReadOnly(labelPath))
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = labelKind switch
        {
            "reco" => "SELECT a_id, b_id, anilist_votes + mal_votes FROM pair",
            "mu" => "SELECT a_id, b_id, category_weight FROM pair WHERE category_weight > 0",
            "mu-human" => "SELECT a_id, b_id, human_weight FROM pair WHERE human_weight > 0",
            _ => "SELECT a_id, b_id, strength FROM pair",
        };
        cmd.CommandTimeout = 600;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            long a = r.GetInt64(0), b = r.GetInt64(1);
            var gain = r.GetDouble(2);
            if (gain <= 0) continue;
            void Add(long from, long to) { if (index.TryGetRow(to, out _)) { if (!labels.TryGetValue(from, out var l)) labels[from] = l = []; l.Add((to, gain)); } }
            Add(a, b); Add(b, a);
        }
    }
    var labelled = labels.Where(kv => kv.Value.Count >= minLabels && index.TryGetRow(kv.Key, out _)).Select(kv => kv.Key).Order().ToList();
    var eligible = labelled.Where(InSplit).ToList();
    Console.WriteLine($"labels   : {labelKind}, {labelled.Count} seeds with >= {minLabels} in-index neighbours{(split == "all" ? "" : $", {eligible.Count} in the {split} split")}");

    var shuffled = eligible.OrderBy(_ => rng.Next()).ToList();
    var built = new List<Request>();
    for (var i = 0; i + seedsPerRequest <= shuffled.Count && built.Count < requestCount; i += seedsPerRequest)
    {
        var seeds = shuffled.GetRange(i, seedsPerRequest);
        var positives = new Dictionary<long, double>();
        foreach (var seed in seeds)
            foreach (var (id, gain) in labels[seed])
                if (!seeds.Contains(id)) positives[id] = Math.Max(positives.GetValueOrDefault(id), gain);
        if (positives.Count > 0) built.Add(new(seeds, null, positives));
    }
    return built;
}

List<Request> BuildPanelRequests()
{
    var lines = File.ReadAllLines(panelPath!);
    var header = lines[0].Split('\t');
    int idCol = Array.IndexOf(header, "id"), setCol = Array.IndexOf(header, "set");
    if (idCol < 0 || setCol < 0) throw new InvalidOperationException("The panel file needs 'id' and 'set' columns in its header row.");
    var built = new List<Request>();
    var missing = 0;
    foreach (var line in lines.Skip(1))
    {
        var cells = line.Split('\t');
        if (cells.Length <= Math.Max(idCol, setCol) || (panelSet != "all" && cells[setCol] != panelSet)) continue;
        var id = long.Parse(cells[idCol], CultureInfo.InvariantCulture);
        if (!index.TryGetRow(id, out _)) { missing++; continue; }
        built.Add(new([id], null, []));
    }
    Console.WriteLine($"panel    : {built.Count} seeds{(missing > 0 ? $", {missing} not in this index and skipped" : "")}");
    return built;
}

List<Request> BuildLibraryRequests()
{
    var mapClock = Stopwatch.StartNew();
    var crossRef = Db.CrossReferenceAniList(dumpPath);
    Console.WriteLine($"cross-ref: {crossRef.Count} AniList ids map to MangaBaka series ({mapClock.Elapsed.TotalSeconds:F0}s)");

    var byUser = new Dictionary<int, List<(long Id, int Score)>>();
    using (var conn = Db.OpenReadOnly(workPath))
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = $"SELECT user_id, media_id, score FROM user_entry WHERE status IN ({ShelfStatusList()})";
        cmd.CommandTimeout = 600;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (!crossRef.TryGetValue(r.GetInt64(1), out var mb) || !index.TryGetRow(mb, out _)) continue;
            var user = (int)r.GetInt64(0);
            if (foldCount > 0 && UserFold.Of(user, foldCount) != foldIndex) continue;
            if (!byUser.TryGetValue(user, out var list)) byUser[user] = list = [];
            list.Add((mb, r.GetInt32(2)));
        }
    }
    var listed = byUser.Where(kv => kv.Value.Count >= minLibrary).ToList();
    var usable = listed.Where(kv => InSplit(kv.Key)).ToList();
    Console.WriteLine($"libraries: {listed.Count} of {byUser.Count} reading lists have >= {minLibrary} in-index {shelfStatus.ToLowerInvariant()} titles{(split == "all" ? "" : $", {usable.Count} in the {split} split")}");

    var built = new List<Request>();
    int unscored = 0, unusable = 0;
    foreach (var (readerId, entries) in usable.OrderBy(_ => rng.Next()))
    {
        if (built.Count >= requestCount) break;
        var shuffled = entries.GroupBy(e => e.Id).Select(g => (Id: g.Key, Score: g.Max(e => e.Score))).OrderBy(_ => rng.Next()).ToList();
        var heldOut = buildPages ? 0 : Math.Max(1, (int)Math.Round(shuffled.Count * holdout));
        if (shuffled.Count - heldOut < 2) continue;
        var seedEntries = shuffled.Skip(heldOut).Take(maxLibrary).ToList();
        var heldOutEntries = shuffled.Take(heldOut).ToList();
        var scoredEntries = shuffled.Where(e => e.Score > 0).ToList();
        var readerMean = scoredEntries.Count >= MinScoredForMean ? scoredEntries.Average(e => e.Score) : double.NaN;
        bool Disliked((long Id, int Score) e) => negatives && !double.IsNaN(readerMean) && e.Score > 0 && e.Score <= readerMean - 15.0;
        if (negatives && double.IsNaN(readerMean)) { unscored++; continue; }
        var positives = heldOutEntries.Where(e => !Disliked(e)).ToDictionary(e => e.Id, _ => 1.0);
        var heldOutNeg = heldOutEntries.Where(Disliked).Select(e => e.Id).ToList();
        if (negatives && (positives.Count == 0 || heldOutNeg.Count == 0)) { unusable++; continue; }
        var seeds = seedEntries.Where(e => !Disliked(e)).ToList();
        var avoid = seedEntries.Where(Disliked).ToDictionary(e => e.Id, e => AvoidStrength(readerMean - e.Score));
        var scores = seeds.Where(e => e.Score > 0).ToDictionary(e => e.Id, e => e.Score / 50.0);
        built.Add(new(seeds.Select(e => e.Id).ToList(), scores.Count > 0 ? scores : null, positives, avoid.Count > 0 ? avoid : null, heldOutNeg, readerId) { Shelf = shuffled.Select(e => e.Id).ToList() });
    }
    if (dumpPicks is not null) AttachOtherStatuses(built, crossRef);
    if (negatives)
        Console.WriteLine($"negatives: {built.Count} readers graded, {unscored} skipped for fewer than {MinScoredForMean} scored entries, {unusable} for holding out only one of the two halves\n           mean avoided seeds {built.Average(r => r.Avoid?.Count ?? 0):F1}, mean held-out negatives {built.Average(r => r.Negatives!.Count):F1}");
    return built;
}

List<Request> BuildJsonlRequests()
{
    if (mode != "library") throw new InvalidOperationException("--requests-jsonl is only supported in `library` mode.");
    var built = new List<Request>();
    var lineNo = 0;
    foreach (var rawLine in File.ReadLines(requestsJsonlPath!))
    {
        lineNo++;
        if (string.IsNullOrWhiteSpace(rawLine)) continue;
        using var doc = JsonDocument.Parse(rawLine);
        var root = doc.RootElement;
        var user = root.GetProperty("user").GetInt32();
        if (activeReserveParsed is { } res)
        {
            var isRes = UserReserve.IsReserved(user, res.Salt, res.Bps);
            if (reserveMode && !isRes) throw new InvalidOperationException($"requests-jsonl line {lineNo}: user {user} is not in reserve '{activeReserveSpec}'.");
            if (!reserveMode && isRes) throw new InvalidOperationException($"requests-jsonl line {lineNo}: user {user} belongs to excluded reserve '{activeReserveSpec}'.");
        }
        if (foldCount > 0 && UserFold.Of(user, foldCount) != foldIndex) throw new InvalidOperationException($"requests-jsonl line {lineNo}: user {user} is not in fold {foldIndex}/{foldCount}.");
        var seeds = new List<long>();
        foreach (var el in root.GetProperty("seeds").EnumerateArray())
        {
            var id = el.GetInt64();
            if (!index.TryGetRow(id, out _)) throw new InvalidOperationException($"requests-jsonl line {lineNo}: seed {id} is not present in the loaded vector index.");
            seeds.Add(id);
        }
        if (seeds.Count == 0) throw new InvalidOperationException($"requests-jsonl line {lineNo}: user {user} has an empty seed list.");
        Dictionary<long, double>? scores = null;
        if (root.TryGetProperty("scores", out var scoresEl) && scoresEl.ValueKind == JsonValueKind.Object)
        {
            scores = new();
            foreach (var prop in scoresEl.EnumerateObject())
                if (long.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sid) && index.TryGetRow(sid, out _)) scores[sid] = prop.Value.GetDouble();
            if (scores.Count == 0) scores = null;
        }
        var positives = new Dictionary<long, double>();
        if (root.TryGetProperty("positives", out var posEl) && posEl.ValueKind == JsonValueKind.Array)
            foreach (var el in posEl.EnumerateArray()) { var id = el.GetInt64(); if (index.TryGetRow(id, out _)) positives[id] = 1.0; }
        var explicitExclude = new HashSet<long>(seeds);
        if (root.TryGetProperty("exclude", out var excEl) && excEl.ValueKind == JsonValueKind.Array)
            foreach (var el in excEl.EnumerateArray()) explicitExclude.Add(el.GetInt64());
        if (!root.TryGetProperty("max_publish_date", out var maxDateEl) || maxDateEl.ValueKind != JsonValueKind.String
            || maxDateEl.GetString() is not { } maxDateRaw
            || !DateOnly.TryParseExact(maxDateRaw.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var maxPublishDate)
            || maxPublishDate.Year is < 1900 or > 2100)
            throw new InvalidOperationException($"requests-jsonl line {lineNo}: missing or invalid ISO YYYY-MM-DD max_publish_date.");
        built.Add(new(seeds, scores, positives, null, null, user) { Shelf = seeds, ExplicitExclude = explicitExclude, MaxPublishDate = maxPublishDate });
    }
    Console.WriteLine($"jsonl    : {built.Count} temporal requests from {requestsJsonlPath} ({built.Select(r => r.MaxPublishDate).Where(d => d is not null).Distinct().Count()} distinct publish-date cutoffs)");
    return built;
}

void AttachOtherStatuses(List<Request> built, Dictionary<long, long> crossRef)
{
    using var conn = Db.OpenReadOnly(workPath);
    using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT media_id, status FROM user_entry WHERE user_id = $user AND status NOT IN ({ShelfStatusList()})";
    var up = cmd.Parameters.Add("$user", SqliteType.Integer);
    foreach (var req in built)
    {
        var listed = new Dictionary<long, char>();
        up.Value = req.User;
        using var r = cmd.ExecuteReader();
        while (r.Read())
            if (crossRef.TryGetValue(r.GetInt64(0), out var id))
                listed[id] = r.GetString(1) switch { "CURRENT" or "REPEATING" => 'C', "COMPLETED" => 'F', "PLANNING" => 'P', "DROPPED" => 'D', _ => 'H' };
        req.Listed = listed;
    }
}

async Task<ResultRow> Score(Variant variant)
{
    bool coGraph = variant.CoGraph && !forbidGraph, coRead = variant.CoRead && !forbidCoRead;
    var tasteTuning = forbidTaste ? variant.Taste with { Weight = 0 } : variant.Taste;
    var easeTuning = forbidTaste ? variant.Ease with { Weight = 0 } : variant.Ease;
    var recoTuning = forbidFeel ? variant.Recommender with { UseFeelVectors = false } : variant.Recommender;
    var recommender = RecommenderFor(variant.Graph, variant.CoReadTuning, recoTuning, tasteTuning, easeTuning, variant.EasePath, variant.CommonPath ?? commonPathOverride);
    var demote = await AiredDemotion(variant);

    var dumping = dumpFeatures is not null && ReferenceEquals(variant, variants[0]) ? new StringBuilder("request,label,semantic,genre,tag,author,quality,graph,coread,taste,distinct,avoid,ease,avoidtag,pop\n") : null;
    using var poolDump = dumpPool is not null && ReferenceEquals(variant, variants[0]) ? new PoolDump(dumpPool) : null;
    var pickRows = dumpPicks is null ? null : new StringBuilder();

    int n = requests.Count;
    double[] reciprocal = new double[n], r10 = new double[n], r20 = new double[n], r40 = new double[n], ndcg = new double[n];
    double[] named = new double[n], fans = new double[n], negativeHit = new double[n], top1k = new double[n], excess = new double[n];
    var pickSets = new List<HashSet<long>>(n);
    var targetRecall = Enumerable.Range(0, TargetBounds.Length).Select(_ => new double[n]).ToArray();
    var popularity = new List<double>();
    var feelRows = new List<FeelRow>();
    var hits = 0;
    var clock = Stopwatch.StartNew();
    var nextScorer = next is null ? null : new NextScorer(next, index, requests, limit, pageSize);
    var lossFunnel = lossReport || (appParity && nextRead) ? new LossFunnel(limit, pageSize) : null;
    var normAudit = normAuditEnabled && variant.Baseline is null ? new ChannelNormAudit() : null;
    var evalFilters = filterTypes is { Count: > 0 } ? new RecommendationFilters(Types: filterTypes) : RecommendationFilters.None;
    long preExcludedTotal = 0, editionRemovedTotal = 0, spreadMovedTotal = 0, shortageCount = 0;

    for (var i = 0; i < n; i++)
    {
        var request = requests[i];
        var seedWeights = variant.ScoreWeights ? request.Scores : null;
        IReadOnlyCollection<long> ownedExcludeIds;
        if (request.ExplicitExclude is not null) { ownedExcludeIds = request.ExplicitExclude; preExcludedTotal += Math.Max(0, ownedExcludeIds.Count - request.Seeds.Count); }
        else if (buildPages) ownedExcludeIds = request.Shelf ?? request.Seeds;
        else if (appParity && next is not null && next.Lists.TryGetValue(request.User, out var rl))
        {
            var exc = new HashSet<long>(request.Seeds);
            foreach (var id in rl.Finished.Concat(rl.Reading).Concat(rl.Paused)) if (!request.Positives.ContainsKey(id)) exc.Add(id);
            preExcludedTotal += Math.Max(0, exc.Count - request.Seeds.Count);
            ownedExcludeIds = exc;
        }
        else ownedExcludeIds = request.Seeds;

        IReadOnlyCollection<long> excludeIds = ownedExcludeIds;
        if (FutureCensorSet(request.MaxPublishDate) is { Count: > 0 } futureIds) { var comb = new HashSet<long>(ownedExcludeIds); comb.UnionWith(futureIds); excludeIds = comb; }

        var features = dumping is null && poolDump is null ? null : new List<EmbeddingMath.CandidateFeatures>();
        List<long> ids;
        RecommendationFunnelTrace? trace = lossFunnel is not null && variant.Baseline is null ? new() : null;
        HashSet<long>? removedEditions = null;
        List<long>? preSpreadIds = null;

        if (variant.Baseline is { } baseline)
            ids = BaselinePicks(baseline, request, i, (appParity || request.ExplicitExclude is not null || request.MaxPublishDate is not null) ? excludeIds : null);
        else if (appParity || trace is not null || normAudit is not null)
        {
            int calLimit = appParity ? 200 : limit, poolDepth = appParity ? 1000 : limit;
            var compact = (trace is not null || normAudit is not null)
                ? await recommender.GetSimilarPoolWithTraceAsync(request.Seeds, excludeIds, calLimit, poolDepth, trace, evalFilters, obscurity: variant.Obscurity, seedWeights: seedWeights, avoidWeights: request.Avoid, diversity: variant.Diversity, weights: variant.Weights, coGraph: coGraph, coRead: coRead, features: features, demote: demote, common: true, lanes: variant.Lanes <= 0, stampFranchises: true, normAudit: normAudit)
                : await recommender.GetSimilarPoolAsync(request.Seeds, excludeIds, calLimit, poolDepth, evalFilters, obscurity: variant.Obscurity, seedWeights: seedWeights, avoidWeights: request.Avoid, diversity: variant.Diversity, weights: variant.Weights, coGraph: coGraph, coRead: coRead, features: features, demote: demote, common: true, lanes: variant.Lanes <= 0, stampFranchises: true);
            IReadOnlyList<RankedRecommendationPick> compactPicks = compact.Picks;
            if (appParity && compactPicks.Count > 0)
            {
                var editions = await dumpStore.GetOwnedEditionIdsAsync(ownedExcludeIds, compactPicks.Select(p => p.SeriesId).ToList());
                if (editions.Count > 0) { removedEditions = [.. editions]; editionRemovedTotal += editions.Count; compactPicks = compactPicks.Where(p => !editions.Contains(p.SeriesId)).ToList(); }
                preSpreadIds = compactPicks.Take(limit).Select(p => p.SeriesId).ToList();
                compactPicks = SpreadCompact(compactPicks);
                var postTop = compactPicks.Take(limit).Select(p => p.SeriesId).ToList();
                for (var idx = 0; idx < Math.Min(preSpreadIds.Count, postTop.Count); idx++) if (preSpreadIds[idx] != postTop[idx]) spreadMovedTotal++;
            }
            var topCompact = compactPicks.Take(limit).ToList();
            ids = topCompact.Select(p => p.SeriesId).ToList();
            if (ids.Count < limit) shortageCount++;
            poolDump?.WriteCompact(i, request, seedWeights, features!, topCompact, RankOf);
            named[i] = topCompact.Count == 0 ? 0 : (double)topCompact.Count(p => p.PrimaryFeelSeedId is not null) / topCompact.Count;
            fans[i] = topCompact.Count == 0 ? 0 : (double)topCompact.Count(p => p.PrimaryCoReadSeedId is not null && p.PrimaryFeelSeedId is null && !p.AuthorMatch) / topCompact.Count;
        }
        else
        {
            var picks = await recommender.GetSimilarAsync(request.Seeds, excludeIds, limit, evalFilters, obscurity: variant.Obscurity, seedWeights: seedWeights, avoidWeights: request.Avoid, diversity: variant.Diversity, weights: variant.Weights, coGraph: coGraph, coRead: coRead, features: features, demote: demote, common: true, lanes: variant.Lanes <= 0);
            if (variant.Lanes > 0)
                picks = await LanePicks(picks, request.Seeds, excludeIds as IReadOnlyList<long> ?? excludeIds.ToList(), seedWeights, request.Avoid, variant, recommender, coGraph, coRead, demote, evalFilters);
            poolDump?.Write(i, request, seedWeights, features!, picks, RankOf);
            ids = picks.Select(p => long.Parse(p.ProviderId, CultureInfo.InvariantCulture)).ToList();
            named[i] = picks.Count == 0 ? 0 : (double)picks.Count(p => p.BecauseOfTitle is not null) / picks.Count;
            fans[i] = picks.Count == 0 ? 0 : (double)picks.Count(p => p.CoReadWithTitle is not null && p.BecauseOfTitle is null && !p.AuthorMatch) / picks.Count;
        }

        if (lossFunnel is not null && trace is not null) lossFunnel.Record(request.Positives.Keys, trace, removedEditions, preSpreadIds, ids);
        if (dumping is not null && features is not null)
            foreach (var f in features)
                dumping.Append(i).Append(',').Append(request.Positives.ContainsKey(f.Id) ? 1 : 0).Append(',')
                    .AppendJoin(',', new[] { f.Semantic, f.Genre, f.Tag, f.Author, f.Quality, f.Graph, f.CoRead, f.Taste, f.Distinct, f.Avoid, f.Ease, f.AvoidTag, f.Percentile }.Select(RankMetrics.Csv)).Append('\n');

        pickRows?.Append(i).Append(';').AppendJoin(',', ids).Append(';').AppendJoin(',', request.Positives.Keys).Append(';')
            .AppendJoin(',', request.Seeds).Append(';').AppendJoin(',', (request.Listed ?? []).Select(kv => $"{kv.Key}{kv.Value}")).Append(';').AppendJoin(',', request.Shelf ?? request.Seeds).AppendLine();

        negativeHit[i] = request.Negatives is { Count: > 0 } wanted ? (double)ids.Take(limit).Count(wanted.Contains) / wanted.Count : 0;
        r10[i] = RankMetrics.RecallAt(ids, request.Positives, 10);
        r20[i] = RankMetrics.RecallAt(ids, request.Positives, 20);
        r40[i] = RankMetrics.RecallAt(ids, request.Positives, limit);
        ndcg[i] = RankMetrics.Ndcg(ids, request.Positives, limit);
        var first = ids.FindIndex(request.Positives.ContainsKey);
        reciprocal[i] = first >= 0 ? 1.0 / (first + 1) : 0;
        if (first >= 0) hits++;
        if (MedianPopularity(ids) is { } med) popularity.Add(med);
        top1k[i] = ids.Count == 0 ? 0 : (double)ids.Count(id => RankOf(id) is > 0 and <= 1000) / ids.Count;
        excess[i] = top1k[i] - ((double)request.Seeds.Count(id => RankOf(id) is > 0 and <= 1000) / request.Seeds.Count);
        pickSets.Add([.. ids]);

        for (var t = 0; t < TargetBounds.Length; t++)
        {
            long lo = t == 0 ? 0 : TargetBounds[t - 1], hi = TargetBounds[t];
            var inBand = request.Positives.Keys.Where(id => RankOf(id) is var r && r > lo && r <= hi).ToHashSet();
            targetRecall[t][i] = inBand.Count == 0 ? double.NaN : (double)ids.Take(limit).Count(inBand.Contains) / Math.Min(limit, inBand.Count);
        }
        if (feelIndex is not null) feelRows.Add(feelIndex.Measure(request.Seeds, ids));
        nextScorer?.Measure(i, request, ids);
        if (i % 20 == 0 || i == n - 1) Console.Write($"\r  {variant.Name}: {i + 1}/{n}, {clock.Elapsed.TotalSeconds:F0}s   ");
    }

    Console.Write("\r".PadRight(72) + "\r");
    nextScorer?.Finish();

    var series = csvMetric switch { "ndcg" => ndcg, "r40" => r40, "neg" => negativeHit, _ => reciprocal };
    var keys = RequestKeys.Of(requests);
    WriteSeriesCsv(Path.Combine(artifactsDir, "eval", $"rr-{variant.Name}-{csvSuffix}.csv"), keys, series, skipNaN: false);

    var variantRunId = Guid.NewGuid().ToString("N");
    if (nextScorer is not null)
    {
        foreach (var m in NextScorer.Metrics)
            WriteSeriesCsv(Path.Combine(artifactsDir, "eval", $"rr-{variant.Name}-next-{m}.csv"), keys, nextScorer.Columns[m], skipNaN: true);
        File.WriteAllText(Path.Combine(artifactsDir, "eval", $"rr-{variant.Name}-next.requests.json"), requestDigest.Json(variantRunId));
        var freq = new StringBuilder("id\tpages\treaders\n");
        foreach (var (id, pages) in nextScorer.PageFrequency().OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key))
            freq.Append(id).Append('\t').Append(pages).Append('\t').Append(n).Append('\n');
        File.WriteAllText(Path.Combine(artifactsDir, "eval", $"next-pages-{variant.Name}.tsv"), freq.ToString());
    }
    if (negatives) WriteSeriesCsv(Path.Combine(artifactsDir, "eval", $"rr-{variant.Name}-library-neg.csv"), keys, negativeHit, skipNaN: false);
    if (appParity && variant.Baseline is null)
        Console.WriteLine($"  parity   : {variant.Name}: pre-excl {preExcludedTotal / (double)n:F1}/req, editions -{editionRemovedTotal / (double)n:F2}/req, spread-moved {spreadMovedTotal / (double)n:F2}/req, shortages {shortageCount}/{n}");
    if (lossFunnel is not null && lossFunnel.TotalTargets > 0)
    {
        File.WriteAllText(Path.Combine(artifactsDir, "eval", $"loss-report-{variant.Name}.json"), lossFunnel.ToJson(variant.Name));
        lossFunnel.PrintSummary(variant.Name);
    }
    if (normAudit is not null) WriteNormAudit(variant, normAudit);
    if (pickRows is not null) WritePickDump(variant, variantRunId, pickRows);
    if (dumping is not null) { File.WriteAllText(dumpFeatures!, dumping.ToString()); Console.WriteLine($"  features written to {dumpFeatures}"); }

    return new(variant.Name, r10, r20, r40, ndcg, reciprocal, named, negativeHit, targetRecall, top1k.Average(),
        (double)hits / n, popularity.Count == 0 ? double.NaN : Median(popularity), clock.Elapsed.TotalMilliseconds / Math.Max(1, n),
        feelRows.Count == 0 ? null : new FeelRow(MeanDefined(feelRows, f => f.Demographic), MeanDefined(feelRows, f => f.Format), MeanDefined(feelRows, f => f.Publisher), MeanDefined(feelRows, f => f.Era), MeanDefined(feelRows, f => f.TagTree), MeanDefined(feelRows, f => f.Franchise)),
        fans, excess.Average(), Overlap(pickSets), nextScorer);
}

static void WriteSeriesCsv(string path, long[] keys, double[] values, bool skipNaN)
{
    var sb = new StringBuilder();
    for (var i = 0; i < values.Length; i++)
        if (!skipNaN || !double.IsNaN(values[i])) sb.Append(keys[i]).Append(',').Append(RankMetrics.Csv(values[i])).Append('\n');
    File.WriteAllText(path, sb.ToString());
}

void WriteNormAudit(Variant variant, ChannelNormAudit normAudit)
{
    var auditPath = normAuditOut ?? Path.Combine(artifactsDir, "eval", $"norm-audit-{variant.Name}.json");
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(auditPath))!);
    var fType = filterTypes is { Count: > 0 } ? string.Join(",", filterTypes) : "none";
    var channels = new JsonObject();
    Console.WriteLine($"  norm-audit ({variant.Name}, filter={fType}):");
    foreach (var ch in new[] { normAudit.Ease, normAudit.CoRead, normAudit.Graph })
    {
        var act = Math.Max(1, ch.ActiveRequests);
        var ratios = ch.IneligibleMaxRatios.Order().ToList();
        double Pct(double q) => ratios.Count == 0 ? 1.0 : ratios[Math.Clamp((int)((ratios.Count - 1) * q), 0, ratios.Count - 1)];
        var meanRatio = ratios.Count == 0 ? 1.0 : ratios.Average();
        Console.WriteLine($"    {ch.Name,-6} : active={ch.ActiveRequests,4}  maxInelig={ch.MaxIneligibleRequests,4} ({100.0 * ch.MaxIneligibleRequests / act,5:F1}%; excl={ch.MaxExcludedRequests}, filt={ch.MaxFilteredRequests}, unidx={ch.MaxUnindexedRequests})  ratio[p10/p50/mean]={Pct(0.10):F2}/{Pct(0.50):F2}/{meanRatio:F2}  injChanged={ch.InjectedChangedRequests}/{ch.ActiveRequests} ({100.0 * ch.InjectedChangedRequests / act:F1}%)  baseInj={ch.BaselineInjectedTotal / (double)act:F2}/req  eligInj={ch.EligibleNormInjectedTotal / (double)act:F2}/req  +{ch.InjectedAddedTotal / (double)act:F2}/-{ch.InjectedRemovedTotal / (double)act:F2}");
        channels[ch.Name] = new JsonObject
        {
            ["activeRequests"] = ch.ActiveRequests, ["eligiblePositiveRequests"] = ch.EligiblePositiveRequests,
            ["maxIneligibleRequests"] = ch.MaxIneligibleRequests, ["maxIneligiblePct"] = Math.Round(100.0 * ch.MaxIneligibleRequests / act, 2),
            ["maxExcludedRequests"] = ch.MaxExcludedRequests, ["maxFilteredRequests"] = ch.MaxFilteredRequests, ["maxUnindexedRequests"] = ch.MaxUnindexedRequests,
            ["ineligibleRatioP10"] = Math.Round(Pct(0.10), 4), ["ineligibleRatioP25"] = Math.Round(Pct(0.25), 4), ["ineligibleRatioP50"] = Math.Round(Pct(0.50), 4), ["ineligibleRatioMean"] = Math.Round(meanRatio, 4),
            ["injectedChangedRequests"] = ch.InjectedChangedRequests, ["injectedChangedPct"] = Math.Round(100.0 * ch.InjectedChangedRequests / act, 2),
            ["baselineInjectedTotal"] = ch.BaselineInjectedTotal, ["eligibleNormInjectedTotal"] = ch.EligibleNormInjectedTotal, ["injectedAddedTotal"] = ch.InjectedAddedTotal, ["injectedRemovedTotal"] = ch.InjectedRemovedTotal,
        };
    }
    var auditJson = new JsonObject { ["variant"] = variant.Name, ["mode"] = mode, ["shelfStatus"] = shelfStatus, ["split"] = split, ["appParity"] = appParity, ["requests"] = requests.Count, ["filterTypes"] = fType, ["channels"] = channels };
    File.WriteAllText(auditPath, auditJson.ToJsonString(EvalEnv.IndentedJson) + "\n");
}

void WritePickDump(Variant variant, string variantRunId, StringBuilder pickRows)
{
    Directory.CreateDirectory(dumpPicks!);
    var picksBytes = Encoding.UTF8.GetBytes(pickRows.ToString());
    File.WriteAllBytes(Path.Combine(dumpPicks!, $"picks-{variant.Name}-{csvSuffix}.tsv"), picksBytes);
    string Folds(string? p) => p is null || !File.Exists(p) ? "absent" : Db.ReadTrainingFolds(p) is { Count: > 0 } f ? string.Join(',', f.Order()) : "all";
    string Res(string? p) => p is null || !File.Exists(p) ? "absent" : Db.ReadReserveSpec(p);
    var activeCommon = variant.Recommender.CommonWeight > 0 ? (variant.CommonPath ?? commonPathOverride) : null;
    var about = new JsonObject
    {
        ["variant"] = variant.Name, ["runId"] = variantRunId, ["readers"] = requests.Count, ["limit"] = limit, ["pageSize"] = pageSize,
        ["foldUsers"] = foldCount == 0 ? "all" : $"{foldIndex}/{foldCount}", ["reserveSpec"] = activeReserveSpec,
        ["legacyUnreservedArtifacts"] = allowLegacyUnreservedArtifacts, ["commonUnchecked"] = commonUnchecked, ["appParity"] = appParity,
        ["split"] = split, ["shelfStatus"] = shelfStatus, ["buildPages"] = buildPages, ["holdout"] = buildPages ? 0 : holdout, ["shelfExcluded"] = buildPages,
        ["requestDigest"] = requestDigest.Digest, ["picksTsvSha256"] = Convert.ToHexString(SHA256.HashData(picksBytes)).ToLowerInvariant(),
        ["requestsJsonlSha256"] = requestsJsonlSha256, ["indexCount"] = index.Count, ["indexIdDigest"] = IndexIdDigest(),
        ["indexMetaDigest"] = requestsJsonlPath is not null ? IndexMetaDigest() : null, ["dumpSeriesDigest"] = requestsJsonlPath is not null ? DumpSeriesDigest() : null,
        ["readerIds"] = mode == "library" && panelPath is null ? new JsonArray(requests.Select(r => (JsonNode?)r.User).ToArray()) : null,
        ["artifactFolds"] = new JsonObject { ["taste"] = variant.Taste.Weight > 0 ? Folds(tastePath) : "off", ["feel"] = variant.Recommender.UseFeelVectors && !forbidFeel ? Folds(feelPath) : "off", ["ease"] = variant.Ease.Weight > 0 ? Folds(variant.EasePath) : "off", ["coread"] = variant.CoRead && !forbidCoRead ? Folds(coReadPath) : "off", ["common"] = activeCommon is not null ? Folds(activeCommon) : "off" },
        ["artifactReserves"] = new JsonObject { ["taste"] = variant.Taste.Weight > 0 ? Res(tastePath) : "off", ["feel"] = variant.Recommender.UseFeelVectors && !forbidFeel ? Res(feelPath) : "off", ["ease"] = variant.Ease.Weight > 0 ? Res(variant.EasePath) : "off", ["coread"] = variant.CoRead && !forbidCoRead ? Res(coReadPath) : "off", ["common"] = activeCommon is not null ? Res(activeCommon) : "off" },
    };
    EvalEnv.WriteJson(Path.Combine(dumpPicks!, $"picks-{variant.Name}-{csvSuffix}.json"), about);
}

static double Overlap(List<HashSet<long>> picks)
{
    double total = 0; int pairs = 0;
    for (var i = 0; i < picks.Count; i++)
        for (var step = 1; step <= 8 && step < picks.Count; step++)
        {
            var other = picks[(i + step) % picks.Count];
            var smaller = Math.Min(picks[i].Count, other.Count);
            if (smaller > 0) { total += (double)picks[i].Count(other.Contains) / smaller; pairs++; }
        }
    return pairs == 0 ? double.NaN : total / pairs;
}

async Task<IReadOnlyDictionary<long, double>?> AiredDemotion(Variant variant)
{
    var aired = await AiredOnly(variant);
    if (variant.PriorWeight == 0 || variant.PriorPath is null) return aired;
    var demote = aired is null ? new Dictionary<long, double>() : new Dictionary<long, double>(aired);
    foreach (var line in File.ReadLines(variant.PriorPath))
    {
        var p = line.Split('\t');
        if (p.Length >= 2 && long.TryParse(p[0], CultureInfo.InvariantCulture, out var id))
            demote[id] = demote.GetValueOrDefault(id) - (variant.PriorWeight * double.Parse(p[1], CultureInfo.InvariantCulture));
    }
    return demote;
}

async Task<IReadOnlyDictionary<long, double>?> AiredOnly(Variant variant)
{
    if (variant.AiredWeight <= 0) return null;
    var tuning = new Maki.Core.Recommendations.KnownTitleTuning { UnwatchedWeight = variant.AiredWeight, UnwatchedMaxRank = variant.AiredMaxRank, MinWatched = 0 };
    var aired = await new MangaBakaLocalStore(dumpOptions, Quiet<MangaBakaLocalStore>()).GetAiredAnimeRanksAsync(variant.AiredMaxRank);
    var watched = (int)Math.Round(variant.AiredRate * tuning.FullAdaptationRate * aired.Count);
    return aired.ToDictionary(kv => kv.Key, kv => variant.AiredWeight * tuning.UnwatchedStrength(kv.Value, watched, aired.Count));
}

List<long> BaselinePicks(string baseline, Request request, int position, IReadOnlyCollection<long>? extraExclude = null)
{
    var seeds = extraExclude is null ? request.Seeds.ToHashSet() : new HashSet<long>(extraExclude);
    var picked = new List<long>(limit);
    if (baseline is "popular" or "recency")
    {
        List<long> order;
        if (baseline == "popular")
            order = popularOrder ??= Enumerable.Range(0, index.Count).Where(r => index.PopularityAt(r) > 0).OrderBy(r => index.PopularityAt(r)).Select(r => index.IdAt(r)).ToList();
        else
        {
            if (recencyOrder is null)
            {
                var dates = LoadPublishDates();
                recencyOrder = Enumerable.Range(0, index.Count)
                    .Select(r => { var id = index.IdAt(r); var pop = index.PopularityAt(r); return (Id: id, Year: dates.TryGetValue(id, out var d) ? d.Year : 0, Pop: pop > 0 ? pop : int.MaxValue); })
                    .OrderByDescending(x => x.Year).ThenBy(x => x.Pop).ThenBy(x => x.Id).Select(x => x.Id).ToList();
            }
            order = recencyOrder;
        }
        foreach (var id in order) { if (picked.Count >= limit) break; if (!seeds.Contains(id)) picked.Add(id); }
        return picked;
    }
    var draw = new Random(rngSeed + 104729 + position);
    var taken = new HashSet<long>(seeds);
    while (picked.Count < limit && taken.Count < index.Count) { var id = index.IdAt(draw.Next(index.Count)); if (taken.Add(id)) picked.Add(id); }
    return picked;
}

static double MeanDefined(List<FeelRow> rows, Func<FeelRow, double> select)
{
    double sum = 0; int n = 0;
    foreach (var row in rows) { var v = select(row); if (!double.IsNaN(v)) { sum += v; n++; } }
    return n == 0 ? double.NaN : sum / n;
}

long RankOf(long id) => index.TryGetRow(id, out var row) && index.PopularityAt(row) is var rank and > 0 ? rank : long.MaxValue;

double? MedianPopularity(List<long> ids)
{
    var ranks = ids.Select(id => index.TryGetRow(id, out var r) ? index.PopularityAt(r) : VectorIndex.Unknown).Where(r => r != VectorIndex.Unknown && r > 0).Select(r => (double)r).ToList();
    return ranks.Count == 0 ? null : Median(ranks);
}

async Task<JudgedRow> ScoreJudged(Variant variant, Dictionary<(long Seed, long Candidate), Judgement> judgements, SortedSet<(long Seed, long Candidate)> queue)
{
    var recommender = RecommenderFor(variant.Graph, variant.CoReadTuning, variant.Recommender, variant.Taste, variant.Ease, variant.EasePath);
    int n = requests.Count;
    double[] enjoy = new double[n], feelArr = new double[n], good = new double[n], poor = new double[n], ndcg = new double[n], judgedShare = new double[n], insufficient = new double[n], top1k = new double[n], franchise = new double[n];
    var popularity = new List<double>();
    var clock = Stopwatch.StartNew();

    for (var i = 0; i < n; i++)
    {
        var seed = requests[i].Seeds[0];
        var picks = await recommender.GetSimilarAsync(requests[i].Seeds, requests[i].Seeds, limit, RecommendationFilters.None, obscurity: variant.Obscurity, diversity: variant.Diversity, weights: variant.Weights, coGraph: variant.CoGraph, coRead: variant.CoRead);
        var ids = picks.Select(p => long.Parse(p.ProviderId, CultureInfo.InvariantCulture)).Take(depth).ToList();
        var gains = new List<(double Enjoy, double Feel)>();
        var thin = 0;
        foreach (var id in ids)
            if (!judgements.TryGetValue((seed, id), out var j)) queue.Add((seed, id));
            else if (j.Insufficient) thin++;
            else gains.Add((j.Enjoy, j.Feel));

        judgedShare[i] = ids.Count == 0 ? 0 : (double)(gains.Count + thin) / ids.Count;
        insufficient[i] = ids.Count == 0 ? 0 : (double)thin / ids.Count;
        if (gains.Count == 0) enjoy[i] = feelArr[i] = good[i] = poor[i] = ndcg[i] = double.NaN;
        else
        {
            enjoy[i] = gains.Average(g => g.Enjoy);
            feelArr[i] = gains.Average(g => g.Feel);
            good[i] = (double)gains.Count(g => g.Feel >= 2) / gains.Count;
            poor[i] = (double)gains.Count(g => g.Feel == 0) / gains.Count;
            var dcg = gains.Select((g, rank) => g.Feel / Math.Log2(rank + 2)).Sum();
            var ideal = judgements.Where(kv => kv.Key.Seed == seed && !kv.Value.Insufficient).Select(kv => (double)kv.Value.Feel).OrderByDescending(g => g).Take(gains.Count).Select((g, rank) => g / Math.Log2(rank + 2)).Sum();
            ndcg[i] = ideal > 0 ? dcg / ideal : 0;
        }

        var seedFr = index.TryGetRow(seed, out var sr) ? index.FranchiseAt(sr) : VectorIndex.Unknown;
        int famous = 0, related = 0;
        foreach (var id in ids)
        {
            if (!index.TryGetRow(id, out var row)) continue;
            if (index.PopularityAt(row) is > 0 and <= 1000) famous++;
            if (seedFr != VectorIndex.Unknown && index.FranchiseAt(row) == seedFr) related++;
        }
        top1k[i] = ids.Count == 0 ? 0 : (double)famous / ids.Count;
        franchise[i] = ids.Count == 0 ? 0 : (double)related / ids.Count;
        if (MedianPopularity(ids) is { } med) popularity.Add(med);
        if (i % 20 == 0 || i == n - 1) Console.Write($"\r  {variant.Name}: {i + 1}/{n}, {clock.Elapsed.TotalSeconds:F0}s   ");
    }
    Console.Write("\r".PadRight(72) + "\r");
    var keys = RequestKeys.Of(requests);
    WriteSeriesCsv(Path.Combine(artifactsDir, "eval", $"rr-{variant.Name}-judged.csv"), keys, enjoy, skipNaN: true);
    WriteSeriesCsv(Path.Combine(artifactsDir, "eval", $"rr-{variant.Name}-judged-feel.csv"), keys, feelArr, skipNaN: true);
    return new(variant.Name, enjoy, feelArr, good, poor, ndcg, judgedShare, insufficient, top1k, franchise, popularity.Count == 0 ? double.NaN : Median(popularity));
}

async Task<IReadOnlyList<MangaBakaRecommendation>> LanePicks(
    IReadOnlyList<MangaBakaRecommendation> whole, IReadOnlyList<long> seeds, IReadOnlyList<long> exclude,
    IReadOnlyDictionary<long, double>? seedWeights, IReadOnlyDictionary<long, double>? avoid, Variant variant,
    SemanticRecommender recommender, bool coGraph, bool coRead, IReadOnlyDictionary<long, double>? demote, RecommendationFilters filters)
{
    var sides = ShelfLanes.Sides(index, seeds, seedWeights, variant.Lanes, 3);
    if (sides.Count == 0) return whole;
    var lists = new List<(IReadOnlyList<MangaBakaRecommendation> Picks, double Weight)> { (whole, sides[0].Total - sides.Sum(g => g.Weight)) };
    foreach (var side in sides)
        lists.Add((await recommender.GetSimilarAsync(side.Ids, exclude.Concat(seeds).Distinct().ToList(), limit, filters, obscurity: variant.Obscurity, seedWeights: seedWeights, avoidWeights: avoid, diversity: variant.Diversity, weights: variant.Weights, coGraph: coGraph, coRead: coRead, demote: demote, common: true), side.Weight));
    var merged = new List<MangaBakaRecommendation>(limit);
    var taken = new HashSet<string>();
    int[] served = new int[lists.Count], cursor = new int[lists.Count];
    while (merged.Count < limit)
    {
        int lane = -1; double best = double.NegativeInfinity;
        for (var l = 0; l < lists.Count; l++)
        {
            while (cursor[l] < lists[l].Picks.Count && taken.Contains(lists[l].Picks[cursor[l]].ProviderId)) cursor[l]++;
            var q = lists[l].Weight / ((2 * served[l]) + 1);
            if (cursor[l] < lists[l].Picks.Count && q > best) { best = q; lane = l; }
        }
        if (lane < 0) break;
        var pick = lists[lane].Picks[cursor[lane]++];
        taken.Add(pick.ProviderId);
        merged.Add(pick);
        served[lane]++;
    }
    return merged;
}

async Task<ShelfRow> ScoreShelf(Variant variant, Dictionary<(long Seed, long Candidate), Judgement> judgements, SortedSet<(long Seed, long Candidate)> queue)
{
    bool coGraph = variant.CoGraph && !forbidGraph, coRead = variant.CoRead && !forbidCoRead;
    var tasteTuning = forbidTaste ? variant.Taste with { Weight = 0 } : variant.Taste;
    var easeTuning = forbidTaste ? variant.Ease with { Weight = 0 } : variant.Ease;
    var recoTuning = forbidFeel ? variant.Recommender with { UseFeelVectors = false } : variant.Recommender;
    var recommender = variant.Baseline is not null ? null : RecommenderFor(variant.Graph, variant.CoReadTuning, recoTuning, tasteTuning, easeTuning, variant.EasePath, variant.CommonPath ?? commonPathOverride);
    var demote = variant.Baseline is not null ? null : await AiredDemotion(variant);
    var vocab = store.GetVocab();
    var metaCache = new Dictionary<int, (Dictionary<int, double> Weights, double Norm)>();
    (Dictionary<int, double> Weights, double Norm) MetaOf(int r) => metaCache.TryGetValue(r, out var c) ? c : metaCache[r] = RowTagGenreVector(r, vocab);

    int n = requests.Count, movedFans = 0, fansCards = 0, total = 0;
    double[] nearFeelMean = new double[n], nearPoor = new double[n], nearGood = new double[n], judged = new double[n], top1k = new double[n], want = new double[n];
    string[] kindNames = ["feels", "fans", "readers", "author", "other"];
    var claims = kindNames.ToDictionary(k => k, _ => new List<int>());
    var kinds = kindNames.ToDictionary(k => k, _ => 0);
    List<int> fansNearer = [], balancedFans = [];
    var verdicts = ShelfRow.VerdictNames.ToDictionary(v => v, _ => 0);
    var feelByVerdict = ShelfRow.FeelGroups.ToDictionary(v => v, _ => new List<int>());
    var shelfKeys = RequestKeys.Of(requests);
    var captionRows = dumpCaptions is null ? null : new StringBuilder("shelf\trank\tpick\trelation\tfeel\tfeelSeeds\tauthor\tcoRead\tfans\tfansSeeds\tcoRecommended\ttaste\tnearest\n");
    var clock = Stopwatch.StartNew();

    for (var i = 0; i < n; i++)
    {
        var request = requests[i];
        IReadOnlyList<MangaBakaRecommendation> picks = variant.Baseline is null
            ? await recommender!.GetSimilarAsync(request.Seeds, request.Seeds, limit, RecommendationFilters.None, obscurity: variant.Obscurity, seedWeights: variant.ScoreWeights ? request.Scores : null, avoidWeights: request.Avoid, diversity: variant.Diversity, weights: variant.Weights, coGraph: coGraph, coRead: coRead, demote: demote, common: true, lanes: true)
            : [];
        var shownIds = variant.Baseline is { } bl ? BaselinePicks(bl, request, i).Take(depth).ToList() : picks.Take(depth).Select(p => long.Parse(p.ProviderId, CultureInfo.InvariantCulture)).ToList();
        var seedRows = request.Seeds.Select(id => (Id: id, Row: index.TryGetRow(id, out var sr) ? sr : -1)).Where(x => x.Row >= 0).ToList();
        var feels = new List<int>();
        int famous = 0, wanted = 0, counted = 0;
        var shown = picks.Take(depth).ToList();
        var balancedNames = picks.Count > 0 ? BalancedFansSeeds(picks) : [];
        if (captionRows is not null && picks.Count > 0) AppendCaptions(captionRows, shelfKeys[i], picks, seedRows);

        for (var pos = 0; pos < shownIds.Count; pos++)
        {
            var id = shownIds[pos];
            var pick = pos < shown.Count ? shown[pos] : null;
            if (!index.TryGetRow(id, out var row)) continue;
            if (index.PopularityAt(row) is > 0 and <= 1000) famous++;
            var anchors = ShelfConsensusAnchors(seedRows, row, MetaOf, topK: 3);
            var nearest = anchors.Count > 0 ? anchors[0] : -1L;
            var (kind, named) = pick is null ? ("other", (long?)null)
                : pick.BecauseOfTitle is not null ? ("feels", ParseId(pick.BecauseOfId))
                : pick.AuthorMatch ? ("author", (long?)null)
                : pick.CoReadWithTitle is not null ? ("fans", ParseId(pick.CoReadWithId))
                : pick.CoRead ? ("readers", (long?)null) : ("other", (long?)null);
            kinds[kind]++; total++;

            int? nearFeel = null;
            if (nearest >= 0)
            {
                if (!judgements.TryGetValue((nearest, id), out var j)) queue.Add((nearest, id));
                else if (!j.Insufficient) { feels.Add(j.Feel); nearFeel = j.Feel; }
            }
            if (next is not null)
            {
                shelfWantQueue[(shelfKeys[i], id)] = anchors;
                var lists = next.Lists[request.User];
                var verdict = request.Positives.ContainsKey(id) || lists.Planned.Contains(id) ? "listed"
                    : lists.OnShelf(id) ? "onshelf" : lists.Dropped.Contains(id) ? "dropped"
                    : next.Household(id) ? "passed" : nearFeel is null ? "unjudged" : nearFeel >= 2 ? "fits" : "weak";
                verdicts[verdict]++;
                if (nearFeel is { } sc) feelByVerdict[verdict is "fits" or "weak" ? "unlisted" : verdict].Add(sc);
                if (verdict is not ("unjudged" or "onshelf")) { counted++; if (verdict is "listed" or "fits") wanted++; }
            }
            if (kind == "fans" && named is { } strongest)
            {
                fansCards++;
                var bal = ParseId(balancedNames[pos]) ?? strongest;
                if (bal != strongest) movedFans++;
                if (!judgements.TryGetValue((bal, id), out var jb)) queue.Add((bal, id));
                else if (!jb.Insufficient) balancedFans.Add(jb.Feel);
            }
            if (named is { } seed)
            {
                if (!judgements.TryGetValue((seed, id), out var j)) queue.Add((seed, id));
                else if (!j.Insufficient)
                {
                    claims[kind].Add(j.Feel);
                    if (kind == "fans" && nearest >= 0 && nearest != seed && judgements.TryGetValue((nearest, id), out var jn) && !jn.Insufficient)
                        fansNearer.Add(jn.Feel - j.Feel);
                }
            }
        }
        judged[i] = shownIds.Count == 0 ? 0 : (double)feels.Count / shownIds.Count;
        top1k[i] = shownIds.Count == 0 ? 0 : (double)famous / shownIds.Count;
        want[i] = counted == 0 ? double.NaN : (double)wanted / counted;
        if (feels.Count == 0) nearFeelMean[i] = nearPoor[i] = nearGood[i] = double.NaN;
        else { nearFeelMean[i] = feels.Average(); nearPoor[i] = (double)feels.Count(f => f == 0) / feels.Count; nearGood[i] = (double)feels.Count(f => f >= 2) / feels.Count; }
        if (i % 10 == 0 || i == n - 1) Console.Write($"\r  {variant.Name}: {i + 1}/{n}, {clock.Elapsed.TotalSeconds:F0}s   ");
    }
    Console.Write("\r".PadRight(72) + "\r");

    var keys = RequestKeys.Of(requests);
    WriteSeriesCsv(Path.Combine(artifactsDir, "eval", $"rr-{variant.Name}-shelf-feel.csv"), keys, nearFeelMean, skipNaN: true);
    if (captionRows is not null)
    {
        Directory.CreateDirectory(dumpCaptions!);
        File.WriteAllText(Path.Combine(dumpCaptions!, $"captions-{variant.Name}-{shelfStatus.ToLowerInvariant().Replace(',', '-')}.tsv"), captionRows.ToString());
    }
    if (next is not null) WriteSeriesCsv(Path.Combine(artifactsDir, "eval", $"rr-{variant.Name}-shelf-want.csv"), keys, want, skipNaN: true);
    return new(variant.Name, nearFeelMean, nearGood, nearPoor, judged, top1k.Average(),
        kinds.ToDictionary(kv => kv.Key, kv => total == 0 ? 0 : (double)kv.Value / total),
        claims.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<int>)kv.Value),
        fansNearer, balancedFans, fansCards == 0 ? 0 : (double)movedFans / fansCards,
        next is null ? null : want, verdicts.ToDictionary(kv => kv.Key, kv => total == 0 ? 0 : (double)kv.Value / total),
        feelByVerdict.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<int>)kv.Value));

    static long? ParseId(string? id) => long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
}

List<long> ShelfConsensusAnchors(List<(long Id, int Row)> seedRows, int row, Func<int, (Dictionary<int, double> Weights, double Norm)> metaOf, int topK)
{
    var count = seedRows.Count;
    if (count == 0) return [];
    const double RrfK = 5.0;
    double[] rrf = new double[count], buf = new double[count];
    var order = new int[count];
    void Accumulate()
    {
        var any = false;
        for (var i = 0; i < count; i++) { order[i] = i; if (buf[i] > 0) any = true; }
        if (!any) return;
        Array.Sort(order, (a, b) => buf[b].CompareTo(buf[a]));
        for (var rk = 0; rk < count && buf[order[rk]] > 0; rk++) rrf[order[rk]] += 1.0 / (RrfK + rk + 1);
    }
    for (var i = 0; i < count; i++) buf[i] = index.CosineBetween(seedRows[i].Row, row);
    Accumulate();
    if (anchorMode != "content" && index.HasFeelAt(row)) { for (var i = 0; i < count; i++) buf[i] = index.HasFeelAt(seedRows[i].Row) ? index.FeelCosineBetween(seedRows[i].Row, row) : 0; Accumulate(); }
    if (anchorMode != "content" && index.HasTasteAt(row)) { for (var i = 0; i < count; i++) buf[i] = index.HasTasteAt(seedRows[i].Row) ? index.TasteCosineBetween(seedRows[i].Row, row) : 0; Accumulate(); }
    var rowMeta = metaOf(row);
    if (rowMeta.Norm > 0) { for (var i = 0; i < count; i++) buf[i] = TagGenreCosine(rowMeta, metaOf(seedRows[i].Row)); Accumulate(); }
    for (var i = 0; i < count; i++) order[i] = i;
    Array.Sort(order, (a, b) => rrf[b].CompareTo(rrf[a]) is var cmp && cmp != 0 ? cmp : seedRows[a].Id.CompareTo(seedRows[b].Id));
    return Enumerable.Range(0, Math.Min(topK, count)).Select(i => seedRows[order[i]].Id).ToList();
}

(Dictionary<int, double> Weights, double Norm) RowTagGenreVector(int row, IReadOnlyDictionary<int, TagInfo> vocab)
{
    var weights = new Dictionary<int, double>();
    foreach (var g in index.GenresAt(row)) weights[-1 - g] = 1.5;
    var corpus = Math.Max(2.0, index.Count);
    foreach (var (tid, cls) in TagMath.Unpack(index.TagsAt(row)))
    {
        var has = vocab.TryGetValue(tid, out var info) && info is not null;
        var w = TagMath.ClassWeight(cls) * (has && info!.SeriesCount > 0 ? Math.Log(corpus / info.SeriesCount) : 1.0) * (has ? TagMath.CategoryWeight(info!.Category, 2.0) : 1.0);
        if (w > weights.GetValueOrDefault(tid)) weights[tid] = w;
    }
    return (weights, Math.Sqrt(weights.Values.Sum(w => w * w)));
}

static double TagGenreCosine((Dictionary<int, double> Weights, double Norm) a, (Dictionary<int, double> Weights, double Norm) b)
{
    if (a.Norm <= 0 || b.Norm <= 0) return 0;
    var (small, large) = a.Weights.Count <= b.Weights.Count ? (a.Weights, b.Weights) : (b.Weights, a.Weights);
    double dot = 0;
    foreach (var (k, w) in small) if (large.TryGetValue(k, out var ow)) dot += w * ow;
    return dot / (a.Norm * b.Norm);
}

void AppendCaptions(StringBuilder rowsSb, long shelf, IReadOnlyList<MangaBakaRecommendation> picks, List<(long Id, int Row)> seedRows)
{
    static string Ids(IReadOnlyList<ReasonSeed>? s) => s is null ? "" : string.Join(';', s.Select(x => x.Id ?? ""));
    for (var r = 0; r < Math.Min(20, picks.Count); r++)
    {
        var p = picks[r];
        var id = long.Parse(p.ProviderId, CultureInfo.InvariantCulture);
        var nearest = index.TryGetRow(id, out var row)
            ? string.Join(';', seedRows.Select(s => (s.Id, Cos: index.CosineBetween(s.Row, row))).OrderByDescending(s => s.Cos).Take(8).Select(s => $"{s.Id}:{s.Cos.ToString("F4", CultureInfo.InvariantCulture)}")) : "";
        rowsSb.Append(shelf).Append('\t').Append(r + 1).Append('\t').Append(id).Append('\t')
            .Append(p.RelationKind is not null && p.RelatedToTitle is not null ? 1 : 0).Append('\t')
            .Append(p.BecauseOfTitle is not null ? p.BecauseOfId ?? "?" : "").Append('\t').Append(Ids(p.FeelSeeds)).Append('\t')
            .Append(p.AuthorMatch ? 1 : 0).Append('\t').Append(p.CoRead ? 1 : 0).Append('\t')
            .Append(p.CoReadWithTitle is not null ? p.CoReadWithId ?? "?" : "").Append('\t').Append(Ids(p.CoReadSeeds)).Append('\t')
            .Append(p.CoRecommended ? 1 : 0).Append('\t').Append(p.TasteMatch ? 1 : 0).Append('\t').Append(nearest).Append('\n');
    }
}

static string?[] BalancedFansSeeds(IReadOnlyList<MangaBakaRecommendation> ranked)
{
    const int window = 20, maxPerWindow = 2;
    string?[] result = new string?[ranked.Count], named = new string?[ranked.Count];
    var counts = new Dictionary<string, int>(StringComparer.Ordinal);
    for (var i = 0; i < ranked.Count; i++)
    {
        if (i >= window && named[i - window] is { } leaving) counts[leaving]--;
        var p = ranked[i];
        IReadOnlyList<ReasonSeed>? seeds = null;
        var fans = false;
        if (p.RelationKind is not null && p.RelatedToTitle is not null) seeds = null;
        else if (p.BecauseOfTitle is not null) seeds = p.FeelSeeds is { Count: > 0 } f ? f : null;
        else if (!p.AuthorMatch && p.CoRead && p.CoReadWithTitle is not null && p.CoReadSeeds is { Count: > 0 } cr) { seeds = cr; fans = true; }
        if (seeds is null) continue;
        var chosen = seeds.FirstOrDefault(s => counts.GetValueOrDefault(s.Id ?? $"t:{s.Title}") < maxPerWindow) ?? seeds[0];
        var key = chosen.Id ?? $"t:{chosen.Title}";
        named[i] = key;
        counts[key] = counts.GetValueOrDefault(key) + 1;
        if (fans) result[i] = chosen.Id;
    }
    return result;
}

void ReportShelf(List<ShelfRow> shelfRows, SortedSet<(long Seed, long Candidate)> queue)
{
    static double MeanOf(double[] values) { var d = values.Where(v => !double.IsNaN(v)).ToList(); return d.Count == 0 ? double.NaN : d.Average(); }
    static string Mean(IReadOnlyList<int> v) => v.Count == 0 ? "-" : v.Average().ToString("F2", CultureInfo.InvariantCulture);

    Console.WriteLine($"{"variant",-24}{"judged",8}{$"feel@{depth}",9}{"good",7}{"poor",7}{"top1k",7}{"feels",8}{"fans",7}{"readers",9}{"author",8}{"other",7}\n{new string('-', 101)}");
    foreach (var row in shelfRows)
        Console.WriteLine($"{row.Name,-24}{MeanOf(row.Judged),8:P0}{MeanOf(row.NearFeel),9:F3}{MeanOf(row.NearGood),7:P0}{MeanOf(row.NearPoor),7:P0}{row.Top1k,7:P0}{row.Kinds["feels"],8:P0}{row.Kinds["fans"],7:P0}{row.Kinds["readers"],9:P0}{row.Kinds["author"],8:P0}{row.Kinds["other"],7:P0}");
    foreach (var row in shelfRows)
        if (MeanOf(row.Judged) is var cov && !double.IsNaN(cov) && cov < 0.999)
            Console.WriteLine($"WARNING  : '{row.Name}' has partial judgement coverage ({cov:P1}); judge the queue to 100% before comparing variants.");

    Console.WriteLine($"\n{"variant",-24}{"claim: feels",14}{"n",6}{"claim: fans",13}{"n",6}{"fans: nearest minus named",28}{"fans balanced",15}{"n",6}{"moved",7}\n{new string('-', 119)}");
    foreach (var row in shelfRows)
    {
        var nearer = row.FansNearer.Count == 0 ? "-" : row.FansNearer.Average().ToString("+0.00;-0.00", CultureInfo.InvariantCulture);
        Console.WriteLine($"{row.Name,-24}{Mean(row.Claims["feels"]),14}{row.Claims["feels"].Count,6}{Mean(row.Claims["fans"]),13}{row.Claims["fans"].Count,6}{nearer,28}{Mean(row.BalancedFans),15}{row.BalancedFans.Count,6}{row.MovedFans,7:P0}");
    }

    if (shelfRows.Any(r => r.Want is not null))
    {
        Console.WriteLine($"\n{"variant",-24}{$"want@{depth}",9}{"listed",8}{"fits",7}{"weak",7}{"passed",8}{"dropped",9}{"unjudged",10}{"onshelf",9}\n{new string('-', 91)}");
        foreach (var row in shelfRows.Where(r => r.Want is not null))
        {
            var v = row.Verdicts!;
            Console.WriteLine($"{row.Name,-24}{MeanOf(row.Want!),9:P1}{v["listed"],8:P1}{v["fits"],7:P1}{v["weak"],7:P1}{v["passed"],8:P1}{v["dropped"],9:P1}{v["unjudged"],10:P1}{v["onshelf"],9:P1}");
        }
        Console.WriteLine($"\n{"judged feel by group",-24}{"listed",9}{"n",5}{"onshelf",9}{"n",5}{"unlisted",10}{"n",5}{"passed",9}{"n",5}{"dropped",9}{"n",5}\n{new string('-', 95)}");
        foreach (var row in shelfRows.Where(r => r.FeelByVerdict is not null))
        {
            var f = row.FeelByVerdict!;
            Console.WriteLine($"{row.Name,-24}{Mean(f["listed"]),9}{f["listed"].Count,5}{Mean(f["onshelf"]),9}{f["onshelf"].Count,5}{Mean(f["unlisted"]),10}{f["unlisted"].Count,5}{Mean(f["passed"]),9}{f["passed"].Count,5}{Mean(f["dropped"]),9}{f["dropped"].Count,5}");
        }
        if (shelfRows.Count > 1) Console.WriteLine($"  paired stats: python distribution/eval-compare.py {shelfRows[1].Name} {shelfRows[0].Name} shelf-want want@{depth}");
    }

    if (shelfWantQueue.Count > 0)
    {
        var shelfKeys = RequestKeys.Of(requests);
        var shelves = new StringBuilder("shelf\tseed_ids\n");
        for (var i = 0; i < requests.Count; i++) shelves.Append(shelfKeys[i]).Append('\t').AppendJoin(',', requests[i].Seeds).Append('\n');
        var pairs = new StringBuilder("shelf\tcand_id\tnear_ids\n");
        foreach (var ((s, c), near) in shelfWantQueue) pairs.Append(s).Append('\t').Append(c).Append('\t').AppendJoin(',', near).Append('\n');
        File.WriteAllText(Path.Combine(artifactsDir, "eval", "shelf-want-shelves.tsv"), shelves.ToString());
        File.WriteAllText(Path.Combine(artifactsDir, "eval", "shelf-want-queue.tsv"), pairs.ToString());
        Console.WriteLine($"\n  {shelfWantQueue.Count} (shelf, pick) pairs written to {Path.Combine(artifactsDir, "eval", "shelf-want-queue.tsv")}\n  for the whole-shelf rubric: python distribution/judge-shelf.py estimate");
    }

    var queuePath = Path.Combine(artifactsDir, "eval", "shelf-queue.tsv");
    var sb = new StringBuilder("seed_id\tcand_id\n");
    foreach (var (s, c) in queue) sb.Append(s).Append('\t').Append(c).Append('\n');
    File.WriteAllText(queuePath, sb.ToString());
    Console.WriteLine($"\n  {queue.Count} unjudged pairs written to {queuePath}");
    if (queue.Count > 0) Console.WriteLine($"  judge them: python distribution/judge-pairs.py run --queue {queuePath}");
    if (shelfRows.Count > 1) Console.WriteLine($"  paired stats: python distribution/eval-compare.py {shelfRows[1].Name} {shelfRows[0].Name} shelf-feel feel@{depth}");
}

void Report()
{
    Console.WriteLine($"{"variant",-24}{"R@10",8}{"R@20",8}{$"R@{limit}",8}{$"nDCG@{limit}",10}{"MRR",8}{"hit",8}{"named",8}{"fans",8}{(negatives ? $"{"neg",8}" : "")}{"pop",9}{"top1k",8}{"excess",8}{"overlap",9}{"ms",8}\n{new string('-', negatives ? 130 : 122)}");
    foreach (var row in rows)
    {
        var pop = double.IsNaN(row.Popularity) ? "-" : row.Popularity.ToString("F0", CultureInfo.InvariantCulture);
        Console.WriteLine($"{row.Name,-24}{row.R10.Average(),8:F3}{row.R20.Average(),8:F3}{row.R40.Average(),8:F3}{row.Ndcg.Average(),10:F3}{row.Rr.Average(),8:F3}{row.Hit,8:P0}{row.Named.Average(),8:P0}{(row.Fans is { Length: > 0 } f ? f.Average() : 0),8:P0}{(negatives ? $"{row.NegativeHit.Average(),8:P0}" : "")}{pop,9}{row.Top1k,8:P0}{row.Excess,8:+0.0%;-0.0%}{row.Overlap,9:P1}{row.MillisecondsPerRequest,8:F0}");
    }
    if (feelIndex is not null) ReportFeel();
    if (strata) ReportStrata();
    if (next is not null) ReportNext();
    if (rows.Count > 1)
    {
        Console.WriteLine($"\n  per-request {csvMetric} written to .artifacts/eval/rr-<variant>-{csvSuffix}.csv{(csvMetric == "rr" ? " (--csv ndcg|r40 to test a different column)" : "")}");
        if (negatives) Console.WriteLine($"  per-request negative hit rate written to .artifacts/eval/rr-<variant>-library-neg.csv\n  paired stats: python distribution/eval-compare.py {rows[1].Name} {rows[0].Name} library-neg");
        Console.WriteLine($"  paired stats: python distribution/eval-compare.py {rows[1].Name} {rows[0].Name} {csvSuffix}{(csvMetric == "rr" ? "" : $" {csvMetric}")}");
    }
}

void ReportJudged(List<JudgedRow> judgedRows, SortedSet<(long Seed, long Candidate)> queue)
{
    static double Mean(double[] v) { var d = v.Where(x => !double.IsNaN(x)).ToList(); return d.Count == 0 ? double.NaN : d.Average(); }
    static string Num(double v) => double.IsNaN(v) ? "-" : v.ToString("F3", CultureInfo.InvariantCulture);
    static string Pct(double v) => double.IsNaN(v) ? "-" : v.ToString("P0", CultureInfo.InvariantCulture);

    Console.WriteLine($"{"variant",-24}{"seeds",7}{"judged",8}{$"enjoy@{depth}",10}{$"feel@{depth}",9}{"good",7}{"poor",7}{"nDCG",8}{"thin",7}{"pop",8}{"top1k",7}{"franch",8}\n{new string('-', 110)}");
    foreach (var row in judgedRows)
        Console.WriteLine($"{row.Name,-24}{row.Enjoy.Count(v => !double.IsNaN(v)),7}{Pct(row.Judged.Average()),8}{Num(Mean(row.Enjoy)),10}{Num(Mean(row.Feel)),9}{Pct(Mean(row.Good)),7}{Pct(Mean(row.Poor)),7}{Num(Mean(row.Ndcg)),8}{Pct(row.Insufficient.Average()),7}{(double.IsNaN(row.Popularity) ? "-" : row.Popularity.ToString("F0", CultureInfo.InvariantCulture)),8}{Pct(row.Top1k.Average()),7}{Pct(row.Franchise.Average()),8}");
    foreach (var row in judgedRows)
        if (row.Judged.Average() is var cov && cov < 0.999)
            Console.WriteLine($"WARNING  : '{row.Name}' has partial judgement coverage ({cov:P1}); judge the queue to 100% before comparing variants.");

    long[] bounds = [1_000L, 5_000L, 20_000L, long.MaxValue];
    string[] names = ["top 1k", "1k-5k", "5k-20k", "20k+"];
    var bucketOf = requests.Select(r => { var rk = index.TryGetRow(r.Seeds[0], out var row) ? index.PopularityAt(row) : VectorIndex.Unknown; return rk == VectorIndex.Unknown || rk <= 0 ? bounds.Length - 1 : Array.FindIndex(bounds, b => rk <= b); }).ToArray();
    Console.WriteLine($"\n{"seed popularity",-18}{"variant",-24}{"n",6}{"judged",8}{$"enjoy@{depth}",10}{$"feel@{depth}",9}{"poor",7}\n{new string('-', 82)}");
    for (var b = 0; b < bounds.Length; b++)
    {
        var members = Enumerable.Range(0, requests.Count).Where(i => bucketOf[i] == b).ToList();
        if (members.Count == 0) continue;
        foreach (var row in judgedRows)
            Console.WriteLine($"{names[b],-18}{row.Name,-24}{members.Count,6}{Pct(members.Average(i => row.Judged[i])),8}{Num(Mean(members.Select(i => row.Enjoy[i]).ToArray())),10}{Num(Mean(members.Select(i => row.Feel[i]).ToArray())),9}{Pct(Mean(members.Select(i => row.Poor[i]).ToArray())),7}");
    }

    var queuePath = Path.Combine(artifactsDir, "eval", "judge-queue.tsv");
    if (queue.Count == 0) Console.WriteLine("\n  every pick in this run is judged.");
    else
    {
        var waiting = new SortedSet<(long Seed, long Candidate)>(queue);
        if (File.Exists(queuePath))
            foreach (var line in File.ReadLines(queuePath).Skip(1))
            {
                var c = line.Split('\t');
                if (c.Length >= 2 && long.TryParse(c[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && long.TryParse(c[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var cand))
                    waiting.Add((s, cand));
            }
        var sb = new StringBuilder("seed_id\tcand_id\n");
        foreach (var (s, c) in waiting) sb.Append(s).Append('\t').Append(c).Append('\n');
        File.WriteAllText(queuePath, sb.ToString());
        Console.WriteLine($"\n  {queue.Count} unjudged pairs from this run; {waiting.Count} waiting in {queuePath}\n  judge them: python distribution/judge-pairs.py run");
    }
    if (judgedRows.Count > 1) Console.WriteLine($"  paired stats: python distribution/eval-compare.py {judgedRows[1].Name} {judgedRows[0].Name} judged-feel feel@{depth}");
}

void ReportFeel()
{
    static string Pct(double v) => double.IsNaN(v) ? "-" : v.ToString("P0", CultureInfo.InvariantCulture);
    static string Num(double v) => double.IsNaN(v) ? "-" : v.ToString("F2", CultureInfo.InvariantCulture);
    Console.WriteLine($"\n{"variant",-24}{"demo",9}{"format",9}{"house",9}{"era",9}{"tree",9}{"franchise",11}\n{new string('-', 80)}");
    foreach (var row in rows)
        if (row.Feel is { } f)
            Console.WriteLine($"{row.Name,-24}{Pct(f.Demographic),9}{Pct(f.Format),9}{Pct(f.Publisher),9}{Num(f.Era),9}{Num(f.TagTree),9}{Pct(f.Franchise),11}");
}

void ReportStrata()
{
    long[] bounds = [1_000L, 5_000L, 20_000L, long.MaxValue];
    string[] names = ["top 1k", "1k-5k", "5k-20k", "20k+"];
    var bucketOf = new int[requests.Count];
    for (var i = 0; i < requests.Count; i++)
    {
        var ranks = requests[i].Seeds.Select(s => index.TryGetRow(s, out var r) ? index.PopularityAt(r) : VectorIndex.Unknown).Where(r => r != VectorIndex.Unknown && r > 0).Select(r => (double)r).ToList();
        var med = ranks.Count == 0 ? double.MaxValue : Median(ranks);
        bucketOf[i] = Array.FindIndex(bounds, b => med <= b) is var found and >= 0 ? found : bounds.Length - 1;
    }
    Console.WriteLine($"\n{"seed popularity",-18}{"variant",-24}{"n",6}{$"R@{limit}",8}{$"nDCG@{limit}",10}{"MRR",8}\n{new string('-', 74)}");
    for (var b = 0; b < bounds.Length; b++)
    {
        var members = Enumerable.Range(0, requests.Count).Where(i => bucketOf[i] == b).ToList();
        if (members.Count == 0) continue;
        foreach (var row in rows) Console.WriteLine($"{names[b],-18}{row.Name,-24}{members.Count,6}{members.Average(i => row.R40[i]),8:F3}{members.Average(i => row.Ndcg[i]),10:F3}{members.Average(i => row.Rr[i]),8:F3}");
    }
    Console.WriteLine($"\n{"label popularity",-18}{"variant",-24}{"n",6}{$"R@{limit}",8}\n{new string('-', 56)}");
    string[] targetNames = ["top 1k", "1k-20k", "20k+"];
    for (var t = 0; t < TargetBounds.Length; t++)
        foreach (var row in rows)
        {
            var defined = row.TargetRecall[t].Where(v => !double.IsNaN(v)).ToList();
            Console.WriteLine($"{targetNames[t],-18}{row.Name,-24}{defined.Count,6}{(defined.Count == 0 ? "-" : defined.Average().ToString("F3", CultureInfo.InvariantCulture)),8}");
        }
}

NextData LoadNextData()
{
    var clock = Stopwatch.StartNew();
    var crossRef = Db.CrossReferenceAniList(dumpPath);
    var graded = requests.Select(r => r.User).ToHashSet();
    var lists = new Dictionary<int, ReaderLists>(graded.Count);
    var listed = new Dictionary<long, int>();
    var anime = new HashSet<long>();
    var reference = 0;

    static string SqliteSnap(string p)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (fp, n) in new[] { (p, 100), (p + "-wal", 32), (p + "-shm", 0) })
        {
            if (!File.Exists(fp)) { sha.AppendData("missing|"u8); continue; }
            var fi = new FileInfo(fp);
            sha.AppendData(Encoding.UTF8.GetBytes($"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}|"));
            if (n > 0 && fi.Length > 0)
            {
                using var fs = new FileStream(fp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var buf = new byte[Math.Min(n, fi.Length)];
                var rd = fs.Read(buf, 0, buf.Length);
                if (rd > 0) sha.AppendData(buf.AsSpan(0, rd));
            }
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant()[..16];
    }

    static string IndexToken(VectorIndex idx)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[8];
        for (var r = 0; r < idx.Count; r++) { BinaryPrimitives.WriteInt64LittleEndian(buf, idx.IdAt(r)); sha.AppendData(buf); }
        return $"{idx.Count}:{Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant()[..16]}";
    }

    static string GradedToken(HashSet<int> g, int fc, int fi)
    {
        if (fc > 0) return $"fold:{fi}/{fc}";
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[4];
        foreach (var uid in g.Order()) { BinaryPrimitives.WriteInt32LittleEndian(buf, uid); sha.AppendData(buf); }
        return $"users:{g.Count}:{Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant()[..16]}";
    }

    var evalDir = Path.Combine(artifactsDir, "eval");
    Directory.CreateDirectory(evalDir);
    var foldTag = foldCount == 0 ? "all" : $"{foldIndex}/{foldCount}";
    var cacheKey = $"NXT2|{SqliteSnap(workPath)}|{SqliteSnap(dumpPath)}|{IndexToken(index)}|{foldTag}|{GradedToken(graded, foldCount, foldIndex)}|{activeReserveSpec}|{minLibrary}";
    var cachePath = Path.Combine(evalDir, $"next-ref-cache-{Sha256Utf8(cacheKey)[..16]}.bin");
    var cacheHit = false;
    if (useNextCache && File.Exists(cachePath))
    {
        try
        {
            using var r = new BinaryReader(new BufferedStream(File.OpenRead(cachePath), 1 << 18));
            if (r.ReadInt32() == 0x4E585432)
            {
                reference = r.ReadInt32();
                for (var k = r.ReadInt32(); k > 0; k--) listed[r.ReadInt64()] = r.ReadInt32();
                for (var k = r.ReadInt32(); k > 0; k--) anime.Add(r.ReadInt64());
                cacheHit = true;
            }
        }
        catch { listed.Clear(); anime.Clear(); reference = 0; cacheHit = false; }
    }

    const string StatusCase = "CASE status WHEN 'COMPLETED' THEN 0 WHEN 'CURRENT' THEN 1 WHEN 'REPEATING' THEN 1 WHEN 'PLANNING' THEN 2 WHEN 'PAUSED' THEN 3 WHEN 'DROPPED' THEN 4 ELSE 5 END";
    if (cacheHit)
    {
        using var conn = Db.OpenReadOnly(workPath);
        var gradedList = graded.Order().ToList();
        var entries = new List<(long Id, int Status)>();
        for (var off = 0; off < gradedList.Count; off += 500)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT user_id, media_id, {StatusCase} FROM user_entry WHERE user_id IN ({string.Join(',', gradedList.Skip(off).Take(500))}) ORDER BY user_id";
            cmd.CommandTimeout = 300;
            using var r = cmd.ExecuteReader();
            var cur = -1; entries.Clear();
            while (r.Read())
            {
                var u = (int)r.GetInt64(0);
                if (u != cur) { if (cur >= 0 && entries.Count > 0) lists[cur] = ReaderLists.From(entries); entries.Clear(); cur = u; }
                if (crossRef.TryGetValue(r.GetInt64(1), out var id) && index.TryGetRow(id, out _)) entries.Add((id, r.GetInt32(2)));
            }
            if (cur >= 0 && entries.Count > 0) lists[cur] = ReaderLists.From(entries);
        }
    }
    else
    {
        var cur = -1; var entries = new List<(long Id, int Status)>();
        void Flush()
        {
            if (cur >= 0 && entries.Count > 0)
            {
                if (graded.Contains(cur)) lists[cur] = ReaderLists.From(entries);
                var inRef = !graded.Contains(cur) && (foldCount == 0 || UserFold.Of(cur, foldCount) != foldIndex)
                    && (activeReserveParsed is not { } res || !UserReserve.IsReserved(cur, res.Salt, res.Bps));
                if (inRef && entries.Where(e => e.Status == ReaderLists.Completed).Select(e => e.Id).Distinct().Count() >= minLibrary)
                {
                    reference++;
                    foreach (var id in entries.Select(e => e.Id).Distinct()) listed[id] = listed.GetValueOrDefault(id) + 1;
                }
            }
            entries.Clear();
        }
        using (var conn = Db.OpenReadOnly(workPath))
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT user_id, media_id, {StatusCase} FROM user_entry ORDER BY user_id";
            cmd.CommandTimeout = 900;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var u = (int)r.GetInt64(0);
                if (u != cur) { Flush(); cur = u; }
                if (crossRef.TryGetValue(r.GetInt64(1), out var id) && index.TryGetRow(id, out _)) entries.Add((id, r.GetInt32(2)));
            }
            Flush();
        }
        using (var conn = Db.OpenReadOnly(dumpPath))
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM series WHERE has_anime = 1 AND state = 'active'";
            cmd.CommandTimeout = 900;
            using var r = cmd.ExecuteReader();
            while (r.Read()) anime.Add(r.GetInt64(0));
        }
        if (useNextCache)
        {
            var tmp = $"{cachePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var w = new BinaryWriter(new BufferedStream(File.Create(tmp), 1 << 18)))
                {
                    w.Write(0x4E585432); w.Write(reference); w.Write(listed.Count);
                    foreach (var (id, cnt) in listed) { w.Write(id); w.Write(cnt); }
                    w.Write(anime.Count);
                    foreach (var id in anime) w.Write(id);
                }
                File.Move(tmp, cachePath, overwrite: true);
            }
            catch { try { File.Delete(tmp); } catch { } throw; }
        }
    }

    var missing = requests.Count(r => !lists.ContainsKey(r.User));
    if (missing > 0) throw new InvalidOperationException($"{missing} graded readers have no list in {workPath}.");
    var awareness = listed.ToDictionary(kv => kv.Key, kv => (double)kv.Value / Math.Max(1, reference));
    var shares = new StringBuilder("id\tlisted_share\treaders\n");
    foreach (var (id, cnt) in listed.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key))
        shares.Append(id).Append('\t').Append(RankMetrics.Csv((double)cnt / Math.Max(1, reference))).Append('\t').Append(cnt).Append('\n');
    var listedPath = Path.Combine(evalDir, "next-listed.tsv");
    var listedBytes = Encoding.UTF8.GetBytes(shares.ToString());
    File.WriteAllBytes(listedPath, listedBytes);
    EvalEnv.WriteJson(listedPath + ".json", new JsonObject
    {
        ["reserveSpec"] = activeReserveSpec, ["foldUsers"] = foldTag, ["referenceReaders"] = reference,
        ["indexIdDigest"] = IndexIdDigest(), ["listedSha256"] = Convert.ToHexString(SHA256.HashData(listedBytes)).ToLowerInvariant(),
    });
    Console.WriteLine($"next     : {reference} reference readers, {awareness.Count} titles on a list, {awareness.Values.Count(a => a >= householdShare)} household (listed by >= {householdShare:P0}), {anime.Count} with an anime ({clock.Elapsed.TotalSeconds:F1}s{(cacheHit ? ", cached ref" : "")})");
    return new(awareness, Math.Max(2, reference), lists, anime, householdShare);
}

void ReportNext()
{
    static double MeanOf(IEnumerable<double> values) { var d = values.Where(v => !double.IsNaN(v)).ToList(); return d.Count == 0 ? double.NaN : d.Average(); }
    static string Num(double v) => double.IsNaN(v) ? "-" : v.ToString("F3", CultureInfo.InvariantCulture);
    static string Pct(double v) => double.IsNaN(v) ? "-" : v.ToString("P1", CultureInfo.InvariantCulture);

    var scored = rows.Where(r => r.Next is not null).ToList();
    Console.WriteLine($"\nNEXT-READ GRADER, labels: does the page find what this reader went on to read or plans to read\n{"variant",-24}{$"nDCG@{limit}",9}{"tnDCG",8}{"nicheR",8}{"mainR",8}{"want",8}{"wantN",8}{"wantT",8}{$"plan@{pageSize}",9}{"planN",8}\n{new string('-', 98)}");
    foreach (var row in scored)
    {
        var c = row.Next!.Columns;
        Console.WriteLine($"{row.Name,-24}{Num(row.Ndcg.Average()),9}{Num(MeanOf(c["tndcg"])),8}{Num(MeanOf(c["nicher"])),8}{Num(MeanOf(c["mainr"])),8}{Num(MeanOf(c["want"])),8}{Num(MeanOf(c["wantn"])),8}{Num(MeanOf(c["wantt"])),8}{Num(MeanOf(c["plan"])),9}{Num(MeanOf(c["plann"])),8}");
    }

    Console.WriteLine($"\nNEXT-READ GRADER, page: the top {pageSize} as the reader would meet them\n{"variant",-24}{"known",8}{"house",8}{"passed",8}{"hprec",8}{"above",8}{"anime",8}{"dropped",9}{"top1k",8}{"overlap",9}{"onshelf",9}\n{new string('-', 107)}");
    foreach (var row in scored)
    {
        var c = row.Next!.Columns;
        Console.WriteLine($"{row.Name,-24}{Pct(MeanOf(c["known"])),8}{Pct(MeanOf(c["house"])),8}{Pct(MeanOf(c["passed"])),8}{Pct(row.Next.HouseholdPrecision),8}{Pct(MeanOf(c["above"])),8}{Pct(MeanOf(c["anime"])),8}{Pct(MeanOf(c["dropped"])),9}{Pct(MeanOf(c["top1k"])),8}{Pct(MeanOf(c["overlap"])),9}{Pct(MeanOf(c["onshelf"])),9}");
    }
    var own = NextScorer.OwnLists(next!, index, requests, pageSize);
    Console.WriteLine($"{"(readers' own lists)",-24}{Pct(own.Known),8}{Pct(own.House),8}{"-",8}{"-",8}{Pct(own.Above),8}{Pct(own.Anime),8}{"-",9}{Pct(own.Top1k),8}{Pct(own.Overlap),9}{"-",9}");

    Console.WriteLine($"\nNEXT-READ LABEL DECOMPOSITION (held-out reads vs plan-to-read vs discovery-only)\n{"variant",-24}{"readN@40",9}{"readN@20",9}{"readN@10",9}{"wantN50",9}{"wantN",8}{"readNew",9}{"wantNew",9}{"affHit",8}{"passExp",9}{"short",7}\n{new string('-', 110)}");
    foreach (var row in scored)
    {
        var c = row.Next!.Columns;
        Console.WriteLine($"{row.Name,-24}{Num(MeanOf(c["readn"])),9}{Num(MeanOf(c["readn20"])),9}{Num(MeanOf(c["readn10"])),9}{Num(MeanOf(c["wantn50"])),9}{Num(MeanOf(c["wantn"])),8}{Num(MeanOf(c["readn_new"])),9}{Num(MeanOf(c["wantn_new"])),9}{Pct(MeanOf(c["aff_hit"])),8}{Pct(MeanOf(c["passed_exp"])),9}{Pct(MeanOf(c["shortage"])),7}");
    }

    var keys = RequestKeys.Of(requests);
    var shelfHousehold = requests.Select(r => (double)r.Seeds.Count(next!.Household) / Math.Max(1, r.Seeds.Count)).ToArray();
    bool hasManhwa = index.TryGetTypeId("manhwa", out var manhwaType), hasManhua = index.TryGetTypeId("manhua", out var manhuaType);
    bool hasRomance = index.TryGetGenreId("Romance", out var romanceGenre), hasAction = index.TryGetGenreId("Action", out var actionGenre);
    var easeSeedSet = ReadEaseSeedIds(easePathOverride ?? Path.Combine(configDir, "ease-table.db"));

    var readers = new StringBuilder("key\tseeds\theld_out\tplanned\tseed_household\tseed_median_listed\treader_cluster\tmanhwa_share\tmanhua_share\tromance_share\taction_share\trom_manhwa_seeds\tact_manhwa_seeds\tease_seed_cov\ttaste_seed_cov\tshelf_len\n");
    for (var i = 0; i < requests.Count; i++)
    {
        var req = requests[i];
        var shares = req.Seeds.Select(next!.AwarenessOf).Order().ToList();
        var nSeeds = Math.Max(1, req.Seeds.Count);
        int manhwa = 0, manhua = 0, rom = 0, act = 0, romManhwa = 0, actManhwa = 0, easeCov = 0, tasteCov = 0;
        foreach (var sid in req.Seeds)
        {
            if (easeSeedSet.Contains(sid)) easeCov++;
            if (!index.TryGetRow(sid, out var srow)) continue;
            if (index.HasTasteAt(srow)) tasteCov++;
            bool isMw = hasManhwa && index.TypeAt(srow) == manhwaType, isMu = hasManhua && index.TypeAt(srow) == manhuaType;
            if (isMw) manhwa++; if (isMu) manhua++;
            bool isRom = false, isAct = false;
            foreach (var g in index.GenresAt(srow)) { if (hasRomance && g == romanceGenre) isRom = true; if (hasAction && g == actionGenre) isAct = true; }
            if (isRom) rom++; if (isAct) act++;
            if (isRom && isMw) romManhwa++; if (isAct && isMw) actManhwa++;
        }
        readers.Append(keys[i]).Append('\t').Append(req.Seeds.Count).Append('\t').Append(req.Positives.Count).Append('\t')
            .Append(next.Lists[req.User].Planned.Count).Append('\t').Append(RankMetrics.Csv(shelfHousehold[i])).Append('\t')
            .Append(RankMetrics.Csv(shares.Count == 0 ? 0 : shares[shares.Count / 2])).Append('\t').Append(UserReserve.ClusterToken(req.User)).Append('\t')
            .Append(RankMetrics.Csv((double)manhwa / nSeeds)).Append('\t').Append(RankMetrics.Csv((double)manhua / nSeeds)).Append('\t')
            .Append(RankMetrics.Csv((double)rom / nSeeds)).Append('\t').Append(RankMetrics.Csv((double)act / nSeeds)).Append('\t')
            .Append(romManhwa).Append('\t').Append(actManhwa).Append('\t').Append(RankMetrics.Csv((double)easeCov / nSeeds)).Append('\t')
            .Append(RankMetrics.Csv((double)tasteCov / nSeeds)).Append('\t').Append(req.Seeds.Count).Append('\n');
    }
    File.WriteAllText(Path.Combine(artifactsDir, "eval", "next-readers.tsv"), readers.ToString());
    File.WriteAllText(Path.Combine(artifactsDir, "eval", "next-readers.requests.json"), requestDigest.Json());

    if (strata)
    {
        var order = Enumerable.Range(0, requests.Count).OrderBy(i => shelfHousehold[i]).ToList();
        var third = Math.Max(1, order.Count / 3);
        (string Name, List<int> Members)[] groups = [("niche shelf", order.Take(third).ToList()), ("middle", order.Skip(third).Take(order.Count - (2 * third)).ToList()), ("mainstream shelf", order.Skip(order.Count - third).ToList())];
        Console.WriteLine($"\n{"shelf",-18}{"variant",-24}{"n",5}{"own",7}{"wantN",8}{"wantT",8}{"house",8}{"passed",8}{"above",8}{"overlap",9}\n{new string('-', 103)}");
        foreach (var (name, members) in groups)
        {
            if (members.Count == 0) continue;
            var ownShare = members.Average(i => shelfHousehold[i]);
            foreach (var row in scored)
            {
                var c = row.Next!.Columns;
                Console.WriteLine($"{name,-18}{row.Name,-24}{members.Count,5}{Pct(ownShare),7}{Num(MeanOf(members.Select(i => c["wantn"][i]))),8}{Num(MeanOf(members.Select(i => c["wantt"][i]))),8}{Pct(MeanOf(members.Select(i => c["house"][i]))),8}{Pct(MeanOf(members.Select(i => c["passed"][i]))),8}{Pct(MeanOf(members.Select(i => c["above"][i]))),8}{Pct(MeanOf(members.Select(i => c["overlap"][i]))),9}");
            }
        }
    }
    if (scored.Count > 1)
        Console.WriteLine($"  paired stats: python distribution/eval-compare.py {scored[1].Name} {scored[0].Name} next-wantn wantN\n                (next-<column> for any of: {string.Join(", ", NextScorer.Metrics)})");
}

static double Median(List<double> values) { var sorted = values.Order().ToList(); return sorted[sorted.Count / 2]; }

static HashSet<long> ReadEaseSeedIds(string path)
{
    var set = new HashSet<long>();
    if (!File.Exists(path)) return set;
    try
    {
        using var conn = Db.OpenReadOnly(path);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT seed_id FROM weight";
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetInt64(0));
    }
    catch (SqliteException) { }
    return set;
}

static IReadOnlyList<RankedRecommendationPick> SpreadCompact(IReadOnlyList<RankedRecommendationPick> ranked)
{
    const int franchiseSpacing = 8;
    if (ranked.Count < 2) return ranked;
    var pending = new LinkedList<RankedRecommendationPick>(ranked);
    var ordered = new List<RankedRecommendationPick>(ranked.Count);
    var lastPos = new Dictionary<int, int>();
    while (pending.Count > 0)
    {
        LinkedListNode<RankedRecommendationPick>? chosen = null, fallback = null;
        for (var node = pending.First; node is not null; node = node.Next)
        {
            if (node.Value.LaneFloor > ordered.Count) continue;
            fallback ??= node;
            if (node.Value.FranchiseId is not { } fr || !lastPos.TryGetValue(fr, out var last) || ordered.Count - last >= franchiseSpacing)
            { chosen = node; break; }
        }
        chosen ??= fallback ?? pending.First!;
        pending.Remove(chosen);
        if (chosen.Value.FranchiseId is { } cfr) lastPos[cfr] = ordered.Count;
        ordered.Add(chosen.Value);
    }
    return ordered;
}

static string? CommonTableLeak(string path, HashSet<int> graded, string? requiredReserve = null, int foldIndex = -1, int foldCount = 0)
{
    if (!File.Exists(path)) return $"no page-share table at {path}.";
    string? trainingFold = null, tableReserve = null;
    var header = new byte[16];
    using (var s = File.OpenRead(path)) s.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
    if (Encoding.ASCII.GetString(header).StartsWith("SQLite format 3", StringComparison.Ordinal))
    {
        try
        {
            using var conn = Db.OpenReadOnly(path);
            var m = Db.ReadMeta(conn);
            trainingFold = m.GetValueOrDefault("trainingFold");
            tableReserve = m.GetValueOrDefault("reserveSpec");
        }
        catch (SqliteException) { trainingFold = null; }
        if (string.Equals(trainingFold, "all", StringComparison.OrdinalIgnoreCase))
            return $"the page-share table at {path} has meta.trainingFold 'all': its pages came from every reader, the graded ones included.";
    }

    var foldUsers = trainingFold is not null && trainingFold.StartsWith("readers ", StringComparison.Ordinal) ? trainingFold["readers ".Length..] : null;
    var sidecar = path + ".provenance.json";
    if (File.Exists(sidecar))
    {
        var about = JsonNode.Parse(File.ReadAllText(sidecar));
        tableReserve ??= about?["reserveSpec"]?.GetValue<string>();
        if (requiredReserve is not null && !string.Equals(tableReserve ?? "none", requiredReserve, StringComparison.Ordinal))
            return $"the page-share table at {path} declares reserveSpec '{tableReserve ?? "none"}', expected '{requiredReserve}'.";
        if (requiredReserve is not null && about?["artifactReserves"] is JsonObject artRes)
            foreach (var kv in artRes)
                if (kv.Value?.GetValue<string>() is { } val && val is not ("off" or "absent") && !string.Equals(val, requiredReserve, StringComparison.Ordinal))
                    return $"the page-share table at {path} used {kv.Key} artifact with reserveSpec '{val}', expected '{requiredReserve}'.";
        if (foldCount > 0 && about?["artifactFolds"] is JsonObject artFolds)
            foreach (var kv in artFolds)
            {
                var val = kv.Value?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(val) || val is "off" or "absent") continue;
                if (val.Equals("all", StringComparison.OrdinalIgnoreCase))
                    return $"the page-share table at {path} used {kv.Key} artifact with trainingFold 'all' (includes graded fold {foldIndex}/{foldCount}).";
                var tokens = val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var parsed = new HashSet<int>();
                var allInts = tokens.All(t => int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var f) && (parsed.Add(f) || true));
                if (!allInts || !Db.HoldsOut(parsed, foldIndex, foldCount))
                    return $"the page-share table at {path} used {kv.Key} artifact trained on folds '{val}', which does not hold out graded fold {foldIndex}/{foldCount}.";
            }
        if (about?["readerIds"] is JsonArray ids)
        {
            var shared = ids.Count(id => id is not null && graded.Contains(id.GetValue<int>()));
            return shared == 0 ? null : $"{shared} of the {graded.Count} graded readers made pages for the page-share table at {path} ({Path.GetFileName(sidecar)}).";
        }
        foldUsers = about?["foldUsers"]?.GetValue<string>() ?? foldUsers;
    }
    else if (requiredReserve is not null && !string.Equals(tableReserve ?? "none", requiredReserve, StringComparison.Ordinal))
        return $"the page-share table at {path} declares reserveSpec '{tableReserve ?? "none"}', expected '{requiredReserve}'.";

    if (foldUsers is not null && EvalCli.TryParseFold(foldUsers, out var fold, out var count))
    {
        var shared = graded.Count(u => UserFold.Of(u, count) == fold);
        return shared == 0 ? null : $"the page-share table at {path} came from readers of fold {fold}/{count}, which holds {shared} of the {graded.Count} graded readers.";
    }
    return $"nothing says which readers made the page-share table at {path}: it needs {Path.GetFileName(sidecar)} listing them or a .db from one fold of readers.";
}

file readonly record struct FeelRow(double Demographic, double Format, double Publisher, double Era, double TagTree, double Franchise);

file sealed class FeelIndex(VectorIndex index, Dictionary<int, int[]> tagPath, HashSet<int> demoTags, HashSet<int> fmtTags, Dictionary<long, int[]> publishers, Dictionary<long, int> decade)
{
    public static FeelIndex Build(string dumpPath, VectorIndex index)
    {
        var clock = Stopwatch.StartNew();
        Dictionary<string, int> segments = new(StringComparer.Ordinal), pubIds = new(StringComparer.OrdinalIgnoreCase);
        var tagPath = new Dictionary<int, int[]>(2600);
        HashSet<int> demo = [], fmt = [];
        var publishers = new Dictionary<long, int[]>(index.Count);
        var decade = new Dictionary<long, int>(index.Count);

        using var conn = Db.OpenReadOnly(dumpPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, tags_v2, publishers, published_start_date, published_start_date_is_estimated, year FROM series WHERE state = 'active' AND rating IS NOT NULL AND type != 'novel'";
        cmd.CommandTimeout = 900;
        using var r = cmd.ExecuteReader();
        var rows = 0;
        while (r.Read())
        {
            var id = r.GetInt64(0);
            if (++rows % 20_000 == 0) Console.Write($"\r  feel index: {rows:N0} rows   ");
            if (!r.IsDBNull(1)) CollectTags(r.GetString(1), segments, tagPath, demo, fmt);
            if (!index.TryGetRow(id, out _)) continue;
            if (!r.IsDBNull(2) && CollectPublishers(r.GetString(2), pubIds) is { Length: > 0 } h) publishers[id] = h;
            var est = !r.IsDBNull(4) && r.GetInt64(4) != 0;
            int? sy = !est && !r.IsDBNull(3) && int.TryParse(r.GetString(3).AsSpan(0, Math.Min(4, r.GetString(3).Length)), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : r.IsDBNull(5) ? null : (int)r.GetInt64(5);
            if (sy is >= 1900 and <= 2030) decade[id] = sy.Value / 10;
        }
        Console.Write("\r".PadRight(48) + "\r");
        Console.WriteLine($"feel     : {tagPath.Count} tags ({demo.Count} demographic, {fmt.Count} format), {publishers.Count:N0} with a house, {decade.Count:N0} dated ({clock.Elapsed.TotalSeconds:F0}s)");
        return new(index, tagPath, demo, fmt, publishers, decade);
    }

    public FeelRow Measure(IReadOnlyList<long> seeds, IReadOnlyList<long> picks)
    {
        if (picks.Count == 0) return new(double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
        HashSet<int> seedDemo = [], seedFmt = [], seedHouses = [], seedFr = [];
        List<int> seedDecades = [], seedTags = [];
        foreach (var s in seeds)
        {
            foreach (var t in TagsOf(s)) { if (demoTags.Contains(t)) seedDemo.Add(t); if (fmtTags.Contains(t)) seedFmt.Add(t); seedTags.Add(t); }
            if (publishers.TryGetValue(s, out var h)) seedHouses.UnionWith(h);
            if (decade.TryGetValue(s, out var d)) seedDecades.Add(d);
            if (index.TryGetRow(s, out var sr) && index.FranchiseAt(sr) != VectorIndex.Unknown) seedFr.Add(index.FranchiseAt(sr));
        }
        int dHit = 0, dSeen = 0, fHit = 0, fSeen = 0, pHit = 0, pSeen = 0, tSeen = 0, frHit = 0;
        double tSum = 0;
        var eraGaps = new List<double>();
        foreach (var pick in picks)
        {
            bool hasD = false, matchD = false, hasF = false, matchF = false;
            double distSum = 0; int distCnt = 0;
            foreach (var tag in TagsOf(pick))
            {
                if (demoTags.Contains(tag)) { hasD = true; matchD |= seedDemo.Contains(tag); }
                if (fmtTags.Contains(tag)) { hasF = true; matchF |= seedFmt.Contains(tag); }
                if (seedTags.Count > 0 && tagPath.TryGetValue(tag, out var path))
                {
                    var nearest = int.MaxValue;
                    foreach (var st in seedTags) if (tagPath.TryGetValue(st, out var sp)) nearest = Math.Min(nearest, Distance(path, sp));
                    if (nearest != int.MaxValue) { distSum += nearest; distCnt++; }
                }
            }
            if (hasD) { dSeen++; if (matchD) dHit++; }
            if (hasF) { fSeen++; if (matchF) fHit++; }
            if (publishers.TryGetValue(pick, out var ph) && seedHouses.Count > 0) { pSeen++; if (ph.Any(seedHouses.Contains)) pHit++; }
            if (decade.TryGetValue(pick, out var pd) && seedDecades.Count > 0) eraGaps.Add(seedDecades.Min(d => Math.Abs(d - pd)));
            if (distCnt > 0) { tSum += distSum / distCnt; tSeen++; }
            if (index.TryGetRow(pick, out var pr) && index.FranchiseAt(pr) is var pfr and not VectorIndex.Unknown && seedFr.Contains(pfr)) frHit++;
        }
        return new(dSeen == 0 ? double.NaN : (double)dHit / dSeen, fSeen == 0 ? double.NaN : (double)fHit / fSeen, pSeen == 0 ? double.NaN : (double)pHit / pSeen, eraGaps.Count == 0 ? double.NaN : eraGaps.Average(), tSeen == 0 ? double.NaN : tSum / tSeen, (double)frHit / picks.Count);
    }

    private List<int> TagsOf(long id)
    {
        var tags = new List<int>();
        if (index.TryGetRow(id, out var row)) foreach (var (tid, _) in TagMath.Unpack(index.TagsAt(row))) tags.Add(tid);
        return tags;
    }

    private static int Distance(int[] a, int[] b) { int c = 0; while (c < a.Length && c < b.Length && a[c] == b[c]) c++; return a.Length + b.Length - (2 * c); }

    private static void CollectTags(string json, Dictionary<string, int> segments, Dictionary<int, int[]> tagPath, HashSet<int> demo, HashSet<int> fmt)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (var tag in doc.RootElement.EnumerateArray())
            {
                if (tag.ValueKind != JsonValueKind.Object || !tag.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out var tid)
                    || tagPath.ContainsKey(tid) || !tag.TryGetProperty("name_path", out var pEl) || pEl.GetString() is not { Length: > 0 } path) continue;
                var parts = path.Split(" > ", StringSplitOptions.TrimEntries);
                var enc = new int[parts.Length];
                for (var i = 0; i < parts.Length; i++) { var pref = string.Join(" > ", parts, 0, i + 1); if (!segments.TryGetValue(pref, out var code)) segments[pref] = code = segments.Count; enc[i] = code; }
                tagPath[tid] = enc;
                if (path.StartsWith("Audience Demographics", StringComparison.Ordinal)) demo.Add(tid);
                else if (path.StartsWith("Work Info > Publication Medium", StringComparison.Ordinal) || path.StartsWith("Work Info > Page Layout", StringComparison.Ordinal)) fmt.Add(tid);
            }
        }
        catch (JsonException) { }
    }

    private static int[] CollectPublishers(string json, Dictionary<string, int> ids)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var found = new List<int>();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("type", out var t) || !string.Equals(t.GetString(), "Original", StringComparison.OrdinalIgnoreCase)
                    || !e.TryGetProperty("name", out var n) || n.GetString() is not { Length: > 0 } house) continue;
                if (!ids.TryGetValue(house, out var code)) ids[house] = code = ids.Count;
                found.Add(code);
            }
            return found.Distinct().ToArray();
        }
        catch (JsonException) { return []; }
    }
}

file sealed record RequestDigest(string Digest, int Count, string Mode, string Labels, string Shelf, string Split, string Fold, double Holdout, string Reserve = "none", bool AppParity = false, int Limit = 40, int PageSize = 20)
{
    public static RequestDigest Of(IReadOnlyList<Request> requests, string mode, string labels, string shelf, string split, string fold, double holdout, string? panel, string reserve = "none", bool appParity = false, int limit = 40, int pageSize = 20)
    {
        var sb = new StringBuilder(panel is not null ? $"panel={Path.GetFileName(panel)}" : $"mode={mode};labels={labels}")
            .Append($";shelf={shelf};split={split};fold={fold};reserve={reserve};parity={(appParity ? '1' : '0')};limit={limit};page={pageSize};holdout={holdout.ToString("R", CultureInfo.InvariantCulture)}\n");
        var keys = RequestKeys.Of(requests);
        for (var i = 0; i < requests.Count; i++)
        {
            var r = requests[i];
            sb.Append(r.User).Append(':').Append(keys[i]).Append(':').AppendJoin(',', r.Positives.Keys.Order());
            if (r.MaxPublishDate is { } mp) sb.Append("|pub=").Append(mp.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            if (r.ExplicitExclude is { } ex) sb.Append("|exc=").AppendJoin(',', ex.Order());
            if ((r.MaxPublishDate is not null || r.ExplicitExclude is not null) && r.Scores is { Count: > 0 } sc)
                sb.Append("|sc=").AppendJoin(',', sc.OrderBy(k => k.Key).Select(kv => $"{kv.Key}:{kv.Value.ToString("R", CultureInfo.InvariantCulture)}"));
            sb.Append('\n');
        }
        return new(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant(), requests.Count, mode, labels, shelf, split, fold, holdout, reserve, appParity, limit, pageSize);
    }

    public string Json(string? runId = null)
    {
        var obj = new JsonObject { ["digest"] = Digest, ["requests"] = Count, ["mode"] = Mode, ["labels"] = Labels, ["shelfStatus"] = Shelf, ["split"] = Split, ["fold"] = Fold, ["reserveSpec"] = Reserve, ["appParity"] = AppParity, ["limit"] = Limit, ["pageSize"] = PageSize, ["holdout"] = Holdout };
        if (!string.IsNullOrWhiteSpace(runId)) obj["runId"] = runId;
        return obj.ToJsonString(EvalEnv.IndentedJson);
    }
}

file static class RequestKeys
{
    public static long[] Of(IReadOnlyList<Request> requests)
    {
        var taken = new HashSet<long>();
        var keys = new long[requests.Count];
        for (var i = 0; i < requests.Count; i++)
        {
            var key = requests[i].Seeds.Count == 1 ? requests[i].Seeds[0] : Hash(requests[i].Seeds);
            while (!taken.Add(key)) key++;
            keys[i] = key;
        }
        return keys;
    }

    private static long Hash(IReadOnlyList<long> seeds)
    {
        var hash = 14695981039346656037UL;
        foreach (var seed in seeds.Order())
            for (var s = 0; s < 64; s += 8) hash = (hash ^ (byte)(seed >> s)) * 1099511628211UL;
        return (long)(hash >> 1);
    }
}

file sealed class PoolDump : IDisposable
{
    public const string Columns = "request,id,label,route,poprank,score,semantic,genre,tag,author,quality,graph,coread,taste,distinct,avoid,ease,avoidtag,pct";
    private readonly BinaryWriter _rows;
    private readonly StreamWriter _requests;

    public PoolDump(string path)
    {
        _rows = new(new BufferedStream(File.Create(path), 1 << 20));
        _requests = new(path + ".requests.csv");
        _requests.WriteLine("request,kind,position,id,poprank,weight,reason");
        File.WriteAllText(path + ".columns", Columns);
    }

    public void Write(int request, Request source, IReadOnlyDictionary<long, double>? seedWeights, List<EmbeddingMath.CandidateFeatures> features, IReadOnlyList<MangaBakaRecommendation> picks, Func<long, long> rankOf) =>
        WriteCore(request, source, seedWeights, features, picks.Select(p => (long.Parse(p.ProviderId, CultureInfo.InvariantCulture),
            p.BecauseOfTitle is not null ? "feels" : p.AuthorMatch ? "author" : p.CoRead && p.CoReadWithTitle is not null ? "fans" : p.CoRead ? "readers" : p.CoRecommended ? "votes" : p.TasteMatch ? "taste" : "similar")), rankOf);

    public void WriteCompact(int request, Request source, IReadOnlyDictionary<long, double>? seedWeights, List<EmbeddingMath.CandidateFeatures> features, IReadOnlyList<RankedRecommendationPick> picks, Func<long, long> rankOf) =>
        WriteCore(request, source, seedWeights, features, picks.Select(p => (p.SeriesId,
            p.PrimaryFeelSeedId is not null ? "feels" : p.AuthorMatch ? "author" : p.CoRead && p.PrimaryCoReadSeedId is not null ? "fans" : p.CoRead ? "readers" : p.CoRecommended ? "votes" : p.TasteMatch ? "taste" : "similar")), rankOf);

    private void WriteCore(int request, Request source, IReadOnlyDictionary<long, double>? seedWeights, List<EmbeddingMath.CandidateFeatures> features, IEnumerable<(long Id, string Reason)> picks, Func<long, long> rankOf)
    {
        foreach (var f in features)
        {
            ReadOnlySpan<float> row = [request, f.Id, source.Positives.ContainsKey(f.Id) ? 1 : 0, f.Route, f.PopularityRank, (float)f.Score, (float)f.Semantic, (float)f.Genre, (float)f.Tag, (float)f.Author, (float)f.Quality, (float)f.Graph, (float)f.CoRead, (float)f.Taste, (float)f.Distinct, (float)f.Avoid, (float)f.Ease, (float)f.AvoidTag, (float)f.Percentile];
            _rows.Write(MemoryMarshal.AsBytes(row));
        }
        void Line(string kind, int pos, long id, double w, string reason)
        {
            var rk = rankOf(id);
            _requests.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{request},{kind},{pos},{id},{(rk == long.MaxValue ? 0 : rk)},{w:R},{reason}"));
        }
        for (var s = 0; s < source.Seeds.Count; s++) Line("seed", s, source.Seeds[s], seedWeights?.GetValueOrDefault(source.Seeds[s], 1.0) ?? 1.0, "");
        int l = 0, p = 0;
        foreach (var (id, gain) in source.Positives) Line("label", l++, id, gain, "");
        foreach (var (id, reason) in picks) Line("pick", p++, id, 0, reason);
    }

    public void Dispose() { _rows.Dispose(); _requests.Dispose(); }
}

file record Request(IReadOnlyList<long> Seeds, IReadOnlyDictionary<long, double>? Scores, Dictionary<long, double> Positives, IReadOnlyDictionary<long, double>? Avoid = null, IReadOnlyList<long>? Negatives = null, int User = -1)
{
    public Dictionary<long, char>? Listed { get; set; }
    public IReadOnlyList<long>? Shelf { get; set; }
    public IReadOnlyCollection<long>? ExplicitExclude { get; set; }
    public DateOnly? MaxPublishDate { get; set; }
}

file sealed record ReaderLists(HashSet<long> Finished, HashSet<long> Reading, HashSet<long> Planned, HashSet<long> Paused, HashSet<long> Dropped)
{
    public const int Completed = 0;
    public static ReaderLists From(List<(long Id, int Status)> entries)
    {
        var sets = Enumerable.Range(0, 5).Select(_ => new HashSet<long>()).ToArray();
        var best = new Dictionary<long, int>();
        foreach (var (id, st) in entries) if (st < 5 && (!best.TryGetValue(id, out var h) || st < h)) best[id] = st;
        foreach (var (id, st) in best) sets[st].Add(id);
        return new(sets[0], sets[1], sets[2], sets[3], sets[4]);
    }
    public bool Met(long id) => OnShelf(id) || Planned.Contains(id) || Dropped.Contains(id);
    public bool OnShelf(long id) => Finished.Contains(id) || Reading.Contains(id) || Paused.Contains(id);
}

file sealed record NextData(Dictionary<long, double> Awareness, int ReferenceReaders, Dictionary<int, ReaderLists> Lists, HashSet<long> Anime, double HouseholdShare)
{
    public double AwarenessOf(long id) => Awareness.GetValueOrDefault(id);
    public bool Household(long id) => AwarenessOf(id) >= HouseholdShare;
    public double Novelty(long id) => Math.Log(1.0 / Math.Max(AwarenessOf(id), 1.0 / ReferenceReaders)) / Math.Log(ReferenceReaders);
}

file sealed class NextScorer
{
    public static readonly string[] Metrics = ["tndcg", "nicher", "mainr", "want", "wantn", "wantt", "plan", "plann", "known", "house", "passed", "above", "anime", "dropped", "top1k", "overlap", "onshelf", "readn", "readn10", "readn20", "wantn50", "readn_new", "wantn_new", "aff_hit", "passed_exp", "shortage"];
    private readonly NextData _data;
    private readonly VectorIndex _index;
    private readonly int _limit, _page;
    private readonly List<long>[] _pages;
    private int _householdPicks, _householdChosen;

    public NextScorer(NextData data, VectorIndex index, IReadOnlyList<Request> requests, int limit, int page)
    {
        (_data, _index, _limit, _page) = (data, index, limit, page);
        _pages = new List<long>[requests.Count];
        Columns = Metrics.ToDictionary(m => m, _ => new double[requests.Count]);
    }

    public Dictionary<string, double[]> Columns { get; }
    public double HouseholdPrecision => _householdPicks == 0 ? double.NaN : (double)_householdChosen / _householdPicks;

    public void Measure(int i, Request request, List<long> ids)
    {
        var lists = _data.Lists[request.User];
        var median = MedianSeedAwareness(_data, request);
        bool OnShelf(long id) => !request.Positives.ContainsKey(id) && lists.OnShelf(id);
        var shown = ids.Where(id => !OnShelf(id)).ToList();
        var raw = ids.Take(_page).ToList();
        Columns["onshelf"][i] = raw.Count == 0 ? 0 : (double)raw.Count(OnShelf) / raw.Count;

        var heldOut = request.Positives.Keys.ToDictionary(id => id, _data.Novelty);
        Columns["tndcg"][i] = Columns["readn"][i] = RankMetrics.Ndcg(shown, heldOut, _limit);
        Columns["readn20"][i] = RankMetrics.Ndcg(shown, heldOut, Math.Min(20, _limit));
        Columns["readn10"][i] = RankMetrics.Ndcg(shown, heldOut, Math.Min(10, _limit));
        Columns["shortage"][i] = shown.Count < _limit ? 1.0 : 0.0;

        var niche = request.Positives.Keys.Where(id => _data.AwarenessOf(id) < median).ToHashSet();
        var main = request.Positives.Keys.Where(id => !niche.Contains(id)).ToHashSet();
        Columns["nicher"][i] = Recall(shown, niche, _limit);
        Columns["mainr"][i] = Recall(shown, main, _limit);

        var chosen = new HashSet<long>(request.Positives.Keys);
        chosen.UnionWith(lists.Planned);
        Columns["want"][i] = RankMetrics.Ndcg(shown, chosen.ToDictionary(id => id, _ => 1.0), _limit);
        Columns["wantn"][i] = RankMetrics.Ndcg(shown, chosen.ToDictionary(id => id, _data.Novelty), _limit);
        var want50 = new Dictionary<long, double>(chosen.Count);
        foreach (var id in lists.Planned) want50[id] = 0.5 * _data.Novelty(id);
        foreach (var id in request.Positives.Keys) want50[id] = _data.Novelty(id);
        Columns["wantn50"][i] = RankMetrics.Ndcg(shown, want50, _limit);

        HashSet<int> seedFr = [], seedCreators = [];
        var seedTypeCounts = new Dictionary<byte, int>();
        foreach (var sid in request.Seeds)
        {
            if (!_index.TryGetRow(sid, out var srow)) continue;
            if (_index.FranchiseAt(srow) is var fr and not VectorIndex.Unknown) seedFr.Add(fr);
            foreach (var a in _index.AuthorsAt(srow)) seedCreators.Add(a);
            foreach (var a in _index.ArtistsAt(srow)) seedCreators.Add(a);
            var st = _index.TypeAt(srow);
            seedTypeCounts[st] = seedTypeCounts.GetValueOrDefault(st) + 1;
        }
        bool IsAffinity(long id)
        {
            if (!_index.TryGetRow(id, out var r)) return false;
            if (_index.FranchiseAt(r) is var fr and not VectorIndex.Unknown && seedFr.Contains(fr)) return true;
            foreach (var a in _index.AuthorsAt(r)) if (seedCreators.Contains(a)) return true;
            foreach (var a in _index.ArtistsAt(r)) if (seedCreators.Contains(a)) return true;
            return false;
        }

        var readNew = heldOut.Where(kv => !IsAffinity(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        Columns["readn_new"][i] = readNew.Count == 0 ? double.NaN : RankMetrics.Ndcg(shown, readNew, _limit);
        var wantNew = chosen.Where(id => !IsAffinity(id)).ToDictionary(id => id, _data.Novelty);
        Columns["wantn_new"][i] = wantNew.Count == 0 ? double.NaN : RankMetrics.Ndcg(shown, wantNew, _limit);
        var shownHits = shown.Take(_limit).Where(chosen.Contains).ToList();
        Columns["aff_hit"][i] = shownHits.Count == 0 ? double.NaN : (double)shownHits.Count(IsAffinity) / shownHits.Count;
        var tail = chosen.Where(id => !_data.Household(id)).ToDictionary(id => id, _ => 1.0);
        Columns["wantt"][i] = tail.Count == 0 ? double.NaN : RankMetrics.Ndcg(shown, tail, _limit);

        if (lists.Planned.Count == 0) Columns["plan"][i] = Columns["plann"][i] = double.NaN;
        else
        {
            var unread = shown.Where(id => !request.Positives.ContainsKey(id)).Take(_page).ToList();
            Columns["plan"][i] = RankMetrics.Ndcg(unread, lists.Planned.ToDictionary(id => id, _ => 1.0), _page);
            Columns["plann"][i] = RankMetrics.Ndcg(unread, lists.Planned.ToDictionary(id => id, _data.Novelty), _page);
        }

        var page = _pages[i] = shown.Take(_page).ToList();
        if (page.Count == 0) { foreach (var m in (string[])["known", "house", "passed", "passed_exp", "above", "anime", "dropped", "top1k"]) Columns[m][i] = 0; return; }
        var household = page.Where(_data.Household).ToList();
        _householdPicks += household.Count;
        _householdChosen += household.Count(chosen.Contains);
        Columns["known"][i] = page.Average(_data.AwarenessOf);
        Columns["house"][i] = (double)household.Count / page.Count;
        Columns["passed"][i] = (double)household.Count(id => !chosen.Contains(id) && !lists.Met(id)) / page.Count;
        var minTypeSeeds = Math.Max(2, (int)Math.Ceiling(request.Seeds.Count * 0.10));
        var exposedTypes = seedTypeCounts.Where(kv => kv.Value >= minTypeSeeds).Select(kv => kv.Key).ToHashSet();
        Columns["passed_exp"][i] = (double)household.Count(id => !chosen.Contains(id) && !lists.Met(id) && _index.TryGetRow(id, out var hr) && exposedTypes.Contains(_index.TypeAt(hr))) / page.Count;
        Columns["above"][i] = (double)page.Count(id => _data.AwarenessOf(id) > median) / page.Count;
        Columns["anime"][i] = (double)page.Count(_data.Anime.Contains) / page.Count;
        Columns["dropped"][i] = (double)page.Count(lists.Dropped.Contains) / page.Count;
        Columns["top1k"][i] = (double)page.Count(id => InTop1k(_index, id)) / page.Count;
    }

    public void Finish()
    {
        var freq = PageFrequency();
        var others = _pages.Length - 1;
        for (var i = 0; i < _pages.Length; i++)
            Columns["overlap"][i] = _pages[i] is not { Count: > 0 } p || others <= 0 ? 0 : p.Average(id => (double)(freq[id] - 1) / others);
    }

    public Dictionary<long, int> PageFrequency()
    {
        var freq = new Dictionary<long, int>();
        foreach (var page in _pages) foreach (var id in page ?? []) freq[id] = freq.GetValueOrDefault(id) + 1;
        return freq;
    }

    public static (double Known, double House, double Above, double Anime, double Top1k, double Overlap) OwnLists(NextData data, VectorIndex index, IReadOnlyList<Request> requests, int page)
    {
        double known = 0, house = 0, above = 0, anime = 0, top1k = 0;
        Dictionary<long, double> mass = [], sq = [];
        foreach (var req in requests)
        {
            var own = req.Positives.Keys.ToList();
            var med = MedianSeedAwareness(data, req);
            known += own.Average(data.AwarenessOf); house += (double)own.Count(data.Household) / own.Count;
            above += (double)own.Count(id => data.AwarenessOf(id) > med) / own.Count;
            anime += (double)own.Count(data.Anime.Contains) / own.Count; top1k += (double)own.Count(id => InTop1k(index, id)) / own.Count;
            var finished = req.Seeds.Concat(own).Distinct().ToList();
            var ch = Math.Min(1.0, (double)page / finished.Count);
            foreach (var id in finished) { mass[id] = mass.GetValueOrDefault(id) + ch; sq[id] = sq.GetValueOrDefault(id) + (ch * ch); }
        }
        var n = requests.Count;
        return (known / n, house / n, above / n, anime / n, top1k / n, n < 2 ? 0 : mass.Sum(kv => (kv.Value * kv.Value) - sq[kv.Key]) / ((double)n * (n - 1)) / page);
    }

    private static double MedianSeedAwareness(NextData data, Request req) { var s = req.Seeds.Select(data.AwarenessOf).Order().ToList(); return s.Count == 0 ? 0 : s[s.Count / 2]; }
    private static bool InTop1k(VectorIndex idx, long id) => idx.TryGetRow(id, out var r) && idx.PopularityAt(r) is > 0 and <= 1000;
    private static double Recall(List<long> ids, HashSet<long> labels, int k) => labels.Count == 0 ? double.NaN : (double)ids.Take(k).Count(labels.Contains) / Math.Min(k, labels.Count);
}

file sealed class LossFunnel(int cutoff, int pageCutoff)
{
    public long TotalTargets, NotRetrieved, FlooredOut, FranchiseCollapsed, OutsideWindow, OutsidePreFameCutoff, DeferredByCap, DisplacedByLanes, RemovedByEdition, PushedBySpread, ShownTopLimit, ShownTopPage, ShownTop10;

    public void Record(IEnumerable<long> targets, RecommendationFunnelTrace trace, HashSet<long>? removedEditions, List<long>? preSpreadIds, List<long> finalIds)
    {
        HashSet<long> preFame = trace.PreFameTopIds.Take(cutoff).ToHashSet(), postFame = trace.PostFameTopIds.Take(cutoff).ToHashSet(),
            postLane = trace.PostLaneTopIds.Take(cutoff).ToHashSet(), preSpread = preSpreadIds is null ? postLane : preSpreadIds.Take(cutoff).ToHashSet(),
            finalCut = finalIds.Take(cutoff).ToHashSet(), pageCut = finalIds.Take(pageCutoff).ToHashSet(), top10Cut = finalIds.Take(10).ToHashSet();
        foreach (var id in targets)
        {
            TotalTargets++;
            if (finalCut.Contains(id)) { ShownTopLimit++; if (pageCut.Contains(id)) ShownTopPage++; if (top10Cut.Contains(id)) ShownTop10++; continue; }
            if (!trace.RetrievedIds.Contains(id)) NotRetrieved++;
            else if (!trace.ScoredIds.Contains(id)) FlooredOut++;
            else if (!trace.PostCollapseIds.Contains(id)) FranchiseCollapsed++;
            else if (!trace.WindowIds.Contains(id)) OutsideWindow++;
            else if (!preFame.Contains(id)) OutsidePreFameCutoff++;
            else if (!postFame.Contains(id)) DeferredByCap++;
            else if (!postLane.Contains(id)) DisplacedByLanes++;
            else if (removedEditions is not null && removedEditions.Contains(id)) RemovedByEdition++;
            else if (preSpread.Contains(id)) PushedBySpread++;
            else OutsidePreFameCutoff++;
        }
    }

    public void PrintSummary(string name)
    {
        if (TotalTargets == 0) return;
        string P(long n) => $"{n * 100.0 / TotalTargets:F1}%";
        Console.WriteLine($"  loss     : {name} ({TotalTargets:N0} targets): shown@{cutoff} {P(ShownTopLimit)} (@{pageCutoff} {P(ShownTopPage)}, @10 {P(ShownTop10)}) | lost: not_retrieved {P(NotRetrieved)}, floored {P(FlooredOut)}, collapsed {P(FranchiseCollapsed)}, window {P(OutsideWindow)}, score {P(OutsidePreFameCutoff)}, cap {P(DeferredByCap)}, lanes {P(DisplacedByLanes)}, edition {P(RemovedByEdition)}, spread {P(PushedBySpread)}");
    }

    public string ToJson(string name) => new JsonObject
    {
        ["variant"] = name, ["cutoff"] = cutoff, ["pageCutoff"] = pageCutoff, ["totalTargets"] = TotalTargets,
        ["shownTopLimit"] = ShownTopLimit, ["shownTopPage"] = ShownTopPage, ["shownTop10"] = ShownTop10,
        ["lost"] = new JsonObject
        {
            ["notRetrieved"] = NotRetrieved, ["flooredOut"] = FlooredOut, ["franchiseCollapsed"] = FranchiseCollapsed,
            ["outsideWindow"] = OutsideWindow, ["outsidePreFameCutoff"] = OutsidePreFameCutoff, ["deferredByCap"] = DeferredByCap,
            ["displacedByLanes"] = DisplacedByLanes, ["removedByEdition"] = RemovedByEdition, ["pushedBySpread"] = PushedBySpread,
        },
    }.ToJsonString(EvalEnv.IndentedJson);
}

file record ResultRow(string Name, double[] R10, double[] R20, double[] R40, double[] Ndcg, double[] Rr, double[] Named, double[] NegativeHit, double[][] TargetRecall, double Top1k, double Hit, double Popularity, double MillisecondsPerRequest, FeelRow? Feel, double[]? Fans = null, double Excess = double.NaN, double Overlap = double.NaN, NextScorer? Next = null);
file record JudgedRow(string Name, double[] Enjoy, double[] Feel, double[] Good, double[] Poor, double[] Ndcg, double[] Judged, double[] Insufficient, double[] Top1k, double[] Franchise, double Popularity);
file readonly record struct Judgement(int Feel, int Enjoy, bool Insufficient);
file record ShelfRow(string Name, double[] NearFeel, double[] NearGood, double[] NearPoor, double[] Judged, double Top1k, Dictionary<string, double> Kinds, Dictionary<string, IReadOnlyList<int>> Claims, List<int> FansNearer, List<int> BalancedFans, double MovedFans, double[]? Want = null, Dictionary<string, double>? Verdicts = null, Dictionary<string, IReadOnlyList<int>>? FeelByVerdict = null)
{
    public static readonly string[] VerdictNames = ["listed", "fits", "weak", "passed", "dropped", "unjudged", "onshelf"];
    public static readonly string[] FeelGroups = ["listed", "onshelf", "unlisted", "passed", "dropped"];
}

file static class Judgements
{
    public static Dictionary<(long Seed, long Candidate), Judgement> Load(string path, string rubric, ref string? judge)
    {
        var found = new Dictionary<(long, long), Judgement>();
        if (!File.Exists(path)) return found;
        using var conn = Db.OpenReadOnly(path);
        if (judge is null)
        {
            using var pick = conn.CreateCommand();
            pick.CommandText = "SELECT judge FROM judgement WHERE rubric = $rubric GROUP BY judge ORDER BY COUNT(*) DESC LIMIT 1";
            pick.Parameters.AddWithValue("$rubric", rubric);
            if ((judge = pick.ExecuteScalar() as string) is null) return found;
        }
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT seed_id, cand_id, feel, enjoy, insufficient FROM judgement WHERE judge = $judge AND rubric = $rubric";
        cmd.Parameters.AddWithValue("$judge", judge);
        cmd.Parameters.AddWithValue("$rubric", rubric);
        using var r = cmd.ExecuteReader();
        while (r.Read()) found[(r.GetInt64(0), r.GetInt64(1))] = new(r.IsDBNull(2) ? 0 : r.GetInt32(2), r.IsDBNull(3) ? 0 : r.GetInt32(3), r.GetInt32(4) != 0);
        return found;
    }
}

file static class Variants
{
    public static bool RunsEase(string name) => name.Split(':', 2)[0].ToLowerInvariant() is not ("noease" or "rail" or "railtaste" or "railcontent" or "textonly" or "popular" or "random" or "recency");

    public static Variant Parse(string spec)
    {
        var (name, overrides) = spec.Split(':', 2) is [var n, var rest] ? (n, rest) : (spec, "");
        var lower = name.ToLowerInvariant();
        bool textOnly = lower == "textonly", noCrowd = lower == "nocrowd" || textOnly;
        string? baseline = lower is "popular" or "random" or "recency" ? lower : null;
        double obscurity = 0, lanes = 0, diversity = 0, airedWeight = 0, airedRate = 1, priorWeight = 0;
        int airedMaxRank = 1000;
        bool coGraph = !noCrowd && lower != "nograph", coRead = !noCrowd && lower != "nocoread", scoreWeights = false;
        var graph = RecoGraphTuning.Default;
        var coReadTuning = CoReadTuning.Default;
        var reco = textOnly ? RecommenderTuning.Default with { UseFeelVectors = false } : RecommenderTuning.Default;
        var taste = lower == "notaste" || textOnly ? TasteVectorTuning.Default with { Weight = 0 } : TasteVectorTuning.Default;
        EmbeddingMath.Weights? weights = textOnly ? new EmbeddingMath.Weights() with { Genre = 0, Tag = 0, Author = 0, Quality = 0, Avoid = 0 } : lower == "noavoid" ? new EmbeddingMath.Weights() with { Avoid = 0 } : null;
        var ease = RunsEase(lower) ? EaseTuning.Default : EaseTuning.Default with { Weight = 0 };
        string? easePath = null, commonPath = null, priorPath = null;

        if (lower is "rail" or "railtaste" or "railcontent")
        {
            coGraph = lower == "rail"; coRead = false; diversity = 0.15;
            reco = reco with { UseFeelVectors = lower == "rail" };
            if (coGraph) graph = graph with { Weight = RecoGraphTuning.SingleSeedWeight };
            if (lower == "railcontent") taste = TasteVectorTuning.Default with { Weight = 0 };
        }

        foreach (var pair in overrides.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = pair.Split('=', 2);
            if (p.Length != 2) throw new InvalidOperationException($"Malformed override '{pair}' (want key=value).");
            string key = p[0].Trim().ToLowerInvariant(), val = p[1].Trim();
            double D() => double.Parse(val, CultureInfo.InvariantCulture);
            int I() => int.Parse(val, CultureInfo.InvariantCulture);
            bool B() => bool.Parse(val);
            bool Flag() => val is "1" or "true";
            switch (key)
            {
                case "diversity": diversity = D(); break;
                case "obscurity": obscurity = D(); break;
                case "seedweights": scoreWeights = val.Equals("score", StringComparison.OrdinalIgnoreCase); break;
                case "famecap": reco = reco with { FameCapRatio = D() }; break;
                case "calibration": reco = reco with { ShelfCalibration = D() }; break;
                case "lanes": lanes = D(); break;
                case "lanes2": reco = reco with { Lanes = D() }; break;
                case "lanes2min": reco = reco with { LanesMinShare = D() }; break;
                case "lanes2from": reco = reco with { LanesFrom = I() }; break;
                case "lanes2page": reco = reco with { LanesPage = I() }; break;
                case "lanes2fame": reco = reco with { LanesFame = Flag() }; break;
                case "lanes2max": reco = reco with { LanesMaxSides = I() }; break;
                case "lanes2held": reco = reco with { LanesHeldOnly = Flag() }; break;
                case "lanescluster": reco = reco with { LanesCluster = Flag() }; break;
                case "laneshybrid": reco = reco with { LanesHybrid = Flag() }; break;
                case "lanesclustermerge": reco = reco with { LanesClusterMerge = D() }; break;
                case "tasteclusterfoldin": taste = taste with { ClusterUserSolve = Flag() }; break;
                case "feelvectors": reco = reco with { UseFeelVectors = Flag() }; break;
                case "feelavoidfloor": reco = reco with { FeelAvoidFloor = D() }; break;
                case "feelminshare": reco = reco with { FeelMinSeedShare = D() }; break;
                case "calibrationjoint": reco = reco with { ShelfCalibrationJoint = Flag() }; break;
                case "famecappseudo": reco = reco with { FameCapPseudoSeeds = D() }; break;
                case "reasonshare": reco = reco with { MinReasonShare = D() }; break;
                case "cosinefloor": reco = reco with { CosineFloor = D() }; break;
                case "crowdbypassesfloor": reco = reco with { CrowdBypassesCosineFloor = B() }; break;
                case "genrerawsum": reco = reco with { GenreChannelIsRawSum = B() }; break;
                case "maxseedqueries": reco = reco with { MaxSeedQueries = I() }; break;
                case "seedselection": reco = reco with { SeedSelection = Enum.Parse<SeedSelection>(val, true) }; break;
                case "queryattribution": reco = reco with { QueryAttribution = Enum.Parse<QueryAttribution>(val, true) }; break;
                case "attributionmargin": reco = reco with { AttributionMargin = D() }; break;
                case "tagconsensus": reco = reco with { TagConsensusPower = D() }; break;
                case "tagstoryboost": reco = reco with { TagStoryCategoryBoost = D() }; break;
                case "tagnormpower": reco = reco with { TagCandidateNormPower = D() }; break;
                case "tagsharpening": reco = reco with { TagProfileSharpening = D() }; break;
                case "tasteweight": taste = taste with { Weight = D() }; break;
                case "tastemissing": taste = taste with { MissingShare = D() }; break;
                case "tastemininjected": taste = taste with { MinInjectedScore = D() }; break;
                case "tastemaxinjected": taste = taste with { MaxInjected = I() }; break;
                case "tasteusersolve": taste = taste with { UserSolve = B() }; break;
                case "tastesolvelambda": taste = taste with { UserSolveLambda = D() }; break;
                case "tastesolvealpha": taste = taste with { UserSolveAlpha = D() }; break;
                case "tasteseedqueries": taste = taste with { MaxSeedQueries = I() }; break;
                case "tasteclusters": taste = taste with { ClusterCount = I() }; break;
                case "tasteclustertemp": taste = taste with { ClusterTemp = D() }; break;
                case "tasteclustermin": taste = taste with { MinClusterSeeds = I() }; break;
                case "tasteclustershare": taste = taste with { MinClusterShare = D() }; break;
                case "tasteclustermerge": taste = taste with { ClusterMergeCosine = D() }; break;
                case "creditartists": reco = reco with { CreditsIncludeArtists = B() }; break;
                case "maxperfranchise": reco = reco with { MaxPerFranchise = I() }; break;
                case "excludeseedfranchise": reco = reco with { ExcludeSeedFranchise = B() }; break;
                case "tagformatboost": reco = reco with { TagFormatCategoryBoost = D() }; break;
                case "tagancestordecay": reco = reco with { TagAncestorDecay = D() }; break;
                case "tagancestorself": reco = reco with { TagAncestorIncludesSelf = B() }; break;
                case "avoidfloor": reco = reco with { AvoidFloor = D() }; break;
                case "maxavoidqueries": reco = reco with { MaxAvoidQueries = I() }; break;
                case "avoidblend": reco = reco with { AvoidBlend = Enum.Parse<AvoidBlend>(val, true) }; break;
                case "avoidtagminsupport": reco = reco with { AvoidTagMinSupport = I() }; break;
                case "avoidtagmargin": reco = reco with { AvoidTagMargin = D() }; break;
                case "avoidtagfloor": reco = reco with { AvoidTagFloor = D() }; break;
                case "avoidneutralize": reco = reco with { AvoidNeutralize = Enum.Parse<AvoidNeutralize>(val, true) }; break;
                case "avoidrelmargin": reco = reco with { AvoidRelativeMargin = D() }; break;
                case "avoidpopbuckets": reco = reco with { AvoidPopBuckets = I() }; break;
                case "avoidpopminbucket": reco = reco with { AvoidPopMinBucket = I() }; break;
                case "avoidzfloor": reco = reco with { AvoidZFloor = D() }; break;
                case "avoidzspan": reco = reco with { AvoidZSpan = D() }; break;
                case "avoidweight": weights = ApplyWeight(weights ?? new(), "avoid", val); break;
                case "attributionscale": reco = reco with { AttributionScale = Enum.Parse<AttributionScale>(val, true) }; break;
                case "easepath": easePath = val; break;
                case "commonweight": reco = reco with { CommonWeight = D() }; break;
                case "commonpower": reco = reco with { CommonPower = D() }; break;
                case "commonpath": commonPath = val; break;
                case "priorpath": priorPath = val; break;
                case "priorweight": priorWeight = D(); break;
                case "airedweight": airedWeight = D(); break;
                case "airedmaxrank": airedMaxRank = I(); break;
                case "airedrate": airedRate = D(); break;
                case "easeweight": ease = ease with { Weight = D() }; break;
                case "easenegative": ease = ease with { KeepNegative = B() }; break;
                case "easemaxinjected": ease = ease with { MaxInjected = I() }; break;
                case "easeminseeds": ease = ease with { MinSeeds = I() }; break;
                case "easemininjected": ease = ease with { MinInjectedScore = D() }; break;
                default:
                    if (key.StartsWith("coread", StringComparison.Ordinal) && key.Length > 6)
                        coReadTuning = key[6..] switch { "weight" => coReadTuning with { Weight = D() }, "minstrength" => coReadTuning with { MinStrength = D() }, "maxinjected" => coReadTuning with { MaxInjected = I() }, "mininjectedscore" => coReadTuning with { MinInjectedScore = D() }, _ => throw new InvalidOperationException($"Unknown co-read tuning key 'coread{key[6..]}'.") };
                    else if (key.StartsWith("graph", StringComparison.Ordinal) && key.Length > 5)
                        graph = key[5..] switch { "weight" => graph with { Weight = D() }, "degreepenalty" => graph with { DegreePenalty = D() }, "degreesmoothing" => graph with { DegreeSmoothing = D() }, "minvotes" => graph with { MinVotes = I() }, "maxinjected" => graph with { MaxInjected = I() }, "mininjectedscore" => graph with { MinInjectedScore = D() }, _ => throw new InvalidOperationException($"Unknown graph tuning key 'graph{key[5..]}'.") };
                    else if (key.StartsWith('w') && key.Length > 1)
                        weights = ApplyWeight(weights ?? new(), key[1..], val);
                    else throw new InvalidOperationException($"Unknown key '{key}'.");
                    break;
            }
        }
        return new(name, weights, diversity, graph, coGraph, coReadTuning, coRead, reco, scoreWeights, taste, ease, easePath, obscurity, commonPath, airedWeight, airedMaxRank, airedRate, baseline, priorPath, priorWeight, lanes);
    }

    private static EmbeddingMath.Weights ApplyWeight(EmbeddingMath.Weights w, string key, string value)
    {
        var d = double.Parse(value, CultureInfo.InvariantCulture);
        return key switch
        {
            "semantic" => w with { Semantic = d }, "genre" => w with { Genre = d }, "tag" => w with { Tag = d },
            "author" => w with { Author = d }, "quality" => w with { Quality = d }, "obscurity" => w with { Obscurity = d },
            "graph" => w with { Graph = d }, "coread" => w with { CoRead = d }, "distinct" => w with { Distinct = d },
            "avoid" => w with { Avoid = d }, _ => throw new InvalidOperationException($"Unknown hybrid weight 'w{key}'."),
        };
    }
}

file sealed record Variant(string Name, EmbeddingMath.Weights? Weights, double Diversity, RecoGraphTuning Graph, bool CoGraph, CoReadTuning CoReadTuning, bool CoRead, RecommenderTuning Recommender, bool ScoreWeights, TasteVectorTuning Taste, EaseTuning Ease, string? EasePath, double Obscurity = 0, string? CommonPath = null, double AiredWeight = 0, int AiredMaxRank = 1000, double AiredRate = 1, string? Baseline = null, string? PriorPath = null, double PriorWeight = 0, double Lanes = 0);
