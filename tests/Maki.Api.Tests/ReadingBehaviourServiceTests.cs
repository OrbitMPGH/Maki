using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Data.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// How somebody reads, rather than what. Most of these are about the two signals that mean
/// "unknown" rather than a value: a zero <c>ReadSeconds</c> is an untimed read, and a zero
/// <c>PageCount</c> is a Kavita import that knows what was read but not when.
/// </summary>
public class ReadingBehaviourServiceTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    /// <summary>No stored zone, so day boundaries land in UTC and the dates below are predictable.</summary>
    private sealed class UtcSettingsStore : IUserSettingsStore
    {
        public Task<string?> GetAsync(int userId, string key, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public Task SetAsync(int userId, string key, string? value, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private ReadingBehaviourService Service() => new(
        _db.ScopeFactory(),
        new UtcSettingsStore(),
        NullLogger<ReadingBehaviourService>.Instance);

    private int SeedSeries(string title = "Series", IncognitoMode incognito = IncognitoMode.Off) =>
        _db.SeedSeries(title, configure: s => s.Incognito = incognito);

    /// <summary>
    /// Seeds <paramref name="downloaded"/> chapters on disk and completes the first
    /// <paramref name="read"/> of them.
    /// </summary>
    private void Seed(
        int seriesId,
        int downloaded,
        int read,
        int readSeconds = 300,
        int pageCount = 20,
        DateTime? at = null,
        int userId = 1,
        bool bulkMarked = false)
    {
        using var db = _db.NewContext();
        var files = new List<ChapterFile>(downloaded);
        for (var i = 1; i <= downloaded; i++)
        {
            files.Add(new ChapterFile { SeriesId = seriesId, RelativePath = $"{seriesId}-{i}.cbz", DateAdded = Now });
        }

        if (files.Count > 0)
        {
            db.ChapterFiles.AddRange(files);
            db.SaveChanges();
        }

        var chapters = new List<Chapter>(downloaded);
        for (var i = 0; i < files.Count; i++)
        {
            chapters.Add(new Chapter { SeriesId = seriesId, Number = i + 1, ChapterFileId = files[i].Id });
        }

        if (chapters.Count > 0)
        {
            db.Chapters.AddRange(chapters);
            db.SaveChanges();
        }

        var readCount = Math.Min(read, chapters.Count);
        for (var i = 0; i < readCount; i++)
        {
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = userId,
                SeriesId = seriesId,
                ChapterId = chapters[i].Id,
                PageCount = pageCount,
                Completed = true,
                ReadSeconds = readSeconds,
                StartedAt = at ?? Now,
                UpdatedAt = at ?? Now,
                CompletedAt = at ?? Now,
                BulkMarked = bulkMarked
            });
        }

        if (readCount > 0)
        {
            db.SaveChanges();
        }
    }

    private Task<ReadingBehaviour> BehaviourAsync(int userId = 1) =>
        Service().GetAsync(new TestCurrentUser(userId), refresh: true);

    private void SetStatus(int seriesId, ReadingStatus status)
    {
        using var db = _db.NewContext();
        // Reading a chapter already made the row.
        var state = db.UserSeriesStates.IgnoreQueryFilters().SingleOrDefault(s => s.UserId == 1 && s.SeriesId == seriesId);
        if (state is null)
        {
            state = new UserSeriesState { UserId = 1, SeriesId = seriesId };
            db.UserSeriesStates.Add(state);
        }

        state.Status = status;
        state.UpdatedAt = Now;
        db.SaveChanges();
    }

    [Fact]
    public async Task Finish_rate_is_finished_against_finished_and_stopped()
    {
        for (var i = 0; i < 4; i++)
        {
            Seed(SeedSeries($"Finished {i}"), downloaded: 5, read: 5);
        }

        for (var i = 0; i < 5; i++)
        {
            Seed(SeedSeries($"Quiet {i}"), downloaded: 20, read: 4);
        }

        Seed(SeedSeries("Reading"), downloaded: 20, read: 4, at: DateTime.UtcNow.AddDays(-2));

        var nine = await BehaviourAsync();
        Assert.Equal(10, nine.SeriesStarted);
        Assert.Equal(4, nine.SeriesFinished);
        Assert.Null(nine.FinishRate); // nine finished or stopped is one too few

        Seed(SeedSeries("Quiet 5"), downloaded: 20, read: 4);

        Assert.Equal(0.4, (await BehaviourAsync()).FinishRate);
    }

    [Theory]
    [InlineData(29, false)]
    [InlineData(30, true)]
    [InlineData(31, true)]
    public async Task A_series_has_gone_quiet_after_thirty_days_without_reading(int daysAgo, bool quiet)
    {
        Seed(SeedSeries("Part read"), downloaded: 20, read: 5, at: DateTime.UtcNow.AddDays(-daysAgo));

        var behaviour = await BehaviourAsync();

        Assert.Equal(quiet ? 1 : 0, behaviour.SeriesQuiet);
        Assert.Equal(quiet ? 0 : 1, behaviour.SeriesReading);
        Assert.Equal(quiet ? 1 : 0, behaviour.Abandoned.Count);
        Assert.Equal(quiet ? 0.25 : null, behaviour.MedianStopPoint);
        Assert.Equal(quiet ? 1 : 0, behaviour.StopPointHistogram.Sum());
    }

    [Fact]
    public async Task A_half_read_chapter_keeps_a_series_from_going_quiet()
    {
        var seriesId = SeedSeries("Picked up again");
        Seed(seriesId, downloaded: 20, read: 5);
        using (var db = _db.NewContext())
        {
            var next = db.Chapters.Where(c => c.SeriesId == seriesId).OrderBy(c => c.Number).Skip(5).First();
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = 1, SeriesId = seriesId, ChapterId = next.Id, PageIndex = 3, PageCount = 20,
                StartedAt = DateTime.UtcNow.AddDays(-1), UpdatedAt = DateTime.UtcNow.AddDays(-1)
            });
            db.SaveChanges();
        }

        var behaviour = await BehaviourAsync();

        Assert.Empty(behaviour.Abandoned);
        Assert.Equal(1, behaviour.SeriesReading);
    }

    [Fact]
    public async Task A_bulk_tick_does_not_make_a_quiet_series_current()
    {
        var seriesId = SeedSeries("Ticked later");
        Seed(seriesId, downloaded: 20, read: 5);
        using (var db = _db.NewContext())
        {
            var next = db.Chapters.Where(c => c.SeriesId == seriesId).OrderBy(c => c.Number).Skip(5).First();
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = 1, SeriesId = seriesId, ChapterId = next.Id, Completed = true, BulkMarked = true,
                StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow
            });
            db.SaveChanges();
        }

        Assert.Equal(Now, Assert.Single((await BehaviourAsync()).Abandoned).LastReadAt);
    }

    /// <summary>One more chapter of a seeded series, read elsewhere and brought in by a sync.</summary>
    private void Sync(int seriesId, int chapter, DateTime at)
    {
        using var db = _db.NewContext();
        db.ChapterProgress.Add(new ChapterProgress
        {
            UserId = 1, SeriesId = seriesId, ChapterId = db.Chapters.Single(c => c.SeriesId == seriesId && c.Number == chapter).Id,
            Completed = true, BulkMarked = true, External = true, StartedAt = at, UpdatedAt = at, CompletedAt = at
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Reading_synced_from_elsewhere_keeps_a_series_current_after_the_first_day_of_syncing()
    {
        var kept = SeedSeries("Went on in Kavita");
        var old = SeedSeries("Came in with the first sync");
        Seed(kept, downloaded: 20, read: 3);
        Seed(old, downloaded: 20, read: 3);
        var firstSync = DateTime.UtcNow.AddDays(-10);
        Sync(kept, 4, firstSync);
        Sync(old, 4, firstSync);
        Sync(kept, 5, DateTime.UtcNow.AddDays(-1));

        var behaviour = await BehaviourAsync();

        Assert.Equal(old, Assert.Single(behaviour.Abandoned).SeriesId);
        Assert.Equal(1, behaviour.SeriesReading);
    }

    [Theory]
    [InlineData(5, false, false)]
    [InlineData(35, false, true)]
    [InlineData(5, true, true)]
    public async Task Waiting_for_a_chapter_is_not_having_stopped(int arrivedDaysAgo, bool replaced, bool quiet)
    {
        var seriesId = SeedSeries("Bimonthly");
        Seed(seriesId, downloaded: 20, read: 19);
        using (var db = _db.NewContext())
        {
            var last = db.Chapters.Where(c => c.SeriesId == seriesId).OrderBy(c => c.Number).Last().ChapterFileId;
            var file = db.ChapterFiles.Single(f => f.Id == last);
            file.DateAdded = DateTime.UtcNow.AddDays(-arrivedDaysAgo);
            // A better copy of a chapter that was there all along.
            file.ReplacedAtUtc = replaced ? file.DateAdded : null;
            db.SaveChanges();
        }

        var behaviour = await BehaviourAsync();

        Assert.Equal(quiet ? 1 : 0, behaviour.SeriesQuiet);
        Assert.Equal(quiet ? 0 : 1, behaviour.SeriesReading);
    }

    [Fact]
    public async Task A_first_chapter_left_half_read_counts_as_reading()
    {
        Seed(SeedSeries("Finished"), downloaded: 5, read: 5);
        var seriesId = SeedSeries("Just opened");
        Seed(seriesId, downloaded: 20, read: 0);
        using (var db = _db.NewContext())
        {
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = 1, SeriesId = seriesId, ChapterId = db.Chapters.First(c => c.SeriesId == seriesId).Id,
                PageIndex = 3, PageCount = 20, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.SaveChanges();
        }

        Assert.Equal(1, (await BehaviourAsync()).SeriesReading);

        SetStatus(seriesId, ReadingStatus.Dropped);
        Assert.Equal(0, (await BehaviourAsync()).SeriesReading);
    }

    [Fact]
    public async Task Marking_a_series_dropped_takes_it_off_the_quiet_list_but_not_out_of_the_stops()
    {
        var dropped = SeedSeries("Dropped");
        Seed(dropped, downloaded: 20, read: 5);
        Seed(SeedSeries("Quiet"), downloaded: 20, read: 10);

        // One service throughout: the cached answer must not outlive the change.
        var service = Service();
        Assert.Equal(2, (await service.GetAsync(new TestCurrentUser(1), refresh: false)).SeriesQuiet);

        SetStatus(dropped, ReadingStatus.Dropped);
        var behaviour = await service.GetAsync(new TestCurrentUser(1), refresh: false);

        var quiet = Assert.Single(behaviour.Abandoned);
        Assert.Equal(("Quiet", 10), (quiet.Title, quiet.ChaptersLeft));
        var gone = Assert.Single(behaviour.Dropped!);
        Assert.Equal(("Dropped", 15), (gone.Title, gone.ChaptersLeft));
        Assert.Equal(1, behaviour.SeriesQuiet);
        Assert.Equal(0, behaviour.SeriesReading);
        Assert.Equal(2, behaviour.StopPointHistogram.Sum());
        Assert.Equal(0.375, behaviour.MedianStopPoint);
    }

    [Fact]
    public async Task Every_quiet_series_is_listed()
    {
        for (var i = 0; i < 5; i++)
        {
            Seed(SeedSeries($"Quiet {i}"), downloaded: 20, read: 4);
        }

        Assert.Equal(5, (await BehaviourAsync()).Abandoned.Count);
    }

    [Fact]
    public async Task Stop_point_is_how_far_into_the_ones_they_gave_up_on()
    {
        Seed(SeedSeries("Dropped"), downloaded: 20, read: 5);

        // A quarter in. The finished series is not part of this: it has no stop point.
        Seed(SeedSeries("Finished"), downloaded: 3, read: 3);

        Assert.Equal(0.25, (await BehaviourAsync()).MedianStopPoint!.Value, 5);
    }

    [Fact]
    public async Task A_single_chapter_sampled_is_not_an_abandonment()
    {
        // One of forty is a look, not a verdict, so it must not drag the stop point toward zero.
        Seed(SeedSeries("Sampled"), downloaded: 40, read: 1);

        var behaviour = await BehaviourAsync();

        Assert.Null(behaviour.MedianStopPoint);
        Assert.Empty(behaviour.Abandoned);
    }

    [Fact]
    public async Task Untimed_reads_never_count_as_fast_reading()
    {
        // Kavita imports and OPDS fetches carry no time. Scored as zero seconds they would report a
        // reader who finishes a chapter instantly.
        Seed(SeedSeries("Imported"), downloaded: 20, read: 20, readSeconds: 0, pageCount: 0);

        var behaviour = await BehaviourAsync();

        Assert.Null(behaviour.MedianSecondsPerChapter);
        Assert.Equal(0, behaviour.TimedChapters);
        // The read itself still counts: the import knows what was read.
        Assert.Equal(20, behaviour.ChaptersRead);
        Assert.Equal(1, behaviour.SeriesFinished);
    }

    [Fact]
    public async Task Pace_needs_enough_timed_chapters_to_be_worth_reporting()
    {
        Seed(SeedSeries("Few"), downloaded: 4, read: 4, readSeconds: 240);

        var behaviour = await BehaviourAsync();

        Assert.Equal(4, behaviour.TimedChapters);
        Assert.Null(behaviour.MedianSecondsPerChapter); // under the floor
    }

    [Fact]
    public async Task Pace_is_a_median_so_one_tab_left_open_does_not_move_it()
    {
        var seriesId = SeedSeries("Paced");
        Seed(seriesId, downloaded: 12, read: 12, readSeconds: 300);

        // One chapter left open for three hours.
        using (var db = _db.NewContext())
        {
            var row = db.ChapterProgress.First(p => p.SeriesId == seriesId);
            row.ReadSeconds = 10_800;
            db.SaveChanges();
        }

        Assert.Equal(300, (await BehaviourAsync()).MedianSecondsPerChapter);
    }

    [Fact]
    public async Task Imports_never_become_the_biggest_day()
    {
        // A whole back catalogue stamped with one date would otherwise be a reading day for ever.
        Seed(SeedSeries("Imported"), downloaded: 50, read: 50, readSeconds: 0, pageCount: 0);
        Seed(SeedSeries("Actually read"), downloaded: 3, read: 3, at: Now);

        var behaviour = await BehaviourAsync();

        Assert.Equal(3, behaviour.BiggestDayCount);
        Assert.Equal(1, behaviour.ReadingDays);
    }

    [Fact]
    public async Task Bulk_marked_chapters_never_become_the_biggest_day()
    {
        Seed(SeedSeries("Ticked"), downloaded: 30, read: 30, readSeconds: 0, at: Now, bulkMarked: true);
        Seed(SeedSeries("Actually read"), downloaded: 2, read: 2, at: Now.AddDays(-3));

        var behaviour = await BehaviourAsync();

        Assert.Equal(2, behaviour.BiggestDayCount);
        Assert.Equal(1, behaviour.ReadingDays);
    }

    [Fact]
    public async Task Untimed_opds_reads_still_make_reading_days()
    {
        Seed(SeedSeries("Streamed"), downloaded: 4, read: 4, readSeconds: 0, at: Now);

        var behaviour = await BehaviourAsync();

        Assert.Equal(4, behaviour.BiggestDayCount);
        Assert.Equal(1, behaviour.ReadingDays);
    }

    [Fact]
    public async Task A_re_read_does_not_move_a_chapter_to_a_new_day()
    {
        var seriesId = SeedSeries("Reread");
        Seed(seriesId, downloaded: 3, read: 3, at: Now.AddDays(-10));

        using (var db = _db.NewContext())
        {
            foreach (var row in db.ChapterProgress.Where(p => p.SeriesId == seriesId))
            {
                row.UpdatedAt = Now;
            }

            db.SaveChanges();
        }

        var behaviour = await BehaviourAsync();

        Assert.Equal(new DateOnly(2026, 6, 5), behaviour.BiggestDay);
    }

    [Fact]
    public async Task Biggest_day_counts_chapters_finished_that_day()
    {
        Seed(SeedSeries("Monday"), downloaded: 2, read: 2, at: Now);
        Seed(SeedSeries("Tuesday"), downloaded: 7, read: 7, at: Now.AddDays(1));

        var behaviour = await BehaviourAsync();

        Assert.Equal(7, behaviour.BiggestDayCount);
        Assert.Equal(new DateOnly(2026, 6, 16), behaviour.BiggestDay);
        Assert.Equal(2, behaviour.ReadingDays);
    }

    [Fact]
    public async Task Savoured_and_devoured_rank_by_pace()
    {
        Seed(SeedSeries("Slow"), downloaded: 6, read: 6, readSeconds: 900);
        Seed(SeedSeries("Quick"), downloaded: 6, read: 6, readSeconds: 120);

        var behaviour = await BehaviourAsync();

        Assert.Equal("Slow", behaviour.Savoured[0].Title);
        Assert.Equal("Quick", behaviour.Devoured[0].Title);
        Assert.Equal(900, behaviour.Savoured[0].Measure);
        Assert.Equal(120, behaviour.Devoured[0].Measure);
    }

    [Fact]
    public async Task A_series_near_the_usual_pace_is_neither_slow_nor_fast()
    {
        Seed(SeedSeries("Usual"), downloaded: 12, read: 12, readSeconds: 300);
        Seed(SeedSeries("A little slower"), downloaded: 4, read: 4, readSeconds: 330);
        Seed(SeedSeries("A little faster"), downloaded: 4, read: 4, readSeconds: 270);
        Seed(SeedSeries("Slow"), downloaded: 4, read: 4, readSeconds: 400);

        var behaviour = await BehaviourAsync();

        Assert.Equal("Slow", Assert.Single(behaviour.Savoured).Title);
        Assert.Empty(behaviour.Devoured);
    }

    [Theory]
    [InlineData(false, 6)]
    [InlineData(true, 3)]
    public async Task Slow_series_take_the_place_of_missing_fast_ones(bool anyFast, int named)
    {
        Seed(SeedSeries("Usual"), downloaded: 60, read: 60, readSeconds: 300);
        for (var i = 0; i < 7; i++)
        {
            Seed(SeedSeries($"Slow {i}"), downloaded: 4, read: 4, readSeconds: 900 + i);
        }

        if (anyFast)
        {
            Seed(SeedSeries("Quick"), downloaded: 4, read: 4, readSeconds: 100);
        }

        var behaviour = await BehaviourAsync();

        Assert.Equal(named, behaviour.Savoured.Count);
        Assert.Equal(anyFast ? 1 : 0, behaviour.Devoured.Count);
    }

    [Fact]
    public async Task Pace_is_judged_against_the_median_of_the_series_own_format()
    {
        var strip = SeedSeries("Usual strip");
        var quickStrip = SeedSeries("Quick strip");
        using (var db = _db.NewContext())
        {
            foreach (var series in db.Series.Where(s => s.Id == strip || s.Id == quickStrip))
            {
                series.Type = SeriesTypes.Manhwa;
            }

            db.SaveChanges();
        }

        Seed(strip, downloaded: 12, read: 12, readSeconds: 600);
        Seed(quickStrip, downloaded: 4, read: 4, readSeconds: 450);
        Seed(SeedSeries("Usual manga"), downloaded: 12, read: 12, readSeconds: 300);

        var behaviour = await BehaviourAsync();

        // Slower than any manga here, and still quick for a strip.
        Assert.Empty(behaviour.Savoured);
        Assert.Equal("Quick strip", Assert.Single(behaviour.Devoured).Title);
        Assert.All(behaviour.PaceByFormat!, f => Assert.Empty(f.Savoured));
    }

    [Fact]
    public async Task Fully_incognito_reading_is_invisible_here_too()
    {
        Seed(SeedSeries("Secret", IncognitoMode.Full), downloaded: 10, read: 10);

        var behaviour = await BehaviourAsync();

        Assert.Equal(0, behaviour.ChaptersRead);
        Assert.Equal(0, behaviour.SeriesStarted);
    }

    [Fact]
    public async Task Another_users_reading_never_leaks_in()
    {
        var other = _db.SeedUser("other");
        Seed(SeedSeries("Theirs"), downloaded: 10, read: 10, userId: other);

        Assert.Equal(0, (await BehaviourAsync()).ChaptersRead);
        Assert.Equal(10, (await BehaviourAsync(other)).ChaptersRead);
    }

    [Fact]
    public async Task No_reading_answers_with_nulls_rather_than_zeroes()
    {
        SeedSeries("Untouched");

        var behaviour = await BehaviourAsync();

        // "No answer" and "the answer is zero" are different, and a reader who has read nothing has
        // not finished 0% of what they started.
        Assert.Null(behaviour.FinishRate);
        Assert.Null(behaviour.MedianSecondsPerChapter);
        Assert.Null(behaviour.BiggestDayCount);
        Assert.Empty(behaviour.Savoured);
    }
    [Fact]
    public async Task Stop_point_histogram_keeps_every_stopped_series()
    {
        Seed(SeedSeries("Sampled"), downloaded: 40, read: 1);   // 2.5%: bucket 0
        Seed(SeedSeries("Quarter"), downloaded: 20, read: 5);   // 25%: bucket 2
        Seed(SeedSeries("Nearly"), downloaded: 10, read: 9);    // 90%: bucket 9
        Seed(SeedSeries("Finished"), downloaded: 3, read: 3);   // not unfinished

        var histogram = (await BehaviourAsync()).StopPointHistogram;

        Assert.Equal(10, histogram.Count);
        Assert.Equal([1, 0, 1, 0, 0, 0, 0, 0, 0, 1], histogram);
    }

    [Fact]
    public async Task Measure_carries_the_number_behind_the_value()
    {
        Seed(SeedSeries("Slow"), downloaded: 6, read: 6, readSeconds: 900);
        Seed(SeedSeries("Dropped"), downloaded: 20, read: 7);

        var behaviour = await BehaviourAsync();

        Assert.Equal(900, behaviour.Savoured[0].Measure);
        Assert.Equal(0.35, behaviour.Abandoned.Single(a => a.Title == "Dropped").Measure, 5);
    }

    [Fact]
    public async Task Named_user_overload_reads_that_user_under_their_folder_grants()
    {
        var other = _db.SeedUser("other", Maki.Core.Security.MakiPermission.None, allRootFolders: false);
        var granted = SeedSeries("Granted");
        var hidden = SeedSeries("Hidden");
        using (var db = _db.NewContext())
        {
            db.UserRootFolders.Add(new Maki.Data.Identity.UserRootFolder
            {
                UserId = other, RootFolderId = db.Series.Single(s => s.Id == granted).RootFolderId
            });
            db.SaveChanges();
        }

        Seed(granted, downloaded: 4, read: 4, userId: other);
        Seed(hidden, downloaded: 4, read: 4, userId: other);

        var service = Service();
        Assert.Equal(4, (await service.GetAsync(other, allRootFolders: false, refresh: false)).ChaptersRead);
        Assert.Equal(8, (await service.GetAsync(other, allRootFolders: true, refresh: false)).ChaptersRead);
    }

    [Fact]
    public async Task Revoked_folder_grant_is_not_served_from_the_cache()
    {
        var other = _db.SeedUser("other", Maki.Core.Security.MakiPermission.None, allRootFolders: false);
        var granted = SeedSeries("Granted");
        using (var db = _db.NewContext())
        {
            db.UserRootFolders.Add(new Maki.Data.Identity.UserRootFolder
            {
                UserId = other, RootFolderId = db.Series.Single(s => s.Id == granted).RootFolderId
            });
            db.SaveChanges();
        }

        Seed(granted, downloaded: 4, read: 4, userId: other);

        var service = Service();
        Assert.Equal(4, (await service.GetAsync(other, allRootFolders: false, refresh: false)).ChaptersRead);

        using (var db = _db.NewContext())
        {
            db.UserRootFolders.RemoveRange(db.UserRootFolders.Where(g => g.UserId == other));
            db.SaveChanges();
        }

        Assert.Equal(0, (await service.GetAsync(other, allRootFolders: false, refresh: false)).ChaptersRead);
    }
}
