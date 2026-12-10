using System.Collections.Concurrent;
using Maki.Core.Entities;

namespace Maki.Api.Services;

/// <summary>
/// Single chapter rows someone removed from the queue, kept for a few minutes so Activity's Undo can put
/// them back as they were: the same source, origin, priority and place in the queue. In memory only; a
/// restart forgets them, and so does taking one back.
/// </summary>
public sealed class RemovedQueueRows(TimeProvider time)
{
    /// <summary>Longer than the Undo toast can stay up, even lengthened and paused on hover.</summary>
    internal static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<int, Entry> _rows = new();

    /// <param name="Row">The row as it was read before the remove, detached from any context.</param>
    /// <param name="Deleted">True when the remove deleted the row; false when it marked an in-flight one Cancelled.</param>
    public sealed record Entry(DownloadQueueItem Row, bool Deleted, DateTimeOffset Until);

    public void Remember(DownloadQueueItem row, bool deleted)
    {
        var now = time.GetUtcNow();
        foreach (var (id, entry) in _rows)
        {
            if (entry.Until <= now)
            {
                _rows.TryRemove(id, out _);
            }
        }

        _rows[row.Id] = new Entry(row, deleted, now + Keep);
    }

    /// <summary>Hands the row back once; false when it was never removed here, already taken or has expired.</summary>
    public bool TryTake(int id, out Entry entry)
    {
        if (_rows.TryRemove(id, out var found) && found.Until > time.GetUtcNow())
        {
            entry = found;
            return true;
        }

        entry = null!;
        return false;
    }
}
