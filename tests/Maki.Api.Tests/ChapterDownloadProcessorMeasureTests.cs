using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Quality;
using Maki.Core.Sources;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Tests;

/// <summary>
/// A plain download measures and checks its pages where they were downloaded, before it takes the series
/// lock, and stamps what reading the placed archive back would have stamped.
/// </summary>
public class ChapterDownloadProcessorMeasureTests : IDisposable
{
    private readonly UpgradeWorld _world = new();

    public ChapterDownloadProcessorMeasureTests()
    {
        _world.Seed();
        Directory.CreateDirectory(_world.Library);
    }

    public void Dispose() => _world.Dispose();

    private int Queue(int chapterId)
    {
        using var db = _world.Db.NewContext();
        var item = new DownloadQueueItem
        {
            SeriesId = _world.SeriesId, ChapterId = chapterId, SourceMappingId = _world.OfficialMappingId,
            PreferredMappingId = _world.OfficialMappingId, SourceChapterId = "o1",
            QueuedAt = DateTime.UtcNow.AddMinutes(-1), Origin = DownloadOrigin.Manual
        };
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }

    private void ServePages(IReadOnlyList<byte[]> pages, string extension = "jpg") =>
        _world.OfficialPages = c => new ChapterPages(
            [.. pages.Select((bytes, i) => new PageRequest($"https://{c.SourceName}.test/{i}.{extension}", Data: bytes))]);

    [Fact]
    public async Task A_page_served_under_the_wrong_extension_is_packed_under_its_own()
    {
        ServePages([.. Enumerable.Range(0, 3).Select(_ => TestQuality.Png(300, 450))], "jpg");
        var (chapterId, _) = _world.Chapter(1, withFile: false);

        Assert.Equal(DownloadOutcome.Settled, await _world.ProcessAsync(Queue(chapterId)));

        using var db = _world.Db.NewContext();
        using var zip = System.IO.Compression.ZipFile.OpenRead(
            Path.Combine(_world.Library, db.ChapterFiles.AsNoTracking().Single().RelativePath));
        var pages = zip.Entries.Select(e => e.Name).Where(n => n != "ComicInfo.xml").ToList();
        Assert.Equal(3, pages.Count);
        Assert.All(pages, n => Assert.EndsWith(".png", n));
    }

    [Fact]
    public async Task A_download_is_stamped_as_its_placed_archive_measures()
    {
        ServePages([.. Enumerable.Range(1, 15).Select(i => TestQuality.UpscaledJpeg(1600, 2200, i))]);
        var (chapterId, _) = _world.Chapter(1, withFile: false);

        Assert.Equal(DownloadOutcome.Settled, await _world.ProcessAsync(Queue(chapterId)));

        using var db = _world.Db.NewContext();
        var file = db.ChapterFiles.AsNoTracking().Single();
        var path = Path.Combine(_world.Library, file.RelativePath);
        var expected = ChapterFileMeasurer.MeasureArchive(path, ChapterFileMeasureService.SampleSize, CancellationToken.None);
        Assert.Equal(expected, new ChapterFileMeasurement(file.PageCount ?? -1, file.MedianWidth, file.MedianHeight, file.ImageFormat!));
        Assert.Equal(new FileInfo(path).Length, file.Size);
        Assert.NotNull(file.MeasuredAtUtc);
        Assert.NotNull(file.UpscaleCheckedAtUtc);
        Assert.Equal(UpscaleDetector.Upscaled, file.UpscaleFactor);
        Assert.Equal(
            await ChapterFileMeasurer.UpscaleFactorOfArchiveAsync(path, file.MedianWidth, CancellationToken.None),
            file.UpscaleFactor);
    }

    [Fact]
    public async Task A_narrow_download_is_checked_without_a_verdict()
    {
        ServePages([.. Enumerable.Range(0, 4).Select(_ => TestQuality.Png(300, 450))], "png");
        var (chapterId, _) = _world.Chapter(1, withFile: false);

        Assert.Equal(DownloadOutcome.Settled, await _world.ProcessAsync(Queue(chapterId)));

        using var db = _world.Db.NewContext();
        var file = db.ChapterFiles.AsNoTracking().Single();
        Assert.Equal((4, 300, 450, "png"), (file.PageCount, file.MedianWidth, file.MedianHeight, file.ImageFormat));
        Assert.NotNull(file.UpscaleCheckedAtUtc);
        Assert.Null(file.UpscaleFactor);
    }

    [Fact]
    public async Task A_row_waiting_on_the_series_lock_reads_as_importing_with_every_page_done()
    {
        ServePages([.. Enumerable.Range(0, 3).Select(_ => TestQuality.Png(100, 150))], "png");
        var (chapterId, _) = _world.Chapter(1, withFile: false);
        var itemId = Queue(chapterId);

        Task<DownloadOutcome> run;
        using (await SeriesLocks.SeriesAsync(_world.SeriesId, CancellationToken.None))
        {
            run = _world.ProcessAsync(itemId);
            await Wait.UntilAsync(() => run.IsCompleted || SeriesLocks.SeriesUsers(_world.SeriesId) >= 2,
                "the download never asked for the series lock to import");
            Assert.False(run.IsCompleted);

            // Only the validating stage stays off the row; a client polling the queue sees the rest.
            using var db = _world.Db.NewContext();
            var row = db.DownloadQueue.AsNoTracking().Single(q => q.Id == itemId);
            Assert.Equal(QueueStatus.Importing, row.Status);
            Assert.Equal(3, row.PagesTotal);
            Assert.Equal(3, row.PagesDone);
        }

        Assert.Equal(DownloadOutcome.Settled, await run);
        using var check = _world.Db.NewContext();
        Assert.Equal(QueueStatus.Completed, check.DownloadQueue.AsNoTracking().Single(q => q.Id == itemId).Status);
    }

    [Fact]
    public async Task An_invalid_page_still_fails_the_download_by_its_name()
    {
        var pages = Enumerable.Range(0, 6).Select(_ => TestQuality.Png(100, 150)).ToArray();
        pages[4] = "not an image at all"u8.ToArray();
        ServePages(pages, "png");
        var (chapterId, _) = _world.Chapter(1, withFile: false);
        var itemId = Queue(chapterId);

        Assert.Equal(DownloadOutcome.Settled, await _world.ProcessAsync(itemId));

        using var db = _world.Db.NewContext();
        var row = db.DownloadQueue.AsNoTracking().Single(q => q.Id == itemId);
        Assert.Equal(QueueStatus.Failed, row.Status);
        Assert.Equal("error.download.invalidPage", row.ErrorKey);
        Assert.Equal("004.png", row.ErrorMessage);
        Assert.Empty(db.ChapterFiles);
    }

    private (int RootId, int OtherSeriesId) OtherSeriesInRoot(params string[] paths)
    {
        using var db = _world.Db.NewContext();
        var rootId = db.Series.Single(s => s.Id == _world.SeriesId).RootFolderId;
        var other = new Series { Title = "Other", SortTitle = "other", FolderName = "Other", RootFolderId = rootId };
        db.Series.Add(other);
        db.SaveChanges();
        db.ChapterFiles.AddRange(paths.Select(p => new ChapterFile
        {
            SeriesId = other.Id, RelativePath = p, Size = 1, DateAdded = DateTime.UtcNow
        }));
        db.SaveChanges();
        return (rootId, other.Id);
    }

    private async Task<bool> HeldAsync(int rootId, int seriesId, string path)
    {
        using var db = _world.Db.NewContext();
        using var batches = _world.Batches();
        return await _world.Processor(db, batches).HeldByOtherSeriesAsync(rootId, seriesId, path, CancellationToken.None);
    }

    [Theory]
    [InlineData(@"Other\Other Ch.001.cbz", "other/other ch.001.cbz")]
    [InlineData("Other/Other Ch.001.cbz", @"OTHER\OTHER CH.001.CBZ")]
    [InlineData("/Other/Other Ch.001.cbz", "Other/Other Ch.001.cbz")]
    [InlineData("Other/Ünïcödé Ch.1.cbz", "other/ÜNÏCÖDÉ ch.1.cbz")]
    [InlineData("Other/Straße Ch.1.cbz", "Other/STRASSE Ch.1.cbz", false)]
    [InlineData("Other/😀 Ch.1.cbz", "Other/😀 ch.1.cbz")]
    [InlineData("Other/50%_off [x].cbz", "other/50%_OFF [X].cbz")]
    [InlineData("Other/50%_off.cbz", "Other/50xyoff.cbz", false)]
    [InlineData("Other/a!b.cbz", "Other/a!b.cbz")]
    [InlineData("Other/Other Ch.001.cbz", "Other/Other Ch.002.cbz", false)]
    [InlineData("Other/Deep/Other Ch.001.cbz", "Other/Other Ch.001.cbz", false)]
    public async Task A_file_another_series_holds_is_found_under_any_spelling_of_its_path(
        string stored, string asked, bool held = true)
    {
        var (rootId, _) = OtherSeriesInRoot(stored);

        Assert.Equal(held, await HeldAsync(rootId, _world.SeriesId, asked));
    }

    [Fact]
    public async Task The_series_own_files_and_other_roots_never_count()
    {
        var (rootId, otherId) = OtherSeriesInRoot("Other/Other Ch.001.cbz");
        using (var db = _world.Db.NewContext())
        {
            var elsewhere = new RootFolder { Path = Path.Combine(_world.Root, "elsewhere") };
            db.RootFolders.Add(elsewhere);
            db.SaveChanges();
            var far = new Series { Title = "Far", SortTitle = "far", FolderName = "Far", RootFolderId = elsewhere.Id };
            db.Series.Add(far);
            db.SaveChanges();
            db.ChapterFiles.Add(new ChapterFile
            {
                SeriesId = far.Id, RelativePath = "Series/Series 001.cbz", Size = 1, DateAdded = DateTime.UtcNow
            });
            db.SaveChanges();
        }

        Assert.False(await HeldAsync(rootId, otherId, "Other/Other Ch.001.cbz"));
        Assert.False(await HeldAsync(rootId, _world.SeriesId, "Series/Series 001.cbz"));
    }

    [Theory]
    [InlineData("Series/Series 001.cbz", "Series_Series 001.cbz")]
    [InlineData(@"\Series\50%_x!.cbz", "Series_50!%!_x!!.cbz")]
    [InlineData("Séries/é😀.cbz", "S_ries___.cbz")]
    public void The_like_pattern_wildcards_separators_and_non_ascii(string path, string pattern)
    {
        // "_" stands for one character in SQLite, so 😀 (one code point, two UTF-16 units) is one "_".
        Assert.Equal(pattern, ChapterDownloadProcessor.SamePathLikePattern(path));
    }
}
