using Maki.Api.Services;
using Maki.Core.Entities;

namespace Maki.Api.Tests;

/// <summary>
/// The hero's Last pages strip and Home's reading map. The strip must start where Continue reading
/// resumes and never show a page you have not read; the map's unread cells must be exactly the set
/// Home's "N left" counts.
/// </summary>
public class ReadingTrailServiceTests : IDisposable
{
    private static readonly DateTime Base = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private ReadingTrailService Service()
    {
        var context = _db.NewContext();
        return new ReadingTrailService(context, new ContinueReadingService(context));
    }

    private static Func<int, CancellationToken, Task<int?>> Lengths(int pages = 20) =>
        (_, _) => Task.FromResult<int?>(pages);

    private int SeedChapter(int seriesId, decimal? number, bool onDisk = true, string language = "en")
    {
        using var db = _db.NewContext();
        int? fileId = null;
        if (onDisk)
        {
            var file = new ChapterFile { SeriesId = seriesId, RelativePath = $"{seriesId}-{number}-{language}.cbz", DateAdded = Base };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            fileId = file.Id;
        }

        var chapter = new Chapter
        {
            SeriesId = seriesId,
            Number = number,
            IsOneShot = number is null,
            Language = language,
            ChapterFileId = fileId,
        };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return chapter.Id;
    }

    private void SeedProgress(int seriesId, int chapterId, int pageIndex, bool completed, DateTime updatedAt, int pageCount = 20, DateTime? unreadAt = null)
    {
        using var db = _db.NewContext();
        db.ChapterProgress.Add(new ChapterProgress
        {
            UserId = 1,
            SeriesId = seriesId,
            ChapterId = chapterId,
            PageIndex = pageIndex,
            PageCount = pageCount,
            Completed = completed,
            UnreadAt = unreadAt,
            StartedAt = updatedAt,
            UpdatedAt = updatedAt,
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Last_pages_start_at_the_resume_page_and_cross_into_the_finished_chapter_before()
    {
        var series = _db.SeedSeries("Black but Pure White");
        var ten = SeedChapter(series, 10);
        var eleven = SeedChapter(series, 11);
        SeedProgress(series, ten, 0, true, Base);
        SeedProgress(series, eleven, 1, false, Base.AddHours(1));

        var result = await Service().LastPagesAsync(series, 5, Lengths(98), CancellationToken.None);

        Assert.NotNull(result);
        Assert.False(result.Finished);
        Assert.Equal(eleven, result.ChapterId);
        Assert.Equal(1, result.Page);
        Assert.Equal(
            [(eleven, 1, true), (eleven, 0, false), (ten, 97, false), (ten, 96, false), (ten, 95, false)],
            result.Pages.Select(p => (p.ChapterId, p.Page, p.Here)));
        Assert.Equal("Ch.10", result.Pages[2].ChapterLabel);
    }

    [Fact]
    public async Task A_finished_chapter_ends_the_strip_on_its_last_page_and_never_shows_the_next()
    {
        var series = _db.SeedSeries("Vagabond");
        var done = SeedChapter(series, 120);
        SeedChapter(series, 121);
        SeedProgress(series, done, 0, true, Base, pageCount: 30);

        var result = await Service().LastPagesAsync(series, 3, (_, _) => Task.FromResult<int?>(null), CancellationToken.None);

        Assert.NotNull(result);
        Assert.True(result.Finished);
        Assert.Equal(done, result.ChapterId);
        Assert.Equal([(29, true), (28, false), (27, false)], result.Pages.Select(p => (p.Page, p.Here)));
    }

    [Fact]
    public async Task Last_pages_stop_at_a_chapter_that_was_never_finished()
    {
        var series = _db.SeedSeries("Skipped");
        SeedChapter(series, 1);
        var two = SeedChapter(series, 2);
        SeedProgress(series, two, 2, false, Base);

        var result = await Service().LastPagesAsync(series, 9, Lengths(), CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal([2, 1, 0], result.Pages.Select(p => p.Page));
        Assert.All(result.Pages, p => Assert.Equal(two, p.ChapterId));
    }

    [Fact]
    public async Task Last_pages_resume_where_continue_reading_does_not_at_a_newer_finished_chapter()
    {
        var series = _db.SeedSeries("Vinland");
        var partRead = SeedChapter(series, 142);
        var later = SeedChapter(series, 143);
        SeedProgress(series, partRead, 16, false, Base);
        SeedProgress(series, later, 0, true, Base.AddHours(1));

        var result = await Service().LastPagesAsync(series, 2, Lengths(44), CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(partRead, result.ChapterId);
        Assert.Equal(16, result.Page);
    }

    [Fact]
    public async Task Nothing_read_or_only_tombstones_give_no_last_pages()
    {
        var series = _db.SeedSeries("Untouched");
        var one = SeedChapter(series, 1);
        Assert.Null(await Service().LastPagesAsync(series, 9, Lengths(), CancellationToken.None));

        SeedProgress(series, one, 0, false, Base, unreadAt: Base);
        Assert.Null(await Service().LastPagesAsync(series, 9, Lengths(), CancellationToken.None));
    }

    [Fact]
    public async Task A_finished_chapter_whose_file_is_gone_gives_no_last_pages()
    {
        var series = _db.SeedSeries("Removed");
        var gone = SeedChapter(series, 1, onDisk: false);
        SeedProgress(series, gone, 0, true, Base);

        Assert.Null(await Service().LastPagesAsync(series, 9, Lengths(), CancellationToken.None));
    }

    [Fact]
    public async Task Another_languages_copy_of_a_walked_chapter_is_skipped()
    {
        var series = _db.SeedSeries("Two languages");
        var oneEn = SeedChapter(series, 1);
        SeedChapter(series, 2, language: "es");
        var twoEn = SeedChapter(series, 2);
        SeedProgress(series, oneEn, 0, true, Base);
        SeedProgress(series, twoEn, 0, true, Base.AddHours(1));

        var result = await Service().LastPagesAsync(series, 4, Lengths(2), CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal([twoEn, twoEn, oneEn, oneEn], result.Pages.Select(p => p.ChapterId));
    }

    [Fact]
    public async Task The_reading_map_holds_read_chapters_and_the_unread_ones_on_disk_only()
    {
        var series = _db.SeedSeries("Map");
        var one = SeedChapter(series, 1);
        var two = SeedChapter(series, 2, onDisk: false);
        var three = SeedChapter(series, 3);
        var four = SeedChapter(series, 4);
        SeedChapter(series, 5, onDisk: false);
        SeedProgress(series, one, 0, true, Base);
        SeedProgress(series, two, 0, true, Base);
        SeedProgress(series, three, 5, false, Base);

        var map = await Service().ReadingMapAsync(series, CancellationToken.None);
        var next = await new ContinueReadingService(_db.NewContext()).NextForAsync(series, CancellationToken.None);

        Assert.NotNull(map);
        Assert.Equal(
            [(one, true), (two, true), (three, false), (four, false)],
            map.Chapters.Select(c => (c.Id, c.Read)));
        Assert.Equal(next!.UnreadChapters, map.Chapters.Count(c => !c.Read));
    }

    [Fact]
    public async Task The_reading_map_draws_two_read_copies_of_one_chapter_as_one_cell()
    {
        var series = _db.SeedSeries("Copies");
        var en = SeedChapter(series, 1);
        var es = SeedChapter(series, 1, language: "es");
        SeedProgress(series, en, 0, true, Base);
        SeedProgress(series, es, 0, true, Base);

        var map = await Service().ReadingMapAsync(series, CancellationToken.None);

        Assert.NotNull(map);
        Assert.Single(map.Chapters);
    }

    [Fact]
    public async Task An_unknown_series_has_no_map()
    {
        Assert.Null(await Service().ReadingMapAsync(999, CancellationToken.None));
    }
}
