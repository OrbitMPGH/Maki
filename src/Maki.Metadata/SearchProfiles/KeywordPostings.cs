using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Maki.Metadata.SearchProfiles;

/// <summary>
/// A finished FTS5 index written out as one list of (document, weighted count) per term, scored with the
/// same arithmetic as FTS5's <c>bm25()</c>, so the ranking is identical. FTS5 finds the matches of a
/// description in about 4 ms, then spends 50 more reading every match's positions and document size back
/// one row at a time.
/// </summary>
internal static partial class KeywordPostings
{
    private const double K1 = 1.2;
    private const double B = 0.75;

    /// <summary>Weights are stored doubled, so 1.5 stays a whole number.</summary>
    private const double WeightScale = 2.0;

    [GeneratedRegex("tokenize='([^']+)'")]
    private static partial Regex TokenizerRegex();

    /// <summary>
    /// Writes the postings of the FTS5 table <paramref name="table"/> in <paramref name="source"/> to
    /// <paramref name="path"/>, replacing the file only once the new one is whole.
    /// </summary>
    /// <param name="stamp">Read back by <see cref="ReadStamp"/>, so a caller can tell what the file was made from.</param>
    /// <param name="idSql">Rows of (rowid, series id) in rowid order, one per document.</param>
    /// <param name="weights">Weight per indexed column as <c>bm25()</c> takes them, or empty when all weigh 1.</param>
    internal static void Build(
        SqliteConnection source, string table, string idSql, IReadOnlyDictionary<string, double> weights, string path, string stamp)
    {
        var temp = path + ".tmp";
        File.Delete(temp);
        try
        {
            using (var target = new SqliteConnection($"Data Source={temp};Pooling=False"))
            {
                target.Open();
                Execute(target, "PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF;");
                Write(source, table, idSql, weights, target);
                using var meta = target.CreateCommand();
                meta.CommandText = "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL); INSERT INTO meta VALUES ('stamp', $s)";
                meta.Parameters.AddWithValue("$s", stamp);
                meta.ExecuteNonQuery();
            }

            // Written without syncing, so a power cut after the move could otherwise leave a readable stamp on torn pages.
            using (var written = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite))
            {
                written.Flush(flushToDisk: true);
            }

            MoveWhenFree(temp, path);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>Windows refuses to replace a file a search is reading, and a search is done within milliseconds.</summary>
    private static void MoveWhenFree(string temp, string path)
    {
        for (var left = 50; ; left--)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (left > 0 && ex is IOException or UnauthorizedAccessException && File.Exists(temp))
            {
                Thread.Sleep(100);
            }
        }
    }

    private static readonly ConcurrentDictionary<string, (DateTime Written, long Length, string? Stamp)> Stamps = new(StringComparer.Ordinal);

    /// <summary>What <see cref="Build"/> was given, or null without a readable file. Opens the file only when it has changed.</summary>
    internal static string? ReadStamp(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
        {
            return null;
        }

        if (Stamps.TryGetValue(path, out var known) && known.Written == file.LastWriteTimeUtc && known.Length == file.Length)
        {
            return known.Stamp;
        }

        var stamp = OpenStamp(path);
        Stamps[path] = (file.LastWriteTimeUtc, file.Length, stamp);
        return stamp;
    }

    /// <summary>What reading a damaged file throws: SQLite's own errors, or a list that points past the documents.</summary>
    internal static bool IsReadFailure(Exception ex) =>
        ex is SqliteException or IndexOutOfRangeException or ArgumentException or InvalidCastException or InvalidOperationException;

    /// <summary>Deletes a file that could not be read, so the next search builds it again. A busy one is fine.</summary>
    internal static void Discard(string path, Exception failure)
    {
        const int corrupt = 11, notADatabase = 26;
        if (failure is SqliteException { SqliteErrorCode: not (corrupt or notADatabase) })
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another search still has it open; that one or the next deletes it.
        }
    }

    private static string? OpenStamp(string path)
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM meta WHERE key = 'stamp'";
            return cmd.ExecuteScalar() as string;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private static void Write(
        SqliteConnection source, string table, string idSql, IReadOnlyDictionary<string, double> weights, SqliteConnection target)
    {
        Execute(target, "CREATE TABLE documents (tokenizer TEXT NOT NULL, ids BLOB NOT NULL, lengths BLOB NOT NULL)");
        Execute(target, "CREATE TABLE postings (term TEXT PRIMARY KEY, docs INTEGER NOT NULL, hits BLOB NOT NULL) WITHOUT ROWID");

        var ids = new List<long>();
        var slots = new Dictionary<long, int>();
        using (var read = source.CreateCommand())
        {
            read.CommandText = idSql;
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                slots.Add(reader.GetInt64(0), ids.Count);
                ids.Add(reader.GetInt64(1));
            }
        }

        var lengths = new int[ids.Count];
        using (var read = source.CreateCommand())
        {
            read.CommandText = $"SELECT id, sz FROM {table}_docsize";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                lengths[slots[reader.GetInt64(0)]] = SumOfVarints((byte[])reader.GetValue(1));
            }
        }

        using var tx = target.BeginTransaction();
        using (var insert = target.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO documents VALUES ($t, $i, $l)";
            insert.Parameters.AddWithValue("$t", ReadTokenizer(source, table));
            insert.Parameters.AddWithValue("$i", MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(ids)).ToArray());
            insert.Parameters.AddWithValue("$l", MemoryMarshal.AsBytes(lengths.AsSpan()).ToArray());
            insert.ExecuteNonQuery();
        }

        using (var insert = target.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO postings VALUES ($t, $d, $h)";
            var pTerm = insert.Parameters.Add("$t", SqliteType.Text);
            var pDocs = insert.Parameters.Add("$d", SqliteType.Integer);
            var pHits = insert.Parameters.Add("$h", SqliteType.Blob);

            // Both list the terms in the same order, and a term has as many instances as its row counts. Reading
            // the term of each of the millions of instances would be most of the build.
            Execute(source, $"""
                CREATE VIRTUAL TABLE temp.terms USING fts5vocab(main, {table}, 'row');
                CREATE VIRTUAL TABLE temp.instances USING fts5vocab(main, {table}, 'instance');
                """);
            using var readTerms = source.CreateCommand();
            readTerms.CommandText = "SELECT term, doc, cnt FROM temp.terms";
            using var terms = readTerms.ExecuteReader();
            using var readInstances = source.CreateCommand();
            readInstances.CommandText = weights.Count > 0 ? "SELECT doc, col FROM temp.instances" : "SELECT doc FROM temp.instances";
            using var instances = readInstances.ExecuteReader();
            var hits = new ArrayBufferWriter<byte>();
            while (terms.Read())
            {
                hits.ResetWrittenCount();
                int slot = -1, previous = -1;
                var count = 0.0;
                for (var left = terms.GetInt64(2); left > 0 && instances.Read(); left--)
                {
                    var s = slots[instances.GetInt64(0)];
                    if (s != slot && slot >= 0)
                    {
                        WriteVarint(hits, slot - previous);
                        WriteVarint(hits, (int)(count * WeightScale));
                        previous = slot;
                        count = 0.0;
                    }

                    slot = s;
                    count += weights.Count > 0 ? weights[instances.GetString(1)] : 1.0;
                }

                WriteVarint(hits, slot - previous);
                WriteVarint(hits, (int)(count * WeightScale));
                pTerm.Value = terms.GetString(0);
                pDocs.Value = terms.GetInt64(1);
                pHits.Value = hits.WrittenSpan.ToArray();
                insert.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    /// <summary>
    /// A blob where SQLite holds it, good until the reader moves on or closes. Copied out, the ids and lengths
    /// alone are 1.5 MB of garbage a search.
    /// </summary>
    private static ReadOnlySpan<byte> Blob(SqliteDataReader row, int column) => raw.sqlite3_column_blob(row.Handle, column);

    /// <summary>Series matching any of <paramref name="terms"/>, best first, with their BM25 strength (higher is better).</summary>
    internal static List<(long Id, double Score)> Search(string path, IReadOnlyList<string> terms, int limit)
    {
        using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var documents = conn.CreateCommand();
        documents.CommandText = "SELECT tokenizer, ids, lengths FROM documents";
        using var row = documents.ExecuteReader();
        if (!row.Read())
        {
            return [];
        }

        var ids = MemoryMarshal.Cast<byte, long>(Blob(row, 1));
        var lengths = MemoryMarshal.Cast<byte, int>(Blob(row, 2));
        if (ids.Length != lengths.Length)
        {
            throw new InvalidOperationException("The keyword index is damaged.");
        }

        long tokens = 0;
        foreach (var length in lengths)
        {
            tokens += length;
        }

        var average = tokens / (double)lengths.Length;
        var scores = ArrayPool<double>.Shared.Rent(lengths.Length);
        try
        {
            Array.Clear(scores, 0, lengths.Length);
            using var read = conn.CreateCommand();
            read.CommandText = "SELECT docs, hits FROM postings WHERE term = $t";
            var pTerm = read.Parameters.Add("$t", SqliteType.Text);
            foreach (var term in Tokenize(conn, row.GetString(0), terms))
            {
                pTerm.Value = term;
                using var reader = read.ExecuteReader();
                if (reader.Read())
                {
                    AddTerm(scores, lengths, average, reader.GetInt64(0), Blob(reader, 1));
                }
            }

            return Best(scores.AsSpan(0, lengths.Length), ids, limit);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(scores);
        }
    }

    /// <summary>Every document that holds all the words of <paramref name="terms"/>, anywhere in it.</summary>
    internal static List<long> HoldingAll(string path, IReadOnlyList<string> terms)
    {
        using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var documents = conn.CreateCommand();
        documents.CommandText = "SELECT tokenizer, ids FROM documents";
        using var row = documents.ExecuteReader();
        if (!row.Read())
        {
            return [];
        }

        var words = Tokenize(conn, row.GetString(0), terms).Distinct().ToList();
        var ids = MemoryMarshal.Cast<byte, long>(Blob(row, 1));
        List<int>? held = null;
        using var read = conn.CreateCommand();
        read.CommandText = "SELECT hits FROM postings WHERE term = $t";
        var pTerm = read.Parameters.Add("$t", SqliteType.Text);
        foreach (var word in words)
        {
            pTerm.Value = word;
            if (read.ExecuteScalar() is not byte[] hits)
            {
                return [];
            }

            var slots = new List<int>();
            var slot = -1;
            for (var at = 0; at < hits.Length;)
            {
                slot += ReadVarint(hits, ref at);
                ReadVarint(hits, ref at);
                if (held is null || held.BinarySearch(slot) >= 0)
                {
                    slots.Add(slot);
                }
            }

            held = slots;
        }

        var found = new List<long>(held?.Count ?? 0);
        foreach (var slot in held ?? [])
        {
            found.Add(ids[slot]);
        }

        return found;
    }

    private static void AddTerm(double[] scores, ReadOnlySpan<int> lengths, double average, long docs, ReadOnlySpan<byte> hits)
    {
        var idf = Math.Log((lengths.Length - docs + 0.5) / (docs + 0.5));
        if (idf <= 0.0)
        {
            idf = 1e-6;
        }

        var slot = -1;
        for (var at = 0; at < hits.Length;)
        {
            slot += ReadVarint(hits, ref at);
            var frequency = ReadVarint(hits, ref at) / WeightScale;
            scores[slot] += idf * ((frequency * (K1 + 1.0)) / (frequency + K1 * (1 - B + B * lengths[slot] / average)));
        }
    }

    /// <summary>The top <paramref name="limit"/>; equal scores keep document order, as FTS5's sort does.</summary>
    private static List<(long Id, double Score)> Best(ReadOnlySpan<double> scores, ReadOnlySpan<long> ids, int limit)
    {
        var heap = new PriorityQueue<int, (double Score, int Before)>(limit + 1);
        for (var slot = 0; slot < scores.Length; slot++)
        {
            var score = scores[slot];
            if (score <= 0.0)
            {
                continue;
            }

            if (heap.Count < limit)
            {
                heap.Enqueue(slot, (score, -slot));
            }
            else if (heap.TryPeek(out _, out var worst) && score > worst.Score)
            {
                heap.EnqueueDequeue(slot, (score, -slot));
            }
        }

        var best = new List<(long, double)>(heap.Count);
        while (heap.TryDequeue(out var slot, out var key))
        {
            best.Add((ids[slot], key.Score));
        }

        best.Reverse();
        return best;
    }

    /// <summary>The index's own tokenizer over each search word, so stems agree with the stored terms.</summary>
    private static List<string> Tokenize(SqliteConnection conn, string tokenizer, IReadOnlyList<string> terms)
    {
        Execute(conn, $"""
            PRAGMA temp_store = MEMORY;
            CREATE VIRTUAL TABLE temp.words USING fts5(word, tokenize='{tokenizer}');
            CREATE VIRTUAL TABLE temp.stems USING fts5vocab(temp, words, 'instance');
            """);
        using (var tx = conn.BeginTransaction(deferred: true))
        using (var insert = conn.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO temp.words (rowid, word) VALUES ($r, $w)";
            var row = insert.Parameters.Add("$r", SqliteType.Integer);
            var word = insert.Parameters.Add("$w", SqliteType.Text);
            for (var i = 0; i < terms.Count; i++)
            {
                row.Value = i;
                word.Value = terms[i];
                insert.ExecuteNonQuery();
            }

            tx.Commit();
        }

        using var read = conn.CreateCommand();
        read.CommandText = "SELECT term FROM temp.stems ORDER BY doc, offset";
        using var reader = read.ExecuteReader();
        var stems = new List<string>(terms.Count);
        while (reader.Read())
        {
            stems.Add(reader.GetString(0));
        }

        return stems;
    }

    private static string ReadTokenizer(SqliteConnection conn, string table)
    {
        using var read = conn.CreateCommand();
        read.CommandText = "SELECT sql FROM sqlite_master WHERE name = $n";
        read.Parameters.AddWithValue("$n", table);
        var found = TokenizerRegex().Match(read.ExecuteScalar() as string ?? string.Empty);
        return found.Success ? found.Groups[1].Value : "unicode61";
    }

    /// <summary>A document's length: FTS5 stores one token count per column.</summary>
    private static int SumOfVarints(ReadOnlySpan<byte> sizes)
    {
        int sum = 0, value = 0;
        foreach (var b in sizes)
        {
            value = (value << 7) | (b & 0x7f);
            if (b < 0x80)
            {
                sum += value;
                value = 0;
            }
        }

        return sum;
    }

    private static void WriteVarint(ArrayBufferWriter<byte> to, int value)
    {
        var span = to.GetSpan(5);
        var n = 0;
        for (var v = (uint)value; ; v >>= 7)
        {
            if (v < 0x80)
            {
                span[n++] = (byte)v;
                break;
            }

            span[n++] = (byte)(v | 0x80);
        }

        to.Advance(n);
    }

    private static int ReadVarint(ReadOnlySpan<byte> from, ref int at)
    {
        int b = from[at++];
        if (b < 0x80)
        {
            return b;
        }

        var value = b & 0x7f;
        for (var shift = 7; ; shift += 7)
        {
            b = from[at++];
            value |= (b & 0x7f) << shift;
            if (b < 0x80)
            {
                return value;
            }
        }
    }

    private static void Execute(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
