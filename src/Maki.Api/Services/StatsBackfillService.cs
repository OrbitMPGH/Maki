using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

// One-time startup backfill of SeriesAdded and daily ChapterDownloaded events.
public class StatsBackfillService(MakiDbContext db, ILogger<StatsBackfillService> logger)
{
    public const string MarkerKey = "stats.backfillDone";

    public async Task RunOnceAsync(CancellationToken ct = default)
    {
        if (await db.AppConfig.AnyAsync(c => c.Key == MarkerKey, ct)) return;

        var seriesRows = await db.Series.AsNoTracking()
            .Select(s => new { s.Id, s.Title, s.Added, s.MangaBakaId, s.MangaDexUuid, s.AniListId, s.MalId })
            .ToListAsync(ct);
        var keys = seriesRows.ToDictionary(s => s.Id, s => SeriesIdentity.For(new Series
        {
            Title = s.Title, MangaBakaId = s.MangaBakaId, MangaDexUuid = s.MangaDexUuid,
            AniListId = s.AniListId, MalId = s.MalId
        }));

        foreach (var s in seriesRows)
            db.StatsEvents.Add(new StatsEvent
            {
                Type = StatsEventType.SeriesAdded, Timestamp = s.Added,
                SeriesId = s.Id, SeriesKey = keys[s.Id], SeriesTitle = s.Title
            });

        var titles = seriesRows.ToDictionary(s => s.Id, s => s.Title);
        var fileRows = await db.ChapterFiles.AsNoTracking().Select(f => new { f.SeriesId, f.DateAdded }).ToListAsync(ct);
        foreach (var group in fileRows.GroupBy(f => new { f.SeriesId, f.DateAdded.Date }))
            db.StatsEvents.Add(new StatsEvent
            {
                Type = StatsEventType.ChapterDownloaded, Timestamp = group.Key.Date,
                SeriesId = group.Key.SeriesId, SeriesKey = keys.GetValueOrDefault(group.Key.SeriesId),
                SeriesTitle = titles.GetValueOrDefault(group.Key.SeriesId, ""), Value = group.Count()
            });

        db.AppConfig.Add(new AppConfigEntry { Key = MarkerKey, Value = DateTime.UtcNow.ToString("O") });
        await db.SaveChangesAsync(ct);
        logger.LogInformation(
            "Stats backfill complete: {Series} series-added event(s) and {Files} chapter file(s) seeded as daily download events",
            seriesRows.Count, fileRows.Count);
    }
}
