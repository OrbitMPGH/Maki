using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Moves every reader's place in a volume file when its chapters are cut somewhere else: a position,
/// bookmark or note stays on the page it was made on, under the chapter that page now belongs to.
/// <para>
/// Before a volume was marked each of its chapters opened the whole file, so a page reached "in chapter
/// 11" can lie in chapter 14. The chapters from 11 on that were read past on the way there are marked read
/// the way <see cref="ChapterFromFilesService.RetireVolumeEntriesAsync"/> does it: as a bulk mark, since the
/// reading was already counted. Only an unfinished place says that. A finished chapter says nothing about
/// the others: finishing the whole file ticked them off at the time.
/// </para>
/// <para>
/// A position saved on another copy (its <see cref="ChapterProgress.PageCount"/> is not the chapter's own
/// now) names no page of this one, so it stays in its chapter, and that reader's bookmarks and notes there
/// with it.
/// </para>
/// </summary>
public static class ChapterMarksRemap
{
    /// <param name="Start">First page in the file.</param>
    /// <param name="Count">Pages from there.</param>
    public readonly record struct Range(int Start, int Count)
    {
        public int End => Start + Count;
        public bool Holds(int page) => page >= Start && page < End;
    }

    /// <param name="chapters">Every chapter on the file, with the pages it had and the pages it gets.</param>
    /// <returns>Per reader, the highest chapter number newly marked read.</returns>
    /// <remarks>Tracked changes only: the caller saves them inside <see cref="MakiDbContext.MovingReads"/>.</remarks>
    public static async Task<Dictionary<int, decimal>> MoveAsync(
        MakiDbContext db, IReadOnlyList<(Chapter Chapter, Range Before, Range After)> chapters, CancellationToken ct)
    {
        var highest = new Dictionary<int, decimal>();
        if (chapters.All(c => c.Before == c.After))
        {
            return highest;
        }

        var byId = chapters.ToDictionary(c => c.Chapter.Id);
        var ids = byId.Keys.ToList();

        // Its own chapter while that still holds the page, else the one with the fewest pages around it: a
        // chapter without a mark opens the whole file and would claim everything.
        int HolderOf(int page, int own) => byId[own].After.Holds(page)
            ? own
            : chapters.Where(c => c.After.Holds(page))
                .OrderByDescending(c => c.Chapter.Language == byId[own].Chapter.Language)
                .ThenBy(c => c.After.Count)
                .Select(c => (int?)c.Chapter.Id)
                .FirstOrDefault() ?? own;

        var progress = await db.ChapterProgress.IgnoreQueryFilters()
            .Where(p => ids.Contains(p.ChapterId)).ToListAsync(ct);
        var fromAnotherCopy = progress.Where(p => p.PageCount > 0 && p.PageCount != byId[p.ChapterId].Before.Count)
            .Select(p => (p.UserId, p.ChapterId)).ToHashSet();
        var filePages = chapters.Max(c => Math.Max(c.Before.End, c.After.End));

        (int ChapterId, int Page) Place(int? userId, int own, int page)
        {
            var (_, before, after) = byId[own];
            if (userId is { } reader && fromAnotherCopy.Contains((reader, own)))
            {
                return (own, Math.Clamp(page, 0, after.Count - 1));
            }

            var absolute = before.Start + Math.Clamp(page, 0, before.Count - 1);
            var holder = HolderOf(absolute, own);
            return holder == own && !after.Holds(absolute)
                ? (own, Math.Clamp(absolute - after.Start, 0, after.Count - 1))
                : (holder, absolute - byId[holder].After.Start);
        }

        var bookmarks = await db.ReaderBookmarks.IgnoreQueryFilters()
            .Where(b => ids.Contains(b.ChapterId)).OrderBy(b => b.Id).ToListAsync(ct);
        var notes = await db.ChapterNotes.IgnoreQueryFilters()
            .Where(n => ids.Contains(n.ChapterId) && n.PageIndex != null).ToListAsync(ct);
        foreach (var note in notes)
        {
            (note.ChapterId, note.PageIndex) = Place(note.AuthorId, note.ChapterId, note.PageIndex!.Value);
        }

        // Replies name no page and are listed with their root.
        var roots = notes.ToDictionary(n => n.Id, n => n.ChapterId);
        foreach (var reply in await db.ChapterNotes.IgnoreQueryFilters()
                     .Where(n => ids.Contains(n.ChapterId) && n.ParentId != null).ToListAsync(ct))
        {
            reply.ChapterId = roots.GetValueOrDefault(reply.ParentId!.Value, reply.ChapterId);
        }

        // Unique per reader, chapter and page, and one can land where another still is until the save:
        // the moved ones are written as new rows after the old ones are gone.
        var moved = bookmarks.Select(b => (Row: b, To: Place(b.UserId, b.ChapterId, b.PageIndex))).ToList();
        var kept = moved.Where(m => m.To == (m.Row.ChapterId, m.Row.PageIndex))
            .Select(m => (m.Row.UserId, m.To)).ToHashSet();
        var changed = moved.Where(m => m.To != (m.Row.ChapterId, m.Row.PageIndex)).ToList();
        if (changed.Count > 0)
        {
            db.ReaderBookmarks.RemoveRange(changed.Select(m => m.Row));
            await db.SaveChangesAsync(ct);
            foreach (var (row, to) in changed.Where(m => kept.Add((m.Row.UserId, m.To))))
            {
                db.ReaderBookmarks.Add(new ReaderBookmark
                {
                    UserId = row.UserId, SeriesId = row.SeriesId, ChapterId = to.ChapterId, PageIndex = to.Page,
                    CreatedAt = row.CreatedAt
                });
            }
        }

        foreach (var reader in progress.GroupBy(p => p.UserId))
        {
            var rows = reader.ToDictionary(p => p.ChapterId);
            var positions = new List<(ChapterProgress Row, int Page, double Offset)>();
            var passed = new Dictionary<int, ChapterProgress>();
            foreach (var row in reader)
            {
                var (chapter, before, after) = byId[row.ChapterId];
                // No page is known for a read from outside Maki, and an unread mark has none to move.
                if (row.PageCount == 0 || before == after || (row.UnreadAt is not null && !row.Completed))
                {
                    continue;
                }

                if (row.PageCount != before.Count)
                {
                    row.PageIndex = row.Completed && row.PageIndex >= row.PageCount - 1
                        ? after.Count - 1
                        : Math.Clamp(row.PageIndex, 0, after.Count - 1);
                    row.PageCount = after.Count;
                    continue;
                }

                var page = before.Start + Math.Clamp(row.PageIndex, 0, before.Count - 1);
                var finished = row.Completed && row.PageIndex >= before.Count - 1;
                if (!row.Completed && (row.PageIndex > 0 || row.PageOffset > 0))
                {
                    positions.Add((row, page, row.PageOffset));
                }

                if (!row.Completed && before.Count == filePages)
                {
                    foreach (var other in chapters.Where(c => c.After.End <= page &&
                                 (c.Chapter.Id == row.ChapterId || c.Chapter.Number >= chapter.Number)))
                    {
                        if (!passed.TryGetValue(other.Chapter.Id, out var by) || by.UpdatedAt < row.UpdatedAt)
                        {
                            passed[other.Chapter.Id] = row;
                        }
                    }
                }

                row.PageIndex = finished ? after.Count - 1
                    : after.Holds(page) ? page - after.Start
                    : row.Completed ? after.Count - 1
                    : 0;
                row.PageOffset = !finished && after.Holds(page) ? row.PageOffset : 0;
                row.PageCount = after.Count;
            }

            foreach (var (chapterId, by) in passed)
            {
                if (rows.TryGetValue(chapterId, out var own) && (own.Completed || own.UnreadAt is not null))
                {
                    continue;
                }

                if (own is null)
                {
                    own = new ChapterProgress
                    {
                        UserId = reader.Key, SeriesId = by.SeriesId, ChapterId = chapterId, StartedAt = by.StartedAt,
                        UpdatedAt = by.UpdatedAt
                    };
                    db.ChapterProgress.Add(own);
                    rows[chapterId] = own;
                }

                (own.Completed, own.BulkMarked, own.CompletedAt) = (true, true, by.CompletedAt ?? by.UpdatedAt);
                (own.PageIndex, own.PageOffset, own.PageCount) = (byId[chapterId].After.Count - 1, 0, byId[chapterId].After.Count);
                if (byId[chapterId].Chapter.Number is { } number)
                {
                    highest[reader.Key] = Math.Max(highest.GetValueOrDefault(reader.Key), number);
                }
            }

            // The latest place wins where two land in one chapter.
            var taken = new HashSet<int>();
            foreach (var (row, page, offset) in positions.OrderByDescending(p => p.Row.UpdatedAt))
            {
                var holder = HolderOf(page, row.ChapterId);
                if (holder == row.ChapterId)
                {
                    taken.Add(holder);
                    continue;
                }

                var target = rows.GetValueOrDefault(holder);
                if (target is null)
                {
                    target = new ChapterProgress
                    {
                        UserId = reader.Key, SeriesId = row.SeriesId, ChapterId = holder, StartedAt = row.StartedAt
                    };
                    db.ChapterProgress.Add(target);
                    rows[holder] = target;
                    taken.Remove(holder);
                }
                else if (target.Completed || target.UnreadAt is not null || taken.Contains(holder) || target.UpdatedAt > row.UpdatedAt)
                {
                    target = null;
                }

                if (target is not null)
                {
                    (target.PageIndex, target.PageOffset, target.PageCount) =
                        (page - byId[holder].After.Start, offset, byId[holder].After.Count);
                    target.UpdatedAt = row.UpdatedAt;
                    taken.Add(holder);
                }

                // It never was in its own chapter, so an unfinished row there would only say "started",
                // unless a later place has just moved onto it.
                if (!row.Completed && !taken.Contains(row.ChapterId))
                {
                    // The time spent goes with the place, reported or not.
                    rows[holder].ReadSeconds += row.ReadSeconds;
                    rows[holder].ReportedSeconds += row.ReportedSeconds;
                    db.ChapterProgress.Remove(row);
                    rows.Remove(row.ChapterId);
                }
            }
        }

        return highest;
    }
}
