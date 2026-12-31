using System.Reflection;
using System.Text.Json;
using Maki.Api.Auth;
using Maki.Api.Controllers;
using Maki.Api.Dtos;
using Maki.Api.Hubs;
using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Indexers;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>The queue one series at a time: its order against the workers', Download next and its Undo, moving and removing.</summary>
public class QueueSeriesTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = T0;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CountingEvents() : EventBroadcaster(null!, null!)
    {
        public int Reordered { get; private set; }

        public override Task QueueReordered(int seriesId)
        {
            Reordered++;
            return Task.CompletedTask;
        }
    }

    private readonly TestDb _db;
    private readonly Clock _clock = new();
    private readonly FakeAppSettings _settings = new();
    private readonly DownloadPauseService _pauses;
    private readonly DownloadQueueService _queue;
    private readonly QueueSeriesOrder _order;
    private readonly QueueSeriesList _list;
    private readonly DownloadBatchNotifier _batches;
    private readonly RemovedQueueRows _removed;
    private readonly CountingEvents _events = new();
    private int _place;

    public QueueSeriesTests() : this(new TestDb())
    {
    }

    private QueueSeriesTests(TestDb db)
    {
        _db = db;
        _pauses = new DownloadPauseService(_settings, _clock);
        _queue = new DownloadQueueService(
            _db.ScopeFactory(), _clock, Sources.SingleChapterResolver(null, "a"), NullLogger<DownloadQueueService>.Instance, _pauses);
        _order = new QueueSeriesOrder(_db.ScopeFactory(), _queue, _pauses, _clock);
        _list = new QueueSeriesList(
            _queue, _pauses, new DownloadQueueEta(_db.ScopeFactory(), _clock, _settings, _pauses), _order, _clock);
        _batches = new DownloadBatchNotifier(
            new RecordingNotifications(), new RecordingInbox(), new TestLocalizer(), new TestUserLocaleResolver(), _clock,
            NullLogger<DownloadBatchNotifier>.Instance);
        _removed = new RemovedQueueRows(_clock);
    }

    public void Dispose()
    {
        _batches.Dispose();
        _db.Dispose();
    }

    private QueueSeriesController Controller(MakiDbContext? db = null) => new(
        new TestLocalizer(), db ?? _db.NewContext(), _list, _order, _queue, _events, NullLogger<QueueSeriesController>.Instance);

    private QueueSeriesRemoval Removal() => new(_db.NewContext(), _queue, _batches, _removed);

    private int Series(string title, params string[] sources) => _db.SeedSeries(title, mappings:
        [.. (sources.Length == 0 ? ["a"] : sources).Select((name, i) => new SourceMapping
        {
            SourceName = name, SourceSeriesId = "s", Url = $"https://{name}.test", Priority = i + 1, Enabled = true,
        })]);

    /// <summary>Queues one row per number at the end of the queue and answers their ids.</summary>
    private List<int> Queue(int seriesId, IEnumerable<decimal> numbers, QueuePriority priority = QueuePriority.Low,
        QueueStatus status = QueueStatus.Queued, string source = "a", DateTime? nextAttempt = null)
    {
        using var db = _db.NewContext();
        var mapping = db.SourceMappings.Single(m => m.SeriesId == seriesId && m.SourceName == source).Id;
        var ids = new List<int>();
        foreach (var number in numbers)
        {
            var item = new DownloadQueueItem
            {
                SeriesId = seriesId, Chapter = new Chapter { SeriesId = seriesId, Number = number, Language = "en", Wanted = true },
                Protocol = AcquisitionProtocol.Scraper, Status = status, SourceMappingId = mapping, SortOrder = ++_place,
                Priority = priority, QueuedAt = T0.UtcDateTime, NextAttempt = nextAttempt,
            };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            ids.Add(item.Id);
        }

        return ids;
    }

    private int[] Chapters(int seriesId, int from, int to)
    {
        using var db = _db.NewContext();
        var chapters = Numbers(from, to).Select(n => new Chapter { SeriesId = seriesId, Number = n, Language = "en" }).ToList();
        db.Chapters.AddRange(chapters);
        db.SaveChanges();
        return chapters.Select(c => c.Id).ToArray();
    }

    private static IEnumerable<decimal> Numbers(int from, int to) => Enumerable.Range(from, to - from + 1).Select(n => (decimal)n);

    private int Release(int seriesId, AcquisitionProtocol protocol, QueueStatus status, params int[] standsFor) =>
        Release(seriesId, protocol, status, "Volume 1", standsFor);

    private int Release(int seriesId, AcquisitionProtocol protocol, QueueStatus status, string title, int[] standsFor)
    {
        using var db = _db.NewContext();
        var item = new DownloadQueueItem
        {
            SeriesId = seriesId, Protocol = protocol, Status = status, Title = title, SortOrder = ++_place, QueuedAt = T0.UtcDateTime,
            SourceMappingId = protocol == AcquisitionProtocol.Direct ? db.SourceMappings.First(m => m.SeriesId == seriesId).Id : null,
            ReleaseInfoJson = JsonSerializer.Serialize(new ReleaseInfo("g", title, "a", null, RequestedChapterIds: standsFor)),
        };
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }

    private async Task<QueueSeriesPageDto> Page(MakiDbContext? db = null)
    {
        await using var context = db ?? _db.NewContext();
        return await _list.BuildAsync(context, CancellationToken.None);
    }

    private async Task<QueueSeriesDto> Entry(int seriesId) => (await Page()).Series.Single(s => s.SeriesId == seriesId);

    /// <summary>Claims until nothing is left and answers the series in the order each was first reached.</summary>
    private async Task<List<int>> ClaimedSeries()
    {
        var series = new List<int>();
        while (await _queue.ClaimNextAsync() is { } id)
        {
            using var db = _db.NewContext();
            series.Add(db.DownloadQueue.Single(q => q.Id == id).SeriesId);
        }

        return series.Distinct().ToList();
    }

    private List<(int Id, QueuePriority, int)> Places()
    {
        using var db = _db.NewContext();
        return db.DownloadQueue.OrderBy(q => q.Id).Select(q => new { q.Id, q.Priority, q.SortOrder }).ToList()
            .Select(q => (q.Id, q.Priority, q.SortOrder)).ToList();
    }

    [Fact]
    public async Task The_series_stand_in_the_order_the_workers_reach_them()
    {
        var backlog = Series("Backlog");
        var release = Series("Release");
        var early = Series("Early access first");
        var normal = Series("Normal");
        Queue(backlog, Numbers(1, 3));
        Queue(early, [10], QueuePriority.High, QueueStatus.Waiting, nextAttempt: T0.UtcDateTime.AddDays(1));
        Queue(early, [9]);
        Queue(normal, Numbers(1, 2), QueuePriority.Normal);
        Queue(release, [50], QueuePriority.High);
        Queue(release, [51]);

        var listed = (await Page()).Series.Select(s => s.SeriesId).ToList();

        Assert.Equal(await ClaimedSeries(), listed);
    }

    [Fact]
    public async Task Ranges_fold_neighbours_and_leave_gaps_open()
    {
        var series = Series("Gaps");
        Queue(series, [1, 2, 2.5m, 3, 7, 8.5m, 12]);

        var entry = await Entry(series);

        Assert.Equal([new(1, 3), new(7, 7), new(8.5m, 8.5m), new(12, 12)], entry.Ranges);
        Assert.Equal((7, 0), (entry.Chapters, entry.MoreRanges));
    }

    [Fact]
    public void Chapters_released_in_parts_are_one_range()
    {
        Assert.Equal([new(0.1m, 3.2m), new(5.2m, 5.2m)], QueueSeriesList.Ranges([0.1m, 0.2m, 1.1m, 1.2m, 1.3m, 2.1m, 3.1m, 3.2m, 5.2m]));
    }

    [Fact]
    public async Task Sources_are_counted_most_first()
    {
        var series = Series("Two sources", "a", "b");
        Queue(series, [1], source: "b");
        Queue(series, Numbers(2, 4));

        Assert.Equal([new("a", 3), new("b", 1)], (await Entry(series)).Sources);
    }

    [Fact]
    public async Task A_volume_counts_as_the_chapters_it_stands_for()
    {
        var series = Series("Volume");
        Release(series, AcquisitionProtocol.Direct, QueueStatus.Queued, Chapters(series, 1, 5));

        var entry = await Entry(series);
        Assert.Equal((5, 0, 1), (entry.Chapters, entry.Releases, entry.Waiting));
        Assert.Equal([new(1, 5)], entry.Ranges);
        Assert.Equal(5, (await Page()).Waiting);
        Assert.True(entry.Movable);
        Assert.Equal(0, entry.Removable);
    }

    [Fact]
    public async Task A_series_that_only_waits_for_volumes_names_them()
    {
        var series = Series("Eminence");
        Release(series, AcquisitionProtocol.Direct, QueueStatus.Queued, "The Eminence in Shadow v05 (Digital)", Chapters(series, 1, 6));

        var one = await Entry(series);
        Assert.Equal([new(5, 5)], one.Volumes);
        Assert.Equal(6, one.InPlaceOf);

        Release(series, AcquisitionProtocol.Direct, QueueStatus.Queued, "The Eminence in Shadow v07 (Digital)", Chapters(series, 13, 18));
        Release(series, AcquisitionProtocol.Direct, QueueStatus.Queued, "The Eminence in Shadow v06 (Digital)", Chapters(series, 7, 12));
        Release(series, AcquisitionProtocol.Direct, QueueStatus.Queued, "The Eminence in Shadow v10 (Digital)", Chapters(series, 30, 31));

        var several = await Entry(series);
        Assert.Equal([new(5, 7), new(10, 10)], several.Volumes);
        Assert.Equal(20, several.InPlaceOf);
    }

    [Theory]
    [InlineData("chapter")]
    [InlineData("torrent")]
    [InlineData("unnumbered")]
    public async Task A_series_that_waits_for_more_than_volumes_keeps_its_chapters(string beside)
    {
        var series = Series("Mixed");
        Release(series, AcquisitionProtocol.Direct, QueueStatus.Queued, "Mixed v01", Chapters(series, 1, 6));
        if (beside == "chapter")
        {
            Queue(series, [7]);
        }
        else if (beside == "torrent")
        {
            Release(series, AcquisitionProtocol.Torrent, QueueStatus.Queued);
        }
        else
        {
            Release(series, AcquisitionProtocol.Direct, QueueStatus.Queued, "Mixed Artbook", Chapters(series, 7, 7));
        }

        var entry = await Entry(series);
        Assert.Empty(entry.Volumes);
        Assert.Equal(0, entry.InPlaceOf);
        Assert.Equal(1, entry.Ranges[0].From);
    }

    [Fact]
    public async Task Every_status_has_its_place()
    {
        var running = Series("Running");
        foreach (var status in QueueStages.Running)
        {
            Queue(running, [(decimal)(int)status], status: status);
        }

        Queue(running, [90]);
        var torrent = Series("Torrent");
        Release(torrent, AcquisitionProtocol.Torrent, QueueStatus.Queued);
        var resolving = Series("Resolving");
        Queue(resolving, [1], status: QueueStatus.Resolving);
        var limited = Series("Limited");
        Queue(limited, [1], status: QueueStatus.RateLimited, nextAttempt: T0.UtcDateTime.AddMinutes(5));
        var failed = Series("Failed");
        Queue(failed, [1], status: QueueStatus.Failed);
        var parked = Series("Parked");
        Release(parked, AcquisitionProtocol.Torrent, QueueStatus.AwaitingImport);
        var done = Series("Done");
        Queue(done, [1], status: QueueStatus.Completed);
        Queue(done, [2], status: QueueStatus.Cancelled);

        var page = await Page();

        Assert.Equal(5, page.Running.Count);
        // The torrent is queued as Normal, the others as Low.
        Assert.Equal([running, torrent, resolving, limited, parked, failed], page.Series.Select(s => s.SeriesId));
        Assert.DoesNotContain(page.Series, s => s.SeriesId == done);
        Assert.Equal("client", page.Series.Single(s => s.SeriesId == torrent).Wait!.Kind);
        Assert.False(page.Series.Single(s => s.SeriesId == torrent).Movable);
        Assert.Equal("resolving", page.Series.Single(s => s.SeriesId == resolving).Wait!.Kind);
        var wait = page.Series.Single(s => s.SeriesId == limited).Wait!;
        Assert.Equal(("rateLimited", "a", T0.UtcDateTime.AddMinutes(5)), (wait.Kind, wait.Source, wait.Until!.Value));
        Assert.Equal((0, 1), (page.Series.Single(s => s.SeriesId == failed).Waiting, page.Series.Single(s => s.SeriesId == failed).Failed));
        Assert.Equal(1, page.Series.Single(s => s.SeriesId == parked).Review);
        Assert.Equal(4, page.Waiting);
    }

    [Fact]
    public async Task A_pause_on_the_series_is_said_and_the_rest_still_runs()
    {
        var held = Series("Held");
        var free = Series("Free");
        Queue(held, [1]);
        Queue(free, [1]);
        await _pauses.PauseSeriesAsync(held, null);

        var entry = await Entry(held);
        Assert.Equal(("series", true), (entry.Hold, entry.Paused));
        Assert.Null(entry.Wait);
        Assert.Null((await Entry(free)).Hold);
    }

    [Fact]
    public async Task What_a_pause_holds_has_no_time_left_though_a_chapter_still_finishes()
    {
        var series = Series("Finishing");
        foreach (var id in Queue(series, Numbers(1, 6), status: QueueStatus.Completed))
        {
            using var db = _db.NewContext();
            var row = db.DownloadQueue.Single(q => q.Id == id);
            (row.PagesTotal, row.StartedAt, row.CompletedAt) = (20, T0.UtcDateTime.AddHours(-1), T0.UtcDateTime.AddMinutes(-55));
            db.SaveChanges();
        }

        Queue(series, [7], status: QueueStatus.Downloading);
        Queue(series, [8]);
        await _pauses.PauseAsync(null, null);

        var paused = await Page();
        Assert.Null(paused.QueueSeconds);
        Assert.Equal(("all", (double?)null), (paused.Series.Single().Hold, paused.Series.Single().Seconds));

        await _pauses.ResumeAsync(null);
        _clock.Now += TimeSpan.FromMinutes(5);
        Assert.NotNull((await Entry(series)).Seconds);
    }

    [Fact]
    public async Task Download_next_goes_before_every_class_and_says_so()
    {
        var release = Series("Release");
        var backlog = Series("Backlog");
        Queue(release, Numbers(1, 2), QueuePriority.High);
        var mine = Queue(backlog, Numbers(1, 3));

        var result = await _order.NextAsync(backlog);

        Assert.Equal(3, result!.Moved);
        var page = await Page();
        Assert.Equal([backlog, release], page.Series.Select(s => s.SeriesId));
        Assert.Equal([backlog], page.Series.Where(s => s.Next).Select(s => s.SeriesId));
        Assert.Equal(mine[0], await _queue.ClaimNextAsync());
        Assert.Equal(mine[1], await _queue.ClaimNextAsync());
        Assert.False((await Entry(backlog)).Next);
    }

    [Fact]
    public async Task Workers_taking_rows_while_it_is_pressed_keep_what_they_took()
    {
        // A connection for each side, as in the app.
        var file = Path.Combine(Path.GetTempPath(), $"maki-queue-race-{Guid.NewGuid():N}.db");
        using var separate = new QueueSeriesTests(new TestDb(file, connectionPerContext: true));
        await separate.TakeRowsWhileItIsPressed();
    }

    private async Task TakeRowsWhileItIsPressed()
    {
        var other = Series("Other");
        var mine = Series("Mine");
        Queue(other, Numbers(1, 12));
        Queue(mine, Numbers(1, 12));

        for (var round = 0; round < 4; round++)
        {
            var claims = Enumerable.Range(0, 3).Select(_ => Task.Run(() => _queue.ClaimNextAsync())).ToList();
            var next = Task.Run(() => _order.NextAsync(round % 2 == 0 ? mine : other));
            await Task.WhenAll(claims);
            await next;

            using var db = _db.NewContext();
            var taken = claims.Select(c => c.Result!.Value).ToList();
            Assert.Equal(3, taken.Distinct().Count());
            // Moving a row never puts one a worker has back in line.
            Assert.Equal((round + 1) * 3, db.DownloadQueue.Count(q => q.Status == QueueStatus.FetchingPages));
            Assert.All(db.DownloadQueue.Where(q => taken.Contains(q.Id)).ToList(), q => Assert.NotNull(q.StartedAt));
        }
    }

    [Fact]
    public async Task Pressed_for_a_second_series_only_that_one_says_next()
    {
        var a = Series("A");
        var b = Series("B");
        var c = Series("C");
        Queue(a, [1]);
        Queue(b, [1]);
        Queue(c, [1]);

        await _order.NextAsync(b);
        await _order.NextAsync(c);

        var page = await Page();
        Assert.Equal([c, b, a], page.Series.Select(s => s.SeriesId));
        Assert.Equal([c], page.Series.Where(s => s.Next).Select(s => s.SeriesId));

        // Once the second has gone, the first is next again.
        Assert.NotNull(await _queue.ClaimNextAsync());
        Assert.Equal([b], (await Page()).Series.Where(s => s.Next).Select(s => s.SeriesId));
    }

    [Fact]
    public async Task The_mark_stands_back_while_a_reader_s_chapters_lead()
    {
        var asked = Series("Asked");
        var read = Series("Read");
        Queue(asked, Numbers(1, 2));
        var next = Queue(read, [1]);
        await _order.NextAsync(asked);

        // What ReadingAwareQueueBump writes.
        using (var db = _db.NewContext())
        {
            var row = db.DownloadQueue.Single(q => q.Id == next[0]);
            row.Priority = QueuePriority.High;
            row.SortOrder = db.DownloadQueue.Min(q => q.SortOrder) - 1;
            db.SaveChanges();
        }

        Assert.DoesNotContain((await Page()).Series, s => s.Next);
        Assert.Equal(next[0], await _queue.ClaimNextAsync());
        Assert.True((await Entry(asked)).Next);
    }

    [Fact]
    public async Task Undo_puts_order_and_classes_back_as_they_were()
    {
        var a = Series("A");
        var b = Series("B");
        Queue(a, Numbers(1, 3), QueuePriority.High);
        Queue(b, [1], QueuePriority.Normal);
        Queue(b, Numbers(2, 4));
        var before = Places();

        var next = await _order.NextAsync(b);
        Assert.NotEqual(before, Places());
        var undone = await _order.UndoAsync(next!.Undo);

        Assert.Equal(4, undone!.Restored);
        Assert.Equal(before, Places());
        Assert.False((await Entry(b)).Next);
        Assert.Null(await _order.UndoAsync(next.Undo));
    }

    [Fact]
    public async Task Undo_leaves_what_started_and_what_came_since_alone()
    {
        var a = Series("A");
        var b = Series("B");
        Queue(a, Numbers(1, 2));
        Queue(b, Numbers(1, 3));
        var before = Places();
        var next = await _order.NextAsync(b);
        var started = await _queue.ClaimNextAsync();
        var came = Queue(a, [3], QueuePriority.High).Single();
        var now = Places();

        Assert.Equal(2, (await _order.UndoAsync(next!.Undo))!.Restored);

        var after = Places();
        Assert.Equal(now.Single(p => p.Id == started), after.Single(p => p.Id == started));
        Assert.Equal(now.Single(p => p.Id == came), after.Single(p => p.Id == came));
        Assert.Equal(before.Where(p => p.Id != started), after.Where(p => p.Id != started && p.Id != came));
    }

    [Fact]
    public async Task Undoing_the_first_of_two_leaves_the_second_in_front()
    {
        var a = Series("A");
        var b = Series("B");
        var c = Series("C");
        Queue(a, [1]);
        Queue(b, [1]);
        Queue(c, [1]);
        var first = await _order.NextAsync(b);
        await _order.NextAsync(c);

        await _order.UndoAsync(first!.Undo);

        Assert.Equal([c, a, b], (await Page()).Series.Select(s => s.SeriesId));
    }

    [Fact]
    public async Task Download_next_resumes_a_paused_series_and_undo_pauses_it_again()
    {
        var series = Series("Paused");
        Queue(series, [1]);
        var until = T0.UtcDateTime.AddHours(2);
        await _pauses.PauseSeriesAsync(series, until);

        var next = await _order.NextAsync(series);

        Assert.True(next!.Resumed);
        Assert.Empty((await _pauses.ActiveAsync()).PausedSeries);
        Assert.True((await _order.UndoAsync(next.Undo))!.Paused);
        Assert.Equal(until, (await _pauses.ActiveAsync()).PausedSeries[series].Until);
    }

    [Fact]
    public async Task Undo_does_not_bring_back_a_pause_that_would_be_over()
    {
        var series = Series("Paused");
        Queue(series, [1]);
        await _pauses.PauseSeriesAsync(series, T0.UtcDateTime.AddHours(2));
        var next = await _order.NextAsync(series);
        _clock.Now = T0.AddHours(3);

        Assert.False((await _order.UndoAsync(next!.Undo))!.Paused);
        Assert.Empty((await _pauses.ActiveAsync()).PausedSeries);
    }

    [Fact]
    public async Task Moving_passes_one_series_and_takes_its_class()
    {
        var a = Series("A");
        var b = Series("B");
        var c = Series("C");
        Queue(a, Numbers(1, 2), QueuePriority.High);
        Queue(b, Numbers(1, 2));
        Queue(c, Numbers(1, 2));

        await Controller().Move(c, new QueueMoveDto(true), CancellationToken.None);
        Assert.Equal([a, c, b], (await Page()).Series.Select(s => s.SeriesId));
        await Controller().Move(c, new QueueMoveDto(true), CancellationToken.None);
        Assert.Equal([c, a, b], (await Page()).Series.Select(s => s.SeriesId));
        await Controller().Move(c, new QueueMoveDto(true), CancellationToken.None);
        Assert.Equal([c, a, b], (await Page()).Series.Select(s => s.SeriesId));
        await Controller().Move(a, new QueueMoveDto(false), CancellationToken.None);

        var listed = (await Page()).Series.Select(s => s.SeriesId).ToList();
        Assert.Equal([c, b, a], listed);
        Assert.Equal(3, _events.Reordered);
        Assert.Equal(listed, await ClaimedSeries());
    }

    [Fact]
    public async Task Moving_passes_over_what_waits_in_the_download_client()
    {
        var a = Series("A");
        var torrent = Series("Torrent");
        var b = Series("B");
        Queue(a, [1], QueuePriority.Normal);
        Release(torrent, AcquisitionProtocol.Torrent, QueueStatus.Queued);
        Queue(b, [1]);
        Assert.Equal([a, torrent, b], (await Page()).Series.Select(s => s.SeriesId));

        await Controller().Move(b, new QueueMoveDto(true), CancellationToken.None);
        var listed = (await Page()).Series.Select(s => s.SeriesId).ToList();
        Assert.True(listed.IndexOf(b) < listed.IndexOf(a));

        await Controller().Move(b, new QueueMoveDto(false), CancellationToken.None);
        listed = (await Page()).Series.Select(s => s.SeriesId).ToList();
        Assert.True(listed.IndexOf(a) < listed.IndexOf(b));
    }

    [Fact]
    public async Task A_move_keeps_the_place_an_undo_goes_back_to()
    {
        var a = Series("A");
        var b = Series("B");
        var c = Series("C");
        var d = Series("D");
        Queue(a, Numbers(1, 2));
        Queue(b, Numbers(1, 2));
        Queue(c, Numbers(1, 2));
        Queue(d, Numbers(1, 2));
        var next = await _order.NextAsync(c);

        await Controller().Move(b, new QueueMoveDto(true), CancellationToken.None);
        Assert.Equal([c, b, a, d], (await Page()).Series.Select(s => s.SeriesId));
        await _order.UndoAsync(next!.Undo);

        Assert.Equal([b, a, c, d], (await Page()).Series.Select(s => s.SeriesId));
    }

    [Fact]
    public async Task Removing_a_series_leaves_what_runs_and_can_be_undone()
    {
        var series = Series("Long", "a", "b");
        var running = Queue(series, [1], status: QueueStatus.Downloading).Single();
        Queue(series, Numbers(2, 600));
        Queue(series, [601], status: QueueStatus.Failed, source: "b");
        var release = Release(series, AcquisitionProtocol.Torrent, QueueStatus.Queued);
        var before = Places().Select(p => (p.Item2, p.Item3)).Order().ToList();

        var removed = await Removal().RemoveAsync(series, CancellationToken.None);

        Assert.Equal(600, removed.Removed);
        Assert.Equal([running, release], Places().Select(p => p.Id));

        var restored = await Removal().RestoreAsync(series, removed.Undo!.Value, CancellationToken.None);

        Assert.Equal((600, 0), (restored!.Restored, restored.Skipped));
        Assert.Equal(before, Places().Select(p => (p.Item2, p.Item3)).Order());
        Assert.Equal(1, (await Entry(series)).Failed);
        Assert.Null(await Removal().RestoreAsync(series, removed.Undo.Value, CancellationToken.None));
    }

    [Fact]
    public async Task Undoing_a_remove_skips_chapters_queued_again_or_gone()
    {
        var series = Series("Again");
        Queue(series, Numbers(1, 4));
        var removed = await Removal().RemoveAsync(series, CancellationToken.None);
        using (var db = _db.NewContext())
        {
            var chapters = db.Chapters.Where(c => c.SeriesId == series).OrderBy(c => c.Number).ToList();
            db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = series, ChapterId = chapters[0].Id, QueuedAt = T0.UtcDateTime });
            db.Chapters.Remove(chapters[1]);
            db.SaveChanges();
        }

        var restored = await Removal().RestoreAsync(series, removed.Undo!.Value, CancellationToken.None);

        Assert.Equal((2, 2), (restored!.Restored, restored.Skipped));
        Assert.Equal(3, (await Entry(series)).Waiting);
    }

    [Fact]
    public async Task Undoing_a_remove_leaves_out_a_failure_that_was_queued_again()
    {
        var series = Series("Failed");
        Queue(series, Numbers(1, 2), status: QueueStatus.Failed);
        var removed = await Removal().RemoveAsync(series, CancellationToken.None);
        using (var db = _db.NewContext())
        {
            var chapter = db.Chapters.OrderBy(c => c.Number).First(c => c.SeriesId == series);
            db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = series, ChapterId = chapter.Id, QueuedAt = T0.UtcDateTime });
            db.SaveChanges();
        }

        var restored = await Removal().RestoreAsync(series, removed.Undo!.Value, CancellationToken.None);

        Assert.Equal((1, 1), (restored!.Restored, restored.Skipped));
        var entry = await Entry(series);
        Assert.Equal((1, 1), (entry.Waiting, entry.Failed));
    }

    [Fact]
    public async Task The_search_gets_the_series_past_the_end_of_the_list()
    {
        const int count = QueueSeriesList.MaxSeries + 3;
        var root = Series("First");
        using (var db = _db.NewContext())
        {
            var folder = db.Series.Single(s => s.Id == root).RootFolderId;
            db.DownloadQueue.AddRange(Enumerable.Range(1, count).Select(i => new DownloadQueueItem
            {
                Series = new Series { Title = $"Series {i}", SortTitle = $"series {i}", FolderName = $"Series {i}", RootFolderId = folder },
                Status = QueueStatus.Queued, SortOrder = i, QueuedAt = T0.UtcDateTime,
            }));
            db.SaveChanges();
        }

        var listed = (await Controller().List(CancellationToken.None)).Value!;
        var all = (await Controller().List(CancellationToken.None, all: true)).Value!;

        Assert.Equal((QueueSeriesList.MaxSeries, count), (listed.Series.Count, listed.Total));
        Assert.Equal((count, count), (all.Series.Count, all.Total));
        Assert.Equal($"Series {count}", all.Series[^1].Title);
    }

    /// <summary>A file of the series with a replacement on its way, as Health queues it.</summary>
    private (int File, int Repair) Repair(int seriesId, int queueItemId)
    {
        using var db = _db.NewContext();
        var file = new HealthFile
        {
            SeriesId = seriesId, RootFolderId = db.Series.Single(s => s.Id == seriesId).RootFolderId, RelativePath = $"{queueItemId}.cbz", Version = "v",
        };
        db.HealthFiles.Add(file);
        db.SaveChanges();
        var repair = new HealthOperation { Kind = "repair", Status = "downloading", FileId = file.Id, Version = "v" };
        db.HealthOperations.Add(repair);
        db.SaveChanges();
        db.DownloadQueue.Single(q => q.Id == queueItemId).HealthOperationId = repair.Id;
        db.SaveChanges();
        return (file.Id, repair.Id);
    }

    private string StatusOf(int repair)
    {
        using var db = _db.NewContext();
        return db.HealthOperations.Single(o => o.Id == repair).Status;
    }

    private async Task CancelAbandoned()
    {
        await using var db = _db.NewContext();
        await HealthOperationService.CancelAbandonedAsync(db, CancellationToken.None);
    }

    [Fact]
    public async Task Removing_repairs_ends_them_and_undo_lets_them_go_on()
    {
        var series = Series("Repairs");
        var other = Series("Other");
        var rows = Queue(series, Numbers(1, 2));
        var repairs = rows.Select(id => Repair(series, id)).ToList();
        var untouched = Repair(other, Queue(other, [1]).Single());

        var removed = await Removal().RemoveAsync(series, CancellationToken.None);
        await CancelAbandoned();

        Assert.All(repairs, r => Assert.Equal("cancelled", StatusOf(r.Repair)));
        Assert.Equal("downloading", StatusOf(untouched.Repair));

        // Somebody asked for the second file again meanwhile, so its first repair has lost its turn.
        using (var db = _db.NewContext())
        {
            db.HealthOperations.Add(new HealthOperation { Kind = "repair", Status = "review", FileId = repairs[1].File, Version = "v" });
            db.SaveChanges();
        }

        var restored = await Removal().RestoreAsync(series, removed.Undo!.Value, CancellationToken.None);
        await CancelAbandoned();

        Assert.Equal((1, 1), (restored!.Restored, restored.Skipped));
        Assert.Equal("downloading", StatusOf(repairs[0].Repair));
        Assert.Equal("cancelled", StatusOf(repairs[1].Repair));
    }

    [Fact]
    public async Task Someone_kept_to_some_folders_sees_and_changes_only_those()
    {
        var hidden = Series("Hidden");
        var seen = Series("Seen");
        Queue(hidden, Numbers(1, 2), QueuePriority.High);
        Queue(hidden, [3], status: QueueStatus.Downloading);
        Queue(seen, [1]);
        var member = _db.SeedUser("member", MakiPermission.ManageDownloadQueue, allRootFolders: false);
        using (var db = _db.NewContext())
        {
            db.UserRootFolders.Add(new UserRootFolder { UserId = member, RootFolderId = db.Series.Single(s => s.Id == seen).RootFolderId });
            db.SaveChanges();
        }

        MakiDbContext Theirs() => _db.NewContext(member, allRootFolders: false);
        var page = await Page(Theirs());

        Assert.Empty(page.Running);
        Assert.Equal([seen], page.Series.Select(s => s.SeriesId));
        Assert.Equal((1, 1), (page.Total, page.Waiting));
        Assert.IsType<NotFoundResult>(await Controller(Theirs()).Next(hidden, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await Controller(Theirs()).Move(hidden, new QueueMoveDto(false), CancellationToken.None));
        Assert.IsType<NotFoundResult>(await Controller(Theirs()).Remove(hidden, CancellationToken.None, Removal()));
        Assert.Empty((await Controller(Theirs()).Waiting(hidden, CancellationToken.None)).Value!);
        Assert.Equal(0, _events.Reordered);
    }

    [Fact]
    public async Task Download_next_with_nothing_waiting_is_refused()
    {
        var series = Series("Failed only");
        Queue(series, [1], status: QueueStatus.Failed);

        Assert.IsType<ConflictObjectResult>(await Controller().Next(series, CancellationToken.None));
        Assert.Equal(0, _events.Reordered);
    }

    [Fact]
    public void Every_change_takes_the_queue_permission_and_every_read_takes_none()
    {
        var actions = typeof(QueueSeriesController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(m => (
                m.Name,
                Reads: m.GetCustomAttributes().OfType<IActionHttpMethodProvider>().All(a => a.HttpMethods.All(v => v == "GET")),
                Policy: m.GetCustomAttribute<AuthorizeAttribute>()?.Policy))
            .ToList();

        Assert.All(actions, a => Assert.Equal(a.Reads ? null : Policies.ManageDownloadQueue, a.Policy));
        Assert.Equal(5, actions.Count(a => !a.Reads));
    }

    [Theory]
    [InlineData(-60, 0)]
    [InlineData(5, 0)]
    [InlineData(20, 15)]
    [InlineData(60, 60)]
    [InlineData(68, 75)]
    public void The_next_check_is_the_first_run_that_finds_a_series_due(int dueInMinutes, int expected)
    {
        var run = T0.UtcDateTime;

        Assert.Equal(run.AddMinutes(expected), RefreshMonitoredSeriesJob.FirstRunFor(run.AddMinutes(dueInMinutes), run));
    }

    [Fact]
    public async Task The_finished_list_has_one_run_per_series_with_the_first_unread_chapter()
    {
        var a = Series("A");
        var b = Series("B");
        Finish(a, Numbers(1, 3), T0.UtcDateTime);
        Finish(b, [7], T0.UtcDateTime.AddMinutes(1));
        Finish(a, [4], T0.UtcDateTime.AddHours(3));
        await using var db = _db.NewContext();

        var finished = await new QueueIdleReader(db, null!, null!, _clock).FinishedAsync(4, CancellationToken.None);

        Assert.Equal([a, b], finished.Select(f => f.SeriesId));
        Assert.Equal([new QueueRangeDto(4, 4)], finished[0].Ranges);
        Assert.Equal(db.Chapters.Single(c => c.SeriesId == a && c.Number == 1).Id, finished[0].ReadChapterId);
    }

    private void Finish(int seriesId, IEnumerable<decimal> numbers, DateTime at)
    {
        var ids = Queue(seriesId, numbers, status: QueueStatus.Completed);
        using var db = _db.NewContext();
        foreach (var row in db.DownloadQueue.Where(q => ids.Contains(q.Id)).ToList())
        {
            row.CompletedAt = at;
            db.Chapters.Single(c => c.Id == row.ChapterId).ChapterFile = new ChapterFile
            {
                SeriesId = seriesId, RelativePath = $"{row.Id}.cbz", Size = 1, SourceName = "a", DateAdded = at,
            };
        }

        db.SaveChanges();
    }
}
