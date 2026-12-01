using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Maki.Core.Sources;

/// <summary>
/// Short-lived cache of <see cref="ISource.ListChaptersAsync"/> results, keyed by
/// (source, series, language filter).
/// <para>
/// A source listing several groups' uploads of a chapter (<see cref="IScanlationGroupSource"/>) is
/// cached as every upload, and each read picks under the caller's group preference
/// (<see cref="ScanlationGroupChoice.Pick"/>). The sync and the resolver then read one listing and
/// choose the same upload, and a preference costs no listing of its own.
/// </para>
/// <para>
/// Resolution is per <em>chapter</em> but a chapter list is per <em>series</em>, so queueing a
/// 500-chapter series used to list the same catalog 500 times: once per enqueued item, all fired
/// off in parallel, all funnelling through that source's shared rate limiter. Every one of those
/// requests then sat in the limiter's (unbounded) queue until the HttpClient timeout fired, so the
/// whole batch failed, the retry sweep re-queued it five minutes later, and it did the same thing
/// again. Single-flighting turns that batch back into one listing.
/// </para>
/// <para>
/// Successes only. A failed listing is not cached: a source that was briefly down should be retried
/// on the next item, not remembered as broken for the rest of the TTL. The one exception is the
/// callers already queued behind the failing fetch: they get its exception (for up to
/// <see cref="FailureTtl"/>) instead of each re-running a listing that just timed out or was told 429.
/// That gate is <see cref="SingleFlightGate"/>, shared with <see cref="SourceExternalIdCache"/>.
/// </para>
/// </summary>
public sealed class SourceChapterListCache(TimeProvider time, ILogger<SourceChapterListCache> logger)
{
    /// <summary>
    /// Long enough to collapse one bulk enqueue (which is created in seconds and then resolves for as
    /// long as the rate limiter takes), short enough that a chapter uploaded while a batch is in
    /// flight is picked up by the next one rather than being invisible for an hour.
    /// </summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Bounds worst-case memory at one entry per (source, series) actively being downloaded. Anything
    /// past this drops the coldest entries rather than growing without limit on a huge library.
    /// </summary>
    private const int MaxEntries = 512;

    public static readonly TimeSpan FailureTtl = SingleFlightGate.FailureTtl;

    private sealed class Entry(TimeProvider time)
    {
        public readonly SingleFlightGate Flight = new(time);
        public IReadOnlyList<SourceChapter>? Chapters;
        public DateTime FetchedAt = DateTime.MinValue;
        public long LastUsedTicks;

        /// <summary>Bumped whenever <see cref="Chapters"/> changes, so a fetch that began before a <see cref="Store"/> never replaces it.</summary>
        public long Generation;

        /// <summary>Picks made from <see cref="Chapters"/>, by lists and kept uploads, so a bulk enqueue picks once. Cleared with each new listing.</summary>
        public readonly ConcurrentDictionary<string, (IReadOnlyList<SourceChapter> From, IReadOnlyList<SourceChapter> Picked)> Picks = new();
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    /// <summary>
    /// The source's chapter list, fetched at most once per <see cref="Ttl"/> per key. Concurrent
    /// callers for the same key wait on the first one rather than each issuing their own request;
    /// a waiter whose own token is cancelled gives up without disturbing the others.
    /// </summary>
    public Task<IReadOnlyList<SourceChapter>> GetAsync(
        ISource source, string sourceSeriesId, string? languageFilter, CancellationToken ct = default) =>
        GetAsync(source, sourceSeriesId, languageFilter, null, ct);

    /// <param name="groups">
    /// The series' scanlation group preference, for a source that lists several uploads of a chapter
    /// (<see cref="IScanlationGroupSource"/>). Null is no preference, as <see cref="ISource.ListChaptersAsync"/> picks.
    /// </param>
    public Task<IReadOnlyList<SourceChapter>> GetAsync(
        ISource source, string sourceSeriesId, string? languageFilter, ScanlationGroupPreference? groups,
        CancellationToken ct = default) =>
        GetAsync(source, sourceSeriesId, languageFilter, groups, null, ct);

    /// <param name="kept">Uploads that keep their place in the pick (<see cref="ScanlationGroupChoice.Kept"/>).</param>
    public async Task<IReadOnlyList<SourceChapter>> GetAsync(
        ISource source, string sourceSeriesId, string? languageFilter, ScanlationGroupPreference? groups,
        IReadOnlySet<string>? kept, CancellationToken ct = default)
    {
        var (entry, listed) = await ListedAsync(source, sourceSeriesId, languageFilter, ct);
        return Picked(source, entry, listed, groups, kept);
    }

    /// <summary>
    /// The listing as the source gave it: for an <see cref="IScanlationGroupSource"/> every upload,
    /// not a pick. Cached like <see cref="GetAsync(ISource, string, string?, CancellationToken)"/>.
    /// </summary>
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

    /// <summary>The cached listing while it is fresh, without fetching one.</summary>
    public IReadOnlyList<SourceChapter>? TryGetFresh(
        ISource source, string sourceSeriesId, string? languageFilter, ScanlationGroupPreference? groups = null,
        IReadOnlySet<string>? kept = null) =>
        _entries.TryGetValue(Key(source, sourceSeriesId, languageFilter), out var entry) &&
        IsFresh(entry, time.GetUtcNow().UtcDateTime)
            ? Picked(source, entry, entry.Chapters!, groups, kept)
            : null;

    private const int MaxPicksPerEntry = 16;

    private static IReadOnlyList<SourceChapter> Picked(
        ISource source, Entry entry, IReadOnlyList<SourceChapter> listed, ScanlationGroupPreference? groups,
        IReadOnlySet<string>? kept)
    {
        if (source is not IScanlationGroupSource)
        {
            return listed;
        }

        var key = $"{groups?.Key}#{ScanlationGroupPreference.KeyOf((kept ?? new HashSet<string>()).Order(StringComparer.Ordinal))}";
        if (entry.Picks.TryGetValue(key, out var memo) && ReferenceEquals(memo.From, listed))
        {
            return memo.Picked;
        }

        var picked = ScanlationGroupChoice.Pick(listed, groups ?? ScanlationGroupPreference.None, kept);
        if (!ReferenceEquals(Volatile.Read(ref entry.Chapters), listed))
        {
            return picked;
        }

        if (entry.Picks.Count >= MaxPicksPerEntry)
        {
            entry.Picks.Clear();
        }

        entry.Picks[key] = (listed, picked);
        return picked;
    }

    /// <summary>
    /// Records a listing somebody else already fetched. <c>ChapterSyncService</c> deliberately lists
    /// uncached, since a refresh has to see the site as it is right now, but a monitored refresh
    /// enqueues the chapters it just discovered immediately afterwards. Resolving those against an
    /// older cached listing would report the brand-new chapter as "not listed", so the fresh result
    /// is seeded here instead: refresh stays honest, and resolution stays consistent with it.
    /// For an <see cref="IScanlationGroupSource"/>, <paramref name="chapters"/> is every upload
    /// (<see cref="IScanlationGroupSource.ListUploadsAsync"/>), never a pick.
    /// </summary>
    public void Store(
        ISource source, string sourceSeriesId, string? languageFilter, IReadOnlyList<SourceChapter> chapters)
    {
        var entry = _entries.GetOrAdd(Key(source, sourceSeriesId, languageFilter), _ => new Entry(time));
        lock (entry)
        {
            Fill(entry, chapters);
        }

        Trim();
    }

    /// <summary>
    /// Forgets every listing of one source, for a source whose definition just changed: a listing the
    /// old one made could carry chapter ids the new one no longer produces.
    /// </summary>
    public void EvictSource(string sourceName)
    {
        var prefix = sourceName + " ";
        foreach (var key in _entries.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                _entries.TryRemove(key, out _);
            }
        }
    }

    private static string Key(ISource source, string sourceSeriesId, string? languageFilter) =>
        $"{source.Name} {sourceSeriesId} {languageFilter ?? string.Empty}";

    /// <summary>
    /// Publishes a fetched listing unless a <see cref="Store"/> landed after the fetch began: that one is
    /// newer (a sync's), so it stays and the fetch's callers get it instead.
    /// </summary>
    private IReadOnlyList<SourceChapter> Publish(Entry entry, IReadOnlyList<SourceChapter> chapters, long started)
    {
        lock (entry)
        {
            if (entry.Generation != started && entry.Chapters is { } newer)
            {
                return newer;
            }

            Fill(entry, chapters);
        }

        Trim();
        return chapters;
    }

    /// <summary>Under the entry's lock.</summary>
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

    /// <summary>
    /// Drops every expired listing nothing is fetching, and returns how many went. An expired
    /// listing is never served again, so keeping it only holds a whole series' chapter list:
    /// before this ran below the cap, every series the scout or a measure pass had listed stayed
    /// in memory until the cache reached 512 entries.
    /// </summary>
    public int DropExpired()
    {
        var now = time.GetUtcNow().UtcDateTime;
        var dropped = 0;
        foreach (var (key, entry) in _entries)
        {
            // Skip an entry whose gate is held: a fetch is in flight against it, and dropping it now
            // would only make the next caller start a second one.
            if (!IsFresh(entry, now) && !entry.Flight.Busy && _entries.TryRemove(key, out _))
            {
                dropped++;
            }
        }

        return dropped;
    }

    /// <summary>
    /// Evicts expired entries, then the least recently used ones if still over the cap. Runs only
    /// after a listing lands, never on the cache-hit path.
    /// </summary>
    private void Trim()
    {
        DropExpired();

        if (_entries.Count > MaxEntries)
        {
            var coldest = _entries
                .OrderBy(pair => Volatile.Read(ref pair.Value.LastUsedTicks))
                .Take(_entries.Count - MaxEntries)
                .ToList();
            foreach (var (key, _) in coldest)
            {
                _entries.TryRemove(key, out _);
            }

            logger.LogDebug("Trimmed chapter-list cache to {Count} entries", _entries.Count);
        }
    }
}
