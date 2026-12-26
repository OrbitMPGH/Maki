using System.Text.Json;
using Maki.Api.Controllers;
using Maki.Api.Dtos;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Indexers;
using Maki.Core.Sources;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>Bulk retry and remove of Failed rows, and the release blocking that removing a torrent row records.</summary>
public class QueueBulkFailedTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly TestDb _db = new();
    private readonly DownloadQueueService _queue;
    private readonly DownloadBatchNotifier _batches;
    private readonly int _seriesId;
    private int _chapterNumber;

    public QueueBulkFailedTests()
    {
        // A manual retry asks the resolver for each series' source order, so this needs a real one.
        _queue = new DownloadQueueService(_db.ScopeFactory(), TimeProvider.System,
            Sources.Resolver(new SourceRegistry([new FakeSource { Name = "alpha" }, new FakeSource { Name = "beta" }])),
            NullLogger<DownloadQueueService>.Instance);
        _batches = new DownloadBatchNotifier(
            new RecordingNotifications(), new RecordingInbox(), new TestLocalizer(), new TestUserLocaleResolver(), TimeProvider.System,
            NullLogger<DownloadBatchNotifier>.Instance);
        _seriesId = _db.SeedSeries(mappings:
        [
            new SourceMapping { SourceName = "alpha", SourceSeriesId = "a", Url = "https://alpha.test", Priority = 1, Enabled = true },
            new SourceMapping { SourceName = "beta", SourceSeriesId = "b", Url = "https://beta.test", Priority = 2, Enabled = true },
        ]);
    }

    public void Dispose()
    {
        _batches.Dispose();
        _db.Dispose();
    }

    private QueueController Controller() => new(
        new TestLocalizer(), _db.NewContext(), _queue, _batches, null!, null!, null!, null!, null!, NullLogger<QueueController>.Instance);

    /// <summary>A folder's path and free space are only for those who have the folder.</summary>
    [Fact]
    public async Task HeldFoldersAreLimitedToTheCallersOwn()
    {
        int own, other;
        var member = _db.SeedUser("member", allRootFolders: false);
        using (var db = _db.NewContext())
        {
            own = db.Series.Single(s => s.Id == _seriesId).RootFolderId;
            var second = new RootFolder { Path = "/private" };
            db.RootFolders.Add(second);
            db.SaveChanges();
            other = second.Id;
            db.UserRootFolders.Add(new UserRootFolder { UserId = member, RootFolderId = own });
            db.SaveChanges();
        }

        DiskHold[] holds = [new(own, "/data", 1, 2), new(other, "/private", 1, 2)];
        async Task<int[]> Seen(Maki.Data.MakiDbContext db)
        {
            await using (db)
            {
                var pause = await QueuePauseDto.CreateAsync(DownloadPauseState.None, holds, db, default);
                return pause.DiskHolds.Select(h => h.RootFolderId).ToArray();
            }
        }

        Assert.Equal([own], await Seen(_db.NewContext(member, false)));
        Assert.Empty(await Seen(_db.NewContext(member + 1, false)));
        Assert.Equal([own, other], await Seen(_db.NewContext(member, true)));
    }

    private int SeedScraper(string source, string? errorKey, QueueStatus status = QueueStatus.Failed, int retryCount = 0,
        DateTime? nextAttempt = null)
    {
        using var db = _db.NewContext();
        var chapter = new Chapter { SeriesId = _seriesId, Number = ++_chapterNumber, Language = "en" };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        var mappingId = db.SourceMappings.Single(m => m.SeriesId == _seriesId && m.SourceName == source).Id;
        var item = new DownloadQueueItem
        {
            SeriesId = _seriesId, ChapterId = chapter.Id, SourceMappingId = mappingId, Protocol = AcquisitionProtocol.Scraper,
            Status = status, ErrorKey = errorKey, RetryCount = retryCount, NextAttempt = nextAttempt, QueuedAt = T0
        };
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }

    private int SeedTorrent(string guid, QueueStatus status = QueueStatus.Failed, string? errorKey = "error.download.torrentRemoved")
    {
        using var db = _db.NewContext();
        var item = new DownloadQueueItem
        {
            SeriesId = _seriesId, Protocol = AcquisitionProtocol.Torrent, Status = status, ErrorKey = errorKey, Title = guid,
            ReleaseInfoJson = JsonSerializer.Serialize(new ReleaseInfo(guid, "Series v01", "Nyaa", null)), QueuedAt = T0
        };
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }

    private QueueStatus? StatusOf(int id)
    {
        using var db = _db.NewContext();
        return db.DownloadQueue.Where(q => q.Id == id).Select(q => (QueueStatus?)q.Status).SingleOrDefault();
    }

    private List<string> Dismissed()
    {
        using var db = _db.NewContext();
        return db.TorrentProposals.Where(p => p.Status == TorrentProposalStatus.Dismissed).Select(p => p.ReleaseGuid).OrderBy(g => g).ToList();
    }

    private static int Affected(IActionResult result) =>
        Assert.IsType<QueueBulkResultDto>(Assert.IsType<OkObjectResult>(result).Value).Affected;

    [Fact]
    public async Task Retry_failed_ignores_the_attempt_cap_and_the_backoff()
    {
        var exhausted = SeedScraper("alpha", DownloadFailureReason.SourceError, retryCount: 9, nextAttempt: DateTime.UtcNow.AddHours(5));
        var running = SeedScraper("alpha", null, QueueStatus.Downloading);

        var result = await Controller().RetryFailed(null, CancellationToken.None);

        Assert.Equal(1, Affected(result));
        Assert.Equal(QueueStatus.Queued, StatusOf(exhausted));
        Assert.Equal(QueueStatus.Downloading, StatusOf(running));
    }

    [Fact]
    public async Task Retry_failed_only_touches_rows_in_root_folders_the_caller_can_see()
    {
        var visible = SeedScraper("alpha", DownloadFailureReason.Network);
        var otherSeries = _db.SeedSeries("Elsewhere", mappings:
            new SourceMapping { SourceName = "alpha", SourceSeriesId = "x", Url = "https://alpha.test/x", Enabled = true });
        var reader = _db.SeedUser("restricted", Maki.Core.Security.MakiPermission.ManageDownloadQueue, allRootFolders: false);
        int hidden;
        using (var db = _db.NewContext())
        {
            var root = db.Series.Single(s => s.Id == _seriesId).RootFolderId;
            db.UserRootFolders.Add(new Maki.Data.Identity.UserRootFolder { UserId = reader, RootFolderId = root });
            var chapter = new Chapter { SeriesId = otherSeries, Number = 1, Language = "en" };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            var item = new DownloadQueueItem
            {
                SeriesId = otherSeries, ChapterId = chapter.Id, SourceMappingId = db.SourceMappings.Single(m => m.SeriesId == otherSeries).Id,
                Protocol = AcquisitionProtocol.Scraper, Status = QueueStatus.Failed, ErrorKey = DownloadFailureReason.Network, QueuedAt = T0
            };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            hidden = item.Id;
        }

        var controller = new QueueController(
            new TestLocalizer(), _db.NewContext(reader, allRootFolders: false), _queue, _batches, null!, null!, null!, null!, null!,
            NullLogger<QueueController>.Instance);

        Assert.Equal(1, Affected(await controller.RetryFailed(null, CancellationToken.None)));
        Assert.Equal(QueueStatus.Queued, StatusOf(visible));
        Assert.Equal(QueueStatus.Failed, StatusOf(hidden));
    }

    [Fact]
    public async Task Retry_failed_can_be_narrowed_by_reason_and_by_source()
    {
        var a = SeedScraper("alpha", DownloadFailureReason.Network);
        var b = SeedScraper("alpha", DownloadFailureReason.SourceError);
        var c = SeedScraper("beta", DownloadFailureReason.Network);

        Assert.Equal(1, Affected(await Controller().RetryFailed(
            new QueueFailedActionDto(DownloadFailureReason.Network, "alpha"), CancellationToken.None)));

        Assert.Equal(QueueStatus.Queued, StatusOf(a));
        Assert.Equal(QueueStatus.Failed, StatusOf(b));
        Assert.Equal(QueueStatus.Failed, StatusOf(c));
    }

    [Fact]
    public async Task Retry_failed_leaves_torrents_and_rows_that_cannot_change()
    {
        var torrent = SeedTorrent("g1");
        var permanent = SeedScraper("alpha", DownloadQueueService.PermanentErrorKeys[0]);

        Assert.Equal(0, Affected(await Controller().RetryFailed(null, CancellationToken.None)));

        Assert.Equal(QueueStatus.Failed, StatusOf(torrent));
        Assert.Equal(QueueStatus.Failed, StatusOf(permanent));
    }

    [Fact]
    public async Task Remove_failed_deletes_only_failed_rows_matching_the_filter()
    {
        var failedAlpha = SeedScraper("alpha", DownloadFailureReason.Network);
        var failedBeta = SeedScraper("beta", DownloadFailureReason.Network);
        var queued = SeedScraper("alpha", null, QueueStatus.Queued);

        Assert.Equal(1, Affected(await Controller().RemoveFailed(
            new QueueFailedActionDto(Source: "alpha"), null, CancellationToken.None)));

        Assert.Null(StatusOf(failedAlpha));
        Assert.Equal(QueueStatus.Failed, StatusOf(failedBeta));
        Assert.Equal(QueueStatus.Queued, StatusOf(queued));

        Assert.Equal(1, Affected(await Controller().RemoveFailed(null, null, CancellationToken.None)));
        Assert.Null(StatusOf(failedBeta));
        Assert.Equal(QueueStatus.Queued, StatusOf(queued));
    }

    [Fact]
    public async Task Remove_failed_removes_what_was_asked_about_or_nothing()
    {
        var first = SeedScraper("alpha", DownloadFailureReason.Network);
        SeedScraper("beta", DownloadFailureReason.Network);
        var groups = Assert.IsAssignableFrom<IReadOnlyList<QueueFailureGroupDto>>(
            Assert.IsType<OkObjectResult>(await Controller().Failed(CancellationToken.None)).Value);
        var asked = new QueueFailedActionDto(DownloadFailureReason.Network,
            Expected: new(groups.Sum(g => g.Count), groups.Sum(g => g.IdSum)));

        // One goes and another fails: the same number, but not what the question was about.
        Assert.Equal(1, Affected(await Controller().RemoveFailed(new QueueFailedActionDto(Source: "alpha"), null, CancellationToken.None)));
        var later = SeedScraper("alpha", DownloadFailureReason.Network);
        Assert.IsType<ConflictObjectResult>(await Controller().RemoveFailed(asked, null, CancellationToken.None));
        Assert.Equal(QueueStatus.Failed, StatusOf(later));
        Assert.Null(StatusOf(first));

        var again = asked with { Expected = new(2, groups.Sum(g => g.IdSum) - first + later) };
        Assert.Equal(2, Affected(await Controller().RemoveFailed(again, null, CancellationToken.None)));
    }

    [Fact]
    public async Task A_chapter_waiting_out_early_access_is_not_a_failure()
    {
        var waiting = SeedScraper("alpha", ChapterDownloadProcessor.EarlyAccessKey, QueueStatus.Waiting,
            nextAttempt: DateTime.UtcNow.AddHours(4));
        var failed = SeedScraper("alpha", DownloadFailureReason.Network);

        var summary = Assert.IsType<QueueSummaryDto>(Assert.IsType<OkObjectResult>(
            await Controller().Summary(CancellationToken.None)).Value);
        Assert.Equal(1, summary.Failed);
        Assert.Equal(0, summary.Active);
        Assert.Equal(1, summary.Waiting);

        Assert.Equal(1, Affected(await Controller().RetryFailed(null, CancellationToken.None)));
        Assert.Equal(QueueStatus.Waiting, StatusOf(waiting));
        Assert.Equal(QueueStatus.Queued, StatusOf(failed));

        SeedScraper("alpha", DownloadFailureReason.Network);
        Assert.Equal(1, Affected(await Controller().RemoveFailed(null, null, CancellationToken.None)));
        Assert.Equal(QueueStatus.Waiting, StatusOf(waiting));
    }

    [Fact]
    public async Task The_summary_counts_the_releases_that_clearing_the_queue_leaves_alone()
    {
        SeedTorrent("g1", QueueStatus.Importing, errorKey: null);
        SeedTorrent("g2", QueueStatus.Queued, errorKey: null);
        SeedScraper("alpha", null, QueueStatus.Importing);

        var summary = Assert.IsType<QueueSummaryDto>(Assert.IsType<OkObjectResult>(
            await Controller().Summary(CancellationToken.None)).Value);

        Assert.Equal((3, 1), (summary.Active, summary.ImportingReleases));
    }

    [Fact]
    public async Task Remove_failed_blocks_the_torrent_releases_it_removes()
    {
        SeedTorrent("g1");
        SeedTorrent("g2", errorKey: "error.download.torrentMissing");
        SeedScraper("alpha", DownloadFailureReason.Network);

        Assert.Equal(3, Affected(await Controller().RemoveFailed(null, null, CancellationToken.None)));
        Assert.Equal(["g1", "g2"], Dismissed());
    }

    [Fact]
    public async Task Remove_failed_can_leave_the_releases_unblocked()
    {
        SeedTorrent("g1");

        await Controller().RemoveFailed(new QueueFailedActionDto(BlockReleases: false), null, CancellationToken.None);

        Assert.Empty(Dismissed());
    }

    [Fact]
    public async Task Removing_a_torrent_row_blocks_its_release_by_default()
    {
        var id = SeedTorrent("g1", QueueStatus.Downloading, errorKey: null);

        Assert.IsType<NoContentResult>(await Controller().Remove(id, CancellationToken.None));

        Assert.Equal(QueueStatus.Cancelled, StatusOf(id));
        Assert.Equal(["g1"], Dismissed());
    }

    [Fact]
    public async Task Removing_a_torrent_row_can_skip_the_block()
    {
        var id = SeedTorrent("g1", QueueStatus.Queued, errorKey: null);

        await Controller().Remove(id, CancellationToken.None, blockRelease: false);

        Assert.Empty(Dismissed());
    }

    [Fact]
    public async Task Removing_a_scraper_row_blocks_nothing()
    {
        var id = SeedScraper("alpha", DownloadFailureReason.Network);

        await Controller().Remove(id, CancellationToken.None);

        Assert.Empty(Dismissed());
    }

    [Fact]
    public async Task Queue_and_history_rows_carry_the_series_cover()
    {
        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == _seriesId).CoverPath = "cover.jpg";
            db.SaveChanges();
        }
        SeedScraper("alpha", null, QueueStatus.Queued);
        SeedScraper("alpha", null, QueueStatus.Completed);

        var queue = Assert.IsType<QueueHistoryDto>(
            Assert.IsType<OkObjectResult>(await Controller().List(ct: CancellationToken.None)).Value);
        var history = Assert.IsType<QueueHistoryDto>(
            Assert.IsType<OkObjectResult>(await Controller().History(1, 25, ct: CancellationToken.None)).Value);

        Assert.NotNull(Assert.Single(queue.Items).SeriesCoverUrl);
        Assert.NotNull(Assert.Single(history.Items).SeriesCoverUrl);
    }

    [Fact]
    public async Task The_failed_summary_groups_by_reason_and_source()
    {
        long first = SeedScraper("alpha", DownloadFailureReason.Network);
        long second = SeedScraper("alpha", DownloadFailureReason.Network);
        SeedScraper("beta", DownloadFailureReason.SourceError);
        var torrent = SeedTorrent("g1");
        SeedScraper("alpha", null, QueueStatus.Queued);

        var groups = Assert.IsAssignableFrom<IReadOnlyList<QueueFailureGroupDto>>(
            Assert.IsType<OkObjectResult>(await Controller().Failed(CancellationToken.None)).Value);

        Assert.Equal(3, groups.Count);
        Assert.Equal(new QueueFailureGroupDto(DownloadFailureReason.Network, "alpha", 2, IdSum: first + second), groups[0]);
        Assert.Contains(new QueueFailureGroupDto("error.download.torrentRemoved", "torrent", 1, Releases: 1, IdSum: torrent), groups);
    }
}
