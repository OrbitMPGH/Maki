namespace Maki.Core.Sources;

/// <summary>
/// The "no search endpoint" fallback, shared by every source that has to match against its own
/// full title list — TCB Scans, MANGA Plus and Flame Comics all publish a complete catalog and
/// no way to query it.
/// <para>
/// Each of them fetched that catalog behind the same double-checked TTL cache and ranked it with
/// the same three-tier normalized-title comparison, copied verbatim. That is the shape
/// <see cref="SourceChapterList"/> already records the cost of: a fix to one copy never reaches
/// the others. Only the fetch differs, so only the fetch is passed in.
/// </para>
/// </summary>
/// <remarks>
/// The fetch is passed per call rather than to the constructor so a source can hold this as a
/// plain <c>readonly</c> field initializer — a C# field initializer cannot reference an instance
/// method, and every source's fetch is one.
/// </remarks>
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
            if (Instances.Count >= 32)
            {
                Instances.RemoveAll(w => !w.TryGetTarget(out _));
            }

            Instances.Add(new WeakReference<SourceCatalog>(this));
        }
    }

    /// <summary>
    /// Catalog entries whose normalized title relates to <paramref name="title"/>, best first:
    /// exact match, then either title being a prefix of the other, then either containing the
    /// other. Ordering is stable, so equally-scored entries keep catalog order.
    /// </summary>
    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(
        string title, Func<CancellationToken, Task<List<SourceSeriesResult>>> fetch, CancellationToken ct = default)
    {
        var query = Normalize(title);
        if (query.Length == 0)
        {
            return [];
        }

        var scored = new List<(int Score, SourceSeriesResult Series)>();
        foreach (var series in await LoadAsync(fetch, ct))
        {
            var score = ScoreOf(query, Normalize(series.Title));
            if (score > 0)
            {
                scored.Add((score, series));
            }
        }

        return scored.OrderByDescending(s => s.Score).Select(s => s.Series).ToList();
    }

    /// <summary>The whole catalog, refetched only once its TTL has passed.</summary>
    public async Task<List<SourceSeriesResult>> LoadAsync(
        Func<CancellationToken, Task<List<SourceSeriesResult>>> fetch, CancellationToken ct = default)
    {
        var snapshot = _snapshot;
        if (IsFresh(snapshot))
        {
            return snapshot.Entries;
        }

        await _lock.WaitAsync(ct);
        try
        {
            snapshot = _snapshot;
            if (IsFresh(snapshot))
            {
                return snapshot.Entries;
            }

            var entries = await fetch(ct);
            _snapshot = new Snapshot(entries, _time.GetUtcNow().UtcTicks);
            return entries;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Releases cached entries if their TTL has passed, without blocking an active fetch.</summary>
    public bool DropIfExpired()
    {
        var snapshot = _snapshot;
        if (snapshot.Entries.Count == 0 || IsFresh(snapshot))
        {
            return false;
        }

        if (!_lock.Wait(0))
        {
            return false;
        }

        try
        {
            snapshot = _snapshot;
            if (snapshot.Entries.Count == 0 || IsFresh(snapshot))
            {
                return false;
            }

            _snapshot = EmptySnapshot;
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Drops expired entries across every live <see cref="SourceCatalog"/> instance.</summary>
    public static int DropAllExpired()
    {
        List<SourceCatalog>? live = null;
        lock (RegistryLock)
        {
            for (var i = Instances.Count - 1; i >= 0; i--)
            {
                if (Instances[i].TryGetTarget(out var catalog))
                {
                    (live ??= []).Add(catalog);
                }
                else
                {
                    Instances.RemoveAt(i);
                }
            }
        }

        if (live is null)
        {
            return 0;
        }

        var dropped = 0;
        foreach (var catalog in live)
        {
            if (catalog.DropIfExpired())
            {
                dropped++;
            }
        }

        return dropped;
    }

    internal int CachedCount => _snapshot.Entries.Count;

    private bool IsFresh(Snapshot snapshot)
    {
        if (snapshot.FetchedAtTicks == DateTimeOffset.MinValue.UtcTicks)
        {
            return false;
        }

        var elapsed = _time.GetUtcNow().UtcTicks - snapshot.FetchedAtTicks;
        return elapsed < (snapshot.Entries.Count > 0 ? _ttl : EmptyTtl).Ticks;
    }

    internal static int ScoreOf(string query, string candidate) =>
        candidate.Length == 0 ? 0
        : candidate == query ? 3
        : candidate.StartsWith(query, StringComparison.Ordinal) ||
          query.StartsWith(candidate, StringComparison.Ordinal) ? 2
        : candidate.Contains(query, StringComparison.Ordinal) ||
          query.Contains(candidate, StringComparison.Ordinal) ? 1
        : 0;

    /// <summary>Letters and digits only, lowercased — punctuation and spacing differ per site.</summary>
    public static string Normalize(string? text) =>
        text is null
            ? string.Empty
            : new string(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
