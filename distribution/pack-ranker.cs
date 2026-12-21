#:project ../src/Maki.Metadata/Maki.Metadata.csproj

// Builds and packs the personal-shelf ranker bundle (`ranker.db`, tag `ranker-v1-latest`).
//
//   dotnet run distribution/pack-ranker.cs -- build --model <model.db> --page-share <page-share.db>
//       --out <ranker.db> --requires-mixed-ease <true|false>
//   dotnet run distribution/pack-ranker.cs -- ranker <ranker.db> <outDir> <minRows>
//
// `build` joins a trained model (train_final_xfit.py's export: `meta` + `model`) and the page-share
// table built from that model's own pages (build-page-share.py: `meta` + `share`) into one file, so
// an install never runs the model against another engine's table. `ranker` is the packing step
// publish-graph.ps1 runs: it validates the bundle with the app's own RankerInstaller checks, then
// compresses it and writes manifest.json.
//
// The model may declare a reserveSpec: it is trained with the reserved test readers held out on
// purpose, so later candidates can be graded against it on those readers. Its page-share table must
// come from every reader (trainingFold all, no reserve), like the tables on the page-share tags.

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maki.Metadata;
using Maki.Metadata.PageShare;
using Maki.Metadata.Ranking;
using Microsoft.Data.Sqlite;
using ZstdSharp;

if (args.Length >= 1 && args[0].Equals("build", StringComparison.OrdinalIgnoreCase))
{
    return Build(args[1..]);
}

if (args.Length == 4 && args[0].Equals("ranker", StringComparison.OrdinalIgnoreCase))
{
    return Pack(args[1], args[2], long.Parse(args[3], CultureInfo.InvariantCulture));
}

Console.WriteLine("usage: pack-ranker.cs build --model <model.db> --page-share <page-share.db> --out <ranker.db> --requires-mixed-ease <true|false>");
Console.WriteLine("       pack-ranker.cs ranker <ranker.db> <outDir> <minRows>");
return 2;

static string[] ModelMetaKeys() =>
[
    "schemaVersion", "formatVersion", "featureSchema", "features", "modelKind", "treeCount", "maxDepth",
    "calibrationMode", "gainMode", "outputScale", "outputIntercept", "payloadSha256", "manifestSha256",
    "reserveSpec", "trainingFold",
];

static int Build(string[] argv)
{
    string? model = null, pageShare = null, output = null, mixed = null;
    for (var i = 0; i < argv.Length - 1; i += 2)
    {
        switch (argv[i])
        {
            case "--model": model = argv[i + 1]; break;
            case "--page-share": pageShare = argv[i + 1]; break;
            case "--out": output = argv[i + 1]; break;
            case "--requires-mixed-ease": mixed = argv[i + 1]; break;
            default:
                Console.WriteLine($"error: unknown option '{argv[i]}'");
                return 2;
        }
    }

    if (model is null || pageShare is null || output is null || mixed is not ("true" or "false"))
    {
        Console.WriteLine("error: --model, --page-share, --out and --requires-mixed-ease true|false are all required");
        return 2;
    }

    // The table on its own must pass what PageShareInstaller asks of a published table: no per-user
    // rows, every reader, no reserve held out.
    var shareRows = PageShareInstaller.ValidateStaged(pageShare);
    var shareMeta = ReadMeta(pageShare);
    var modelMeta = ReadMeta(model);
    RankerModel.LoadFromSqlite(model);

    // The table must come from this model's own pages: the page dump records the hash of the model
    // payload that ranked it, and build-page-share.py carries it into the table's meta.
    var payloadSha = ModelPayloadSha256(model);
    if (!string.Equals(shareMeta.GetValueOrDefault("rankerPayloadSha256"), payloadSha, StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine(
            $"error: the page-share table was built from pages of model '{shareMeta.GetValueOrDefault("rankerPayloadSha256", "<unset>")}', " +
            $"not this model ({payloadSha}). Rebuild it from this model's page dump.");
        return 1;
    }

    if (File.Exists(output))
    {
        File.Delete(output);
    }

    using (var conn = new SqliteConnection($"Data Source={output};Pooling=False"))
    {
        conn.Open();
        Exec(conn, "PRAGMA journal_mode=DELETE");
        Exec(conn, """
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE model (id INTEGER PRIMARY KEY, payload BLOB NOT NULL);
            CREATE TABLE share (series_id INTEGER PRIMARY KEY, share REAL NOT NULL);
            """);
        Exec(conn, $"ATTACH DATABASE '{model.Replace("'", "''")}' AS m");
        Exec(conn, $"ATTACH DATABASE '{pageShare.Replace("'", "''")}' AS p");
        using (var tx = conn.BeginTransaction())
        {
            Exec(conn, "INSERT INTO model SELECT id, payload FROM m.model WHERE id = 1", tx);
            Exec(conn, "INSERT INTO share SELECT series_id, share FROM p.share", tx);

            // Only the keys the app and the manifest read, so nothing else in the trainer's meta ships.
            var meta = ModelMetaKeys()
                .Where(modelMeta.ContainsKey)
                .ToDictionary(k => k, k => modelMeta[k], StringComparer.Ordinal);
            foreach (var (key, value) in new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["modelGeneratedAt"] = modelMeta.GetValueOrDefault("generatedAt", ""),
                ["generatedAt"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["pageShareTrainingFold"] = shareMeta.GetValueOrDefault("trainingFold", ""),
                ["pageShareReserveSpec"] = shareMeta.GetValueOrDefault("reserveSpec", "none"),
                ["pageShareGeneratedAt"] = shareMeta.GetValueOrDefault("generatedAt", ""),
                ["pageShareReaders"] = shareMeta.GetValueOrDefault("readers", ""),
                ["requiresMixedEase"] = mixed,
                ["pageShareRankerPayloadSha256"] = payloadSha,
            })
            {
                meta[key] = value;
            }

            foreach (var (key, value) in meta)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO meta VALUES ($k, $v)";
                cmd.Parameters.AddWithValue("$k", key);
                cmd.Parameters.AddWithValue("$v", value);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        Exec(conn, "DETACH DATABASE m");
        Exec(conn, "DETACH DATABASE p");
        Exec(conn, "VACUUM");
    }

    SqliteConnection.ClearAllPools();
    var rows = RankerInstaller.ValidateStaged(output, shareRows);
    var bundle = RankerCache.Load(output);
    Console.WriteLine($"wrote {output}: {bundle.Model.ModelKind}, {bundle.Model.TreeCount} trees, {rows} page-share rows, requiresMixedEase={mixed}");
    return 0;
}

static int Pack(string dbPath, string outDir, long minRows)
{
    // A fresh standalone copy, as graph-artifact.cs does, so nothing in a WAL rides along.
    Directory.CreateDirectory(outDir);
    var packing = Path.Combine(outDir, ".ranker-packing.db");
    File.Delete(packing);
    using (var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False"))
    {
        conn.Open();
        Exec(conn, $"VACUUM INTO '{packing.Replace("'", "''")}'");
    }

    SqliteConnection.ClearAllPools();
    var rows = RankerInstaller.ValidateStaged(packing);
    if (rows < minRows)
    {
        Console.WriteLine($"error: the bundle's page-share table holds {rows} series, below the floor of {minRows}");
        return 1;
    }

    var meta = ReadMeta(packing);
    var stamp = DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    var archiveName = $"ranker-{stamp}.db.zst";
    var archivePath = Path.Combine(outDir, archiveName);
    using (var source = File.OpenRead(packing))
    using (var destination = File.Create(archivePath))
    using (var compressor = new CompressionStream(destination, level: 10))
    {
        source.CopyTo(compressor);
    }

    var manifest = new JsonObject
    {
        ["schemaVersion"] = int.Parse(meta["schemaVersion"], CultureInfo.InvariantCulture),
        ["formatVersion"] = int.Parse(meta["formatVersion"], CultureInfo.InvariantCulture),
        ["featureSchema"] = meta["featureSchema"],
        ["modelKind"] = meta.GetValueOrDefault("modelKind", ""),
        ["treeCount"] = meta.GetValueOrDefault("treeCount", ""),
        ["payloadSha256"] = meta["payloadSha256"],
        ["trainingManifestSha256"] = meta.GetValueOrDefault("manifestSha256", ""),
        ["modelReserveSpec"] = meta.GetValueOrDefault("reserveSpec", "none"),
        ["requiresMixedEase"] = meta.GetValueOrDefault("requiresMixedEase", "false") == "true",
        ["rowCount"] = rows,
        ["readers"] = meta.GetValueOrDefault("pageShareReaders", ""),
        ["generatedAt"] = meta["generatedAt"],
        ["fileName"] = archiveName,
        ["sizeBytes"] = new FileInfo(archivePath).Length,
        ["uncompressedBytes"] = new FileInfo(packing).Length,
        ["sha256"] = Sha256(archivePath),
        ["uncompressedSha256"] = Sha256(packing),
    };

    File.Delete(packing);
    var manifestPath = Path.Combine(outDir, "manifest.json");
    File.WriteAllText(manifestPath, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"series     : {rows}");
    Console.WriteLine($"model      : {meta.GetValueOrDefault("modelKind", "?")}, {meta.GetValueOrDefault("treeCount", "?")} trees, payload {meta["payloadSha256"][..12]}");
    Console.WriteLine($"wrote {manifestPath}");
    return 0;
}

static string ModelPayloadSha256(string path)
{
    using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT payload FROM model WHERE id = 1";
    var blob = cmd.ExecuteScalar() as byte[] ?? throw new InvalidDataException($"{path} has no model payload");
    return Convert.ToHexString(SHA256.HashData(blob)).ToLowerInvariant();
}

static Dictionary<string, string> ReadMeta(string path)
{
    var meta = new Dictionary<string, string>(StringComparer.Ordinal);
    using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT key, value FROM meta";
    using var reader = cmd.ExecuteReader();
    while (reader.Read())
    {
        meta[reader.GetString(0)] = reader.GetValue(1)?.ToString() ?? "";
    }

    return meta;
}

static void Exec(SqliteConnection conn, string sql, SqliteTransaction? tx = null)
{
    using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = sql;
    cmd.ExecuteNonQuery();
}

static string Sha256(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
}
