using Maki.Core.Entities;
using Maki.Core.Parsing;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// When a read mark reaches the end of a series. Shared by the progress writer, which sets
/// <c>ReadingState.Finished</c>, and the reader manifest, which tells the end screen ahead of the
/// write that finishing this chapter will do it.
/// </summary>
public static class SeriesFinishRule
{
    public static bool Closes(SeriesStatus? status, double mark, decimal? highestNumber) =>
        status == SeriesStatus.Completed && mark > 0 &&
        highestNumber is { } highest && highest > 0 && Math.Floor(mark) >= Math.Floor((double)highest);

    /// <summary>
    /// The last chapter of a series: the highest number, or that of the last volume when the numbers start over in
    /// each. Then <paramref name="PerVolume"/> is set, and only reads in <paramref name="Volume"/> count toward the
    /// end; null there means the chapters listed without a volume, when they go on past the last one.
    /// </summary>
    public readonly record struct End(decimal? Number, bool PerVolume, int? Volume)
    {
        public bool ClosedBy(SeriesStatus? status, Chapter chapter) =>
            chapter.Number is { } number && (!PerVolume || Volume == chapter.Volume) && Closes(status, (double)number, Number);
    }

    public static async Task<End> EndAsync(MakiDbContext db, int seriesId, CancellationToken ct)
    {
        var numbered = db.Chapters.Where(c => c.SeriesId == seriesId && c.Number != null);
        if (!await NumbersRestartAsync(db, seriesId, ct))
        {
            return new End(await HighestAsync(numbered), false, null);
        }

        var volume = await numbered.MaxAsync(c => c.Volume, ct);
        var inLast = await HighestAsync(numbered.Where(c => c.Volume == volume));
        var unplaced = await HighestAsync(numbered.Where(c => c.Volume == null));
        return unplaced > inLast ? new End(unplaced, true, null) : new End(inLast, true, volume);

        Task<decimal?> HighestAsync(IQueryable<Chapter> chapters) =>
            chapters.OrderByDescending(c => c.Number).Select(c => c.Number).FirstOrDefaultAsync(ct);
    }

    /// <summary>Whether the chapter numbers of a series start over in each volume or season.</summary>
    public static async Task<bool> NumbersRestartAsync(MakiDbContext db, int seriesId, CancellationToken ct) =>
        (await RestartingAsync(db, [seriesId], ct)).Count > 0;

    /// <summary>The series among <paramref name="seriesIds"/> whose chapter numbers start over in each volume or season.</summary>
    public static async Task<HashSet<int>> RestartingAsync(
        MakiDbContext db, IReadOnlyCollection<int> seriesIds, CancellationToken ct) =>
        (await db.Chapters.IgnoreQueryFilters().AsNoTracking()
            .Where(c => EF.Parameter(seriesIds).Contains(c.SeriesId) && c.Number == 1 && c.Volume != null)
            .Select(c => new { c.SeriesId, c.Number, c.Volume, c.Language })
            .ToListAsync(ct))
        .GroupBy(c => c.SeriesId)
        .Where(g => VolumeNumbering.Restarts(g.Select(c => (c.Number, c.Volume, c.Language))))
        .Select(g => g.Key)
        .ToHashSet();
}
