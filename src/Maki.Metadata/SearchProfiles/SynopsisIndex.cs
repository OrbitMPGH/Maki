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
/// A ~20 MB file of <see cref="KeywordPostings"/> beside the dump (or in this instance's own folder when
/// the dump is shared), stamped with the dump's write time and length. It is built in the background by the
/// first descriptive search, about 12 s on a desktop, by way of a temporary FTS5 index that brings the
/// tokenizer and stemmer. That search runs without it, and after a dump refresh searches use the old file
/// until the new one is in place.
/// </para>
/// </summary>
public class SynopsisIndex(MangaBakaDumpOptions dumpOptions, ILogger<SynopsisIndex> logger)
{
    /// <summary>Bump when the table layout or the tokenizer changes.</summary>
    private const int Layout = 2;

    private const string Tokenizer = "porter unicode61 remove_diacritics 2";

    private const long ChunkRows = 20_000;

    /// <summary>Words more synopses than this have in common are ordinary ones, and reading them all takes too long.</summary>
    private const int MaxPhraseChecks = 1000;

    /// <summary>A build is 12 s of work, so a few newly embedded series wait for the next dump.</summary>
    private const double MaxCountDrift = 0.05;

    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Asked for a turn before a build, or null when another heavy build has it: then a later search asks again.
    /// </summary>
    public Func<IDisposable?> EnterBuild { get; init; } = static () => BuildTurn.Free;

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
    /// limits which rows a build indexes, <paramref name="included"/> of them.
    /// </summary>
    public virtual async Task<IReadOnlyList<(long Id, double Score)>> SearchAsync(
        IReadOnlyList<string> terms, int limit, Func<long, bool> include, int included, CancellationToken ct = default)
    {
        EnsureCurrent(include, included);
        if (terms.Count == 0 || !File.Exists(IndexPath))
        {
            return [];
        }

        try
        {
            return await Task.Run(() => KeywordPostings.Search(IndexPath, terms, limit), ct);
        }
        catch (Exception ex) when (KeywordPostings.IsReadFailure(ex))
        {
            KeywordPostings.Discard(IndexPath, ex);
            logger.LogDebug(ex, "Synopsis search skipped");
            return [];
        }
    }

    /// <summary>
    /// Series whose synopsis holds every one of <paramref name="terms"/>, where several words in one term
    /// stand next to each other. Empty when more than <paramref name="most"/> do.
    /// </summary>
    public virtual async Task<IReadOnlyList<long>> HoldingAsync(
        IReadOnlyList<string> terms, int most, Func<long, bool> include, int included, CancellationToken ct = default)
    {
        EnsureCurrent(include, included);
        if (terms.Count == 0 || !File.Exists(IndexPath))
        {
            return [];
        }

        try
        {
            return await Task.Run(
                () =>
                {
                    var ids = KeywordPostings.HoldingAll(IndexPath, terms);
                    var phrases = terms.Where(t => t.Contains(' ')).ToList();
                    if (phrases.Count > 0 && ids.Count is > 0 and <= MaxPhraseChecks)
                    {
                        ids = HoldingPhrases(ids, phrases);
                    }

                    return ids.Count <= most ? ids : [];
                },
                ct);
        }
        catch (Exception ex) when (KeywordPostings.IsReadFailure(ex))
        {
            KeywordPostings.Discard(IndexPath, ex);
            logger.LogDebug(ex, "Synopsis search skipped");
            return [];
        }
    }

    /// <summary>The index keeps no word positions, so a phrase is looked for in the texts that hold all its words.</summary>
    private List<long> HoldingPhrases(List<long> ids, List<string> phrases)
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        Execute(conn, $"CREATE VIRTUAL TABLE held USING fts5(body, content='', tokenize='{Tokenizer}')");
        using (var source = new SqliteConnection($"Data Source={dumpOptions.DatabasePath};Mode=ReadOnly;Pooling=False"))
        {
            source.Open();
            using var tx = conn.BeginTransaction();
            using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO held (rowid, body) VALUES ($id, $body)";
            var id = insert.Parameters.Add("$id", SqliteType.Integer);
            var body = insert.Parameters.Add("$body", SqliteType.Text);
            using var read = source.CreateCommand();
            read.CommandText = $"SELECT id, description FROM series WHERE id IN ({string.Join(',', ids)}) AND description IS NOT NULL";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                id.Value = reader.GetInt64(0);
                body.Value = reader.GetString(1);
                insert.ExecuteNonQuery();
            }

            tx.Commit();
        }

        using var match = conn.CreateCommand();
        match.CommandText = "SELECT rowid FROM held WHERE held MATCH $q";
        match.Parameters.AddWithValue("$q", string.Join(" AND ", phrases.Select(p => $"\"{p.Replace("\"", string.Empty)}\"")));
        using var found = match.ExecuteReader();
        var holding = new List<long>();
        while (found.Read())
        {
            holding.Add(found.GetInt64(0));
        }

        return holding;
    }

    /// <summary>
    /// Starts a background build when the file is missing, was made from another dump, or was made while
    /// noticeably fewer series could be found, as during a local embedding build.
    /// </summary>
    private void EnsureCurrent(Func<long, bool> include, int included)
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
            if (KeywordPostings.ReadStamp(IndexPath)?.Split('|') is [var made, var count] && made == stamp
                && int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var then)
                && Math.Abs(included - then) <= then * MaxCountDrift)
            {
                return;
            }

            if (EnterBuild() is not { } turn)
            {
                return;
            }

            stamp = string.Create(CultureInfo.InvariantCulture, $"{stamp}|{included}");

            _build = Task.Run(() =>
            {
                using var building = turn;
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

    private void Build(string stamp, Func<long, bool> include)
    {
        var clock = Stopwatch.StartNew();
        var temp = IndexPath + ".words.tmp";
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
                Execute(target, $"CREATE VIRTUAL TABLE synopsis USING fts5(body, content='', tokenize='{Tokenizer}')");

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

                tx.Commit();
                PageCache.DropAfterScan(dumpOptions.DatabasePath);

                KeywordPostings.Build(
                    target, "synopsis", "SELECT id, id FROM synopsis_docsize ORDER BY id", new Dictionary<string, double>(), IndexPath, stamp);
            }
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
