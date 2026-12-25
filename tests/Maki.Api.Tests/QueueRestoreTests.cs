using System.Text.Json;
using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Indexers;
using Maki.Core.Sources;
using Maki.Data.Identity;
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

    [Theory]
    [InlineData(QueueStatus.Queued, true)]
    [InlineData(QueueStatus.Failed, false)]
    public async Task A_chapter_a_volume_brings_since_is_not_queued_beside_it(QueueStatus status, bool refused)
    {
        var (id, chapterId) = SeedScraper(status);
        using (var db = _db.NewContext())
        {
            db.DownloadQueue.Single().PreferredMappingId = null;
            db.SaveChanges();
        }

        await Controller().Remove(id, CancellationToken.None);
        using (var db = _db.NewContext())
        {
            db.DownloadQueue.Add(new DownloadQueueItem
            {
                SeriesId = _seriesId, SourceMappingId = _mappingId, SourceChapterId = "v01", Protocol = AcquisitionProtocol.Direct,
                Status = QueueStatus.Queued, QueuedAt = T0,
                ReleaseInfoJson = JsonSerializer.Serialize(new ReleaseInfo("g", "v01", "alpha", null, RequestedChapterIds: [chapterId]))
            });
            db.SaveChanges();
        }

        var result = await Controller().Restore(id, CancellationToken.None);

        Assert.Equal(refused, result is ConflictObjectResult);
        Assert.Equal(refused ? 0 : 1, RowsFor(chapterId).Count);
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

        // A new row; the cancelled one goes, since no worker holds it any more.
        var row = Assert.Single(RowsFor(chapterId));
        Assert.NotEqual(id, row.Id);
        Assert.Equal(QueueStatus.Queued, row.Status);
        Assert.Equal(0, row.PagesDone);
        Assert.Null(row.StartedAt);
        Assert.Equal(7, row.SortOrder);
    }

    [Fact]
    public async Task Undo_before_the_cancelled_worker_lets_go_gives_the_next_worker_a_live_token()
    {
        var (id, chapterId) = SeedScraper(QueueStatus.Queued);
        Assert.Equal(id, await _queue.ClaimNextAsync());
        await Controller().Remove(id, CancellationToken.None);
        Assert.True(_queue.WorkCancellationToken(id).IsCancellationRequested);

        // The first worker has not reached ReleaseClaim yet.
        Assert.IsType<NoContentResult>(await Controller().Restore(id, CancellationToken.None));

        var rows = RowsFor(chapterId);
        Assert.Equal(QueueStatus.Cancelled, Assert.Single(rows, r => r.Id == id).Status);
        var restored = Assert.Single(rows, r => r.Id != id);
        Assert.Equal(QueueStatus.Queued, restored.Status);

        Assert.Equal(restored.Id, await _queue.ClaimNextAsync());
        Assert.False(_queue.WorkCancellationToken(restored.Id).IsCancellationRequested);
        _queue.ReleaseClaim(id);
        _queue.ReleaseClaim(restored.Id);
    }

    [Fact]
    public async Task Undo_is_limited_to_the_callers_root_folders()
    {
        var (id, chapterId) = SeedScraper(QueueStatus.Queued);
        var otherSeries = _db.SeedSeries(title: "Other");
        int limited;
        using (var db = _db.NewContext())
        {
            limited = _db.SeedUser("limited", allRootFolders: false);
            var otherRoot = db.Series.Single(s => s.Id == otherSeries).RootFolderId;
            db.UserRootFolders.Add(new UserRootFolder { UserId = limited, RootFolderId = otherRoot });
            db.SaveChanges();
        }

        await Controller().Remove(id, CancellationToken.None);

        var outsider = new QueueController(
            new TestLocalizer(), _db.NewContext(limited, allRootFolders: false), _queue, _batches, null!, null!, null!, null!, null!,
            NullLogger<QueueController>.Instance, removedRows: _removed);
        Assert.IsType<NotFoundResult>(await outsider.Restore(id, CancellationToken.None));
        Assert.Empty(RowsFor(chapterId));

        // The refusal did not use up the Undo.
        Assert.IsType<NoContentResult>(await Controller().Restore(id, CancellationToken.None));
        Assert.Single(RowsFor(chapterId));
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

        var conflict = Assert.IsType<ConflictObjectResult>(await Controller().Restore(id, CancellationToken.None));
        Assert.Contains("error.chapter.alreadyQueued", JsonSerializer.Serialize(conflict.Value));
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

    [Fact]
    public void A_row_that_moved_on_before_the_remove_comes_back_queued_from_the_start()
    {
        // Read as Downloading, then failed by its worker, then deleted as Failed.
        var row = new DownloadQueueItem
        {
            Id = 5, SeriesId = _seriesId, Status = QueueStatus.Downloading, StartedAt = T0, PagesDone = 9, PagesTotal = 20, SortOrder = 3,
        };
        _removed.Remember(row, QueueStatus.Failed, deleted: true);

        Assert.True(_removed.TryTake(5, out var entry));
        Assert.Equal(QueueStatus.Queued, entry.Row.Status);
        Assert.Null(entry.Row.StartedAt);
        Assert.Equal(0, entry.Row.PagesDone);
        Assert.Equal(3, entry.Row.SortOrder);
    }

    [Fact]
    public void Removed_rows_are_capped_oldest_first()
    {
        for (var i = 1; i <= RemovedQueueRows.MaxEntries + 1; i++)
        {
            _removed.Remember(new DownloadQueueItem { Id = i, SeriesId = _seriesId }, QueueStatus.Queued, deleted: true);
            _clock.Now += TimeSpan.FromMilliseconds(1);
        }

        Assert.False(_removed.TryPeek(1, out _));
        Assert.True(_removed.TryPeek(2, out _));
        Assert.True(_removed.TryPeek(RemovedQueueRows.MaxEntries + 1, out _));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
