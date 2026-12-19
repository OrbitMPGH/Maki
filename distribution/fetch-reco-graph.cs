#:project EvalCommon/EvalCommon.csproj

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EvalCommon;
using Microsoft.Data.Sqlite;

EvalEnv.Init();

var configDir = EvalEnv.ConfigDir();
var artifactsDir = Path.Combine(Directory.GetCurrentDirectory(), ".artifacts");
Directory.CreateDirectory(artifactsDir);

const string ApiUserAgent = "Maki-reco-graph/1.0 (+https://github.com/OrbitMPGH/Maki)";
const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36";

string mode = "fetch", provider = "anilist";
string dumpPath = Path.Combine(configDir, "mangabaka.db"), graphPath = Path.Combine(artifactsDir, "reco-graph.db"), exportPath = Path.Combine(artifactsDir, "reco-edges.db");
int top = 0, rpm = 0, batchSize = 10, pages = 1, minVotes = 1, maxRequests = 0;
bool retryErrors = false, graphPathGiven = false;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "fetch" or "stats" or "export": mode = args[i]; break;
        case "--provider": provider = args[++i].Trim().ToLowerInvariant(); break;
        case "--dump": dumpPath = Path.GetFullPath(args[++i]); break;
        case "--graph": graphPath = Path.GetFullPath(args[++i]); graphPathGiven = true; break;
        case "--out-db": exportPath = Path.GetFullPath(args[++i]); break;
        case "--top": top = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--rpm": rpm = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--batch": batchSize = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--pages": pages = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-votes": minVotes = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--retry-errors": retryErrors = true; break;
        case "--max-requests": maxRequests = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        default: Console.WriteLine($"error: unknown argument '{args[i]}'"); return 2;
    }
}

if (provider is not ("anilist" or "mal" or "both")) { Console.WriteLine($"error: unknown provider '{provider}' (expected anilist, mal or both)"); return 2; }
if (!File.Exists(dumpPath)) { Console.WriteLine($"error: no MangaBaka dump at {dumpPath}"); return 2; }

batchSize = Math.Clamp(batchSize, 1, 25);
pages = Math.Clamp(pages, 1, 20);
var titlesPerRequest = Math.Max(1, batchSize / pages);

if (!graphPathGiven && !File.Exists(graphPath) && File.Exists(Path.Combine(configDir, "reco-graph.db")))
{
    Console.WriteLine($"error: no reco-graph.db in {artifactsDir}, but one exists in {configDir}.\n       These moved to .artifacts. Move it across (with any -wal/-shm sidecars)\n       or pass the old path explicitly; starting fresh would discard that run.");
    return 2;
}

Console.WriteLine($"config   : {configDir}\nartifacts: {artifactsDir}\ndump     : {dumpPath}\ngraph    : {graphPath}\nmode     : {mode}\n");

using var graph = Graph.Open(graphPath);
return mode switch { "stats" => Stats(), "export" => Export(), _ => await Fetch() };

async Task<int> Fetch()
{
    string[] providers = provider == "both" ? ["anilist", "mal"] : [provider];
    var load = Stopwatch.StartNew();
    var catalogue = Catalogue.Load(dumpPath);
    Console.WriteLine($"catalogue: {catalogue.Rows.Count} cross-referenced series in {load.Elapsed.TotalSeconds:F1}s\n           {catalogue.ByAniList.Count} AniList ids, {catalogue.ByMal.Count} MAL ids{(catalogue.Collisions > 0 ? $", {catalogue.Collisions} id collisions resolved by popularity" : "")}\n");

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; Console.WriteLine("\ninterrupt: finishing current batch, then stopping (rerun to resume)"); cts.Cancel(); };

    using var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All };
    using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };

    foreach (var p in providers)
    {
        var targets = catalogue.TargetsFor(p, top);
        var done = graph.CompletedIds(p, retryErrors);
        var pending = targets.Where(t => !done.Contains(t.RemoteId)).ToList();
        Console.WriteLine($"[{p}] {targets.Count} candidates, {done.Count} already fetched, {pending.Count} to go");
        if (pending.Count == 0) { Console.WriteLine(); continue; }

        var pacer = new Pacer(rpm > 0 ? rpm : p == "anilist" ? 25 : 30, p == "mal" ? 1 : 0);
        var run = p == "anilist"
            ? await FetchAniList(http, pacer, catalogue, pending, cts.Token)
            : await FetchMal(http, pacer, catalogue, pending, cts.Token);
        Console.WriteLine($"\n[{p}] {run.Ok} with recommendations, {run.Empty} with none, {run.Missing} not found, {run.Errors} errored\n[{p}] {run.Edges} edges written, {run.Unmapped} targets dropped (no MangaBaka cross-reference)\n");
        if (cts.IsCancellationRequested) break;
    }

    graph.SetMeta("last_run_utc", DateTime.UtcNow.ToString("O"));
    Stats();
    return cts.IsCancellationRequested ? 130 : 0;
}

async Task<RunTotals> FetchAniList(HttpClient http, Pacer pacer, Catalogue catalogue, List<Target> pending, CancellationToken ct)
{
    var totals = new RunTotals();
    var progress = new Progress(pending.Count);
    var requests = 0;
    for (var i = 0; i < pending.Count && !ct.IsCancellationRequested; i += titlesPerRequest)
    {
        if (maxRequests > 0 && requests >= maxRequests) { Console.WriteLine($"\nstopping: --max-requests {maxRequests} reached"); break; }
        var batch = pending.Skip(i).Take(titlesPerRequest).ToList();
        var results = await AniListBatch(http, pacer, batch, ct);
        requests++;
        graph.WriteBatch("anilist", batch, results, catalogue, minVotes, totals);
        progress.Advance(batch.Count, extra: $"{totals.Edges} edges");
        if (totals.Broken) { Console.WriteLine($"\naborting: {totals.ErrorStreak} consecutive failures - AniList looks down, rerun with --retry-errors once it is back"); break; }
    }
    return totals;
}

async Task<List<RemoteResult?>> AniListBatch(HttpClient http, Pacer pacer, List<Target> batch, CancellationToken ct)
{
    var sb = new StringBuilder("query {");
    for (var i = 0; i < batch.Count; i++)
        for (var p = 1; p <= pages; p++)
            sb.Append(CultureInfo.InvariantCulture, $" a{i}p{p}: Media(id: {batch[i].RemoteId}, type: MANGA) {{ id recommendations(sort: RATING_DESC, page: {p}, perPage: 25) {{ nodes {{ rating mediaRecommendation {{ id type }} }} }} }} ");
    sb.Append(" }");

    var payload = new MemoryStream();
    using (var w = new Utf8JsonWriter(payload)) { w.WriteStartObject(); w.WriteString("query", sb.ToString()); w.WriteEndObject(); }

    var body = await Post(http, pacer, "https://graphql.anilist.co", payload.ToArray(), ct);
    if (body is null) return Enumerable.Repeat<RemoteResult?>(RemoteResult.Failed("request failed"), batch.Count).ToList();

    using var doc = JsonDocument.Parse(body);
    if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
    {
        if (batch.Count > 1)
        {
            var split = new List<RemoteResult?>();
            foreach (var one in batch) split.AddRange(await AniListBatch(http, pacer, [one], ct));
            return split;
        }
        var msg = doc.RootElement.TryGetProperty("errors", out var errs) && errs.GetArrayLength() > 0 && errs[0].TryGetProperty("message", out var m) ? m.GetString() ?? "error" : "no data";
        return [RemoteResult.Failed(msg)];
    }

    var results = new List<RemoteResult?>(batch.Count);
    for (var i = 0; i < batch.Count; i++)
    {
        if (!data.TryGetProperty($"a{i}p1", out var first) || first.ValueKind != JsonValueKind.Object) { results.Add(null); continue; }
        var edges = new List<RemoteEdge>();
        var seen = new HashSet<int>();
        for (var p = 1; p <= pages; p++)
        {
            if (p > 1 && (!data.TryGetProperty($"a{i}p{p}", out first) || first.ValueKind != JsonValueKind.Object)) break;
            if (!first.TryGetProperty("recommendations", out var recs) || !recs.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array || nodes.GetArrayLength() == 0) break;
            foreach (var rec in nodes.EnumerateArray())
            {
                if (!rec.TryGetProperty("mediaRecommendation", out var t) || t.ValueKind != JsonValueKind.Object) continue;
                if (!t.TryGetProperty("type", out var tp) || tp.GetString() != "MANGA") continue;
                if (!t.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out var tid) || !seen.Add(tid)) continue;
                edges.Add(new RemoteEdge(tid, rec.TryGetProperty("rating", out var r) && r.TryGetInt32(out var v) ? v : 0));
            }
        }
        results.Add(RemoteResult.Ok(edges));
    }
    return results;
}

async Task<RunTotals> FetchMal(HttpClient http, Pacer pacer, Catalogue catalogue, List<Target> pending, CancellationToken ct)
{
    var totals = new RunTotals();
    var progress = new Progress(pending.Count);
    var requests = 0;
    foreach (var target in pending)
    {
        if (ct.IsCancellationRequested) break;
        if (maxRequests > 0 && requests >= maxRequests) { Console.WriteLine($"\nstopping: --max-requests {maxRequests} reached"); break; }
        var page = await GetPage(http, pacer, Mal.RecommendationsUrl(target.RemoteId), ct);
        requests++;
        var result = page.NotFound ? null : page.Body is null ? RemoteResult.Failed("request failed") : RemoteResult.Ok(Mal.ParseRecommendations(page.Body, target.RemoteId));
        graph.WriteBatch("mal", [target], [result], catalogue, minVotes, totals);
        progress.Advance(1, extra: $"{totals.Edges} edges");
        if (totals.Broken) { Console.WriteLine($"\naborting: {totals.ErrorStreak} consecutive failures - MAL looks unreachable or is refusing us, rerun with --retry-errors later"); break; }
    }
    return totals;
}

async Task<string?> Post(HttpClient http, Pacer pacer, string url, byte[] payload, CancellationToken ct) =>
    (await Send(http, pacer, () =>
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(payload) };
        req.Headers.Add("User-Agent", ApiUserAgent);
        req.Headers.Add("Accept", "application/json");
        req.Content.Headers.ContentType = new("application/json");
        return req;
    }, ct)).Body;

Task<Page> GetPage(HttpClient http, Pacer pacer, string url, CancellationToken ct) =>
    Send(http, pacer, () =>
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("User-Agent", BrowserUserAgent);
        req.Headers.Add("Accept", "text/html,application/xhtml+xml");
        return req;
    }, ct);

async Task<Page> Send(HttpClient http, Pacer pacer, Func<HttpRequestMessage> factory, CancellationToken ct)
{
    for (var attempt = 0; attempt < 5 && !ct.IsCancellationRequested; attempt++)
    {
        await pacer.WaitAsync(ct);
        HttpResponseMessage response;
        try { response = await http.SendAsync(factory(), ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return Page.Failed; }
        catch (Exception ex) { Console.WriteLine($"\nwarn: {ex.GetType().Name} - retrying in {1 << attempt}s"); await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct); continue; }
        using (response)
        {
            pacer.Observe(response);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date is { } d ? d - DateTimeOffset.UtcNow : (TimeSpan?)null) ?? TimeSpan.FromSeconds(60);
                if (wait < TimeSpan.Zero) wait = TimeSpan.FromSeconds(60);
                pacer.Throttle();
                Console.WriteLine($"\nrate limited: sleeping {wait.TotalSeconds:F0}s, target now {pacer.Rpm} req/min");
                await Task.Delay(wait + TimeSpan.FromSeconds(1), ct);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.NotFound) return Page.Missing;
            if (!response.IsSuccessStatusCode) { Console.WriteLine($"\nwarn: HTTP {(int)response.StatusCode} - retrying in {1 << attempt}s"); await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct); continue; }
            return new Page(await response.Content.ReadAsStringAsync(ct), false);
        }
    }
    return Page.Failed;
}

int Stats()
{
    var (nodes, edges) = graph.EdgeCounts();
    Console.WriteLine($"graph\n  nodes with outgoing edges : {nodes}\n  edges                     : {edges}");
    foreach (var r in graph.PerProvider())
        Console.WriteLine($"\n{r.Provider}\n  attempted : {r.Attempted}\n  with recs : {r.Ok}   none: {r.Empty}   not found: {r.Missing}   errored: {r.Errors}\n  edges     : {r.Edges}");
    var degrees = graph.DegreeHistogram();
    if (degrees.Count > 0)
    {
        Console.WriteLine("\nout-degree distribution (nodes with >= 1 edge)");
        foreach (var (b, c) in degrees) Console.WriteLine($"  {b,8} : {c}");
    }
    if (File.Exists(dumpPath))
    {
        var active = Catalogue.CountActive(dumpPath);
        if (active > 0) Console.WriteLine($"\ncoverage : {nodes} / {active} active non-novel series ({100.0 * nodes / active:F1}%)");
    }
    return 0;
}

int Export()
{
    File.Delete(exportPath);
    using var outConn = Db.OpenReadWrite(exportPath);
    Db.Exec(outConn, """
        PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF;
        CREATE TABLE pair (a_id INTEGER NOT NULL, b_id INTEGER NOT NULL, anilist_votes INTEGER NOT NULL DEFAULT 0, mal_votes INTEGER NOT NULL DEFAULT 0, directions INTEGER NOT NULL DEFAULT 1, PRIMARY KEY (a_id, b_id)) WITHOUT ROWID;
        """);
    using (var attach = outConn.CreateCommand()) { attach.CommandText = "ATTACH DATABASE $src AS g"; attach.Parameters.AddWithValue("$src", graphPath); attach.ExecuteNonQuery(); }
    Db.Exec(outConn, """
        INSERT INTO pair (a_id, b_id, anilist_votes, mal_votes, directions)
        SELECT MIN(from_id, to_id), MAX(from_id, to_id),
               SUM(CASE WHEN provider = 'anilist' THEN votes ELSE 0 END),
               SUM(CASE WHEN provider = 'mal'     THEN votes ELSE 0 END),
               COUNT(DISTINCT from_id)
        FROM g.edge GROUP BY MIN(from_id, to_id), MAX(from_id, to_id);
        CREATE INDEX ix_pair_b ON pair (b_id, a_id);
        CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        """);
    var providers = new List<string>();
    foreach (var (name, col) in new[] { ("anilist", "anilist_votes"), ("mal", "mal_votes") })
        if (Db.Count(outConn, $"SELECT EXISTS (SELECT 1 FROM pair WHERE {col} > 0)") == 1) providers.Add(name);
    using (var meta = outConn.CreateCommand())
    {
        meta.CommandText = """
            INSERT INTO meta (key, value) VALUES
                ('schemaVersion', '1'), ('generatedAt', $at),
                ('pairCount', (SELECT COUNT(*) FROM pair)),
                ('seriesCount', (SELECT COUNT(*) FROM (SELECT a_id AS id FROM pair UNION SELECT b_id FROM pair))),
                ('providers', $providers)
            """;
        meta.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("O"));
        meta.Parameters.AddWithValue("$providers", string.Join(",", providers));
        meta.ExecuteNonQuery();
    }
    Db.Exec(outConn, "DETACH DATABASE g; VACUUM;");

    using var count = outConn.CreateCommand();
    count.CommandText = "SELECT COUNT(*), SUM(CASE WHEN directions = 2 THEN 1 ELSE 0 END) FROM pair";
    using var r = count.ExecuteReader();
    r.Read();
    Console.WriteLine($"exported : {exportPath}\n  pairs      : {r.GetInt64(0)}\n  reciprocal : {(r.IsDBNull(1) ? 0 : r.GetInt64(1))}\n  size       : {new FileInfo(exportPath).Length / 1024.0 / 1024.0:F1} MB");
    return 0;
}

internal readonly record struct Page(string? Body, bool NotFound) { public static Page Missing => new(null, true); public static Page Failed => new(null, false); }
internal readonly record struct Target(int MangaBakaId, int RemoteId, int Popularity);
internal readonly record struct RemoteEdge(int RemoteTargetId, int Votes);

internal sealed class RemoteResult
{
    public List<RemoteEdge> Edges { get; private init; } = [];
    public string? Error { get; private init; }
    public static RemoteResult Ok(List<RemoteEdge> edges) => new() { Edges = edges };
    public static RemoteResult Failed(string error) => new() { Error = error };
}

internal sealed class RunTotals
{
    public const int ErrorStreakLimit = 12;
    public int Ok, Empty, Missing, Errors, Edges, Unmapped, ErrorStreak;
    public bool Broken => ErrorStreak >= ErrorStreakLimit;
}

internal sealed class Catalogue
{
    private const int Unranked = int.MaxValue;
    public required List<Row> Rows { get; init; }
    public required Dictionary<int, int> ByAniList { get; init; }
    public required Dictionary<int, int> ByMal { get; init; }
    public int Collisions { get; private init; }

    public static Catalogue Load(string dumpPath)
    {
        var rows = new List<Row>(300_000);
        var popById = new Dictionary<int, int>(300_000);
        Dictionary<int, int> byAl = new(150_000), byMal = new(90_000);
        var collisions = 0;
        using var conn = Db.OpenReadOnly(dumpPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, source_anilist_id, source_my_anime_list_id, popularity_global_current FROM series WHERE state = 'active' AND type != 'novel' AND (source_anilist_id IS NOT NULL OR source_my_anime_list_id IS NOT NULL)";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            int id = (int)r.GetInt64(0), pop = r.IsDBNull(3) ? Unranked : (int)r.GetInt64(3);
            int? al = r.IsDBNull(1) ? null : (int)r.GetInt64(1), mal = r.IsDBNull(2) ? null : (int)r.GetInt64(2);
            rows.Add(new Row(id, al, mal, pop));
            popById[id] = pop;
            Claim(byAl, al, id, pop, popById, ref collisions);
            Claim(byMal, mal, id, pop, popById, ref collisions);
        }
        return new() { Rows = rows, ByAniList = byAl, ByMal = byMal, Collisions = collisions };

        static void Claim(Dictionary<int, int> map, int? key, int id, int pop, Dictionary<int, int> popById, ref int collisions)
        {
            if (key is not { } k) return;
            if (!map.TryGetValue(k, out var existing)) { map[k] = id; return; }
            collisions++;
            if (pop < popById[existing]) map[k] = id;
        }
    }

    public static int CountActive(string dumpPath)
    {
        using var conn = Db.OpenReadOnly(dumpPath);
        return (int)Db.Count(conn, "SELECT COUNT(*) FROM series WHERE state = 'active' AND type != 'novel'");
    }

    public List<Target> TargetsFor(string provider, int top)
    {
        var targets = Rows.Select(r => (r.Id, Remote: provider == "anilist" ? r.AniListId : r.MalId, r.Popularity))
            .Where(t => t.Remote is not null).OrderBy(t => t.Popularity).Select(t => new Target(t.Id, t.Remote!.Value, t.Popularity)).ToList();
        return top > 0 ? targets.Take(top).ToList() : targets;
    }

    public bool TryMap(string provider, int remoteId, out int mangaBakaId) => (provider == "anilist" ? ByAniList : ByMal).TryGetValue(remoteId, out mangaBakaId);
    internal readonly record struct Row(int Id, int? AniListId, int? MalId, int Popularity);
}

internal sealed class Graph(SqliteConnection conn) : IDisposable
{
    public static Graph Open(string path)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        var c = Db.OpenReadWrite(path);
        Db.Exec(c, """
            PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;
            CREATE TABLE IF NOT EXISTS edge (from_id INTEGER NOT NULL, to_id INTEGER NOT NULL, provider TEXT NOT NULL, votes INTEGER NOT NULL, PRIMARY KEY (from_id, to_id, provider)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS ix_edge_to ON edge (to_id, from_id);
            CREATE TABLE IF NOT EXISTS fetch_state (provider TEXT NOT NULL, remote_id INTEGER NOT NULL, mangabaka_id INTEGER NOT NULL, status TEXT NOT NULL, edges INTEGER NOT NULL DEFAULT 0, unmapped INTEGER NOT NULL DEFAULT 0, fetched_at TEXT NOT NULL, note TEXT, PRIMARY KEY (provider, remote_id)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            """);
        return new Graph(c);
    }

    public HashSet<int> CompletedIds(string provider, bool retryErrors)
    {
        var set = new HashSet<int>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = retryErrors ? "SELECT remote_id FROM fetch_state WHERE provider = $p AND status != 'error'" : "SELECT remote_id FROM fetch_state WHERE provider = $p";
        cmd.Parameters.AddWithValue("$p", provider);
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add((int)r.GetInt64(0));
        return set;
    }

    public void WriteBatch(string provider, IReadOnlyList<Target> batch, IReadOnlyList<RemoteResult?> results, Catalogue catalogue, int minVotes, RunTotals totals)
    {
        using var tx = conn.BeginTransaction();
        using var edge = conn.CreateCommand();
        edge.Transaction = tx;
        edge.CommandText = "INSERT INTO edge (from_id, to_id, provider, votes) VALUES ($f, $t, $p, $v) ON CONFLICT (from_id, to_id, provider) DO UPDATE SET votes = excluded.votes";
        var (fp, tp, vp) = (edge.Parameters.Add("$f", SqliteType.Integer), edge.Parameters.Add("$t", SqliteType.Integer), edge.Parameters.Add("$v", SqliteType.Integer));
        edge.Parameters.AddWithValue("$p", provider);

        using var state = conn.CreateCommand();
        state.Transaction = tx;
        state.CommandText = "INSERT INTO fetch_state (provider, remote_id, mangabaka_id, status, edges, unmapped, fetched_at, note) VALUES ($p, $r, $m, $s, $e, $u, $at, $n) ON CONFLICT (provider, remote_id) DO UPDATE SET status = excluded.status, edges = excluded.edges, unmapped = excluded.unmapped, fetched_at = excluded.fetched_at, note = excluded.note";
        state.Parameters.AddWithValue("$p", provider);
        state.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("O"));
        var (rp, mp, sp, ep, up, np) = (state.Parameters.Add("$r", SqliteType.Integer), state.Parameters.Add("$m", SqliteType.Integer), state.Parameters.Add("$s", SqliteType.Text), state.Parameters.Add("$e", SqliteType.Integer), state.Parameters.Add("$u", SqliteType.Integer), state.Parameters.Add("$n", SqliteType.Text));

        for (var i = 0; i < batch.Count; i++)
        {
            var target = batch[i];
            var result = i < results.Count ? results[i] : null;
            string status; int written = 0, unmapped = 0; string? note = null;
            if (result is null) { status = "missing"; totals.Missing++; totals.ErrorStreak = 0; }
            else if (result.Error is not null) { status = "error"; note = result.Error; totals.Errors++; totals.ErrorStreak++; }
            else
            {
                totals.ErrorStreak = 0;
                foreach (var e in result.Edges)
                {
                    if (e.Votes < minVotes) continue;
                    if (!catalogue.TryMap(provider, e.RemoteTargetId, out var to)) { unmapped++; continue; }
                    if (to == target.MangaBakaId) continue;
                    (fp.Value, tp.Value, vp.Value) = (target.MangaBakaId, to, e.Votes);
                    edge.ExecuteNonQuery();
                    written++;
                }
                status = written > 0 ? "ok" : "empty";
                if (written > 0) totals.Ok++; else totals.Empty++;
                totals.Edges += written;
                totals.Unmapped += unmapped;
            }
            (rp.Value, mp.Value, sp.Value, ep.Value, up.Value, np.Value) = (target.RemoteId, target.MangaBakaId, status, written, unmapped, (object?)note ?? DBNull.Value);
            state.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public (long Nodes, long Edges) EdgeCounts()
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(DISTINCT from_id), COUNT(*) FROM edge";
        using var r = cmd.ExecuteReader(); r.Read();
        return (r.GetInt64(0), r.GetInt64(1));
    }

    public List<ProviderStats> PerProvider()
    {
        var rows = new List<ProviderStats>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT provider, COUNT(*), SUM(status = 'ok'), SUM(status = 'empty'), SUM(status = 'missing'), SUM(status = 'error'), SUM(edges) FROM fetch_state GROUP BY provider ORDER BY provider";
        using var r = cmd.ExecuteReader();
        while (r.Read()) rows.Add(new(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.IsDBNull(6) ? 0 : r.GetInt64(6)));
        return rows;
    }

    public List<(string Bucket, long Count)> DegreeHistogram()
    {
        var rows = new List<(string, long)>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "WITH d AS (SELECT from_id, COUNT(*) AS n FROM edge GROUP BY from_id) SELECT CASE WHEN n = 1 THEN '1' WHEN n <= 4 THEN '2-4' WHEN n <= 9 THEN '5-9' WHEN n <= 24 THEN '10-24' ELSE '25+' END AS bucket, COUNT(*) FROM d GROUP BY bucket ORDER BY MIN(n)";
        using var r = cmd.ExecuteReader();
        while (r.Read()) rows.Add((r.GetString(0), r.GetInt64(1)));
        return rows;
    }

    public void SetMeta(string key, string value)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO meta (key, value) VALUES ($k, $v) ON CONFLICT (key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => conn.Dispose();
    internal readonly record struct ProviderStats(string Provider, long Attempted, long Ok, long Empty, long Missing, long Errors, long Edges);
}

file static class Mal
{
    public static string RecommendationsUrl(int malId) => $"https://myanimelist.net/manga/{malId}/_/userrecs";
    private static readonly Regex Permalink = new(@"/recommendations/manga/(\d+)-(\d+)", RegexOptions.Compiled);
    private static readonly Regex RecommendedBy = new(@"Recommended by", RegexOptions.Compiled);

    public static List<RemoteEdge> ParseRecommendations(string html, int sourceMalId)
    {
        var edges = new List<RemoteEdge>();
        var anchors = Permalink.Matches(html);
        for (var i = 0; i < anchors.Count; i++)
        {
            if (!int.TryParse(anchors[i].Groups[1].Value, out var a) || !int.TryParse(anchors[i].Groups[2].Value, out var b)) continue;
            var other = a == sourceMalId ? b : b == sourceMalId ? a : 0;
            if (other == 0) continue;
            var end = i + 1 < anchors.Count ? anchors[i + 1].Index : html.Length;
            edges.Add(new RemoteEdge(other, Math.Max(1, RecommendedBy.Matches(html[anchors[i].Index..end]).Count)));
        }
        return edges;
    }
}
