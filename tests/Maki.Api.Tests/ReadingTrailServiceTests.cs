using Maki.Api.Services;
using Maki.Api.Services.Ocr;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Reading;

namespace Maki.Api.Tests;

/// <summary>
/// The hero's Last pages strip and Home's reading map. The strip must start where Continue reading
/// resumes and never show a page you have not read; the map's unread cells must be exactly the set
/// Home's "N left" counts.
/// </summary>
public class ReadingTrailServiceTests : IDisposable
{
    private static readonly DateTime Base = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // As ReadingProfileService resolves them: detection on for the global defaults, off for a profile.
    private static readonly ReaderPrefsSpec Paged = new ReaderPrefsSpec().WithAutoWebtoon(false);
    private static readonly ReaderPrefsSpec Detecting = new ReaderPrefsSpec().WithAutoWebtoon(true);
    private static readonly ReaderPrefsSpec Continuous = new ReaderPrefsSpec(Mode: ReaderPrefsSpec.ModeVertical).WithAutoWebtoon(false);

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private ReadingTrailService Service(int? userId = null)
    {
        var context = userId is { } id ? _db.NewContext(id) : _db.NewContext();
        return new ReadingTrailService(context, new ContinueReadingService(context));
    }

    private static Func<int, CancellationToken, Task<int?>> Lengths(int pages = 20) =>
        (_, _) => Task.FromResult<int?>(pages);

    private int SeedChapter(int seriesId, decimal? number, bool onDisk = true, string language = "en", (int Width, int Height)? median = null)
    {
        using var db = _db.NewContext();
        int? fileId = null;
        if (onDisk)
        {
            var file = new ChapterFile
            {
                SeriesId = seriesId,
                RelativePath = $"{seriesId}-{number}-{language}.cbz",
                DateAdded = Base,
                MedianWidth = median?.Width,
                MedianHeight = median?.Height,
            };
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

    private void SeedProgress(
        int seriesId,
        int chapterId,
        int pageIndex,
        bool completed,
        DateTime updatedAt,
        int pageCount = 20,
        DateTime? unreadAt = null,
        int userId = 1,
        bool watched = false,
        bool bulkMarked = false,
        double pageOffset = 0)
    {
        using var db = _db.NewContext();
        db.ChapterProgress.Add(new ChapterProgress
        {
            UserId = userId,
            Watched = watched,
            BulkMarked = bulkMarked,
            SeriesId = seriesId,
            ChapterId = chapterId,
            PageIndex = pageIndex,
            PageOffset = pageOffset,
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

        var result = await Service().LastPagesAsync(series, 5, Lengths(98), Paged, CancellationToken.None);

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
    public async Task Last_pages_carry_the_offset_the_reader_saved_inside_the_page()
    {
        var series = _db.SeedSeries("Black but Pure White");
        var ten = SeedChapter(series, 10);
        var eleven = SeedChapter(series, 11);
        SeedProgress(series, ten, 0, true, Base);
        SeedProgress(series, eleven, 1, false, Base.AddHours(1), pageOffset: 0.55);

        var partRead = await Service().LastPagesAsync(series, 3, Lengths(98), Paged, CancellationToken.None);
        Assert.Equal(0.55, partRead!.Offset);

        var finishedSeries = _db.SeedSeries("Finished strip");
        SeedProgress(finishedSeries, SeedChapter(finishedSeries, 1), 97, true, Base, pageOffset: 0.2);
        var done = await Service().LastPagesAsync(finishedSeries, 3, Lengths(98), Paged, CancellationToken.None);
        Assert.True(done!.Finished);
        Assert.Equal(1, done.Offset);
    }

    [Theory]
    [InlineData("continuous", 800, 1100, true)]
    [InlineData("detecting", 800, 2400, true)]
    [InlineData("detecting", 800, 1100, false)]
    [InlineData("detecting", 0, 0, false)]
    [InlineData("paged", 800, 2400, false)]
    public async Task A_series_reads_as_a_strip_when_the_reader_would_draw_it_as_one(
        string layout, int width, int height, bool strip)
    {
        var series = _db.SeedSeries("Strip or not");
        var chapter = SeedChapter(series, 1, median: width > 0 ? (width, height) : null);
        SeedProgress(series, chapter, 4, false, Base);
        var prefs = layout switch
        {
            "continuous" => Continuous,
            "detecting" => Detecting,
            _ => Paged,
        };

        var result = await Service().LastPagesAsync(series, 3, Lengths(), prefs, CancellationToken.None);

        Assert.Equal(strip, result!.Strip);
    }

    [Fact]
    public async Task A_finished_chapter_ends_the_strip_on_its_last_page_and_never_shows_the_next()
    {
        var series = _db.SeedSeries("Vagabond");
        var done = SeedChapter(series, 120);
        SeedChapter(series, 121);
        SeedProgress(series, done, 0, true, Base, pageCount: 30);

        var result = await Service().LastPagesAsync(series, 3, Lengths(30), Paged, CancellationToken.None);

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

        var result = await Service().LastPagesAsync(series, 9, Lengths(), Paged, CancellationToken.None);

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

        var result = await Service().LastPagesAsync(series, 2, Lengths(44), Paged, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(partRead, result.ChapterId);
        Assert.Equal(16, result.Page);
    }

    [Fact]
    public async Task Nothing_read_or_only_tombstones_give_no_last_pages()
    {
        var series = _db.SeedSeries("Untouched");
        var one = SeedChapter(series, 1);
        Assert.Null(await Service().LastPagesAsync(series, 9, Lengths(), Paged, CancellationToken.None));

        SeedProgress(series, one, 0, false, Base, unreadAt: Base);
        Assert.Null(await Service().LastPagesAsync(series, 9, Lengths(), Paged, CancellationToken.None));
    }

    [Fact]
    public async Task A_finished_chapter_whose_file_is_gone_gives_no_last_pages()
    {
        var series = _db.SeedSeries("Removed");
        var gone = SeedChapter(series, 1, onDisk: false);
        SeedProgress(series, gone, 0, true, Base);

        Assert.Null(await Service().LastPagesAsync(series, 9, Lengths(), Paged, CancellationToken.None));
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

        var result = await Service().LastPagesAsync(series, 4, Lengths(2), Paged, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal([twoEn, twoEn, oneEn, oneEn], result.Pages.Select(p => p.ChapterId));
    }

    [Fact]
    public async Task A_chapter_whose_archive_cannot_be_read_is_never_shown()
    {
        var series = _db.SeedSeries("Missing archive");
        var one = SeedChapter(series, 1);
        var two = SeedChapter(series, 2);
        var three = SeedChapter(series, 3);
        SeedProgress(series, one, 0, true, Base);
        SeedProgress(series, two, 0, true, Base.AddHours(1));
        SeedProgress(series, three, 4, false, Base.AddHours(2), pageCount: 30);
        Func<int, CancellationToken, Task<int?>> lengths = (id, _) => Task.FromResult<int?>(id == three ? null : 2);

        // The stored page count is no fallback: the anchor moves on to the newest finished chapter.
        var result = await Service().LastPagesAsync(series, 9, lengths, Paged, CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal(two, result.ChapterId);
        Assert.True(result.Finished);
        Assert.Equal([two, two, one, one], result.Pages.Select(p => p.ChapterId));

        // The walk back stops at an unreadable chapter.
        lengths = (id, _) => Task.FromResult<int?>(id == one ? null : 2);
        result = await Service().LastPagesAsync(series, 9, lengths, Paged, CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal(three, result.ChapterId);
        Assert.Equal([three, three, two, two], result.Pages.Select(p => p.ChapterId));

        Assert.Null(await Service().LastPagesAsync(series, 9, (_, _) => Task.FromResult<int?>(null), Paged, CancellationToken.None));
    }

    [Fact]
    public async Task The_walk_back_treats_language_copies_of_a_chapter_as_one()
    {
        var series = _db.SeedSeries("Copies walked");
        var oneEn = SeedChapter(series, 1);
        var two = SeedChapter(series, 2);
        var oneEs = SeedChapter(series, 1, language: "es");
        SeedProgress(series, oneEn, 0, true, Base);
        SeedProgress(series, two, 1, false, Base.AddHours(1));

        var result = await Service().LastPagesAsync(series, 4, Lengths(2), Paged, CancellationToken.None);

        Assert.NotNull(result);
        Assert.True(oneEs > oneEn);
        Assert.Equal([two, two, oneEn, oneEn], result.Pages.Select(p => p.ChapterId));
    }

    [Fact]
    public async Task Chapters_ticked_off_without_reading_show_no_pages()
    {
        var series = _db.SeedSeries("Ticked off");
        var one = SeedChapter(series, 1);
        var two = SeedChapter(series, 2);
        var three = SeedChapter(series, 3);
        SeedProgress(series, one, 0, true, Base);
        SeedProgress(series, two, 0, true, Base.AddHours(1), watched: true);
        SeedProgress(series, three, 0, true, Base.AddHours(2), bulkMarked: true);

        // Neither marked chapter anchors, and the walk back from one never needs them.
        var result = await Service().LastPagesAsync(series, 9, Lengths(2), Paged, CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal(one, result.ChapterId);
        Assert.Equal([one, one], result.Pages.Select(p => p.ChapterId));

        // A real read after a watched chapter stops at the watched one.
        var four = SeedChapter(series, 4);
        SeedProgress(series, four, 0, true, Base.AddHours(3));
        result = await Service().LastPagesAsync(series, 9, Lengths(2), Paged, CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal([four, four], result.Pages.Select(p => p.ChapterId));
    }

    [Fact]
    public async Task Another_readers_progress_never_shows()
    {
        var me = _db.SeedUser("me");
        var other = _db.SeedUser("other");
        var series = _db.SeedSeries("Shared");
        var one = SeedChapter(series, 1);
        var two = SeedChapter(series, 2);
        var three = SeedChapter(series, 3);
        SeedProgress(series, one, 0, true, Base, userId: me);
        SeedProgress(series, two, 0, true, Base.AddHours(1), userId: other);
        SeedProgress(series, three, 5, false, Base.AddHours(2), userId: other);

        var result = await Service(me).LastPagesAsync(series, 9, Lengths(2), Paged, CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal(one, result.ChapterId);
        Assert.True(result.Finished);
        Assert.All(result.Pages, p => Assert.Equal(one, p.ChapterId));

        var map = await Service(me).ReadingMapAsync(series, CancellationToken.None);
        Assert.NotNull(map);
        Assert.Equal([(one, true), (two, false), (three, false)], map.Chapters.Select(c => (c.Id, c.Read)));
    }

    [Fact]
    public async Task The_reading_map_marks_a_read_chapter_whose_file_is_gone()
    {
        var series = _db.SeedSeries("Gone");
        var gone = SeedChapter(series, 1, onDisk: false);
        var here = SeedChapter(series, 2);
        var copyGone = SeedChapter(series, 3, onDisk: false);
        var copyHere = SeedChapter(series, 3, language: "es");
        SeedProgress(series, gone, 0, true, Base);
        SeedProgress(series, copyGone, 0, true, Base);
        SeedProgress(series, copyHere, 0, true, Base);

        var map = await Service().ReadingMapAsync(series, CancellationToken.None);

        Assert.NotNull(map);
        Assert.Equal(
            [(gone, true, false), (here, false, true), (copyHere, true, true)],
            map.Chapters.Select(c => (c.Id, c.Read, c.OnDisk)));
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

    private void SeedCredits(
        int seriesId, int chapterId, int pageCount, int head, int tail,
        double headOffset = 0, double tailOffset = 0, int detectorVersion = CreditDetector.Version)
    {
        using var db = _db.NewContext();
        var fileId = db.Chapters.Single(c => c.Id == chapterId).ChapterFileId!.Value;
        db.ChapterCredits.Add(new ChapterCredits
        {
            ChapterId = chapterId,
            SeriesId = seriesId,
            ChapterFileId = fileId,
            FileSize = db.ChapterFiles.Single(f => f.Id == fileId).Size,
            EdgeKey = "edge",
            PageCount = pageCount,
            HeadPages = head,
            HeadOffset = headOffset,
            TailPages = tail,
            TailOffset = tailOffset,
            DetectorVersion = detectorVersion,
            TextVersion = CreditText.Version,
            OcrVersion = PageTextReader.Version,
            Judge = CreditJudge.Ocr,
            ScannedAtUtc = Base,
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Last_pages_leave_out_the_credit_pages_at_both_ends_of_each_chapter()
    {
        var series = _db.SeedSeries("Black but Pure White");
        var ten = SeedChapter(series, 10);
        var eleven = SeedChapter(series, 11);
        SeedProgress(series, ten, 0, true, Base);
        SeedProgress(series, eleven, 3, false, Base.AddHours(1));
        SeedCredits(series, ten, 20, head: 1, tail: 2);
        SeedCredits(series, eleven, 20, head: 2, tail: 1);

        var result = await Service().LastPagesAsync(series, 6, Lengths(), Paged, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal((eleven, 3), (result.ChapterId, result.Page));
        Assert.Equal(
            [(eleven, 3, true, false), (eleven, 2, false, true), (ten, 17, false, false), (ten, 16, false, false), (ten, 15, false, false), (ten, 14, false, false)],
            result.Pages.Select(p => (p.ChapterId, p.Page, p.Here, p.First)));
    }

    [Fact]
    public async Task A_stop_on_a_tail_credit_page_rings_the_last_page_shown()
    {
        var series = _db.SeedSeries("Finished on the credits");
        var chapter = SeedChapter(series, 120);
        SeedProgress(series, chapter, 19, true, Base);
        SeedCredits(series, chapter, 20, head: 0, tail: 2);

        var result = await Service().LastPagesAsync(series, 3, Lengths(), Paged, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(19, result.Page);
        Assert.Equal([(17, true), (16, false), (15, false)], result.Pages.Select(p => (p.Page, p.Here)));
    }

    [Fact]
    public async Task A_stop_inside_the_head_credits_rings_the_last_page_shown_of_the_chapter_before()
    {
        var series = _db.SeedSeries("Stopped on the banner");
        var ten = SeedChapter(series, 10);
        var eleven = SeedChapter(series, 11);
        SeedProgress(series, ten, 0, true, Base);
        SeedProgress(series, eleven, 1, false, Base.AddHours(1));
        SeedCredits(series, ten, 20, head: 0, tail: 1);
        SeedCredits(series, eleven, 20, head: 2, tail: 0);

        var result = await Service().LastPagesAsync(series, 3, Lengths(), Paged, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal((eleven, 1), (result.ChapterId, result.Page));
        Assert.Equal([(ten, 18, true), (ten, 17, false), (ten, 16, false)], result.Pages.Select(p => (p.ChapterId, p.Page, p.Here)));
    }

    [Fact]
    public async Task A_banner_fused_into_the_first_or_last_page_shown_is_marked_to_clip()
    {
        var series = _db.SeedSeries("Fused banners");
        var ten = SeedChapter(series, 10);
        var eleven = SeedChapter(series, 11);
        SeedProgress(series, ten, 0, true, Base);
        SeedProgress(series, eleven, 2, false, Base.AddHours(1));
        SeedCredits(series, ten, 20, head: 0, tail: 1, tailOffset: 0.3);
        SeedCredits(series, eleven, 20, head: 1, tail: 0, headOffset: 0.4);

        var result = await Service().LastPagesAsync(series, 4, Lengths(), Continuous, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(
            [(eleven, 2, 0d, 0d), (eleven, 1, 0.4, 0d), (ten, 18, 0d, 0.3), (ten, 17, 0d, 0d)],
            result.Pages.Select(p => (p.ChapterId, p.Page, p.ClipTop, p.ClipBottom)));
    }

    [Fact]
    public async Task A_chapter_with_no_current_stored_answer_shows_every_page()
    {
        var series = _db.SeedSeries("Not scanned");
        var ten = SeedChapter(series, 10);
        var eleven = SeedChapter(series, 11);
        var twelve = SeedChapter(series, 12);
        SeedProgress(series, ten, 0, true, Base);
        SeedProgress(series, eleven, 0, true, Base.AddHours(1));
        SeedProgress(series, twelve, 1, false, Base.AddHours(2));
        // Twelve has no row; eleven's was found under an older detector, ten's for a file with fewer pages.
        SeedCredits(series, eleven, 20, head: 1, tail: 2, detectorVersion: CreditDetector.Version - 1);
        SeedCredits(series, ten, 18, head: 1, tail: 2);

        var result = await Service().LastPagesAsync(series, 6, Lengths(), Paged, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(
            [(twelve, 1, true), (twelve, 0, false), (eleven, 19, false), (eleven, 18, false), (eleven, 17, false), (eleven, 16, false)],
            result.Pages.Select(p => (p.ChapterId, p.Page, p.Here)));
        Assert.True(result.Pages[1].First);
        Assert.All(result.Pages, p => Assert.Equal((0d, 0d), (p.ClipTop, p.ClipBottom)));
    }

    [Fact]
    public async Task Only_credit_pages_read_means_no_last_pages()
    {
        var series = _db.SeedSeries("Only the banner");
        var one = SeedChapter(series, 1);
        SeedProgress(series, one, 1, false, Base);
        SeedCredits(series, one, 20, head: 2, tail: 0);

        Assert.Null(await Service().LastPagesAsync(series, 3, Lengths(), Paged, CancellationToken.None));
    }

    [Fact]
    public async Task An_unknown_series_has_no_map()
    {
        Assert.Null(await Service().ReadingMapAsync(999, CancellationToken.None));
    }
}
