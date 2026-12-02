using System.Data.Common;
using System.Text.Json;
using Maki.Api.Controllers;
using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// A retry reads a Failed row and writes it back as Queued. Whatever took the row in between (a worker,
/// another retry, a new row for the chapter) must win.
/// </summary>
public class QueueRetryRaceTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly TestDb _db = new();
    private readonly int _seriesId;

    public QueueRetryRaceTests() => _seriesId = _db.SeedSeries();

    public void Dispose() => _db.Dispose();

    private int SeedChapter()
    {
        using var db = _db.NewContext();
        var chapter = new Chapter { SeriesId = _seriesId, Number = 1m + db.Chapters.Count(), Language = "en" };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return chapter.Id;
    }

    private int SeedRow(QueueStatus status, int? chapterId, AcquisitionProtocol protocol = AcquisitionProtocol.Scraper)
    {
        using var db = _db.NewContext();
        var item = new DownloadQueueItem
        {
            SeriesId = _seriesId, ChapterId = chapterId, Protocol = protocol, Status = status, QueuedAt = T0,
            Title = protocol == AcquisitionProtocol.Torrent ? "release" : null
        };
        if (status == QueueStatus.Failed)
        {
            item.SetError("error.download.network");
        }

        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }

    private DownloadQueueItem Row(int id)
    {
        using var db = _db.NewContext();
        return db.DownloadQueue.AsNoTracking().Single(q => q.Id == id);
    }

    private DbContextOptions<MakiDbContext> Options(IInterceptor interceptor) =>
        new DbContextOptionsBuilder<MakiDbContext>(_db.Options).AddInterceptors(interceptor).Options;

    private DownloadQueueService Queue(IInterceptor interceptor)
    {
        var options = Options(interceptor);
        var services = new ServiceCollection();
        services.AddScoped(_ => new MakiDbContext(options));
        services.AddSingleton<EventBroadcaster>(
            sp => new EventBroadcaster(new NoopHubContext(), sp.GetRequiredService<IServiceScopeFactory>()));
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new DownloadQueueService(scopes, new StoppedClock(new DateTimeOffset(T0.AddDays(1))),
            Sources.SingleChapterResolver(null, "fake"), NullLogger<DownloadQueueService>.Instance);
    }

    private static string Claim(int id) =>
        $"UPDATE \"DownloadQueue\" SET \"Status\" = {(int)QueueStatus.FetchingPages} WHERE \"Id\" = {id}";

    private string QueueAgain(int chapterId) =>
        $"""
         INSERT INTO "DownloadQueue" ("SeriesId", "ChapterId", "Protocol", "Status", "PagesTotal",
             "PagesDone", "RetryCount", "QueuedAt", "SortOrder", "Origin", "Priority", "ClientRemovalDeleteData")
         VALUES ({_seriesId}, {chapterId}, 0, {(int)QueueStatus.Queued}, 0, 0, 0, '2026-01-02 00:00:00', 0, 0, 0, 0)
         """;

    [Fact]
    public async Task The_retry_sweep_leaves_a_row_a_worker_claimed_after_it_was_read()
    {
        var id = SeedRow(QueueStatus.Failed, SeedChapter());
        var meanwhile = new BeforeQueueWrite(Claim(id));

        Assert.Equal(0, await Queue(meanwhile).RequeueEligibleFailuresAsync(5));

        Assert.True(meanwhile.Fired);
        Assert.Equal(QueueStatus.FetchingPages, Row(id).Status);
    }

    [Fact]
    public async Task The_retry_sweep_requeues_the_rest_when_one_chapter_was_queued_again_meanwhile()
    {
        var taken = SeedChapter();
        var takenRow = SeedRow(QueueStatus.Failed, taken);
        var free = SeedRow(QueueStatus.Failed, SeedChapter());
        var meanwhile = new BeforeQueueWrite(QueueAgain(taken));

        Assert.Equal(1, await Queue(meanwhile).RequeueEligibleFailuresAsync(5));

        Assert.True(meanwhile.Fired);
        var left = Row(takenRow);
        Assert.Equal(QueueStatus.Failed, left.Status);
        Assert.Equal("error.download.network", left.ErrorKey);
        var requeued = Row(free);
        Assert.Equal(QueueStatus.Queued, requeued.Status);
        Assert.Null(requeued.ErrorKey);
    }

    private QueueController Controller(MakiDbContext db, DownloadBatchNotifier batches) => new(
        new TestLocalizer(), db,
        new DownloadQueueService(_db.ScopeFactory(), TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
        batches, null!, null!, null!, null!, null!, NullLogger<QueueController>.Instance);

    private static DownloadBatchNotifier Batches() => new(
        new RecordingNotifications(), new RecordingInbox(), new TestLocalizer(), new TestUserLocaleResolver(),
        TimeProvider.System, NullLogger<DownloadBatchNotifier>.Instance);

    [Fact]
    public async Task A_row_retry_answers_409_for_a_row_a_worker_claimed_after_it_was_read()
    {
        var id = SeedRow(QueueStatus.Failed, null, AcquisitionProtocol.Torrent);
        var meanwhile = new BeforeQueueWrite(Claim(id));
        using var batches = Batches();
        using var db = new MakiDbContext(Options(meanwhile));

        var result = await Controller(db, batches).Retry(id, CancellationToken.None);

        Assert.True(meanwhile.Fired);
        Assert.Contains("error.queue.onlyFailedCanRetry", JsonSerializer.Serialize(Assert.IsType<ConflictObjectResult>(result).Value));
        Assert.Equal(QueueStatus.FetchingPages, Row(id).Status);
    }

    [Fact]
    public async Task A_row_retry_answers_409_when_the_chapter_was_queued_again_after_the_check()
    {
        var chapterId = SeedChapter();
        var id = SeedRow(QueueStatus.Failed, chapterId);
        var meanwhile = new BeforeQueueWrite(QueueAgain(chapterId));
        using var batches = Batches();
        using var db = new MakiDbContext(Options(meanwhile));

        var result = await Controller(db, batches).Retry(id, CancellationToken.None);

        Assert.True(meanwhile.Fired);
        Assert.Contains("error.chapter.alreadyQueued", JsonSerializer.Serialize(Assert.IsType<ConflictObjectResult>(result).Value));
        var row = Row(id);
        Assert.Equal(QueueStatus.Failed, row.Status);
        Assert.Equal("error.download.network", row.ErrorKey);
    }

    /// <summary>Runs <paramref name="sql"/> on the same connection just before the first write to the queue table.</summary>
    private sealed class BeforeQueueWrite(string sql) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await RunAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await RunAsync(command, cancellationToken);
            return result;
        }

        private async Task RunAsync(DbCommand command, CancellationToken ct)
        {
            if (Fired || !command.CommandText.Contains("UPDATE \"DownloadQueue\"", StringComparison.Ordinal))
            {
                return;
            }

            Fired = true;
            await using var other = command.Connection!.CreateCommand();
            other.Transaction = command.Transaction;
            other.CommandText = sql;
            await other.ExecuteNonQueryAsync(ct);
        }
    }
}
