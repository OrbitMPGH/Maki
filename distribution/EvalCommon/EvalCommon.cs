using System.Diagnostics; using System.Globalization; using System.Security.Cryptography; using System.Text; using System.Text.Json; using System.Text.Json.Nodes; using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging; using ZstdSharp;
namespace EvalCommon;
public static class EvalEnv {
    public static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
    public static void Init(bool enableJsonReflection = false) {
        if (enableJsonReflection) AppContext.SetSwitch("System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault", true);
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture; Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
    }
    public static string ConfigDir() => Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Maki");
    public static string ArtifactsDir() => Environment.GetEnvironmentVariable("MAKI_ARTIFACTS_DIR") ?? ".artifacts";
    public static string Sha256(string path) { using var s = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant(); }
    public static void CompressZstd(string src, string dst, int level = 10) { using var input = File.OpenRead(src); using var output = File.Create(dst); using var zstd = new CompressionStream(output, level); input.CopyTo(zstd); }
    public static void WriteJson(string path, JsonNode node) => File.WriteAllText(path, node.ToJsonString(IndentedJson));
}
public static class Db {
    public static SqliteConnection OpenReadOnly(string path) {
        var c = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        c.Open(); return c;
    }
    public static SqliteConnection OpenReadWrite(string path) {
        var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open(); return c;
    }
    public static string Scalar(SqliteConnection conn, string sql, int timeout = 600) { using var cmd = conn.CreateCommand(); cmd.CommandText = sql; cmd.CommandTimeout = timeout; return cmd.ExecuteScalar()?.ToString() ?? string.Empty; }
    public static long Count(SqliteConnection conn, string sql, int timeout = 600) => long.Parse(Scalar(conn, sql, timeout), CultureInfo.InvariantCulture);
    public static void Exec(SqliteConnection conn, string sql, int timeout = 600) { using var cmd = conn.CreateCommand(); cmd.CommandText = sql; cmd.CommandTimeout = timeout; cmd.ExecuteNonQuery(); }
    public static bool HasTable(SqliteConnection conn, string name) => Count(conn, $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{name}'") > 0;
    public static bool HasColumn(SqliteConnection conn, string table, string col) {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $n";
        cmd.Parameters.AddWithValue("$n", col); return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }
    public static void DeleteSqliteFiles(string path) {
        foreach (var f in new[] { path, path + "-journal", path + "-wal", path + "-shm" }) File.Delete(f);
    }
    public static void VacuumInto(string srcPath, string dstPath, bool rollbackJournal = true) {
        DeleteSqliteFiles(dstPath);
        using (var src = OpenReadOnly(srcPath))
            Exec(src, $"VACUUM INTO '{dstPath.Replace("'", "''", StringComparison.Ordinal)}'", timeout: 1800);
        if (rollbackJournal) { using var dst = OpenReadWrite(dstPath); Exec(dst, "PRAGMA journal_mode = DELETE"); }
        SqliteConnection.ClearAllPools();
    }
    public static Dictionary<string, string> ReadMeta(SqliteConnection conn) {
        var meta = new Dictionary<string, string>(StringComparer.Ordinal); if (!HasTable(conn, "meta")) return meta;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM meta";
        using var r = cmd.ExecuteReader();
        while (r.Read()) meta[r.GetString(0)] = r.GetString(1);
        return meta;
    }
    public static string? ReadEmbeddingModel(string dbPath) {
        if (!File.Exists(dbPath)) return null;
        try { using var c = OpenReadOnly(dbPath); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT Value FROM AppConfig WHERE Key = 'recommendations.embeddingmodel'"; return cmd.ExecuteScalar() as string; }
        catch (SqliteException) { return null; }
    }
    public static HashSet<int>? ReadTrainingFolds(string path) {
        if (!File.Exists(path)) return null;
        try {
            using var c = OpenReadOnly(path);
            if (!ReadMeta(c).TryGetValue("trainingFold", out var raw) || string.IsNullOrWhiteSpace(raw) || raw.Equals("all", StringComparison.OrdinalIgnoreCase)) return null;
            return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var f) ? f : -1).Where(f => f >= 0).ToHashSet();
        } catch (SqliteException) { return null; }
    }
    public static bool HoldsOut(HashSet<int> trained, int foldIndex, int foldCount) => trained.SetEquals(Enumerable.Range(0, foldCount).Where(f => f != foldIndex));
    public static string ReadReserveSpec(string path) {
        if (!File.Exists(path)) return "none";
        try { using var c = OpenReadOnly(path); return ReadMeta(c).GetValueOrDefault("reserveSpec", "none"); }
        catch (Exception) { return "none"; }
    }
    public static Dictionary<long, long> CrossReferenceAniList(string dumpPath, bool requireRating = false) {
        var map = new Dictionary<long, long>(150_000);
        using var c = OpenReadOnly(dumpPath);
        using var cmd = c.CreateCommand();
        var rating = requireRating ? " AND rating IS NOT NULL" : "";
        cmd.CommandText = $"""
            SELECT source_anilist_id, id FROM series
            WHERE state = 'active'{rating} AND type != 'novel' AND source_anilist_id IS NOT NULL
            ORDER BY COALESCE(popularity_global_current, 2147483647)
            """;
        cmd.CommandTimeout = 900;
        using var r = cmd.ExecuteReader();
        while (r.Read()) { var raw = r.GetValue(0); var al = raw is long l ? l : long.TryParse(raw.ToString(), CultureInfo.InvariantCulture, out var p) ? p : -1; if (al > 0) map.TryAdd(al, r.GetInt64(1)); }
        return map;
    }
    public static bool IsEvalOnlyWorkDb(SqliteConnection conn) { var m = ReadMeta(conn); return m.GetValueOrDefault("trainingFold") == "eval-only" || m.GetValueOrDefault("purpose") == "wave0b-temporal-eval"; }
    public static void WriteMeta(SqliteConnection conn, IEnumerable<(string Key, string Value)> rows) {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx; cmd.CommandText = "INSERT INTO meta (key, value) VALUES ($k, $v)"; var pk = cmd.Parameters.Add("$k", SqliteType.Text); var pv = cmd.Parameters.Add("$v", SqliteType.Text);
        foreach (var (k, v) in rows) { (pk.Value, pv.Value) = (k, v); cmd.ExecuteNonQuery(); }
        tx.Commit();
    }
}
public static class EvalCli {
    public static bool TryParseFold(string spec, out int foldOut, out int foldCount) {
        foldOut = -1; foldCount = 0; var parts = spec.Split('/');
        return parts.Length == 2 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out foldOut) && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out foldCount)
            && foldCount >= 2 && foldOut >= 0 && foldOut < foldCount;
    }
    public static T SetProp<T>(T rec, string propName, string val) where T : notnull {
        var ctor = typeof(T).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
        var props = typeof(T).GetProperties().ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var args = ctor.GetParameters().Select(p => {
            var cur = props[p.Name!].GetValue(rec);
            if (!p.Name!.Equals(propName, StringComparison.OrdinalIgnoreCase)) return cur;
            var pt = p.ParameterType;
            if (pt == typeof(double)) return (object)double.Parse(val, CultureInfo.InvariantCulture);
            if (pt == typeof(int)) return int.Parse(val, CultureInfo.InvariantCulture);
            if (pt == typeof(bool)) return val is "1" or "true" || bool.Parse(val);
            if (pt.IsEnum) return Enum.Parse(pt, val, true);
            throw new InvalidOperationException($"Unsupported type {pt.Name} for {propName}");
        }).ToArray();
        return (T)ctor.Invoke(args);
    }
    public static bool TrySetProp<T>(T rec, string propName, string val, out T updated) where T : notnull {
        if (typeof(T).GetProperty(propName, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase) is null) { updated = rec; return false; }
        updated = SetProp(rec, propName, val);
        return true;
    }
}
public static class TitleMatch {
    public static bool Matches(string title, string expected) { var target = Normalize(expected); return Normalize(title) == target || Normalize(title.Split(':')[0]) == target; }
    public static string Normalize(string s) { var sb = new StringBuilder(s.Length); foreach (var c in s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)) if (sb.Length == 0 || sb[^1] != c) sb.Append(c); return sb.ToString(); }
}
public static class UserFold {
    public static int Of(long userId, int folds) { var hash = 2166136261u; var value = (ulong)userId; for (var i = 0; i < 8; i++) hash = (hash ^ (byte)(value >> (i * 8))) * 16777619u; return (int)(hash % (uint)folds); }
}
public static class UserReserve {
    public const string DefaultSpec = "maki-reserve-v2:1500";
    public static bool TryParse(string? raw, out (string Salt, int Bps)? parsed, out string normalized) {
        parsed = null; normalized = "none"; var s = (raw ?? string.Empty).Trim(); if (s.Length == 0 || s.Equals("none", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.Equals("default", StringComparison.OrdinalIgnoreCase)) s = DefaultSpec;
        var colon = s.IndexOf(':'); if (colon <= 0 || colon == s.Length - 1) return false; var salt = s[..colon]; if (!salt.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-')) return false;
        if (!int.TryParse(s[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var bps) || bps < 1 || bps > 9999) return false;
        parsed = (salt, bps);
        normalized = $"{salt}:{bps.ToString(CultureInfo.InvariantCulture)}";
        return true;
    }
    public static bool IsReserved(long userId, string salt, int bps) {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes($"{salt}:{userId.ToString(CultureInfo.InvariantCulture)}")) hash = (hash ^ b) * 16777619u;
        return (hash % 10000u) < (uint)bps;
    }
    public static string ClusterToken(long userId) {
        var hash = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes($"maki-cluster-v1:{userId.ToString(CultureInfo.InvariantCulture)}")) hash = (hash ^ b) * 1099511628211UL;
        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }
}
public sealed class Pacer(int rpm, int maxPerSecond = 0) {
    private readonly Lock _gate = new();
    private DateTime _next = DateTime.UtcNow;
    private int _rpm = Math.Max(1, rpm);
    public int Rpm => _rpm;
    public async Task WaitAsync(CancellationToken ct) {
        TimeSpan delay;
        lock (_gate) {
            var spacing = TimeSpan.FromSeconds(60.0 / _rpm);
            if (maxPerSecond > 0) { var floor = TimeSpan.FromSeconds(1.0 / maxPerSecond); if (spacing < floor) spacing = floor; }
            var now = DateTime.UtcNow; if (_next < now) _next = now; delay = _next - now; _next += spacing;
        }
        if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
    }
    public void Observe(HttpResponseMessage response) {
        if (!response.Headers.TryGetValues("X-RateLimit-Limit", out var values) || !int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit) || limit <= 0) return;
        var target = Math.Max(1, (int)(limit * 0.8));
        lock (_gate) { if (target < _rpm) _rpm = target; }
    }
    public void Throttle() {
        lock (_gate) { _rpm = Math.Max(1, _rpm / 2); }
    }
}
public sealed class Progress(int total, string unit = "") {
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private int _done;
    private DateTime _lastPrint = DateTime.MinValue;
    public void Advance(int n, bool absolute = false, string? extra = null) {
        _done = absolute ? n : _done + n; if (_done < total && DateTime.UtcNow - _lastPrint < TimeSpan.FromMilliseconds(400)) return; _lastPrint = DateTime.UtcNow; var rate = _done / Math.Max(1.0, _clock.Elapsed.TotalSeconds);
        var eta = rate > 0 ? TimeSpan.FromSeconds(Math.Max(0, total - _done) / rate) : TimeSpan.Zero; var u = string.IsNullOrEmpty(unit) ? "" : " " + unit; var ex = string.IsNullOrEmpty(extra) ? "" : "  " + extra;
        var etaStr = eta.TotalHours >= 1 ? $"{(int)eta.TotalHours}h{eta.Minutes:D2}m" : $"{(int)eta.TotalMinutes}m{eta.Seconds:D2}s";
        Console.Write($"\r  {_done}/{total}{u}  {rate * 60:F0}/min{ex}  ETA {etaStr}      ");
    }
}
public sealed class ConsoleLogger<T>(LogLevel minLevel = LogLevel.Warning, bool withTimestamp = false) : ILogger<T> {
    private sealed class NullScope : IDisposable { public static readonly NullScope Instance = new(); public void Dispose() { } }
    public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
    public bool IsEnabled(LogLevel level) => level >= minLevel;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter) {
        if (!IsEnabled(level)) return;
        var prefix = withTimestamp ? $"[{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} {typeof(T).Name}]" : $"[{level}]";
        Console.WriteLine($"  {prefix} {formatter(state, ex)}");
        if (ex is not null && withTimestamp) Console.WriteLine(ex);
    }
}
public sealed class SimpleHttpClientFactory(string userAgent = "Maki/1.0 (+https://github.com/OrbitMPGH/Maki)", TimeSpan? timeout = null, Action<string, HttpClient>? configure = null) : IHttpClientFactory {
    public HttpClient CreateClient(string name) {
        var client = new HttpClient { Timeout = timeout ?? TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent); configure?.Invoke(name, client); return client;
    }
}
public static class RankMetrics {
    public static string Csv(double v) => v.ToString("R", CultureInfo.InvariantCulture);
    public static double Mean(IReadOnlyCollection<double> values) => values.Count == 0 ? 0 : values.Average();
    public static double Median(List<double> values) { if (values.Count == 0) return 0; values.Sort(); var mid = values.Count / 2; return values.Count % 2 == 1 ? values[mid] : 0.5 * (values[mid - 1] + values[mid]); }
    public static double RecallAt(List<long> ids, Dictionary<long, double> positives, int k) {
        if (positives.Count == 0) return 0;
        var hits = 0; var n = Math.Min(k, ids.Count); for (var i = 0; i < n; i++) if (positives.ContainsKey(ids[i])) hits++; return (double)hits / Math.Min(k, positives.Count);
    }
    public static double Ndcg(List<long> ids, Dictionary<long, double> positives, int k) {
        if (positives.Count == 0) return 0;
        double dcg = 0; var n = Math.Min(k, ids.Count);
        for (var i = 0; i < n; i++)
            if (positives.TryGetValue(ids[i], out var g)) dcg += g / Math.Log2(i + 2);
        var gains = positives.Values.OrderDescending().Take(k); double idcg = 0; var idx = 0; foreach (var g in gains) idcg += g / Math.Log2(++idx + 1); return idcg > 0 ? dcg / idcg : 0;
    }
}
