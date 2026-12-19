#:project EvalCommon/EvalCommon.csproj

using System.Globalization;
using EvalCommon;
using Microsoft.Data.Sqlite;

EvalEnv.Init();

string artifactPath = Path.Combine(".artifacts", "reader-cohorts.db");
string workPath = Path.Combine(".artifacts", "coread-graph.db");
string dumpPath = Path.Combine(".artifacts", "mangabaka.full.db");
int foldOut = 0, foldCount = 4, requests = 2000, topCohorts = 5, topK = 40, minBadgeRaters = 20, bootstrap = 1000, seed = 20260902;
var placements = new List<string> { "lift", "rate" };
var gammas = new List<double> { 0.0, 0.25, 0.5, 0.75, 1.0 };
var hintThreshold = 5.0;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--artifact": artifactPath = args[++i]; break;
        case "--work": workPath = args[++i]; break;
        case "--dump": dumpPath = args[++i]; break;
        case "--requests": requests = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--top-cohorts": topCohorts = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--top": topK = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-badge-raters": minBadgeRaters = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--hint-threshold": hintThreshold = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--bootstrap": bootstrap = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--rng": seed = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--placement": placements = [.. args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]; break;
        case "--fold":
            if (!EvalCli.TryParseFold(args[++i], out foldOut, out foldCount))
            {
                Console.WriteLine($"error: --fold wants k/n with n >= 2 and 0 <= k < n, not '{args[i]}'.");
                return 2;
            }
            break;
        default: Console.WriteLine($"error: unknown argument '{args[i]}'"); return 2;
    }
}

foreach (var (name, path) in new[] { ("artifact", artifactPath), ("working database", workPath), ("dump", dumpPath) })
    if (!File.Exists(path)) { Console.WriteLine($"error: no {name} at {path}"); return 2; }

Dictionary<string, string> meta;
var cohortReaders = new List<int>();
var cohortVectors = new List<float[]>();
Dictionary<long, (int Completions, int Raters, double? Mean)>[] cohortItems;
var globalRow = new Dictionary<long, (int Completions, int Raters, double? Mean)>(120_000);

using (var conn = Db.OpenReadOnly(artifactPath))
{
    meta = Db.ReadMeta(conn);
    var trainingFold = meta.GetValueOrDefault("trainingFold", "");
    if (trainingFold.Equals("all", StringComparison.OrdinalIgnoreCase)
        || trainingFold.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains(foldOut.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal))
    {
        Console.WriteLine($"error: this artifact's trainingFold is '{trainingFold}', which includes fold {foldOut}.\n       Build one with `--fold-out {foldOut}/{foldCount}` and grade that.");
        return 1;
    }

    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "SELECT cohort, readers, scale, vec FROM cohort ORDER BY cohort";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            cohortReaders.Add(r.GetInt32(1));
            var scale = (float)r.GetDouble(2);
            var blob = (byte[])r[3];
            var vec = new float[blob.Length];
            for (var d = 0; d < blob.Length; d++) vec[d] = (sbyte)blob[d] * scale;
            cohortVectors.Add(vec);
        }
    }

    cohortItems = Enumerable.Range(0, cohortReaders.Count).Select(_ => new Dictionary<long, (int, int, double?)>(20_000)).ToArray();
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "SELECT cohort, id, completions, raters, mean FROM cohort_item";
        cmd.CommandTimeout = 600;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var c = r.GetInt32(0);
            if ((uint)c < (uint)cohortItems.Length)
                cohortItems[c][r.GetInt64(1)] = (r.GetInt32(2), r.GetInt32(3), r.IsDBNull(4) ? null : r.GetDouble(4));
        }
    }
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "SELECT id, completions, raters, mean FROM item_global";
        cmd.CommandTimeout = 600;
        using var r = cmd.ExecuteReader();
        while (r.Read())
            globalRow[r.GetInt64(0)] = (r.GetInt32(1), r.GetInt32(2), r.IsDBNull(3) ? null : r.GetDouble(3));
    }
}

var cohorts = cohortReaders.Count;
var trainedReaders = long.Parse(meta.GetValueOrDefault("trainedReaders", "0"), CultureInfo.InvariantCulture);
Console.WriteLine($"artifact : {artifactPath}\n           {cohorts} cohorts over {trainedReaders:N0} readers, trainingFold '{meta.GetValueOrDefault("trainingFold", "?")}'\n           {globalRow.Count:N0} global rows, {cohortItems.Sum(c => c.Count):N0} cohort rows");

var distinctCohort = new HashSet<long>();
var distinctRated = new HashSet<long>();
foreach (var t in cohortItems)
    foreach (var (id, row) in t) { distinctCohort.Add(id); if (row.Mean is not null) distinctRated.Add(id); }
Console.WriteLine($"coverage : {globalRow.Values.Count(v => v.Mean is not null):N0} global rows carry a mean; {cohortItems.Sum(c => c.Values.Count(v => v.Mean is not null)):N0} cohort rows do, over {distinctRated.Count:N0} distinct series ({distinctCohort.Count:N0} with any cohort row)");

var crossRef = new Dictionary<long, long>(150_000);
var popularityRank = new Dictionary<long, int>(150_000);
using (var conn = Db.OpenReadOnly(dumpPath))
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = "SELECT source_anilist_id, id FROM series WHERE state = 'active' AND type != 'novel' AND source_anilist_id IS NOT NULL ORDER BY COALESCE(popularity_global_current, 2147483647)";
    cmd.CommandTimeout = 900;
    using var r = cmd.ExecuteReader();
    while (r.Read())
    {
        var mb = r.GetInt64(1);
        if (crossRef.TryAdd(r.GetInt64(0), mb)) popularityRank.TryAdd(mb, popularityRank.Count + 1);
    }
}
Console.WriteLine($"dump     : {crossRef.Count:N0} cross-referenced series ranked by popularity");

var heldOut = new Dictionary<int, List<(long Id, int Score)>>();
using (var conn = Db.OpenReadOnly(workPath))
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = "SELECT user_id, media_id, score FROM user_entry WHERE status = 'COMPLETED'";
    cmd.CommandTimeout = 1800;
    using var r = cmd.ExecuteReader();
    while (r.Read())
    {
        var user = (int)r.GetInt64(0);
        if (UserFold.Of(user, foldCount) != foldOut || !crossRef.TryGetValue(r.GetInt64(1), out var mb)) continue;
        if (!heldOut.TryGetValue(user, out var list)) heldOut[user] = list = [];
        list.Add((mb, r.GetInt32(2)));
    }
}

var graded = heldOut.Where(kv => kv.Value.Count >= 20 && kv.Value.Count(e => e.Score > 0) >= 10).OrderBy(kv => kv.Key).Take(requests).ToList();
Console.WriteLine($"readers  : fold {foldOut}/{foldCount} holds {heldOut.Count:N0}; {graded.Count:N0} graded ( >= 20 finishes, >= 10 of them scored )\n");
if (graded.Count == 0) { Console.WriteLine("error: nothing gradeable in this fold."); return 1; }

var globalMean = globalRow.Values.Where(v => v.Mean is not null).Average(v => v.Mean!.Value);
var rowsPerReader = new Dictionary<string, List<double>>(StringComparer.Ordinal);
var railRows = new List<(string Placement, string Ranking, double Recall, double Pop, double Overlap, double Covered)>();

foreach (var placement in placements)
{
    var badgeErrors = new Dictionary<string, List<double>>(StringComparer.Ordinal)
    {
        ["global mean"] = [], ["item mean"] = [], ["item mean + bias"] = [], ["cohort mean"] = [], ["cohort mean + bias"] = [],
    };
    var topByGamma = gammas.ToDictionary(g => g, _ => new List<long[]>(graded.Count));
    var recallByGamma = gammas.ToDictionary(g => g, _ => new List<double>(graded.Count));
    int placedCount = 0, hintShown = 0, hintDirRight = 0;
    List<double> firedCohort = [], firedItem = [], divergence = [], topShare = [], divCohort = [], divItem = [];

    foreach (var (user, entries) in graded)
    {
        List<(long Id, int Score)> visible = new(entries.Count), hidden = new(entries.Count / 4);
        foreach (var e in entries) (Split(user, e.Id) < 0.2 ? hidden : visible).Add(e);
        if (visible.Count < 5 || hidden.Count(h => h.Score > 0) == 0) continue;

        var weights = Place(placement, visible, cohortItems, cohortReaders, globalRow, topCohorts, trainedReaders);
        if (weights.Count == 0) continue;
        placedCount++;
        topShare.Add(weights.Values.Max());

        var visScored = visible.Where(v => v.Score > 0).ToList();
        var readerBias = 0.0;
        if (visScored.Count >= 5)
        {
            double exp = 0; int seen = 0;
            foreach (var (id, sc) in visScored)
                if (globalRow.TryGetValue(id, out var row) && row.Mean is { } m) { exp += sc - m; seen++; }
            if (seen >= 5) readerBias = exp / seen;
        }

        foreach (var (id, sc) in hidden)
        {
            if (sc <= 0) continue;
            var itemMean = globalRow.TryGetValue(id, out var row) && row.Mean is { } m ? m : globalMean;
            var resolved = CohortMean(id, weights, cohortItems, minBadgeRaters);
            var cMean = resolved ?? itemMean;
            badgeErrors["global mean"].Add(Math.Abs(sc - globalMean));
            badgeErrors["item mean"].Add(Math.Abs(sc - itemMean));
            badgeErrors["item mean + bias"].Add(Math.Abs(sc - (itemMean + readerBias)));
            badgeErrors["cohort mean"].Add(Math.Abs(sc - cMean));
            badgeErrors["cohort mean + bias"].Add(Math.Abs(sc - (cMean + readerBias)));
            if (resolved is not null)
            {
                firedCohort.Add(Math.Abs(sc - cMean));
                firedItem.Add(Math.Abs(sc - itemMean));
                divergence.Add(Math.Abs(cMean - itemMean));
                if (Math.Abs(cMean - itemMean) >= hintThreshold)
                {
                    divCohort.Add(Math.Abs(sc - cMean));
                    divItem.Add(Math.Abs(sc - itemMean));
                    if (Math.Sign(cMean - itemMean) == Math.Sign(sc - itemMean)) hintDirRight++;
                    hintShown++;
                }
            }
        }

        var owned = new HashSet<long>(visible.Select(v => v.Id));
        var answers = new HashSet<long>(hidden.Select(h => h.Id));
        foreach (var g in gammas)
        {
            var picks = RankCandidates(weights, cohortItems, cohortReaders, globalRow, owned, topK, g, trainedReaders);
            topByGamma[g].Add(picks);
            recallByGamma[g].Add(answers.Count == 0 ? 0 : picks.Count(answers.Contains) / (double)Math.Min(topK, answers.Count));
        }
    }

    Console.WriteLine($"=== placement: {placement}, top {topCohorts} cohorts ===\nplaced   : {placedCount:N0} of {graded.Count:N0} readers, strongest cohort holds {(topShare.Count == 0 ? 0 : topShare.Average()):P1} of the weight on average\n");
    Console.WriteLine($"badge, mean absolute error against the reader's own held-out score (POINT_100):\n  {"model",-22} {"MAE",8} {"RMSE",8} {"n",10}");
    foreach (var (name, errors) in badgeErrors)
    {
        if (errors.Count == 0) continue;
        Console.WriteLine($"  {name,-22} {errors.Average(),8:F3} {Math.Sqrt(errors.Average(e => e * e)),8:F3} {errors.Count,10:N0}");
        rowsPerReader[$"{placement}|{name}"] = errors;
    }

    if (firedCohort.Count > 0)
    {
        Console.WriteLine($"  cohort answered {firedCohort.Count:N0} of {badgeErrors["item mean"].Count:N0} predictions ({firedCohort.Count / (double)badgeErrors["item mean"].Count:P1}); on those alone MAE {firedCohort.Average():F3} against the item mean's {firedItem.Average():F3}");
        (rowsPerReader[$"{placement}|fired cohort"], rowsPerReader[$"{placement}|fired item"]) = (firedCohort, firedItem);
        divergence.Sort();
        Console.WriteLine($"  divergence from the item mean: median {divergence[divergence.Count / 2]:F2}, p90 {divergence[(int)(divergence.Count * 0.90)]:F2} points; {divergence.Count(d => d >= 5) / (double)divergence.Count:P1} differ by >= 5 (half a star), {divergence.Count(d => d >= 10) / (double)divergence.Count:P1} by >= 10");
        if (hintShown > 0)
        {
            Console.WriteLine($"  a hint at >= {hintThreshold:F0} points would show on {hintShown:N0} of {divergence.Count:N0} ({hintShown / (double)divergence.Count:P1}); its direction matches the reader's own score {hintDirRight / (double)hintShown:P1} of the time");
            (rowsPerReader[$"{placement}|divergent cohort"], rowsPerReader[$"{placement}|divergent item"]) = (divCohort, divItem);
        }
    }
    Console.WriteLine();
    foreach (var g in gammas)
        railRows.Add((placement, $"gamma {g:F2}", recallByGamma[g].Count == 0 ? 0 : recallByGamma[g].Average(), MedianPop(topByGamma[g], popularityRank), Overlap(topByGamma[g]), topByGamma[g].Count));
}

Console.WriteLine($"rail, top-40 over series the reader has not finished:\n  {"placement",-12} {"ranking",-12} {"recall",8} {"pop",10} {"overlap",9}");
foreach (var (pl, rk, rc, pop, ov, _) in railRows)
    Console.WriteLine($"  {pl,-12} {rk,-12} {rc,8:F4} {pop,10:N0} {ov,9:F3}");

Console.WriteLine($"\npaired bootstrap, {bootstrap:N0} resamples over graded predictions:");
foreach (var pl in placements)
{
    void PrintBoot(string label, string cKey, string iKey)
    {
        if (!rowsPerReader.TryGetValue($"{pl}|{cKey}", out var c) || !rowsPerReader.TryGetValue($"{pl}|{iKey}", out var i) || c.Count == 0 || c.Count != i.Count) return;
        var (pt, lo, hi) = Bootstrap(i, c, bootstrap, seed);
        var verdict = hi < 0 ? "cohort mean WINS" : lo > 0 ? "cohort mean LOSES" : "indistinguishable";
        Console.WriteLine($"  {pl,-12} {label,-14}{pt,8:F4}  95% [{lo,7:F4}, {hi,7:F4}]  {verdict}");
    }
    PrintBoot("all", "cohort mean", "item mean");
    PrintBoot("where it fired", "fired cohort", "fired item");
    PrintBoot("where a hint", "divergent cohort", "divergent item");
}
return 0;

static double Split(int user, long id)
{
    var hash = 2166136261u;
    var v = (ulong)((long)user * 1_000_003L) ^ (ulong)id;
    for (var i = 0; i < 8; i++) hash = (hash ^ (byte)(v >> (i * 8))) * 16777619u;
    return hash / (double)uint.MaxValue;
}

static Dictionary<int, double> Place(string mode, List<(long Id, int Score)> visible,
    Dictionary<long, (int Completions, int Raters, double? Mean)>[] cohortItems, List<int> cohortReaders,
    Dictionary<long, (int Completions, int Raters, double? Mean)> globalRow, int topCohorts, long trainedReaders)
{
    var scores = new double[cohortItems.Length];
    foreach (var (id, _) in visible)
    {
        if (!globalRow.TryGetValue(id, out var gl) || gl.Completions <= 0) continue;
        var glRate = gl.Completions / (double)Math.Max(1, trainedReaders);
        var idf = mode.EndsWith("-noidf", StringComparison.Ordinal) ? 1.0 : Math.Log(Math.Max(1.0, trainedReaders / (double)(1 + gl.Completions)));
        for (var c = 0; c < cohortItems.Length; c++)
        {
            if (!cohortItems[c].TryGetValue(id, out var row) || row.Completions <= 0) continue;
            var rate = row.Completions / (double)Math.Max(1, cohortReaders[c]);
            scores[c] += mode.StartsWith("lift", StringComparison.Ordinal) ? idf * (rate / (glRate + 1e-9)) : idf * rate;
        }
    }
    var order = Enumerable.Range(0, scores.Length).Where(c => scores[c] > 0).OrderByDescending(c => scores[c]).Take(topCohorts).ToArray();
    if (order.Length == 0) return [];
    var total = order.Sum(c => scores[c]);
    return order.ToDictionary(c => c, c => total > 0 ? scores[c] / total : 1.0 / order.Length);
}

static double? CohortMean(long id, Dictionary<int, double> weights,
    Dictionary<long, (int Completions, int Raters, double? Mean)>[] cohortItems, int minRaters)
{
    double num = 0, den = 0; int raters = 0;
    foreach (var (c, w) in weights)
    {
        if (!cohortItems[c].TryGetValue(id, out var row) || row.Mean is not { } mean || row.Raters <= 0) continue;
        num += w * row.Raters * mean; den += w * row.Raters; raters += row.Raters;
    }
    return den > 0 && raters >= minRaters ? num / den : null;
}

static long[] RankCandidates(Dictionary<int, double> weights,
    Dictionary<long, (int Completions, int Raters, double? Mean)>[] cohortItems, List<int> cohortReaders,
    Dictionary<long, (int Completions, int Raters, double? Mean)> globalRow, HashSet<long> owned, int topK, double gamma, long trainedReaders)
{
    var draw = new List<(List<(long Id, double Value)> Items, double Weight)>(weights.Count);
    foreach (var c in weights.Keys.OrderBy(c => c))
    {
        var items = new List<(long Id, double Value)>(cohortItems[c].Count);
        foreach (var (id, row) in cohortItems[c])
        {
            if (owned.Contains(id) || row.Completions <= 0 || !globalRow.TryGetValue(id, out var gl) || gl.Completions <= 0) continue;
            var rate = row.Completions / (double)Math.Max(1, cohortReaders[c]);
            var glRate = gl.Completions / (double)Math.Max(1, trainedReaders);
            items.Add((id, gamma <= 0 ? rate : rate / Math.Pow(glRate, gamma)));
        }
        if (items.Count == 0) continue;
        items.Sort(static (a, b) => a.Value == b.Value ? a.Id.CompareTo(b.Id) : b.Value.CompareTo(a.Value));
        draw.Add((items, weights[c]));
    }
    if (draw.Count == 0) return [];
    var picked = new List<long>(topK);
    var cursors = new int[draw.Count];
    var credit = new double[draw.Count];
    var seen = new HashSet<long>(topK);
    while (picked.Count < topK)
    {
        var best = -1;
        for (var i = 0; i < draw.Count; i++)
        {
            if (cursors[i] >= draw[i].Items.Count) continue;
            credit[i] += draw[i].Weight;
            if (best < 0 || credit[i] > credit[best]) best = i;
        }
        if (best < 0) break;
        credit[best] -= 1.0;
        var list = draw[best].Items;
        while (cursors[best] < list.Count)
            if (seen.Add(list[cursors[best]++].Id)) { picked.Add(list[cursors[best] - 1].Id); break; }
    }
    return [.. picked];
}

static double MedianPop(List<long[]> lists, Dictionary<long, int> ranks)
{
    var all = lists.SelectMany(l => l).Where(ranks.ContainsKey).Select(id => ranks[id]).ToList();
    if (all.Count == 0) return 0;
    all.Sort();
    return all[all.Count / 2];
}

static double Overlap(List<long[]> lists)
{
    if (lists.Count < 2) return 0;
    var rng = new Random(12345);
    var total = 0.0;
    var pairs = Math.Min(4000, lists.Count * (lists.Count - 1) / 2);
    for (var p = 0; p < pairs; p++)
    {
        var (a, b) = (lists[rng.Next(lists.Count)], lists[rng.Next(lists.Count)]);
        if (ReferenceEquals(a, b) || a.Length == 0 || b.Length == 0) { p--; continue; }
        var set = new HashSet<long>(a);
        total += b.Count(set.Contains) / (double)Math.Min(a.Length, b.Length);
    }
    return total / pairs;
}

static (double Point, double Low, double High) Bootstrap(List<double> baseline, List<double> candidate, int resamples, int seed)
{
    var diff = new double[baseline.Count];
    for (var i = 0; i < diff.Length; i++) diff[i] = candidate[i] - baseline[i];
    var rng = new Random(seed);
    var means = new double[resamples];
    for (var r = 0; r < resamples; r++)
    {
        var sum = 0.0;
        for (var i = 0; i < diff.Length; i++) sum += diff[rng.Next(diff.Length)];
        means[r] = sum / diff.Length;
    }
    Array.Sort(means);
    return (diff.Average(), means[(int)(resamples * 0.025)], means[(int)(resamples * 0.975)]);
}
