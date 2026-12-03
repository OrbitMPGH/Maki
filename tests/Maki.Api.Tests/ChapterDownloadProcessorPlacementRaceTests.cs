using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Quality;
using Maki.Data;

namespace Maki.Api.Tests;

/// <summary>
/// A plain download waits on the series lock to place its archive. What changed the chapter meanwhile
/// is only visible after the lock, and the placement must not undo it.
/// </summary>
public class ChapterDownloadProcessorPlacementRaceTests : IDisposable
{
    private readonly UpgradeWorld _world = new();

    public ChapterDownloadProcessorPlacementRaceTests()
    {
        _world.Seed();
        _world.OfficialPages = UpgradeWorld.InlinePages(3, 100);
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
            QueuedAt = DateTime.UtcNow, Origin = DownloadOrigin.Manual
        };
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }

    /// <summary>Runs the item while the series lock is held, and applies <paramref name="meanwhile"/> once it waits on it.</summary>
    private async Task<DownloadOutcome> RunWhileWaitingAsync(int itemId, Action<MakiDbContext> meanwhile)
    {
        Task<DownloadOutcome> run;
        using (await SeriesLocks.SeriesAsync(_world.SeriesId, CancellationToken.None))
        {
            run = _world.ProcessAsync(itemId);
            await Wait.UntilAsync(() => run.IsCompleted || SeriesLocks.SeriesUsers(_world.SeriesId) >= 2,
                "the download never asked for the series lock to import");
            Assert.False(run.IsCompleted);

            using var db = _world.Db.NewContext();
            meanwhile(db);
            db.SaveChanges();
        }

        return await run;
    }

    private string TmpPath(int itemId) => Path.Combine(_world.Library, ".maki", "tmp", $"{itemId}.cbz");

    private IEnumerable<string> SeriesFolderFiles() =>
        Directory.Exists(Path.Combine(_world.Library, "Series"))
            ? Directory.EnumerateFiles(Path.Combine(_world.Library, "Series"))
            : [];

    [Fact]
    public async Task A_file_linked_while_the_download_waited_is_kept()
    {
        var (chapterId, _) = _world.Chapter(1, withFile: false);
        var itemId = Queue(chapterId);
        var imported = Path.Combine(_world.Library, "Series", "Imported 001.cbz");
        TestQuality.WriteCbz(imported, 5, 120, 180);
        var bytes = File.ReadAllBytes(imported);
        var importedId = 0;

        var outcome = await RunWhileWaitingAsync(itemId, db =>
        {
            var file = new ChapterFile
            {
                SeriesId = _world.SeriesId, RelativePath = "Series/Imported 001.cbz", Size = bytes.Length,
                DateAdded = DateTime.UtcNow
            };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            importedId = file.Id;
            db.Chapters.Single(c => c.Id == chapterId).ChapterFileId = file.Id;
        });

        Assert.Equal(DownloadOutcome.Settled, outcome);
        using var check = _world.Db.NewContext();
        Assert.Equal(QueueStatus.Cancelled, check.DownloadQueue.Single(q => q.Id == itemId).Status);
        Assert.Equal(importedId, Assert.Single(check.ChapterFiles).Id);
        Assert.Equal(importedId, check.Chapters.Single(c => c.Id == chapterId).ChapterFileId);
        Assert.Equal(bytes, File.ReadAllBytes(imported));
        Assert.Equal([imported], SeriesFolderFiles());
        Assert.False(File.Exists(TmpPath(itemId)));
    }

    [Fact]
    public async Task A_file_restored_with_its_old_date_while_the_download_waited_is_kept()
    {
        var (chapterId, _) = _world.Chapter(1, withFile: false);
        var itemId = Queue(chapterId);
        var restored = Path.Combine(_world.Library, "Series", "Series 001.cbz");
        TestQuality.WriteCbz(restored, 5, 120, 180);
        var bytes = File.ReadAllBytes(restored);

        // What a recycle-bin restore relinks: the file's own row, DateAdded from before the download was queued.
        var outcome = await RunWhileWaitingAsync(itemId, db =>
        {
            var file = new ChapterFile
            {
                SeriesId = _world.SeriesId, RelativePath = "Series/Series 001.cbz", Size = bytes.Length,
                DateAdded = DateTime.UtcNow.AddDays(-30)
            };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            db.Chapters.Single(c => c.Id == chapterId).ChapterFileId = file.Id;
        });

        Assert.Equal(DownloadOutcome.Settled, outcome);
        using var check = _world.Db.NewContext();
        Assert.Equal(QueueStatus.Cancelled, check.DownloadQueue.Single(q => q.Id == itemId).Status);
        Assert.Equal(bytes, File.ReadAllBytes(restored));
        Assert.False(File.Exists(TmpPath(itemId)));
    }

    [Fact]
    public async Task A_file_deleted_on_purpose_while_the_download_waited_stays_deleted()
    {
        var (chapterId, _) = _world.Chapter(1, withFile: false);
        var itemId = Queue(chapterId);
        var removedAt = DateTime.MinValue;

        var outcome = await RunWhileWaitingAsync(itemId, db =>
        {
            removedAt = DateTime.UtcNow;
            db.Chapters.Single(c => c.Id == chapterId).FileRemovedAt = removedAt;
        });

        Assert.Equal(DownloadOutcome.Settled, outcome);
        using var check = _world.Db.NewContext();
        Assert.Equal(QueueStatus.Cancelled, check.DownloadQueue.Single(q => q.Id == itemId).Status);
        Assert.Empty(check.ChapterFiles);
        var chapter = check.Chapters.Single(c => c.Id == chapterId);
        Assert.Null(chapter.ChapterFileId);
        Assert.NotNull(chapter.FileRemovedAt);
        Assert.Empty(SeriesFolderFiles());
        Assert.False(File.Exists(TmpPath(itemId)));
    }

    [Fact]
    public async Task A_chapter_removed_while_the_download_waited_gets_no_file()
    {
        var (chapterId, _) = _world.Chapter(1, withFile: false);
        var itemId = Queue(chapterId);

        var outcome = await RunWhileWaitingAsync(itemId, db =>
            db.Chapters.Remove(db.Chapters.Single(c => c.Id == chapterId)));

        Assert.Equal(DownloadOutcome.Settled, outcome);
        using var check = _world.Db.NewContext();
        Assert.Empty(check.DownloadQueue);
        Assert.Empty(check.ChapterFiles);
        Assert.Empty(SeriesFolderFiles());
        Assert.False(File.Exists(TmpPath(itemId)));
    }

    [Fact]
    public async Task A_chapter_removed_from_a_series_archived_while_the_download_waited_settles_quietly()
    {
        var (chapterId, _) = _world.Chapter(1, withFile: false);
        var itemId = Queue(chapterId);

        var outcome = await RunWhileWaitingAsync(itemId, db =>
        {
            db.Series.Single(s => s.Id == _world.SeriesId).ArchivedAt = DateTime.UtcNow;
            db.Chapters.Remove(db.Chapters.Single(c => c.Id == chapterId));
        });

        Assert.Equal(DownloadOutcome.Settled, outcome);
        using var check = _world.Db.NewContext();
        Assert.Empty(check.DownloadQueue);
        Assert.Empty(check.ChapterFiles);
        Assert.Empty(SeriesFolderFiles());
    }

    [Fact]
    public async Task A_re_download_of_a_chapter_that_already_had_its_file_still_lands()
    {
        var (chapterId, _) = _world.Chapter(1, onDisk: true, pages: 4, width: 80);
        var itemId = Queue(chapterId);

        var outcome = await RunWhileWaitingAsync(itemId, _ => { });

        Assert.Equal(DownloadOutcome.Settled, outcome);
        using var check = _world.Db.NewContext();
        var item = check.DownloadQueue.Single(q => q.Id == itemId);
        Assert.True(item.Status == QueueStatus.Completed, $"{item.Status} {item.ErrorKey}");
        var file = check.ChapterFiles.Single(f => f.Id == check.Chapters.Single(c => c.Id == chapterId).ChapterFileId);
        Assert.True(file.DateAdded >= item.QueuedAt);
        Assert.Equal(UpgradeWorld.Official, file.SourceName);
        Assert.Equal(3, ChapterFileMeasurer.MeasureArchive(Path.Combine(_world.Library, file.RelativePath), 0,
            CancellationToken.None).PageCount);
    }
}
