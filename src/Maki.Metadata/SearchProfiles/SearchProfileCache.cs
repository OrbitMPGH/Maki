using System.Globalization;
using System.Runtime.InteropServices;
using Maki.Core;
using Maki.Metadata.Embedding;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Maki.Metadata.SearchProfiles;

/// <summary>One series' written profile, in the parts the reranker reads.</summary>
public sealed record ProfileText(string Premise, string Tone, string Characters);

/// <summary>
/// Owns the process-wide <see cref="SearchProfileIndex"/> loaded from <c>search-profiles.db</c>,
/// plus read-only FTS5 queries against <c>profile_fts</c>.
///
/// <para>
/// An absent file is normal and returns null; every caller degrades smoothly to synopsis + tag
/// search. Unloads cleanly via <see cref="ReleaseIfIdle"/> under <c>ArtifactIdleUnloadJob</c>.
/// </para>
/// </summary>
public class SearchProfileCache(
    SearchProfileOptions options,
    EmbeddingOptions embeddingOptions,
    ILogger<SearchProfileCache> logger)
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly object _publish = new();
    private SearchProfileIndex? _index;
    private readonly IdleStamp _idle = new();
    private readonly LoadFailureMemo _failed = new();

    public bool IsLoaded => Volatile.Read(ref _index) is not null;

    /// <summary>A usable file is in place. One that failed to load counts as missing, so the installer replaces it.</summary>
    public bool HasArtifact => File.Exists(options.DatabasePath) && !_failed.LastLoadFailed(options.DatabasePath);

    /// <summary>Goes up when the profiles are replaced, for whoever keeps something made from them.</summary>
    public int Generation => Volatile.Read(ref _generation);

    private int _generation;

    public TimeSpan IdleFor => _idle.Idle;

    public virtual SearchProfileIndex? GetIfReady()
    {
        var current = Volatile.Read(ref _index);
        if (current is not null)
        {
            _idle.Touch();
        }

        return current;
    }

    public virtual async Task<SearchProfileIndex?> GetAsync(CancellationToken ct = default)
    {
        var current = Volatile.Read(ref _index);
        if (current is not null)
        {
            _idle.Touch();
            return current;
        }

        if (!File.Exists(options.DatabasePath) || _failed.ShouldSkip(options.DatabasePath))
        {
            return null;
        }

        await _lock.WaitAsync(ct);
        LoadFailureMemo.Stamp? observed = null;
        try
        {
            current = Volatile.Read(ref _index);
            if (current is not null)
            {
                _idle.Touch();
                return current;
            }

            if (!File.Exists(options.DatabasePath) || _failed.ShouldSkip(options.DatabasePath))
            {
                return null;
            }

            observed = _failed.Observe(options.DatabasePath);
            var loaded = await Task.Run(() => LoadFromDatabase(ct), ct);
            if (loaded is null)
            {
                _failed.Record(observed);
                return null;
            }

            lock (_publish)
            {
                Volatile.Write(ref _index, loaded);
            }

            _idle.Touch();
            return loaded;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _failed.Record(observed);
            logger.LogWarning(ex, "Could not load search profiles from {Path}", options.DatabasePath);
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Invalidate()
    {
        lock (_publish)
        {
            Volatile.Write(ref _index, null);
            _failed.Clear();
        }

        Interlocked.Increment(ref _generation);
    }

    public bool ReleaseIfIdle(TimeSpan idleFor)
    {
        if (Volatile.Read(ref _index) is null || _idle.Idle < idleFor)
        {
            return false;
        }

        lock (_publish)
        {
            if (Volatile.Read(ref _index) is null || _idle.Idle < idleFor)
            {
                return false;
            }

            Volatile.Write(ref _index, null);
        }

        return true;
    }

    public async Task SwapDatabaseAsync(string stagedPath, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            // It holds the file open, which on Windows blocks the replacement.
            Task building;
            lock (_postingsGate)
            {
                _swapping = true;
                building = _postingsBuild;
            }

            await building.WaitAsync(ct);
            lock (_publish)
            {
                Volatile.Write(ref _index, null);
            }

            SqliteConnection.ClearAllPools();
            foreach (var sidecar in new[] { options.DatabasePath + "-wal", options.DatabasePath + "-shm" })
            {
                if (File.Exists(sidecar))
                {
                    File.Delete(sidecar);
                }
            }

            File.Move(stagedPath, options.DatabasePath, overwrite: true);
            _failed.Clear();
            Interlocked.Increment(ref _generation);
            logger.LogInformation("Swapped in new search profiles at {Path}", options.DatabasePath);
        }
        finally
        {
            lock (_postingsGate)
            {
                _swapping = false;
            }

            _lock.Release();
        }
    }

    private const int MaxFtsTerms = 14;

    /// <summary>Bump when <see cref="KeywordPostings"/> or the column weights change.</summary>
    private const int PostingsLayout = 1;

    private static readonly Dictionary<string, double> ColumnWeights =
        new() { ["premise"] = 2.0, ["tone"] = 1.5, ["dynamics"] = 1.5, ["appeal"] = 1.5 };

    /// <summary>
    /// Asked for a turn before the postings are built, or null when another heavy build has it: then a later
    /// search asks again. Never waited for, since an install waits here for the postings while it has the turn.
    /// </summary>
    public Func<IDisposable?> EnterBuild { get; init; } = static () => BuildTurn.Free;

    private readonly object _postingsGate = new();
    private Task _postingsBuild = Task.CompletedTask;
    private static readonly TimeSpan PostingsRetry = TimeSpan.FromMinutes(30);

    private (string Stamp, DateTime RetryAtUtc) _postingsFailed;
    private bool _swapping;

    private string PostingsPath => Path.ChangeExtension(options.DatabasePath, ".keywords");

    /// <summary>The postings build in progress, or a completed task.</summary>
    internal Task BuildingPostings
    {
        get
        {
            lock (_postingsGate)
            {
                return _postingsBuild;
            }
        }
    }

    /// <summary>What the postings are made from, or null in the moment an install moves the file.</summary>
    internal string? DatabaseStamp()
    {
        var database = new FileInfo(options.DatabasePath);
        return database.Exists
            ? string.Create(CultureInfo.InvariantCulture, $"{PostingsLayout}:{database.LastWriteTimeUtc.Ticks}:{database.Length}")
            : null;
    }

    /// <summary>
    /// The same ranking from <see cref="KeywordPostings"/>, a 15 MB file made from <c>profile_fts</c> in the
    /// background by the first search. Null while there is none for the installed profiles.
    /// </summary>
    private async Task<IReadOnlyList<long>?> SearchPostingsAsync(IReadOnlyList<string> terms, int limit, CancellationToken ct)
    {
        if (DatabaseStamp() is not { } stamp)
        {
            return null;
        }

        try
        {
            if (KeywordPostings.ReadStamp(PostingsPath) == stamp)
            {
                return await Task.Run(() => KeywordPostings.Search(PostingsPath, terms, limit).ConvertAll(hit => hit.Id), ct);
            }
        }
        catch (Exception ex) when (KeywordPostings.IsReadFailure(ex))
        {
            KeywordPostings.Discard(PostingsPath, ex);
            logger.LogDebug(ex, "Profile postings skipped");
            return null;
        }

        lock (_postingsGate)
        {
            if (_postingsBuild.IsCompleted && !_swapping
                && (_postingsFailed.Stamp != stamp || DateTime.UtcNow >= _postingsFailed.RetryAtUtc)
                && EnterBuild() is { } turn)
            {
                _postingsBuild = Task.Run(
                    () =>
                    {
                        using (turn)
                        {
                            BuildPostings(stamp);
                        }
                    },
                    CancellationToken.None);
            }
        }

        return null;
    }

    private void BuildPostings(string stamp)
    {
        try
        {
            using var source = new SqliteConnection($"Data Source={options.DatabasePath};Mode=ReadOnly;Pooling=False");
            source.Open();
            KeywordPostings.Build(
                source, "profile_fts", "SELECT id, c0 FROM profile_fts_content ORDER BY id", ColumnWeights, PostingsPath, stamp);
        }
        catch (Exception ex)
        {
            lock (_postingsGate)
            {
                _postingsFailed = (stamp, DateTime.UtcNow + PostingsRetry);
            }

            logger.LogWarning(ex, "Building the profile keyword index failed; searches read the profiles' own index");
        }
    }

    /// <summary>
    /// Fielded FTS5 BM25 recall over <c>profile_fts</c> (premise weighted 2.0, tone/dynamics/appeal 1.5).
    /// Returns ordered MangaBaka ids, or empty when the file is absent or the query matches nothing.
    /// </summary>
    public virtual async Task<IReadOnlyList<long>> SearchFtsAsync(
        IReadOnlyList<string> terms, int limit = 120, CancellationToken ct = default)
    {
        if (terms.Count == 0 || !File.Exists(options.DatabasePath))
        {
            return [];
        }

        if (await SearchPostingsAsync([.. terms.Take(MaxFtsTerms)], Math.Clamp(limit, 1, 400), ct) is { } found)
        {
            _idle.Touch();
            return found;
        }

        var matchExpr = string.Join(" OR ", terms.Take(MaxFtsTerms).Select(t => $"\"{t.Replace("\"", string.Empty)}\""));
        if (matchExpr.Length == 0)
        {
            return [];
        }

        try
        {
            await using var conn = new SqliteConnection($"Data Source={options.DatabasePath};Mode=ReadOnly;Pooling=False");
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id
                FROM profile_fts
                WHERE profile_fts MATCH $q
                ORDER BY bm25(profile_fts, 0.0, 2.0, 1.5, 1.5, 1.5)
                LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$q", matchExpr);
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 400));

            var ids = new List<long>(Math.Min(limit, 256));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                ids.Add(reader.GetInt64(0));
            }

            _idle.Touch();
            return ids;
        }
        catch (SqliteException ex)
        {
            logger.LogDebug(ex, "Profile FTS5 recall skipped");
            return [];
        }
    }

    /// <summary>
    /// Reads formatted v10 profile text for a small candidate batch (for Stage-2 cross-encoder
    /// reranking). Returns an empty dictionary when <c>search-profiles.db</c> is absent or fails.
    /// </summary>
    public virtual async Task<Dictionary<long, ProfileText>> GetProfileTextsAsync(
        IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0 || !File.Exists(options.DatabasePath))
        {
            return [];
        }

        try
        {
            await using var conn = new SqliteConnection($"Data Source={options.DatabasePath};Mode=ReadOnly;Pooling=False");
            await conn.OpenAsync(ct);
            var result = new Dictionary<long, ProfileText>(ids.Count);
            var wanted = ids.ToHashSet();
            async Task ReadAsync(string column, IEnumerable<long> keys)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    SELECT id, premise, tone, dynamics
                    FROM profile_fts
                    WHERE {column} IN ({string.Join(",", keys)})
                    """;
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    string Field(int field) => reader.IsDBNull(field) ? string.Empty : reader.GetString(field).Trim();
                    if (wanted.Contains(reader.GetInt64(0)))
                    {
                        result[reader.GetInt64(0)] = new ProfileText(Field(1), Field(2), Field(3));
                    }
                }
            }

            // FTS5 can only find an id by reading every row. The artifact builder writes both tables in id
            // order, so the vector's slot gives the rowid; the id read back says whether that held.
            if (GetIfReady() is { } index)
            {
                wanted.RemoveWhere(id => !index.TryGetSlot(id, out _));
                await ReadAsync("rowid", wanted.Select(id => index.TryGetSlot(id, out var slot) ? slot + 1L : 0));
                wanted.ExceptWith(result.Keys);
            }

            if (wanted.Count > 0)
            {
                await ReadAsync("id", wanted);
            }

            _idle.Touch();
            return result;
        }
        catch (SqliteException ex)
        {
            logger.LogDebug(ex, "Profile text lookup skipped");
            return [];
        }
    }

    private SearchProfileIndex? LoadFromDatabase(CancellationToken ct)
    {
        using var conn = new SqliteConnection($"Data Source={options.DatabasePath};Mode=ReadOnly;Pooling=False");
        conn.Open();

        string? ReadMeta(string key)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM meta WHERE key = $key";
            cmd.Parameters.AddWithValue("$key", key);
            return cmd.ExecuteScalar()?.ToString();
        }

        var modelVersion = ReadMeta("modelVersion") ?? string.Empty;
        if (!string.Equals(modelVersion, embeddingOptions.ModelVersion, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning(
                "Ignoring search profiles at {Path}: built for model '{Theirs}', active model is '{Ours}'",
                options.DatabasePath, modelVersion, embeddingOptions.ModelVersion);
            return null;
        }

        if (!int.TryParse(ReadMeta("dimensions"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var dims)
            || dims != embeddingOptions.Dimensions)
        {
            logger.LogWarning(
                "Ignoring search profiles at {Path}: width mismatch against active {Dims}-dim model",
                options.DatabasePath, embeddingOptions.Dimensions);
            return null;
        }

        int total;
        using (var countCmd = conn.CreateCommand())
        {
            countCmd.CommandText = "SELECT COUNT(*) FROM profile_vectors";
            total = Convert.ToInt32(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        if (total <= 0)
        {
            return null;
        }

        var stride = EmbeddingMath.PackedStride(dims);
        var ids = new long[total];
        var packed = new byte[(long)total * stride];
        var scales = new float[total];
        var thin = new bool[total];

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, scale, vec, thin FROM profile_vectors ORDER BY id";
        using var reader = cmd.ExecuteReader();
        var count = 0;
        var rawBuf = new byte[dims];
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            var id = reader.GetInt64(0);
            var scale = (float)reader.GetDouble(1);
            var len = reader.GetBytes(2, 0, rawBuf, 0, dims);
            if (len != dims || !(scale > 0f))
            {
                continue;
            }

            var isThin = reader.GetInt32(3) != 0;
            var sbytes = MemoryMarshal.Cast<byte, sbyte>(rawBuf.AsSpan());
            var packMult = EmbeddingMath.PackQuantized(sbytes, packed.AsSpan(count * stride, stride));

            ids[count] = id;
            scales[count] = scale * packMult;
            thin[count] = isThin;
            count++;
        }

        if (count == 0)
        {
            return null;
        }

        if (count != total)
        {
            Array.Resize(ref ids, count);
            Array.Resize(ref packed, count * stride);
            Array.Resize(ref scales, count);
            Array.Resize(ref thin, count);
        }

        logger.LogInformation(
            "Loaded {Count} search profile vector(s) ({Dims}-dim, {Mb:F1} MB packed)",
            count, dims, packed.Length / 1_048_576.0);
        return new SearchProfileIndex(ids, packed, scales, thin, dims, modelVersion);
    }
}
