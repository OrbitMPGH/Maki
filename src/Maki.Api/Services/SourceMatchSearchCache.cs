using System.Collections.Concurrent;

namespace Maki.Api.Services;

/// <summary>
/// Per-source search results from a Discover preview, held so that adding the same series soon
/// after maps its sources without searching every site a second time. Keyed by MangaBaka id and
/// taken once: a later re-match of a series in the library always searches fresh.
/// </summary>
public sealed class SourceMatchSearchCache(TimeProvider clock)
{
    internal const int MaxEntries = 32;

    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private readonly Lock _gate = new();
    private readonly Dictionary<int, Entry> _entries = new();

    internal int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    internal sealed record Entry(
        SourceMatchService.MatchTarget Target,
        IReadOnlyList<SourceMatchService.SourceOutcome> Outcomes,
        DateTimeOffset StoredAt);

    public int DropExpired()
    {
        lock (_gate)
        {
            return DropExpiredLocked(clock.GetUtcNow());
        }
    }

    private int DropExpiredLocked(DateTimeOffset now)
    {
        List<int>? stale = null;
        foreach (var (id, entry) in _entries)
        {
            if (now - entry.StoredAt > Lifetime)
            {
                (stale ??= []).Add(id);
            }
        }

        if (stale is null)
        {
            return 0;
        }

        foreach (var id in stale)
        {
            _entries.Remove(id);
        }

        return stale.Count;
    }

    internal void Store(int mangaBakaId, SourceMatchService.MatchTarget target,
        IEnumerable<SourceMatchService.SourceOutcome> outcomes)
    {
        var entry = new Entry(target, [.. outcomes.Where(o => !o.Failed)], clock.GetUtcNow());
        lock (_gate)
        {
            DropExpiredLocked(entry.StoredAt);

            if (!_entries.ContainsKey(mangaBakaId))
            {
                while (_entries.Count >= MaxEntries)
                {
                    var oldestKey = 0;
                    var oldestTime = DateTimeOffset.MaxValue;
                    var found = false;
                    foreach (var (id, existing) in _entries)
                    {
                        if (!found || existing.StoredAt < oldestTime)
                        {
                            oldestKey = id;
                            oldestTime = existing.StoredAt;
                            found = true;
                        }
                    }

                    if (!found)
                    {
                        break;
                    }

                    _entries.Remove(oldestKey);
                }
            }

            // A source that threw is left out so the add searches it again rather than trusting a blip.
            _entries[mangaBakaId] = entry;
        }
    }

    /// <summary>
    /// The stored outcomes, by source name, when they were searched for this exact target within the
    /// hour. Removes the entry either way.
    /// </summary>
    internal IReadOnlyDictionary<string, SourceMatchService.SourceOutcome>? Take(
        int mangaBakaId, SourceMatchService.MatchTarget target)
    {
        Entry? entry;
        lock (_gate)
        {
            if (!_entries.Remove(mangaBakaId, out entry))
            {
                return null;
            }
        }

        if (clock.GetUtcNow() - entry.StoredAt > Lifetime || !entry.Target.SameAs(target))
        {
            return null;
        }

        return entry.Outcomes.ToDictionary(o => o.Source.Name, StringComparer.OrdinalIgnoreCase);
    }
}
