using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// The one definition of "a chapter this user has read": a completed <see cref="ChapterProgress"/>
/// row, whatever the chapter's file state. Asking for a file or a <see cref="Chapter.FileRemovedAt"/>
/// stamp lost reads whenever the stamp was cleared (turning Wanted back on does that), and left out
/// chapters marked read or imported without a file while their rows still said Read. A read chapter
/// is never "switched off" for the progress total (<see cref="LibraryListRows.ChapterTalliesAsync"/>),
/// so read cannot pass it.
/// <para>
/// Every read count the UI shows has to come from here. The series list, the series page and the
/// reader's own progress meter all render the same number for the same series, and three hand-written
/// copies of the condition drift the first time one of them changes — the failure that reads as a
/// series showing "0 read" on its own page while the grid draws a half-full ring. The rows are
/// already narrowed to the caller by the global query filter; <see cref="UserScopedQuery"/> only
/// repeats that narrowing so SQLite can use the UserId index.
/// </para>
/// <para>
/// Deliberately not derived from <c>ReadingState.MaxChapter</c>: that mark is forward-only and covers
/// every chapter numbered below it, so one stale Kavita read leaves a series permanently reporting
/// chapters read that were never opened.
/// </para>
/// <para>
/// The two methods below differ by more than which user they narrow to, and that difference is
/// load-bearing. <see cref="Read"/> is the <em>UI</em> count and includes chapters marked
/// <see cref="ChapterProgress.Watched"/>: the whole point of watching a run off is that it stops
/// showing as left to read. <see cref="ReadFor"/> is the <em>progression</em> count and excludes
/// them, because a season ticked off from the anime must not hand out "fully read" achievements.
/// Anything new that counts reads has to pick a side on purpose.
/// </para>
/// </summary>
public static class ReadCounts
{
    public static IQueryable<ChapterProgress> Read(MakiDbContext db) =>
        db.ChapterProgress.OwnedByScopeUser(db).Where(p => p.Completed && db.Chapters.Any(c => c.Id == p.ChapterId));

    /// <summary>
    /// The progression count for a <em>named</em> user, bypassing the global filter: no watched
    /// chapters, and only chapters the user had a file for (downloaded or removed on purpose), since
    /// achievements, taste and Hooked weigh what was actually read here. For the paths that
    /// have no ambient user to be narrowed to: an admin reading somebody else's stats, and background
    /// code with an unrestricted scope. The predicate is explicit precisely because the filter is off
    /// here — dropping it would return every user's rows rather than none.
    /// </summary>
    public static IQueryable<ChapterProgress> ReadFor(MakiDbContext db, int userId) =>
        db.ChapterProgress.IgnoreQueryFilters().Where(p => p.UserId == userId && p.Completed &&
            !p.Watched &&
            db.Chapters.IgnoreQueryFilters().Any(c => c.Id == p.ChapterId &&
                (c.ChapterFileId != null || c.FileRemovedAt != null)));

    /// <summary>
    /// <see cref="Read"/> for a named user, watched chapters included: the position count, for
    /// background code deciding whether a reader got to the end of a series.
    /// </summary>
    public static IQueryable<ChapterProgress> SeenFor(MakiDbContext db, int userId) =>
        db.ChapterProgress.IgnoreQueryFilters().Where(p => p.UserId == userId && p.Completed);

    /// <summary>
    /// The rows that say somebody read something: a finished chapter or a page past the first. Marking
    /// unread and ticking off as watched write a row too, with the time of the click, so a list of what
    /// was read last has to leave them out before it takes the newest rows.
    /// </summary>
    public static IQueryable<ChapterProgress> WhereReading(this IQueryable<ChapterProgress> progress) =>
        progress.Where(p => !p.Watched && (p.Completed || (p.UnreadAt == null && p.PageIndex > 0)));
}
