using System.Data.Common;
using System.IO.Compression;
using Maki.Api.Configuration;
using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Reading;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>What "Catch up" on Home plays, and in which order.</summary>
public sealed class CatchUpServiceTests : IDisposable
{
    private static readonly DateTime Base = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly TestDb _db = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("maki-catch-up").FullName;

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private static DateTime Day(double days) => Base.AddDays(days);

    private int Chapter(int seriesId, decimal number, double? arrived = 0, Action<Chapter>? configure = null, int? fileId = null)
    {
        using var db = _db.NewContext();
        if (fileId is null && arrived is { } day)
        {
            var file = new ChapterFile { SeriesId = seriesId, RelativePath = $"{seriesId}-{number}.cbz", DateAdded = Day(day) };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            fileId = file.Id;
        }

        var chapter = new Chapter { SeriesId = seriesId, Number = number, ChapterFileId = fileId };
        configure?.Invoke(chapter);
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return chapter.Id;
    }

    private void Progress(int seriesId, int chapterId, double day, int? page = null, int seconds = 0, int userId = 1)
    {
        using var db = _db.NewContext();
        db.ChapterProgress.Add(new ChapterProgress
        {
            UserId = userId,
            SeriesId = seriesId,
            ChapterId = chapterId,
            PageIndex = page ?? 19,
            PageCount = 20,
            Completed = page is null,
            CompletedAt = page is null ? Day(day) : null,
            ReadSeconds = seconds,
            StartedAt = Day(day),
            UpdatedAt = Day(day),
        });
        db.SaveChanges();
    }

    /// <summary>Chapters 1 to <paramref name="read"/> finished on <paramref name="readOn"/>, all there since day 0.</summary>
    private int Series(string title, int read, double readOn, int seconds = 0, string type = SeriesTypes.Manga)
    {
        var id = _db.SeedSeries(title, configure: s => s.Type = type);
        for (var n = 1; n <= read; n++)
        {
            Progress(id, Chapter(id, n), readOn, seconds: seconds);
        }

        return id;
    }

    private void State(int seriesId, Action<UserSeriesState> set, int userId = 1)
    {
        using var db = _db.NewContext();
        var state = db.UserSeriesStates.FirstOrDefault(s => s.SeriesId == seriesId && s.UserId == userId);
        if (state is null)
        {
            db.UserSeriesStates.Add(state = new UserSeriesState { SeriesId = seriesId, UserId = userId });
        }

        set(state);
        db.SaveChanges();
    }

    private MakiDbContext Context(int userId, IInterceptor? interceptor)
    {
        if (interceptor is null)
        {
            return _db.NewContext(userId);
        }

        var scope = new DataScope();
        scope.SetUser(userId, true);
        return new MakiDbContext(
            new DbContextOptionsBuilder<MakiDbContext>(_db.Options).AddInterceptors(interceptor).Options, scope);
    }

    private static (HomeController Home, CatchUpService CatchUp) Services(MakiDbContext db, int userId)
    {
        var settings = new UserSettingsService(db, new TestCurrentUser(userId));
        var reader = new ReaderService(
            db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), null!, null!, new ReadingSessionService(db),
            NullLogger<ReaderService>.Instance);
        var covers = new CoverService(
            null!, new AppPaths(Path.Combine(Path.GetTempPath(), "maki-tests", "catch-up-accents")), new FakeAppSettings(),
            NullLogger<CoverService>.Instance);
        return (
            new HomeController(db, new ContinueReadingService(db), new CoverAccentCache(covers, NullLogger<CoverAccentCache>.Instance)),
            new CatchUpService(db, new ReadingTimeEstimateService(db), new ReadingProfileService(db, settings), reader));
    }

    private async Task<IReadOnlyList<CatchUpSeries>> ListAsync(int userId = 1)
    {
        await using var db = Context(userId, null);
        var (home, catchUp) = Services(db, userId);
        return (await home.CatchUp(catchUp, CancellationToken.None)).Value!.Series;
    }

    private async Task<HomeCatchUp?> CountAsync(int userId = 1, IInterceptor? interceptor = null)
    {
        await using var db = Context(userId, interceptor);
        var (home, catchUp) = Services(db, userId);
        var answer = await home.Reading(ct: CancellationToken.None, catchUp: catchUp);
        return Assert.IsType<HomeReadingResponse>(Assert.IsType<OkObjectResult>(answer).Value).CatchUp;
    }

    private async Task<CatchUpLeft> LeftAsync(int[] ids, int userId = 1)
    {
        await using var db = Context(userId, null);
        return await Services(db, userId).CatchUp.LeftAsync(ids, CancellationToken.None);
    }

    [Fact]
    public async Task New_chapters_come_first_then_the_chapter_left_partway_then_the_series_with_little_left()
    {
        var near = Series("Near", read: 3, readOn: 9);
        var near4 = Chapter(near, 4);
        var partway = Series("Partway", read: 1, readOn: 8);
        var partway2 = Chapter(partway, 2);
        Progress(partway, partway2, day: 8, page: 5);
        var partway3 = Chapter(partway, 3);
        var fresh = Series("Fresh", read: 2, readOn: 2);
        var fresh3 = Chapter(fresh, 3, arrived: 5);
        var fresh4 = Chapter(fresh, 4, arrived: 6);

        var list = await ListAsync();

        Assert.Equal([(fresh, "new"), (partway, "partway"), (near, "near")], list.Select(s => (s.SeriesId, s.Group)));
        Assert.Equal([fresh3, fresh4], list[0].Chapters.Select(c => c.ChapterId));
        Assert.Equal([partway2, partway3], list[1].Chapters.Select(c => c.ChapterId));
        Assert.Equal((5, 20), (list[1].Chapters[0].Page, list[1].Chapters[0].PageCount));
        Assert.Equal([near4], list[2].Chapters.Select(c => c.ChapterId));

        Assert.Equal(new HomeCatchUp(3, 2, null), await CountAsync());
    }

    [Fact]
    public async Task A_series_with_much_left_gives_only_the_chapter_left_partway()
    {
        var id = Series("Long", read: 1, readOn: 1);
        var second = Chapter(id, 2);
        Progress(id, second, day: 2, page: 5);
        for (var n = 3; n <= 40; n++)
        {
            Chapter(id, n);
        }

        Assert.Equal([second], Assert.Single(await ListAsync()).Chapters.Select(c => c.ChapterId));

        var other = Series("Longer", read: 1, readOn: 3);
        for (var n = 2; n <= 22; n++)
        {
            Chapter(other, n);
        }

        Assert.DoesNotContain(await ListAsync(), s => s.SeriesId == other);
    }

    [Fact]
    public async Task More_than_twenty_new_chapters_are_all_new()
    {
        var id = Series("Weekly", read: 2, readOn: 1);
        for (var n = 3; n <= 27; n++)
        {
            Chapter(id, n, arrived: n);
        }

        var series = Assert.Single(await ListAsync());
        Assert.Equal(("new", 25), (series.Group, series.Chapters.Count));
    }

    [Fact]
    public async Task A_missing_number_ends_the_part_of_a_series()
    {
        var id = Series("Gap", read: 2, readOn: 1);
        var third = Chapter(id, 3);
        var half = Chapter(id, 3.5m);
        Chapter(id, 4, arrived: null);
        Chapter(id, 5);

        var series = Assert.Single(await ListAsync());
        Assert.Equal([third, half], series.Chapters.Select(c => c.ChapterId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Where_numbers_start_over_the_part_goes_on_into_the_next_volume_unless_one_of_its_chapters_is_missing(bool missing)
    {
        var id = _db.SeedSeries("Seasons");
        int In(int volume, decimal number, double? arrived = 0) => Chapter(id, number, arrived, c => c.Volume = volume);
        Progress(id, In(1, 1), 1);
        var last = In(1, 2);
        var first = In(2, 1, missing ? null : 0);
        var second = In(2, 2);

        Assert.Equal(missing ? [last] : [last, first, second], Assert.Single(await ListAsync()).Chapters.Select(c => c.ChapterId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_volume_listed_in_between_and_not_there_ends_the_part(bool readElsewhere)
    {
        var id = _db.SeedSeries("Seasons");
        int In(int volume, decimal number, double? arrived = 0) => Chapter(id, number, arrived, c => c.Volume = volume);
        Progress(id, In(1, 1), 1);
        var last = In(1, 2);
        var (first, second) = (In(2, 1, null), In(2, 2, null));
        var third = In(3, 1);
        if (readElsewhere)
        {
            Progress(id, first, 1);
            Progress(id, second, 1);
        }

        var chapters = (await ListAsync()).SingleOrDefault()?.Chapters.Select(c => c.ChapterId) ?? [];
        Assert.Equal(readElsewhere ? [third] : [last], chapters);
    }

    [Fact]
    public async Task A_series_whose_very_next_chapter_is_missing_is_left_out()
    {
        var id = Series("Gap", read: 2, readOn: 1);
        Chapter(id, 3, arrived: null);
        Chapter(id, 4);

        Assert.Empty(await ListAsync());
        Assert.Null(await CountAsync());
    }

    [Fact]
    public async Task A_missing_number_no_chapter_row_names_ends_it_too()
    {
        var id = Series("Gap", read: 2, readOn: 1);
        var third = Chapter(id, 3);
        Chapter(id, 7);

        Assert.Equal([third], Assert.Single(await ListAsync()).Chapters.Select(c => c.ChapterId));
    }

    [Fact]
    public async Task A_series_read_again_follows_its_pass_and_has_nothing_new()
    {
        var id = Series("Again", read: 3, readOn: 1);
        State(id, s => s.RereadStartedAt = Day(5));
        int first;
        using (var db = _db.NewContext())
        {
            first = db.Chapters.Single(c => c.SeriesId == id && c.Number == 1).Id;
            var row = db.ChapterProgress.Single(p => p.ChapterId == first);
            row.CompletedAt = row.UpdatedAt = Day(6);
            db.SaveChanges();
        }

        var series = Assert.Single(await ListAsync());
        Assert.Equal("near", series.Group);
        Assert.Equal([2m, 3m], series.Chapters.Select(c => c.Number));

        var left = await LeftAsync([first, series.Chapters[0].ChapterId]);
        Assert.Equal([first], left.Read);
        Assert.Equal([series.Chapters[0].ChapterId], left.Left.Select(c => c.ChapterId));
    }

    [Fact]
    public async Task Hidden_shelved_and_archived_series_are_left_out()
    {
        var hidden = Series("Hidden", read: 1, readOn: 1);
        var held = Series("Held", read: 1, readOn: 1);
        var dropped = Series("Dropped", read: 1, readOn: 1);
        var archived = Series("Archived", read: 1, readOn: 1);
        var chapters = new[] { hidden, held, dropped, archived }.Select(id => Chapter(id, 2)).ToArray();
        State(hidden, s => s.HiddenFromHomeAt = Day(2));
        State(held, s => s.Status = ReadingStatus.OnHold);
        State(dropped, s => s.Status = ReadingStatus.Dropped);
        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == archived).ArchivedAt = Day(2);
            db.SaveChanges();
        }

        Assert.Empty(await ListAsync());

        // Taken off Home is not a reason to end a list under way. The other three are.
        var left = await LeftAsync(chapters);
        Assert.Equal([chapters[0]], left.Left.Select(c => c.ChapterId));
        Assert.Empty(left.Read);
    }

    [Fact]
    public async Task Each_reader_gets_their_own()
    {
        var other = _db.SeedUser("other");
        var id = Series("Shared", read: 2, readOn: 1);
        var third = Chapter(id, 3, arrived: 5);
        Progress(id, third, day: 6, page: 4, userId: other);

        Assert.Equal("new", Assert.Single(await ListAsync()).Group);
        var theirs = Assert.Single(await ListAsync(other));
        Assert.Equal(("partway", 4), (theirs.Group, theirs.Chapters[0].Page));

        Assert.Equal(0, Assert.Single((await LeftAsync([third])).Left).Page);
        Assert.Equal(4, Assert.Single((await LeftAsync([third], other)).Left).Page);
    }

    [Fact]
    public async Task Minutes_come_from_the_series_then_from_its_kind_and_count_only_the_rest()
    {
        Series("Strips", read: 3, readOn: 1, seconds: 600, type: SeriesTypes.Manhwa);
        var own = Series("Own pace", read: 3, readOn: 3, seconds: 200);
        var fourth = Chapter(own, 4);
        Progress(own, fourth, day: 4, page: 5);
        Chapter(own, 5);
        var strip = Series("New strip", read: 1, readOn: 2, type: SeriesTypes.Manhwa);
        Chapter(strip, 2, arrived: 5);

        var list = await ListAsync();

        Assert.Equal([600], list.Single(s => s.SeriesId == strip).Chapters.Select(c => c.Seconds));
        Assert.Equal([150, 200], list.Single(s => s.SeriesId == own).Chapters.Select(c => c.Seconds));
        Assert.Equal(new HomeCatchUp(2, 1, 600), await CountAsync());
    }

    [Fact]
    public async Task Without_a_pace_there_are_no_minutes()
    {
        var id = Series("Untimed", read: 2, readOn: 1);
        Chapter(id, 3, arrived: 5);

        Assert.Null(Assert.Single(await ListAsync()).Chapters[0].Seconds);
        Assert.Equal(new HomeCatchUp(1, 1, null), await CountAsync());
    }

    [Fact]
    public async Task What_was_read_since_and_what_is_gone_drop_out_of_a_list()
    {
        var id = Series("Series", read: 2, readOn: 1);
        var third = Chapter(id, 3);
        var fourth = Chapter(id, 4);
        var fifth = Chapter(id, 5);
        Progress(id, third, day: 2);
        Progress(id, fourth, day: 2, page: 7);
        using (var db = _db.NewContext())
        {
            db.Chapters.Single(c => c.Id == fifth).ChapterFileId = null;
            db.SaveChanges();
        }

        var left = await LeftAsync([third, fourth, fifth]);

        Assert.Equal([new CatchUpLeftChapter(fourth, 7, 20)], left.Left);
        Assert.Equal([third], left.Read);
    }

    [Fact]
    public async Task A_chapter_read_since_is_read_even_when_its_file_is_gone()
    {
        var id = Series("Series", read: 2, readOn: 1);
        var third = Chapter(id, 3, arrived: null);
        var fourth = Chapter(id, 4);
        Progress(id, third, day: 2);

        var left = await LeftAsync([third, fourth]);

        Assert.Equal([fourth], left.Left.Select(c => c.ChapterId));
        Assert.Equal([third], left.Read);
    }

    [Fact]
    public async Task Chapters_of_a_file_that_does_not_split_are_read_as_one()
    {
        var id = _db.SeedSeries("Volumes");
        int file;
        using (var db = _db.NewContext())
        {
            var series = db.Series.Include(s => s.RootFolder).Single(s => s.Id == id);
            series.RootFolder!.Path = _folder;
            var path = Path.Combine(_folder, "volume.cbz");
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                for (var page = 1; page <= 4; page++)
                {
                    using var entry = zip.CreateEntry($"{page:000}.png").Open();
                    entry.Write([0x89, 0x50, 0x4E, 0x47]);
                }
            }

            var row = new ChapterFile { SeriesId = id, RelativePath = "volume.cbz", DateAdded = Base, Size = new FileInfo(path).Length };
            db.ChapterFiles.Add(row);
            db.SaveChanges();
            file = row.Id;
        }

        Progress(id, Chapter(id, 1), day: 1);
        var second = Chapter(id, 2, fileId: file);
        Chapter(id, 3, fileId: file);
        Chapter(id, 4, fileId: file);

        var chapter = Assert.Single(Assert.Single(await ListAsync()).Chapters);
        Assert.Equal((second, 2m, 4m), (chapter.ChapterId, chapter.Number, chapter.EndNumber));

        // They came after chapter 1 was read, and Home counts them without opening the file.
        using (var db = _db.NewContext())
        {
            db.ChapterFiles.Single(f => f.Id == file).DateAdded = Day(5);
            db.SaveChanges();
        }

        Assert.Equal(3, (await CountAsync())!.NewChapters);
    }

    [Fact]
    public async Task The_number_of_queries_does_not_grow_with_the_library()
    {
        void Seed(int count)
        {
            for (var i = 0; i < count; i++)
            {
                var id = Series($"Series {i}", read: 1, readOn: 1, type: i % 2 == 0 ? SeriesTypes.Manga : SeriesTypes.Manhwa);
                Chapter(id, 2, arrived: 5);
            }
        }

        Seed(5);
        var few = new CommandCounter();
        Assert.Equal(5, (await CountAsync(interceptor: few))!.Series);
        Seed(495);
        var many = new CommandCounter();
        // Home offers no more than this many.
        Assert.Equal(HomeController.MaxRailItems, (await CountAsync(interceptor: many))!.Series);

        Assert.True(few.Count > 0);
        Assert.Equal(few.Count, many.Count);
    }

    public static TheoryData<string, double[], (double, double?)[], bool> Moments => new()
    {
        { "everything read, then two came", [5, 6], [(1, 0), (2, 0)], true },
        { "one of three new ones read since", [6, 7], [(2, 0), (8, 5)], true },
        { "one was there unread at the last finish", [0, 5], [(2, 0)], false },
        { "read past a backlog that arrived at once", [0.1, 0.1], [(0.05, 0), (1, 0.1)], false },
        { "the first chapters read while the rest still downloaded", [1.1, 1.2], [(1.05, 1)], false },
        { "two of a day, the first read in between", [5.2], [(2, 0), (5.1, 5)], true },
        { "marked as read in one go", [5], [(2, 0), (2, 1), (2, null)], true },
        { "a file that is gone hides what came before it", [6], [(2, 0), (6.5, null)], false },
        { "nothing finished", [6], [], false },
    };

    [Theory]
    [MemberData(nameof(Moments))]
    public void Up_to_date_means_nothing_else_was_there(string when, double[] unread, (double, double?)[] read, bool expected)
    {
        var caughtUp = CatchUpService.WasCaughtUp(
            [.. unread.Select(d => (DateTime?)Day(d))],
            [.. read.Select(r => (Day(r.Item1), r.Item2 is { } at ? Day(at) : (DateTime?)null))]);

        Assert.True(caughtUp == expected, when);
    }

    [Fact]
    public void An_unread_chapter_with_no_known_arrival_is_not_new() =>
        Assert.False(CatchUpService.WasCaughtUp([Day(5), null], [(Day(1), Day(0))]));

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }
}
