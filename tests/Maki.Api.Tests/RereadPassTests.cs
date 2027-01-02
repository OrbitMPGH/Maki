using System.IO.Compression;
using Maki.Api.Configuration;
using Maki.Api.Controllers;
using Maki.Api.Dtos;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Reading a finished series again: what is offered next, when it ends, and that nothing which asks
/// whether a chapter is read hears about it.
/// </summary>
public sealed class RereadPassTests : IDisposable
{
    /// <summary>The owner every test database starts with.</summary>
    private const int Reader1 = 1;
    private const int Pages = 3;
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly TestDb _db = new();
    private readonly ReaderArchiveCache _archives = new(NullLogger<ReaderArchiveCache>.Instance);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maki-reread-tests", Guid.NewGuid().ToString("N"));
    private readonly int _series;
    private readonly int[] _chapters;

    public RereadPassTests()
    {
        Directory.CreateDirectory(_root);
        _series = _db.SeedSeries("Reread", configure: s =>
        {
            s.Status = SeriesStatus.Completed;
            s.FolderName = "";
        });
        using var db = _db.NewContext();
        db.RootFolders.Single().Path = _root;
        db.SaveChanges();
        _chapters = [AddChapter(1), AddChapter(2), AddChapter(3)];
    }

    public void Dispose()
    {
        _db.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory is not worth failing a test over.
        }
    }

    private int AddChapter(decimal number, string language = "en", int? volume = null)
    {
        var name = $"{volume}-{number}-{language}.cbz";
        var path = Path.Combine(_root, name);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            for (var page = 0; page < Pages; page++)
            {
                using var stream = archive.CreateEntry($"{page:000}.jpg").Open();
                stream.WriteByte(0xFF);
            }
        }

        using var db = _db.NewContext();
        var chapter = new Chapter
        {
            SeriesId = _series, Number = number, Volume = volume, Language = language, Wanted = true,
            ChapterFile = new ChapterFile
            {
                SeriesId = _series, RelativePath = name, Size = new FileInfo(path).Length,
                SourceName = "Test", DateAdded = DateTime.UtcNow,
            },
        };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return chapter.Id;
    }

    private async Task SaveAsync(int chapterId, int page, int user = Reader1, int seconds = 0, DateTime? at = null)
    {
        using var db = _db.NewContext(user);
        var reader = new ReaderService(db, _archives,
            new ReadingProgressService(db, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance, new FakeAppSettings()),
            InertKavitaPusher.For(_db.ScopeFactory()), new ReadingSessionService(db), NullLogger<ReaderService>.Instance);
        var slice = await reader.SliceAsync(chapterId, None);
        await reader.SaveProgressAsync(slice!, page, null, new ReaderService.TimeReport(seconds, true), None, at);
    }

    private async Task ReadAsync(params int[] chapters)
    {
        foreach (var id in chapters)
        {
            await SaveAsync(id, Pages - 1, seconds: 60);
        }
    }

    private static CoverAccentCache Accents() => new(
        new CoverService(null!, new AppPaths(Path.Combine(Path.GetTempPath(), "maki-tests", "reread-accents")),
            new FakeAppSettings(), NullLogger<CoverService>.Instance),
        NullLogger<CoverAccentCache>.Instance);

    private SeriesRereadController Controller(int user = Reader1) =>
        new(_db.NewContext(user), new TestCurrentUser(user), new TestLocalizer());

    private async Task<int> StartAsync(int user = Reader1)
    {
        var ok = Assert.IsType<OkObjectResult>(await Controller(user).Start(_series, null, None));
        return Assert.IsType<SeriesRereadController.RereadStartedDto>(ok.Value).ChapterId;
    }

    private async Task<int?> NextAsync(bool followPass = true, int user = Reader1) =>
        (await new ContinueReadingService(_db.NewContext(user)).NextForAsync(_series, None, followPass))?.ChapterId;

    private DateTime? Started(int user = Reader1) =>
        _db.NewContext().UserSeriesStates.IgnoreQueryFilters()
            .Where(s => s.UserId == user && s.SeriesId == _series).Select(s => s.RereadStartedAt).SingleOrDefault();

    private ReadingStatus Status() =>
        _db.NewContext().UserSeriesStates.IgnoreQueryFilters().Single(s => s.UserId == Reader1 && s.SeriesId == _series).Status;

    private int Events(StatsEventType type) => _db.NewContext().StatsEvents.Count(e => e.Type == type);

    private async Task<SeriesEndingDto?> EndingAsync(int user = Reader1)
    {
        var db = _db.NewContext(user);
        return await new SeriesEndingService(db).ForAsync(
            user, db.Series.AsNoTracking().Single(s => s.Id == _series), () => Task.FromResult(false), true, None);
    }

    private void Edit(Action<MakiDbContext> change)
    {
        using var db = _db.NewContext();
        change(db);
        db.SaveChanges();
    }

    private void RemoveFile(int chapterId) => Edit(db =>
    {
        var gone = db.Chapters.Single(c => c.Id == chapterId);
        (gone.ChapterFileId, gone.FileRemovedAt) = (null, DateTime.UtcNow);
    });

    [Fact]
    public async Task Starting_offers_the_first_chapter_on_disk_and_keeps_every_read_mark()
    {
        await ReadAsync(_chapters);

        Assert.Equal(_chapters[0], await StartAsync());

        Assert.Null(await NextAsync(followPass: false));
        using var db = _db.NewContext(Reader1);
        Assert.Equal(3, await ReadCounts.Read(db).CountAsync());
        Assert.Equal(ReadingStatus.Completed, Status());
    }

    [Fact]
    public async Task Each_chapter_read_again_moves_on_without_counting_a_second_time()
    {
        await ReadAsync(_chapters);
        await StartAsync();
        var counted = Events(StatsEventType.ChaptersRead);

        await ReadAsync(_chapters[0]);

        Assert.Equal(_chapters[1], await NextAsync());
        Assert.Equal(counted, Events(StatsEventType.ChaptersRead));
        Assert.Equal(1, Events(StatsEventType.SeriesFinished));
        Assert.Equal(ReadingStatus.Completed, Status());
        Assert.Equal((1, 3), (await EndingAsync())!.Reread is { } r ? (r.Read, r.Total) : default);
    }

    [Fact]
    public async Task A_chapter_left_partway_resumes_at_its_page()
    {
        await ReadAsync(_chapters);
        await StartAsync();
        await SaveAsync(_chapters[0], 1);

        using var db = _db.NewContext(Reader1);
        var row = db.ChapterProgress.Single(p => p.ChapterId == _chapters[0]);

        Assert.True(row.Completed);
        Assert.Equal(1, ReaderService.ResumePageFor(row, Pages, Started()));
        Assert.Equal(0, ReaderService.ResumePageFor(row, Pages));

        var continued = new ReaderController(new TestLocalizer(), db, null!, null!, new ContinueReadingService(db),
            null!, null!, null!, null!, null!, null!, null!);
        var point = Assert.IsType<ContinuePointDto>(Assert.IsType<OkObjectResult>(await continued.Continue(_series, None)).Value);
        Assert.Equal((_chapters[0], 1), (point.ChapterId, point.Page));
    }

    [Fact]
    public async Task The_last_chapter_alone_does_not_end_it()
    {
        await ReadAsync(_chapters);
        await StartAsync();

        await ReadAsync(_chapters[2]);

        Assert.NotNull(Started());
        Assert.Equal(1, Events(StatsEventType.SeriesFinished));
        Assert.Equal(_chapters[0], await NextAsync());
    }

    [Fact]
    public async Task Reading_it_to_the_end_finishes_it_again_and_keeps_the_first_dates()
    {
        await ReadAsync(_chapters);
        await StartAsync();

        await ReadAsync(_chapters);

        Assert.Null(Started());
        Assert.Null(await NextAsync());
        Assert.Equal(2, Events(StatsEventType.SeriesFinished));
        var ending = (await EndingAsync())!;
        Assert.Equal(SeriesEndingDto.Finished, ending.State);
        Assert.NotNull(ending.First);
        Assert.True(ending.Last!.StartedAt >= ending.First.FinishedAt);
        Assert.Equal(180, ending.Seconds);
    }

    // Numbers that start over in each volume: chapter 3 of both volumes is one number, not one chapter.
    [Fact]
    public async Task The_first_volume_read_again_is_neither_counted_twice_nor_a_second_finish()
    {
        Edit(db => db.Chapters.ExecuteUpdate(s => s.SetProperty(c => c.Volume, 1)));
        int[] second = [AddChapter(1, volume: 2), AddChapter(2, volume: 2), AddChapter(3, volume: 2)];
        await ReadAsync([.. _chapters, .. second]);
        Assert.Equal((6, 1), (ChaptersRead(), Events(StatsEventType.SeriesFinished)));
        await StartAsync();

        await ReadAsync(_chapters);

        Assert.Equal((6, 1), (ChaptersRead(), Events(StatsEventType.SeriesFinished)));
        Assert.Equal(second[0], await NextAsync());
        Assert.Equal((3, 6), (await EndingAsync())!.Reread is { } r ? (r.Read, r.Total) : default);

        await ReadAsync(second);

        Assert.Null(Started());
        Assert.Equal((6, 2), (ChaptersRead(), Events(StatsEventType.SeriesFinished)));

        int ChaptersRead() => _db.NewContext().StatsEvents.Where(e => e.Type == StatsEventType.ChaptersRead).Sum(e => e.Value);
    }

    [Fact]
    public async Task A_finish_nobody_recorded_is_not_made_up_by_the_first_chapter_read_again()
    {
        await ReadAsync(_chapters);
        using (var db = _db.NewContext())
        {
            db.StatsEvents.Where(e => e.Type == StatsEventType.SeriesFinished).ExecuteDelete();
            db.StatsEvents.ExecuteUpdate(s => s.SetProperty(e => e.Timestamp, e => e.Timestamp.AddDays(-9)));
            db.ChapterProgress.ExecuteUpdate(s => s
                .SetProperty(p => p.StartedAt, p => p.StartedAt.AddDays(-9))
                .SetProperty(p => p.UpdatedAt, p => p.UpdatedAt.AddDays(-9))
                .SetProperty(p => p.CompletedAt, p => p.CompletedAt!.Value.AddDays(-9)));
        }

        await StartAsync();
        await ReadAsync(_chapters[0]);
        Assert.Equal(0, Events(StatsEventType.SeriesFinished));

        await ReadAsync(_chapters[1], _chapters[2]);
        Assert.Equal(1, Events(StatsEventType.SeriesFinished));
        var ending = (await EndingAsync())!;
        Assert.Null(ending.First);
        Assert.Equal(180, ending.Seconds);
    }

    [Fact]
    public async Task A_chapter_removed_from_disk_on_the_way_is_passed_over()
    {
        await ReadAsync(_chapters);
        await StartAsync();
        await ReadAsync(_chapters[0]);
        RemoveFile(_chapters[1]);

        Assert.Equal(_chapters[2], await NextAsync());
        await ReadAsync(_chapters[2]);

        Assert.Null(Started());
        Assert.Equal(2, Events(StatsEventType.SeriesFinished));
    }

    [Fact]
    public async Task With_its_last_chapter_removed_the_series_stands_finished_and_can_be_started_again()
    {
        await ReadAsync(_chapters);
        await StartAsync();
        await ReadAsync(_chapters[0], _chapters[1]);
        RemoveFile(_chapters[2]);

        Assert.Equal(SeriesEndingDto.Finished, (await EndingAsync())?.State);

        Assert.Equal(_chapters[0], await StartAsync());
        Assert.Equal((0, 2), (await EndingAsync())!.Reread is { } r ? (r.Read, r.Total) : default);
    }

    [Fact]
    public async Task A_chapter_in_two_languages_counts_once()
    {
        var copy = AddChapter(1, "de");
        await ReadAsync([copy, .. _chapters]);
        await StartAsync();
        Assert.Equal((0, 3), (await EndingAsync())!.Reread is { } before ? (before.Read, before.Total) : default);

        await ReadAsync(_chapters[0]);

        Assert.Equal((1, 3), (await EndingAsync())!.Reread is { } after ? (after.Read, after.Total) : default);
    }

    [Fact]
    public async Task A_cleanup_under_way_is_waited_for_before_a_chapter_is_offered()
    {
        await ReadAsync(_chapters);
        Task<int> starting;
        using (await SeriesLocks.SeriesAsync(_series, None))
        {
            starting = StartAsync();
            await Wait.UntilAsync(() => starting.IsCompleted || SeriesLocks.SeriesUsers(_series) >= 2,
                "The start never waited for the series.");
            RemoveFile(_chapters[0]);
        }

        Assert.Equal(_chapters[1], await starting);
    }

    [Fact]
    public async Task Cleanup_keeps_what_is_still_to_come_this_time()
    {
        await ReadAsync(_chapters);
        await StartAsync();
        await ReadAsync(_chapters[0]);

        var due = await ReadFileCleanupService.ScheduleAsync(
            _db.NewContext(), _series, new ReadFileCleanupService.Options(true, 7, KeepLast: false), None);

        Assert.Equal([_chapters[0]], due.Keys);
    }

    [Fact]
    public async Task A_series_read_in_full_incognito_gives_no_dates_and_no_time()
    {
        await ReadAsync(_chapters);
        using (var db = _db.NewContext())
        {
            db.Series.Single().Incognito = IncognitoMode.Full;
            db.SaveChanges();
        }

        await StartAsync();
        await ReadAsync(_chapters[0]);
        Assert.Equal(_chapters[1], await NextAsync());
        Assert.Null((await EndingAsync())!.First);

        await ReadAsync(_chapters[1], _chapters[2]);
        Assert.Equal(new SeriesEndingDto(SeriesEndingDto.Finished, null, null, null, null, null), await EndingAsync());
    }

    [Fact]
    public async Task Kavita_reporting_the_series_leaves_the_place_and_the_status_alone()
    {
        await ReadAsync(_chapters);
        await StartAsync();
        await ReadAsync(_chapters[0]);

        await new ReadingProgressService(_db.NewContext(), new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance)
            .TrackKavitaAsync(Reader1, 42, "Reread", _series, 3, 0, None);

        Assert.NotNull(Started());
        Assert.Equal(_chapters[1], await NextAsync());
        Assert.Equal(ReadingStatus.Completed, Status());
        Assert.Equal(1, Events(StatsEventType.SeriesFinished));
    }

    [Fact]
    public async Task An_offline_read_from_before_it_began_does_not_count()
    {
        await ReadAsync(_chapters);
        var before = DateTime.UtcNow;
        await Task.Delay(5);
        await StartAsync();

        await SaveAsync(_chapters[0], Pages - 1, at: before);

        Assert.Equal(_chapters[0], await NextAsync());
    }

    [Fact]
    public async Task Two_readers_have_a_place_each()
    {
        var other = _db.SeedUser("other");
        await ReadAsync(_chapters);
        foreach (var id in _chapters)
        {
            await SaveAsync(id, Pages - 1, other);
        }

        await StartAsync();
        await ReadAsync(_chapters[0]);

        Assert.Equal(_chapters[1], await NextAsync());
        Assert.Null(await NextAsync(user: other));
        Assert.Null(Started(other));
        Assert.Equal(SeriesEndingDto.Finished, (await EndingAsync(other))!.State);
    }

    [Fact]
    public async Task Stopping_puts_the_page_back_and_can_be_undone()
    {
        await ReadAsync(_chapters);
        await StartAsync();
        await ReadAsync(_chapters[0]);
        var began = Started();

        await Controller().Stop(_series, None);
        Assert.Null(Started());
        Assert.Null(await NextAsync());
        Assert.Equal(SeriesEndingDto.Finished, (await EndingAsync())!.State);

        await Controller().Start(_series, new SeriesRereadController.StartRereadRequest(began), None);
        Assert.Equal(began, Started());
        Assert.Equal(_chapters[1], await NextAsync());
    }

    [Fact]
    public async Task A_new_chapter_on_the_way_is_read_with_the_rest()
    {
        await ReadAsync(_chapters);
        await StartAsync();
        await ReadAsync(_chapters[0]);
        var added = AddChapter(4);

        Assert.Equal(added, await NextAsync(followPass: false));
        Assert.Equal(_chapters[1], await NextAsync());
        Assert.Equal((1, 4), (await EndingAsync())!.Reread is { } r ? (r.Read, r.Total) : default);

        await ReadAsync(_chapters[1], _chapters[2]);
        Assert.NotNull(Started());
        await ReadAsync(added);
        Assert.Null(Started());
    }

    [Fact]
    public async Task Home_puts_it_in_continue_reading_with_its_place()
    {
        await ReadAsync(_chapters);
        await StartAsync();
        await ReadAsync(_chapters[0]);
        await SaveAsync(_chapters[1], 1);

        var db = _db.NewContext(Reader1);
        var home = new HomeController(db, new ContinueReadingService(db), Accents());
        var reading = Assert.IsType<HomeReadingResponse>(Assert.IsType<OkObjectResult>(await home.Reading(ct: None)).Value);

        var item = Assert.Single(reading.ContinueReading);
        Assert.Equal((_chapters[1], 1, 2), (item.ChapterId, item.Page, item.UnreadChapters));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task Chapters_read_elsewhere_or_ticked_off_leave_the_figures_out(bool watched, bool external, bool bulk)
    {
        await ReadAsync(_chapters);
        using (var db = _db.NewContext())
        {
            var row = db.ChapterProgress.First();
            (row.Watched, row.External, row.BulkMarked) = (watched, external, bulk);
            row.CompletedAt = row.CompletedAt!.Value.AddMinutes(-1);
            db.SaveChanges();
        }

        var ending = (await EndingAsync())!;
        Assert.Equal(SeriesEndingDto.Finished, ending.State);
        Assert.Null(ending.Last);
        Assert.Null(ending.Seconds);
    }

    [Fact]
    public async Task A_listed_chapter_nobody_wants_leaves_a_finished_series_finished()
    {
        await ReadAsync(_chapters);
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter { SeriesId = _series, Number = 2.5m, Language = "en", Wanted = false });
            db.Series.Single().MonitorNewItems = NewChapterMonitorMode.None;
            db.SaveChanges();
        }

        Assert.Equal(SeriesEndingDto.Finished, (await EndingAsync())?.State);
    }

    [Fact]
    public async Task A_source_with_only_the_first_chapters_finishes_nothing_until_the_reader_says_so()
    {
        Edit(db => db.Series.Single().TotalChapters = 100);
        await ReadAsync(_chapters);
        Assert.True(_db.NewContext().ReadingStates.Single().Finished);

        Assert.Null(await EndingAsync());

        Edit(db => db.UserSeriesStates.IgnoreQueryFilters().Single(s => s.UserId == Reader1).Status = ReadingStatus.Completed);
        Assert.Equal(SeriesEndingDto.Finished, (await EndingAsync())?.State);
    }

    [Fact]
    public async Task Being_caught_up_with_a_running_series_is_not_finished()
    {
        using (var db = _db.NewContext())
        {
            db.Series.Single().Status = SeriesStatus.Ongoing;
            db.SaveChanges();
        }

        await ReadAsync(_chapters);

        Assert.Null(await EndingAsync());
    }

    [Fact]
    public async Task A_member_who_may_not_see_the_series_is_told_it_is_not_there()
    {
        var member = _db.SeedUser("member", allRootFolders: false);
        var controller = new SeriesRereadController(
            _db.NewContext(member, allRootFolders: false), new TestCurrentUser(member), new TestLocalizer());

        Assert.IsType<NotFoundResult>(await controller.Start(_series, null, None));
        Assert.IsType<NotFoundResult>(await controller.Stop(_series, None));
        Assert.IsType<NotFoundResult>(await controller.After(_series, null!, None));
        Assert.Null(Started(member));
    }
}
