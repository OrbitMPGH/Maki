using System.IO.Compression;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Sources;
using Maki.Data.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Files on disk become chapters when no source lists them, and a volume entry hands its file and
/// its reads to the chapters a source lists later.
/// </summary>
public class ChapterFromFilesTests : IDisposable
{
    private const int Reader = 1;
    private readonly TestDb _db = new TestDb().WithDistinctSeriesIds();
    private readonly FakeAppSettings _settings = new();
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "maki-fromfiles-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        _db.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private CbzLinkService Service(Maki.Data.MakiDbContext db)
    {
        var registry = new SourceRegistry([]);
        return new CbzLinkService(
            db,
            registry,
            new KavitaScanService(
                new KavitaClient(new StubHttpClientFactory("{}")),
                _settings,
                _db.ScopeFactory(),
                NullLogger<KavitaScanService>.Instance),
            new StatsEventService(db),
            new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
            new SourceAvailability(_settings, registry),
            TestQuality.Create(registry),
            _settings,
            NullLogger<CbzLinkService>.Instance,
            new ChapterFromFilesService(
                db,
                new ReadingProgressService(db, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance),
                _settings,
                NullLogger<ChapterFromFilesService>.Instance));
    }

    private Series SeedSeries()
    {
        using var db = _db.NewContext();
        var rootFolder = new RootFolder { Path = _root };
        db.RootFolders.Add(rootFolder);
        db.SaveChanges();

        var series = new Series { Title = "Berserk", SortTitle = "Berserk", FolderName = "Berserk", RootFolderId = rootFolder.Id };
        db.Series.Add(series);
        db.SaveChanges();
        Directory.CreateDirectory(Path.Combine(_root, "Berserk"));
        return series;
    }

    /// <summary>A CBZ whose pages carry the given chapter markers, or one unmarked page without any.</summary>
    private string WriteFile(string fileName, params int[] markers)
    {
        var path = Path.Combine(_root, "Berserk", fileName);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var pages = markers.Length == 0 ? ["001.png"] : markers.Select(m => $"Berserk - c{m:000} - p001 [Oak].png");
        foreach (var page in pages)
        {
            using var writer = new StreamWriter(archive.CreateEntry(page).Open());
            writer.Write("page");
        }

        return path;
    }

    private async Task LinkAsync(Series series, params string[] paths)
    {
        using var db = _db.NewContext();
        await Service(db).LinkFilesAsync(
            db.Series.Single(s => s.Id == series.Id), Path.Combine(_root, "Berserk"), paths, "import",
            updateComicInfo: false, ct: CancellationToken.None);
    }

    private async Task RescanAsync(Series series)
    {
        using var db = _db.NewContext();
        await Service(db).RescanSeriesAsync(db.Series.Include(s => s.RootFolder).Single(s => s.Id == series.Id));
    }

    private List<Chapter> ChaptersOf(Series series)
    {
        using var db = _db.NewContext();
        return db.Chapters.Where(c => c.SeriesId == series.Id).ToList().OrderBy(c => c.Number).ThenBy(c => c.Volume).ToList();
    }

    private void SeedSourceListed(Series series, decimal number, int? volume = null)
    {
        using var db = _db.NewContext();
        var mapping = db.SourceMappings.FirstOrDefault(m => m.SeriesId == series.Id);
        if (mapping is null)
        {
            mapping = new SourceMapping { SeriesId = series.Id, SourceName = "fake", SourceSeriesId = "s", Url = "u", Enabled = true };
            db.SourceMappings.Add(mapping);
        }

        var chapter = new Chapter { SeriesId = series.Id, Number = number, Volume = volume, Language = "en" };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        db.ChapterSourceLinks.Add(new ChapterSourceLink { ChapterId = chapter.Id, SourceMappingId = mapping.Id, SourceChapterId = $"c{number}" });
        db.SaveChanges();
    }

    [Fact]
    public async Task Chapter_files_with_no_chapter_become_chapters_under_their_number()
    {
        var series = SeedSeries();

        await LinkAsync(series, WriteFile("Berserk Ch.001.cbz"), WriteFile("Berserk Ch.002.5.cbz"));

        var chapters = ChaptersOf(series);
        Assert.Equal([1m, 2.5m], chapters.Select(c => c.Number!.Value));
        Assert.All(chapters, c => Assert.NotNull(c.ChapterFileId));
        Assert.All(chapters, c => Assert.False(c.IsOneShot));
    }

    [Fact]
    public async Task Chapter_zero_and_unnumbered_files_get_no_chapter()
    {
        var series = SeedSeries();

        await LinkAsync(series, WriteFile("Berserk Ch.000.cbz"), WriteFile("Berserk Artbook.cbz"));

        Assert.Empty(ChaptersOf(series));
    }

    [Fact]
    public async Task A_number_the_series_already_has_is_not_built_twice()
    {
        var series = SeedSeries();
        await LinkAsync(series, WriteFile("Berserk Ch.001.cbz"));

        await LinkAsync(series, WriteFile("Berserk Ch.001 (v2).cbz"));

        Assert.Single(ChaptersOf(series));
    }

    [Fact]
    public async Task A_volume_with_chapter_markers_becomes_its_chapters()
    {
        var series = SeedSeries();

        await LinkAsync(series, WriteFile("Berserk v01.cbz", 1, 2, 3));

        var chapters = ChaptersOf(series);
        Assert.Equal([1m, 2m, 3m], chapters.Select(c => c.Number!.Value));
        Assert.All(chapters, c => Assert.Equal(1, c.Volume));
        Assert.Single(chapters.Select(c => c.ChapterFileId).Distinct());
    }

    [Fact]
    public async Task A_volume_without_markers_becomes_one_entry_per_volume()
    {
        var series = SeedSeries();

        await LinkAsync(series, WriteFile("Berserk v01.cbz"), WriteFile("Berserk v02-03.cbz"));

        var chapters = ChaptersOf(series);
        Assert.Equal([1, 2, 3], chapters.Select(c => c.Volume!.Value));
        Assert.All(chapters, c => Assert.True(Chapter.IsVolumeEntry(c)));
        Assert.All(chapters, c => Assert.False(c.Wanted));
        Assert.Equal(chapters[1].ChapterFileId, chapters[2].ChapterFileId);
    }

    [Fact]
    public async Task Chapters_numbered_from_one_in_every_volume_each_get_their_own_row()
    {
        var series = SeedSeries();

        await LinkAsync(series,
            WriteFile("Berserk Vol.1 Ch.1.cbz"), WriteFile("Berserk Vol.1 Ch.2.cbz"),
            WriteFile("Berserk Vol.2 Ch.1.cbz"), WriteFile("Berserk Vol.2 Ch.2.cbz"));
        // A volume that arrives later is placed the same way, and takes nothing from the others.
        await LinkAsync(series, WriteFile("Berserk Vol.3 Ch.1.cbz"), WriteFile("Berserk Vol.3 Ch.2.cbz"));

        var chapters = ChaptersOf(series);
        Assert.Equal(
            [(1, 1m), (1, 2m), (2, 1m), (2, 2m), (3, 1m), (3, 2m)],
            chapters.Select(c => (c.Volume!.Value, c.Number!.Value)).Order());
        Assert.Equal(6, chapters.Select(c => c.ChapterFileId).Distinct().Count());
    }

    [Fact]
    public async Task A_volume_that_disagrees_with_the_listing_does_not_stop_a_file_from_linking()
    {
        var series = SeedSeries();
        SeedSourceListed(series, 1, volume: 1);
        SeedSourceListed(series, 9, volume: 2);

        await LinkAsync(series, WriteFile("Berserk Vol.1 Ch.9.cbz"));

        var chapters = ChaptersOf(series);
        Assert.Equal(2, chapters.Count);
        Assert.NotNull(chapters.Single(c => c.Number == 9m).ChapterFileId);
    }

    [Fact]
    public async Task A_volume_past_every_listed_volume_becomes_an_entry_beside_the_listed_chapters()
    {
        var series = SeedSeries();
        SeedSourceListed(series, 1, volume: 1);
        SeedSourceListed(series, 9, volume: 2);

        await LinkAsync(series, WriteFile("Berserk v03.cbz"), WriteFile("Berserk v04-05.cbz"));

        Assert.Equal([3, 4, 5], ChaptersOf(series).Where(Chapter.IsVolumeEntry).Select(c => c.Volume!.Value).Order());
    }

    [Fact]
    public async Task A_volume_inside_the_listed_volumes_stays_unlinked()
    {
        var series = SeedSeries();
        SeedSourceListed(series, 1, volume: 1);
        SeedSourceListed(series, 30, volume: 4);

        await LinkAsync(series, WriteFile("Berserk v02.cbz"));

        Assert.DoesNotContain(ChaptersOf(series), Chapter.IsVolumeEntry);
    }

    [Fact]
    public async Task A_volume_without_markers_stays_unlinked_while_listed_chapters_carry_no_volume()
    {
        var series = SeedSeries();
        SeedSourceListed(series, 1);

        await LinkAsync(series, WriteFile("Berserk v05.cbz"));

        Assert.DoesNotContain(ChaptersOf(series), Chapter.IsVolumeEntry);
    }

    [Fact]
    public async Task A_source_listed_chapter_takes_a_numbered_row_over_without_duplicating_it()
    {
        var series = SeedSeries();
        await LinkAsync(series, WriteFile("Berserk Ch.001.cbz"));
        var built = ChaptersOf(series).Single();

        Assert.True(ChapterIdentity.Matches(built, new SourceChapter("fake", "s", "c1", "1", 1m, null, null, "en", null)));
    }

    [Fact]
    public async Task Chapters_listed_for_a_volume_take_its_entry_and_its_reads_over()
    {
        var series = SeedSeries();
        await LinkAsync(series, WriteFile("Berserk v01.cbz"));
        var entry = ChaptersOf(series).Single();
        using (var db = _db.NewContext())
        {
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = Reader, SeriesId = series.Id, ChapterId = entry.Id, Completed = true, PageCount = 200,
                StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow
            });
            db.ChapterNotes.Add(new ChapterNote
            {
                AuthorId = Reader, SeriesId = series.Id, ChapterId = entry.Id, PageIndex = 120, Body = "volume note", CreatedAt = DateTime.UtcNow,
            });
            db.Chapters.AddRange(Enumerable.Range(1, 3).Select(n => new Chapter { SeriesId = series.Id, Number = n, Volume = 1, Language = "en" }));
            db.SaveChanges();
        }

        await RescanAsync(series);

        var chapters = ChaptersOf(series);
        Assert.Equal([1m, 2m, 3m], chapters.Select(c => c.Number!.Value));
        Assert.All(chapters, c => Assert.Equal(entry.ChapterFileId, c.ChapterFileId));
        using var check = _db.NewContext();
        var progress = check.ChapterProgress.Where(p => p.SeriesId == series.Id).ToList();
        Assert.Equal(3, progress.Count);
        Assert.All(progress, p => Assert.True(p.Completed));
        Assert.Equal(3, check.ReadingStates.Single(r => r.SeriesId == series.Id).MaxChapter);
        var note = check.ChapterNotes.Single();
        Assert.Equal(chapters[0].Id, note.ChapterId);
        Assert.Null(note.PageIndex);
    }

    [Fact]
    public async Task A_sync_that_lists_a_volumes_chapters_hands_them_its_file_before_anything_queues_them()
    {
        var series = SeedSeries();
        await LinkAsync(series, WriteFile("Berserk v01.cbz"));
        var fileId = ChaptersOf(series).Single().ChapterFileId;
        using (var seed = _db.NewContext())
        {
            seed.SourceMappings.Add(new SourceMapping { SeriesId = series.Id, SourceName = "fake", SourceSeriesId = "s", Url = "u", Enabled = true });
            seed.SaveChanges();
        }

        var source = new FakeSource
        {
            Name = "fake",
            OnListChapters = _ => Enumerable.Range(1, 3)
                .Select(n => new SourceChapter("fake", "s", $"c{n}", n.ToString(), n, 1, null, "en", null))
                .ToList()
        };
        var registry = new SourceRegistry([source]);
        using var db = _db.NewContext();
        var sync = new ChapterSyncService(
            db, registry,
            new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
            new SourceAvailability(_settings, registry),
            new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
            _settings, NullLogger<ChapterSyncService>.Instance,
            cbzLinks: Service(db));

        await sync.SyncSeriesAsync(series.Id);

        var chapters = ChaptersOf(series);
        Assert.Equal([1m, 2m, 3m], chapters.Select(c => c.Number!.Value));
        Assert.All(chapters, c => Assert.Equal(fileId, c.ChapterFileId));
    }

    [Fact]
    public async Task A_volume_entry_with_no_listed_chapters_keeps_its_file_on_rescan()
    {
        var series = SeedSeries();
        await LinkAsync(series, WriteFile("Berserk v01.cbz"));

        await RescanAsync(series);

        var entry = Assert.Single(ChaptersOf(series));
        Assert.True(Chapter.IsVolumeEntry(entry));
        Assert.NotNull(entry.ChapterFileId);
    }

    /// <summary>A volume of three chapters with four pages each, and the entry an older pass built for it.</summary>
    private (int FileId, int EntryId) SeedVolumeEntry(Series series, bool marked = true)
    {
        var path = Path.Combine(_root, "Berserk", "Berserk v01.cbz");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            for (var page = 0; page < 12; page++)
            {
                var name = marked ? $"Berserk - c{page / 4 + 1:000} - p{page:000} [Oak].png" : $"{page:000}.png";
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write("page");
            }
        }

        using var db = _db.NewContext();
        var file = new ChapterFile
        {
            SeriesId = series.Id, RelativePath = Path.Combine("Berserk", "Berserk v01.cbz"), Size = new FileInfo(path).Length,
            SourceName = "import", DateAdded = DateTime.UtcNow,
        };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var entry = new Chapter { SeriesId = series.Id, Volume = 1, Language = "en", ChapterFileId = file.Id };
        db.Chapters.Add(entry);
        for (var number = 1; number <= 3; number++)
        {
            db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = number, Volume = 1, Language = "en", ChapterFileId = file.Id });
        }

        db.SaveChanges();
        return (file.Id, entry.Id);
    }

    private async Task RetireAsync(Series series)
    {
        using var db = _db.NewContext();
        var service = new ChapterFromFilesService(
            db, new ReadingProgressService(db, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance),
            _settings, NullLogger<ChapterFromFilesService>.Instance);
        Assert.Equal(1, await service.RetireVolumeEntriesAsync(
            db.Series.Single(s => s.Id == series.Id), db.Chapters.Where(c => c.SeriesId == series.Id).ToList(), CancellationToken.None));
    }

    private Dictionary<decimal, ChapterProgress> ProgressOf(Series series)
    {
        using var db = _db.NewContext();
        var numbers = db.Chapters.Where(c => c.SeriesId == series.Id).ToDictionary(c => c.Id, c => c.Number!.Value);
        return db.ChapterProgress.IgnoreQueryFilters().AsNoTracking().ToList().ToDictionary(p => numbers[p.ChapterId]);
    }

    private void SeedVolumeProgress(Series series, int entryId, Action<ChapterProgress> configure)
    {
        using var db = _db.NewContext();
        var row = new ChapterProgress
        {
            UserId = 1, SeriesId = series.Id, ChapterId = entryId, PageCount = 12,
            StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        configure(row);
        db.ChapterProgress.Add(row);
        db.SaveChanges();
    }

    [Fact]
    public async Task A_part_read_volume_keeps_its_place_in_the_chapter_that_holds_the_page()
    {
        var series = SeedSeries();
        var (_, entryId) = SeedVolumeEntry(series);
        SeedVolumeProgress(series, entryId, p => (p.PageIndex, p.PageOffset) = (6, 0.5));
        using (var db = _db.NewContext())
        {
            db.ReaderBookmarks.AddRange(
                new ReaderBookmark { UserId = 1, SeriesId = series.Id, ChapterId = entryId, PageIndex = 1 },
                new ReaderBookmark { UserId = 1, SeriesId = series.Id, ChapterId = entryId, PageIndex = 9 });
            db.SaveChanges();
        }

        await RetireAsync(series);

        var progress = ProgressOf(series);
        Assert.Equal([1m, 2m], progress.Keys.Order());
        Assert.True(progress[1].Completed && progress[1].BulkMarked);
        Assert.Equal((false, 2, 4, 0.5), (progress[2].Completed, progress[2].PageIndex, progress[2].PageCount, progress[2].PageOffset));
        using var read = _db.NewContext();
        var numbers = read.Chapters.ToDictionary(c => c.Id, c => c.Number);
        Assert.Equal([(1m, 1), (3m, 1)],
            read.ReaderBookmarks.IgnoreQueryFilters().ToList().Select(b => (numbers[b.ChapterId]!.Value, b.PageIndex)).Order());
        Assert.Equal(1, read.ReadingStates.IgnoreQueryFilters().Single().MaxChapter);
    }

    [Fact]
    public async Task A_volume_marked_unread_leaves_each_of_its_chapters_marked_unread()
    {
        var series = SeedSeries();
        var (_, entryId) = SeedVolumeEntry(series);
        SeedVolumeProgress(series, entryId, p => p.UnreadAt = DateTime.UtcNow);

        await RetireAsync(series);

        var progress = ProgressOf(series);
        Assert.Equal([1m, 2m, 3m], progress.Keys.Order());
        Assert.All(progress.Values, p => Assert.True(p is { Completed: false, UnreadAt: not null }));
    }

    [Fact]
    public async Task A_part_read_volume_without_chapter_marks_stays_on_the_first_chapter()
    {
        var series = SeedSeries();
        var (_, entryId) = SeedVolumeEntry(series, marked: false);
        SeedVolumeProgress(series, entryId, p => p.PageIndex = 6);

        await RetireAsync(series);

        var (number, row) = Assert.Single(ProgressOf(series));
        Assert.Equal((1m, 6, 12), (number, row.PageIndex, row.PageCount));
    }

    [Theory]
    [InlineData("12|1:0,2:4,3:8", new[] { 1 }, 2, 2, 4)]
    // Chapter 2 has no start of its own, so its pages go with chapter 1's.
    [InlineData("12|1:0,3:8", new int[0], 1, 6, 8)]
    // Marked on a file with other pages.
    [InlineData("40|1:0,2:4,3:8", new int[0], 1, 6, 12)]
    public async Task A_part_read_volume_goes_by_the_starts_marked_by_hand(string marks, int[] read, int chapter, int page, int pages)
    {
        var series = SeedSeries();
        var (fileId, entryId) = SeedVolumeEntry(series, marked: false);
        SeedVolumeProgress(series, entryId, p => p.PageIndex = 6);
        using (var db = _db.NewContext())
        {
            db.ReaderBookmarks.Add(new ReaderBookmark { UserId = 1, SeriesId = series.Id, ChapterId = entryId, PageIndex = 9 });
            db.ChapterFiles.Single(f => f.Id == fileId).ChapterMarks = marks;
            db.SaveChanges();
        }

        await RetireAsync(series);

        var progress = ProgressOf(series);
        Assert.Equal(read, progress.Where(p => p.Value.Completed).Select(p => (int)p.Key).Order());
        var (number, row) = Assert.Single(progress, p => !p.Value.Completed);
        Assert.Equal((chapter, page, pages), ((int)number, row.PageIndex, row.PageCount));
        using var after = _db.NewContext();
        var bookmark = after.ReaderBookmarks.IgnoreQueryFilters().Single();
        Assert.Equal(marks.StartsWith("12") ? (3m, 1) : (1m, 9), (after.Chapters.Single(c => c.Id == bookmark.ChapterId).Number!.Value, bookmark.PageIndex));
    }

    [Theory]
    [InlineData(ReadingStatus.OnHold)]
    [InlineData(ReadingStatus.Dropped)]
    public async Task Handing_over_a_finished_volume_does_not_move_the_series_back_to_reading(ReadingStatus status)
    {
        var series = SeedSeries();
        var (_, entryId) = SeedVolumeEntry(series);
        SeedVolumeProgress(series, entryId, p => (p.PageIndex, p.Completed, p.CompletedAt) = (11, true, DateTime.UtcNow));
        using (var db = _db.NewContext())
        {
            // Set after the read, as somebody who shelves the series would.
            var state = db.UserSeriesStates.IgnoreQueryFilters().SingleOrDefault(s => s.UserId == 1 && s.SeriesId == series.Id);
            if (state is null)
            {
                db.UserSeriesStates.Add(state = new UserSeriesState { UserId = 1, SeriesId = series.Id });
            }

            state.Status = status;
            db.SaveChanges();
            // More chapters than the volume has, so being read through does not complete it.
            db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = 4, Volume = 2, Language = "en" });
            db.SaveChanges();
        }

        await RetireAsync(series);

        Assert.All(ProgressOf(series).Values, p => Assert.True(p.Completed));
        Assert.Equal(3, ProgressOf(series).Count);
        using var read = _db.NewContext();
        Assert.Equal(status, read.UserSeriesStates.IgnoreQueryFilters().Single(s => s.SeriesId == series.Id).Status);
    }
}
