using System.Runtime.InteropServices;
using Maki.Core.Io;
using Microsoft.Data.Sqlite;

namespace Maki.Metadata.Embedding;

/// <summary>
/// One vocabulary entry. <paramref name="Category"/> is the root of the tag's MangaBaka
/// <c>name_path</c> ("Themes", "Character Traits", "Sexual Content"), which is what lets scoring
/// tell a tag describing the story from one describing its cast. Empty on a vocabulary written
/// before the column existed, which reads as "uncategorised" and weights at 1.
/// </summary>
/// <param name="NamePath">
/// The tag's full position in MangaBaka's taxonomy, <c>"Themes &gt; Time Period &gt; Period Piece &gt;
/// Historical"</c>, separator <c>" &gt; "</c>. <paramref name="Category"/> is its first segment and
/// was for a long time the only part kept, which threw away the six-level tree the rest of it
/// describes. Empty on a vocabulary written before the column existed, which
/// <see cref="TagMath.TagTree"/> reads as "no ancestors" and scores exactly as before.
/// </param>
public sealed record TagInfo(
    string Name, long SeriesCount, bool IsSpoiler, string Category = "", string NamePath = "");

/// <summary>
/// Persists one embedding vector per MangaBaka series in its own SQLite file, separate from
/// the nightly-swapped dump so vectors survive dump refreshes. Each row carries a content
/// hash so the indexer only re-embeds series whose text (or the model) changed. Also holds
/// the packed weighted-tag blobs (<see cref="TagMath"/>) and the tag vocabulary.
/// </summary>
public class EmbeddingStore(EmbeddingOptions options)
{
    public string DbPath => options.VectorDbPath;

    private bool _schemaEnsured;
    private long _vocabVersion;

    /// <summary>Monotonic counter incremented whenever <see cref="UpsertVocab"/> commits a change.</summary>
    public long VocabVersion => Volatile.Read(ref _vocabVersion);

    public void EnsureSchema()
    {
        if (_schemaEnsured)
        {
            return;
        }

        using var conn = OpenWritable();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS series_vectors (
                    id    INTEGER PRIMARY KEY,
                    hash  TEXT NOT NULL,
                    scale REAL NOT NULL,
                    vec   BLOB NOT NULL
                );
                CREATE TABLE IF NOT EXISTS series_tags (
                    id   INTEGER PRIMARY KEY,
                    tags BLOB NOT NULL
                );
                CREATE TABLE IF NOT EXISTS tag_vocab (
                    id           INTEGER PRIMARY KEY,
                    name         TEXT NOT NULL,
                    series_count INTEGER NOT NULL,
                    is_spoiler   INTEGER NOT NULL,
                    category     TEXT NOT NULL DEFAULT '',
                    name_path    TEXT NOT NULL DEFAULT ''
                );
                CREATE TABLE IF NOT EXISTS tag_vectors (
                    id    INTEGER PRIMARY KEY,
                    scale REAL NOT NULL,
                    vec   BLOB NOT NULL
                );
                CREATE TABLE IF NOT EXISTS meta (
                    key   TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );
                """;
            cmd.ExecuteNonQuery();
        }

        // While this connection still holds the -shm the WAL switch above may have created.
        Keeper.Attach();

        // A file from before the version was recorded is taken to hold the running model's vectors,
        // which is what every pass and install up to the release that started recording it wrote.
        using (var adopt = conn.CreateCommand())
        {
            adopt.CommandText = "INSERT OR IGNORE INTO meta (key, value) VALUES ($key, $value)";
            adopt.Parameters.AddWithValue("$key", ModelVersionKey);
            adopt.Parameters.AddWithValue("$value", options.ModelVersion);
            adopt.ExecuteNonQuery();
        }

        // An empty table starts counted, so a store that wrote every row itself never counts them.
        using (var seed = conn.CreateCommand())
        {
            seed.CommandText = """
                INSERT OR IGNORE INTO meta (key, value)
                SELECT $count, '0:' || COALESCE((SELECT value FROM meta WHERE key = $version), '')
                WHERE NOT EXISTS (SELECT 1 FROM series_vectors)
                """;
            seed.Parameters.AddWithValue("$count", VectorCountKey);
            seed.Parameters.AddWithValue("$version", ContentVersionKey);
            seed.ExecuteNonQuery();
        }

        MigrateFloat32Vectors(conn);
        AddTagVocabColumn(conn, "category");
        AddTagVocabColumn(conn, "name_path");
        TruncateWal(conn);
        _schemaEnsured = true;
    }

    /// <summary>
    /// Adds a text column to a vocabulary written before it existed. Costs nothing to backfill:
    /// <see cref="SeriesEmbeddingIndexer"/> rebuilds the whole vocabulary from every row it scans,
    /// before the unchanged-hash check that skips re-embedding, so the next ordinary index pass
    /// fills the column in without a single vector being recomputed.
    ///
    /// <para>
    /// Until then it reads empty, and both consumers are built to accept that: an empty
    /// <c>category</c> weights at 1, and an empty <c>name_path</c> gives a tag no ancestors. A
    /// stale index therefore degrades to exactly the previous behaviour rather than to a lopsided
    /// one, which is the property that lets this ship without forcing a re-index.
    /// </para>
    /// </summary>
    private static void AddTagVocabColumn(SqliteConnection conn, string column)
    {
        using (var columns = conn.CreateCommand())
        {
            columns.CommandText = "PRAGMA table_info(tag_vocab)";
            using var reader = columns.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }

        using var addColumn = conn.CreateCommand();
        // Interpolated rather than parameterized because SQLite does not bind identifiers, and the
        // only two call sites pass compile-time constants.
        addColumn.CommandText = $"ALTER TABLE tag_vocab ADD COLUMN {column} TEXT NOT NULL DEFAULT ''";
        addColumn.ExecuteNonQuery();
    }

    /// <summary>
    /// Converts a pre-int8 database in place. Quantization is pure arithmetic on vectors we
    /// already hold, so this costs a pass over the table (seconds) rather than a re-embed
    /// (~an hour) — which is why the storage change doesn't bump <see cref="EmbeddingOptions.ModelVersion"/>.
    /// No-op once the <c>scale</c> column exists.
    /// </summary>
    private static void MigrateFloat32Vectors(SqliteConnection conn)
    {
        var hasScale = false;
        using (var columns = conn.CreateCommand())
        {
            columns.CommandText = "PRAGMA table_info(series_vectors)";
            using var reader = columns.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), "scale", StringComparison.OrdinalIgnoreCase))
                {
                    hasScale = true;
                    break;
                }
            }
        }

        if (hasScale)
        {
            return;
        }

        using (var addColumn = conn.CreateCommand())
        {
            addColumn.CommandText = "ALTER TABLE series_vectors ADD COLUMN scale REAL NOT NULL DEFAULT 0";
            addColumn.ExecuteNonQuery();
        }

        // Ids first, then convert in batches. Holding every float32 vector at once would spike
        // ~300 MB on a full catalogue, which is a lot to ask of the small boxes this runs on.
        var ids = new List<long>();
        using (var idCmd = conn.CreateCommand())
        {
            idCmd.CommandText = "SELECT id FROM series_vectors";
            idCmd.CommandTimeout = 600;
            using var reader = idCmd.ExecuteReader();
            while (reader.Read())
            {
                ids.Add(reader.GetInt64(0));
            }
        }

        const int batchSize = 2000;
        var packed = Array.Empty<sbyte>();
        for (var offset = 0; offset < ids.Count; offset += batchSize)
        {
            var batch = ids.GetRange(offset, Math.Min(batchSize, ids.Count - offset));
            var converted = new List<(long Id, float Scale, byte[] Vec)>(batch.Count);

            using (var read = conn.CreateCommand())
            {
                read.CommandText = $"SELECT id, vec FROM series_vectors WHERE id IN ({string.Join(",", batch)})";
                read.CommandTimeout = 600;
                using var reader = read.ExecuteReader();
                while (reader.Read())
                {
                    if (reader.GetValue(1) is not byte[] blob || EmbeddingMath.FromBlob(blob) is not { } vec)
                    {
                        continue;
                    }

                    if (packed.Length != vec.Length)
                    {
                        packed = new sbyte[vec.Length];
                    }

                    converted.Add((reader.GetInt64(0), EmbeddingMath.Quantize(vec, packed), ToBytes(packed)));
                }
            }

            using var tx = conn.BeginTransaction();
            using (var write = conn.CreateCommand())
            {
                write.Transaction = tx;
                write.CommandText = "UPDATE series_vectors SET scale = $scale, vec = $vec WHERE id = $id";
                var pScale = write.Parameters.Add("$scale", SqliteType.Real);
                var pVec = write.Parameters.Add("$vec", SqliteType.Blob);
                var pId = write.Parameters.Add("$id", SqliteType.Integer);
                foreach (var (id, scale, vec) in converted)
                {
                    pScale.Value = scale;
                    pVec.Value = vec;
                    pId.Value = id;
                    write.ExecuteNonQuery();
                }
            }

            BumpContentVersion(conn, tx);
            tx.Commit();
        }

        // Shrinking a row in place doesn't return the space: the pages stay allocated to the
        // table with the freed bytes stranded inside them, so without this the whole point of
        // the conversion (~400 MB -> ~90 MB) is lost. One-time cost on the one-time migration.
        using var vacuum = conn.CreateCommand();
        vacuum.CommandText = "VACUUM";
        vacuum.CommandTimeout = 1800;
        vacuum.ExecuteNonQuery();
    }

    private sealed record FileStamp(string Path, long Ticks, long Length, long WalTicks, long WalLength);

    private sealed record CachedCount(FileStamp Stamp, int Value);

    private volatile CachedCount? _count;

    /// <summary>
    /// Rows in <c>series_vectors</c>. Every search and recommendation asks through <c>IsReady</c>,
    /// so the answer is kept until the file or its WAL changes, or this store writes.
    ///
    /// <para>
    /// Read from <c>meta</c> (<see cref="VectorCountKey"/>), never counted: the vectors are stored
    /// inline, so <c>COUNT(*)</c> walks every leaf page of the table, 42 MB read into the page cache
    /// on the first search of every process and left there for the dashboard to count. A file with no
    /// valid stored count (an older version wrote it, or nothing has stamped it yet) is counted once
    /// and the result stored.
    /// </para>
    /// </summary>
    public int Count()
    {
        var stamp = StampOf(DbPath);
        if (stamp is null)
        {
            return 0;
        }

        if (_count is { } cached && cached.Stamp == stamp)
        {
            return cached.Value;
        }

        int? stored;
        using (var conn = OpenReadOnly())
        {
            stored = StoredVectorCount(conn);
        }

        var value = stored ?? CountAndStore();
        // A stored count is cached under the stamp read before it, so a write landing in between
        // reads as stale next time. CountAndStore wrote, which moved the stamp.
        _count = new CachedCount(stored is null ? StampOf(DbPath) ?? stamp : stamp, value);
        return value;
    }

    /// <summary>
    /// Counts the table and records the answer under the current content version, inside one write
    /// transaction so no write can land between the two. A writer holding the database leaves the
    /// count unrecorded and the next call tries again.
    /// </summary>
    private int CountAndStore()
    {
        try
        {
            Keeper.Attach();
            using var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False;Default Timeout=1");
            conn.Open();
            using var tx = conn.BeginTransaction();
            var value = CountRows(conn, tx);
            WriteVectorCount(conn, tx, value, ReadMeta(conn, tx, ContentVersionKey) ?? string.Empty);
            tx.Commit();
            return value;
        }
        catch (SqliteException)
        {
            using var conn = OpenReadOnly();
            return CountRows(conn, null);
        }
        finally
        {
            // The count read the whole table; nothing reads it again until the next index build.
            PageCache.DropAfterScan(DbPath);
        }
    }

    private static int CountRows(SqliteConnection conn, SqliteTransaction? tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM series_vectors";
        cmd.CommandTimeout = 600;
        return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static FileStamp? StampOf(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var db = new FileInfo(path);
        var wal = new FileInfo(path + "-wal");
        return wal.Exists
            ? new FileStamp(path, db.LastWriteTimeUtc.Ticks, db.Length, wal.LastWriteTimeUtc.Ticks, wal.Length)
            : new FileStamp(path, db.LastWriteTimeUtc.Ticks, db.Length, 0, 0);
    }

    /// <summary>id → stored content hash, for skip-unchanged during indexing.</summary>
    public Dictionary<long, string> GetHashes()
    {
        var map = new Dictionary<long, string>();
        if (!File.Exists(DbPath))
        {
            return map;
        }

        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, hash FROM series_vectors";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            map[reader.GetInt64(0)] = reader.GetString(1);
        }

        return map;
    }

    public void UpsertBatch(IReadOnlyList<(long Id, string Hash, float[] Vector)> rows)
    {
        if (rows.Count == 0)
        {
            return;
        }

        using var conn = OpenWritable();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT OR REPLACE INTO series_vectors (id, hash, scale, vec) VALUES ($id, $hash, $scale, $vec)";
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var pHash = cmd.Parameters.Add("$hash", SqliteType.Text);
        var pScale = cmd.Parameters.Add("$scale", SqliteType.Real);
        var pVec = cmd.Parameters.Add("$vec", SqliteType.Blob);

        // INSERT OR REPLACE reports a change either way, so new rows are told apart by a primary
        // key lookup first, and only while there is a stored count to keep right.
        using var exists = conn.CreateCommand();
        exists.Transaction = tx;
        exists.CommandText = "SELECT EXISTS(SELECT 1 FROM series_vectors WHERE id = $id)";
        var pExists = exists.Parameters.Add("$id", SqliteType.Integer);
        var counting = StoredVectorCount(conn, tx) is not null;
        var added = 0;

        var packed = Array.Empty<sbyte>();
        foreach (var (id, hash, vector) in rows)
        {
            if (packed.Length != vector.Length)
            {
                packed = new sbyte[vector.Length];
            }

            if (counting)
            {
                pExists.Value = id;
                added += Convert.ToInt64(exists.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0 ? 1 : 0;
            }

            pId.Value = id;
            pHash.Value = hash;
            pScale.Value = EmbeddingMath.Quantize(vector, packed);
            pVec.Value = ToBytes(packed);
            cmd.ExecuteNonQuery();
        }

        BumpContentVersion(conn, tx, added);
        tx.Commit();
    }

    /// <summary>Ids that already have a stored tag blob, for skip-unchanged during indexing.</summary>
    public HashSet<long> GetTaggedIds()
    {
        var ids = new HashSet<long>();
        if (!File.Exists(DbPath))
        {
            return ids;
        }

        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM series_tags";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    public void UpsertTagsBatch(IReadOnlyList<(long Id, byte[] Tags)> rows)
    {
        if (rows.Count == 0)
        {
            return;
        }

        using var conn = OpenWritable();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR REPLACE INTO series_tags (id, tags) VALUES ($id, $tags)";
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var pTags = cmd.Parameters.Add("$tags", SqliteType.Blob);
        foreach (var (id, tags) in rows)
        {
            pId.Value = id;
            pTags.Value = tags;
            cmd.ExecuteNonQuery();
        }

        BumpContentVersion(conn, tx);
        tx.Commit();
    }

    public void UpsertVocab(IReadOnlyDictionary<int, TagInfo> vocab)
    {
        if (vocab.Count == 0)
        {
            return;
        }

        using var conn = OpenWritable();
        using var tx = conn.BeginTransaction();
        var existing = new Dictionary<int, TagInfo>();
        using (var readCmd = conn.CreateCommand())
        {
            readCmd.Transaction = tx;
            readCmd.CommandText = "SELECT id, name, series_count, is_spoiler, category, name_path FROM tag_vocab";
            using var reader = readCmd.ExecuteReader();
            while (reader.Read())
            {
                existing[reader.GetInt32(0)] = new TagInfo(
                    reader.GetString(1),
                    reader.GetInt64(2),
                    reader.GetInt64(3) != 0,
                    reader.GetString(4),
                    reader.GetString(5));
            }
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR REPLACE INTO tag_vocab (id, name, series_count, is_spoiler, category, name_path)
            VALUES ($id, $name, $count, $spoiler, $category, $path)
            """;
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pCount = cmd.Parameters.Add("$count", SqliteType.Integer);
        var pSpoiler = cmd.Parameters.Add("$spoiler", SqliteType.Integer);
        var pCategory = cmd.Parameters.Add("$category", SqliteType.Text);
        var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
        var changed = false;
        foreach (var (id, info) in vocab)
        {
            if (existing.TryGetValue(id, out var current) && current == info)
            {
                continue;
            }

            changed = true;
            pId.Value = id;
            pName.Value = info.Name;
            pCount.Value = info.SeriesCount;
            pSpoiler.Value = info.IsSpoiler ? 1 : 0;
            pCategory.Value = info.Category;
            pPath.Value = info.NamePath;
            cmd.ExecuteNonQuery();
        }

        if (changed)
        {
            BumpContentVersion(conn, tx);
        }

        tx.Commit();
        if (changed)
        {
            Interlocked.Increment(ref _vocabVersion);
        }
    }

    /// <summary>id → packed tag blob for the given ids (skips ids without stored tags).</summary>
    public Dictionary<long, byte[]> GetTagBlobs(IReadOnlyCollection<long> ids)
    {
        var map = new Dictionary<long, byte[]>();
        if (ids.Count == 0 || !File.Exists(DbPath))
        {
            return map;
        }

        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT id, tags FROM series_tags WHERE id IN ({string.Join(",", ids)})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetValue(1) is byte[] blob)
            {
                map[reader.GetInt64(0)] = blob;
            }
        }

        return map;
    }

    /// <summary>
    /// Embeddings of the tag *names* (not series), so a free-text query can be matched against
    /// the tag vocabulary and scored on tags it never literally mentions. ~2.5k rows, written
    /// once per indexing pass.
    /// </summary>
    public void UpsertTagVectors(IReadOnlyList<(int Id, float[] Vector)> rows)
    {
        if (rows.Count == 0)
        {
            return;
        }

        using var conn = OpenWritable();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR REPLACE INTO tag_vectors (id, scale, vec) VALUES ($id, $scale, $vec)";
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var pScale = cmd.Parameters.Add("$scale", SqliteType.Real);
        var pVec = cmd.Parameters.Add("$vec", SqliteType.Blob);
        var packed = Array.Empty<sbyte>();
        foreach (var (id, vector) in rows)
        {
            if (packed.Length != vector.Length)
            {
                packed = new sbyte[vector.Length];
            }

            pId.Value = id;
            pScale.Value = EmbeddingMath.Quantize(vector, packed);
            pVec.Value = ToBytes(packed);
            cmd.ExecuteNonQuery();
        }

        BumpContentVersion(conn, tx);
        tx.Commit();
    }

    /// <summary>Tag id → its name embedding. Empty until an indexing pass has written them.</summary>
    public Dictionary<int, float[]> GetTagVectors()
    {
        var map = new Dictionary<int, float[]>();
        if (!File.Exists(DbPath))
        {
            return map;
        }

        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, scale, vec FROM tag_vectors";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (Dequantize(reader, scaleOrdinal: 1, vecOrdinal: 2) is { } vec)
            {
                map[reader.GetInt32(0)] = vec;
            }
        }

        return map;
    }

    /// <summary>
    /// Quantized tag-name vectors packed into SOH chunks (each under 64 KB) instead of one
    /// dequantized <c>float[]</c> per tag, cutting <c>SemanticSearcher</c>'s tag cache ~5x and
    /// keeping it off the Large Object Heap. Preserves every row that <see cref="GetTagVectors"/>
    /// would return (including any mismatched-width rows in a tiny overflow array).
    /// </summary>
    internal CompactTagVectors GetTagVectorsCompact(int expectedDimensions = 0)
    {
        if (!File.Exists(DbPath))
        {
            return CompactTagVectors.Empty;
        }

        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, scale, vec FROM tag_vectors";
        using var reader = cmd.ExecuteReader();

        var ids = new List<int>();
        var scales = new List<float>();
        var chunks = new List<sbyte[]>();
        List<(int Id, float Scale, sbyte[] Vector)>? other = null;
        var dimensions = expectedDimensions > 0 ? expectedDimensions : 0;
        var rowsPerChunk = dimensions > 0 ? Math.Max(1, (64 * 1024) / dimensions) : 0;
        var chunkRow = 0;
        sbyte[]? currentChunk = null;

        while (reader.Read())
        {
            if (reader.IsDBNull(1) || reader.GetValue(2) is not byte[] blob)
            {
                continue;
            }

            var id = reader.GetInt32(0);
            var scale = (float)reader.GetDouble(1);

            if (dimensions == 0 && blob.Length > 0)
            {
                dimensions = blob.Length;
                rowsPerChunk = Math.Max(1, (64 * 1024) / dimensions);
            }

            if (blob.Length == 0 || blob.Length != dimensions)
            {
                var copy = new sbyte[blob.Length];
                if (blob.Length > 0)
                {
                    Buffer.BlockCopy(blob, 0, copy, 0, blob.Length);
                }

                (other ??= []).Add((id, scale, copy));
                continue;
            }

            if (currentChunk is null || chunkRow == rowsPerChunk)
            {
                currentChunk = new sbyte[rowsPerChunk * dimensions];
                chunks.Add(currentChunk);
                chunkRow = 0;
            }

            Buffer.BlockCopy(blob, 0, currentChunk, chunkRow * dimensions, dimensions);
            ids.Add(id);
            scales.Add(scale);
            chunkRow++;
        }

        if (ids.Count == 0 && other is null)
        {
            return CompactTagVectors.Empty;
        }

        // Trim the final partially-filled chunk so we never retain unused tail capacity.
        if (chunkRow < rowsPerChunk && chunks.Count > 0)
        {
            var tail = new sbyte[chunkRow * dimensions];
            Buffer.BlockCopy(chunks[^1], 0, tail, 0, tail.Length);
            chunks[^1] = tail;
        }

        return new CompactTagVectors(
            [.. ids], [.. scales], [.. chunks], dimensions, Math.Max(1, rowsPerChunk), other is null ? [] : [.. other]);
    }

    /// <summary>Sorted tag id -> series count for IDF lookup without loading TagInfo strings.</summary>
    internal TagSeriesCounts GetTagSeriesCounts()
    {
        if (!File.Exists(DbPath))
        {
            return TagSeriesCounts.Empty;
        }

        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, series_count FROM tag_vocab ORDER BY id";
        using var reader = cmd.ExecuteReader();
        var ids = new List<int>();
        var counts = new List<long>();
        while (reader.Read())
        {
            ids.Add(reader.GetInt32(0));
            counts.Add(reader.GetInt64(1));
        }

        return ids.Count == 0 ? TagSeriesCounts.Empty : new TagSeriesCounts([.. ids], [.. counts]);
    }

    /// <summary>Looks up display names for a small set of tag ids (debug logging only).</summary>
    internal Dictionary<int, string> GetTagNames(IEnumerable<int> ids)
    {
        var map = new Dictionary<int, string>();
        if (!File.Exists(DbPath))
        {
            return map;
        }

        var idList = ids.Distinct().ToList();
        if (idList.Count == 0)
        {
            return map;
        }

        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT id, name FROM tag_vocab WHERE id IN ({string.Join(",", idList)})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            map[reader.GetInt32(0)] = reader.GetString(1);
        }

        return map;
    }

    private const string ModelVersionKey = "model_version";

    /// <summary>
    /// The model version every vector in the file was written with, or null when the file predates
    /// the record. The dimension check cannot tell two 768-dim models apart, so this is what can.
    /// </summary>
    public string? GetModelVersion()
    {
        if (!File.Exists(DbPath))
        {
            return null;
        }

        Keeper.Attach();
        return ReadModelVersion(DbPath);
    }

    /// <summary>Records <paramref name="version"/> as the model the whole file now holds.</summary>
    public void SetModelVersion(string version)
    {
        EnsureSchema();
        using var conn = OpenWritable();
        WriteModelVersion(conn, version);
    }

    /// <summary>
    /// Rebuilds the file so pages left half empty by rows rewritten smaller are given back. A model
    /// change that narrows the vectors otherwise keeps the old file size: 768 to 256 dims left
    /// 157 MB on disk for 57 MB of rows.
    /// </summary>
    public void Compact()
    {
        using var conn = OpenWritable();
        using var vacuum = conn.CreateCommand();
        vacuum.CommandText = "VACUUM";
        vacuum.CommandTimeout = 1800;
        vacuum.ExecuteNonQuery();
        TruncateWal(conn);
    }

    // The keeper never closes while Maki runs, so nothing else shrinks the -wal after a VACUUM.
    private static void TruncateWal(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Stamps a database that is not open through a store yet, such as a downloaded artifact before
    /// it is swapped in.
    /// </summary>
    public static void StampModelVersion(string dbPath, string version)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)";
            cmd.ExecuteNonQuery();
        }

        WriteModelVersion(conn, version);
    }

    internal static string? ReadModelVersion(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $key";
        cmd.Parameters.AddWithValue("$key", ModelVersionKey);
        try
        {
            return cmd.ExecuteScalar() as string;
        }
        catch (SqliteException)
        {
            return null; // no meta table yet
        }
    }

    private static void WriteModelVersion(SqliteConnection conn, string version)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO meta (key, value) VALUES ($key, $value) " +
            "ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$key", ModelVersionKey);
        cmd.Parameters.AddWithValue("$value", version);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Changes whenever the vectors or tag blobs change: written in the same transaction as every
    /// such write, and read by the vector index snapshot as its key into this file. File times
    /// cannot serve: in WAL mode a commit can leave the main file untouched, and after a checkpoint
    /// the log is rewritten from the start at the same length.
    /// </summary>
    internal const string ContentVersionKey = "content_version";

    /// <summary>
    /// Rows in <c>series_vectors</c>, stored as <c>count:content_version</c>. The count is only
    /// believed while its version is the file's current one: every writer here moves both in one
    /// transaction (<see cref="BumpContentVersion"/>), and a writer that does not know about the
    /// count (an older Maki, a tool) still bumps the version, which is what retires a count it made
    /// wrong.
    /// </summary>
    internal const string VectorCountKey = "vector_count";

    private static void BumpContentVersion(SqliteConnection conn, SqliteTransaction? tx, int vectorDelta = 0)
    {
        var count = StoredVectorCount(conn, tx);
        var version = Guid.NewGuid().ToString("N");
        WriteMeta(conn, tx, ContentVersionKey, version);
        if (count is { } known)
        {
            WriteVectorCount(conn, tx, Math.Max(0, known + vectorDelta), version);
        }
    }

    /// <summary>
    /// The stored row count when it was written under the file's current content version, else null.
    /// One statement, so both keys come from the same read snapshot.
    /// </summary>
    internal static int? StoredVectorCount(SqliteConnection conn, SqliteTransaction? tx = null)
    {
        string? version = null, stored = null;
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT key, value FROM main.meta WHERE key IN ($version, $count)";
            cmd.Parameters.AddWithValue("$version", ContentVersionKey);
            cmd.Parameters.AddWithValue("$count", VectorCountKey);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetString(0) == ContentVersionKey)
                {
                    version = reader.GetString(1);
                }
                else
                {
                    stored = reader.GetString(1);
                }
            }
        }
        catch (SqliteException)
        {
            return null; // no meta table yet
        }

        var at = stored?.IndexOf(':') ?? -1;
        if (at < 0 || !string.Equals(stored![(at + 1)..], version ?? string.Empty, StringComparison.Ordinal))
        {
            return null;
        }

        return int.TryParse(stored.AsSpan(0, at), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var count)
            ? count
            : null;
    }

    /// <summary>
    /// Records the row count of a database that is not open through a store yet, such as a
    /// downloaded artifact before it is swapped in, under whatever content version it carries.
    /// </summary>
    public static void StampVectorCount(string dbPath, long count)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)";
            cmd.ExecuteNonQuery();
        }

        WriteVectorCount(conn, tx, checked((int)count), ReadMeta(conn, tx, ContentVersionKey) ?? string.Empty);
        tx.Commit();
    }

    private static void WriteVectorCount(SqliteConnection conn, SqliteTransaction? tx, int count, string version) =>
        WriteMeta(conn, tx, VectorCountKey,
            count.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + version);

    private static string? ReadMeta(SqliteConnection conn, SqliteTransaction? tx, string key)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM meta WHERE key = $key";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() as string;
    }

    private static void WriteMeta(SqliteConnection conn, SqliteTransaction? tx, string key, string value)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO meta (key, value) VALUES ($key, $value) " +
            "ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$value", value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Drops every tag-name vector, so the next pass embeds the vocabulary afresh.</summary>
    public void ClearTagVectors()
    {
        EnsureSchema();
        using var conn = OpenWritable();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM tag_vectors";
        cmd.ExecuteNonQuery();
    }

    /// <summary>Tag ids that already have a name embedding, so a pass only embeds new ones.</summary>
    public HashSet<int> GetTagVectorIds()
    {
        var ids = new HashSet<int>();
        if (!File.Exists(DbPath))
        {
            return ids;
        }

        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM tag_vectors";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(reader.GetInt32(0));
        }

        return ids;
    }

    /// <summary>The full tag vocabulary (~3k rows) — names, spoiler flags, and IDF counts.</summary>
    public Dictionary<int, TagInfo> GetVocab()
    {
        var map = new Dictionary<int, TagInfo>();
        if (!File.Exists(DbPath))
        {
            return map;
        }

        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, series_count, is_spoiler, category, name_path FROM tag_vocab";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            map[reader.GetInt32(0)] = new TagInfo(
                reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3) != 0,
                reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                reader.IsDBNull(5) ? string.Empty : reader.GetString(5));
        }

        return map;
    }

    public float[]? GetVector(long id)
    {
        if (!File.Exists(DbPath))
        {
            return null;
        }

        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT scale, vec FROM series_vectors WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var single = cmd.ExecuteReader();
        return single.Read() ? Dequantize(single, scaleOrdinal: 0, vecOrdinal: 1) : null;
    }

    /// <summary>id → vector for the given ids (skips ids without a stored vector).</summary>
    public Dictionary<long, float[]> GetVectors(IReadOnlyCollection<long> ids)
    {
        var map = new Dictionary<long, float[]>();
        if (ids.Count == 0 || !File.Exists(DbPath))
        {
            return map;
        }

        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT id, scale, vec FROM series_vectors WHERE id IN ({string.Join(",", ids)})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (Dequantize(reader, scaleOrdinal: 1, vecOrdinal: 2) is { } vec)
            {
                map[reader.GetInt64(0)] = vec;
            }
        }

        return map;
    }

    /// <summary>Unit-mean of the vectors for the given ids (skips ids without a vector); null if none found.</summary>
    public float[]? GetMeanVector(IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0 || !File.Exists(DbPath))
        {
            return null;
        }

        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT scale, vec FROM series_vectors WHERE id IN ({string.Join(",", ids)})";
        var vectors = new List<float[]>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (Dequantize(reader, scaleOrdinal: 0, vecOrdinal: 1) is { } vec)
            {
                vectors.Add(vec);
            }
        }

        return EmbeddingMath.Mean(vectors);
    }

    /// <summary>
    /// Weighted-mean seed vector: each id contributes in proportion to its weight (ids missing from
    /// <paramref name="weights"/> default to 1.0). Used to bias the seed vector toward the titles
    /// the user rated highly. Skips ids without a stored vector; null if none found.
    /// </summary>
    public float[]? GetMeanVector(IReadOnlyCollection<long> ids, IReadOnlyDictionary<long, double>? weights)
    {
        if (weights is null || weights.Count == 0)
        {
            return GetMeanVector(ids);
        }

        if (ids.Count == 0 || !File.Exists(DbPath))
        {
            return null;
        }

        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT id, scale, vec FROM series_vectors WHERE id IN ({string.Join(",", ids)})";
        var weighted = new List<(float[] Vec, double Weight)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (Dequantize(reader, scaleOrdinal: 1, vecOrdinal: 2) is { } vec)
            {
                weighted.Add((vec, weights.GetValueOrDefault(reader.GetInt64(0), 1.0)));
            }
        }

        return EmbeddingMath.WeightedMean(weighted);
    }

    /// <summary>
    /// Drops vector/tag rows for series that are no longer candidates. Vectors outlive the
    /// nightly dump swap by design, so a series that stops qualifying (state flips to merged,
    /// rating cleared, becomes a novel) would otherwise keep its row forever — inflating
    /// the stored count past the recommendable total. Only safe after a full pass, where
    /// <paramref name="keepIds"/> is every current candidate.
    /// </summary>
    public int PruneExcept(IReadOnlyCollection<long> keepIds)
    {
        if (keepIds.Count == 0 || !File.Exists(DbPath))
        {
            return 0;
        }

        using var conn = OpenWritable();
        using var tx = conn.BeginTransaction();

        using (var create = conn.CreateCommand())
        {
            create.Transaction = tx;
            create.CommandText = "CREATE TEMP TABLE keep_ids (id INTEGER PRIMARY KEY)";
            create.ExecuteNonQuery();
        }

        using (var insert = conn.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = "INSERT OR IGNORE INTO keep_ids (id) VALUES ($id)";
            var pId = insert.Parameters.Add("$id", SqliteType.Integer);
            foreach (var id in keepIds)
            {
                pId.Value = id;
                insert.ExecuteNonQuery();
            }
        }

        int removed;
        using (var delete = conn.CreateCommand())
        {
            delete.Transaction = tx;
            delete.CommandText = "DELETE FROM series_vectors WHERE id NOT IN (SELECT id FROM keep_ids)";
            removed = delete.ExecuteNonQuery();

            delete.CommandText = "DELETE FROM series_tags WHERE id NOT IN (SELECT id FROM keep_ids)";
            delete.ExecuteNonQuery();
        }

        using (var drop = conn.CreateCommand())
        {
            drop.Transaction = tx;
            drop.CommandText = "DROP TABLE keep_ids";
            drop.ExecuteNonQuery();
        }

        BumpContentVersion(conn, tx, -removed);
        tx.Commit();
        return removed;
    }

    /// <summary>
    /// Reads one int8 row back as floats. Vectors are stored quantized (a quarter of float32's
    /// size, and what the search index wants anyway); callers still see <c>float[]</c>, so the
    /// only visible effect is that a round-trip is accurate to ~3 decimals rather than exact.
    /// </summary>
    private static float[]? Dequantize(SqliteDataReader reader, int scaleOrdinal, int vecOrdinal)
    {
        if (reader.IsDBNull(scaleOrdinal) || reader.GetValue(vecOrdinal) is not byte[] blob)
        {
            return null;
        }

        var scale = (float)reader.GetDouble(scaleOrdinal);
        var vec = new float[blob.Length];
        for (var i = 0; i < blob.Length; i++)
        {
            vec[i] = (sbyte)blob[i] * scale;
        }

        return vec;
    }

    /// <summary>Reinterprets the packed int8 vector as bytes for BLOB storage (no copy of meaning, just of bits).</summary>
    private static byte[] ToBytes(sbyte[] packed) => MemoryMarshal.AsBytes(packed.AsSpan()).ToArray();

    private SqliteKeeper Keeper => SqliteKeeper.For(DbPath);

    /// <summary>Skips disk fsync on throwaway test databases (set by test module initializer only).</summary>
    internal static bool DisableSynchronousForTests { get; set; }

    private SqliteConnection OpenWritable()
    {
        _count = null;
        SqliteFiles.CreateIfMissing(DbPath);
        Keeper.Attach();
        var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        conn.Open();
        using var limit = conn.CreateCommand();
        limit.CommandText = DisableSynchronousForTests
            ? "PRAGMA synchronous=OFF; PRAGMA journal_size_limit=8388608"
            : "PRAGMA journal_size_limit=8388608";
        limit.ExecuteNonQuery();
        return conn;
    }

    private SqliteConnection OpenReadOnly()
    {
        Keeper.Attach();
        var conn = new SqliteConnection($"Data Source={DbPath};Mode=ReadOnly;Pooling=False");
        conn.Open();
        return conn;
    }
}

/// <summary>
/// Quantized tag-name vectors stored in SOH chunks (each &lt;= 64 KB) with parallel id and scale
/// arrays, avoiding per-tag <c>float[]</c> allocations in <see cref="SemanticSearcher"/>.
/// </summary>
internal sealed class CompactTagVectors(
    int[] ids,
    float[] scales,
    sbyte[][] chunks,
    int dimensions,
    int rowsPerChunk,
    (int Id, float Scale, sbyte[] Vector)[] other)
{
    public static readonly CompactTagVectors Empty = new([], [], [], 0, 1, []);

    public int Count => ids.Length + other.Length;

    public int Dimensions => dimensions;

    public int IdAt(int index) => index < ids.Length ? ids[index] : other[index - ids.Length].Id;

    public float ScaleAt(int index) => index < ids.Length ? scales[index] : other[index - ids.Length].Scale;

    public ReadOnlySpan<sbyte> VectorAt(int index)
    {
        if (index >= ids.Length)
        {
            return other[index - ids.Length].Vector;
        }

        var chunk = index / rowsPerChunk;
        var row = index - (chunk * rowsPerChunk);
        return chunks[chunk].AsSpan(row * dimensions, dimensions);
    }
}

/// <summary>Sorted tag id -&gt; series count table for IDF scoring without holding <see cref="TagInfo"/> strings.</summary>
internal sealed class TagSeriesCounts(int[] ids, long[] counts)
{
    public static readonly TagSeriesCounts Empty = new([], []);

    public int Count => ids.Length;

    public bool TryGetSeriesCount(int tagId, out long count)
    {
        var at = Array.BinarySearch(ids, tagId);
        if (at >= 0)
        {
            count = counts[at];
            return true;
        }

        count = 0;
        return false;
    }
}
