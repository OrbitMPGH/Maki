using Maki.Core.Entities;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// One reader going through a series again: from <see cref="UserSeriesState.RereadStartedAt"/> until no
/// chapter on disk is left unread since then. Read marks stay as they are, so everything that asks
/// whether a chapter is read keeps its answer. Only what offers the next chapter asks here.
/// </summary>
public static class RereadPass
{
    /// <summary>When the caller started reading <paramref name="seriesId"/> again, or null when no pass runs.</summary>
    public static Task<DateTime?> StartAsync(MakiDbContext db, int seriesId, CancellationToken ct) =>
        db.UserSeriesStates.AsNoTracking().OwnedByScopeUser(db)
            .Where(s => s.SeriesId == seriesId)
            .Select(s => s.RereadStartedAt)
            .FirstOrDefaultAsync(ct);

    /// <summary>The caller's running passes by series, of all series or of <paramref name="seriesIds"/>.</summary>
    public static Task<Dictionary<int, DateTime>> StartsAsync(
        MakiDbContext db, CancellationToken ct, IReadOnlyCollection<int>? seriesIds = null) =>
        db.UserSeriesStates.AsNoTracking().OwnedByScopeUser(db)
            .Where(s => s.RereadStartedAt != null && (seriesIds == null || seriesIds.Contains(s.SeriesId)))
            .ToDictionaryAsync(s => s.SeriesId, s => s.RereadStartedAt!.Value, ct);

    /// <summary>Whether a finished chapter was finished in the pass that began at <paramref name="start"/>. Without a pass every finish counts.</summary>
    public static bool Counts(DateTime? completedAt, DateTime? start) => start is null || completedAt > start;

    /// <summary>
    /// Whether a chapter finished before the pass was opened again in it and left partway. Its row still
    /// says finished, which is why its position needs asking for.
    /// </summary>
    public static bool IsPartRead(
        bool completed, DateTime? completedAt, int pageIndex, int pageCount, DateTime updatedAt, DateTime? start) =>
        completed && start is not null && !Counts(completedAt, start) && updatedAt > start &&
        pageIndex > 0 && pageIndex < pageCount - 1;

    public static bool IsPartRead(ChapterProgress row, DateTime? start) =>
        IsPartRead(row.Completed, row.CompletedAt, row.PageIndex, row.PageCount, row.UpdatedAt, start);

    /// <summary>Ends the caller's pass once nothing on disk is left to read in it.</summary>
    public static async Task EndIfReadAsync(MakiDbContext db, int seriesId, DateTime start, CancellationToken ct)
    {
        if (await new ContinueReadingService(db).NextForAsync(seriesId, ct, followPass: true) is not null)
        {
            return;
        }

        await db.UserSeriesStates.OwnedByScopeUser(db)
            .Where(s => s.SeriesId == seriesId && s.RereadStartedAt == start)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RereadStartedAt, (DateTime?)null), ct);
    }
}
