using System.Text.Json;
using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Indexers;
using Maki.Core.Sources;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>Activity's Undo after removing one chapter row: the row comes back as it was.</summary>
public class QueueRestoreTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly TestDb _db = new();
    private readonly DownloadQueueService _queue;
    private readonly DownloadBatchNotifier _batches;
    private readonly Clock _clock = new();
    private readonly RemovedQueueRows _removed;
    private readonly int _seriesId;
    private readonly int _mappingId;
    private int _chapterNumber;

    public QueueRestoreTests()
    {
        _queue = new DownloadQueueService(_db.ScopeFactory(), TimeProvider.System,
            Sources.Resolver(new SourceRegistry([new FakeSource { Name = "alpha" }])),
            NullLogger<DownloadQueueService>.Instance);
        _batches = new DownloadBatchNotifier(
            new RecordingNotifications(), new RecordingInbox(), new TestLocalizer(), new TestUserLocaleResolver(), TimeProvider.System,
            NullLogger<DownloadBatchNotifier>.Instance);
        _removed = new RemovedQueueRows(_clock);
        _seriesId = _db.SeedSeries(mappings:
            new SourceMapping { SourceName = "alpha", SourceSeriesId = "a", Url = "https://alpha.test", Priority = 1, Enabled = true });
        using var db = _db.NewContext();
        _mappingId = db.SourceMappings.Single(m => m.SeriesId == _seriesId).Id;
    }

    public void Dispose()
    {
        _batches.Dispose();
        _db.Dispose();
    }

    private QueueController Controller() => new(
        new TestLocalizer(), _db.NewContext(), _queue, _batches, null!, null!, null!, null!, null!,
        NullLogger<QueueController>.Instance, removedRows: _removed);

    private (int Id, int ChapterId) SeedScraper(QueueStatus status, int pagesDone = 0)
    {
        using var db = _db.NewContext();
        var chapter = new Chapter { SeriesId = _seriesId, Number = ++_chapterNumber, Language = "en" };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        var item = new DownloadQueueItem
        {
            SeriesId = _seriesId, ChapterId = chapter.Id, SourceMappingId = _mappingId, PreferredMappingId = _mappingId,
            SourceChapterId = "c" + chapter.Id, Protocol = AcquisitionProtocol.Scraper, Status = status, QueuedAt = T0,
            SortOrder = 7, Origin = DownloadOrigin.SmartDownload, Priority = QueuePriority.Low, QueuedByUserId = null,
            PagesTotal = 20, PagesDone = pagesDone,
        };
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return (item.Id, chapter.Id);
    }

    private List<DownloadQueueItem> RowsFor(int chapterId)
    {
        using var db = _db.NewContext();
        return db.DownloadQueue.Where(q => q.ChapterId == chapterId).ToList();
    }

    [Fact]
    public async Task A_removed_queued_row_comes_back_with_its_settings()
    {
        var (id, chapterId) = SeedScraper(QueueStatus.Queued);
        await Controller().Remove(id, CancellationToken.None);
        Assert.Empty(RowsFor(chapterId));

        Assert.IsType<NoContentResult>(await Controller().Restore(id, CancellationToken.None));

        var row = Assert.Single(RowsFor(chapterId));
        Assert.Equal(QueueStatus.Queued, row.Status);
        Assert.Equal(_mappingId, row.SourceMappingId);
        Assert.Equal(_mappingId, row.PreferredMappingId);
        Assert.Equal("c" + chapterId, row.SourceChapterId);
        Assert.Equal(DownloadOrigin.SmartDownload, row.Origin);
        Assert.Equal(QueuePriority.Low, row.Priority);
        Assert.Equal(7, row.SortOrder);
        Assert.Equal(T0, row.QueuedAt);
    }

    [Fact]
    public async Task A_removed_failed_row_comes_back_failed()
    {
        var (id, chapterId) = SeedScraper(QueueStatus.Failed);
        await Controller().Remove(id, CancellationToken.None);

        await Controller().Restore(id, CancellationToken.None);

        Assert.Equal(QueueStatus.Failed, Assert.Single(RowsFor(chapterId)).Status);
    }

    [Fact]
    public async Task A_cancelled_download_is_queued_again_from_the_start()
    {
        var (id, chapterId) = SeedScraper(QueueStatus.Downloading, pagesDone: 12);
        await Controller().Remove(id, CancellationToken.None);
        Assert.Equal(QueueStatus.Cancelled, Assert.Single(RowsFor(chapterId)).Status);

        Assert.IsType<NoContentResult>(await Controller().Restore(id, CancellationToken.None));

        var row = Assert.Single(RowsFor(chapterId));
        Assert.Equal(id, row.Id);
        Assert.Equal(QueueStatus.Queued, row.Status);
        Assert.Equal(0, row.PagesDone);
    }

    [Fact]
    public async Task Undo_works_once()
    {
        var (id, chapterId) = SeedScraper(QueueStatus.Queued);
        await Controller().Remove(id, CancellationToken.None);

        await Controller().Restore(id, CancellationToken.None);

        Assert.IsType<NotFoundResult>(await Controller().Restore(id, CancellationToken.None));
        Assert.Single(RowsFor(chapterId));
    }

    [Fact]
    public async Task Undo_expires()
    {
        var (id, chapterId) = SeedScraper(QueueStatus.Queued);
        await Controller().Remove(id, CancellationToken.None);
        _clock.Now += RemovedQueueRows.Keep;

        Assert.IsType<NotFoundResult>(await Controller().Restore(id, CancellationToken.None));
        Assert.Empty(RowsFor(chapterId));
    }

    [Fact]
    public async Task Undo_refuses_a_chapter_queued_again_since()
    {
        var (id, chapterId) = SeedScraper(QueueStatus.Queued);
        await Controller().Remove(id, CancellationToken.None);
        using (var db = _db.NewContext())
        {
            db.DownloadQueue.Add(new DownloadQueueItem
            {
                SeriesId = _seriesId, ChapterId = chapterId, Protocol = AcquisitionProtocol.Scraper, Status = QueueStatus.Queued, QueuedAt = T0,
            });
            db.SaveChanges();
        }

        Assert.IsType<ObjectResult>(await Controller().Restore(id, CancellationToken.None), exactMatch: false);
        Assert.Single(RowsFor(chapterId));
    }

    [Fact]
    public async Task A_torrent_row_is_not_kept_for_undo()
    {
        int id;
        using (var db = _db.NewContext())
        {
            var item = new DownloadQueueItem
            {
                SeriesId = _seriesId, Protocol = AcquisitionProtocol.Torrent, Status = QueueStatus.Queued, Title = "g1", QueuedAt = T0,
                ReleaseInfoJson = JsonSerializer.Serialize(new ReleaseInfo("g1", "Series v01", "Nyaa", null)),
            };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            id = item.Id;
        }

        await Controller().Remove(id, CancellationToken.None, blockRelease: false);

        Assert.IsType<NotFoundResult>(await Controller().Restore(id, CancellationToken.None));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
