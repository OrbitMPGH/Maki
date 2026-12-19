namespace Maki.Core.Sources;

// Short-lived single-flight cache of ISource.GetExternalIdsAsync (caches empty results, never failures).
public sealed class SourceExternalIdCache(TimeProvider time)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromHours(1);
    public static readonly TimeSpan FailureTtl = SingleFlightGate.FailureTtl;
    private const int MaxEntries = 512;

    private sealed class Entry(TimeProvider time)
    {
        public readonly SingleFlightGate Flight = new(time);
        public IReadOnlyDictionary<string, string>? Ids;
        public bool Filled;
        public DateTime FetchedAt = DateTime.MinValue;
        public long LastUsedTicks;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    public async Task<IReadOnlyDictionary<string, string>?> GetAsync(
        ISource source, string sourceSeriesId, CancellationToken ct = default)
    {
        var entry = _entries.GetOrAdd($"{source.Name} {sourceSeriesId}", _ => new Entry(time));
        var now = time.GetUtcNow().UtcDateTime;
        Volatile.Write(ref entry.LastUsedTicks, now.Ticks);
        if (IsFresh(entry, now)) return entry.Ids;

        return await entry.Flight.RunAsync(
            () => (IsFresh(entry, time.GetUtcNow().UtcDateTime), entry.Ids),
            async token =>
            {
                var ids = await source.GetExternalIdsAsync(sourceSeriesId, token);
                entry.Ids = ids;
                entry.Filled = true;
                entry.FetchedAt = time.GetUtcNow().UtcDateTime;
                Volatile.Write(ref entry.LastUsedTicks, entry.FetchedAt.Ticks);
                Trim();
                return ids;
            },
            ct);
    }

    private bool IsFresh(Entry entry, DateTime now) => entry.Filled && now - entry.FetchedAt < Ttl;

    private void Trim()
    {
        if (_entries.Count <= MaxEntries) return;
        var now = time.GetUtcNow().UtcDateTime;
        SingleFlightGate.DropExpired(_entries, e => IsFresh(e, now), e => e.Flight);
        SingleFlightGate.TrimColdest(_entries, MaxEntries, e => Volatile.Read(ref e.LastUsedTicks));
    }
}
