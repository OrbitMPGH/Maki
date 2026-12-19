#:project ../src/Maki.Metadata/Maki.Metadata.csproj
#:project EvalCommon/EvalCommon.csproj

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using EvalCommon;
using Maki.Metadata.Embedding;
using Microsoft.Data.Sqlite;

EvalEnv.Init();

string workPath = Path.Combine(".artifacts", "coread-graph.db");
string dumpPath = Path.Combine(".artifacts", "mangabaka.full.db");
string tastePath = Path.Combine(".artifacts", "taste-vectors.db");
string outPath = Path.Combine(".artifacts", "reader-cohorts.db");
int cohortCount = 24, iterations = 25, minReaderItems = 5, minCohortReaders = 200;
int minCohortCompletions = 5, minCohortRaters = 5, minGlobalCompletions = 3, minGlobalRaters = 5;
int foldOut = -1, foldCount = 0, seed = 20260902;
string reserveSpec = "none";
(string Salt, int Bps)? reserveParsed = null;
string? bundleVersion = null;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--work": workPath = args[++i]; break;
        case "--dump": dumpPath = args[++i]; break;
        case "--taste": tastePath = args[++i]; break;
        case "--out": outPath = args[++i]; break;
        case "--cohorts": cohortCount = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--iterations": iterations = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-reader-items": minReaderItems = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-cohort-readers": minCohortReaders = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-cohort-completions": minCohortCompletions = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-cohort-raters": minCohortRaters = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-global-completions": minGlobalCompletions = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-global-raters": minGlobalRaters = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--rng": seed = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--fold-out":
            if (!EvalCli.TryParseFold(args[++i], out foldOut, out foldCount))
            {
                Console.WriteLine($"error: --fold-out wants k/n with n >= 2 and 0 <= k < n, not '{args[i]}'.");
                return 2;
            }
            break;
        case "--exclude-reserve":
            if (!UserReserve.TryParse(args[++i], out reserveParsed, out reserveSpec))
            {
                Console.WriteLine($"error: --exclude-reserve wants '<salt>:<bps>', 'default', or 'none', not '{args[i]}'.");
                return 2;
            }
            break;
        case "--bundle-version": bundleVersion = args[++i]; break;
        default: Console.WriteLine($"error: unknown argument '{args[i]}'"); return 2;
    }
}

if (cohortCount < 2) { Console.WriteLine("error: --cohorts wants at least 2."); return 2; }
foreach (var (name, path) in new[] { ("working database", workPath), ("dump", dumpPath), ("taste vectors", tastePath) })
    if (!File.Exists(path)) { Console.WriteLine($"error: no {name} at {path}"); return 2; }

Console.WriteLine($"work     : {workPath}\ndump     : {dumpPath}\ntaste    : {tastePath}\ncohorts  : {cohortCount}, {iterations} k-means iterations, rng {seed}\nfloors   : cohort {minCohortCompletions} completions / {minCohortRaters} raters, global {minGlobalCompletions} / {minGlobalRaters}, cohort size {minCohortReaders}");
if (foldCount > 0) Console.WriteLine($"fold     : holding reader fold {foldOut} of {foldCount} OUT");
if (reserveParsed is not null) Console.WriteLine($"reserve  : excluding outer reserve '{reserveSpec}'");

var clock = Stopwatch.StartNew();
var crossRef = Db.CrossReferenceAniList(dumpPath);
Console.WriteLine($"cross-ref: {crossRef.Count:N0} AniList ids map to recommendable series ({clock.Elapsed.TotalSeconds:F0}s)");

var (dims, tasteFold, tasteReserve, tasteVectors) = LoadTaste(tastePath);
if (dims <= 0 || tasteVectors.Count == 0) { Console.WriteLine($"error: {tastePath} carries no usable vectors; build it before this."); return 1; }
Console.WriteLine($"taste    : {tasteVectors.Count:N0} item vectors, {dims} dims, trainingFold '{tasteFold}', reserveSpec '{tasteReserve}' ({clock.Elapsed.TotalSeconds:F0}s)");

if (foldCount > 0 && (tasteFold.Equals("all", StringComparison.OrdinalIgnoreCase)
    || tasteFold.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains(foldOut.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal)))
{
    Console.WriteLine($"error: --fold-out {foldOut}/{foldCount} needs an item space that also held fold {foldOut} out,\n       but {tastePath} reports trainingFold '{tasteFold}'.\n       Build one with `build-taste-vectors.cs --fold-out {foldOut}/{foldCount}` and pass --taste.");
    return 1;
}

var tasteIsNone = string.IsNullOrWhiteSpace(tasteReserve) || tasteReserve.Equals("none", StringComparison.OrdinalIgnoreCase);
var cohortIsNone = reserveParsed is null;
if (!((tasteIsNone && cohortIsNone) || (!tasteIsNone && !cohortIsNone && tasteReserve.Equals(reserveSpec, StringComparison.Ordinal))))
{
    Console.WriteLine($"error: cohort reserveSpec '{reserveSpec}' does not match {tastePath} reserveSpec '{tasteReserve}'.");
    Console.WriteLine(tasteIsNone
        ? $"       Build taste vectors with `build-taste-vectors.cs --exclude-reserve {reserveSpec}` and pass --taste."
        : $"       Pass `--exclude-reserve {tasteReserve}` (or rebuild taste vectors without --exclude-reserve for a full-population build).");
    return 1;
}

var itemSlot = new Dictionary<long, int>(120_000);
var itemIds = new List<long>(120_000);
var userSlot = new Dictionary<int, int>(40_000);
var rows = new List<(int User, int Item, short Score)>(7_000_000);

using (var conn = Db.OpenReadOnly(workPath))
{
    if (Db.IsEvalOnlyWorkDb(conn)) { Console.Error.WriteLine($"error: refusing to train reader cohorts from eval-only database {workPath}"); return 2; }
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT user_id, media_id, score FROM user_entry WHERE status = 'COMPLETED'";
    cmd.CommandTimeout = 1800;
    using var r = cmd.ExecuteReader();
    while (r.Read())
    {
        var user = (int)r.GetInt64(0);
        if ((foldCount > 0 && UserFold.Of(user, foldCount) == foldOut)
            || (reserveParsed is { } res && UserReserve.IsReserved(user, res.Salt, res.Bps))
            || !crossRef.TryGetValue(r.GetInt64(1), out var mb)) continue;
        if (!itemSlot.TryGetValue(mb, out var item)) { itemSlot[mb] = item = itemIds.Count; itemIds.Add(mb); }
        if (!userSlot.TryGetValue(user, out var u)) userSlot[user] = u = userSlot.Count;
        var sc = r.GetInt32(2);
        rows.Add((u, item, (short)(sc is > 0 and <= 100 ? sc : 0)));
    }
}

var (items, readers) = (itemIds.Count, userSlot.Count);
Console.WriteLine($"rows     : {rows.Count:N0} completed over {readers:N0} readers x {items:N0} series ({clock.Elapsed.TotalSeconds:F0}s)");
if (readers == 0 || items == 0) { Console.WriteLine("error: nothing resolvable in the working database."); return 1; }

int[] globalCompletions = new int[items], globalRaters = new int[items];
var globalScoreSum = new long[items];
foreach (var (_, item, sc) in rows)
{
    globalCompletions[item]++;
    if (sc > 0) { globalRaters[item]++; globalScoreSum[item] += sc; }
}
Console.WriteLine($"global   : aggregated ({clock.Elapsed.TotalSeconds:F0}s)");

var vectorBySlot = new float[items][];
for (var item = 0; item < items; item++) vectorBySlot[item] = tasteVectors.TryGetValue(itemIds[item], out var vec) ? vec : null!;

var centroids = new float[readers][];
var placeable = new int[readers];
foreach (var (user, item, _) in rows)
{
    if (vectorBySlot[item] is not { } vec) continue;
    var target = centroids[user] ??= new float[dims];
    for (var d = 0; d < dims; d++) target[d] += vec[d];
    placeable[user]++;
}

var clusterable = new List<int>(readers);
for (var u = 0; u < readers; u++)
{
    if (placeable[u] < minReaderItems || centroids[u] is null || !Normalize(centroids[u])) { centroids[u] = null!; continue; }
    clusterable.Add(u);
}
Console.WriteLine($"centroids: {clusterable.Count:N0} of {readers:N0} readers placeable ( >= {minReaderItems} finishes with a vector ) ({clock.Elapsed.TotalSeconds:F0}s)");
if (clusterable.Count < cohortCount * minCohortReaders)
{
    Console.WriteLine($"error: {clusterable.Count:N0} placeable readers cannot fill {cohortCount} cohorts of {minCohortReaders}. Lower --cohorts or --min-cohort-readers.");
    return 1;
}

var assignment = KMeans(centroids, clusterable, cohortCount, iterations, dims, seed,
    (pass, moved) => Console.WriteLine($"  iteration {pass}/{iterations}: {moved:N0} readers moved"));

var sizes = new int[cohortCount];
foreach (var u in clusterable) sizes[assignment[u]]++;
var survivors = Enumerable.Range(0, cohortCount).Where(c => sizes[c] >= minCohortReaders).ToArray();
if (survivors.Length == 0) { Console.WriteLine($"error: no cohort reached {minCohortReaders} readers. Lower --cohorts."); return 1; }
if (survivors.Length < cohortCount) Console.WriteLine($"cohorts  : {cohortCount - survivors.Length} under {minCohortReaders} readers, merging their members");

var mergeMeans = CohortMeans(centroids, clusterable, assignment, cohortCount, dims);
foreach (var m in mergeMeans) Normalize(m);

var renumber = new int[cohortCount];
Array.Fill(renumber, -1);
for (var c = 0; c < survivors.Length; c++) renumber[survivors[c]] = c;

foreach (var u in clusterable)
{
    if (renumber[assignment[u]] >= 0) continue;
    int best = survivors[0]; float bestScore = float.NegativeInfinity;
    foreach (var cand in survivors)
    {
        var sc = Dot(centroids[u], mergeMeans[cand], dims);
        if (sc > bestScore) { bestScore = sc; best = cand; }
    }
    assignment[u] = best;
}

var finalCount = survivors.Length;
var cohortOf = new int[readers];
Array.Fill(cohortOf, -1);
var cohortReaders = new int[finalCount];
foreach (var u in clusterable) { var c = renumber[assignment[u]]; cohortOf[u] = c; cohortReaders[c]++; }
Console.WriteLine($"cohorts  : {finalCount} kept, sizes {string.Join(", ", cohortReaders.OrderDescending())} ({clock.Elapsed.TotalSeconds:F0}s)");

var cells = (long)finalCount * items;
if (cells > int.MaxValue) { Console.WriteLine($"error: {finalCount} cohorts x {items:N0} items overflows a flat accumulator."); return 1; }

int[] cohortCompletions = new int[cells], cohortRaters = new int[cells];
var cohortScoreSum = new long[cells];
foreach (var (u, item, sc) in rows)
{
    var c = cohortOf[u];
    if (c < 0) continue;
    var cell = ((long)c * items) + item;
    cohortCompletions[cell]++;
    if (sc > 0) { cohortRaters[cell]++; cohortScoreSum[cell] += sc; }
}
Console.WriteLine($"cells    : aggregated ({clock.Elapsed.TotalSeconds:F0}s)");

var shippedMeans = Enumerable.Range(0, finalCount).Select(_ => new float[dims]).ToArray();
foreach (var u in clusterable)
{
    var t = shippedMeans[cohortOf[u]]; var v = centroids[u];
    for (var d = 0; d < dims; d++) t[d] += v[d];
}
var centroidBlobs = new List<(float Scale, byte[] Blob)>(finalCount);
var quantBuffer = new sbyte[dims];
for (var c = 0; c < finalCount; c++)
{
    Normalize(shippedMeans[c]);
    var scale = EmbeddingMath.Quantize(shippedMeans[c], quantBuffer);
    var blob = new byte[dims];
    for (var d = 0; d < dims; d++) blob[d] = unchecked((byte)quantBuffer[d]);
    centroidBlobs.Add((scale, blob));
}

var (globalRows, cohortRows) = Write(
    outPath, itemIds, globalCompletions, globalRaters, globalScoreSum,
    cohortCompletions, cohortRaters, cohortScoreSum, cohortReaders, centroidBlobs,
    finalCount, items, dims, tasteFold, tasteReserve, reserveSpec, bundleVersion,
    minGlobalCompletions, minGlobalRaters, minCohortCompletions, minCohortRaters,
    minCohortReaders, minReaderItems, clusterable.Count, iterations, seed, foldCount, foldOut);

Console.WriteLine($"\ndone     : {outPath} ({new FileInfo(outPath).Length / 1024.0 / 1024.0:F1} MB, {globalRows:N0} global rows, {cohortRows:N0} cohort rows, {clock.Elapsed.TotalSeconds:F0}s total)");
return 0;

static bool Normalize(float[] vec)
{
    double norm = 0;
    foreach (var v in vec) norm += v * (double)v;
    norm = Math.Sqrt(norm);
    if (norm <= 1e-6) return false;
    for (var d = 0; d < vec.Length; d++) vec[d] = (float)(vec[d] / norm);
    return true;
}

static float Dot(float[] a, float[] b, int dims)
{
    float s = 0;
    for (var d = 0; d < dims; d++) s += a[d] * b[d];
    return s;
}

static float[][] CohortMeans(float[][] centroids, List<int> members, int[] assignment, int k, int dims)
{
    var means = Enumerable.Range(0, k).Select(_ => new float[dims]).ToArray();
    foreach (var u in members) { var t = means[assignment[u]]; var v = centroids[u]; for (var d = 0; d < dims; d++) t[d] += v[d]; }
    return means;
}

static int[] KMeans(float[][] centroids, List<int> members, int k, int iterations, int dims, int seed, Action<int, int> report)
{
    var rng = new Random(seed);
    var assignment = new int[centroids.Length];
    Array.Fill(assignment, -1);
    var means = new float[k][];
    means[0] = (float[])centroids[members[rng.Next(members.Count)]].Clone();
    var nearest = new float[members.Count];
    Array.Fill(nearest, float.MaxValue);

    for (var c = 1; c < k; c++)
    {
        double total = 0;
        for (var m = 0; m < members.Count; m++)
        {
            nearest[m] = Math.Min(nearest[m], Math.Max(0f, 2f - (2f * Dot(centroids[members[m]], means[c - 1], dims))));
            total += nearest[m];
        }
        double target = rng.NextDouble() * total;
        int picked = members.Count - 1;
        for (var m = 0; m < members.Count; m++) { target -= nearest[m]; if (target <= 0) { picked = m; break; } }
        means[c] = (float[])centroids[members[picked]].Clone();
    }

    for (var pass = 1; pass <= iterations; pass++)
    {
        var moved = 0;
        Parallel.ForEach(Partitioner.Create(0, members.Count), () => 0, (range, _, local) =>
        {
            for (var m = range.Item1; m < range.Item2; m++)
            {
                var u = members[m];
                int best = 0; float bestScore = float.NegativeInfinity;
                for (var c = 0; c < k; c++) { var sc = Dot(centroids[u], means[c], dims); if (sc > bestScore) { bestScore = sc; best = c; } }
                if (assignment[u] != best) { assignment[u] = best; local++; }
            }
            return local;
        }, local => Interlocked.Add(ref moved, local));

        var next = CohortMeans(centroids, members, assignment, k, dims);
        for (var c = 0; c < k; c++) if (!Normalize(next[c])) next[c] = (float[])centroids[members[rng.Next(members.Count)]].Clone();
        means = next;
        report(pass, moved);
        if (moved == 0) break;
    }
    return assignment;
}

static (int Dims, string TrainingFold, string ReserveSpec, Dictionary<long, float[]> Vectors) LoadTaste(string tastePath)
{
    using var conn = Db.OpenReadOnly(tastePath);
    var m = Db.ReadMeta(conn);
    int.TryParse(m.GetValueOrDefault("dimensions"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var dims);
    string trainingFold = m.GetValueOrDefault("trainingFold", "?"), reserveSpec = m.GetValueOrDefault("reserveSpec", "none");
    var vectors = new Dictionary<long, float[]>(70_000);
    if (dims <= 0) return (0, trainingFold, reserveSpec, vectors);
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT id, scale, vec FROM item_vectors";
    cmd.CommandTimeout = 900;
    using var r = cmd.ExecuteReader();
    while (r.Read())
    {
        if (r.IsDBNull(1)) continue;
        var scale = (float)r.GetDouble(1);
        var blob = (byte[])r[2];
        if (blob.Length != dims || !(scale > 0)) continue;
        if (EmbeddingMath.FromQuantizedBlob(blob, scale) is { } vec) vectors[r.GetInt64(0)] = vec;
    }
    return (dims, trainingFold, reserveSpec, vectors);
}

static (int GlobalRows, int CohortRows) Write(
    string outPath, List<long> itemIds, int[] globalCompletions, int[] globalRaters, long[] globalScoreSum,
    int[] cohortCompletions, int[] cohortRaters, long[] cohortScoreSum, int[] cohortReaders,
    List<(float Scale, byte[] Blob)> centroids, int cohorts, int items, int dims,
    string tasteFold, string tasteReserve, string reserveSpec, string? bundleVersion,
    int minGlobalCompletions, int minGlobalRaters, int minCohortCompletions, int minCohortRaters,
    int minCohortReaders, int minReaderItems, int placedReaders, int iterations, int seed, int foldCount, int foldOut)
{
    File.Delete(outPath);
    if (Path.GetDirectoryName(outPath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
    using var conn = Db.OpenReadWrite(outPath);
    Db.Exec(conn, """
        PRAGMA journal_mode = OFF; PRAGMA synchronous = OFF;
        CREATE TABLE cohort (cohort INTEGER PRIMARY KEY, readers INTEGER NOT NULL, scale REAL NOT NULL, vec BLOB NOT NULL);
        CREATE TABLE cohort_item (cohort INTEGER NOT NULL, id INTEGER NOT NULL, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL, PRIMARY KEY (cohort, id)) WITHOUT ROWID;
        CREATE TABLE item_global (id INTEGER PRIMARY KEY, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL);
        CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        """, 3600);

    using (var tx = conn.BeginTransaction())
    {
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO cohort (cohort, readers, scale, vec) VALUES ($c, $r, $s, $v)";
        var (pc, pr, ps, pv) = (ins.Parameters.Add("$c", SqliteType.Integer), ins.Parameters.Add("$r", SqliteType.Integer), ins.Parameters.Add("$s", SqliteType.Real), ins.Parameters.Add("$v", SqliteType.Blob));
        for (var c = 0; c < cohorts; c++) { (pc.Value, pr.Value, ps.Value, pv.Value) = (c, cohortReaders[c], centroids[c].Scale, centroids[c].Blob); ins.ExecuteNonQuery(); }
        tx.Commit();
    }

    int globalRows = 0, cohortRows = 0;
    var completionsKept = new List<int>(items);
    using (var tx = conn.BeginTransaction())
    {
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO item_global (id, completions, raters, mean) VALUES ($i, $c, $r, $m)";
        var (pi, pc, pr, pm) = (ins.Parameters.Add("$i", SqliteType.Integer), ins.Parameters.Add("$c", SqliteType.Integer), ins.Parameters.Add("$r", SqliteType.Integer), ins.Parameters.Add("$m", SqliteType.Real));
        for (var item = 0; item < items; item++)
        {
            if (globalCompletions[item] < minGlobalCompletions) continue;
            var rated = globalRaters[item] >= minGlobalRaters;
            (pi.Value, pc.Value, pr.Value, pm.Value) = (itemIds[item], globalCompletions[item], rated ? globalRaters[item] : 0, rated ? (object)(globalScoreSum[item] / (double)globalRaters[item]) : DBNull.Value);
            ins.ExecuteNonQuery();
            globalRows++;
            completionsKept.Add(globalCompletions[item]);
        }
        tx.Commit();
    }

    using (var tx = conn.BeginTransaction())
    {
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO cohort_item (cohort, id, completions, raters, mean) VALUES ($k, $i, $c, $r, $m)";
        var (pk, pi, pc, pr, pm) = (ins.Parameters.Add("$k", SqliteType.Integer), ins.Parameters.Add("$i", SqliteType.Integer), ins.Parameters.Add("$c", SqliteType.Integer), ins.Parameters.Add("$r", SqliteType.Integer), ins.Parameters.Add("$m", SqliteType.Real));
        for (var c = 0; c < cohorts; c++)
            for (var item = 0; item < items; item++)
            {
                var cell = ((long)c * items) + item;
                int comp = cohortCompletions[cell], rat = cohortRaters[cell];
                if (comp < minCohortCompletions && rat < minCohortRaters) continue;
                var rated = rat >= minCohortRaters;
                (pk.Value, pi.Value, pc.Value, pr.Value, pm.Value) = (c, itemIds[item], comp, rated ? rat : 0, rated ? (object)(cohortScoreSum[cell] / (double)rat) : DBNull.Value);
                ins.ExecuteNonQuery();
                cohortRows++;
            }
        tx.Commit();
    }

    completionsKept.Sort();
    var p99 = completionsKept.Count == 0 ? 0 : completionsKept[Math.Min(completionsKept.Count - 1, (int)(completionsKept.Count * 0.99))];
    var trainedOn = foldCount == 0 ? "all" : string.Join(',', Enumerable.Range(0, foldCount).Where(f => f != foldOut));
    var metaRows = new List<(string, string)>
    {
        ("schemaVersion", "1"), ("formatVersion", "1"), ("generatedAt", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)),
        ("cohortCount", cohorts.ToString(CultureInfo.InvariantCulture)), ("dimensions", dims.ToString(CultureInfo.InvariantCulture)),
        ("itemCount", globalRows.ToString(CultureInfo.InvariantCulture)), ("cohortItemCount", cohortRows.ToString(CultureInfo.InvariantCulture)),
        ("trainedReaders", placedReaders.ToString(CultureInfo.InvariantCulture)), ("trainingFold", trainedOn), ("reserveSpec", reserveSpec),
        ("tasteTrainingFold", tasteFold), ("tasteReserveSpec", tasteReserve), ("completionP99", p99.ToString(CultureInfo.InvariantCulture)),
        ("minCohortCompletions", minCohortCompletions.ToString(CultureInfo.InvariantCulture)), ("minCohortRaters", minCohortRaters.ToString(CultureInfo.InvariantCulture)),
        ("minGlobalCompletions", minGlobalCompletions.ToString(CultureInfo.InvariantCulture)), ("minGlobalRaters", minGlobalRaters.ToString(CultureInfo.InvariantCulture)),
        ("minCohortReaders", minCohortReaders.ToString(CultureInfo.InvariantCulture)), ("minReaderItems", minReaderItems.ToString(CultureInfo.InvariantCulture)),
        ("iterations", iterations.ToString(CultureInfo.InvariantCulture)), ("rng", seed.ToString(CultureInfo.InvariantCulture)),
        ("statuses", "COMPLETED"), ("source", "anilist-lists-cohorts"),
    };
    if (!string.IsNullOrWhiteSpace(bundleVersion)) metaRows.Add(("bundleVersion", bundleVersion));
    Db.WriteMeta(conn, metaRows);
    Db.Exec(conn, "VACUUM", 3600);
    return (globalRows, cohortRows);
}
