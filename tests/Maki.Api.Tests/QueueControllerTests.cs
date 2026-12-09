using Maki.Api.Controllers;
using Maki.Api.Dtos;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>State transitions in <see cref="QueueController"/>: list filtering, retry, and removal.</summary>
public class QueueControllerTests : IDisposable
{
    private readonly TestDb _db = new TestDb().WithDistinctQueueIds();
    private readonly DownloadQueueService _queue;
    private readonly DownloadBatchNotifier _batches;
    private readonly int _seriesId;

    public QueueControllerTests()
    {
        _queue = new DownloadQueueService(_db.ScopeFactory(), TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);
        _batches = new DownloadBatchNotifier(
            new RecordingNotifications(), new RecordingInbox(), new TestLocalizer(), new TestUserLocaleResolver(), TimeProvider.System,
            NullLogger<DownloadBatchNotifier>.Instance);
        _seriesId = _db.SeedSeries();
    }

    public void Dispose()
    {
        _batches.Dispose();
        _db.Dispose();
    }

    // importer/events are only reached by the import-decision endpoints, which have their own
    // tests; everything here settles before either is touched.
    private QueueController Controller(MakiDbContext? db = null) => new(
        new TestLocalizer(), db ?? _db.NewContext(), _queue, _batches, null!, null!, null!, null!, null!,
        NullLogger<QueueController>.Instance);

    private int SeedItem(QueueStatus status, int? seriesId = null, bool distinctId = false)
    {
        using var db = _db.NewContext();
        var item = new DownloadQueueItem
        {
            // The import registry is process-wide; an id no other fixture uses keeps their imports out of this one.
            Id = distinctId ? Random.Shared.Next(1_000_000, int.MaxValue) : 0,
            SeriesId = seriesId ?? _seriesId, Status = status, Protocol = AcquisitionProtocol.Torrent,
            Title = "release", QueuedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }

    private QueueStatus StatusOf(int id)
    {
        using var db = _db.NewContext();
        return db.DownloadQueue.Single(q => q.Id == id).Status;
    }

    [Fact]
    public async Task List_excludes_completed_and_cancelled()
    {
        SeedItem(QueueStatus.Queued);
        SeedItem(QueueStatus.Completed);
        SeedItem(QueueStatus.Cancelled);

        var result = await Controller().List(ct: CancellationToken.None);

        var dto = Assert.IsType<QueueHistoryDto>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(1, dto.Total);
    }

    [Fact]
    public async Task List_puts_a_parked_import_on_the_first_page()
    {
        for (var i = 0; i < 3; i++) SeedItem(QueueStatus.Failed);
        var parked = SeedItem(QueueStatus.AwaitingImport);

        var dto = Assert.IsType<QueueHistoryDto>(Assert.IsType<OkObjectResult>(
            await Controller().List(pageSize: 2, ct: CancellationToken.None)).Value);

        Assert.Equal(4, dto.Total);
        Assert.Equal(parked, dto.Items[0].Id);
    }

    [Fact]
    public async Task List_narrows_to_one_series()
    {
        SeedItem(QueueStatus.Queued);
        SeedItem(QueueStatus.Downloading);
        var other = _db.SeedSeries();

        var all = Assert.IsType<QueueHistoryDto>(Assert.IsType<OkObjectResult>(
            await Controller().List(seriesId: _seriesId, ct: CancellationToken.None)).Value);
        var none = Assert.IsType<QueueHistoryDto>(Assert.IsType<OkObjectResult>(
            await Controller().List(seriesId: other, ct: CancellationToken.None)).Value);

        Assert.Equal(2, all.Total);
        Assert.Equal(0, none.Total);
    }

    [Fact]
    public async Task List_by_series_hides_a_series_in_an_ungranted_root_folder()
    {
        var reader = _db.SeedUser("restricted", MakiPermission.None, allRootFolders: false);
        var hiddenSeries = _db.SeedSeries("Hidden");
        using (var db = _db.NewContext())
        {
            var grantedRoot = db.Series.Single(s => s.Id == _seriesId).RootFolderId;
            db.UserRootFolders.Add(new UserRootFolder { UserId = reader, RootFolderId = grantedRoot });
            db.SaveChanges();
        }
        SeedItem(QueueStatus.Queued, hiddenSeries);
        var visibleItem = SeedItem(QueueStatus.Queued, _seriesId);

        using var scoped = _db.NewContext(reader, allRootFolders: false);
        var hidden = Assert.IsType<QueueHistoryDto>(Assert.IsType<OkObjectResult>(
            await Controller(scoped).List(seriesId: hiddenSeries, ct: CancellationToken.None)).Value);
        var visible = Assert.IsType<QueueHistoryDto>(Assert.IsType<OkObjectResult>(
            await Controller(scoped).List(seriesId: _seriesId, ct: CancellationToken.None)).Value);

        Assert.Equal(0, hidden.Total);
        Assert.Empty(hidden.Items);
        Assert.Equal(visibleItem, Assert.Single(visible.Items).Id);
    }

    [Fact]
    public async Task History_includes_only_completed_and_cancelled()
    {
        SeedItem(QueueStatus.Queued);
        SeedItem(QueueStatus.Completed);
        SeedItem(QueueStatus.Cancelled);

        var result = await Controller().History(ct: CancellationToken.None);

        var dto = Assert.IsType<QueueHistoryDto>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(2, dto.Total);
    }

    [Fact]
    public async Task Retry_rejects_a_non_failed_item()
    {
        var id = SeedItem(QueueStatus.Downloading);
        Assert.IsType<ConflictObjectResult>(await Controller().Retry(id, CancellationToken.None));
    }

    [Fact]
    public async Task Retry_requeues_a_failed_item_and_signals()
    {
        var id = SeedItem(QueueStatus.Failed);

        var result = await Controller().Retry(id, CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(QueueStatus.Queued, StatusOf(id));
        Assert.True(_queue.Reader.TryRead(out var signalled));
        Assert.Equal(id, signalled);
    }

    [Fact]
    public async Task Retrying_a_torrent_row_ends_the_torrent_poll_idle_state()
    {
        var id = SeedItem(QueueStatus.Failed);
        var poll = new TorrentPollState(TimeProvider.System);
        poll.MarkIdle(poll.Generation);
        Assert.True(poll.CanSkip);

        await Controller().Retry(id, CancellationToken.None, poll);

        Assert.False(poll.CanSkip);
    }

    [Fact]
    public async Task Remove_deletes_a_queued_item()
    {
        var id = SeedItem(QueueStatus.Queued);

        var result = await Controller().Remove(id, CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
        using var db = _db.NewContext();
        Assert.False(db.DownloadQueue.Any(q => q.Id == id));
    }

    [Fact]
    public async Task Remove_cancels_an_in_flight_item()
    {
        var id = SeedItem(QueueStatus.Downloading);

        var result = await Controller().Remove(id, CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(QueueStatus.Cancelled, StatusOf(id));
    }

    [Fact]
    public async Task Remove_leaves_a_row_a_worker_already_completed()
    {
        var id = SeedItem(QueueStatus.Completed);

        var result = await Controller().Remove(id, CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(QueueStatus.Completed, StatusOf(id));
    }

    [Fact]
    public async Task Clear_removes_pending_items_and_cancels_in_flight_items()
    {
        var queuedId = SeedItem(QueueStatus.Queued);
        var failedId = SeedItem(QueueStatus.Failed);
        var downloadingId = SeedItem(QueueStatus.Downloading);
        var downloadingCancellation = _queue.WorkCancellationToken(downloadingId);

        var result = await Controller().Clear(CancellationToken.None);

        Assert.Equal(3, Assert.IsType<QueueClearDto>(Assert.IsType<OkObjectResult>(result).Value).Cleared);
        Assert.True(downloadingCancellation.IsCancellationRequested);
        using var db = _db.NewContext();
        Assert.DoesNotContain(db.DownloadQueue, q => q.Id == queuedId || q.Id == failedId);
        Assert.Equal(QueueStatus.Cancelled, StatusOf(downloadingId));
    }

    [Fact]
    public async Task Remove_refuses_a_torrent_row_being_imported()
    {
        var id = SeedItem(QueueStatus.Importing, distinctId: true);
        Assert.True(TorrentImportService.TryBeginManualImport(id));
        try
        {
            var result = await Controller().Remove(id, CancellationToken.None);

            Assert.Contains("error.queue.importInProgress", System.Text.Json.JsonSerializer.Serialize(
                Assert.IsType<ConflictObjectResult>(result).Value));
            Assert.Equal(QueueStatus.Importing, StatusOf(id));
        }
        finally
        {
            TorrentImportService.EndManualImport(id);
        }
    }

    [Fact]
    public async Task Remove_takes_a_torrent_row_left_reading_Importing_with_no_import_behind_it()
    {
        var id = SeedItem(QueueStatus.Importing, distinctId: true);

        Assert.IsType<NoContentResult>(await Controller().Remove(id, CancellationToken.None, blockRelease: false));
        Assert.Equal(QueueStatus.Cancelled, StatusOf(id));
    }

    [Fact]
    public async Task Remove_of_an_orphaned_Importing_row_waits_for_an_import_claiming_it_again()
    {
        var id = SeedItem(QueueStatus.Importing, distinctId: true);
        var holding = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var claim = TorrentImportService.UnderImportGateAsync(async () =>
        {
            holding.SetResult();
            await release.Task;
            TorrentImportService.BeginAutomaticImport(id);
            return 0;
        }, CancellationToken.None);
        await holding.Task;

        try
        {
            var remove = Controller().Remove(id, CancellationToken.None);
            await Task.Delay(200);
            Assert.False(remove.IsCompleted);

            release.SetResult();
            await claim;

            Assert.IsType<ConflictObjectResult>(await remove);
            Assert.Equal(QueueStatus.Importing, StatusOf(id));
        }
        finally
        {
            release.TrySetResult();
            await claim;
            TorrentImportService.EndAutomaticImport(id);
        }
    }

    [Fact]
    public async Task Remove_refuses_a_torrent_row_the_poll_is_importing_before_it_reads_Importing()
    {
        var id = SeedItem(QueueStatus.Downloading);
        TorrentImportService.BeginAutomaticImport(id);
        try
        {
            var result = await Controller().Remove(id, CancellationToken.None);

            Assert.IsType<ConflictObjectResult>(result);
            Assert.Equal(QueueStatus.Downloading, StatusOf(id));
        }
        finally
        {
            TorrentImportService.EndAutomaticImport(id);
        }
    }

    [Fact]
    public async Task Remove_refuses_a_parked_row_an_import_claimed_after_it_was_read()
    {
        var id = SeedItem(QueueStatus.AwaitingImport, distinctId: true);
        var claim = new BeforeQueueCommand(
            text => text.TrimStart().StartsWith("UPDATE \"DownloadQueue\"", StringComparison.Ordinal),
            $"UPDATE \"DownloadQueue\" SET \"Status\" = {(int)QueueStatus.Importing} WHERE \"Id\" = {id}",
            () => TorrentImportService.TryBeginManualImport(id));
        using var db = new MakiDbContext(new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<MakiDbContext>(_db.Options)
            .AddInterceptors(claim).Options);

        try
        {
            var result = await Controller(db).Remove(id, CancellationToken.None);

            Assert.True(claim.Fired);
            Assert.IsType<ConflictObjectResult>(result);
            Assert.Equal(QueueStatus.Importing, StatusOf(id));
        }
        finally
        {
            TorrentImportService.EndManualImport(id);
        }
    }

    [Fact]
    public async Task Remove_still_cancels_a_scraper_row_placing_its_file()
    {
        int id;
        using (var db = _db.NewContext())
        {
            var item = new DownloadQueueItem
            {
                SeriesId = _seriesId, Status = QueueStatus.Importing, Protocol = AcquisitionProtocol.Scraper,
                QueuedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            id = item.Id;
        }

        Assert.IsType<NoContentResult>(await Controller().Remove(id, CancellationToken.None));
        Assert.Equal(QueueStatus.Cancelled, StatusOf(id));
    }

    [Fact]
    public async Task Clear_leaves_a_torrent_row_being_imported_to_finish()
    {
        var importing = SeedItem(QueueStatus.Importing, distinctId: true);
        var orphaned = SeedItem(QueueStatus.Importing, distinctId: true);
        var downloading = SeedItem(QueueStatus.Downloading);
        Assert.True(TorrentImportService.TryBeginManualImport(importing));
        try
        {
            var result = await Controller().Clear(CancellationToken.None);

            Assert.Equal(2, Assert.IsType<QueueClearDto>(Assert.IsType<OkObjectResult>(result).Value).Cleared);
            Assert.Equal(QueueStatus.Importing, StatusOf(importing));
            Assert.Equal(QueueStatus.Cancelled, StatusOf(orphaned));
            Assert.Equal(QueueStatus.Cancelled, StatusOf(downloading));
        }
        finally
        {
            TorrentImportService.EndManualImport(importing);
        }
    }

    [Fact]
    public async Task An_import_reviewed_under_other_parsing_settings_is_refused_and_stays_parked()
    {
        var id = SeedItem(QueueStatus.AwaitingImport);

        var result = await Controller().Import(id,
            new ImportDecisionDto(ImportDecision.Replace, ParsingFingerprint: "fr"), CancellationToken.None);

        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Equal(QueueStatus.AwaitingImport, StatusOf(id));
    }

    [Fact]
    public async Task List_clamps_extreme_page_without_overflowing_skip()
    {
        SeedItem(QueueStatus.Queued);

        var result = await Controller().List(page: int.MaxValue, pageSize: 100, ct: CancellationToken.None);

        var dto = Assert.IsType<QueueHistoryDto>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Empty(dto.Items);
        Assert.Equal(1, dto.Total);
        Assert.Equal(int.MaxValue / 100, dto.Page);
    }
}
