#:project EvalCommon/EvalCommon.csproj

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using EvalCommon;
using Microsoft.Data.Sqlite;

EvalEnv.Init();

var configDir = EvalEnv.ConfigDir();
var artifactsDir = Path.Combine(Directory.GetCurrentDirectory(), ".artifacts");
Directory.CreateDirectory(artifactsDir);

const string UserAgent = "Maki-coread-graph/1.0 (+https://github.com/OrbitMPGH/Maki)";

string mode = "stats", dumpPath = Path.Combine(configDir, "mangabaka.db"), workPath = Path.Combine(artifactsDir, "coread-graph.db"), exportPath = Path.Combine(artifactsDir, "coread-edges.db");
int targetUsers = 10_000, seedCount = 400, rpm = 25, batchSize = 20, maxRequests = 0;
int minSupport = 3, minItemUsers = 3, maxItemsPerUser = 200, topPerItem = 60, foldOut = -1, foldCount = 0;
double smoothing = 10.0;
bool workPathGiven = false;
string reserveSpec = "none";
(string Salt, int Bps)? reserveParsed = null;
string? bundleVersion = null;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "sample" or "fetch" or "build" or "export" or "stats": mode = args[i]; break;
        case "--dump": dumpPath = Path.GetFullPath(args[++i]); break;
        case "--work": workPath = Path.GetFullPath(args[++i]); workPathGiven = true; break;
        case "--out-db": exportPath = Path.GetFullPath(args[++i]); break;
        case "--users": targetUsers = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--seeds": seedCount = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--rpm": rpm = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--batch": batchSize = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--max-requests": maxRequests = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-support": minSupport = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-item-users": minItemUsers = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--max-items": maxItemsPerUser = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--smoothing": smoothing = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--top": topPerItem = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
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

batchSize = Math.Clamp(batchSize, 1, 25);
if (!workPathGiven && !File.Exists(workPath) && File.Exists(Path.Combine(configDir, "coread-graph.db")))
{
    Console.WriteLine($"error: no coread-graph.db in {artifactsDir}, but one exists in {configDir}.\n       These moved to .artifacts. Move it across (with any -wal/-shm sidecars)\n       or pass the old path explicitly; starting fresh would discard that run.");
    return 2;
}

Console.WriteLine($"config   : {configDir}\nartifacts: {artifactsDir}\nwork     : {workPath}\nmode     : {mode}\n");

if (File.Exists(workPath) && new FileInfo(workPath).Length > 0)
{
    using var checkConn = Db.OpenReadOnly(workPath);
    if (Db.IsEvalOnlyWorkDb(checkConn))
    {
        Console.Error.WriteLine($"error: refusing to open eval-only temporal database {workPath} in fetch-coread-graph.cs");
        return 2;
    }
}

using var work = Work.Open(workPath);
return mode switch { "sample" => await Sample(), "fetch" => await Fetch(), "build" => Build(), "export" => Export(), _ => Stats() };

async Task<int> Sample()
{
    if (!File.Exists(dumpPath)) { Console.WriteLine($"error: no MangaBaka dump at {dumpPath}"); return 2; }
    var seeds = Seeds.Pick(dumpPath, seedCount, work.SampledSeeds());
    var known = work.PendingCount() + work.FetchedCount();
    Console.WriteLine($"seeds  : {seeds.Count} titles across the popularity range\nusers  : {known} known, aiming for {targetUsers}\n");
    if (known >= targetUsers) { Console.WriteLine("nothing to do: already have enough users. Run `fetch` next."); return 0; }

    using var cts = Interrupt();
    using var http = Client();
    var pacer = new Pacer(rpm);
    var progress = new Progress(targetUsers - known, "users");
    int added = 0, requests = 0;
    var exhausted = new HashSet<int>();

    for (var page = 1; page <= 100 && !cts.IsCancellationRequested; page++)
    {
        if (exhausted.Count == seeds.Count) { Console.WriteLine("\nstopping: every seed title ran out of users. Raise --seeds for more."); break; }
        foreach (var seed in seeds)
        {
            if (exhausted.Contains(seed)) continue;
            if (cts.IsCancellationRequested || work.PendingCount() + work.FetchedCount() >= targetUsers) goto done;
            if (maxRequests > 0 && requests >= maxRequests) { Console.WriteLine($"\nstopping: --max-requests {maxRequests} reached"); goto done; }
            if (work.SeedPageDone(seed, page)) continue;
            var users = await SampleSeedPage(http, pacer, seed, page, cts.Token);
            requests++;
            if (users is null) continue;
            added += work.AddPendingUsers(users, seed, page);
            progress.Advance(work.PendingCount() + work.FetchedCount() - known, absolute: true);
            if (users.Count == 0) exhausted.Add(seed);
        }
    }

done:
    Console.WriteLine($"\nadded {added} new users; {work.PendingCount()} now waiting to be fetched\nnext: dotnet run distribution/fetch-coread-graph.cs -- fetch");
    return cts.IsCancellationRequested ? 130 : 0;
}

async Task<List<int>?> SampleSeedPage(HttpClient http, Pacer pacer, int mediaId, int page, CancellationToken ct)
{
    const string Query = "query ($m: Int, $p: Int) { Page(page: $p, perPage: 50) { pageInfo { hasNextPage } mediaList(mediaId: $m, status_in: [COMPLETED]) { userId } } }";
    var body = await Post(http, pacer, Query, $"{{\"m\":{mediaId},\"p\":{page}}}", ct);
    if (body is null) return null;
    using var doc = JsonDocument.Parse(body);
    if (!doc.RootElement.TryGetProperty("data", out var data) || !data.TryGetProperty("Page", out var pageEl)
        || !pageEl.TryGetProperty("mediaList", out var list) || list.ValueKind != JsonValueKind.Array) return null;
    var users = new List<int>();
    foreach (var e in list.EnumerateArray()) if (e.TryGetProperty("userId", out var idEl) && idEl.TryGetInt32(out var uid)) users.Add(uid);
    return users;
}

async Task<int> Fetch()
{
    var pending = work.PendingUsers();
    Console.WriteLine($"pending: {pending.Count} users ({work.FetchedCount()} already fetched)");
    if (pending.Count == 0) { Console.WriteLine("nothing to do. Run `sample` first, or `build` if fetching is finished."); return 0; }
    Console.WriteLine();

    using var cts = Interrupt();
    using var http = Client();
    var pacer = new Pacer(rpm);
    var progress = new Progress(pending.Count, "users");
    var totals = new FetchTotals();
    int requests = 0, errorStreak = 0;

    for (var offset = 0; offset < pending.Count && !cts.IsCancellationRequested; offset += batchSize)
    {
        if (maxRequests > 0 && requests >= maxRequests) { Console.WriteLine($"\nstopping: --max-requests {maxRequests} reached"); break; }
        var batch = pending.GetRange(offset, Math.Min(batchSize, pending.Count - offset));
        var outcome = await FetchUserLists(http, pacer, batch, cts.Token);
        requests += outcome.Requests;
        for (var i = 0; i < batch.Count; i++) work.RecordUser(batch[i], outcome.Lists[i], totals);
        progress.Advance(batch.Count);
        errorStreak = outcome.Lists.All(l => l.Failure) ? errorStreak + 1 : 0;
        if (errorStreak >= FetchTotals.ErrorStreakLimit) { Console.WriteLine($"\naborting: {errorStreak} consecutive failed requests - AniList looks unreachable, rerun later"); break; }
    }
    Console.WriteLine($"\n{totals.Ok} lists stored, {totals.Private} private or empty, {totals.Errors} errored\n{totals.Entries} entries written\nnext: dotnet run distribution/fetch-coread-graph.cs -- build");
    return cts.IsCancellationRequested ? 130 : 0;
}

async Task<BatchOutcome> FetchUserLists(HttpClient http, Pacer pacer, List<int> batch, CancellationToken ct)
{
    var columns = new int[batch.Count];
    var query = new StringBuilder("{");
    for (var i = 0; i < batch.Count; i++)
    {
        columns[i] = query.Length + 2;
        query.Append(CultureInfo.InvariantCulture, $" u{i}: MediaListCollection(userId: {batch[i]}, type: MANGA) {{ lists {{ entries {{ mediaId score(format: POINT_100) status }} }} }}");
    }
    query.Append(" }");

    var body = await Post(http, pacer, query.ToString(), "{}", ct);
    var requests = 1;
    if (TryReadAll(body, batch.Count) is { } resolved) return new(resolved, requests);
    if (batch.Count == 1) return new([SingleOutcome(body)], requests);
    if (ct.IsCancellationRequested) return new([.. batch.Select(_ => UserList.Failed)], requests);

    var blamed = BlameAliases(body, columns);
    if (blamed.Count == 0)
    {
        var mid = batch.Count / 2;
        var left = await FetchUserLists(http, pacer, batch[..mid], ct);
        var right = await FetchUserLists(http, pacer, batch[mid..], ct);
        return new([.. left.Lists, .. right.Lists], requests + left.Requests + right.Requests);
    }

    var results = new UserList[batch.Count];
    List<int> survivors = new(batch.Count), survivorSlots = new(batch.Count);
    for (var i = 0; i < batch.Count; i++)
    {
        if (blamed.Contains(i)) results[i] = UserList.Unavailable;
        else { survivors.Add(batch[i]); survivorSlots.Add(i); }
    }
    if (survivors.Count > 0)
    {
        var retry = await FetchUserLists(http, pacer, survivors, ct);
        requests += retry.Requests;
        for (var i = 0; i < survivorSlots.Count; i++) results[survivorSlots[i]] = retry.Lists[i];
    }
    return new([.. results], requests);
}

static HashSet<int> BlameAliases(string? body, int[] columns)
{
    var blamed = new HashSet<int>();
    if (body is null) return blamed;
    using var doc = JsonDocument.Parse(body);
    if (!doc.RootElement.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array) return blamed;
    foreach (var err in errors.EnumerateArray())
    {
        if (!err.TryGetProperty("status", out var st) || !st.TryGetInt32(out var code) || code != 404) return [];
        if (!err.TryGetProperty("locations", out var locs) || locs.ValueKind != JsonValueKind.Array) return [];
        foreach (var loc in locs.EnumerateArray())
        {
            if (!loc.TryGetProperty("column", out var col) || !col.TryGetInt32(out var c)) return [];
            var idx = -1;
            for (var i = 0; i < columns.Length; i++) if (columns[i] <= c) idx = i;
            if (idx < 0) return [];
            blamed.Add(idx);
        }
    }
    return blamed;
}

static List<UserList>? TryReadAll(string? body, int count)
{
    if (body is null) return null;
    using var doc = JsonDocument.Parse(body);
    if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return null;
    var lists = new List<UserList>(count);
    for (var i = 0; i < count; i++)
    {
        if (!data.TryGetProperty($"u{i}", out var alias) || alias.ValueKind == JsonValueKind.Null) return null;
        lists.Add(ReadUserList(alias));
    }
    return lists;
}

static UserList SingleOutcome(string? body)
{
    if (body is null) return UserList.Failed;
    using var doc = JsonDocument.Parse(body);
    return doc.RootElement.TryGetProperty("data", out _) ? UserList.Unavailable : UserList.Failed;
}

static UserList ReadUserList(JsonElement collection)
{
    if (collection.ValueKind != JsonValueKind.Object || !collection.TryGetProperty("lists", out var lists) || lists.ValueKind != JsonValueKind.Array)
        return UserList.Unavailable;
    var entries = new List<(int MediaId, int Score, string Status)>();
    foreach (var list in lists.EnumerateArray())
    {
        if (!list.TryGetProperty("entries", out var rows) || rows.ValueKind != JsonValueKind.Array) continue;
        foreach (var row in rows.EnumerateArray())
        {
            if (!row.TryGetProperty("mediaId", out var idEl) || !idEl.TryGetInt32(out var mid)) continue;
            var sc = row.TryGetProperty("score", out var s) && s.TryGetInt32(out var v) ? v : 0;
            var st = row.TryGetProperty("status", out var stEl) ? stEl.GetString() ?? "" : "";
            entries.Add((mid, sc, st));
        }
    }
    return entries.Count == 0 ? UserList.Unavailable : UserList.Ok(entries);
}

int Build()
{
    if (!File.Exists(dumpPath)) { Console.WriteLine($"error: no MangaBaka dump at {dumpPath}"); return 2; }
    var clock = Stopwatch.StartNew();
    var crossRef = Db.CrossReferenceAniList(dumpPath);
    Console.WriteLine($"cross-ref: {crossRef.Count} AniList ids map to MangaBaka series");

    var byUser = work.CompletedByUser(crossRef);
    if (foldCount > 0)
    {
        foreach (var u in byUser.Keys.Where(u => UserFold.Of(u, foldCount) == foldOut).ToList()) byUser.Remove(u);
        Console.WriteLine($"fold     : holding reader fold {foldOut} of {foldCount} out");
    }
    if (reserveParsed is { } res)
    {
        foreach (var u in byUser.Keys.Where(u => UserReserve.IsReserved(u, res.Salt, res.Bps)).ToList()) byUser.Remove(u);
        Console.WriteLine($"reserve  : excluding outer reserve '{reserveSpec}'");
    }
    Console.WriteLine($"lists    : {byUser.Count} users with at least one resolvable completed series");
    if (byUser.Count == 0) { Console.WriteLine("nothing to build yet."); return 1; }

    var frequency = new Dictionary<long, int>();
    foreach (var items in byUser.Values) foreach (var id in items) frequency[id] = frequency.GetValueOrDefault(id) + 1;
    var keep = frequency.Where(f => f.Value >= minItemUsers).Select(f => f.Key).ToHashSet();
    Console.WriteLine($"series   : {frequency.Count} seen, {keep.Count} finished by at least {minItemUsers} users");

    var index = keep.ToArray();
    Array.Sort(index);
    var slot = new Dictionary<long, int>(index.Length);
    for (var i = 0; i < index.Length; i++) slot[index[i]] = i;

    var contributors = new List<(int[] Slots, double Contribution)>(byUser.Count);
    long increments = 0;
    foreach (var items in byUser.Values)
    {
        var mine = items.Where(keep.Contains).Distinct().ToArray();
        if (mine.Length < 2) continue;
        var contrib = 1.0 / Math.Log(1 + mine.Length);
        if (mine.Length > maxItemsPerUser)
        {
            Array.Sort(mine, (x, y) => Mix(x).CompareTo(Mix(y)));
            mine = mine[..maxItemsPerUser];
        }
        var slots = new int[mine.Length];
        for (var i = 0; i < mine.Length; i++) slots[i] = slot[mine[i]];
        Array.Sort(slots);
        contributors.Add((slots, contrib));
        increments += (long)mine.Length * (mine.Length - 1) / 2;
    }

    var users = contributors.Count;
    const int PairsPerPass = 12_000_000;
    var passes = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Clamp((increments + PairsPerPass - 1) / PairsPerPass, 1, 64));
    var mask = passes - 1;
    Console.WriteLine($"pairs    : {increments} increments from {users} users, in {passes} pass(es)");

    var rows = new List<(long A, long B, int Support, double Strength)>();
    long distinct = 0;
    for (var pass = 0; pass < passes; pass++)
    {
        var counts = new Dictionary<long, PairStat>((int)Math.Min(PairsPerPass, increments / passes + 16));
        foreach (var (slots, contrib) in contributors)
            for (var i = 0; i < slots.Length; i++)
            {
                var high = (long)slots[i] << 32;
                for (var j = i + 1; j < slots.Length; j++)
                {
                    var key = high | (uint)slots[j];
                    if ((key & mask) != pass) continue;
                    ref var stat = ref CollectionsMarshal.GetValueRefOrAddDefault(counts, key, out _);
                    stat.Support++;
                    stat.Weight += contrib;
                }
            }
        distinct += counts.Count;
        foreach (var (key, stat) in counts)
        {
            if (stat.Support < minSupport) continue;
            long a = index[(int)(key >> 32)], b = index[(int)(uint)key];
            rows.Add((a, b, stat.Support, stat.Weight / Math.Sqrt((frequency[a] + smoothing) * (frequency[b] + smoothing))));
        }
        Console.WriteLine($"  pass {pass + 1}/{passes}: {counts.Count} distinct, {rows.Count} kept so far, {clock.Elapsed.TotalSeconds:F0}s");
    }

    Console.WriteLine($"distinct : {distinct} pairs seen\nkept     : {rows.Count} pairs with support >= {minSupport}");
    var perItem = new Dictionary<long, List<int>>();
    for (var i = 0; i < rows.Count; i++)
    {
        perItem.TryAdd(rows[i].A, []); perItem.TryAdd(rows[i].B, []);
        perItem[rows[i].A].Add(i); perItem[rows[i].B].Add(i);
    }
    var survivors = new HashSet<int>();
    foreach (var owned in perItem.Values)
    {
        if (owned.Count > topPerItem) owned.Sort((x, y) => rows[y].Strength.CompareTo(rows[x].Strength));
        for (var i = 0; i < owned.Count && i < topPerItem; i++) survivors.Add(owned[i]);
    }
    Console.WriteLine($"top {topPerItem}   : {survivors.Count} pairs survive per-series truncation\nwriting  : {survivors.Count} rows ...");
    var trainedOn = foldCount == 0 ? "all" : string.Join(',', Enumerable.Range(0, foldCount).Where(f => f != foldOut));
    work.WriteMatrix(survivors.Select(i => rows[i]), users, trainedOn, reserveSpec);
    Console.WriteLine($"done in {clock.Elapsed.TotalSeconds:F0}s. Next: export");
    return 0;

    static long Mix(long v) { var x = (ulong)v * 0x9E3779B97F4A7C15UL; x ^= x >> 29; return (long)(x & 0x7FFFFFFFFFFFFFFF); }
}

int Export()
{
    var count = work.MatrixCount();
    if (count == 0) { Console.WriteLine("nothing to export: run `build` first."); return 1; }
    File.Delete(exportPath);
    using var conn = Db.OpenReadWrite(exportPath);
    Db.Exec(conn, "PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF; CREATE TABLE pair (a_id INTEGER NOT NULL, b_id INTEGER NOT NULL, support INTEGER NOT NULL, strength REAL NOT NULL, PRIMARY KEY (a_id, b_id)) WITHOUT ROWID;");
    using (var attach = conn.CreateCommand()) { attach.CommandText = "ATTACH DATABASE $src AS w"; attach.Parameters.AddWithValue("$src", workPath); attach.ExecuteNonQuery(); }
    Db.Exec(conn, "INSERT INTO pair SELECT a_id, b_id, support, strength FROM w.cooccurrence; CREATE INDEX ix_pair_b ON pair (b_id, a_id); CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);");
    using (var meta = conn.CreateCommand())
    {
        meta.CommandText = """
            INSERT INTO meta (key, value) VALUES
                ('schemaVersion', '1'), ('formatVersion', '1'), ('generatedAt', $at),
                ('pairCount', (SELECT COUNT(*) FROM pair)),
                ('seriesCount', (SELECT COUNT(*) FROM (SELECT a_id AS id FROM pair UNION SELECT b_id FROM pair))),
                ('userCount', (SELECT value FROM w.meta WHERE key = 'buildUsers')),
                ('trainingFold', COALESCE((SELECT value FROM w.meta WHERE key = 'buildFold'), 'all')),
                ('reserveSpec', COALESCE((SELECT value FROM w.meta WHERE key = 'buildReserve'), 'none')),
                ('source', 'anilist-lists')
            """;
        meta.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("O"));
        meta.ExecuteNonQuery();
    }
    if (!string.IsNullOrWhiteSpace(bundleVersion))
    {
        using var bcmd = conn.CreateCommand();
        bcmd.CommandText = "INSERT INTO meta (key, value) VALUES ('bundleVersion', $b)";
        bcmd.Parameters.AddWithValue("$b", bundleVersion);
        bcmd.ExecuteNonQuery();
    }
    Db.Exec(conn, "DETACH DATABASE w; VACUUM;");
    Console.WriteLine($"exported : {exportPath}\n  pairs  : {count}\n  size   : {new FileInfo(exportPath).Length / 1024.0 / 1024.0:F1} MB");
    return 0;
}

int Stats()
{
    var (pending, fetched, entries) = work.Counts();
    Console.WriteLine($"users\n  waiting to fetch : {pending}\n  fetched          : {fetched}\n  list entries     : {entries}");
    foreach (var (status, n) in work.UserStatuses()) Console.WriteLine($"    {status,-10} {n}");
    var matrix = work.MatrixCount();
    Console.WriteLine($"\nmatrix\n  pairs  : {matrix}");
    if (matrix > 0)
    {
        var (series, support, strength) = work.MatrixShape();
        Console.WriteLine($"  series : {series}\n  support: median {support}\n  strength: max {strength:F4}");
    }
    return 0;
}

CancellationTokenSource Interrupt()
{
    var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; Console.WriteLine("\ninterrupt: finishing the current step, then stopping (rerun to resume)"); cts.Cancel(); };
    return cts;
}

static HttpClient Client()
{
    var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(60) };
    http.DefaultRequestHeaders.Add("User-Agent", UserAgent);
    http.DefaultRequestHeaders.Add("Accept", "application/json");
    return http;
}

async Task<string?> Post(HttpClient http, Pacer pacer, string query, string variables, CancellationToken ct)
{
    var payload = new MemoryStream();
    using (var w = new Utf8JsonWriter(payload)) { w.WriteStartObject(); w.WriteString("query", query); w.WritePropertyName("variables"); w.WriteRawValue(variables); w.WriteEndObject(); }
    var bytes = payload.ToArray();

    for (var attempt = 0; attempt < 5 && !ct.IsCancellationRequested; attempt++)
    {
        await pacer.WaitAsync(ct);
        HttpResponseMessage response;
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "https://graphql.anilist.co") { Content = new ByteArrayContent(bytes) };
            req.Content.Headers.ContentType = new("application/json");
            response = await http.SendAsync(req, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception ex) { Console.WriteLine($"\nwarn: {ex.GetType().Name} - retrying in {1 << attempt}s"); await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct); continue; }
        using (response)
        {
            pacer.Observe(response);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(60);
                if (wait < TimeSpan.Zero) wait = TimeSpan.FromSeconds(60);
                pacer.Throttle();
                Console.WriteLine($"\nrate limited: sleeping {wait.TotalSeconds:F0}s, target now {pacer.Rpm} req/min");
                await Task.Delay(wait + TimeSpan.FromSeconds(1), ct);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.NotFound) return await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) { Console.WriteLine($"\nwarn: HTTP {(int)response.StatusCode} - retrying in {1 << attempt}s"); await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct); continue; }
            return await response.Content.ReadAsStringAsync(ct);
        }
    }
    return null;
}

internal sealed class UserList
{
    public List<(int MediaId, int Score, string Status)> Entries { get; private init; } = [];
    public bool Unavailableness { get; private init; }
    public bool Failure { get; private init; }
    public static UserList Ok(List<(int, int, string)> entries) => new() { Entries = entries };
    public static UserList Unavailable => new() { Unavailableness = true };
    public static UserList Failed => new() { Failure = true };
}

internal struct PairStat { public int Support; public double Weight; }
internal readonly record struct BatchOutcome(List<UserList> Lists, int Requests);
internal sealed class FetchTotals { public const int ErrorStreakLimit = 12; public int Ok, Private, Errors, Entries; }

internal static class Seeds
{
    public static List<int> Pick(string dumpPath, int count, HashSet<int> exclude)
    {
        var ranked = new List<(int AniListId, int Popularity)>();
        using var conn = Db.OpenReadOnly(dumpPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT source_anilist_id, popularity_global_current FROM series WHERE state = 'active' AND type != 'novel' AND source_anilist_id IS NOT NULL";
        using var r = cmd.ExecuteReader();
        while (r.Read()) ranked.Add(((int)r.GetInt64(0), r.IsDBNull(1) ? int.MaxValue : (int)r.GetInt64(1)));
        ranked.Sort((a, b) => a.Popularity.CompareTo(b.Popularity));
        var pool = ranked.Take(60_000).Select(x => x.AniListId).Where(id => !exclude.Contains(id)).ToList();
        if (pool.Count <= count) return pool;
        var stride = (double)pool.Count / count;
        return Enumerable.Range(0, count).Select(i => pool[(int)(i * stride)]).ToList();
    }
}

internal sealed class Work(SqliteConnection conn) : IDisposable
{
    public static Work Open(string path)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        var c = Db.OpenReadWrite(path);
        Db.Exec(c, """
            PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;
            CREATE TABLE IF NOT EXISTS pending_user (user_id INTEGER PRIMARY KEY, found_via INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS user_state (user_id INTEGER PRIMARY KEY, status TEXT NOT NULL, entries INTEGER NOT NULL DEFAULT 0, fetched_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS user_entry (user_id INTEGER NOT NULL, media_id INTEGER NOT NULL, score INTEGER NOT NULL, status TEXT NOT NULL, PRIMARY KEY (user_id, media_id)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS seed_page (media_id INTEGER NOT NULL, page INTEGER NOT NULL, users INTEGER NOT NULL, PRIMARY KEY (media_id, page)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS cooccurrence (a_id INTEGER NOT NULL, b_id INTEGER NOT NULL, support INTEGER NOT NULL, strength REAL NOT NULL, PRIMARY KEY (a_id, b_id)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            """);
        return new Work(c);
    }

    public int PendingCount() => (int)Db.Count(conn, "SELECT COUNT(*) FROM pending_user");
    public int FetchedCount() => (int)Db.Count(conn, "SELECT COUNT(*) FROM user_state");
    public int MatrixCount() => (int)Db.Count(conn, "SELECT COUNT(*) FROM cooccurrence");

    public HashSet<int> SampledSeeds()
    {
        var set = new HashSet<int>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT media_id FROM seed_page WHERE users = 0";
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add((int)r.GetInt64(0));
        return set;
    }

    public bool SeedPageDone(int mediaId, int page)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM seed_page WHERE media_id = $m AND page = $p";
        cmd.Parameters.AddWithValue("$m", mediaId);
        cmd.Parameters.AddWithValue("$p", page);
        return cmd.ExecuteScalar() is not null;
    }

    public int AddPendingUsers(List<int> users, int seed, int page)
    {
        using var tx = conn.BeginTransaction();
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT OR IGNORE INTO pending_user (user_id, found_via) VALUES ($u, $s)";
        var up = ins.Parameters.Add("$u", SqliteType.Integer);
        ins.Parameters.AddWithValue("$s", seed);
        var added = 0;
        foreach (var u in users) { up.Value = u; added += ins.ExecuteNonQuery(); }
        using (var seen = conn.CreateCommand())
        {
            seen.Transaction = tx;
            seen.CommandText = "INSERT OR REPLACE INTO seed_page (media_id, page, users) VALUES ($m, $p, $n)";
            seen.Parameters.AddWithValue("$m", seed); seen.Parameters.AddWithValue("$p", page); seen.Parameters.AddWithValue("$n", users.Count);
            seen.ExecuteNonQuery();
        }
        using (var prune = conn.CreateCommand()) { prune.Transaction = tx; prune.CommandText = "DELETE FROM pending_user WHERE user_id IN (SELECT user_id FROM user_state)"; prune.ExecuteNonQuery(); }
        tx.Commit();
        return added;
    }

    public List<int> PendingUsers()
    {
        var users = new List<int>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT user_id FROM pending_user ORDER BY user_id";
        using var r = cmd.ExecuteReader();
        while (r.Read()) users.Add((int)r.GetInt64(0));
        return users;
    }

    public void RecordUser(int userId, UserList list, FetchTotals totals)
    {
        using var tx = conn.BeginTransaction();
        var status = list.Failure ? "error" : list.Unavailableness ? "private" : "ok";
        if (list.Failure) totals.Errors++; else if (list.Unavailableness) totals.Private++; else totals.Ok++;
        if (list.Entries.Count > 0)
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR REPLACE INTO user_entry (user_id, media_id, score, status) VALUES ($u, $m, $sc, $st)";
            ins.Parameters.AddWithValue("$u", userId);
            var (mp, sp, tp) = (ins.Parameters.Add("$m", SqliteType.Integer), ins.Parameters.Add("$sc", SqliteType.Integer), ins.Parameters.Add("$st", SqliteType.Text));
            foreach (var (mid, sc, st) in list.Entries) { (mp.Value, sp.Value, tp.Value) = (mid, sc, st); ins.ExecuteNonQuery(); }
            totals.Entries += list.Entries.Count;
        }
        if (!list.Failure)
        {
            using var stCmd = conn.CreateCommand();
            stCmd.Transaction = tx;
            stCmd.CommandText = "INSERT OR REPLACE INTO user_state (user_id, status, entries, fetched_at) VALUES ($u, $s, $e, $at); DELETE FROM pending_user WHERE user_id = $u;";
            stCmd.Parameters.AddWithValue("$u", userId); stCmd.Parameters.AddWithValue("$s", status);
            stCmd.Parameters.AddWithValue("$e", list.Entries.Count); stCmd.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("O"));
            stCmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public Dictionary<int, List<long>> CompletedByUser(Dictionary<long, long> crossRef)
    {
        var byUser = new Dictionary<int, List<long>>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT user_id, media_id FROM user_entry WHERE status = 'COMPLETED'";
        cmd.CommandTimeout = 600;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (!crossRef.TryGetValue(r.GetInt64(1), out var mb)) continue;
            var uid = (int)r.GetInt64(0);
            if (!byUser.TryGetValue(uid, out var list)) byUser[uid] = list = [];
            list.Add(mb);
        }
        return byUser;
    }

    public void WriteMatrix(IEnumerable<(long A, long B, int Support, double Strength)> rows, int users, string trainedOn, string reserveSpec = "none")
    {
        using var tx = conn.BeginTransaction();
        using (var del = conn.CreateCommand()) { del.Transaction = tx; del.CommandText = "DELETE FROM cooccurrence;"; del.ExecuteNonQuery(); }
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT OR REPLACE INTO cooccurrence (a_id, b_id, support, strength) VALUES ($a, $b, $s, $w)";
        var (ap, bp, sp, wp) = (ins.Parameters.Add("$a", SqliteType.Integer), ins.Parameters.Add("$b", SqliteType.Integer), ins.Parameters.Add("$s", SqliteType.Integer), ins.Parameters.Add("$w", SqliteType.Real));
        foreach (var (a, b, sup, str) in rows) { (ap.Value, bp.Value, sp.Value, wp.Value) = (a, b, sup, str); ins.ExecuteNonQuery(); }
        using var meta = conn.CreateCommand();
        meta.Transaction = tx;
        meta.CommandText = "INSERT INTO meta (key, value) VALUES ('buildUsers', $u), ('buildFold', $f), ('buildReserve', $r) ON CONFLICT (key) DO UPDATE SET value = excluded.value";
        meta.Parameters.AddWithValue("$u", users.ToString(CultureInfo.InvariantCulture));
        meta.Parameters.AddWithValue("$f", trainedOn);
        meta.Parameters.AddWithValue("$r", reserveSpec);
        meta.ExecuteNonQuery();
        tx.Commit();
    }

    public (int Series, int Support, double Strength) MatrixShape()
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT (SELECT COUNT(*) FROM (SELECT a_id AS id FROM cooccurrence UNION SELECT b_id FROM cooccurrence)), (SELECT support FROM cooccurrence ORDER BY support LIMIT 1 OFFSET (SELECT COUNT(*) / 2 FROM cooccurrence)), (SELECT MAX(strength) FROM cooccurrence)";
        using var r = cmd.ExecuteReader(); r.Read();
        return ((int)r.GetInt64(0), r.IsDBNull(1) ? 0 : (int)r.GetInt64(1), r.IsDBNull(2) ? 0 : r.GetDouble(2));
    }

    public (int Pending, int Fetched, int Entries) Counts() => (PendingCount(), FetchedCount(), (int)Db.Count(conn, "SELECT COUNT(*) FROM user_entry"));

    public List<(string Status, int Count)> UserStatuses()
    {
        var rows = new List<(string, int)>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT status, COUNT(*) FROM user_state GROUP BY status ORDER BY status";
        using var r = cmd.ExecuteReader();
        while (r.Read()) rows.Add((r.GetString(0), (int)r.GetInt64(1)));
        return rows;
    }

    public void Dispose() => conn.Dispose();
}
