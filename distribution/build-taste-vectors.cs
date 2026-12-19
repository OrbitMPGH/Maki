#:project ../src/Maki.Metadata/Maki.Metadata.csproj
#:project EvalCommon/EvalCommon.csproj

using System.Diagnostics;
using System.Globalization;
using EvalCommon;
using Maki.Metadata.Embedding;
using Microsoft.Data.Sqlite;

EvalEnv.Init();

string workPath = Path.Combine(".artifacts", "coread-graph.db");
string dumpPath = Path.Combine(".artifacts", "mangabaka.full.db");
string outPath = Path.Combine(".artifacts", "taste-vectors.db");
int dims = 128, iterations = 15, minInteractions = 5, minReaderEntries = 300, foldOut = -1, foldCount = 0;
int threads = Environment.ProcessorCount, seed = 20260829;
float lambda = 6.0f, alpha = 12.0f;
string reserveSpec = "none";
(string Salt, int Bps)? reserveParsed = null;
string? bundleVersion = null;
var statuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "COMPLETED" };

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--work": workPath = args[++i]; break;
        case "--dump": dumpPath = args[++i]; break;
        case "--out": outPath = args[++i]; break;
        case "--dims": dims = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--iterations": iterations = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--lambda": lambda = float.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--alpha": alpha = float.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-interactions": minInteractions = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-reader-entries": minReaderEntries = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--threads": threads = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--rng": seed = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--all-statuses": statuses = new(StringComparer.OrdinalIgnoreCase) { "COMPLETED", "REPEATING", "CURRENT", "DROPPED", "PAUSED", "PLANNING" }; break;
        case "--statuses": statuses = new(args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase); break;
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

foreach (var (name, path) in new[] { ("working database", workPath), ("dump", dumpPath) })
    if (!File.Exists(path)) { Console.WriteLine($"error: no {name} at {path}"); return 2; }

Console.WriteLine($"work     : {workPath}\ndump     : {dumpPath}\nfactors  : {dims} dims, {iterations} iterations, lambda {lambda}, alpha {alpha}\nthreads  : {threads}\nstatuses : {string.Join(", ", statuses.OrderBy(x => x, StringComparer.Ordinal))}");
if (foldCount > 0) Console.WriteLine($"fold     : holding reader fold {foldOut} of {foldCount} OUT of training");
if (reserveParsed is not null) Console.WriteLine($"reserve  : excluding outer reserve '{reserveSpec}'");

var clock = Stopwatch.StartNew();
var raw = new List<(int User, long Media, float Weight, bool Positive)>(12_000_000);
var userMean = new Dictionary<int, (double Sum, int Count)>();
var userSize = new Dictionary<int, int>();

using (var conn = Db.OpenReadOnly(workPath))
{
    if (Db.IsEvalOnlyWorkDb(conn)) { Console.Error.WriteLine($"error: refusing to train taste vectors from eval-only database {workPath}"); return 2; }

    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "SELECT user_id, score FROM user_entry";
        cmd.CommandTimeout = 1800;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var user = (int)r.GetInt64(0);
            userSize[user] = userSize.GetValueOrDefault(user) + 1;
            var sc = r.GetInt32(1);
            if (sc > 0) { var (s, c) = userMean.GetValueOrDefault(user); userMean[user] = (s + sc, c + 1); }
        }
    }
    Console.WriteLine($"readers  : {userSize.Count:N0} lists, {userMean.Count:N0} of them scoring anything ({clock.Elapsed.TotalSeconds:F0}s)");

    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "SELECT user_id, media_id, score, status FROM user_entry";
        cmd.CommandTimeout = 1800;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var user = (int)r.GetInt64(0);
            if ((foldCount > 0 && UserFold.Of(user, foldCount) == foldOut)
                || (reserveParsed is { } res && UserReserve.IsReserved(user, res.Salt, res.Bps))
                || userSize.GetValueOrDefault(user) < minReaderEntries) continue;
            var status = r.GetString(3);
            if (!statuses.Contains(status)) continue;
            var sw = StatusWeight(status);
            if (sw <= 0) continue;
            var positive = status != "DROPPED";
            var weight = sw;
            var sc = r.GetInt32(2);
            if (sc > 0 && userMean.TryGetValue(user, out var st) && st.Count >= 5)
            {
                var z = Math.Clamp((sc - (st.Sum / st.Count)) / 15.0, -2.0, 2.0);
                if (z < -0.75) { positive = false; weight = sw * (float)Math.Abs(z); }
                else weight = sw * (float)(1.0 + (0.5 * z));
            }
            weight *= (float)(Math.Log(1 + 256) / Math.Log(1 + Math.Max(1, userSize.GetValueOrDefault(user, 1))));
            if (weight > 0) raw.Add((user, r.GetInt64(1), weight, positive));
        }
    }
}
Console.WriteLine($"loaded   : {raw.Count:N0} interactions ({clock.Elapsed.TotalSeconds:F0}s)");

var mediaCount = new Dictionary<long, int>(200_000);
foreach (var (_, media, _, _) in raw) mediaCount[media] = mediaCount.GetValueOrDefault(media) + 1;
var itemSlot = new Dictionary<long, int>(mediaCount.Count);
var itemMedia = new List<long>(mediaCount.Count);
foreach (var (media, count) in mediaCount)
    if (count >= minInteractions) { itemSlot[media] = itemMedia.Count; itemMedia.Add(media); }

var userSlot = new Dictionary<int, int>(userSize.Count);
var kept = new List<(int U, int I, float W, bool P)>(raw.Count);
foreach (var (user, media, w, p) in raw)
{
    if (!itemSlot.TryGetValue(media, out var item)) continue;
    if (!userSlot.TryGetValue(user, out var u)) userSlot[user] = u = userSlot.Count;
    kept.Add((u, item, w, p));
}
raw.Clear(); raw.TrimExcess();

var (users, items) = (userSlot.Count, itemMedia.Count);
Console.WriteLine($"matrix   : {users:N0} readers x {items:N0} items ( >= {minInteractions} interactions ), {kept.Count:N0} cells, {kept.Count(k => !k.P):N0} of them negative");
if (items == 0 || users == 0) { Console.WriteLine("error: nothing left to train on."); return 1; }

var byUser = Csr.Build(users, kept, k => k.U, k => k.I, k => k.P ? 1 + (alpha * k.W) : -(1 + (alpha * k.W)));
var byItem = Csr.Build(items, kept, k => k.I, k => k.U, k => k.P ? 1 + (alpha * k.W) : -(1 + (alpha * k.W)));
kept.Clear(); kept.TrimExcess();
Console.WriteLine($"csr      : built ({clock.Elapsed.TotalSeconds:F0}s)");

var rng = new Random(seed);
float[] x = new float[users * dims], y = new float[items * dims];
for (var i = 0; i < x.Length; i++) x[i] = (float)((rng.NextDouble() - 0.5) * 0.01);
for (var i = 0; i < y.Length; i++) y[i] = (float)((rng.NextDouble() - 0.5) * 0.01);

var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) };
for (var it = 1; it <= iterations; it++)
{
    var pass = Stopwatch.StartNew();
    Als.Solve(x, y, byUser, users, items, dims, lambda, parallel);
    Als.Solve(y, x, byItem, items, users, dims, lambda, parallel);
    Console.WriteLine($"  iteration {it}/{iterations}: {pass.Elapsed.TotalSeconds:F0}s");
}

var crossRef = Db.CrossReferenceAniList(dumpPath);
Console.WriteLine($"cross-ref: {crossRef.Count:N0} AniList ids map to recommendable series");

var vectors = new List<(long Id, float Scale, byte[] Blob)>(items);
var seen = new HashSet<long>(items);
var buffer = new sbyte[dims];
var unit = new float[dims];
for (var item = 0; item < items; item++)
{
    if (!crossRef.TryGetValue(itemMedia[item], out var mb) || !seen.Add(mb)) continue;
    var norm = 0.0;
    for (var d = 0; d < dims; d++) norm += y[(item * dims) + d] * (double)y[(item * dims) + d];
    norm = Math.Sqrt(norm);
    if (norm <= 1e-6) continue;
    for (var d = 0; d < dims; d++) unit[d] = (float)(y[(item * dims) + d] / norm);
    var scale = EmbeddingMath.Quantize(unit, buffer);
    var blob = new byte[dims];
    for (var d = 0; d < dims; d++) blob[d] = unchecked((byte)buffer[d]);
    vectors.Add((mb, scale, blob));
}
Console.WriteLine($"vectors  : {vectors.Count:N0} mapped to MangaBaka ids");

Write(outPath, vectors, dims, foldCount, foldOut, reserveSpec, bundleVersion, users, items,
    string.Join(",", statuses.OrderBy(s => s, StringComparer.Ordinal)), lambda, alpha, iterations, minInteractions, minReaderEntries);
Console.WriteLine($"\ndone     : {outPath} ({new FileInfo(outPath).Length / 1024.0 / 1024.0:F1} MB, {clock.Elapsed.TotalSeconds:F0}s total)");
return 0;

static float StatusWeight(string s) => s switch
{
    "REPEATING" => 1.6f, "COMPLETED" => 1.0f, "CURRENT" => 0.7f,
    "DROPPED" => 1.0f, "PAUSED" => 0.3f, "PLANNING" => 0.25f, _ => 0f,
};

static void Write(string outPath, List<(long Id, float Scale, byte[] Blob)> vectors, int dims, int foldCount, int foldOut,
    string reserveSpec, string? bundleVersion, int users, int items, string statusList, float lambda, float alpha,
    int iterations, int minInteractions, int minReaderEntries)
{
    File.Delete(outPath);
    if (Path.GetDirectoryName(outPath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
    using var conn = Db.OpenReadWrite(outPath);
    Db.Exec(conn, "PRAGMA journal_mode = OFF; PRAGMA synchronous = OFF; CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL); CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);", 3600);
    using (var tx = conn.BeginTransaction())
    {
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO item_vectors (id, scale, vec) VALUES ($i, $s, $v)";
        var (pi, ps, pv) = (ins.Parameters.Add("$i", SqliteType.Integer), ins.Parameters.Add("$s", SqliteType.Real), ins.Parameters.Add("$v", SqliteType.Blob));
        foreach (var (id, sc, blob) in vectors) { (pi.Value, ps.Value, pv.Value) = (id, sc, blob); ins.ExecuteNonQuery(); }
        tx.Commit();
    }
    var trainedOn = foldCount == 0 ? "all" : string.Join(',', Enumerable.Range(0, foldCount).Where(f => f != foldOut));
    var metaRows = new List<(string, string)>
    {
        ("schemaVersion", "1"), ("formatVersion", "1"), ("generatedAt", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)),
        ("dimensions", dims.ToString(CultureInfo.InvariantCulture)), ("itemCount", vectors.Count.ToString(CultureInfo.InvariantCulture)),
        ("trainedItems", items.ToString(CultureInfo.InvariantCulture)), ("trainedReaders", users.ToString(CultureInfo.InvariantCulture)),
        ("trainingFold", trainedOn), ("reserveSpec", reserveSpec), ("statuses", statusList),
        ("lambda", lambda.ToString(CultureInfo.InvariantCulture)), ("alpha", alpha.ToString(CultureInfo.InvariantCulture)),
        ("iterations", iterations.ToString(CultureInfo.InvariantCulture)), ("minInteractions", minInteractions.ToString(CultureInfo.InvariantCulture)),
        ("minReaderEntries", minReaderEntries.ToString(CultureInfo.InvariantCulture)), ("source", "anilist-lists-ials"),
    };
    if (!string.IsNullOrWhiteSpace(bundleVersion)) metaRows.Add(("bundleVersion", bundleVersion));
    Db.WriteMeta(conn, metaRows);
    Db.Exec(conn, "VACUUM", 3600);
}

file sealed class Csr
{
    public required int[] Offsets { get; init; }
    public required int[] Indices { get; init; }
    public required float[] Values { get; init; }

    public static Csr Build<T>(int rows, List<T> cells, Func<T, int> row, Func<T, int> col, Func<T, float> val)
    {
        var offsets = new int[rows + 1];
        foreach (var c in cells) offsets[row(c) + 1]++;
        for (var i = 0; i < rows; i++) offsets[i + 1] += offsets[i];
        var cursor = (int[])offsets.Clone();
        int[] indices = new int[cells.Count];
        float[] values = new float[cells.Count];
        foreach (var c in cells) { var slot = cursor[row(c)]++; indices[slot] = col(c); values[slot] = val(c); }
        return new() { Offsets = offsets, Indices = indices, Values = values };
    }
}

file sealed class Scratch(int dims)
{
    public float[] B { get; } = new float[dims];
    public float[] R { get; } = new float[dims];
    public float[] P { get; } = new float[dims];
    public float[] Ap { get; } = new float[dims];
}

file static class Als
{
    public static void Solve(float[] solveFor, float[] fixedFactors, Csr matrix, int rows, int otherRows, int dims, float lambda, ParallelOptions parallel)
    {
        var gram = new float[dims * dims];
        for (var r = 0; r < otherRows; r++)
        {
            var off = r * dims;
            for (var a = 0; a < dims; a++)
            {
                var va = fixedFactors[off + a];
                if (va == 0) continue;
                var gr = a * dims;
                for (var b = 0; b < dims; b++) gram[gr + b] += va * fixedFactors[off + b];
            }
        }
        Parallel.For(0, rows, parallel, () => new Scratch(dims), (row, _, s) => { SolveRow(solveFor, fixedFactors, matrix, row, dims, lambda, gram, s); return s; }, _ => { });
    }

    private static void SolveRow(float[] solveFor, float[] fixedFactors, Csr matrix, int row, int dims, float lambda, float[] gram, Scratch s)
    {
        int start = matrix.Offsets[row], end = matrix.Offsets[row + 1], target = row * dims;
        float[] b = s.B, res = s.R, dir = s.P, prod = s.Ap;
        Array.Clear(b);
        for (var k = start; k < end; k++)
        {
            var conf = matrix.Values[k];
            if (conf <= 0) continue;
            var off = matrix.Indices[k] * dims;
            for (var d = 0; d < dims; d++) b[d] += conf * fixedFactors[off + d];
        }
        Multiply(solveFor, target, prod, fixedFactors, matrix, start, end, dims, lambda, gram);
        var rr = 0.0;
        for (var d = 0; d < dims; d++) { res[d] = b[d] - prod[d]; dir[d] = res[d]; rr += res[d] * (double)res[d]; }
        for (var step = 0; step < 3 && rr > 1e-10; step++)
        {
            Multiply(dir, 0, prod, fixedFactors, matrix, start, end, dims, lambda, gram);
            var den = 0.0;
            for (var d = 0; d < dims; d++) den += dir[d] * (double)prod[d];
            if (den <= 1e-12) break;
            double stepSize = rr / den, next = 0.0;
            for (var d = 0; d < dims; d++) { solveFor[target + d] += (float)(stepSize * dir[d]); res[d] -= (float)(stepSize * prod[d]); next += res[d] * (double)res[d]; }
            var beta = next / rr;
            rr = next;
            for (var d = 0; d < dims; d++) dir[d] = (float)(res[d] + (beta * dir[d]));
        }
    }

    private static void Multiply(float[] v, int vOff, float[] result, float[] fixedFactors, Csr matrix, int start, int end, int dims, float lambda, float[] gram)
    {
        for (var a = 0; a < dims; a++)
        {
            var sum = 0.0; var gr = a * dims;
            for (var b = 0; b < dims; b++) sum += gram[gr + b] * v[vOff + b];
            result[a] = (float)sum + (lambda * v[vOff + a]);
        }
        for (var k = start; k < end; k++)
        {
            var off = matrix.Indices[k] * dims; var dot = 0.0;
            for (var d = 0; d < dims; d++) dot += fixedFactors[off + d] * (double)v[vOff + d];
            var extra = (Math.Abs(matrix.Values[k]) - 1) * dot;
            for (var d = 0; d < dims; d++) result[d] += (float)(extra * fixedFactors[off + d]);
        }
    }
}
