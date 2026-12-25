using Maki.Metadata.Embedding;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Maki.Metadata.PageShare;

/// <summary>Where the page-share table lives, and where its download is staged.</summary>
/// <param name="Feel">
/// The table built from the feel-vector engine's pages (<c>page-share-feel.db</c>, tag
/// <c>page-share-feel-latest</c>) rather than the text engine's (<c>page-share.db</c>,
/// <c>page-share-latest</c>). Two tags because an install that predates feel vectors polls the
/// first one and runs the text engine, which fails the next-read gates with the feel engine's table.
/// </param>
public record PageShareOptions(string DatabasePath, string? StagingDirectory = null, bool Feel = false);

/// <summary>
/// The feel engine's page-share table: its own file, cache and installer beside the text engine's.
/// <see cref="Embedding.SemanticRecommender"/> reads it for a request that runs in the feel space
/// and the text table otherwise.
/// </summary>
public sealed class FeelPageShare(PageShareCache cache, PageShareInstaller installer)
{
    public PageShareCache Cache => cache;

    public PageShareInstaller Installer => installer;
}

/// <summary>
/// Owns the process-wide <see cref="PageFrequency"/> read from <c>page-share.db</c>. A few thousand
/// rows, so unlike <see cref="Ease.EaseCache"/> it has no snapshot and no idle unload: it loads on
/// first use and stays until a new file is swapped in.
/// <para>
/// <b>An absent file is normal, not an error.</b> <see cref="GetAsync"/> returns null and the
/// penalty does nothing.
/// </para>
/// </summary>
public sealed class PageShareCache(PageShareOptions options, ILogger<PageShareCache> logger)
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly LoadFailureMemo _failed = new();
    private volatile PageFrequency? _table;
    private int _generation;

    public string DatabasePath => options.DatabasePath;

    /// <summary>False also for a file whose last load failed, so the next install replaces it.</summary>
    public bool HasArtifact => File.Exists(options.DatabasePath) && !_failed.LastLoadFailed(options.DatabasePath);

    /// <summary>
    /// Moves on every swap and invalidation, so a recommendation pool built against the previous
    /// table is keyed apart from one built against this one.
    /// </summary>
    public int Generation => Volatile.Read(ref _generation);

    /// <summary>Drops the loaded table so the next request reloads it.</summary>
    public void Invalidate()
    {
        _table = null;
        _failed.Clear();
        Interlocked.Increment(ref _generation);
    }

    /// <summary>
    /// Replaces the table file with <paramref name="stagedPath"/> under the load lock, so a swap never
    /// races a load reading the old file.
    /// </summary>
    public async Task SwapDatabaseAsync(string stagedPath, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            _table = null;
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
            logger.LogInformation("Swapped in a new page-share table at {Path}", options.DatabasePath);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The table, loading it if needed. Null when there is no file or it cannot be read.</summary>
    public async Task<PageFrequency?> GetAsync(CancellationToken ct = default)
    {
        if (_table is { } cached)
        {
            return cached;
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (_table is { } raced)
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
                var loaded = PageFrequency.Load(options.DatabasePath);
                if (loaded.Count == 0)
                {
                    _failed.Record(observed);
                    return null;
                }

                logger.LogInformation("Loaded page-share table: {Count} series", loaded.Count);
                _table = loaded;
                return loaded;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _failed.Record(observed);
                logger.LogWarning(ex, "Could not read the page-share table at {Path}", options.DatabasePath);
                return null;
            }
        }
        finally
        {
            _lock.Release();
        }
    }
}
