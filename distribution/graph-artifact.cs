#:project EvalCommon/EvalCommon.csproj

using System.Globalization;
using System.Text.Json.Nodes;
using EvalCommon;
using Microsoft.Data.Sqlite;

if (args.Length >= 2 && args[0].Trim().Equals("status", StringComparison.OrdinalIgnoreCase))
    return PrintLineageStatus(args[1]);

if (args.Length < 4)
{
    Console.WriteLine("usage: graph-artifact.cs <reco|coread|taste|feel|cohorts|ease|pageshare|pagesharefeel> <db> <outDir> <minRows>\n       graph-artifact.cs status <dir>");
    return 2;
}

var kind = args[0].Trim().ToLowerInvariant();
if (kind is not ("reco" or "coread" or "taste" or "feel" or "cohorts" or "ease" or "pageshare" or "pagesharefeel"))
{
    Console.WriteLine($"error: unknown artifact '{args[0]}' (expected reco, coread, taste, feel, cohorts, ease, pageshare or pagesharefeel)");
    return 2;
}

bool isTaste = kind == "taste", isFeel = kind == "feel", isVectors = isTaste || isFeel;
bool isCohorts = kind == "cohorts", isEase = kind == "ease", isPageShare = kind is "pageshare" or "pagesharefeel";
var (inputPath, outDir, minRows) = (args[1], args[2], long.Parse(args[3], CultureInfo.InvariantCulture));
if (!File.Exists(inputPath)) { Console.WriteLine($"error: {inputPath} does not exist"); return 1; }

// Rewrite as a fresh standalone DB (VACUUM INTO + rollback journal) so uncheckpointed WAL drops cannot ride along.
Directory.CreateDirectory(outDir);
var dbPath = Path.Combine(outDir, $".{kind}-packing.db");
Db.VacuumInto(inputPath, dbPath, rollbackJournal: true);

using var conn = Db.OpenReadOnly(dbPath);
string Scalar(string sql) => Db.Scalar(conn, sql);
long Count(string sql) => Db.Count(conn, sql);
bool HasTable(string name) => Db.HasTable(conn, name);
int Refuse() { conn.Close(); SqliteConnection.ClearAllPools(); File.Delete(dbPath); return 1; }

// Non-negotiable privacy gate: refuse per-user tables before shape checks with no override.
var personalTables = Scalar("SELECT COALESCE(GROUP_CONCAT(name, ', '), '') FROM sqlite_master WHERE type = 'table' AND (name LIKE 'user\\_%' ESCAPE '\\' OR name = 'pending_user')");
if (!string.IsNullOrEmpty(personalTables))
{
    Console.WriteLine($"error: this database has {personalTables}, which hold per-user reading data.\n       This is coread-graph.db, the fetcher's working state, not an export.\n       Run the exporter for this artifact and publish what it writes instead.\n\n       Nothing has been written. Do not upload this file.");
    return Refuse();
}

if (isFeel)
{
    var extra = Scalar("""
        SELECT COALESCE(GROUP_CONCAT(type || ' ' || name, ', '), '') FROM sqlite_master
        WHERE name NOT LIKE 'sqlite\_%' ESCAPE '\'
          AND NOT (type = 'table' AND name IN ('item_vectors', 'meta'))
          AND NOT (type = 'index' AND tbl_name IN ('item_vectors', 'meta'))
        """);
    if (!string.IsNullOrEmpty(extra))
    {
        Console.WriteLine($"error: a feel artifact holds only 'item_vectors' and 'meta'; this one also has {extra}.\n       Nothing has been written. Do not upload this file.");
        return Refuse();
    }
}

var integrity = Scalar("PRAGMA quick_check");
if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine($"error: quick_check failed: {integrity}");
    return Refuse();
}

var (payloadTable, missingMsg) = kind switch
{
    "pageshare" or "pagesharefeel" => ("share", "error: no 'share' table. This is not a page-share export.\n       Run `build-page-share.py` and publish what it writes."),
    "ease" => ("weight", "error: no 'weight' table. This is not an EASE table export.\n       Run `build-ease-table.py` and publish what it writes."),
    "cohorts" => ("cohort_item", "error: no 'cohort_item' table. This is not a reader-cohort export.\n       Run `build-reader-cohorts.cs` and publish what it writes."),
    "feel" => ("item_vectors", "error: no 'item_vectors' table. This is not a feel-vectors export.\n       Run `build-feel-vectors.py` and publish what it writes."),
    "taste" => ("item_vectors", "error: no 'item_vectors' table. This is not a taste-vectors export.\n       Run `build-taste-vectors.cs` and publish what it writes."),
    "reco" => ("pair", "error: no 'pair' table. This looks like reco-graph.db (the fetcher's working\n       state), not the export. Run `fetch-reco-graph.cs export` first."),
    _ => ("pair", "error: no 'pair' table. This looks like coread-graph.db (the fetcher's working\n       state), not the export. Run `fetch-coread-graph.cs export` first."),
};
if (!HasTable(payloadTable)) { Console.WriteLine(missingMsg); return Refuse(); }

var problems = new List<string>();
foreach (var leftover in new[] { "edge", "fetch_state", "cooccurrence", "seed_page" })
    if (HasTable(leftover)) problems.Add($"a '{leftover}' table is present, so this is the fetcher's working database rather than an export");

var pairs = Count($"SELECT COUNT(*) FROM {payloadTable}");
var series = isVectors || isPageShare ? pairs
    : isCohorts ? Count("SELECT COUNT(*) FROM item_global")
    : isEase ? Count("SELECT COUNT(*) FROM (SELECT DISTINCT seed_id FROM weight)")
    : Count("SELECT COUNT(*) FROM (SELECT a_id AS id FROM pair UNION SELECT b_id FROM pair)");

if (pairs < minRows) problems.Add($"only {pairs} rows (expected at least {minRows}) - is the build still running?");
if (!isVectors && !isCohorts && !isEase && !isPageShare && Count("SELECT COUNT(*) FROM pair WHERE a_id = b_id") > 0)
    problems.Add("some rows pair a series with itself; the export folded two remote ids onto one MangaBaka row");

bool TryMeta(string key, out string? val)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
    cmd.Parameters.AddWithValue("$k", key);
    using var r = cmd.ExecuteReader();
    if (!r.Read()) { val = null; return false; }
    val = r.IsDBNull(0) ? null : Convert.ToString(r.GetValue(0), CultureInfo.InvariantCulture);
    return true;
}
var metaPresent = HasTable("meta");
string Meta(string key) => metaPresent ? Scalar($"SELECT value FROM meta WHERE key = '{key}'") : "";
long MetaLong(string key) => metaPresent && long.TryParse(Meta(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

string schemaVersion = Meta("schemaVersion"), bundleVersion = Meta("bundleVersion"), generatedAt = Meta("generatedAt");
int formatVersion = 1;
if (!metaPresent) problems.Add("no meta table; re-export with a current fetcher");
else
{
    if (string.IsNullOrWhiteSpace(schemaVersion)) problems.Add("meta has no schemaVersion, so no client could gate on compatibility");
    if (TryMeta("formatVersion", out var fmtRaw) && (string.IsNullOrWhiteSpace(fmtRaw) || !int.TryParse(fmtRaw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out formatVersion) || formatVersion < 1))
        problems.Add($"meta.formatVersion '{fmtRaw ?? "<null>"}' is not a positive integer");
    if (TryMeta("reserveSpec", out var resRaw) && (string.IsNullOrWhiteSpace(resRaw) || !resRaw.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)))
        problems.Add($"meta.reserveSpec is '{resRaw?.Trim() ?? "<null>"}', so this is a reserve-excluded or malformed EVALUATION build and must never be published");
    if (TryMeta("tasteReserveSpec", out var tResRaw) && (string.IsNullOrWhiteSpace(tResRaw) || !tResRaw.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)))
        problems.Add($"meta.tasteReserveSpec is '{tResRaw?.Trim() ?? "<null>"}', so this inherits a reserve-excluded or malformed item space and must never be published");
    if (!DateTime.TryParse(generatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
        problems.Add($"meta.generatedAt is not a round-trippable timestamp ('{generatedAt}')");
}

void RequireAllFold(string key, string missingReason, string evalReason)
{
    var f = Meta(key);
    if (string.IsNullOrWhiteSpace(f)) problems.Add(missingReason);
    else if (!f.Equals("all", StringComparison.OrdinalIgnoreCase)) problems.Add(string.Format(CultureInfo.InvariantCulture, evalReason, f));
}

var manifest = isVectors ? new JsonObject { ["itemCount"] = pairs }
    : isEase ? new JsonObject { ["weightCount"] = pairs, ["itemCount"] = series }
    : isPageShare ? new JsonObject { ["rowCount"] = pairs }
    : isCohorts ? new JsonObject { ["cohortItemCount"] = pairs, ["itemCount"] = series }
    : new JsonObject { ["pairCount"] = pairs, ["seriesCount"] = series };

long aniListPairs = 0, malPairs = 0, reciprocal = 0, users = 0, cohorts = 0, cohortReaders = 0;
var providers = string.Empty;

if (isCohorts)
{
    foreach (var t in new[] { "cohort", "item_global" })
        if (!HasTable(t)) { Console.WriteLine($"error: no '{t}' table. This is not a reader-cohort export."); return Refuse(); }
    cohorts = Count("SELECT COUNT(*) FROM cohort");
    cohortReaders = Count("SELECT COALESCE(SUM(readers), 0) FROM cohort");
    if (cohorts is 0 or > 255) problems.Add($"{cohorts} cohorts; the row layout carries 1 to 255");
    else if (Count("SELECT COUNT(*) FROM cohort WHERE cohort < 0 OR cohort >= (SELECT COUNT(*) FROM cohort)") > 0) problems.Add("cohort ids are not a contiguous 0..n-1 range, so every row's cohort column is a guess");
    if (Count("SELECT COUNT(*) FROM cohort WHERE readers IS NULL OR readers <= 0") > 0) problems.Add("some cohorts have no readers, so their completion rates would divide by zero");
    if (Count("SELECT COUNT(*) FROM cohort_item WHERE cohort NOT IN (SELECT cohort FROM cohort)") > 0) problems.Add("some cohort rows name a cohort the cohort table does not list");
    if (Count("SELECT COUNT(*) FROM cohort_item WHERE completions IS NULL OR completions <= 0") > 0) problems.Add("some cohort rows carry no completions, so no rate could be computed from them");
    if (Count("SELECT COUNT(*) FROM item_global WHERE completions IS NULL OR completions <= 0") > 0) problems.Add("some global rows carry no completions, which is the denominator of every lift");
    foreach (var t in new[] { "cohort_item", "item_global" })
        if (Count($"SELECT COUNT(*) FROM {t} WHERE mean IS NOT NULL AND NOT (mean > 0 AND mean <= 100)") > 0) problems.Add($"{t} has means outside the 1-100 score range");
    var minRaters = MetaLong("minCohortRaters");
    if (minRaters <= 0) problems.Add("meta has no minCohortRaters, so nothing records the floor these cells were cut at");
    else if (Count($"SELECT COUNT(*) FROM cohort_item WHERE raters > 0 AND raters < {minRaters}") > 0) problems.Add($"some cohort rows carry a mean over fewer than the {minRaters} raters meta declares");
    RequireAllFold("trainingFold", "meta has no trainingFold, so nothing records whether this saw every reader", "meta.trainingFold is '{0}', so this is a fold-limited EVALUATION build and is missing readers on purpose");
    var tasteFold = Meta("tasteTrainingFold");
    if (!string.IsNullOrWhiteSpace(tasteFold) && !tasteFold.Equals("all", StringComparison.OrdinalIgnoreCase))
        problems.Add($"meta.tasteTrainingFold is '{tasteFold}', so this was clustered inside a fold-limited item space");
    var tasteReserve = Meta("tasteReserveSpec");
    if (!string.IsNullOrWhiteSpace(tasteReserve) && !tasteReserve.Equals("none", StringComparison.OrdinalIgnoreCase))
        problems.Add($"meta.tasteReserveSpec is '{tasteReserve}', so this was clustered inside a reserve-excluded item space and must never be published");
    var trainedReaders = MetaLong("trainedReaders");
    if (trainedReaders == 0) problems.Add("meta has no trainedReaders, so nothing records how many readers this grouped");
    manifest["cohortCount"] = cohorts;
    manifest["trainedReaders"] = trainedReaders;
    manifest["trainingFold"] = Meta("trainingFold");
}
else if (isEase)
{
    if (Count("SELECT COUNT(*) FROM weight WHERE seed_id = item_id") > 0) problems.Add("some rows weigh a series against itself, which the serving side would score as its own pick");
    if (Count("SELECT COUNT(*) FROM weight WHERE weight IS NULL OR weight = 0 OR ABS(weight) > 3.4028234663852886e38") > 0) problems.Add("some weights are missing, zero or non-finite, so the export did not drop what it should have");
    RequireAllFold("trainingFold", "meta has no trainingFold, so nothing records whether this saw every reader", "meta.trainingFold is '{0}', so this is a fold-limited EVALUATION build and is missing readers on purpose");
    var trainedReaders = MetaLong("trainedReaders");
    if (trainedReaders == 0) problems.Add("meta has no trainedReaders, so nothing records how many readers this learned from");
    manifest["trainingFold"] = Meta("trainingFold");
    manifest["trainedReaders"] = trainedReaders;
}
else if (isPageShare)
{
    if (Count("SELECT COUNT(*) FROM share WHERE share IS NULL OR NOT (share BETWEEN 0 AND 1)") > 0) problems.Add("some shares are missing or outside [0, 1]");
    RequireAllFold("trainingFold", "meta has no trainingFold, so nothing records which readers the pages came from", "meta.trainingFold is '{0}', so this is an EVALUATION build made from fold-limited readers or artifacts");
    var readers = MetaLong("readers");
    if (readers < 1000) problems.Add($"meta.readers is {readers}; a table from fewer than 1,000 pages is noise");
    manifest["trainingFold"] = Meta("trainingFold");
    manifest["readers"] = readers;
}
else if (isVectors)
{
    var dims = (int)MetaLong("dimensions");
    if (dims <= 0) problems.Add("meta has no usable dimensions, so no client could size the layer");
    else if (Count($"SELECT COUNT(*) FROM item_vectors WHERE length(vec) != {dims}") > 0) problems.Add($"some vectors are not {dims} bytes wide, which would read past their own end");
    if (Count("SELECT COUNT(*) FROM item_vectors WHERE scale IS NULL OR NOT (scale > 0)") > 0) problems.Add("some vectors have a missing, zero or negative scale and would be silently skipped");
    RequireAllFold("trainingFold", "meta has no trainingFold, so nothing records whether this saw every reader", "meta.trainingFold is '{0}', so this is a fold-limited EVALUATION build and is missing readers on purpose");
    var trainedReaders = MetaLong("trainedReaders");
    if (trainedReaders == 0) problems.Add("meta has no trainedReaders, so nothing records how many readers this learned from");
    manifest["dimensions"] = dims;
    manifest["trainingFold"] = Meta("trainingFold");
    manifest["trainedReaders"] = trainedReaders;
}
else if (kind == "reco")
{
    reciprocal = Count("SELECT COUNT(*) FROM pair WHERE directions = 2");
    aniListPairs = Count("SELECT COUNT(*) FROM pair WHERE anilist_votes > 0");
    malPairs = Count("SELECT COUNT(*) FROM pair WHERE mal_votes > 0");
    providers = Meta("providers");
    if (Count("SELECT COUNT(*) FROM pair WHERE anilist_votes < 0 OR mal_votes < 0") > 0) problems.Add("negative vote counts, which log1p cannot take");
    if (aniListPairs == 0 && malPairs == 0) problems.Add("every pair has zero votes from both providers, so the whole graph would score zero");
    if (providers.Contains("mal", StringComparison.OrdinalIgnoreCase) && malPairs == 0) problems.Add("meta.providers names MAL but no pair carries a MAL vote");
    if (providers.Contains("anilist", StringComparison.OrdinalIgnoreCase) && aniListPairs == 0) problems.Add("meta.providers names AniList but no pair carries an AniList vote");
    manifest["reciprocalCount"] = reciprocal;
    manifest["providers"] = providers;
}
else
{
    // SQLite stores NaN as NULL, so `strength <= 0` would silently pass NaN rows.
    if (Count("SELECT COUNT(*) FROM pair WHERE strength IS NULL OR NOT (strength > 0)") > 0) problems.Add("some strengths are missing, zero or negative, so those edges carry no evidence");
    users = MetaLong("userCount");
    if (users == 0) problems.Add("meta has no userCount, so nothing records how many readers this was built from");
    var graphFold = Meta("trainingFold");
    if (!string.IsNullOrWhiteSpace(graphFold) && !graphFold.Equals("all", StringComparison.OrdinalIgnoreCase))
        problems.Add($"meta.trainingFold is '{graphFold}', so this is a fold-limited EVALUATION graph (fetch-coread-graph.cs build --fold-out). Rebuild without --fold-out before publishing");
    manifest["userCount"] = users;
}

if (problems.Count > 0)
{
    Console.WriteLine("error: this database is not publishable:");
    foreach (var p in problems) Console.WriteLine($"  - {p}");
    return Refuse();
}

conn.Close();
SqliteConnection.ClearAllPools();

var baseName = kind switch
{
    "reco" => "reco-edges", "coread" => "coread-edges", "cohorts" => "reader-cohorts",
    "ease" => "ease-table", "pageshare" => "page-share", "pagesharefeel" => "page-share-feel",
    "feel" => "feel-vectors", _ => "taste-vectors",
};
var archiveName = $"{baseName}-{DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.db.zst";
var archivePath = Path.Combine(outDir, archiveName);

Console.WriteLine($"compressing {new FileInfo(dbPath).Length / 1_000_000.0:F0} MB -> {archiveName} ...");
EvalEnv.CompressZstd(dbPath, archivePath);

manifest["schemaVersion"] = int.Parse(schemaVersion, CultureInfo.InvariantCulture);
manifest["formatVersion"] = formatVersion;
if (!string.IsNullOrWhiteSpace(bundleVersion)) manifest["bundleVersion"] = bundleVersion;
manifest["reserveSpec"] = "none";
manifest["generatedAt"] = generatedAt;
manifest["fileName"] = archiveName;
manifest["sizeBytes"] = new FileInfo(archivePath).Length;
manifest["uncompressedBytes"] = new FileInfo(dbPath).Length;
manifest["sha256"] = EvalEnv.Sha256(archivePath);
manifest["uncompressedSha256"] = EvalEnv.Sha256(dbPath);
File.Delete(dbPath);

var manifestPath = Path.Combine(outDir, "manifest.json");
EvalEnv.WriteJson(manifestPath, manifest);

Console.WriteLine(isVectors ? $"vectors    : {pairs}" : isEase ? $"weights    : {pairs} over {series} seeds" : isPageShare ? $"series     : {pairs}" : isCohorts ? $"cohort rows: {pairs} over {series} series" : $"pairs      : {pairs} over {series} series");
Console.WriteLine(kind switch
{
    "reco" => $"providers  : {providers} (anilist {aniListPairs}, mal {malPairs}, {reciprocal} reciprocal)",
    "coread" => $"built from : {users} readers",
    "cohorts" => $"built from : {cohorts} cohorts over {cohortReaders} readers",
    "ease" => $"built from : {manifest["trainedReaders"]} readers",
    "pageshare" or "pagesharefeel" => $"built from : {manifest["readers"]} pages",
    _ => $"built from : {manifest["trainedReaders"]} readers, {manifest["dimensions"]} dims",
});
Console.WriteLine($"wrote {manifestPath}");
return 0;

static int PrintLineageStatus(string dir)
{
    if (!Directory.Exists(dir)) { Console.WriteLine($"error: directory does not exist: {dir}"); return 1; }
    string[] artifacts = ["embeddings.db", "reco-edges.db", "coread-edges.db", "taste-vectors.db", "feel-vectors.db", "ease-table.db", "page-share.db", "page-share-feel.db", "reader-cohorts.db"];
    Console.WriteLine($"Artifact lineage & freshness report: {Path.GetFullPath(dir)}");
    Console.WriteLine($"{"artifact",-22}{"fmt",4}{"fold",-12}{"reserve",-20}{"bundle",-18}{"age(d)",8}{"generatedAt"}\n{new string('-', 108)}");
    var bundles = new HashSet<string>(StringComparer.Ordinal);
    var warnings = new List<string>();
    var now = DateTime.UtcNow;

    foreach (var name in artifacts)
    {
        var path = Path.Combine(dir, name);
        if (!File.Exists(path)) { Console.WriteLine($"{name,-22}{"-",4}{"(absent)",-12}{"-",-20}{"-",-18}{"-",8}-"); continue; }
        string fmt = "1", fold = "-", reserve = "none", bundle = "-", gen = "-", age = "-";
        try
        {
            using var c = Db.OpenReadOnly(path);
            var m = Db.ReadMeta(c);
            fmt = m.GetValueOrDefault("formatVersion", "1");
            fold = m.GetValueOrDefault("trainingFold", "-");
            reserve = m.GetValueOrDefault("reserveSpec", "none");
            bundle = m.GetValueOrDefault("bundleVersion", "-");
            gen = m.GetValueOrDefault("generatedAt", "-");
            var tasteReserve = m.GetValueOrDefault("tasteReserveSpec");
            if (reserve.Equals("none", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(tasteReserve) && !tasteReserve.Equals("none", StringComparison.OrdinalIgnoreCase))
                reserve = $"taste:{tasteReserve}";
            if (DateTime.TryParse(gen, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
            {
                var days = (now - dt).TotalDays;
                age = days.ToString("F0", CultureInfo.InvariantCulture);
                if (days > 60) warnings.Add($"{name}: stale ({days:F0} days old, generated {dt:yyyy-MM-dd})");
            }
            if (fold != "-" && !fold.Equals("all", StringComparison.OrdinalIgnoreCase)) warnings.Add($"{name}: fold-limited evaluation build (trainingFold={fold})");
            if (!reserve.Equals("none", StringComparison.OrdinalIgnoreCase)) warnings.Add($"{name}: reserve-excluded evaluation build (reserveSpec={reserve})");
            if (bundle != "-") bundles.Add(bundle);
        }
        catch (SqliteException ex) { warnings.Add($"{name}: unreadable meta ({ex.Message})"); }
        Console.WriteLine($"{name,-22}{fmt,4}{fold,-12}{reserve,-20}{bundle,-18}{age,8}  {gen}");
    }
    if (bundles.Count > 1) warnings.Add($"mixed bundleVersion values across artifacts: {string.Join(", ", bundles)}");
    Console.WriteLine();
    if (warnings.Count == 0) Console.WriteLine("status   : OK (no lineage or staleness warnings)");
    else { Console.WriteLine($"warnings : {warnings.Count}"); foreach (var w in warnings) Console.WriteLine($"  - {w}"); }
    return warnings.Count > 0 ? 1 : 0;
}
