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
    /// each. Then <paramref name="Volume"/> is set, and only reads in it count toward the end.
    /// </summary>
    public readonly record struct End(decimal? Number, int? Volume)
    {
        public bool ClosedBy(SeriesStatus? status, Chapter chapter) =>
            chapter.Number is { } number && (Volume is null || Volume == chapter.Volume) && Closes(status, (double)number, Number);
    }

    public static async Task<End> EndAsync(MakiDbContext db, int seriesId, CancellationToken ct)
    {
        var volume = await LastVolumeAsync(db, seriesId, ct);
        var number = await db.Chapters
            .Where(c => c.SeriesId == seriesId && c.Number != null && (volume == null || c.Volume == volume))
            .OrderByDescending(c => c.Number)
            .Select(c => c.Number)
            .FirstOrDefaultAsync(ct);
        return new End(number, volume);
    }

    /// <summary>Whether the chapter numbers of a series start over in each volume or season.</summary>
    public static async Task<bool> NumbersRestartAsync(MakiDbContext db, int seriesId, CancellationToken ct) =>
        VolumeNumbering.Restarts((await db.Chapters.IgnoreQueryFilters()
                .Where(c => c.SeriesId == seriesId && c.Number == 1 && c.Volume != null)
                .Select(c => new { c.Number, c.Volume, c.Language })
                .ToListAsync(ct))
            .Select(c => (c.Number, c.Volume, c.Language)));

    private static async Task<int?> LastVolumeAsync(MakiDbContext db, int seriesId, CancellationToken ct) =>
        await NumbersRestartAsync(db, seriesId, ct)
            ? await db.Chapters.Where(c => c.SeriesId == seriesId && c.Number != null).MaxAsync(c => c.Volume, ct)
            : null;
}
