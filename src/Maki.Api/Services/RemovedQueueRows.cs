using System.Collections.Concurrent;
using Maki.Core.Entities;

namespace Maki.Api.Services;

/// <summary>
/// Single chapter rows someone removed from the queue, kept for a day so Activity's Undo can put
/// them back as they were: the same source, origin, priority and place in the queue. In memory only; a
/// restart forgets them, and so does taking one back.
/// </summary>
public sealed class RemovedQueueRows(TimeProvider time)
{
    /// <summary>The Undo toast stops its clock in a tab left in the background, so it can be up for hours.</summary>
    internal static readonly TimeSpan Keep = TimeSpan.FromDays(1);

    /// <summary>More than anyone removes one at a time in <see cref="Keep"/>; past it the oldest go first.</summary>
    internal const int MaxEntries = 200;

    private static readonly QueueStatus[] KeptAsIs =
        [QueueStatus.Queued, QueueStatus.Failed, QueueStatus.RateLimited, QueueStatus.Waiting];

    private readonly ConcurrentDictionary<int, Entry> _rows = new();

    /// <param name="Row">The row to put back, detached from any context; its id is the removed row's.</param>
    /// <param name="Deleted">True when the remove deleted the row; false when it marked an in-flight one Cancelled.</param>
    public sealed record Entry(DownloadQueueItem Row, bool Deleted, DateTimeOffset Until);

    /// <param name="row">The row as read before the remove.</param>
    /// <param name="removedFrom">The status the remove deleted or cancelled it in.</param>
    /// <param name="deleted">True when the remove deleted the row; false when it marked it Cancelled.</param>
    public void Remember(DownloadQueueItem row, QueueStatus removedFrom, bool deleted)
    {
        // As it was only when the remove deleted it in the status it was read in. A cancelled download, or a row a
        // worker moved on between that read and the remove, starts again from Queued: its run fields belong to a
        // run nothing owns any more.
        if (!deleted || removedFrom != row.Status || !KeptAsIs.Contains(row.Status))
        {
            row.Status = QueueStatus.Queued;
            row.PagesDone = 0;
            row.StartedAt = null;
            row.CompletedAt = null;
            row.NextAttempt = null;
            row.ClearError();
        }

        var now = time.GetUtcNow();
        Prune(now);
        _rows[row.Id] = new Entry(row, deleted, now + Keep);

        var over = _rows.Count - MaxEntries;
        if (over > 0)
        {
            foreach (var (id, _) in _rows.OrderBy(r => r.Value.Until).Take(over))
            {
                _rows.TryRemove(id, out _);
            }
        }
    }

    /// <summary>The row, without using it up; false when it was never removed here, already taken or has expired.</summary>
    public bool TryPeek(int id, out Entry entry)
    {
        Prune(time.GetUtcNow());
        return _rows.TryGetValue(id, out entry!);
    }

    /// <summary>Hands the row back once; false when it was never removed here, already taken or has expired.</summary>
    public bool TryTake(int id, out Entry entry)
    {
        Prune(time.GetUtcNow());
        return _rows.TryRemove(id, out entry!);
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (id, entry) in _rows)
        {
            if (entry.Until <= now)
            {
                _rows.TryRemove(id, out _);
            }
        }
    }
}
