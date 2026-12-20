namespace Maki.Core.Sources;

public sealed class SourceExternalIdCache(TimeProvider time) {
    public static readonly TimeSpan Ttl = Hours(1);
    public static readonly TimeSpan FailureTtl = SingleFlightGate.FailureTtl;
    const int MaxEntries = 512;
    class Entry(TimeProvider time) {
        public readonly SingleFlightGate Flight = new(time);
        public IReadOnlyDictionary<string, string>? Ids;
        public bool Filled;
        public DateTime FetchedAt = DateTime.MinValue;
        public long LastUsedTicks;
    }

    readonly ConcurrentDictionary<string, Entry> _entries = new();
    public async Task<IReadOnlyDictionary<string, string>?> GetAsync(ISource source, string sourceSeriesId, CancellationToken ct = default) {
        var entry = _entries.GetOrAdd($"{source.Name} {sourceSeriesId}", _ => new Entry(time));
        var now = time.GetUtcNow().UtcDateTime;
        Volatile.Write(ref entry.LastUsedTicks, now.Ticks);
        if (IsFresh(entry, now)) return entry.Ids;
        return await entry.Flight.RunAsync(
            () => (IsFresh(entry, time.GetUtcNow().UtcDateTime), entry.Ids),
            async token => {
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

    bool IsFresh(Entry entry, DateTime now) => entry.Filled && now - entry.FetchedAt < Ttl;
    void Trim() {
        if (_entries.Count <= MaxEntries) return;
        var now = time.GetUtcNow().UtcDateTime;
        SingleFlightGate.DropExpired(_entries, e => IsFresh(e, now), e => e.Flight);
        SingleFlightGate.TrimColdest(_entries, MaxEntries, e => Volatile.Read(ref e.LastUsedTicks));
    }
}
