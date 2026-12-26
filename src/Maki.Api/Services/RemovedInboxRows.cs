using System.Collections.Concurrent;
using Maki.Core.Entities;

namespace Maki.Api.Services;

/// <summary>
/// Notifications someone dismissed one at a time, kept for a day so Undo can put them back where
/// they were. In memory only; a restart forgets them, and so does taking one back.
/// </summary>
public sealed class RemovedInboxRows(TimeProvider time)
{
    /// <summary>The Undo toast stops its clock in a tab left in the background, so it can be up for hours.</summary>
    internal static readonly TimeSpan Keep = TimeSpan.FromDays(1);

    /// <summary>More than anyone dismisses one at a time in <see cref="Keep"/>; past it the oldest go first.</summary>
    internal const int MaxEntries = 200;

    private readonly ConcurrentDictionary<(int UserId, int Id), (UserNotification Row, DateTimeOffset Until)> _rows = new();

    /// <param name="id">The id the caller dismissed, which a repeat may since have given a new row.</param>
    /// <param name="row">The row as it was, detached from any context.</param>
    public void Remember(int id, UserNotification row)
    {
        var now = time.GetUtcNow();
        Prune(now);
        _rows[(row.UserId, id)] = (row, now + Keep);

        var over = _rows.Count - MaxEntries;
        if (over > 0)
        {
            foreach (var (key, _) in _rows.OrderBy(r => r.Value.Until).Take(over))
            {
                _rows.TryRemove(key, out _);
            }
        }
    }

    /// <summary>Hands the row back once; null when this user never dismissed it, took it back or was too late.</summary>
    public UserNotification? Take(int userId, int id)
    {
        Prune(time.GetUtcNow());
        return _rows.TryRemove((userId, id), out var entry) ? entry.Row : null;
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (key, entry) in _rows)
        {
            if (entry.Until <= now)
            {
                _rows.TryRemove(key, out _);
            }
        }
    }
}
