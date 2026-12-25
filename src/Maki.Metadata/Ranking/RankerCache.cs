using System.Globalization;
using Maki.Metadata.Embedding;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Maki.Metadata.Ranking;

/// <summary>Where the ranker bundle lives, and where its download is staged.</summary>
public record RankerOptions(string DatabasePath, string? StagingDirectory = null);

/// <summary>
/// One installed ranker bundle: the model and the page-share table built from its own pages. They
/// ship in one file so a model never runs against another engine's table.
/// </summary>
public sealed record RankerBundle(RankerModel Model, PageFrequency PageShare, DateTime? GeneratedAt);

/// <summary>
/// Owns the process-wide <see cref="RankerBundle"/> read from <c>ranker.db</c>. Small, so like
/// <see cref="PageShare.PageShareCache"/> it loads on first use and stays until a new file is
/// swapped in.
/// <para>
/// <b>An absent file is normal, not an error.</b> <see cref="GetAsync"/> returns null and personal
/// recommendations keep the hand-set blend.
/// </para>
/// </summary>
public sealed class RankerCache(RankerOptions options, ILogger<RankerCache> logger)
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly LoadFailureMemo _failed = new();
    private volatile RankerBundle? _bundle;
    private int _generation;

    public string DatabasePath => options.DatabasePath;

    /// <summary>False also for a file whose last load failed, so the next install replaces it.</summary>
    public bool HasArtifact => File.Exists(options.DatabasePath) && !_failed.LastLoadFailed(options.DatabasePath);

    public bool IsLoaded => _bundle is not null;

    /// <summary>Moves on every swap and invalidation, so pools built against another bundle are keyed apart.</summary>
    public int Generation => Volatile.Read(ref _generation);

    public void Invalidate()
    {
        _bundle = null;
        _failed.Clear();
        Interlocked.Increment(ref _generation);
    }

    /// <summary>
    /// Lets go of the bundle without a new generation. For a request that turned out not to need it:
    /// a reader table with factors can arrive while the ranker is loaded, and the status page loads it.
    /// </summary>
    public void Unload() => _bundle = null;

    /// <summary>Replaces the bundle file under the load lock, so a swap never races a load.</summary>
    public async Task SwapDatabaseAsync(string stagedPath, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            _bundle = null;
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
            logger.LogInformation("Swapped in a new ranker at {Path}", options.DatabasePath);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The bundle, loading it if needed. Null when there is no file or it cannot be read.</summary>
    public async Task<RankerBundle?> GetAsync(CancellationToken ct = default)
    {
        if (_bundle is { } cached)
        {
            return cached;
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (_bundle is { } raced)
            {
                return raced;
            }

            if (!File.Exists(options.DatabasePath) || _failed.ShouldSkip(options.DatabasePath))
            {
                return null;
            }

            var observed = _failed.Observe(options.DatabasePath);
            try
            {
                var loaded = Load(options.DatabasePath);
                logger.LogInformation(
                    "Loaded ranker: {Kind}, {Trees} trees, page-share table of {Rows} series",
                    loaded.Model.ModelKind, loaded.Model.TreeCount, loaded.PageShare.Count);
                _bundle = loaded;
                return loaded;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _failed.Record(observed);
                logger.LogWarning(ex, "Could not read the ranker at {Path}", options.DatabasePath);
                return null;
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Reads a bundle. Throws when the model or its page-share table is missing or unreadable.</summary>
    internal static RankerBundle Load(string path)
    {
        var model = RankerModel.LoadFromSqlite(path);
        var pageShare = PageFrequency.Load(path);
        if (pageShare.Count == 0)
        {
            throw new InvalidDataException($"Ranker bundle {path} has an empty page-share table.");
        }

        DateTime? generatedAt;
        using (var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False"))
        {
            conn.Open();
            generatedAt = DateTime.TryParse(
                ReadMeta(conn, "generatedAt"), CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
                ? dt
                : null;
        }

        return new RankerBundle(model, pageShare, generatedAt);
    }

    private static string? ReadMeta(SqliteConnection conn, string key)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }
}
