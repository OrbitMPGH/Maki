using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public class StatsEventService(MakiDbContext db)
{
    private static long _visibilityVersion;
    internal static long VisibilityVersion => Interlocked.Read(ref _visibilityVersion);
    internal static void InvalidateVisibility() => Interlocked.Increment(ref _visibilityVersion);

    public async Task StageAsync(StatsEventType type, int? seriesId, string seriesTitle, int value = 1,
        int? kavitaSeriesId = null, string? payloadJson = null, string? seriesKey = null,
        bool hiddenAfterRemoval = false, CancellationToken ct = default)
    {
        if (seriesId is int sid && seriesKey is null)
        {
            var row = await db.Series.AsNoTracking().IgnoreQueryFilters()
                .Where(s => s.Id == sid)
                .Select(s => new { s.Title, s.MangaBakaId, s.MangaDexUuid, s.AniListId, s.MalId })
                .FirstOrDefaultAsync(ct);
            if (row is not null)
                seriesKey = SeriesIdentity.For(new Series
                {
                    Title = row.Title, MangaBakaId = row.MangaBakaId, MangaDexUuid = row.MangaDexUuid,
                    AniListId = row.AniListId, MalId = row.MalId
                });
        }

        seriesKey ??= SeriesIdentity.ForTitle(seriesTitle);
        db.StatsEvents.Add(new StatsEvent
        {
            Type = type, Timestamp = DateTime.UtcNow, SeriesId = seriesId,
            HiddenAfterRemoval = hiddenAfterRemoval, KavitaSeriesId = kavitaSeriesId,
            SeriesKey = seriesKey, SeriesTitle = seriesTitle, Value = value, PayloadJson = payloadJson
        });
    }

    public async Task RecordAsync(StatsEventType type, int? seriesId, string seriesTitle, int value = 1,
        int? kavitaSeriesId = null, string? payloadJson = null, string? seriesKey = null,
        bool hiddenAfterRemoval = false, CancellationToken ct = default)
    {
        await StageAsync(type, seriesId, seriesTitle, value, kavitaSeriesId, payloadJson, seriesKey, hiddenAfterRemoval, ct);
        await db.SaveChangesAsync(ct);
    }
}
