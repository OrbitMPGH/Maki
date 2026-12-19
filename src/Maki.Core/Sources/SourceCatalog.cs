namespace Maki.Core.Sources;

// TTL-cached catalog + normalized-title search for sources without a server-side search endpoint.
public sealed class SourceCatalog
{
    private static readonly TimeSpan EmptyTtl = TimeSpan.FromMinutes(1);
    private static readonly Lock RegistryLock = new();
    private static readonly List<WeakReference<SourceCatalog>> Instances = [];

    private sealed record Snapshot(List<SourceSeriesResult> Entries, long FetchedAtTicks);
    private static readonly Snapshot EmptySnapshot = new([], DateTimeOffset.MinValue.UtcTicks);

    private readonly TimeSpan _ttl;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile Snapshot _snapshot = EmptySnapshot;
    private readonly TimeProvider _time;

    public SourceCatalog(TimeSpan ttl, TimeProvider? time = null)
    {
        _ttl = ttl;
        _time = time ?? TimeProvider.System;
        lock (RegistryLock)
        {
            if (Instances.Count >= 32) Instances.RemoveAll(w => !w.TryGetTarget(out _));
            Instances.Add(new WeakReference<SourceCatalog>(this));
        }
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(
        string title, Func<CancellationToken, Task<List<SourceSeriesResult>>> fetch, CancellationToken ct = default)
    {
        var query = Normalize(title);
        if (query.Length == 0) return [];

        return (await LoadAsync(fetch, ct))
            .Select(series => (Score: ScoreOf(query, Normalize(series.Title)), Series: series))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Select(x => x.Series)
            .ToList();
    }

    public async Task<List<SourceSeriesResult>> LoadAsync(
        Func<CancellationToken, Task<List<SourceSeriesResult>>> fetch, CancellationToken ct = default)
    {
        var snapshot = _snapshot;
        if (IsFresh(snapshot)) return snapshot.Entries;

        await _lock.WaitAsync(ct);
        try
        {
            snapshot = _snapshot;
            if (IsFresh(snapshot)) return snapshot.Entries;

            var entries = await fetch(ct);
            _snapshot = new Snapshot(entries, _time.GetUtcNow().UtcTicks);
            return entries;
        }
        finally
        {
            _lock.Release();
        }
    }

    public bool DropIfExpired()
    {
        var snapshot = _snapshot;
        if (snapshot.Entries.Count == 0 || IsFresh(snapshot) || !_lock.Wait(0)) return false;
        try
        {
            snapshot = _snapshot;
            if (snapshot.Entries.Count == 0 || IsFresh(snapshot)) return false;
            _snapshot = EmptySnapshot;
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    public static int DropAllExpired()
    {
        List<SourceCatalog>? live = null;
        lock (RegistryLock)
        {
            for (var i = Instances.Count - 1; i >= 0; i--)
            {
                if (Instances[i].TryGetTarget(out var catalog)) (live ??= []).Add(catalog);
                else Instances.RemoveAt(i);
            }
        }

        return live?.Count(c => c.DropIfExpired()) ?? 0;
    }

    internal int CachedCount => _snapshot.Entries.Count;

    private bool IsFresh(Snapshot snapshot) =>
        snapshot.FetchedAtTicks != DateTimeOffset.MinValue.UtcTicks &&
        _time.GetUtcNow().UtcTicks - snapshot.FetchedAtTicks < (snapshot.Entries.Count > 0 ? _ttl : EmptyTtl).Ticks;

    internal static int ScoreOf(string query, string candidate) =>
        candidate.Length == 0 ? 0
        : candidate == query ? 3
        : candidate.StartsWith(query, StringComparison.Ordinal) || query.StartsWith(candidate, StringComparison.Ordinal) ? 2
        : candidate.Contains(query, StringComparison.Ordinal) || query.Contains(candidate, StringComparison.Ordinal) ? 1
        : 0;

    public static string Normalize(string? text) =>
        text is null ? string.Empty : new string(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
