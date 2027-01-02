using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// How many chapters a named reader has left on disk per series, counted as
/// <see cref="ContinueReadingService"/> does for the signed-in one: downloaded, wanted, and not read in
/// another language either. Filters are off, because an admin may be looking at somebody else; the caller
/// names the series that reader can see.
/// </summary>
internal static class UnreadOnDisk
{
    /// <summary>Series with nothing left are absent.</summary>
    public static async Task<Dictionary<int, int>> CountAsync(
        MakiDbContext db, int userId, IReadOnlyCollection<int> seriesIds, CancellationToken ct)
    {
        if (seriesIds.Count == 0)
        {
            return [];
        }

        var seen = ReadCounts.SeenFor(db, userId);
        var restarting = await SeriesFinishRule.RestartingAsync(db, seriesIds, ct);
        var chapters = db.Chapters.AsNoTracking().IgnoreQueryFilters().Where(c => seriesIds.Contains(c.SeriesId));
        var unread = await chapters
            .Where(c => c.ChapterFileId != null && !seen.Any(p => p.ChapterId == c.Id) &&
                        (c.Wanted || c.Series!.MonitorNewItems == NewChapterMonitorMode.None ||
                         (c.Number == null && !c.IsOneShot && c.Volume != null)))
            .Select(c => new { c.SeriesId, c.Number, c.Volume, c.IsOneShot })
            .ToListAsync(ct);
        var read = (await chapters
                .Where(c => seen.Any(p => p.ChapterId == c.Id))
                .Select(c => new { c.SeriesId, c.Number, c.Volume, c.IsOneShot })
                .ToListAsync(ct))
            .Select(c => (c.SeriesId, Slot: ContinueReadingService.SlotOf(c.Number, c.Volume, c.IsOneShot, restarting.Contains(c.SeriesId))))
            .Where(c => c.Slot != null)
            .ToHashSet();

        return unread
            .Where(c => !read.Contains((c.SeriesId, ContinueReadingService.SlotOf(c.Number, c.Volume, c.IsOneShot, restarting.Contains(c.SeriesId)))))
            .GroupBy(c => c.SeriesId)
            .ToDictionary(g => g.Key, g => g.Count());
    }
}
