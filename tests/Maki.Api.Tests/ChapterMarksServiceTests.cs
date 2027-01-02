using System.IO.Compression;
using Maki.Api.Services;
using Maki.Api.Services.Ocr;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Parsing;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Chapter starts marked by hand on a volume whose page names say nothing: the reader opens each
/// chapter on its own pages, and every reader's place stays on the page it was on.
/// </summary>
public sealed class ChapterMarksServiceTests : IDisposable
{
    private const int Pages = 30;

    private readonly TestDb _db = new TestDb().WithDistinctSeriesIds();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maki-marks-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ReaderArchiveCache _archives = new(NullLogger<ReaderArchiveCache>.Instance);
    private readonly FakeText _text = new();
    private readonly int _alice;
    private int _volume = 1;
    private int _seriesId;
    private int _fileId;
    private Dictionary<decimal, int> _chapters = [];

    public ChapterMarksServiceTests()
    {
        _alice = _db.SeedUser("alice");
        Seed([.. Enumerable.Range(0, Pages).Select(i => $"{i:0000}.jpg")], 11, 12, 13);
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

    private sealed class FakeText : IPageTextReader
    {
        public bool Available { get; set; } = true;
        public Dictionary<byte, TextLine[]> Lines { get; } = [];

        public Task<string?> ReadAsync(byte[] image, double share, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string?> ReadBottomAsync(byte[] image, double share, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task PrepareAsync() => Task.CompletedTask;

        public Task<IReadOnlyList<TextLine>?> ReadLinesAsync(byte[] image, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TextLine>?>(Lines.GetValueOrDefault(image[0], []));
    }

    /// <summary>A volume file whose page n holds the single byte n.</summary>
    private void Seed(string[] pages, params decimal[] numbers)
    {
        Directory.CreateDirectory(Path.Combine(_root, "Shaken"));
        var relative = Path.Combine("Shaken", $"Shaken Vol.{++_volume} (Volume).cbz");
        using (var zip = ZipFile.Open(Path.Combine(_root, relative), ZipArchiveMode.Create))
        {
            for (var i = 0; i < pages.Length; i++)
            {
                using var stream = zip.CreateEntry(pages[i]).Open();
                stream.WriteByte((byte)i);
            }
        }

        using var db = _db.NewContext();
        var root = new RootFolder { Path = _root };
        db.RootFolders.Add(root);
        db.SaveChanges();
        var series = new Series { Title = "Shaken", SortTitle = "shaken", FolderName = "Shaken", RootFolderId = root.Id };
        db.Series.Add(series);
        db.SaveChanges();
        var file = new ChapterFile
        {
            SeriesId = series.Id, RelativePath = relative, SourceName = "import", DateAdded = DateTime.UtcNow,
            Size = new FileInfo(Path.Combine(_root, relative)).Length
        };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var rows = numbers.Select(n => new Chapter
        {
            SeriesId = series.Id, Number = n, Volume = 2, Language = "en", ChapterFileId = file.Id
        }).ToList();
        db.Chapters.AddRange(rows);
        db.SaveChanges();
        (_seriesId, _fileId, _chapters) = (series.Id, file.Id, rows.ToDictionary(r => r.Number!.Value, r => r.Id));
    }

    private ChapterMarksService Service(MakiDbContext db) => new(
        db, _archives, _text, new ReadingProgressService(db, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance),
        NullLogger<ChapterMarksService>.Instance);

    private async Task<ChapterMarksService.SaveResult> Save(params (decimal, int)[] starts)
    {
        await using var db = _db.NewContext(_alice);
        return await Service(db).SaveAsync(_fileId, Pages, starts, null, CancellationToken.None);
    }

    private async Task<ReaderService.ChapterSlice> Slice(decimal chapter)
    {
        var db = _db.NewContext(_alice);
        return (await Reader(db).SliceAsync(_chapters[chapter], CancellationToken.None))!;
    }

    private ReaderService Reader(MakiDbContext db) => new(db, _archives,
        new ReadingProgressService(db, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance),
        InertKavitaPusher.For(_db.ScopeFactory()), new ReadingSessionService(db), NullLogger<ReaderService>.Instance);

    private void Read(decimal chapter, int page, bool completed = false, int minute = 0, Action<ChapterProgress>? edit = null)
    {
        var at = new DateTime(2026, 12, 1, 10, minute, 0, DateTimeKind.Utc);
        using var db = _db.NewContext();
        var row = new ChapterProgress
        {
            UserId = _alice, SeriesId = _seriesId, ChapterId = _chapters[chapter], PageIndex = page, PageCount = Pages,
            Completed = completed, CompletedAt = completed ? at : null, StartedAt = at, UpdatedAt = at
        };
        edit?.Invoke(row);
        db.ChapterProgress.Add(row);
        db.SaveChanges();
    }

    /// <summary>chapter:page/count, with a * on a read one.</summary>
    private string Progress()
    {
        using var db = _db.NewContext();
        return string.Join(' ', db.ChapterProgress.IgnoreQueryFilters().Where(p => p.UserId == _alice)
            .Join(db.Chapters, p => p.ChapterId, c => c.Id, (p, c) => new { p, c.Number }).ToList().OrderBy(x => x.Number)
            .Select(x => $"{x.Number:0.#}:{x.p.PageIndex}/{x.p.PageCount}{(x.p.Completed ? "*" : "")}"));
    }

    [Fact]
    public async Task Each_chapter_opens_on_its_own_pages_once_marked()
    {
        Assert.Equal((0, Pages), ((await Slice(12)).StartPage, (await Slice(12)).PageCount));

        Assert.Equal(ChapterMarksService.SaveResult.Saved, await Save((11, 6), (12, 12), (13, 20)));

        Assert.Equal([(0, 12), (12, 8), (20, 10)],
            new[] { await Slice(11), await Slice(12), await Slice(13) }.Select(s => (s.StartPage, s.PageCount)));
        // The cover belongs to the first chapter, but the window still shows the page that was picked.
        await using var db = _db.NewContext(_alice);
        var shown = (await Service(db).GetAsync(_fileId, CancellationToken.None))!;
        Assert.Equal((ChapterMarksService.Origin.Marked, 6), (shown.From, shown.Chapters[0].Page));
    }

    [Fact]
    public async Task Marks_change_the_page_version_and_clearing_them_puts_everything_back()
    {
        var before = (await Slice(12)).MarksTag;
        await Save((11, 6), (12, 12), (13, 20));
        var marked = (await Slice(12)).MarksTag;
        await Save((11, 6), (12, 13), (13, 20));
        var moved = (await Slice(12)).MarksTag;
        await Save();

        Assert.Equal(string.Empty, before);
        Assert.Equal(3, new[] { before, marked, moved }.Distinct().Count());
        Assert.Equal((string.Empty, Pages), ((await Slice(12)).MarksTag, (await Slice(12)).PageCount));
    }

    [Fact]
    public async Task A_chapter_left_without_a_start_still_opens_the_whole_file()
    {
        await Save((11, 6), (13, 20));

        Assert.Equal((0, 20), ((await Slice(11)).StartPage, (await Slice(11)).PageCount));
        Assert.Equal((0, Pages), ((await Slice(12)).StartPage, (await Slice(12)).PageCount));
    }

    [Fact]
    public async Task Starts_that_make_no_sense_are_refused_and_change_nothing()
    {
        Assert.Equal(ChapterMarksService.SaveResult.Invalid, await Save((11, 6), (12, 6)));
        Assert.Equal(ChapterMarksService.SaveResult.Invalid, await Save((11, 6), (12, Pages)));
        Assert.Equal(ChapterMarksService.SaveResult.Invalid, await Save((11, 6), (99, 12)));
        await using var db = _db.NewContext(_alice);
        Assert.Equal(ChapterMarksService.SaveResult.FileChanged,
            await Service(db).SaveAsync(_fileId, Pages - 1, [(11, 6)], null, CancellationToken.None));
        Assert.Equal(ChapterMarksService.SaveResult.NotFound,
            await Service(db).SaveAsync(_fileId + 1000, Pages, [(11, 6)], null, CancellationToken.None));

        Assert.Null(db.ChapterFiles.Single(f => f.Id == _fileId).ChapterMarks);
    }

    [Fact]
    public async Task Starts_picked_over_marks_that_changed_since_do_not_replace_them()
    {
        async Task<string> TagAsync()
        {
            await using var db = _db.NewContext();
            return ChapterMarks.TagOf(await db.ChapterFiles.Where(f => f.Id == _fileId).Select(f => f.ChapterMarks).SingleAsync());
        }

        async Task<ChapterMarksService.SaveResult> SaveAsync(int page, string seen)
        {
            await using var db = _db.NewContext();
            return await Service(db).SaveAsync(_fileId, Pages, [(11, page)], seen, CancellationToken.None);
        }

        var opened = await TagAsync();
        Assert.Equal(ChapterMarksService.SaveResult.Saved, await SaveAsync(6, opened));
        var saved = await TagAsync();
        Assert.Equal(ChapterMarksService.SaveResult.MarksChanged, await SaveAsync(9, opened));
        Assert.Equal(saved, await TagAsync());
        // The same answer sent twice is no conflict.
        Assert.Equal(ChapterMarksService.SaveResult.Saved, await SaveAsync(6, opened));
        Assert.Equal(ChapterMarksService.SaveResult.Saved, await SaveAsync(9, saved));
    }

    [Fact]
    public async Task Marks_for_a_file_with_another_page_count_are_ignored()
    {
        using (var db = _db.NewContext())
        {
            db.ChapterFiles.Single(f => f.Id == _fileId).ChapterMarks = "179|11:6,12:12";
            db.SaveChanges();
        }

        Assert.Equal((0, Pages), ((await Slice(12)).StartPage, (await Slice(12)).PageCount));
    }

    [Fact]
    public async Task A_place_deep_in_the_file_moves_to_the_chapter_that_page_is_in()
    {
        // Opened as "chapter 11" when that was the whole volume, and read on into chapter 13.
        Read(11, 22);

        await Save((11, 6), (12, 12), (13, 20));

        Assert.Equal("11:11/12* 12:7/8* 13:2/10", Progress());
        using var db = _db.NewContext();
        Assert.All(db.ChapterProgress.IgnoreQueryFilters().Where(p => p.Completed).ToList(), p => Assert.True(p.BulkMarked));
        Assert.Equal(12, db.ReadingStates.IgnoreQueryFilters().Single(s => s.UserId == _alice).MaxChapter);
    }

    [Fact]
    public async Task A_finished_chapter_stays_finished_and_ends_on_its_new_last_page()
    {
        Read(12, 3, completed: true, edit: p => p.BulkMarked = true);

        await Save((11, 6), (12, 12), (13, 20));

        Assert.Equal("12:7/8*", Progress());
    }

    [Fact]
    public async Task An_unread_mark_is_not_overruled_by_a_place_further_on()
    {
        Read(12, 0, edit: p => p.UnreadAt = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc));
        Read(11, 22, minute: 5);

        await Save((11, 6), (12, 12), (13, 20));

        Assert.StartsWith("11:11/12* 12:0/", Progress(), StringComparison.Ordinal);
        Assert.EndsWith(" 13:2/10", Progress(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Moving_a_start_and_moving_it_back_returns_the_place()
    {
        await Save((11, 6), (12, 12), (13, 20));
        Read(12, 1, edit: p => p.PageCount = 8);

        await Save((11, 6), (12, 14), (13, 20));
        Assert.Equal("11:13/14", Progress());

        await Save((11, 6), (12, 12), (13, 20));
        Assert.Equal("12:1/8", Progress());
    }

    [Fact]
    public async Task Clearing_the_marks_and_setting_them_again_marks_nothing_else_read()
    {
        await Save((11, 6), (12, 12), (13, 20));
        Read(11, 11, completed: true, edit: p => p.PageCount = 12);
        Read(13, 2, minute: 1, edit: p => p.PageCount = 10);

        await Save();
        await Save((11, 6), (12, 12), (13, 20));

        Assert.Equal("11:11/12* 13:2/10", Progress());
        using var db = _db.NewContext();
        Assert.Empty(db.ReadingStates.IgnoreQueryFilters().ToList());
    }

    [Fact]
    public async Task What_was_read_in_a_file_of_its_own_stays_in_its_chapter()
    {
        // Two chapters had files of twenty pages before the volume replaced them.
        Read(11, 19, completed: true, edit: p => p.PageCount = 20);
        Read(13, 8, minute: 1, edit: p => p.PageCount = 20);
        using (var db = _db.NewContext())
        {
            db.ReaderBookmarks.Add(new ReaderBookmark
            {
                UserId = _alice, SeriesId = _seriesId, ChapterId = _chapters[13], PageIndex = 8, CreatedAt = DateTime.UtcNow
            });
            db.SaveChanges();
        }

        await Save((11, 6), (12, 12), (13, 20));

        Assert.Equal("11:11/12* 13:8/10", Progress());
        using var check = _db.NewContext();
        var bookmark = check.ReaderBookmarks.IgnoreQueryFilters().Single();
        Assert.Equal((_chapters[13], 8), (bookmark.ChapterId, bookmark.PageIndex));
    }

    [Fact]
    public async Task A_place_takes_its_scroll_position_and_its_time_along()
    {
        Read(13, 14, edit: p => (p.PageOffset, p.ReadSeconds, p.ReportedSeconds) = (0.7, 90, 60));

        await Save((11, 6), (12, 12), (13, 20));

        Assert.Equal("12:2/8", Progress());
        using var db = _db.NewContext();
        var row = db.ChapterProgress.IgnoreQueryFilters().Single();
        Assert.Equal((0.7, 90, 60), (row.PageOffset, row.ReadSeconds, row.ReportedSeconds));
    }

    [Fact]
    public async Task A_page_counted_from_old_starts_is_not_saved_on_the_new_ones()
    {
        var open = await Slice(12);
        await Save((11, 6), (12, 12), (13, 20));

        await using (var db = _db.NewContext(_alice))
        {
            Assert.False(await Reader(db).SaveProgressAsync(open, 7, true, ReaderService.TimeReport.None, CancellationToken.None));
        }

        Assert.Equal(string.Empty, Progress());
    }

    [Fact]
    public async Task Marking_read_counts_the_marked_pages_when_one_chapter_is_left_on_the_file()
    {
        await Save((11, 6), (12, 12), (13, 20));
        await using var db = _db.NewContext(_alice);
        foreach (var chapter in db.Chapters.Where(c => c.Number != 12))
        {
            chapter.ChapterFileId = null;
        }

        db.ChapterFiles.Single(f => f.Id == _fileId).PageCount = Pages;
        await db.SaveChangesAsync();

        await Reader(db).MarkReadAsync([_chapters[12]], CancellationToken.None);

        Assert.Equal("12:7/8*", Progress());
    }

    [Fact]
    public async Task Bookmarks_and_notes_stay_on_their_page()
    {
        using (var db = _db.NewContext())
        {
            foreach (var (chapter, page) in new[] { (11m, 2), (11m, 14), (12m, 14), (13m, 25) })
            {
                db.ReaderBookmarks.Add(new ReaderBookmark
                {
                    UserId = _alice, SeriesId = _seriesId, ChapterId = _chapters[chapter], PageIndex = page, CreatedAt = DateTime.UtcNow
                });
            }

            var root = new ChapterNote
            {
                SeriesId = _seriesId, ChapterId = _chapters[11], AuthorId = _alice, PageIndex = 21, Body = "Here", CreatedAt = DateTime.UtcNow
            };
            db.ChapterNotes.Add(root);
            db.SaveChanges();
            db.ChapterNotes.Add(new ChapterNote
            {
                SeriesId = _seriesId, ChapterId = _chapters[11], AuthorId = _alice, ParentId = root.Id, Body = "Yes", CreatedAt = DateTime.UtcNow
            });
            db.SaveChanges();
        }

        await Save((11, 6), (12, 12), (13, 20));

        using var check = _db.NewContext();
        // Both bookmarks on page 14 of the file are page 2 of chapter 12 now, which one row says.
        Assert.Equal([(11m, 2), (12m, 2), (13m, 5)],
            check.ReaderBookmarks.IgnoreQueryFilters()
                .Join(check.Chapters, b => b.ChapterId, c => c.Id, (b, c) => new { c.Number, b.PageIndex }).ToList()
                .Select(b => (b.Number!.Value, b.PageIndex)).Order());
        Assert.Equal([(_chapters[13], (int?)1), (_chapters[13], null)],
            check.ChapterNotes.IgnoreQueryFilters().OrderBy(n => n.Id).ToList().Select(n => (n.ChapterId, n.PageIndex)));
    }

    [Fact]
    public async Task Two_places_that_swap_chapters_both_survive()
    {
        await Save((11, 0), (12, 12), (13, 20));
        Read(11, 5, minute: 1, edit: p => p.PageCount = 12);
        Read(12, 5, minute: 2, edit: p => p.PageCount = 8);

        await Save((12, 0), (11, 12), (13, 20));

        Assert.Equal("11:5/8 12:5/12", Progress());
    }

    [Fact]
    public async Task Another_readers_place_moves_too()
    {
        var bob = _db.SeedUser("bob");
        Read(11, 22, edit: p => p.UserId = bob);
        using (var seed = _db.NewContext())
        {
            seed.ReadingStates.Add(new ReadingState { UserId = bob, SeriesId = _seriesId, Title = "Shaken", MaxChapter = 10 });
            seed.SaveChanges();
        }

        await Save((11, 6), (12, 12), (13, 20));

        using var db = _db.NewContext();
        Assert.Equal(2, db.ChapterProgress.IgnoreQueryFilters()
            .Single(p => p.UserId == bob && p.ChapterId == _chapters[13]).PageIndex);
        Assert.False(db.ChapterProgress.IgnoreQueryFilters().Any(p => p.UserId == _alice));
        Assert.Equal((bob, 12), db.ReadingStates.IgnoreQueryFilters().ToList().Select(s => (s.UserId, s.MaxChapter)).Single());
    }

    [Fact]
    public async Task Page_names_that_name_chapters_are_shown_as_the_starts_and_marks_replace_them()
    {
        Seed([.. Enumerable.Range(0, Pages).Select(i => $"S - c{(i < 10 ? 1 : 2):000} - p{i:000}.png")], 1, 2);
        await using var db = _db.NewContext(_alice);

        var named = (await Service(db).GetAsync(_fileId, CancellationToken.None))!;
        Assert.Equal(ChapterMarksService.Origin.PageNames, named.From);
        Assert.Equal([0, 10], named.Chapters.Select(c => c.Page));

        await Save((1, 0), (2, 12));
        Assert.Equal(12, (await Slice(2)).StartPage);
    }

    [Fact]
    public async Task Suggestions_come_from_the_contents_page_and_save_nothing()
    {
        _text.Lines[3] =
        [
            new TextLine("Chapter 11", 100, 100, 220, 120), new TextLine("006", 700, 100, 760, 120),
            new TextLine("Chapter 12", 100, 160, 220, 180), new TextLine("012", 700, 160, 760, 180),
            new TextLine("Chapter 13", 100, 220, 220, 240), new TextLine("020", 700, 220, 760, 240)
        ];
        await using var db = _db.NewContext(_alice);

        var found = (await Service(db).SuggestAsync(_fileId, CancellationToken.None))!;

        Assert.Equal((ChapterStartSuggester.Evidence.ContentsPage, (int?)3), (found.From, found.ContentsPage));
        Assert.Equal([(11m, 6), (12m, 12), (13m, 20)], found.Starts.Select(s => (s.Chapter, s.Page)));
        Assert.Null(db.ChapterFiles.Single(f => f.Id == _fileId).ChapterMarks);

        _text.Available = false;
        Assert.Empty((await Service(db).SuggestAsync(_fileId, CancellationToken.None))!.Starts);
    }

    [Fact]
    public async Task Marks_follow_a_chapter_to_its_new_number()
    {
        await Save((11, 6), (12, 12), (13, 20));
        await using var db = _db.NewContext();

        await ChapterMarksService.RenumberAsync(db, [(_fileId, 11, 1), (_fileId, 12, 2)], CancellationToken.None);
        await db.SaveChangesAsync();

        Assert.Equal("30|1:6,2:12,13:20", db.ChapterFiles.Single(f => f.Id == _fileId).ChapterMarks);
    }

    [Fact]
    public async Task Splitting_tall_pages_carries_the_marks_and_the_places()
    {
        await Save((11, 6), (12, 12), (13, 20));
        Read(12, 1, edit: p => p.PageCount = 8);
        var map = new PageSplitMap([new KeyValuePair<int, int>(2, 3)]);
        string[] pages = [.. Enumerable.Range(0, Pages).Select(i => $"{i:0000}.jpg")];

        await using (var db = _db.NewContext())
        {
            await PageSplitRemap.ApplyAsync(db, _fileId, pages, map, undo: false, CancellationToken.None);
        }

        using var check = _db.NewContext();
        Assert.Equal("32|11:8,12:14,13:22", check.ChapterFiles.Single(f => f.Id == _fileId).ChapterMarks);
        Assert.Equal("12:1/8", Progress());
    }

    [Fact]
    public async Task Undoing_a_split_keeps_two_chapters_that_started_on_pieces_of_one_page()
    {
        // Page 12 of the original became pages 12 and 13, and a chapter was marked on each of them.
        var map = new PageSplitMap([new KeyValuePair<int, int>(12, 2)]);
        await Save((11, 0), (12, 12), (13, 13));
        Read(12, 0, edit: p => (p.PageCount, p.PageOffset) = (1, 0.5));
        Read(13, 3, minute: 1, edit: p => p.PageCount = 17);
        string[] pages = [.. Enumerable.Range(0, Pages).Select(i => $"{i:0000}.jpg")];

        await using (var db = _db.NewContext())
        {
            await PageSplitRemap.ApplyAsync(db, _fileId, pages, map, undo: true, CancellationToken.None);
        }

        using var check = _db.NewContext();
        Assert.Equal("29|11:0,12:12,13:13", check.ChapterFiles.Single(f => f.Id == _fileId).ChapterMarks);
        // Page 16 of the split file is page 15 of the original.
        Assert.Equal("12:0/1 13:2/16", Progress());
    }

    [Fact]
    public async Task Kavita_gets_the_marked_starts()
    {
        var boundaries = new VolumeBoundaryService(_db.ScopeFactory());
        async Task<IReadOnlyList<(decimal, int)>> Starts()
        {
            var source = await boundaries.LoadAsync(_alice, true, [_seriesId], CancellationToken.None);
            return boundaries.For(source, _seriesId).GetValueOrDefault(2)?.Boundaries ?? [];
        }

        Assert.Empty(await Starts());
        await Save((11, 6), (12, 12), (13, 20));
        Assert.Equal([(11m, 0), (12m, 12), (13m, 20)], await Starts());
    }

    [Fact]
    public void An_upgrade_snapshot_gives_the_marks_back()
    {
        var snapshot = UpgradeEvaluator.Snapshot(new ChapterFile { ImageFormat = "jpg", ChapterMarks = "30|11:6" }, 0);
        var file = new ChapterFile { ImageFormat = "png" };

        Maki.Core.Quality.QualitySnapshot.Parse(snapshot.Serialize())!.RestoreFormatOnto(file, DateTime.UtcNow);

        Assert.Equal("30|11:6", file.ChapterMarks);
    }
}
