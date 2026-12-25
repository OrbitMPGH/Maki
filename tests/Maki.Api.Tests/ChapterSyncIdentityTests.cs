using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// A MangaDex mapping that arrives after a series' first read fills <see cref="Series.MangaDexUuid"/>,
/// which on a series with no MangaBaka id becomes its stats key. The history has to move with it.
/// </summary>
public class ChapterSyncIdentityTests : IDisposable
{
    private const string DexUuid = "a1c7c817-4e59-43b7-9365-09675a149a6f";

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private Task Sync(int seriesId)
    {
        var source = new FakeSource
        {
            Name = "mangadex",
            OnListChapters = id => [new SourceChapter("mangadex", id, "c1", "1", 1m, null, "Chapter 1", "en", null)]
        };
        return new ChapterSyncService(
            _db.NewContext(), new SourceRegistry([source]),
            new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
            Sources.AllEnabled, new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
            new FakeAppSettings(), NullLogger<ChapterSyncService>.Instance).SyncSeriesAsync(seriesId);
    }

    private int SeedEvent(int seriesId, string key)
    {
        using var db = _db.NewContext();
        var stats = new StatsEvent
        {
            Type = StatsEventType.ChaptersRead, SeriesId = seriesId, SeriesKey = key, SeriesTitle = "Ippo",
            Timestamp = DateTime.UtcNow
        };
        db.StatsEvents.Add(stats);
        db.SaveChanges();
        return (int)stats.Id;
    }

    [Fact]
    public async Task A_late_mangadex_mapping_moves_the_stats_history_to_the_new_key()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: s => s.MalId = 5,
            mappings: new SourceMapping { SourceName = "mangadex", SourceSeriesId = DexUuid });
        var eventId = SeedEvent(seriesId, "mal:5");

        await Sync(seriesId);

        using var db = _db.NewContext();
        Assert.Equal(DexUuid, db.Series.Single(s => s.Id == seriesId).MangaDexUuid);
        Assert.Equal($"md:{DexUuid}", db.StatsEvents.IgnoreQueryFilters().Single(e => e.Id == eventId).SeriesKey);
    }

    [Fact]
    public async Task A_series_keyed_by_mangabaka_keeps_its_key()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", configure: s => s.MangaBakaId = 7,
            mappings: new SourceMapping { SourceName = "mangadex", SourceSeriesId = DexUuid });
        var eventId = SeedEvent(seriesId, "mb:7");

        await Sync(seriesId);

        using var db = _db.NewContext();
        Assert.Equal("mb:7", db.StatsEvents.IgnoreQueryFilters().Single(e => e.Id == eventId).SeriesKey);
    }
}
