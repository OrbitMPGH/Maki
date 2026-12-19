namespace Maki.Core.Sources;

// Short-lived single-flight cache of source chapter listings; IScanlationGroupSource entries cache all uploads and memoize picks.
public sealed class SourceChapterListCache(TimeProvider time, ILogger<SourceChapterListCache> logger)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan FailureTtl = SingleFlightGate.FailureTtl;
    private const int MaxEntries = 512;
    private const int MaxPicksPerEntry = 16;

    private sealed class Entry(TimeProvider time)
    {
        public readonly SingleFlightGate Flight = new(time);
        public IReadOnlyList<SourceChapter>? Chapters;
        public DateTime FetchedAt = DateTime.MinValue;
        public long LastUsedTicks;
        // Bumped on every publish/Store so a stale in-flight fetch never overwrites a newer Store.
        public long Generation;
        public readonly ConcurrentDictionary<string, (IReadOnlyList<SourceChapter> From, IReadOnlyList<SourceChapter> Picked)> Picks = new();
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    public Task<IReadOnlyList<SourceChapter>> GetAsync(
        ISource source, string sourceSeriesId, string? languageFilter, CancellationToken ct = default) =>
        GetAsync(source, sourceSeriesId, languageFilter, null, null, ct);

    public Task<IReadOnlyList<SourceChapter>> GetAsync(
        ISource source, string sourceSeriesId, string? languageFilter, ScanlationGroupPreference? groups,
        CancellationToken ct = default) =>
        GetAsync(source, sourceSeriesId, languageFilter, groups, null, ct);

    public async Task<IReadOnlyList<SourceChapter>> GetAsync(
        ISource source, string sourceSeriesId, string? languageFilter, ScanlationGroupPreference? groups,
        IReadOnlySet<string>? kept, CancellationToken ct = default)
    {
        var (entry, listed) = await ListedAsync(source, sourceSeriesId, languageFilter, ct);
        return Picked(source, entry, listed, groups, kept);
    }

    public async Task<IReadOnlyList<SourceChapter>> GetUploadsAsync(
        ISource source, string sourceSeriesId, string? languageFilter, CancellationToken ct = default) =>
        (await ListedAsync(source, sourceSeriesId, languageFilter, ct)).Listed;

    private async Task<(Entry Entry, IReadOnlyList<SourceChapter> Listed)> ListedAsync(
        ISource source, string sourceSeriesId, string? languageFilter, CancellationToken ct)
    {
        var entry = _entries.GetOrAdd(Key(source, sourceSeriesId, languageFilter), _ => new Entry(time));
        var now = time.GetUtcNow().UtcDateTime;
        Volatile.Write(ref entry.LastUsedTicks, now.Ticks);

        var listed = IsFresh(entry, now)
            ? entry.Chapters!
            : await entry.Flight.RunAsync(
                () => (IsFresh(entry, time.GetUtcNow().UtcDateTime), entry.Chapters!),
                async token =>
                {
                    var started = Interlocked.Read(ref entry.Generation);
                    var chapters = source is IScanlationGroupSource multi
                        ? await multi.ListUploadsAsync(sourceSeriesId, languageFilter, token)
                        : await source.ListChaptersAsync(sourceSeriesId, languageFilter, token);
                    return Publish(entry, chapters, started);
                },
                ct);
        return (entry, listed);
    }

    public IReadOnlyList<SourceChapter>? TryGetFresh(
        ISource source, string sourceSeriesId, string? languageFilter, ScanlationGroupPreference? groups = null,
        IReadOnlySet<string>? kept = null) =>
        _entries.TryGetValue(Key(source, sourceSeriesId, languageFilter), out var entry) &&
        IsFresh(entry, time.GetUtcNow().UtcDateTime)
            ? Picked(source, entry, entry.Chapters!, groups, kept)
            : null;

    private static IReadOnlyList<SourceChapter> Picked(
        ISource source, Entry entry, IReadOnlyList<SourceChapter> listed, ScanlationGroupPreference? groups,
        IReadOnlySet<string>? kept)
    {
        if (source is not IScanlationGroupSource) return listed;

        var key = $"{groups?.Key}#{ScanlationGroupPreference.KeyOf((kept ?? new HashSet<string>()).Order(StringComparer.Ordinal))}";
        if (entry.Picks.TryGetValue(key, out var memo) && ReferenceEquals(memo.From, listed)) return memo.Picked;

        var picked = ScanlationGroupChoice.Pick(listed, groups ?? ScanlationGroupPreference.None, kept);
        if (!ReferenceEquals(Volatile.Read(ref entry.Chapters), listed)) return picked;

        if (entry.Picks.Count >= MaxPicksPerEntry) entry.Picks.Clear();
        entry.Picks[key] = (listed, picked);
        return picked;
    }

    // Seeds a freshly fetched listing (all uploads for IScanlationGroupSource) so follow-up resolution matches sync.
    public void Store(
        ISource source, string sourceSeriesId, string? languageFilter, IReadOnlyList<SourceChapter> chapters)
    {
        var entry = _entries.GetOrAdd(Key(source, sourceSeriesId, languageFilter), _ => new Entry(time));
        lock (entry) Fill(entry, chapters);
        Trim();
    }

    public void EvictSource(string sourceName)
    {
        var prefix = sourceName + " ";
        foreach (var key in _entries.Keys)
            if (key.StartsWith(prefix, StringComparison.Ordinal)) _entries.TryRemove(key, out _);
    }

    private static string Key(ISource source, string sourceSeriesId, string? languageFilter) =>
        $"{source.Name} {sourceSeriesId} {languageFilter ?? string.Empty}";

    private IReadOnlyList<SourceChapter> Publish(Entry entry, IReadOnlyList<SourceChapter> chapters, long started)
    {
        lock (entry)
        {
            if (entry.Generation != started && entry.Chapters is { } newer) return newer;
            Fill(entry, chapters);
        }

        Trim();
        return chapters;
    }

    private void Fill(Entry entry, IReadOnlyList<SourceChapter> chapters)
    {
        entry.Picks.Clear();
        entry.FetchedAt = time.GetUtcNow().UtcDateTime;
        Volatile.Write(ref entry.Chapters, chapters);
        Volatile.Write(ref entry.LastUsedTicks, entry.FetchedAt.Ticks);
        Interlocked.Increment(ref entry.Generation);
    }

    private bool IsFresh(Entry entry, DateTime now) =>
        entry.Chapters is not null && now - entry.FetchedAt < Ttl;

    public int DropExpired()
    {
        var now = time.GetUtcNow().UtcDateTime;
        return SingleFlightGate.DropExpired(_entries, e => IsFresh(e, now), e => e.Flight);
    }

    private void Trim()
    {
        DropExpired();
        if (_entries.Count <= MaxEntries) return;
        SingleFlightGate.TrimColdest(_entries, MaxEntries, e => Volatile.Read(ref e.LastUsedTicks));
        logger.LogDebug("Trimmed chapter-list cache to {Count} entries", _entries.Count);
    }
}
