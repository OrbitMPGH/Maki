using System.Diagnostics;
using System.Globalization;
using Maki.Core.Io;
using Maki.Metadata.MangaBaka;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Maki.Metadata.SearchProfiles;

/// <summary>
/// Full-text index over the dump's synopses, for descriptive search. The search profiles are short
/// abstractions and the vectors blur detail, so a remembered specific ("unlabeled jazz CD") is only
/// findable in the synopsis itself.
///
/// <para>
/// A ~26 MB contentless FTS5 file beside the dump (or in this instance's own folder when the dump is
/// shared), stamped with the dump's write time and length. It is built in the background by the first
/// descriptive search, about 9 s on a desktop. That search runs without it, and after a dump refresh
/// searches use the old file until the new one is in place.
/// </para>
/// </summary>
public class SynopsisIndex(MangaBakaDumpOptions dumpOptions, ILogger<SynopsisIndex> logger)
{
    /// <summary>Bump when the table layout or the tokenizer changes.</summary>
    private const int Layout = 1;

    private const long ChunkRows = 20_000;

    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(30);

    private readonly object _gate = new();
    private Task _build = Task.CompletedTask;
    private DateTime _retryAtUtc = DateTime.MinValue;

    internal string IndexPath =>
        Path.Combine(
            dumpOptions.SnapshotDirectory ?? Path.GetDirectoryName(dumpOptions.DatabasePath) ?? ".",
            Path.GetFileNameWithoutExtension(dumpOptions.DatabasePath) + ".synopsis");

    /// <summary>The build in progress, or a completed task.</summary>
    internal Task Building
    {
        get
        {
            lock (_gate)
            {
                return _build;
            }
        }
    }

    /// <summary>
    /// Series whose synopsis matches any of <paramref name="terms"/>, best first, with their BM25
    /// strength (higher is better). Empty while no index exists yet. <paramref name="include"/>
    /// limits which rows a build indexes.
    /// </summary>
    public virtual async Task<IReadOnlyList<(long Id, double Score)>> SearchAsync(
        IReadOnlyList<string> terms, int limit, Func<long, bool> include, CancellationToken ct = default)
    {
        EnsureCurrent(include);
        if (terms.Count == 0 || !File.Exists(IndexPath))
        {
            return [];
        }

        try
        {
            await using var conn = new SqliteConnection($"Data Source={IndexPath};Mode=ReadOnly;Pooling=False");
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT rowid, rank FROM synopsis WHERE synopsis MATCH $q ORDER BY rank LIMIT $limit";
            cmd.Parameters.AddWithValue("$q", string.Join(" OR ", terms.Select(t => $"\"{t.Replace("\"", string.Empty)}\"")));
            cmd.Parameters.AddWithValue("$limit", limit);
            var hits = new List<(long, double)>(limit);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                hits.Add((reader.GetInt64(0), -reader.GetDouble(1)));
            }

            return hits;
        }
        catch (SqliteException ex)
        {
            logger.LogDebug(ex, "Synopsis search skipped");
            return [];
        }
    }

    /// <summary>Starts a background build when the file is missing or was made from another dump.</summary>
    private void EnsureCurrent(Func<long, bool> include)
    {
        var dump = new FileInfo(dumpOptions.DatabasePath);
        if (!dump.Exists)
        {
            return;
        }

        lock (_gate)
        {
            if (!_build.IsCompleted || DateTime.UtcNow < _retryAtUtc)
            {
                return;
            }

            var stamp = Stamp(dump);
            if (ReadStamp() == stamp)
            {
                return;
            }

            _build = Task.Run(() =>
            {
                try
                {
                    Build(stamp, include);
                }
                catch (Exception ex)
                {
                    lock (_gate)
                    {
                        _retryAtUtc = DateTime.UtcNow + RetryAfterFailure;
                    }

                    logger.LogWarning(ex, "Building the synopsis index failed; Describe searches without it");
                }
            });
        }
    }

    private static string Stamp(FileInfo dump) =>
        string.Create(CultureInfo.InvariantCulture, $"{Layout}:{dump.LastWriteTimeUtc.Ticks}:{dump.Length}");

    private string? ReadStamp()
    {
        if (!File.Exists(IndexPath))
        {
            return null;
        }

        try
        {
            using var conn = new SqliteConnection($"Data Source={IndexPath};Mode=ReadOnly;Pooling=False");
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

    private void Build(string stamp, Func<long, bool> include)
    {
        var clock = Stopwatch.StartNew();
        var temp = IndexPath + ".tmp";
        File.Delete(temp);
        var rows = 0;
        try
        {
            using (var source = new SqliteConnection($"Data Source={dumpOptions.DatabasePath};Mode=ReadOnly;Pooling=False"))
            using (var target = new SqliteConnection($"Data Source={temp};Pooling=False"))
            {
                source.Open();
                target.Open();
                Execute(target, "PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF;");
                Execute(target, "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)");
                Execute(target, "CREATE VIRTUAL TABLE synopsis USING fts5(body, content='', tokenize='porter unicode61 remove_diacritics 2')");

                long last;
                using (var max = source.CreateCommand())
                {
                    max.CommandText = "SELECT MAX(rowid) FROM series";
                    last = max.ExecuteScalar() is long m ? m : -1;
                }

                using var tx = target.BeginTransaction();
                using var insert = target.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = "INSERT INTO synopsis (rowid, body) VALUES ($id, $body)";
                var id = insert.Parameters.Add("$id", SqliteType.Integer);
                var body = insert.Parameters.Add("$body", SqliteType.Text);
                for (long lo = 0; lo <= last; lo += ChunkRows)
                {
                    using var read = source.CreateCommand();
                    read.CommandText = """
                        SELECT id, description FROM series
                        WHERE rowid BETWEEN $lo AND $hi AND state = 'active' AND description IS NOT NULL
                        """;
                    read.Parameters.AddWithValue("$lo", lo);
                    read.Parameters.AddWithValue("$hi", lo + ChunkRows - 1);
                    using var reader = read.ExecuteReader();
                    while (reader.Read())
                    {
                        var series = reader.GetInt64(0);
                        if (!include(series))
                        {
                            continue;
                        }

                        id.Value = series;
                        body.Value = reader.GetString(1);
                        insert.ExecuteNonQuery();
                        rows++;
                    }

                    if (lo / ChunkRows % 4 == 3)
                    {
                        PageCache.DropAfterScan(dumpOptions.DatabasePath);
                    }
                }

                using (var meta = target.CreateCommand())
                {
                    meta.Transaction = tx;
                    meta.CommandText = "INSERT INTO meta VALUES ('stamp', $s)";
                    meta.Parameters.AddWithValue("$s", stamp);
                    meta.ExecuteNonQuery();
                }

                tx.Commit();
                PageCache.DropAfterScan(dumpOptions.DatabasePath);
                Execute(target, "INSERT INTO synopsis (synopsis) VALUES ('optimize')");
            }

            File.Move(temp, IndexPath, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }

        logger.LogInformation(
            "Synopsis index built: {Rows} series in {Elapsed:F1}s", rows, clock.Elapsed.TotalSeconds);
    }

    private static void Execute(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
