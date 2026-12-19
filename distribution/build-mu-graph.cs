#:project EvalCommon/EvalCommon.csproj

using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using EvalCommon;
using Microsoft.Data.Sqlite;

EvalEnv.Init();

var (dumpPath, outPath, minWeight) = (Path.Combine(".artifacts", "mangabaka.full.db"), Path.Combine(".artifacts", "mu-edges.db"), 0L);
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--dump": dumpPath = args[++i]; break;
        case "--out": outPath = args[++i]; break;
        case "--min-weight": minWeight = long.Parse(args[++i], CultureInfo.InvariantCulture); break;
        default:
            Console.WriteLine($"error: unknown argument '{args[i]}'\nusage: build-mu-graph.cs [--dump <path>] [--out <path>] [--min-weight N]");
            return 2;
    }
}

if (!File.Exists(dumpPath))
{
    Console.WriteLine($"error: no dump at {dumpPath}\n  This tool needs the FULL dump (series.full.sqlite.zst), not the standard one.");
    return 2;
}

Console.WriteLine($"dump     : {dumpPath}\nout      : {outPath}");
using var src = Db.OpenReadOnly(dumpPath);

const string Recommendable = "state = 'active' AND rating IS NOT NULL AND type != 'novel'";
const string CategoryCol = "source_manga_updates_response_category_recommendations";
const string HumanCol = "source_manga_updates_response_recommendations";
const string IdCol = "source_manga_updates_response_series_id";

foreach (var col in new[] { CategoryCol, HumanCol, IdCol })
    if (!Db.HasColumn(src, "series", col))
    {
        Console.WriteLine($"error: this dump has no '{col}' column.\n       That column exists only in the MangaBaka FULL dump. Fetch series.full.sqlite.zst.");
        return 1;
    }

if (Db.Count(src, $"SELECT COUNT(*) FROM series WHERE {IdCol} IS NOT NULL") == 0)
{
    Console.WriteLine($"error: '{IdCol}' is present but 100% NULL in this dump.\n       That is what the STANDARD dump looks like. Fetch series.full.sqlite.zst.");
    return 1;
}

var clock = Stopwatch.StartNew();
var byMuId = new Dictionary<long, long>(150_000);
using (var cmd = src.CreateCommand())
{
    cmd.CommandText = $"SELECT {IdCol}, id FROM series WHERE {Recommendable} AND {IdCol} IS NOT NULL ORDER BY COALESCE(popularity_global_current, 2147483647)";
    cmd.CommandTimeout = 600;
    using var r = cmd.ExecuteReader();
    while (r.Read())
        if (!r.IsDBNull(0) && long.TryParse(r.GetValue(0).ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var muId))
            byMuId.TryAdd(muId, r.GetInt64(1));
}
Console.WriteLine($"cross-ref: {byMuId.Count:N0} MangaUpdates ids map to recommendable series ({clock.Elapsed.TotalSeconds:F0}s)");

var pairs = new Dictionary<(long A, long B), Edge>(400_000);
var (catRows, catEdges, catUnmapped) = Fold(CategoryCol, true);
var (humRows, humEdges, humUnmapped) = Fold(HumanCol, false);

Console.WriteLine($"\ncategory : {catRows:N0} source rows, {catEdges:N0} edges, {catUnmapped:N0} targets not in the recommendable set");
Console.WriteLine($"human    : {humRows:N0} source rows, {humEdges:N0} edges, {humUnmapped:N0} unmapped");
Console.WriteLine($"folded   : {pairs.Count:N0} undirected pairs over {pairs.Keys.SelectMany(k => new[] { k.A, k.B }).Distinct().Count():N0} series");

if (minWeight > 0)
{
    var before = pairs.Count;
    foreach (var k in pairs.Where(p => p.Value.Category < minWeight && p.Value.Human < minWeight).Select(p => p.Key).ToList())
        pairs.Remove(k);
    Console.WriteLine($"floor    : --min-weight {minWeight} dropped {before - pairs.Count:N0} pairs");
}
if (pairs.Count == 0) { Console.WriteLine("error: no pairs survived. Nothing written."); return 1; }

Write();
Console.WriteLine($"\ndone     : {outPath} ({new FileInfo(outPath).Length / 1024.0 / 1024.0:F1} MB, {clock.Elapsed.TotalSeconds:F0}s total)");
return 0;

(int Rows, int Edges, int Unmapped) Fold(string column, bool category)
{
    using var cmd = src.CreateCommand();
    cmd.CommandText = $"SELECT id, {column} FROM series WHERE {Recommendable} AND {column} IS NOT NULL AND {column} != '[]'";
    cmd.CommandTimeout = 600;
    using var r = cmd.ExecuteReader();
    int rows = 0, edges = 0, unmapped = 0;
    while (r.Read())
    {
        var from = r.GetInt64(0);
        rows++;
        List<(long To, long Weight)> targets;
        try { targets = ParseTargets(r.GetString(1), byMuId, ref unmapped); }
        catch (JsonException) { continue; }
        foreach (var (to, weight) in targets)
        {
            if (to == from || weight <= 0) continue;
            var key = from < to ? (from, to) : (to, from);
            ref var edge = ref CollectionsMarshal.GetValueRefOrAddDefault(pairs, key, out _);
            var bit = from < to ? 1 : 2;
            if (category) { edge.Category = Math.Max(edge.Category, weight); edge.CategoryDirections |= bit; }
            else { edge.Human = Math.Max(edge.Human, weight); edge.HumanDirections |= bit; }
            edges++;
        }
        if (rows % 10_000 == 0) Console.Write($"\r  {(category ? "category" : "human")}: {rows:N0} rows, {pairs.Count:N0} pairs   ");
    }
    Console.Write("\r".PadRight(64) + "\r");
    return (rows, edges, unmapped);
}

void Write()
{
    File.Delete(outPath);
    if (Path.GetDirectoryName(outPath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
    using var dst = Db.OpenReadWrite(outPath);
    Db.Exec(dst, "PRAGMA journal_mode = OFF; PRAGMA synchronous = OFF;", 3600);
    Db.Exec(dst, """
        CREATE TABLE pair (
            a_id INTEGER NOT NULL, b_id INTEGER NOT NULL,
            category_weight INTEGER NOT NULL DEFAULT 0, human_weight INTEGER NOT NULL DEFAULT 0,
            directions INTEGER NOT NULL DEFAULT 1, PRIMARY KEY (a_id, b_id)
        ) WITHOUT ROWID;
        CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        """, 3600);

    Console.Write("  writing...   ");
    using (var tx = dst.BeginTransaction())
    {
        using var ins = dst.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO pair (a_id, b_id, category_weight, human_weight, directions) VALUES ($a, $b, $c, $h, $d)";
        var (pa, pb, pc, ph, pd) = (ins.Parameters.Add("$a", SqliteType.Integer), ins.Parameters.Add("$b", SqliteType.Integer),
            ins.Parameters.Add("$c", SqliteType.Integer), ins.Parameters.Add("$h", SqliteType.Integer), ins.Parameters.Add("$d", SqliteType.Integer));
        foreach (var ((a, b), e) in pairs)
        {
            (pa.Value, pb.Value, pc.Value, ph.Value) = (a, b, e.Category, e.Human);
            pd.Value = BitOperations.PopCount((uint)(e.CategoryDirections | e.HumanDirections));
            ins.ExecuteNonQuery();
        }
        tx.Commit();
    }
    Console.Write("\r".PadRight(64) + "\r");
    Db.Exec(dst, "CREATE INDEX ix_pair_b ON pair (b_id, a_id)", 3600);

    var series = pairs.Keys.SelectMany(k => new[] { k.A, k.B }).Distinct().Count();
    using (var tx = dst.BeginTransaction())
    {
        using var meta = dst.CreateCommand();
        meta.Transaction = tx;
        meta.CommandText = "INSERT INTO meta (key, value) VALUES ($k, $v)";
        var (pk, pv) = (meta.Parameters.Add("$k", SqliteType.Text), meta.Parameters.Add("$v", SqliteType.Text));
        foreach (var (k, v) in new (string, string)[]
        {
            ("schemaVersion", "1"), ("generatedAt", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)),
            ("pairCount", pairs.Count.ToString(CultureInfo.InvariantCulture)), ("seriesCount", series.ToString(CultureInfo.InvariantCulture)),
            ("source", "mangaupdates-dump"), ("categoryPairs", pairs.Values.Count(e => e.Category > 0).ToString(CultureInfo.InvariantCulture)),
            ("humanPairs", pairs.Values.Count(e => e.Human > 0).ToString(CultureInfo.InvariantCulture)),
        })
        { (pk.Value, pv.Value) = (k, v); meta.ExecuteNonQuery(); }
        tx.Commit();
    }
    Console.Write("  vacuuming... ");
    Db.Exec(dst, "VACUUM", 3600);
    Console.Write("\r".PadRight(64) + "\r");
}

static List<(long To, long Weight)> ParseTargets(string json, Dictionary<long, long> byMuId, ref int unmapped)
{
    var result = new List<(long, long)>();
    using var doc = JsonDocument.Parse(json);
    if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
    foreach (var e in doc.RootElement.EnumerateArray())
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("series_id", out var idEl) || !TryLong(idEl, out var muId)) continue;
        if (!byMuId.TryGetValue(muId, out var mbId)) { unmapped++; continue; }
        result.Add((mbId, e.TryGetProperty("weight", out var w) && TryLong(w, out var parsed) ? parsed : 1));
    }
    return result;
}

static bool TryLong(JsonElement el, out long v)
{
    if (el.ValueKind == JsonValueKind.Number) return el.TryGetInt64(out v);
    if (el.ValueKind == JsonValueKind.String) return long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
    v = 0;
    return false;
}

file struct Edge { public long Category, Human; public int CategoryDirections, HumanDirections; }
