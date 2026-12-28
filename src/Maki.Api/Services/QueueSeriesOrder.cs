using System.Collections.Concurrent;
using System.Data;
using System.Text.Json;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>Which rows of the queue run, wait or have stopped, as Activity groups them.</summary>
public static class QueueStages
{
    /// <summary>Being worked on right now, by a worker or by the download client.</summary>
    public static readonly QueueStatus[] Running =
        [QueueStatus.FetchingPages, QueueStatus.Downloading, QueueStatus.Validating, QueueStatus.Packaging, QueueStatus.Importing];

    /// <summary>Nothing has started on them yet.</summary>
    public static readonly QueueStatus[] Waiting =
        [QueueStatus.Queued, QueueStatus.Resolving, QueueStatus.RateLimited, QueueStatus.Waiting];
}

/// <param name="Moved">How many rows went to the front.</param>
/// <param name="Undo">What <see cref="QueueSeriesOrder.UndoAsync"/> takes to put them back.</param>
/// <param name="Resumed">The series was paused on its own, and is not any more.</param>
public sealed record QueueNextResult(int Moved, Guid Undo, bool Resumed);

/// <param name="Restored">How many rows went back to their place.</param>
/// <param name="Paused">The series was paused before, and is again.</param>
public sealed record QueueNextUndone(int Restored, bool Paused);

/// <summary>
/// Moves a whole series in the download queue: to the front ("Download next"), back again, or past its
/// neighbour. Each is one write transaction, so a worker claims a row either before the move or after it, never
/// in between.
/// <para>
/// Download next only writes the moved rows, below the lowest <see cref="DownloadQueueItem.SortOrder"/> and in
/// the High class, as <see cref="ReadingAwareQueueBump"/> does. Everyone else keeps their numbers, so putting the
/// old ones back is putting the old order back, whatever started or arrived since. Moving past a neighbour
/// numbers the whole queue again; the old places waiting for an Undo are numbered along with it.
/// </para>
/// <para>
/// What Undo needs and which series was asked for are kept in memory. After a restart the order stays, without
/// its Undo and without the Next mark.
/// </para>
/// </summary>
public sealed class QueueSeriesOrder(IServiceScopeFactory scopeFactory, DownloadQueueService queue, DownloadPauseService pauses, TimeProvider time)
{
    /// <summary>The Undo toast stops its clock in a tab left in the background, so it can be up for hours.</summary>
    internal static readonly TimeSpan Keep = TimeSpan.FromDays(1);

    private const int MaxUndos = 50;

    private readonly record struct Place(QueuePriority Priority, int SortOrder, DateTime QueuedAt);

    private sealed record Undo(int SeriesId, DateTime At, Dictionary<int, Place> Places, DownloadPauseEntry? Pause);

    private sealed record Row(int Id, int SeriesId, QueueStatus Status, AcquisitionProtocol Protocol, Place Place);

    /// <summary>One line of the order being renumbered: a row, or the place an Undo remembers for one.</summary>
    private sealed record Slot(int Id, Undo? For, Place Place);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, Undo> _undos = [];

    /// <summary>Series asked for with Download next, and when. See <see cref="NextSeriesAsync"/>.</summary>
    private readonly ConcurrentDictionary<int, DateTime> _asked = new();

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Puts every waiting row of the series ahead of everything that waits, in the order they had, and lifts the
    /// series' own pause. Null when nothing of it waits.
    /// </summary>
    public async Task<QueueNextResult?> NextAsync(int seriesId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var before = await WriteAsync(async db =>
            {
                var rows = await Movable(db.DownloadQueue.Where(q => q.SeriesId == seriesId))
                    .Select(q => new { q.Id, q.Priority, q.SortOrder, q.QueuedAt })
                    .ToListAsync(ct);
                var ordered = rows
                    .Select(r => (r.Id, Place: new Place(r.Priority, r.SortOrder, r.QueuedAt)))
                    .OrderBy(r => r.Place, PlaceOrder)
                    .ThenBy(r => r.Id)
                    .ToList();
                if (ordered.Count == 0)
                {
                    return ordered;
                }

                var floor = await db.DownloadQueue
                    .Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled)
                    .MinAsync(q => (int?)q.SortOrder, ct) ?? 0;
                await PlaceAsync(db, ordered.Select((r, i) => (r.Id, QueuePriority.High, floor - ordered.Count + i)), ct);
                return ordered;
            }, ct);
            if (before.Count == 0)
            {
                return null;
            }

            // The rows are at the front whatever happens from here on, so nothing below may leave half of it done.
            var now = Now;
            var paused = (await pauses.ActiveAsync(CancellationToken.None)).PausedSeries.GetValueOrDefault(seriesId);
            if (paused is not null)
            {
                await pauses.ResumeSeriesAsync(seriesId, CancellationToken.None);
            }

            Prune(now);
            while (_undos.Count >= MaxUndos)
            {
                _undos.Remove(_undos.MinBy(u => u.Value.At).Key);
            }

            var token = Guid.NewGuid();
            _undos[token] = new Undo(seriesId, now, before.ToDictionary(r => r.Id, r => r.Place), paused);
            _asked[seriesId] = now;
            return new QueueNextResult(before.Count, token, paused is not null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The series an Undo is for, or null when there is nothing left to undo.</summary>
    public async Task<int?> UndoSeriesAsync(Guid token, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Prune(Now);
            return _undos.TryGetValue(token, out var undo) ? undo.SeriesId : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Gives the rows that still wait the place and class they had before <see cref="NextAsync"/>, and pauses the
    /// series again when it was. A row that has started or gone is left alone. Null when there is nothing left to undo.
    /// </summary>
    public async Task<QueueNextUndone?> UndoAsync(Guid token, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Prune(Now);
            if (!_undos.TryGetValue(token, out var undo))
            {
                return null;
            }

            var restored = await WriteAsync(async db =>
            {
                var waiting = await Movable(db.DownloadQueue.Where(q => q.SeriesId == undo.SeriesId))
                    .Select(q => q.Id)
                    .ToListAsync(ct);
                var back = waiting.Where(undo.Places.ContainsKey).ToList();
                await PlaceAsync(db, back.Select(id => (id, undo.Places[id].Priority, undo.Places[id].SortOrder)), ct);
                return back.Count;
            }, ct);

            // Asked for again since: undoing the first also takes back what the later ones would restore.
            foreach (var (other, later) in _undos.ToList())
            {
                if (later.SeriesId == undo.SeriesId && later.At >= undo.At)
                {
                    _undos.Remove(other);
                }
            }

            _asked.TryRemove(undo.SeriesId, out _);
            var pause = undo.Pause is { } entry && (entry.Until is null || entry.Until > Now) &&
                        !(await pauses.ActiveAsync(CancellationToken.None)).PausedSeries.ContainsKey(undo.SeriesId)
                ? entry
                : null;
            if (pause is not null)
            {
                await pauses.PauseSeriesAsync(undo.SeriesId, pause.Until, CancellationToken.None);
            }

            return new QueueNextUndone(restored, pause is not null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Puts a series' leading row, with those of its own that follow without another series in between, straight
    /// before another series' leading row, in that row's class. The rows are the ones the list placed both by
    /// (<see cref="QueueSeriesList.Placed"/>); one that no longer waits leaves its series' first that does.
    /// False when either has nothing waiting.
    /// </summary>
    public async Task<bool> MoveBeforeAsync(QueueSeriesList.Placed moved, QueueSeriesList.Placed before, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Prune(Now);
            var remembered = new List<(Undo Undo, int Id, Place Place)>();
            var done = await WriteAsync(async db =>
            {
                var rows = (await db.DownloadQueue.AsNoTracking()
                        .Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled)
                        .Select(q => new { q.Id, q.SeriesId, q.Status, q.Protocol, q.Priority, q.SortOrder, q.QueuedAt })
                        .ToListAsync(ct))
                    .Select(q => new Row(q.Id, q.SeriesId, q.Status, q.Protocol, new Place(q.Priority, q.SortOrder, q.QueuedAt)))
                    .OrderBy(r => r.Place, PlaceOrder)
                    .ThenBy(r => r.Id)
                    .ToList();
                var waiting = rows.Where(IsMovable).ToList();
                if (Lead(waiting, before) is not { } target || Lead(waiting, moved) is not { } lead)
                {
                    return false;
                }

                var moving = waiting.SkipWhile(r => r != lead).TakeWhile(r => r.SeriesId == moved.SeriesId).Select(r => r.Id).ToHashSet();
                var slots = rows.Select(r => new Slot(r.Id, null, r.Place))
                    .Concat(_undos.Values.SelectMany(u => u.Places.Select(p => new Slot(p.Key, u, p.Value))))
                    .OrderBy(s => s.Place, PlaceOrder)
                    .ThenBy(s => s.Id)
                    .ToList();
                var run = slots.Where(s => s.For is null && moving.Contains(s.Id)).ToList();
                slots.RemoveAll(s => s.For is null && moving.Contains(s.Id));
                slots.InsertRange(
                    slots.FindIndex(s => s.For is null && s.Id == target.Id),
                    run.Select(s => s with { Place = s.Place with { Priority = target.Place.Priority } }));

                var current = rows.ToDictionary(r => r.Id, r => r.Place);
                var changed = new List<(int, QueuePriority, int)>();
                for (var i = 0; i < slots.Count; i++)
                {
                    var (id, undo, place) = slots[i];
                    if (undo is not null)
                    {
                        remembered.Add((undo, id, place with { SortOrder = i }));
                    }
                    else if (current[id].SortOrder != i || current[id].Priority != place.Priority)
                    {
                        changed.Add((id, place.Priority, i));
                    }
                }

                await PlaceAsync(db, changed, ct);
                return true;
            }, ct);

            // Only once the new numbers are saved: a move that failed leaves the queue, and so its Undos, as they were.
            foreach (var (undo, id, place) in remembered)
            {
                undo.Places[id] = place;
            }

            return done;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Drops every Undo, for a caller that numbered the queue again by itself: the remembered places mean nothing
    /// in the new numbers.
    /// </summary>
    public async Task ForgetAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _undos.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The one series that says Next: asked for with Download next, none of its rows started since, and the owner
    /// of the row a free worker would take first. Checked against the queue each time rather than remembered, so
    /// the mark goes while a reader's next chapters (<see cref="ReadingAwareQueueBump"/>) or a later Download next
    /// lead, or while its source waits out a rate limit, and it is back once the series leads again.
    /// </summary>
    public async Task<int?> NextSeriesAsync(CancellationToken ct = default)
    {
        if (_asked.IsEmpty || await FirstClaimableAsync(ct) is not { } first || !_asked.TryGetValue(first.SeriesId, out var at))
        {
            return null;
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        if (await db.DownloadQueue.AnyAsync(q => q.SeriesId == first.SeriesId && q.StartedAt >= at, ct))
        {
            _asked.TryRemove(new KeyValuePair<int, DateTime>(first.SeriesId, at));
            return null;
        }

        return first.SeriesId;
    }

    private async Task<(int Id, int SeriesId)?> FirstClaimableAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        // A row still looking for its source counts: it holds its place and is claimed there a moment later.
        var row = await (await queue.ClaimableAsync(db, ct, withResolving: true))
            .OrderBy(q => q.Priority)
            .ThenBy(q => q.SortOrder)
            .ThenBy(q => q.QueuedAt)
            .Select(q => new { q.Id, q.SeriesId })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : (row.Id, row.SeriesId);
    }

    private static Row? Lead(List<Row> waiting, QueueSeriesList.Placed series) =>
        waiting.FirstOrDefault(r => r.Id == series.LeadId) ?? waiting.FirstOrDefault(r => r.SeriesId == series.SeriesId);

    private static bool IsMovable(Row row) => row.Protocol != AcquisitionProtocol.Torrent && QueueStages.Waiting.Contains(row.Status);

    /// <summary>Waiting rows Maki itself starts. A torrent's turn is up to the download client.</summary>
    private static IQueryable<DownloadQueueItem> Movable(IQueryable<DownloadQueueItem> rows) =>
        rows.Where(q => q.Protocol != AcquisitionProtocol.Torrent &&
                        (q.Status == QueueStatus.Queued || q.Status == QueueStatus.Resolving ||
                         q.Status == QueueStatus.RateLimited || q.Status == QueueStatus.Waiting));

    private static readonly Comparer<Place> PlaceOrder = Comparer<Place>.Create((a, b) =>
        a.Priority != b.Priority ? a.Priority.CompareTo(b.Priority)
        : a.SortOrder != b.SortOrder ? a.SortOrder.CompareTo(b.SortOrder)
        : a.QueuedAt.CompareTo(b.QueuedAt));

    /// <summary>One statement however many rows there are, so the write lock is held for as short as it can be.</summary>
    private static async Task PlaceAsync(
        MakiDbContext db, IEnumerable<(int Id, QueuePriority Priority, int SortOrder)> places, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(places.Select(p => new[] { p.Id, (int)p.Priority, p.SortOrder }));
        await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE "DownloadQueue" SET "Priority" = p.priority, "SortOrder" = p.place
             FROM (SELECT json_extract(value, '$[0]') AS id, json_extract(value, '$[1]') AS priority, json_extract(value, '$[2]') AS place
                   FROM json_each({json})) AS p
             WHERE "DownloadQueue"."Id" = p.id
             """, ct);
    }

    /// <summary>Runs <paramref name="work"/> under SQLite's write lock from its first read, so no claim lands in between.</summary>
    private async Task<T> WriteAsync<T>(Func<MakiDbContext, Task<T>> work, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var result = await work(db);
        await transaction.CommitAsync(ct);
        return result;
    }

    private void Prune(DateTime now)
    {
        foreach (var (token, undo) in _undos.ToList())
        {
            if (undo.At + Keep <= now)
            {
                _undos.Remove(token);
            }
        }
    }
}
