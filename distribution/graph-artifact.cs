#:project ../src/Maki.Metadata/Maki.Metadata.csproj

// Validates an exported artifact and packs it into a publishable one.
// Driven by publish-graph.ps1; run directly with:
//   dotnet run distribution/graph-artifact.cs -- <reco|coread|taste|cohorts|ease|pageshare> <db> <outDir> <minRows>
//
// One tool for all three because the packing is identical - integrity check, zstd, manifest,
// checksum - and only the table-level validation differs. Copies would be copies to keep in step,
// and the half that would drift is the half that decides what is safe to publish.
//
// `taste` is not a graph. It is the behavioural factor matrix from build-taste-vectors.cs, and it
// is here rather than in a tool of its own for the same reason the second graph was: everything
// except which tables it looks at is the same, including the check that matters most. `ease` is
// the EASE weight table from build-ease-table.py, here for the same reason and with the same two
// refusals as `taste`: per-user tables, and a fold-limited evaluation build. `pageshare` is the
// page-share table from build-page-share.py, with the same two refusals.
//
// The shape is deliberately the same as embeddings-artifact.cs, including the reason for it: under
// Windows PowerShell a native command's stderr line becomes an ErrorRecord, so everything is
// written to stdout and the manifest lands at <outDir>/manifest.json rather than being scraped.
// Exit code is the contract; 0 means the manifest is on disk.
//
// WHAT MAKES THESE PUBLISHABLE, AND WHERE THAT DIFFERS
// The reco graph is an aggregate of public "if you liked X, try Y" submissions keyed by MangaBaka
// id. Nobody is identifiable in it and its fetcher never wrote a per-user row at all.
//
// The co-read graph is different in kind. It is derived from per-user reading lists, and its
// fetcher's working database (coread-graph.db) holds millions of (user, series) rows. That file
// sits in the same folder as the export and differs from it by four characters. **This tool is the
// last check before those rows would leave the machine**, so it refuses any file carrying them,
// before any other check and with no way to override.

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maki.Metadata;
using Microsoft.Data.Sqlite;
using ZstdSharp;

if (args.Length >= 2 && args[0].Trim().Equals("status", StringComparison.OrdinalIgnoreCase))
{
    return PrintLineageStatus(args[1]);
}

if (args.Length < 4)
{
    Console.WriteLine("usage: graph-artifact.cs <reco|coread|taste|feel|cohorts|ease|pageshare|pagesharefeel|searchprofiles> <db> <outDir> <minRows>");
    Console.WriteLine("       graph-artifact.cs status <dir>");
    return 2;
}

var kind = args[0].Trim().ToLowerInvariant();
if (kind is not ("reco" or "coread" or "taste" or "feel" or "cohorts" or "ease" or "pageshare" or "pagesharefeel" or "searchprofiles"))
{
    Console.WriteLine($"error: unknown artifact '{args[0]}' (expected reco, coread, taste, feel, cohorts, ease, pageshare, pagesharefeel or searchprofiles)");
    return 2;
}

var isTaste = kind == "taste";
var isFeel = kind == "feel";
var isVectors = isTaste || isFeel;
var isCohorts = kind == "cohorts";
var isEase = kind == "ease";
var isSearchProfiles = kind == "searchprofiles";
// `pagesharefeel` is the same table built from the feel engine's pages, packed for its own tag.
var isPageShare = kind is "pageshare" or "pagesharefeel";

var inputPath = args[1];
var outDir = args[2];
var minRows = long.Parse(args[3], CultureInfo.InvariantCulture);

if (!File.Exists(inputPath))
{
    Console.WriteLine($"error: {inputPath} does not exist");
    return 1;
}

// EVERY CHECK BELOW AND THE ARCHIVE READ THE SAME BYTES
// The input is never compressed as it stands. Its main file can still hold pages a WAL transaction
// has since dropped (a per-user table checkpointed in, then dropped and not yet checkpointed out):
// a check through SQLite sees the drop, a raw file copy ships the rows. So the input is first
// rewritten as a fresh standalone database (VACUUM INTO, which writes only the live view and no
// free pages) with a rollback journal, and that file is what is checked, hashed and compressed.
Directory.CreateDirectory(outDir);
var dbPath = Path.Combine(outDir, $".{kind}-packing.db");
foreach (var stale in new[] { dbPath, dbPath + "-journal", dbPath + "-wal", dbPath + "-shm" })
{
    File.Delete(stale);
}

using (var source = new SqliteConnection($"Data Source={inputPath};Mode=ReadOnly;Pooling=False"))
{
    source.Open();
    using var vacuum = source.CreateCommand();
    vacuum.CommandText = $"VACUUM INTO '{dbPath.Replace("'", "''", StringComparison.Ordinal)}'";
    vacuum.CommandTimeout = 1800;
    vacuum.ExecuteNonQuery();
}

using (var fresh = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
{
    fresh.Open();
    using var journal = fresh.CreateCommand();
    journal.CommandText = "PRAGMA journal_mode = DELETE";
    journal.ExecuteNonQuery();
}

SqliteConnection.ClearAllPools();

using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
conn.Open();

string Scalar(string sql)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.CommandTimeout = 600;
    return cmd.ExecuteScalar()?.ToString() ?? string.Empty;
}

long Count(string sql) => long.Parse(Scalar(sql), CultureInfo.InvariantCulture);

bool HasTable(string name) =>
    Count($"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{name}'") > 0;

// PERSONAL DATA FIRST, BEFORE ANYTHING ELSE
// Not folded in with the other problems below, and not reported as one of a list: this is the only
// check here whose failure would be irreversible once the upload finished, so it stops the run on
// its own and says why in its own words.
// Matched by PREFIX as well as by the three names that exist today: a working table nobody
// remembered to list here is exactly the accident this gate is for, and `user_` is what every one
// of them has been called.
var personalTables = Scalar(
    """
    SELECT COALESCE(GROUP_CONCAT(name, ', '), '') FROM sqlite_master
    WHERE type = 'table' AND (name LIKE 'user\_%' ESCAPE '\' OR name = 'pending_user')
    """);

if (!string.IsNullOrEmpty(personalTables))
{
    Console.WriteLine($"error: this database has {personalTables}, which hold per-user reading data.");
    Console.WriteLine("       This is coread-graph.db, the fetcher's working state, not an export.");
    Console.WriteLine("       Run the exporter for this artifact and publish what it writes instead.");
    Console.WriteLine();
    Console.WriteLine("       Nothing has been written. Do not upload this file.");
    return Refuse();
}

// The feel artifact has one exact shape, so anything past it is refused rather than matched
// against a list of names known to be personal: a per-reader table under a new name would pass a
// denylist. Indexes on the two tables and SQLite's own tables are fine.
if (isFeel)
{
    var extra = Scalar(
        """
        SELECT COALESCE(GROUP_CONCAT(type || ' ' || name, ', '), '') FROM sqlite_master
        WHERE name NOT LIKE 'sqlite\_%' ESCAPE '\'
          AND NOT (type = 'table' AND name IN ('item_vectors', 'meta'))
          AND NOT (type = 'index' AND tbl_name IN ('item_vectors', 'meta'))
        """);
    if (!string.IsNullOrEmpty(extra))
    {
        Console.WriteLine($"error: a feel artifact holds only 'item_vectors' and 'meta'; this one also has {extra}.");
        Console.WriteLine("       Nothing has been written. Do not upload this file.");
        return Refuse();
    }
}

if (isSearchProfiles)
{
    var extra = Scalar(
        """
        SELECT COALESCE(GROUP_CONCAT(type || ' ' || name, ', '), '') FROM sqlite_master
        WHERE name NOT LIKE 'sqlite\_%' ESCAPE '\'
          AND NOT (type = 'table' AND (name IN ('profile_vectors', 'meta', 'profile_fts') OR name LIKE 'profile\_fts\_%' ESCAPE '\'))
          AND NOT (type = 'index' AND (tbl_name IN ('profile_vectors', 'meta', 'profile_fts') OR tbl_name LIKE 'profile\_fts\_%' ESCAPE '\'))
        """);
    if (!string.IsNullOrEmpty(extra))
    {
        Console.WriteLine($"error: a search-profiles artifact holds only 'profile_vectors', 'profile_fts*' and 'meta'; this one also has {extra}.");
        Console.WriteLine("       Nothing has been written. Do not upload this file.");
        return Refuse();
    }
}

int Refuse()
{
    conn.Close();
    SqliteConnection.ClearAllPools();
    File.Delete(dbPath);
    return 1;
}

// A corrupt or truncated file must never reach users.
var integrity = Scalar("PRAGMA quick_check");
if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine($"error: quick_check failed: {integrity}");
    return Refuse();
}

// The working database and the artifact are both SQLite files with similar names sitting in the
// same folder, and packing the wrong one would publish fetch bookkeeping instead of edges. The
// table list is what tells them apart.
var payloadTable = isVectors ? "item_vectors" : isSearchProfiles ? "profile_vectors" : isCohorts ? "cohort_item" : isEase ? "weight" : isPageShare ? "share" : "pair";
if (!HasTable(payloadTable))
{
    if (isSearchProfiles)
    {
        Console.WriteLine("error: no 'profile_vectors' table. This is not a search-profiles export.");
        Console.WriteLine("       Run `build-search-profiles.py` and publish what it writes.");
        return Refuse();
    }

    if (isPageShare)
    {
        Console.WriteLine("error: no 'share' table. This is not a page-share export.");
        Console.WriteLine("       Run `build-page-share.py` and publish what it writes.");
        return Refuse();
    }

    if (isEase)
    {
        Console.WriteLine("error: no 'weight' table. This is not an EASE table export.");
        Console.WriteLine("       Run `build-ease-table.py` and publish what it writes.");
        return Refuse();
    }

    if (isCohorts)
    {
        Console.WriteLine("error: no 'cohort_item' table. This is not a reader-cohort export.");
        Console.WriteLine("       Run `build-reader-cohorts.cs` and publish what it writes.");
        return Refuse();
    }

    if (isFeel)
    {
        Console.WriteLine("error: no 'item_vectors' table. This is not a feel-vectors export.");
        Console.WriteLine("       Run `build-feel-vectors.py` and publish what it writes.");
        return Refuse();
    }

    if (isTaste)
    {
        Console.WriteLine("error: no 'item_vectors' table. This is not a taste-vectors export.");
        Console.WriteLine("       Run `build-taste-vectors.cs` and publish what it writes.");
        return Refuse();
    }

    var working = kind == "reco" ? "reco-graph.db" : "coread-graph.db";
    var tool = kind == "reco" ? "fetch-reco-graph.cs" : "fetch-coread-graph.cs";
    Console.WriteLine($"error: no 'pair' table. This looks like {working} (the fetcher's working");
    Console.WriteLine($"       state), not the export. Run `{tool} export` first.");
    return Refuse();
}

var problems = new List<string>();

foreach (var leftover in new[] { "edge", "fetch_state", "cooccurrence", "seed_page" })
{
    if (HasTable(leftover))
    {
        problems.Add($"a '{leftover}' table is present, so this is the fetcher's working database rather than an export");
    }
}

var pairs = isVectors
    ? Count("SELECT COUNT(*) FROM item_vectors")
    : isSearchProfiles
        ? Count("SELECT COUNT(*) FROM profile_vectors")
        : isCohorts
        ? Count("SELECT COUNT(*) FROM cohort_item")
        : isEase
            ? Count("SELECT COUNT(*) FROM weight")
            : isPageShare
                ? Count("SELECT COUNT(*) FROM share")
                : Count("SELECT COUNT(*) FROM pair");
var series = isVectors || isSearchProfiles
    ? pairs
    : isCohorts
        ? Count("SELECT COUNT(*) FROM item_global")
        : isEase
            ? Count("SELECT COUNT(*) FROM (SELECT DISTINCT seed_id FROM weight)")
            : isPageShare
                ? pairs
            : Count("SELECT COUNT(*) FROM (SELECT a_id AS id FROM pair UNION SELECT b_id FROM pair)");

if (pairs < minRows)
{
    problems.Add($"only {pairs} rows (expected at least {minRows}) - is the build still running?");
}

// Both directions are materialized at load time from this one table, so a row naming the same
// series twice becomes a self-loop that scores a seed against itself.
if (!isVectors && !isSearchProfiles && !isCohorts && !isEase && !isPageShare && Count("SELECT COUNT(*) FROM pair WHERE a_id = b_id") > 0)
{
    problems.Add("some rows pair a series with itself; the export folded two remote ids onto one MangaBaka row");
}

bool TryReadMetaRow(string key, out string? value)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
    cmd.Parameters.AddWithValue("$k", key);
    using var r = cmd.ExecuteReader();
    if (!r.Read())
    {
        value = null;
        return false;
    }

    value = r.IsDBNull(0) ? null : Convert.ToString(r.GetValue(0), CultureInfo.InvariantCulture);
    return true;
}

// Read by the caches to decide freshness, and by the installers' compatibility gate. A file without
// them is from before the meta table existed and predates anything worth publishing.
var metaPresent = HasTable("meta");
var easeMomentum = "";
var easeFactors = "none";
var schemaVersion = metaPresent ? Scalar("SELECT value FROM meta WHERE key = 'schemaVersion'") : "";
string? formatVersionRaw = null;
var hasFormatVersion = metaPresent && TryReadMetaRow("formatVersion", out formatVersionRaw);
var bundleVersion = metaPresent ? Scalar("SELECT value FROM meta WHERE key = 'bundleVersion'") : "";
string? reserveSpecRaw = null;
var hasReserveSpec = metaPresent && TryReadMetaRow("reserveSpec", out reserveSpecRaw);
string? tasteReserveSpecRaw = null;
var hasTasteReserveSpec = metaPresent && TryReadMetaRow("tasteReserveSpec", out tasteReserveSpecRaw);
var generatedAt = metaPresent ? Scalar("SELECT value FROM meta WHERE key = 'generatedAt'") : "";
var formatVersion = 1;

if (!metaPresent)
{
    problems.Add("no meta table; re-export with a current fetcher");
}
else
{
    if (string.IsNullOrWhiteSpace(schemaVersion))
    {
        problems.Add("meta has no schemaVersion, so no client could gate on compatibility");
    }

    if (hasFormatVersion
        && (string.IsNullOrWhiteSpace(formatVersionRaw)
            || !int.TryParse(formatVersionRaw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out formatVersion)
            || formatVersion < 1))
    {
        problems.Add($"meta.formatVersion '{formatVersionRaw ?? "<null>"}' is not a positive integer");
    }

    if (hasReserveSpec
        && (string.IsNullOrWhiteSpace(reserveSpecRaw)
            || !reserveSpecRaw.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)))
    {
        problems.Add(
            $"meta.reserveSpec is '{reserveSpecRaw?.Trim() ?? "<null>"}', so this is a reserve-excluded or malformed EVALUATION build "
            + "and must never be published");
    }

    if (hasTasteReserveSpec
        && (string.IsNullOrWhiteSpace(tasteReserveSpecRaw)
            || !tasteReserveSpecRaw.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)))
    {
        problems.Add(
            $"meta.tasteReserveSpec is '{tasteReserveSpecRaw?.Trim() ?? "<null>"}', so this inherits a reserve-excluded or malformed "
            + "item space and must never be published");
    }

    if (!DateTime.TryParse(generatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
    {
        problems.Add($"meta.generatedAt is not a round-trippable timestamp ('{generatedAt}')");
    }
}

var manifest = isVectors || isSearchProfiles
    ? new JsonObject { ["itemCount"] = pairs }
    : isEase
        ? new JsonObject { ["weightCount"] = pairs, ["itemCount"] = series }
    : isPageShare
        ? new JsonObject { ["rowCount"] = pairs }
    : isCohorts
        ? new JsonObject { ["cohortItemCount"] = pairs, ["itemCount"] = series }
        : new JsonObject { ["pairCount"] = pairs, ["seriesCount"] = series };

long aniListPairs = 0, malPairs = 0, reciprocal = 0, users = 0;
long cohorts = 0, cohortReaders = 0;
var providers = string.Empty;

if (isCohorts)
{
    foreach (var table in new[] { "cohort", "item_global" })
    {
        if (!HasTable(table))
        {
            Console.WriteLine($"error: no '{table}' table. This is not a reader-cohort export.");
            return Refuse();
        }
    }

    cohorts = Count("SELECT COUNT(*) FROM cohort");
    cohortReaders = Count("SELECT COALESCE(SUM(readers), 0) FROM cohort");

    // The serving side packs a cohort id into a byte, one per row over ~190,000 rows, and indexes
    // its own weight array by that id. Both facts break silently if the ids are not 0..n-1.
    if (cohorts is 0 or > 255)
    {
        problems.Add($"{cohorts} cohorts; the row layout carries 1 to 255");
    }
    else if (Count("SELECT COUNT(*) FROM cohort WHERE cohort < 0 OR cohort >= (SELECT COUNT(*) FROM cohort)") > 0)
    {
        problems.Add("cohort ids are not a contiguous 0..n-1 range, so every row's cohort column is a guess");
    }

    if (Count("SELECT COUNT(*) FROM cohort WHERE readers IS NULL OR readers <= 0") > 0)
    {
        problems.Add("some cohorts have no readers, so their completion rates would divide by zero");
    }

    if (Count("SELECT COUNT(*) FROM cohort_item WHERE cohort NOT IN (SELECT cohort FROM cohort)") > 0)
    {
        problems.Add("some cohort rows name a cohort the cohort table does not list");
    }

    if (Count("SELECT COUNT(*) FROM cohort_item WHERE completions IS NULL OR completions <= 0") > 0)
    {
        problems.Add("some cohort rows carry no completions, so no rate could be computed from them");
    }

    if (Count("SELECT COUNT(*) FROM item_global WHERE completions IS NULL OR completions <= 0") > 0)
    {
        problems.Add("some global rows carry no completions, which is the denominator of every lift");
    }

    // `mean IS NOT NULL AND NOT (...)` rather than a plain range test, for the reason spelled out
    // on the co-read branch below: SQLite has no NaN, it stores one as NULL, and a three-valued
    // comparison lets exactly the rows it is meant to catch through. NULL is legitimate here - it
    // means "finished often enough to count, rated too rarely to average" - so it is excluded
    // explicitly rather than by accident.
    foreach (var table in new[] { "cohort_item", "item_global" })
    {
        if (Count($"SELECT COUNT(*) FROM {table} WHERE mean IS NOT NULL AND NOT (mean > 0 AND mean <= 100)") > 0)
        {
            problems.Add($"{table} has means outside the 1-100 score range");
        }
    }

    // The floors are a NOISE floor, not anonymity - the source is public AniList lists and a moving
    // tag can be differenced across releases at any floor. What they buy is that no cell shown to a
    // reader is a mean over three people, so a build that quietly lowered them must not publish.
    var minRaters = metaPresent && long.TryParse(
        Scalar("SELECT value FROM meta WHERE key = 'minCohortRaters'"), NumberStyles.Integer,
        CultureInfo.InvariantCulture, out var declared)
        ? declared
        : 0;

    if (minRaters <= 0)
    {
        problems.Add("meta has no minCohortRaters, so nothing records the floor these cells were cut at");
    }
    else if (Count($"SELECT COUNT(*) FROM cohort_item WHERE raters > 0 AND raters < {minRaters}") > 0)
    {
        problems.Add($"some cohort rows carry a mean over fewer than the {minRaters} raters meta declares");
    }

    // AN EVALUATION BUILD MUST NEVER BE PUBLISHED, for the same reason it must not on the taste
    // artifact: it installs, works, scores slightly worse and gives nobody a reason to look.
    var cohortFold = metaPresent ? Scalar("SELECT value FROM meta WHERE key = 'trainingFold'") : "";
    if (string.IsNullOrWhiteSpace(cohortFold))
    {
        problems.Add("meta has no trainingFold, so nothing records whether this saw every reader");
    }
    else if (!cohortFold.Equals("all", StringComparison.OrdinalIgnoreCase))
    {
        problems.Add(
            $"meta.trainingFold is '{cohortFold}', so this is a fold-limited EVALUATION build "
            + "and is missing readers on purpose");
    }

    // A cohort artifact is only as held-out as the item space its clustering ran in, and that is
    // the one thing about it no other field would reveal.
    var tasteFold = metaPresent ? Scalar("SELECT value FROM meta WHERE key = 'tasteTrainingFold'") : "";
    if (!string.IsNullOrWhiteSpace(tasteFold)
        && !tasteFold.Equals("all", StringComparison.OrdinalIgnoreCase))
    {
        problems.Add(
            $"meta.tasteTrainingFold is '{tasteFold}', so this was clustered inside a fold-limited "
            + "item space");
    }

    var tasteReserve = metaPresent ? Scalar("SELECT value FROM meta WHERE key = 'tasteReserveSpec'") : "";
    if (!string.IsNullOrWhiteSpace(tasteReserve)
        && !tasteReserve.Equals("none", StringComparison.OrdinalIgnoreCase))
    {
        problems.Add(
            $"meta.tasteReserveSpec is '{tasteReserve}', so this was clustered inside a reserve-excluded "
            + "item space and must never be published");
    }

    // A NUMBER, not the string the meta table stores it as: the installer deserializes this into a
    // long, and System.Text.Json refuses a quoted number by default.
    var trainedReaders = metaPresent && long.TryParse(
        Scalar("SELECT value FROM meta WHERE key = 'trainedReaders'"), NumberStyles.Integer,
        CultureInfo.InvariantCulture, out var readers)
        ? readers
        : 0;

    if (trainedReaders == 0)
    {
        problems.Add("meta has no trainedReaders, so nothing records how many readers this grouped");
    }

    manifest["cohortCount"] = cohorts;
    manifest["trainedReaders"] = trainedReaders;
    manifest["trainingFold"] = cohortFold;
}
else if (isEase)
{
    if (Count("SELECT COUNT(*) FROM weight WHERE seed_id = item_id") > 0)
    {
        problems.Add("some rows weigh a series against itself, which the serving side would score as its own pick");
    }

    // `weight IS NULL OR weight = 0`, never `weight = 0` alone: SQLite stores a NaN as NULL, and a
    // comparison against NULL lets exactly that row through. A zero carries nothing either, and the
    // ABS bound catches an infinity or a double that would read back as one in float.
    if (Count("SELECT COUNT(*) FROM weight WHERE weight IS NULL OR weight = 0 OR ABS(weight) > 3.4028234663852886e38") > 0)
    {
        problems.Add("some weights are missing, zero or non-finite, so the export did not drop what it should have");
    }

    // AN EVALUATION BUILD MUST NEVER BE PUBLISHED: build-ease-table.py --fold-out holds a quarter of
    // the readers back so the eval can grade the table, and nothing about one looks wrong at runtime.
    var trainingFold = metaPresent ? Scalar("SELECT value FROM meta WHERE key = 'trainingFold'") : "";
    if (string.IsNullOrWhiteSpace(trainingFold))
    {
        problems.Add("meta has no trainingFold, so nothing records whether this saw every reader");
    }
    else if (!trainingFold.Equals("all", StringComparison.OrdinalIgnoreCase))
    {
        problems.Add(
            $"meta.trainingFold is '{trainingFold}', so this is a fold-limited EVALUATION build "
            + "and is missing readers on purpose");
    }

    var trainedReaders = metaPresent && long.TryParse(
        Scalar("SELECT value FROM meta WHERE key = 'trainedReaders'"), NumberStyles.Integer,
        CultureInfo.InvariantCulture, out var readers)
        ? readers
        : 0;

    if (trainedReaders == 0)
    {
        problems.Add("meta has no trainedReaders, so nothing records how many readers this learned from");
    }

    manifest["trainingFold"] = trainingFold;
    manifest["trainedReaders"] = trainedReaders;
    if (HasTable("factor"))
    {
        try
        {
            easeFactors = CompactGraphWire.DescribeEaseFactors(dbPath);
        }
        catch (InvalidDataException ex)
        {
            problems.Add($"the factor table is damaged: {ex.Message}");
        }
    }

    easeMomentum = metaPresent ? Scalar("SELECT value FROM meta WHERE key = 'momentum'") : "";
}
else if (isPageShare)
{
    // `share IS NULL OR NOT (share BETWEEN 0 AND 1)`: SQLite stores a NaN as NULL, and a plain range
    // test against NULL lets exactly that row through.
    if (Count("SELECT COUNT(*) FROM share WHERE share IS NULL OR NOT (share BETWEEN 0 AND 1)") > 0)
    {
        problems.Add("some shares are missing or outside [0, 1]");
    }

    // AN EVALUATION BUILD MUST NEVER BE PUBLISHED: pages from one reader fold, or from fold-limited
    // taste or EASE artifacts, describe an engine no install runs.
    var trainingFold = metaPresent ? Scalar("SELECT value FROM meta WHERE key = 'trainingFold'") : "";
    if (string.IsNullOrWhiteSpace(trainingFold))
    {
        problems.Add("meta has no trainingFold, so nothing records which readers the pages came from");
    }
    else if (!trainingFold.Equals("all", StringComparison.OrdinalIgnoreCase))
    {
        problems.Add(
            $"meta.trainingFold is '{trainingFold}', so this is an EVALUATION build made from "
            + "fold-limited readers or artifacts");
    }

    var readers = metaPresent && long.TryParse(
        Scalar("SELECT value FROM meta WHERE key = 'readers'"), NumberStyles.Integer,
        CultureInfo.InvariantCulture, out var pageReaders)
        ? pageReaders
        : 0;

    if (readers < 1000)
    {
        problems.Add($"meta.readers is {readers}; a table from fewer than 1,000 pages is noise");
    }

    manifest["trainingFold"] = trainingFold;
    manifest["readers"] = readers;
}
else if (isSearchProfiles)
{
    if (!HasTable("profile_fts"))
    {
        problems.Add("no 'profile_fts' virtual table; descriptive search BM25 needs it");
    }

    var dimensions = metaPresent && int.TryParse(
        Scalar("SELECT value FROM meta WHERE key = 'dimensions'"), NumberStyles.Integer,
        CultureInfo.InvariantCulture, out var dims) && dims > 0
        ? dims
        : 0;

    if (dimensions == 0)
    {
        problems.Add("meta has no usable dimensions");
    }
    else if (Count($"SELECT COUNT(*) FROM profile_vectors WHERE length(vec) != {dimensions}") > 0)
    {
        problems.Add($"some profile vectors are not {dimensions} bytes wide");
    }

    if (Count("SELECT COUNT(*) FROM profile_vectors WHERE scale IS NULL OR NOT (scale > 0)") > 0)
    {
        problems.Add("some profile vectors have a missing, zero or negative scale");
    }

    var modelVersion = metaPresent ? Scalar("SELECT value FROM meta WHERE key = 'modelVersion'") : "";
    if (string.IsNullOrWhiteSpace(modelVersion))
    {
        problems.Add("meta has no modelVersion, so clients could not check encoder compatibility");
    }

    manifest["dimensions"] = dimensions;
    manifest["modelVersion"] = modelVersion;
}
else if (isVectors)
{
    var dimensions = metaPresent && int.TryParse(
        Scalar("SELECT value FROM meta WHERE key = 'dimensions'"), NumberStyles.Integer,
        CultureInfo.InvariantCulture, out var dims) && dims > 0
        ? dims
        : 0;

    if (dimensions == 0)
    {
        problems.Add("meta has no usable dimensions, so no client could size the layer");
    }
    else if (Count($"SELECT COUNT(*) FROM item_vectors WHERE length(vec) != {dimensions}") > 0)
    {
        problems.Add($"some vectors are not {dimensions} bytes wide, which would read past their own end");
    }

    // `scale IS NULL OR NOT (scale > 0)`, never `scale <= 0`, for the reason spelled out on the
    // co-read branch below. Zero carries a second meaning here on top of that: it is the serving
    // layer's own "this row has no vector" marker, so a stored zero makes the row invisible rather
    // than wrong.
    if (Count("SELECT COUNT(*) FROM item_vectors WHERE scale IS NULL OR NOT (scale > 0)") > 0)
    {
        problems.Add("some vectors have a missing, zero or negative scale and would be silently skipped");
    }

    // AN EVALUATION BUILD MUST NEVER BE PUBLISHED, and nothing about one looks wrong at runtime.
    // build-taste-vectors.cs --fold-out holds a quarter of the readers back so the eval can grade
    // the model honestly; that artifact installs, works, scores slightly worse, and gives nobody a
    // reason to look. The installer refuses it too, but this is the gate that stops it being
    // uploaded in the first place.
    var trainingFold = metaPresent ? Scalar("SELECT value FROM meta WHERE key = 'trainingFold'") : "";
    if (string.IsNullOrWhiteSpace(trainingFold))
    {
        problems.Add("meta has no trainingFold, so nothing records whether this saw every reader");
    }
    else if (!trainingFold.Equals("all", StringComparison.OrdinalIgnoreCase))
    {
        problems.Add(
            $"meta.trainingFold is '{trainingFold}', so this is a fold-limited EVALUATION build "
            + "and is missing readers on purpose");
    }

    // A NUMBER, not the string the meta table stores it as: the installer deserializes this into a
    // long, and System.Text.Json refuses a quoted number by default.
    var trainedReaders = metaPresent && long.TryParse(
        Scalar("SELECT value FROM meta WHERE key = 'trainedReaders'"), NumberStyles.Integer,
        CultureInfo.InvariantCulture, out var readers)
        ? readers
        : 0;

    if (trainedReaders == 0)
    {
        problems.Add("meta has no trainedReaders, so nothing records how many readers this learned from");
    }

    if (isFeel)
    {
        var releasedBefore = metaPresent ? Scalar("SELECT value FROM meta WHERE key = 'pairsReleasedBefore'") : "";
        if (!string.IsNullOrWhiteSpace(releasedBefore))
        {
            problems.Add(
                $"meta.pairsReleasedBefore is '{releasedBefore}', so this is an EVALUATION build that never saw "
                + "a pair with a newer title");
        }

        var coreadStatuses = metaPresent ? Scalar("SELECT value FROM meta WHERE key = 'coreadStatuses'") : "";
        if (!string.IsNullOrWhiteSpace(coreadStatuses)
            && !coreadStatuses.Equals("none", StringComparison.OrdinalIgnoreCase)
            && !IsCompletionOnlyStatuses(coreadStatuses))
        {
            problems.Add(
                $"meta.coreadStatuses is '{coreadStatuses}', not 'COMPLETED': experimental mixed-status feel build");
        }
    }

    manifest["dimensions"] = dimensions;
    manifest["trainingFold"] = trainingFold;
    manifest["trainedReaders"] = trainedReaders;
}
else if (kind == "reco")
{
    reciprocal = Count("SELECT COUNT(*) FROM pair WHERE directions = 2");
    aniListPairs = Count("SELECT COUNT(*) FROM pair WHERE anilist_votes > 0");
    malPairs = Count("SELECT COUNT(*) FROM pair WHERE mal_votes > 0");
    providers = metaPresent ? Scalar("SELECT value FROM meta WHERE key = 'providers'") : "";

    if (Count("SELECT COUNT(*) FROM pair WHERE anilist_votes < 0 OR mal_votes < 0") > 0)
    {
        problems.Add("negative vote counts, which log1p cannot take");
    }

    if (aniListPairs == 0 && malPairs == 0)
    {
        problems.Add("every pair has zero votes from both providers, so the whole graph would score zero");
    }

    // The two providers' votes are on incomparable scales and are reconciled at load time by
    // percentile. Claiming a provider that contributed nothing would leave that scale at zero.
    if (providers.Contains("mal", StringComparison.OrdinalIgnoreCase) && malPairs == 0)
    {
        problems.Add("meta.providers names MAL but no pair carries a MAL vote");
    }

    if (providers.Contains("anilist", StringComparison.OrdinalIgnoreCase) && aniListPairs == 0)
    {
        problems.Add("meta.providers names AniList but no pair carries an AniList vote");
    }

    manifest["reciprocalCount"] = reciprocal;
    manifest["providers"] = providers;
}
else
{
    // `strength IS NULL OR NOT (strength > 0)`, never `strength <= 0`: SQLite has no NaN and stores
    // one as NULL, and a three-valued comparison against NULL yields NULL, which the CASE would fall
    // through as false. The naive form passes exactly the rows it is meant to catch.
    if (Count("SELECT COUNT(*) FROM pair WHERE strength IS NULL OR NOT (strength > 0)") > 0)
    {
        problems.Add("some strengths are missing, zero or negative, so those edges carry no evidence");
    }

    users = metaPresent && long.TryParse(
        Scalar("SELECT value FROM meta WHERE key = 'userCount'"), NumberStyles.Integer,
        CultureInfo.InvariantCulture, out var parsed)
        ? parsed
        : 0;

    if (users == 0)
    {
        problems.Add("meta has no userCount, so nothing records how many readers this was built from");
    }

    // An export from before `build --fold-out` existed carries no trainingFold, and it saw every
    // reader, so only a stated fold is refused here.
    var graphFold = metaPresent ? Scalar("SELECT value FROM meta WHERE key = 'trainingFold'") : "";
    if (!string.IsNullOrWhiteSpace(graphFold) && !graphFold.Equals("all", StringComparison.OrdinalIgnoreCase))
    {
        problems.Add(
            $"meta.trainingFold is '{graphFold}', so this is a fold-limited EVALUATION graph "
            + "(fetch-coread-graph.cs build --fold-out). Rebuild without --fold-out before publishing");
    }

    var graphStatuses = metaPresent ? Scalar("SELECT value FROM meta WHERE key = 'statuses'") : "";
    if (!IsCompletionOnlyStatuses(graphStatuses))
    {
        problems.Add(
            $"meta.statuses is '{graphStatuses}', not 'COMPLETED': shipped co-read backs completion-only captions");
    }

    manifest["userCount"] = users;
}

static bool IsCompletionOnlyStatuses(string? statuses)
{
    if (string.IsNullOrWhiteSpace(statuses))
    {
        return true;
    }

    var parts = statuses.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (parts.Length != 1)
    {
        return false;
    }

    var name = parts[0].Split('=', 2)[0].Trim();
    return name.Equals("COMPLETED", StringComparison.OrdinalIgnoreCase);
}

if (problems.Count > 0)
{
    Console.WriteLine("error: this database is not publishable:");
    foreach (var problem in problems)
    {
        Console.WriteLine($"  - {problem}");
    }

    return Refuse();
}

conn.Close();
SqliteConnection.ClearAllPools();

Directory.CreateDirectory(outDir);
var stamp = DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
var baseName = kind switch
{
    "reco" => "reco-edges",
    "coread" => "coread-edges",
    "cohorts" => "reader-cohorts",
    "ease" => "ease-table",
    "pageshare" => "page-share",
    "pagesharefeel" => "page-share-feel",
    "searchprofiles" => "search-profiles",
    "feel" => "feel-vectors",
    _ => "taste-vectors",
};
var archiveName = $"{baseName}-{stamp}.db.zst";
var archivePath = Path.Combine(outDir, archiveName);

Console.WriteLine($"compressing {new FileInfo(dbPath).Length / 1_000_000.0:F0} MB -> {archiveName} …");
using (var source = File.OpenRead(dbPath))
using (var destination = File.Create(archivePath))
using (var compressor = new CompressionStream(destination, level: 10))
{
    source.CopyTo(compressor);
}

static string Sha256(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
}

manifest["schemaVersion"] = int.Parse(schemaVersion, CultureInfo.InvariantCulture);
manifest["formatVersion"] = formatVersion;
if (!string.IsNullOrWhiteSpace(bundleVersion))
{
    manifest["bundleVersion"] = bundleVersion;
}

manifest["reserveSpec"] = "none";
manifest["generatedAt"] = generatedAt;
manifest["fileName"] = archiveName;
manifest["sizeBytes"] = new FileInfo(archivePath).Length;
manifest["uncompressedBytes"] = new FileInfo(dbPath).Length;
manifest["sha256"] = Sha256(archivePath);
manifest["uncompressedSha256"] = Sha256(dbPath);

if (kind is "reco" or "coread" or "ease" or "cohorts" or "taste" or "feel")
{
    var wirePath = Path.Combine(outDir, $".{kind}-packing.mkbin");
    var compactArchiveName = $"{baseName}-{stamp}.mkbin.zst";
    var compactArchivePath = Path.Combine(outDir, compactArchiveName);
    File.Delete(wirePath);
    File.Delete(compactArchivePath);
    var wireVersion = CompactGraphWire.CurrentWireVersion;

    switch (kind)
    {
        case "coread":
            CompactGraphWire.EncodeCoreadFromSqlite(dbPath, wirePath);
            break;
        case "reco":
            CompactGraphWire.EncodeRecoFromSqlite(dbPath, wirePath);
            break;
        case "ease":
            wireVersion = CompactGraphWire.EncodeEaseFromSqlite(dbPath, wirePath);
            break;
        case "cohorts":
            CompactGraphWire.EncodeCohortsFromSqlite(dbPath, wirePath);
            break;
        case "taste":
            CompactGraphWire.EncodeItemVectorsFromSqlite(dbPath, wirePath, CompactArtifactKind.TasteVectors);
            break;
        case "feel":
            CompactGraphWire.EncodeItemVectorsFromSqlite(dbPath, wirePath, CompactArtifactKind.FeelVectors);
            break;
    }

    Console.WriteLine($"compressing compact wire {new FileInfo(wirePath).Length / 1_000_000.0:F1} MB -> {compactArchiveName} …");
    using (var source = File.OpenRead(wirePath))
    using (var destination = File.Create(compactArchivePath))
    using (var compressor = new CompressionStream(destination, level: 19))
    {
        source.CopyTo(compressor);
    }

    manifest["compact"] = new JsonObject
    {
        ["wireVersion"] = wireVersion,
        ["fileName"] = compactArchiveName,
        ["sizeBytes"] = new FileInfo(compactArchivePath).Length,
        ["uncompressedBytes"] = new FileInfo(wirePath).Length,
        ["sha256"] = Sha256(compactArchivePath),
        ["uncompressedSha256"] = Sha256(wirePath),
    };
    File.Delete(wirePath);
}

File.Delete(dbPath);

var manifestPath = Path.Combine(outDir, "manifest.json");
File.WriteAllText(manifestPath, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

Console.WriteLine(isVectors || isSearchProfiles
    ? $"vectors    : {pairs}"
    : isEase
        ? $"weights    : {pairs} over {series} seeds"
    : isPageShare
        ? $"series     : {pairs}"
    : isCohorts
        ? $"cohort rows: {pairs} over {series} series"
        : $"pairs      : {pairs} over {series} series");
if (kind == "reco")
{
    Console.WriteLine($"providers  : {providers} (anilist {aniListPairs}, mal {malPairs}, {reciprocal} reciprocal)");
}
else if (kind == "coread")
{
    Console.WriteLine($"built from : {users} readers");
}
else if (isCohorts)
{
    Console.WriteLine($"built from : {cohorts} cohorts over {cohortReaders} readers");
}
else if (isEase)
{
    Console.WriteLine($"built from : {manifest["trainedReaders"]} readers");
    Console.WriteLine($"factors    : {easeFactors}");
    Console.WriteLine($"momentum   : {(string.IsNullOrWhiteSpace(easeMomentum) ? "none" : easeMomentum)}");
}
else if (isPageShare)
{
    Console.WriteLine($"built from : {manifest["readers"]} pages");
}
else if (isSearchProfiles)
{
    Console.WriteLine($"model      : {manifest["modelVersion"]}, {manifest["dimensions"]} dims");
}
else
{
    Console.WriteLine($"built from : {manifest["trainedReaders"]} readers, {manifest["dimensions"]} dims");
}
Console.WriteLine($"wrote {manifestPath}");
return 0;

static int PrintLineageStatus(string dir)
{
    if (!Directory.Exists(dir))
    {
        Console.WriteLine($"error: directory does not exist: {dir}");
        return 1;
    }

    var artifacts = new[]
    {
        "embeddings.db", "reco-edges.db", "coread-edges.db", "taste-vectors.db",
        "feel-vectors.db", "ease-table.db", "page-share.db", "page-share-feel.db",
        "reader-cohorts.db",
    };

    Console.WriteLine($"Artifact lineage & freshness report: {Path.GetFullPath(dir)}");
    Console.WriteLine($"{"artifact",-22}{"fmt",4}{"fold",-12}{"reserve",-20}{"bundle",-18}{"age(d)",8}{"generatedAt"}");
    Console.WriteLine(new string('-', 108));

    var bundles = new HashSet<string>(StringComparer.Ordinal);
    var warnings = new List<string>();
    var now = DateTime.UtcNow;

    foreach (var name in artifacts)
    {
        var path = Path.Combine(dir, name);
        if (!File.Exists(path))
        {
            Console.WriteLine($"{name,-22}{"-",4}{"(absent)",-12}{"-",-20}{"-",-18}{"-",8}-");
            continue;
        }

        string fmt = "1", fold = "-", reserve = "none", bundle = "-", gen = "-";
        string age = "-";
        try
        {
            using var c = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM meta WHERE key IN ('formatVersion','trainingFold','reserveSpec','tasteReserveSpec','bundleVersion','generatedAt')";
            string? tasteReserve = null;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var k = r.IsDBNull(0) ? "" : Convert.ToString(r.GetValue(0), CultureInfo.InvariantCulture) ?? "";
                var v = r.IsDBNull(1) ? "" : Convert.ToString(r.GetValue(1), CultureInfo.InvariantCulture) ?? "";
                switch (k)
                {
                    case "formatVersion": fmt = v; break;
                    case "trainingFold": fold = v; break;
                    case "reserveSpec": reserve = v; break;
                    case "tasteReserveSpec": tasteReserve = v; break;
                    case "bundleVersion": bundle = v; break;
                    case "generatedAt": gen = v; break;
                }
            }

            if (reserve.Equals("none", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(tasteReserve)
                && !tasteReserve.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                reserve = $"taste:{tasteReserve}";
            }

            if (DateTime.TryParse(gen, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
            {
                var days = (now - dt).TotalDays;
                age = days.ToString("F0", CultureInfo.InvariantCulture);
                if (days > 60)
                {
                    warnings.Add($"{name}: stale ({days:F0} days old, generated {dt:yyyy-MM-dd})");
                }
            }

            if (fold != "-" && !fold.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"{name}: fold-limited evaluation build (trainingFold={fold})");
            }

            if (!reserve.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"{name}: reserve-excluded evaluation build (reserveSpec={reserve})");
            }

            if (bundle != "-")
            {
                bundles.Add(bundle);
            }
        }
        catch (SqliteException ex)
        {
            warnings.Add($"{name}: unreadable meta ({ex.Message})");
        }

        Console.WriteLine($"{name,-22}{fmt,4}{fold,-12}{reserve,-20}{bundle,-18}{age,8}  {gen}");
    }

    if (bundles.Count > 1)
    {
        warnings.Add($"mixed bundleVersion values across artifacts: {string.Join(", ", bundles)}");
    }

    Console.WriteLine();
    if (warnings.Count == 0)
    {
        Console.WriteLine("status   : OK (no lineage or staleness warnings)");
    }
    else
    {
        Console.WriteLine($"warnings : {warnings.Count}");
        foreach (var w in warnings)
        {
            Console.WriteLine($"  - {w}");
        }
    }

    return warnings.Count > 0 ? 1 : 0;
}
