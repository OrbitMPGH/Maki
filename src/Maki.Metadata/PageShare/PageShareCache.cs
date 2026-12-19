using Maki.Metadata.Embedding;

namespace Maki.Metadata.PageShare;

public record PageShareOptions(string DatabasePath, string? StagingDirectory = null, bool Feel = false);

public sealed class FeelPageShare(PageShareCache cache, PageShareInstaller installer)
{
    public PageShareCache Cache => cache;
    public PageShareInstaller Installer => installer;
}

public sealed class PageShareCache(PageShareOptions options, ILogger<PageShareCache> logger)
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly LoadFailureMemo _failed = new();
    private volatile PageFrequency? _table;
    private int _generation;
    public string DatabasePath => options.DatabasePath;
    public int Generation => Volatile.Read(ref _generation);

    public void Invalidate()
    {
        _table = null;
        _failed.Clear();
        Interlocked.Increment(ref _generation);
    }

    public async Task SwapDatabaseAsync(string stagedPath, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            _table = null;
            ArtifactInstallerCore.ReplaceSqliteFile(stagedPath, options.DatabasePath);
            _failed.Clear();
            Interlocked.Increment(ref _generation);
            logger.LogInformation("Swapped in a new page-share table at {Path}", options.DatabasePath);
        }
        finally { _lock.Release(); }
    }

    public async Task<PageFrequency?> GetAsync(CancellationToken ct = default)
    {
        if (_table is { } cached) return cached;
        await _lock.WaitAsync(ct);
        try
        {
            if (_table is { } raced) return raced;
            if (!File.Exists(options.DatabasePath) || _failed.ShouldSkip(options.DatabasePath)) return null;
            var observed = _failed.Observe(options.DatabasePath);
            try
            {
                var loaded = PageFrequency.Load(options.DatabasePath);
                if (loaded.Count == 0) { _failed.Record(observed); return null; }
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
        finally { _lock.Release(); }
    }
}
