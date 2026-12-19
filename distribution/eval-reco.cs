#:project ../src/Maki.Metadata/Maki.Metadata.csproj
#:project EvalCommon/EvalCommon.csproj

using System.Diagnostics;
using System.Globalization;
using System.Text;
using EvalCommon;
using Maki.Core.Configuration;
using Maki.Core.Recommendations;
using Maki.Metadata.CoRead;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.RecoGraph;
using Maki.Metadata.Taste;

EvalEnv.Init(enableJsonReflection: true);

var configDir = EvalEnv.ConfigDir();
var (dumpPath, vectorPath, dbPath) = (Path.Combine(configDir, "mangabaka.db"), Path.Combine(configDir, "embeddings.db"), Path.Combine(configDir, "maki.db"));
foreach (var (label, path) in new[] { ("dump", dumpPath), ("vector index", vectorPath) })
    if (!File.Exists(path)) { Console.WriteLine($"error: no {label} at {path}"); return 2; }

string mode = "spread", dialTag = "";
int limit = 40, profileCount = 24, librarySize = 60, coreSize = 8, minChapters = 5, rngSeed = 20260824, dialCount = 5;
double diversity = 0.0, dialMinShare = 0.05;
bool useRealProfile = false;
int? userId = null;
var variantArgs = new List<string>();

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "spread" or "loo": mode = args[i]; break;
        case "dial": mode = args[i]; dialTag = args[++i]; dialCount = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "dial-pick": mode = args[i]; dialMinShare = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--limit": limit = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--profiles": profileCount = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--library": librarySize = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--core": coreSize = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--diversity": diversity = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-chapters": minChapters = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--real": useRealProfile = true; break;
        case "--seed": rngSeed = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--user": userId = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        default: variantArgs.Add(args[i]); break;
    }
}

var variants = variantArgs.Count > 0 ? variantArgs.Select(Variants.Parse).ToList() : [Variants.Parse("uniform"), Variants.Parse("default")];
var modelKind = Db.ReadEmbeddingModel(dbPath) ?? "base";
var cacheDir = Path.Combine(configDir, "cache");
var options = new EmbeddingOptions(Path.Combine(configDir, "models"), vectorPath, cacheDir, EmbeddingModelProfile.Resolve(modelKind)) { Enabled = true };
var dumpOptions = new MangaBakaDumpOptions(dumpPath, cacheDir);

Console.WriteLine($"config   : {configDir}\nmodel    : {modelKind} ({options.Model.Version}, {options.Dimensions} dims)\nmode     : {mode}\nlimit    : top {limit} per profile, diversity {diversity:F2}\n");

var store = new EmbeddingStore(options);
var tastePath = Path.Combine(configDir, "taste-vectors.db");
var cache = new VectorIndexCache(options, dumpOptions, new ConsoleLogger<VectorIndexCache>(), new TasteVectorOptions(tastePath, cacheDir));
Console.WriteLine(File.Exists(tastePath) ? $"taste    : {tastePath}" : "taste    : no behavioural vectors installed - that channel is off in every variant.");
var graphCache = new RecoGraphCache(new RecoGraphOptions(Path.Combine(configDir, "reco-edges.db"), cacheDir), new ConsoleLogger<RecoGraphCache>());
var coReadCache = new CoReadCache(new CoReadOptions(Path.Combine(configDir, "coread-edges.db"), cacheDir), new ConsoleLogger<CoReadCache>());
var recommenders = new Dictionary<(RecoGraphTuning, CoReadTuning, RecommenderTuning), SemanticRecommender>();
SemanticRecommender RecommenderFor(RecoGraphTuning g, CoReadTuning cr, RecommenderTuning r) =>
    recommenders.TryGetValue((g, cr, r), out var found) ? found : recommenders[(g, cr, r)] = new(options, dumpOptions, store, cache, graphCache, g, coReadCache, cr, new ConsoleLogger<SemanticRecommender>(), r);

var warm = Stopwatch.StartNew();
if (await cache.GetAsync() is not { } index) { Console.WriteLine("error: the vector index is empty - nothing embedded yet."); return 1; }
Console.WriteLine($"index    : {index.Count} series, built in {warm.Elapsed.TotalSeconds:F1}s\n");

var today = DateOnly.FromDateTime(DateTime.UtcNow);
return mode switch { "loo" => await RunLeaveOneOut(), "dial" => await RunDial(), "dial-pick" => await RunDialPick(), _ => await RunSpread() };

(int User, Profile Profile)? LoadRealProfile(string modeLabel)
{
    if (!File.Exists(dbPath)) { Console.WriteLine($"error: no database at {dbPath} - {modeLabel} needs an installed library."); return null; }
    var chosen = userId ?? History.BusiestUser(dbPath);
    if (chosen is null) { Console.WriteLine("error: no user in the database has any completed reading."); return null; }
    return (chosen.Value, History.Load(dbPath, chosen.Value));
}

async Task<int> RunSpread()
{
    List<Profile> profiles;
    if (useRealProfile)
    {
        if (LoadRealProfile("--real") is not var (chosen, real)) return File.Exists(dbPath) ? 1 : 2;
        var known = real.Entries.Where(e => index.TryGetRow(e.MangaBakaId, out _)).ToList();
        if (known.Count == 0) { Console.WriteLine("error: none of this user's read series are in the vector index."); return 1; }
        profiles = [new($"user-{chosen}", known)];
        var weightedCount = known.Count(e => Math.Abs(TasteWeights.Weight(e.Signal, today, TasteTuning.Default) - TasteWeights.Neutral) > 1e-9);
        Console.WriteLine($"profiles : the installed library for user {chosen}\n  {known.Count} series with reading history and a vector ({real.Entries.Count - known.Count} read but not in the index, {weightedCount} weighted off neutral)\n");
    }
    else
    {
        profiles = Synthetic.Build(index, store, profileCount, librarySize, coreSize, rngSeed);
        if (profiles.Count == 0) { Console.WriteLine("error: could not build synthetic profiles - the index has too few rows."); return 1; }
        Console.WriteLine($"profiles : {profiles.Count} synthetic, {librarySize} titles each ({coreSize} read to the end, the rest barely touched)\n");
    }

    var rows = new List<SpreadRow>();
    List<HashSet<long>>? baselinePicks = null;
    foreach (var v in variants)
    {
        var clock = Stopwatch.StartNew();
        var picks = new List<HashSet<long>>();
        List<double> genres = [], authors = [], tags = [], cohesion = [], overlap = [], coRec = [], coRead = [], popularity = [];
        int weighted = 0; double minW = double.NaN, maxW = double.NaN;

        for (var i = 0; i < profiles.Count; i++)
        {
            var applied = SeedWeights(profiles[i], v.Tuning);
            if (i == 0 && applied.Count > 0) (weighted, minW, maxW) = (applied.Count, applied.Values.Min(), applied.Values.Max());
            var result = await Recommend(profiles[i], v, null);
            var ids = result.Select(r => long.Parse(r.ProviderId, CultureInfo.InvariantCulture)).ToHashSet();
            picks.Add(ids);
            coRec.Add(result.Count == 0 ? 0 : (double)result.Count(r => r.CoRecommended) / result.Count);
            coRead.Add(result.Count == 0 ? 0 : (double)result.Count(r => r.CoRead) / result.Count);
            var ranks = ids.Where(id => index.TryGetRow(id, out _)).Select(id => { index.TryGetRow(id, out var row); return index.PopularityAt(row); }).Where(r => r != VectorIndex.Unknown && r > 0).Order().ToList();
            if (ranks.Count > 0) popularity.Add(ranks[ranks.Count / 2]);
            var m = Spread.Measure(index, ids);
            genres.Add(m.Genres); authors.Add(m.Authors); tags.Add(m.Tags); cohesion.Add(m.Cohesion);
            if (baselinePicks is not null) overlap.Add(Spread.Jaccard(baselinePicks[i], ids));
            Console.Write($"\r  {v.Name}: {i + 1}/{profiles.Count} profiles, {clock.Elapsed.TotalSeconds:F0}s   ");
        }
        Console.Write("\r".PadRight(70) + "\r");
        baselinePicks ??= picks;
        rows.Add(new(v.Name, RankMetrics.Mean(genres), RankMetrics.Mean(authors), RankMetrics.Mean(tags), RankMetrics.Mean(cohesion),
            overlap.Count > 0 ? RankMetrics.Mean(overlap) : double.NaN, weighted, minW, maxW, RankMetrics.Mean(coRec), RankMetrics.Mean(coRead), RankMetrics.Mean(popularity)));
    }

    Console.WriteLine($"{"variant",-22} {"weights",16} {"genres",8} {"authors",8} {"tags",8} {"cohesion",9} {"overlap",8} {"co-rec",7} {"co-read",8} {"pop",8}\n{new string('-', 113)}");
    foreach (var r in rows)
    {
        var ov = double.IsNaN(r.Overlap) ? "-" : r.Overlap.ToString("F3", CultureInfo.InvariantCulture);
        var wt = r.Weighted == 0 ? "none" : $"{r.Weighted} in {r.MinWeight:F1}-{r.MaxWeight:F1}";
        Console.WriteLine($"{r.Name,-22} {wt,16} {r.Genres,8:F2} {r.Authors,8:F2} {r.Tags,8:F2} {r.Cohesion,9:F4} {ov,8} {r.CoRec,7:P0} {r.CoRead,8:P0} {r.Popularity,8:F0}");
    }
    return 0;
}

async Task<int> RunLeaveOneOut()
{
    if (LoadRealProfile("loo") is not var (chosen, profile)) return File.Exists(dbPath) ? 1 : 2;
    var holdouts = profile.Entries.Where(e => e.Signal.Completed >= minChapters && index.TryGetRow(e.MangaBakaId, out _)).OrderBy(e => e.MangaBakaId).ToList();
    Console.WriteLine($"user     : {chosen} ({profile.Entries.Count} library series, {profile.Entries.Count(e => e.Signal.Completed > 0)} with reading history)\nholdouts : {holdouts.Count} at >= {minChapters} completed chapters\n");
    if (holdouts.Count < 2) { Console.WriteLine($"Not enough history to leave one out (need >= 2 at --min-chapters {minChapters})."); return 1; }
    Console.WriteLine("  n is one person's library. Read this as a direction and a regression tripwire, not a population result.\n");

    Directory.CreateDirectory(Path.Combine(".artifacts", "eval"));
    var rows = new List<LooRow>();
    foreach (var v in variants)
    {
        var rr = new double[holdouts.Count];
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < holdouts.Count; i++)
        {
            var held = holdouts[i];
            var seeded = new Profile(profile.Name, profile.Entries.Where(e => e.MangaBakaId != held.MangaBakaId).ToList());
            var result = await Recommend(seeded, v, seeded.Entries.Select(e => e.MangaBakaId).ToHashSet());
            var rank = 0;
            for (var r = 0; r < result.Count; r++) if (long.Parse(result[r].ProviderId, CultureInfo.InvariantCulture) == held.MangaBakaId) { rank = r + 1; break; }
            rr[i] = rank > 0 ? 1.0 / rank : 0;
            Console.Write($"\r  {v.Name}: {i + 1}/{holdouts.Count} holdouts, {clock.Elapsed.TotalSeconds:F0}s   ");
        }
        Console.Write("\r".PadRight(70) + "\r");
        var sb = new StringBuilder();
        for (var i = 0; i < holdouts.Count; i++) sb.Append(holdouts[i].MangaBakaId).Append(',').Append(RankMetrics.Csv(rr[i])).Append('\n');
        File.WriteAllText(Path.Combine(".artifacts", "eval", $"rr-{v.Name}-reco.csv"), sb.ToString());
        rows.Add(new(v.Name, rr.Average(), rr.Count(r => r >= 0.1) / (double)rr.Length, rr.Count(r => r > 0) / (double)rr.Length));
    }

    Console.WriteLine($"{"variant",-22} {"MRR",8} {"R@10",8} {$"R@{limit}",8}\n{new string('-', 50)}");
    foreach (var r in rows) Console.WriteLine($"{r.Name,-22} {r.Mrr,8:F3} {r.RecallAt10,8:F3} {r.RecallAtLimit,8:F3}");
    if (rows.All(r => r.RecallAtLimit <= 0)) Console.WriteLine($"\n  NOT A RESULT: no variant placed a single held-out series in the top {limit}. Raise --limit or use `spread --real`.");
    Console.WriteLine($"\n  per-holdout reciprocal ranks written to .artifacts/eval/rr-<variant>-reco.csv\n  paired stats: python distribution/eval-compare.py {string.Join(' ', rows.Take(2).Select(r => r.Name))} reco");
    return 0;
}

async Task<int> RunDialPick()
{
    if (LoadRealProfile("dial-pick") is not var (chosen, profile)) return File.Exists(dbPath) ? 1 : 2;
    var seeded = new Profile(profile.Name, profile.Entries.Where(e => index.TryGetRow(e.MangaBakaId, out _)).ToList());
    if (seeded.Entries.Count == 0) { Console.WriteLine("error: none of this library is in the vector index."); return 1; }
    var picks = await Recommend(seeded, variants[0], seeded.Entries.Select(e => e.MangaBakaId).ToHashSet(), null);
    var pickRows = picks.Select(p => index.TryGetRow(long.Parse(p.ProviderId, CultureInfo.InvariantCulture), out var r) ? r : -1).Where(r => r >= 0).ToList();
    if (pickRows.Count == 0) { Console.WriteLine("error: the baseline page is empty, so no tag has a share of it."); return 1; }

    var vocab = store.GetVocab();
    var counts = new Dictionary<int, int>();
    foreach (var row in pickRows)
        foreach (var (tagId, cls) in TagMath.Unpack(index.TagsAt(row)))
            if (cls >= TagMath.Defining) counts[tagId] = counts.GetValueOrDefault(tagId) + 1;

    var eligible = counts.Where(kv => kv.Value / (double)pickRows.Count >= dialMinShare && vocab.ContainsKey(kv.Key))
        .Select(kv => (vocab[kv.Key].Name, Df: vocab[kv.Key].SeriesCount, Share: kv.Value / (double)pickRows.Count, Picks: kv.Value))
        .OrderByDescending(t => t.Df).ToList();
    Console.WriteLine($"user     : {chosen} ({seeded.Entries.Count} seeds in the index)\nvariant  : {variants[0].Name}, top {pickRows.Count}\nmin share: {dialMinShare:P1}\n");
    Console.WriteLine($"{"tag",-40} {"df",8} {"picks",6} {"share",8}\n{new string('-', 66)}");
    foreach (var t in eligible) Console.WriteLine($"{t.Name,-40} {t.Df,8:N0} {t.Picks,6} {t.Share,8:P1}");
    Console.WriteLine($"\n  {eligible.Count} tag(s) at or above the floor.");
    return 0;
}

async Task<int> RunDial()
{
    if (LoadRealProfile("dial") is not var (chosen, profile)) return File.Exists(dbPath) ? 1 : 2;
    var seeded = new Profile(profile.Name, profile.Entries.Where(e => index.TryGetRow(e.MangaBakaId, out _)).ToList());
    if (seeded.Entries.Count == 0) { Console.WriteLine("error: none of this library is in the vector index."); return 1; }

    var vocab = store.GetVocab();
    var tagIds = vocab.Where(kv => string.Equals(kv.Value.Name, dialTag, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToHashSet();
    if (tagIds.Count == 0) { Console.WriteLine($"error: no tag named '{dialTag}' in the vocabulary."); return 1; }

    var owned = seeded.Entries.Select(e => e.MangaBakaId).ToHashSet();
    var carriers = new List<(long Id, long Rank)>();
    for (var row = 0; row < index.Count; row++)
    {
        if (!CarriesTag(row, tagIds)) continue;
        var id = index.IdAt(row);
        if (owned.Contains(id)) continue;
        var rank = index.PopularityAt(row);
        carriers.Add((id, rank == VectorIndex.Unknown ? long.MaxValue : rank));
    }
    var injected = carriers.OrderBy(c => c.Rank).Take(dialCount).Select(c => c.Id).ToList();
    if (injected.Count == 0) { Console.WriteLine($"error: nothing outside the library carries '{dialTag}'."); return 1; }
    var avoidWeights = injected.ToDictionary(id => id, _ => 1.0);

    Console.WriteLine($"user     : {chosen} ({seeded.Entries.Count} seeds in the index)\ntag      : {dialTag} (df {tagIds.Sum(id => vocab[id].SeriesCount)}, {carriers.Count} carriers outside the library)\ndislikes : {injected.Count} injected (most popular carriers)\n\n  NOT A QUALITY MEASUREMENT. eval-reco-labels.cs --negatives is where quality is decided.\n");

    var rows = new List<DialRow>();
    HashSet<long>? baseline = null;
    Dictionary<int, double>? baselineTags = null;
    foreach (var v in variants)
    {
        var picks = await Recommend(seeded, v, owned.ToHashSet(), avoidWeights);
        var ids = picks.Select(p => long.Parse(p.ProviderId, CultureInfo.InvariantCulture)).ToList();
        var pickRows = ids.Select(id => index.TryGetRow(id, out var r) ? r : -1).Where(r => r >= 0).ToList();
        var named = pickRows.Count == 0 ? 0 : pickRows.Count(r => CarriesTag(r, tagIds)) / (double)pickRows.Count;
        var shares = new Dictionary<int, double>();
        foreach (var row in pickRows)
            foreach (var (tid, cls) in TagMath.Unpack(index.TagsAt(row)))
                if (cls >= TagMath.Defining && !tagIds.Contains(tid)) shares[tid] = shares.GetValueOrDefault(tid) + (1.0 / Math.Max(1, pickRows.Count));
        var pop = RankMetrics.Median(pickRows.Select(r => index.PopularityAt(r)).Where(r => r != VectorIndex.Unknown).Select(r => (double)r).ToList());
        var set = ids.ToHashSet();
        double collat = 0, jacc = 1;
        if (baseline is not null && baselineTags is not null)
        {
            var keys = shares.Keys.Union(baselineTags.Keys).ToList();
            collat = keys.Count == 0 ? 0 : keys.Average(k => Math.Abs(shares.GetValueOrDefault(k) - baselineTags.GetValueOrDefault(k)));
            var union = set.Union(baseline).Count();
            jacc = union == 0 ? 1 : set.Intersect(baseline).Count() / (double)union;
        }
        else (baseline, baselineTags) = (set, shares);
        rows.Add(new(v.Name, named, collat, pop, jacc));
    }
    Console.WriteLine($"{"variant",-28} {"tag@40",8} {"collat",8} {"pop",10} {"jaccard",8}\n{new string('-', 68)}");
    foreach (var r in rows) Console.WriteLine($"{r.Name,-28} {r.TagShare,8:P1} {r.Collateral,8:F4} {r.Popularity,10:N0} {r.Jaccard,8:F3}");
    return 0;
}

bool CarriesTag(int row, HashSet<int> tagIds)
{
    foreach (var (tid, cls) in TagMath.Unpack(index.TagsAt(row))) if (cls >= TagMath.Defining && tagIds.Contains(tid)) return true;
    return false;
}

Dictionary<long, double> SeedWeights(Profile profile, TasteTuning tuning)
{
    var w = new Dictionary<long, double>();
    foreach (var e in profile.Entries)
    {
        var weight = TasteWeights.Weight(e.Signal, today, tuning);
        if (Math.Abs(weight - TasteWeights.Neutral) > 1e-9) w[e.MangaBakaId] = weight;
    }
    return w;
}

Task<IReadOnlyList<MangaBakaRecommendation>> Recommend(Profile profile, Variant v, HashSet<long>? exclude, IReadOnlyDictionary<long, double>? avoidWeights = null)
{
    var seeds = profile.Entries.Select(e => e.MangaBakaId).ToList();
    var weights = SeedWeights(profile, v.Tuning);
    return RecommenderFor(v.Graph, v.CoReadTuning, v.Recommender).GetSimilarAsync(
        seeds, exclude ?? seeds.ToHashSet(), limit, RecommendationFilters.None, obscurity: 0,
        seedWeights: weights.Count > 0 ? weights : null, avoidWeights: avoidWeights, diversity: diversity,
        weights: v.Weights, coGraph: v.CoGraph, coRead: v.CoRead, taste: v.Taste);
}

file record ProfileEntry(long MangaBakaId, SeriesReadSignal Signal);
file record Profile(string Name, IReadOnlyList<ProfileEntry> Entries);
file record SpreadRow(string Name, double Genres, double Authors, double Tags, double Cohesion, double Overlap, int Weighted, double MinWeight, double MaxWeight, double CoRec, double CoRead, double Popularity);
file record LooRow(string Name, double Mrr, double RecallAt10, double RecallAtLimit);
file record DialRow(string Name, double TagShare, double Collateral, double Popularity, double Jaccard);
file sealed record Variant(string Name, bool Taste, TasteTuning Tuning, RecoGraphTuning Graph, bool CoGraph, CoReadTuning CoReadTuning, bool CoRead, RecommenderTuning Recommender, EmbeddingMath.Weights? Weights);

file static class Synthetic
{
    public static List<Profile> Build(VectorIndex index, EmbeddingStore store, int count, int librarySize, int coreSize, int seed)
    {
        var rng = new Random(seed);
        var profiles = new List<Profile>();
        var popular = Enumerable.Range(0, index.Count).Where(r => index.PopularityAt(r) is > 0 and <= 20_000).ToArray();
        if (popular.Length < coreSize * 2) return profiles;
        var plan = index.Plan(RecommendationFilters.None);
        for (var p = 0; p < count; p++)
        {
            var anchor = index.IdAt(popular[rng.Next(popular.Length)]);
            if (store.GetVector(anchor) is not { } vector) continue;
            var core = index.Search(vector, plan, coreSize, CancellationToken.None).Select(h => index.IdAt(h.Row)).ToList();
            if (core.Count == 0) continue;
            var entries = new List<ProfileEntry>();
            var seen = new HashSet<long>();
            var now = DateTime.UtcNow;
            foreach (var id in core)
            {
                if (!seen.Add(id)) continue;
                var ch = 40 + rng.Next(160);
                entries.Add(new(id, new(ch, ch, ch * 600L, now.AddDays(-rng.Next(60)))));
            }
            while (entries.Count < librarySize)
            {
                var id = index.IdAt(popular[rng.Next(popular.Length)]);
                if (!seen.Add(id)) continue;
                var ch = 1 + rng.Next(3);
                entries.Add(new(id, new(ch, 40 + rng.Next(160), ch * 240L, now.AddDays(-rng.Next(700)))));
            }
            profiles.Add(new($"synthetic-{p}", entries));
        }
        return profiles;
    }
}

file static class Spread
{
    public static (double Genres, double Authors, double Tags, double Cohesion) Measure(VectorIndex index, IReadOnlyCollection<long> ids)
    {
        var rows = ids.Select(id => index.TryGetRow(id, out var r) ? r : -1).Where(r => r >= 0).ToList();
        if (rows.Count == 0) return (0, 0, 0, 0);
        HashSet<int> genres = [], authors = [], tags = [];
        foreach (var row in rows)
        {
            foreach (var g in index.GenresAt(row)) genres.Add(g);
            foreach (var a in index.AuthorsAt(row)) authors.Add(a);
            foreach (var (tid, _) in TagMath.Unpack(index.TagsAt(row))) tags.Add(tid);
        }
        int pairs = 0; double cosSum = 0;
        for (var i = 0; i < rows.Count; i++)
            for (var j = i + 1; j < rows.Count; j++) { cosSum += index.CosineBetween(rows[i], rows[j]); pairs++; }
        return (genres.Count, authors.Count, tags.Count, pairs > 0 ? cosSum / pairs : 0);
    }

    public static double Jaccard(IReadOnlyCollection<long> a, IReadOnlyCollection<long> b)
    {
        if (a.Count == 0 && b.Count == 0) return 1;
        var union = new HashSet<long>(a);
        union.UnionWith(b);
        return union.Count == 0 ? 1 : (double)a.Count(b.Contains) / union.Count;
    }
}

file static class History
{
    public static int? BusiestUser(string dbPath)
    {
        using var conn = Db.OpenReadOnly(dbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT p.UserId FROM ChapterProgress p JOIN Chapters c ON c.Id = p.ChapterId AND c.ChapterFileId IS NOT NULL WHERE p.Completed = 1 GROUP BY p.UserId ORDER BY COUNT(*) DESC LIMIT 1";
        return cmd.ExecuteScalar() is long id ? (int)id : null;
    }

    public static Profile Load(string dbPath, int userId)
    {
        using var conn = Db.OpenReadOnly(dbPath);
        var downloaded = new Dictionary<long, int>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT SeriesId, COUNT(*) FROM Chapters WHERE ChapterFileId IS NOT NULL GROUP BY SeriesId";
            using var r = cmd.ExecuteReader();
            while (r.Read()) downloaded[r.GetInt64(0)] = r.GetInt32(1);
        }
        var entries = new List<ProfileEntry>();
        var read = new HashSet<long>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT s.Id, s.MangaBakaId, COUNT(*), SUM(p.ReadSeconds), MAX(p.UpdatedAt) FROM ChapterProgress p JOIN Chapters c ON c.Id = p.ChapterId AND c.ChapterFileId IS NOT NULL JOIN Series s ON s.Id = p.SeriesId WHERE p.UserId = $user AND p.Completed = 1 AND s.MangaBakaId IS NOT NULL AND s.Incognito <> 2 GROUP BY s.Id";
            cmd.Parameters.AddWithValue("$user", userId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var sid = r.GetInt64(0);
                DateTime? lastRead = !r.IsDBNull(4) && DateTime.TryParse(r.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt) ? dt : null;
                var mb = r.GetInt64(1);
                read.Add(mb);
                entries.Add(new(mb, new(r.GetInt32(2), downloaded.GetValueOrDefault(sid), r.IsDBNull(3) ? 0 : r.GetInt64(3), lastRead)));
            }
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT MangaBakaId FROM Series WHERE MangaBakaId IS NOT NULL";
            using var r = cmd.ExecuteReader();
            while (r.Read()) { var mb = r.GetInt64(0); if (read.Add(mb)) entries.Add(new(mb, new(0, 0, 0, null))); }
        }
        return new($"user-{userId}", entries);
    }
}

file static class Variants
{
    public static Variant Parse(string spec)
    {
        var (name, overrides) = spec.Split(':', 2) is [var n, var rest] ? (n, rest) : (spec, "");
        var tuning = name.Equals("uniform", StringComparison.OrdinalIgnoreCase) ? TasteTuning.Uniform : TasteTuning.Default;
        var graph = RecoGraphTuning.Default;
        var coReadTuning = CoReadTuning.Default;
        var reco = RecommenderTuning.Default;
        EmbeddingMath.Weights? weights = null;
        bool noCrowd = name.Equals("nocrowd", StringComparison.OrdinalIgnoreCase);
        bool coGraph = !noCrowd && !name.Equals("nograph", StringComparison.OrdinalIgnoreCase);
        bool coRead = !noCrowd && !name.Equals("nocoread", StringComparison.OrdinalIgnoreCase);
        bool taste = !noCrowd && !name.Equals("notaste", StringComparison.OrdinalIgnoreCase);

        foreach (var pair in overrides.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = pair.Split('=', 2);
            if (p.Length != 2) throw new InvalidOperationException($"Malformed override '{pair}' (want key=value).");
            string key = p[0].Trim(), val = p[1].Trim(), k = key.ToLowerInvariant();
            double D() => double.Parse(val, CultureInfo.InvariantCulture);
            int I() => int.Parse(val, CultureInfo.InvariantCulture);
            switch (k)
            {
                case "avoidblend": reco = reco with { AvoidBlend = Enum.Parse<AvoidBlend>(val, true) }; break;
                case "feelvectors": reco = reco with { UseFeelVectors = val is "1" or "true" }; break;
                case "feelavoidfloor": reco = reco with { FeelAvoidFloor = D() }; break;
                case "avoidweight" or "wavoid": weights = (weights ?? new EmbeddingMath.Weights()) with { Avoid = D() }; break;
                case "avoidfloor": reco = reco with { AvoidFloor = D() }; break;
                case "avoidtagfloor": reco = reco with { AvoidTagFloor = D() }; break;
                case "avoidtagmargin": reco = reco with { AvoidTagMargin = D() }; break;
                case "avoidtagminsupport": reco = reco with { AvoidTagMinSupport = I() }; break;
                case "avoidneutralize": reco = reco with { AvoidNeutralize = Enum.Parse<AvoidNeutralize>(val, true) }; break;
                case "avoidrelmargin": reco = reco with { AvoidRelativeMargin = D() }; break;
                case "avoidpopbuckets": reco = reco with { AvoidPopBuckets = I() }; break;
                case "avoidpopminbucket": reco = reco with { AvoidPopMinBucket = I() }; break;
                case "avoidzfloor": reco = reco with { AvoidZFloor = D() }; break;
                case "avoidzspan": reco = reco with { AvoidZSpan = D() }; break;
                default:
                    if (k.StartsWith("coread", StringComparison.Ordinal) && k.Length > 6)
                        coReadTuning = k[6..] switch
                        {
                            "weight" => coReadTuning with { Weight = D() },
                            "minstrength" => coReadTuning with { MinStrength = D() },
                            "maxinjected" => coReadTuning with { MaxInjected = I() },
                            "mininjectedscore" => coReadTuning with { MinInjectedScore = D() },
                            _ => throw new InvalidOperationException($"Unknown co-read tuning key 'coread{key[6..]}'."),
                        };
                    else if (k.StartsWith("graph", StringComparison.Ordinal) && k.Length > 5)
                        graph = k[5..] switch
                        {
                            "weight" => graph with { Weight = D() },
                            "degreepenalty" => graph with { DegreePenalty = D() },
                            "degreesmoothing" => graph with { DegreeSmoothing = D() },
                            "minvotes" => graph with { MinVotes = I() },
                            "maxinjected" => graph with { MaxInjected = I() },
                            "mininjectedscore" => graph with { MinInjectedScore = D() },
                            _ => throw new InvalidOperationException($"Unknown graph tuning key 'graph{key[5..]}'."),
                        };
                    else
                        tuning = k switch
                        {
                            "depthweight" => tuning with { DepthWeight = D() },
                            "ratioweight" => tuning with { RatioWeight = D() },
                            "engageweight" => tuning with { EngageWeight = D() },
                            "depthsaturationchapters" => tuning with { DepthSaturationChapters = D() },
                            "engagesaturationminutes" => tuning with { EngageSaturationMinutes = D() },
                            "recencyhalflifedays" => tuning with { RecencyHalfLifeDays = D() },
                            "recencyfloor" => tuning with { RecencyFloor = D() },
                            "minweight" => tuning with { MinWeight = D() },
                            "maxweight" => tuning with { MaxWeight = D() },
                            "neutralsignal" => tuning with { NeutralSignal = D() },
                            "ratingblendalpha" => tuning with { RatingBlendAlpha = D() },
                            "weightquantum" => tuning with { WeightQuantum = D() },
                            _ => throw new InvalidOperationException($"Unknown tuning key '{key}'."),
                        };
                    break;
            }
        }
        return new(name, taste, tuning, graph, coGraph, coReadTuning, coRead, reco, weights);
    }
}
