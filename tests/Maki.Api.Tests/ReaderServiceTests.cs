using System.Data.Common;
using System.IO.Compression;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Parsing;
using Maki.Core.Reading;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// The built-in reader's backend: page ordering agreement with the volume scanner, chapter
/// slicing inside a multi-chapter archive, and how completing a chapter feeds the shared
/// <see cref="ReadingState"/> aggregate.
/// </summary>
public sealed class ReaderServiceTests : IDisposable
{
    /// <summary>Whose reading these tests record. Non-zero, or the query filters hide every row.</summary>
    private const int TestUser = 1;

    private TestDb _db = new();
    private readonly ReadingProgressGate _gate = new();
    private readonly ReaderArchiveCache _archives = new(NullLogger<ReaderArchiveCache>.Instance);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maki-reader-tests", Guid.NewGuid().ToString("N"));

    public ReaderServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _db.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private ReaderService Reader(ReadingSessionService? sessions = null, InertKavitaPusher? pusher = null,
        Func<MakiDbContext, ReadingProgressService>? progress = null, MakiDbContext? scoped = null,
        ICurrentUser? currentUser = null)
    {
        // Narrowed the way a request is: ReaderService reads its owner off the scope.
        var context = scoped ?? _db.NewContext(TestUser);
        // A real pusher would query the database from its fire-and-forget task and race Dispose;
        // see InertKavitaPusher.
        pusher ??= InertKavitaPusher.For(_db.ScopeFactory());
        return new ReaderService(context, _archives,
            progress?.Invoke(context) ??
            new ReadingProgressService(context, _gate, NullLogger<ReadingProgressService>.Instance),
            pusher, sessions ?? new ReadingSessionService(context), NullLogger<ReaderService>.Instance,
            currentUser: currentUser);
    }

    private sealed class FailingTrackProgress(MakiDbContext context)
        : ReadingProgressService(context, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance)
    {
        public override Task<Marks> TrackNativeAsync(int userId, int seriesId, string title,
            double maxChapter, double maxVolume, CancellationToken ct, DateTime? at = null, bool counted = false) =>
            throw new TimeoutException("gate");
    }

    private List<StatsEvent> Events()
    {
        using var db = _db.NewContext();
        return db.StatsEvents.OrderBy(e => e.Id).ToList();
    }

    /// <summary>Writes a CBZ containing the named entries (contents are a 1x1 JPEG-ish stub).</summary>
    private string WriteCbz(string name, params string[] entries)
    {
        var path = Path.Combine(_root, name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var entry in entries)
        {
            using var stream = archive.CreateEntry(entry).Open();
            stream.WriteByte(0xFF);
        }

        return path;
    }

    // ---- page ordering ----

    [Fact]
    public void PageNamesMatchTheVolumeScannersOrdering()
    {
        // Deliberately out of order in the zip, and with a non-image entry mixed in — both
        // readers must land on the same list or chapter slices point at the wrong pages.
        var path = WriteCbz("order.cbz",
            "Series - c002 - p002.png",
            "ComicInfo.xml",
            "Series - c001 - p010.png",
            "Series - c001 - p002.png",
            "Series - c002 - p001.png");

        var pages = CbzReader.PageNames(path);
        var (total, boundaries) = VolumeChapterScanner.ScanCbzBoundaries(path);

        Assert.Equal(total, pages.Count);
        Assert.Equal(4, pages.Count);
        Assert.Equal("Series - c001 - p002.png", pages[0]);
        Assert.Equal([(1m, 0), (2m, 2)], boundaries);
    }

    // ---- slicing ----

    [Fact]
    public async Task SingleChapterArchiveServesEveryPage()
    {
        var (seriesId, chapters) = SeedFromCbz("solo.cbz",
            ["001.jpg", "002.jpg", "003.jpg"], [(7m, null)]);

        var slice = await Reader().SliceAsync(chapters[7m], CancellationToken.None);

        Assert.NotNull(slice);
        Assert.Equal(0, slice.StartPage);
        Assert.Equal(3, slice.PageCount);
        Assert.Equal(seriesId, slice.Series.Id);
    }

    [Fact]
    public async Task VolumeArchiveSlicesEachChapterToItsOwnPages()
    {
        var (_, chapters) = SeedFromCbz("vol1.cbz",
            [
                "S - c001 - p001.png", "S - c001 - p002.png",
                "S - c002 - p001.png",
                "S - c003 - p001.png", "S - c003 - p002.png", "S - c003 - p003.png"
            ],
            [(1m, 1), (2m, 1), (3m, 1)]);

        var reader = Reader();
        var first = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        var middle = await reader.SliceAsync(chapters[2m], CancellationToken.None);
        var last = await reader.SliceAsync(chapters[3m], CancellationToken.None);

        Assert.Equal((0, 2), (first!.StartPage, first.PageCount));
        Assert.Equal((2, 1), (middle!.StartPage, middle.PageCount));
        Assert.Equal((3, 3), (last!.StartPage, last.PageCount));
    }

    [Fact]
    public async Task PageSliceMatchesTheFullSlice()
    {
        var (_, chapters) = SeedFromCbz("vol2.cbz",
            ["S - c001 - p001.png", "S - c002 - p001.png", "S - c002 - p002.png"],
            [(1m, 2), (2m, 2)]);

        var reader = Reader();
        foreach (var chapterId in chapters.Values)
        {
            var full = await reader.SliceAsync(chapterId, CancellationToken.None);
            var slim = await reader.PageSliceAsync(chapterId, CancellationToken.None);

            Assert.NotNull(full);
            Assert.Equal(
                new ReaderService.PageSlice(chapterId, full.ChapterFileId, full.ArchivePath, full.ArchiveSize,
                    full.Pages, full.StartPage, full.PageCount, full.ArchiveStamp),
                slim);
        }
    }

    [Fact]
    public async Task ASameSizeReplacementChangesTheArchiveVersion()
    {
        var (_, chapters) = SeedFromCbz("replaced.cbz", ["001.jpg"], [(1m, null)]);
        var reader = Reader();
        var before = await reader.PageSliceAsync(chapters[1m], CancellationToken.None);

        var path = before!.ArchivePath;
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(5));
        var after = await reader.PageSliceAsync(chapters[1m], CancellationToken.None);

        Assert.Equal(before.ArchiveSize, after!.ArchiveSize);
        Assert.NotEqual(before.ArchiveVersion, after.ArchiveVersion);
    }

    [Fact]
    public async Task PageSliceCacheRespectsRootFolderScopeOnWarmHit()
    {
        // Admin warming a chapter's page slice must never expose it to a restricted user
        // who was not granted that series' root folder.
        var (seriesId, chapters) = SeedFromCbz("scoped.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        var chapterId = chapters[1m];
        int folderId;
        using (var db = _db.NewContext())
        {
            folderId = db.Series.Single(s => s.Id == seriesId).RootFolderId;
        }

        var warm = await Reader().PageSliceAsync(chapterId, CancellationToken.None);
        Assert.NotNull(warm);

        var otherUserId = _db.SeedUser("restricted");
        using var deniedCtx = _db.NewContext(otherUserId, allRootFolders: false);
        var deniedUser = new TestCurrentUser(
            otherUserId, "restricted", MakiPermission.None, allRootFolders: false, rootFolderIds: new HashSet<int> { folderId + 999 });
        var denied = await Reader(scoped: deniedCtx, currentUser: deniedUser).PageSliceAsync(chapterId, CancellationToken.None);
        Assert.Null(denied);

        using var grantedCtx = _db.NewContext(otherUserId, allRootFolders: false);
        var grantedUser = new TestCurrentUser(
            otherUserId, "restricted", MakiPermission.None, allRootFolders: false, rootFolderIds: new HashSet<int> { folderId });
        var granted = await Reader(scoped: grantedCtx, currentUser: grantedUser).PageSliceAsync(chapterId, CancellationToken.None);
        Assert.NotNull(granted);
        Assert.Equal(warm.ChapterFileId, granted.ChapterFileId);
    }

    [Fact]
    public async Task PageSliceCacheServesWarmHitAndEvictsOnSeriesInvalidation()
    {
        // Proves PageSliceAsync actually uses the warm cache (DB unlink without invalidation still
        // returns the warm slice) and that InvalidateSeriesPageSlices evicts it immediately so DB-only
        // chapter unlinks, renumbers, or root-folder moves never serve stale or unauthorized slices.
        var (seriesId, chapters) = SeedFromCbz("evict.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        var chapterId = chapters[1m];

        var first = await Reader().PageSliceAsync(chapterId, CancellationToken.None);
        Assert.NotNull(first);

        using (var db = _db.NewContext())
        {
            var ch = db.Chapters.Single(c => c.Id == chapterId);
            ch.ChapterFileId = null;
            db.SaveChanges();
        }

        // Still warm before invalidation (proving the second call hit the cache, not SQLite).
        var cached = await Reader().PageSliceAsync(chapterId, CancellationToken.None);
        Assert.NotNull(cached);
        Assert.Equal(first.ChapterFileId, cached.ChapterFileId);

        _archives.InvalidateSeriesPageSlices(seriesId);

        var after = await Reader().PageSliceAsync(chapterId, CancellationToken.None);
        Assert.Null(after);
    }

    [Fact]
    public async Task PageSliceCacheDetectsSameTimestampFileSizeChange()
    {
        // A timestamp-preserving in-place replacement changes file length; warm hits must verify
        // both timestamp and length so stale sizes/entries are never served.
        var (_, chapters) = SeedFromCbz("resize.cbz", ["001.jpg"], [(1m, null)]);
        var chapterId = chapters[1m];

        var before = await Reader().PageSliceAsync(chapterId, CancellationToken.None);
        Assert.NotNull(before);

        var originalStamp = File.GetLastWriteTimeUtc(before.ArchivePath);
        var replacement = WriteCbz("resize-new.cbz", "001.jpg", "002.jpg");
        File.Copy(replacement, before.ArchivePath, overwrite: true);
        File.SetLastWriteTimeUtc(before.ArchivePath, originalStamp);
        using (var db = _db.NewContext())
        {
            var file = db.ChapterFiles.Single(f => f.Id == before.ChapterFileId);
            file.Size = new FileInfo(before.ArchivePath).Length;
            db.SaveChanges();
        }

        var after = await Reader().PageSliceAsync(chapterId, CancellationToken.None);
        Assert.NotNull(after);
        Assert.Equal(2, after.PageCount);
        Assert.NotEqual(before.ArchiveSize, after.ArchiveSize);
    }

    [Fact]
    public async Task ChapterWithoutAMarkerFallsBackToTheWholeArchive()
    {
        // Chapter 9 is linked to the file but no page names mention it — serving everything
        // is recoverable, silently serving nothing is not.
        var (_, chapters) = SeedFromCbz("gap.cbz",
            ["S - c001 - p001.png", "S - c002 - p001.png"], [(1m, 1), (9m, 1)]);

        var slice = await Reader().SliceAsync(chapters[9m], CancellationToken.None);

        Assert.Equal((0, 2), (slice!.StartPage, slice.PageCount));
    }

    [Fact]
    public async Task ChapterWhosePagesAreNotContiguousFallsBackToTheWholeArchive()
    {
        // Chapter 1's pages appear in two runs, either side of chapter 2 — scanlation names that
        // sort this way do exist. The boundary list therefore holds c1 twice, and slicing to the
        // first run alone would silently drop the second. Serving everything is the recoverable
        // failure; skipping pages is not.
        // Names chosen so the sorted page order really is c1, c2, c1 — the marker is not what
        // decides ordering, the whole filename is.
        var (_, chapters) = SeedFromCbz("split.cbz",
            [
                "a - c001 - p001.png",
                "b - c002 - p001.png",
                "c - c001 - p002.png",
            ],
            [(1m, 1), (2m, 1)]);

        var slice = await Reader().SliceAsync(chapters[1m], CancellationToken.None);

        Assert.Equal((0, 3), (slice!.StartPage, slice.PageCount));
    }

    // ---- progress ----

    [Fact]
    public async Task CompletingAChapterAdvancesTheSharedMark()
    {
        var (seriesId, chapters) = SeedFromCbz("read.cbz", ["001.jpg", "002.jpg"], [(4m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[4m], CancellationToken.None);

        Assert.False(await reader.SaveProgressAsync(slice!, 0, null, ReaderService.TimeReport.None, CancellationToken.None));
        Assert.True(await reader.SaveProgressAsync(slice!, 1, null, ReaderService.TimeReport.None, CancellationToken.None));

        // The mark is the chapter's number, but reading one chapter is one chapter read.
        var e = Assert.Single(Events());
        Assert.Equal(StatsEventType.ChaptersRead, e.Type);
        Assert.Equal(1, e.Value);

        using var db = _db.NewContext();
        Assert.Equal(4, db.ReadingStates.Single(r => r.SeriesId == seriesId).MaxChapter);
    }

    private async Task ReadAsync(ReaderService reader, int chapterId)
    {
        var slice = await reader.SliceAsync(chapterId, CancellationToken.None);
        Assert.True(await reader.SaveProgressAsync(slice!, 0, true, ReaderService.TimeReport.None, CancellationToken.None));
    }

    private List<int> ChaptersRead() =>
        Events().Where(e => e.Type == StatsEventType.ChaptersRead).Select(e => e.Value).ToList();

    [Fact]
    public async Task TheFirstReadOfASeriesAddedMidwayIsOneChapter()
    {
        var (seriesId, chapters) = SeedFromCbz("midway.cbz", ["S - c150 - p001.jpg", "S - c151 - p001.jpg"], [(150m, null), (151m, null)]);

        await ReadAsync(Reader(), chapters[151m]);

        Assert.Equal([1], ChaptersRead());
        using var db = _db.NewContext();
        Assert.Equal(151, db.ReadingStates.Single(r => r.SeriesId == seriesId).MaxChapter);
    }

    [Fact]
    public async Task SkippingAheadIsOneChapter()
    {
        var (_, chapters) = SeedFromCbz("skip.cbz", ["S - c005 - p001.jpg", "S - c100 - p001.jpg"], [(5m, null), (100m, null)]);
        var reader = Reader();

        await ReadAsync(reader, chapters[5m]);
        await ReadAsync(reader, chapters[100m]);

        Assert.Equal([1, 1], ChaptersRead());
    }

    [Fact]
    public async Task TheNextChapterIsOneChapter()
    {
        var (_, chapters) = SeedFromCbz("next.cbz", ["S - c005 - p001.jpg", "S - c006 - p001.jpg"], [(5m, null), (6m, null)]);
        var reader = Reader();

        await ReadAsync(reader, chapters[5m]);
        await ReadAsync(reader, chapters[6m]);

        Assert.Equal([1, 1], ChaptersRead());
    }

    [Fact]
    public async Task ADecimalChapterReadAfterItsWholeNumberCounts()
    {
        var (_, chapters) = SeedFromCbz("decimal.cbz", ["S - c010 - p001.jpg", "S - c010.5 - p001.jpg", "S - c011 - p001.jpg"], [(10m, null), (10.5m, null), (11m, null)]);
        var reader = Reader();

        await ReadAsync(reader, chapters[10m]);
        await ReadAsync(reader, chapters[10.5m]);
        await ReadAsync(reader, chapters[11m]);

        Assert.Equal([1, 1, 1], ChaptersRead());
    }

    /// <summary>
    /// Ticking chapters off the table is not reading them today: it raises the mark silently, the
    /// same way watched does, so the next genuine read still counts one.
    /// </summary>
    [Fact]
    public async Task BulkMarkReadIsSilentAndRaisesTheMark()
    {
        var (seriesId, chapters) = SeedFromCbz("bulk.cbz", ["001.jpg", "002.jpg"],
            [(1m, null), (2m, null), (3m, null)]);
        var reader = Reader();

        var updated = await reader.MarkReadAsync([chapters[1m], chapters[2m]], CancellationToken.None);

        Assert.Equal(2, updated);
        Assert.Empty(Events());
        using (var db = _db.NewContext(TestUser))
        {
            var rows = db.ChapterProgress.Where(p => p.SeriesId == seriesId).ToList();
            Assert.Equal(2, rows.Count);
            Assert.All(rows, r => Assert.True(r is { Completed: true, Watched: false, PageCount: 2, PageIndex: 1 }));
            Assert.All(rows, r => Assert.True(r.BulkMarked));
            Assert.Equal(2, db.ReadingStates.Single(r => r.SeriesId == seriesId).MaxChapter);
        }

        await ReadAsync(reader, chapters[3m]);
        Assert.Equal([1], ChaptersRead());
        using var after = _db.NewContext(TestUser);
        Assert.False(after.ChapterProgress.Single(p => p.ChapterId == chapters[3m]).BulkMarked);
    }

    [Fact]
    public async Task ReadingABulkMarkedChapterAfterMarkingItUnreadIsAGenuineRead()
    {
        var (_, chapters) = SeedFromCbz("bulkunread.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        var reader = Reader();
        await reader.MarkReadAsync([chapters[1m]], CancellationToken.None);
        await reader.ClearProgressAsync(chapters[1m], CancellationToken.None);

        await ReadAsync(reader, chapters[1m]);

        using var db = _db.NewContext(TestUser);
        var row = db.ChapterProgress.Single(p => p.ChapterId == chapters[1m]);
        Assert.True(row.Completed);
        Assert.False(row.BulkMarked);
    }

    [Fact]
    public async Task BulkMarkReadUsesTheMeasuredPageCountWithoutOpeningTheArchive()
    {
        var (seriesId, chapters) = SeedFromCbz("measured.cbz", ["001.jpg"], [(1m, null)]);
        using (var db = _db.NewContext())
        {
            db.ChapterFiles.Single(f => f.SeriesId == seriesId).PageCount = 24;
            db.SaveChanges();
        }
        File.Delete(Path.Combine(_root, "measured.cbz"));

        Assert.Equal(1, await Reader().MarkReadAsync([chapters[1m]], CancellationToken.None));

        using var after = _db.NewContext(TestUser);
        Assert.Equal(24, after.ChapterProgress.Single(p => p.ChapterId == chapters[1m]).PageCount);
    }

    [Fact]
    public async Task BulkMarkUnreadTombstonesEveryRow()
    {
        var (seriesId, chapters) = SeedFromCbz("bulkunread.cbz", ["S - c001 - p001.jpg", "S - c002 - p001.jpg"], [(1m, null), (2m, null)]);
        var reader = Reader();
        await reader.MarkReadAsync([chapters[1m], chapters[2m]], CancellationToken.None);

        await reader.ClearProgressAsync([chapters[1m], chapters[2m]], CancellationToken.None);

        using var db = _db.NewContext(TestUser);
        var rows = db.ChapterProgress.Where(p => p.SeriesId == seriesId).ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.True(r is { Completed: false, Watched: false, PageIndex: 0 }));
        Assert.All(rows, r => Assert.NotNull(r.UnreadAt));
    }

    [Fact]
    public async Task IndependentWritersForOneChapterShareASingleRow()
    {
        // Each request gets its own scope, so each writer holds a DbContext that has never seen
        // the row. OPDS page streaming is the first caller where several of those overlap for one
        // chapter (a reading app prefetching pages), and the unique index over ChapterId is what
        // keeps them from stacking duplicates. Sequential here on purpose: TestDb shares a single
        // SqliteConnection between contexts, so genuinely parallel writers would be racing the
        // fixture's connection rather than the index. The lost-insert retry in SaveProgressAsync
        // covers the interleaving this cannot reproduce.
        var (_, chapters) = SeedFromCbz("race.cbz",
            ["001.jpg", "002.jpg", "003.jpg", "004.jpg", "005.jpg"], [(1m, null)]);

        foreach (var page in (int[])[0, 2, 1, 3])
        {
            var reader = Reader();
            var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
            await reader.SaveProgressAsync(slice!, page, null, ReaderService.TimeReport.None, CancellationToken.None);
        }

        using var db = _db.NewContext();
        var row = Assert.Single(db.ChapterProgress);
        Assert.Equal(chapters[1m], row.ChapterId);
        // The resume position is absolute and free to move backwards, so the last write wins.
        Assert.Equal(3, row.PageIndex);
        Assert.False(row.Completed);
    }

    [Fact]
    public async Task ReachingTheLastPageTwiceOnlyCountsOnce()
    {
        var (_, chapters) = SeedFromCbz("twice.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);

        await reader.SaveProgressAsync(slice!, 1, null, ReaderService.TimeReport.None, CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 0, null, ReaderService.TimeReport.None, CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 1, null, ReaderService.TimeReport.None, CancellationToken.None);

        Assert.Single(Events());
    }

    // ---- offset within a page ----

    private ChapterProgress Progress()
    {
        using var db = _db.NewContext();
        return db.ChapterProgress.AsNoTracking().Single();
    }

    [Fact]
    public async Task AnOffsetWithinThePageIsStoredClampedAndResumed()
    {
        var (_, chapters) = SeedFromCbz("offset.cbz", ["001.jpg", "002.jpg", "003.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);

        await reader.SaveProgressAsync(slice!, 1, null, ReaderService.TimeReport.None, CancellationToken.None, pageOffset: 0.625);
        Assert.Equal(0.625, Progress().PageOffset);
        Assert.Equal(0.625, ReaderService.ResumeOffsetFor(Progress(), slice!.PageCount));

        await reader.SaveProgressAsync(slice, 1, null, ReaderService.TimeReport.None, CancellationToken.None, pageOffset: 3);
        Assert.Equal(1, Progress().PageOffset);

        await reader.SaveProgressAsync(slice, 1, null, ReaderService.TimeReport.None, CancellationToken.None, pageOffset: double.NaN);
        Assert.Equal(0, Progress().PageOffset);
    }

    [Fact]
    public async Task AWriteWithoutAnOffsetPutsThePositionAtThePagesTop()
    {
        // OPDS, Komga and KOReader report pages only, through this same call with no offset.
        var (_, chapters) = SeedFromCbz("external.cbz", ["001.jpg", "002.jpg", "003.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 1, null, ReaderService.TimeReport.None, CancellationToken.None, pageOffset: 0.5);

        await reader.SaveProgressAsync(slice!, 1, null, ReaderService.TimeReport.None, CancellationToken.None);

        var row = Progress();
        Assert.Equal(1, row.PageIndex);
        Assert.Equal(0, row.PageOffset);
    }

    [Fact]
    public async Task AStaleReplayKeepsTheStoredOffsetWithTheStoredPage()
    {
        var (_, chapters) = SeedFromCbz("stale.cbz", ["001.jpg", "002.jpg", "003.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 1, null, ReaderService.TimeReport.None, CancellationToken.None, pageOffset: 0.4);

        await reader.SaveProgressAsync(slice!, 0, null, ReaderService.TimeReport.None, CancellationToken.None,
            clientTime: DateTime.UtcNow.AddHours(-1), opId: "old", pageOffset: 0.9);

        var row = Progress();
        Assert.Equal(1, row.PageIndex);
        Assert.Equal(0.4, row.PageOffset);
    }

    [Fact]
    public async Task NoOffsetResumesAFinishedChapterOrOneMarkedUnread()
    {
        var (_, chapters) = SeedFromCbz("done.cbz", ["001.jpg", "002.jpg", "003.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 1, true, ReaderService.TimeReport.None, CancellationToken.None, pageOffset: 0.5);
        Assert.Equal(0, ReaderService.ResumeOffsetFor(Progress(), slice!.PageCount));

        await reader.ClearProgressAsync(chapters[1m], CancellationToken.None);
        Assert.Equal(0, Progress().PageOffset);

        await reader.SaveProgressAsync(slice, 2, null, ReaderService.TimeReport.None, CancellationToken.None, pageOffset: 0.5);
        // A position past the end belongs to a longer file since replaced; the page resets, so the offset does too.
        Assert.Equal(0, ReaderService.ResumeOffsetFor(Progress(), pageCount: 2));
        Assert.Equal(0, ReaderService.ResumeOffsetFor(null, slice.PageCount));
    }

    [Fact]
    public async Task MarkingUnreadLeavesATombstoneAndNeverLowersTheSharedMark()
    {
        var (seriesId, chapters) = SeedFromCbz("unread.cbz", ["001.jpg"], [(6m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[6m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 0, true, ReaderService.TimeReport.None, CancellationToken.None);

        await reader.ClearProgressAsync(chapters[6m], CancellationToken.None);

        using var db = _db.NewContext();
        // The row survives as a tombstone rather than being deleted: for a Kavita-tracked series the
        // next scrobble tick would otherwise re-mark the chapter read from Kavita's own flag.
        var row = db.ChapterProgress.Single();
        Assert.False(row.Completed);
        Assert.Equal(0, row.PageIndex);
        Assert.NotNull(row.UnreadAt);
        Assert.Equal(6, db.ReadingStates.Single(r => r.SeriesId == seriesId).MaxChapter);
    }

    [Fact]
    public async Task ReadingAgainAfterMarkingUnreadClearsTheTombstone()
    {
        var (_, chapters) = SeedFromCbz("again.cbz", ["001.jpg"], [(6m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[6m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 0, true, ReaderService.TimeReport.None, CancellationToken.None);
        await reader.ClearProgressAsync(chapters[6m], CancellationToken.None);

        await reader.SaveProgressAsync(slice!, 0, true, ReaderService.TimeReport.None, CancellationToken.None);

        using var db = _db.NewContext();
        var row = db.ChapterProgress.Single();
        Assert.True(row.Completed);
        Assert.Null(row.UnreadAt);
    }

    private async Task<(ReaderService Reader, Dictionary<decimal, int> Chapters)> SeedFinishableAsync()
    {
        var (seriesId, chapters) = SeedFromCbz("reread.cbz", ["S - c001 - p001.jpg", "S - c002 - p001.jpg", "S - c003 - p001.jpg"], [(1m, null), (2m, null), (3m, null)]);
        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == seriesId).Status = SeriesStatus.Completed;
            db.SaveChanges();
        }

        return (Reader(), chapters);
    }

    private static async Task ReadChaptersAsync(ReaderService reader, params int[] chapterIds)
    {
        foreach (var id in chapterIds)
        {
            var slice = await reader.SliceAsync(id, CancellationToken.None);
            await reader.SaveProgressAsync(slice!, 0, true, ReaderService.TimeReport.None, CancellationToken.None);
        }
    }

    private int Finishes() => Events().Count(e => e.Type == StatsEventType.SeriesFinished);

    [Fact]
    public async Task ReadingASeriesAgainFromTheStartCountsASecondFinish()
    {
        var (reader, c) = await SeedFinishableAsync();
        await ReadChaptersAsync(reader, c[1m], c[2m], c[3m]);
        Assert.Equal(1, Finishes());

        await reader.ClearProgressAsync([c[1m], c[2m], c[3m]], CancellationToken.None);
        await ReadChaptersAsync(reader, c[1m]);
        // The stored mark still says chapter 3, which must not make the first chapter of a reread a finish.
        Assert.Equal(1, Finishes());

        await ReadChaptersAsync(reader, c[2m], c[3m]);
        Assert.Equal(2, Finishes());
    }

    /// <summary>Two volumes of three chapters, each numbered 1 to 3.</summary>
    private (ReaderService Reader, int SeriesId, int[] Chapters) SeedRestarting()
    {
        var seriesId = SeedSeriesAt();
        var ids = new List<int>();
        foreach (var volume in new[] { 1, 2 })
        foreach (var number in new[] { 1m, 2m, 3m })
        {
            ids.Add(LinkChapters(seriesId, WriteCbz($"v{volume}c{number}.cbz", "001.jpg"), [(number, volume)]).Single().Id);
        }

        using var db = _db.NewContext();
        db.Series.Single(s => s.Id == seriesId).Status = SeriesStatus.Completed;
        db.SaveChanges();
        return (Reader(), seriesId, [.. ids]);
    }

    private int ChaptersCounted() => Events().Where(e => e.Type == StatsEventType.ChaptersRead).Sum(e => e.Value);

    [Fact]
    public async Task EveryChapterCountsWhenTheNumbersStartOverInEachVolume()
    {
        var (reader, _, c) = SeedRestarting();

        await ReadChaptersAsync(reader, c[..3]);
        Assert.Equal((3, 0), (ChaptersCounted(), Finishes()));

        await ReadChaptersAsync(reader, c[3..5]);
        Assert.Equal((5, 0), (ChaptersCounted(), Finishes()));

        await ReadChaptersAsync(reader, c[5]);
        Assert.Equal((6, 1), (ChaptersCounted(), Finishes()));

        // Marked unread and read again: neither chapter nor finish counts twice.
        await reader.ClearProgressAsync(c[5], CancellationToken.None);
        await ReadChaptersAsync(reader, c[5]);
        Assert.Equal((6, 1), (ChaptersCounted(), Finishes()));
    }

    [Fact]
    public async Task ReadingAnotherLanguageOfAChapterCountsOnceWhenTheNumbersStartOver()
    {
        var (reader, seriesId, c) = SeedRestarting();
        var copy = LinkChapters(seriesId, WriteCbz("copy.cbz", "001.jpg"), [(1m, 2)]).Single().Id;
        using (var db = _db.NewContext())
        {
            db.Chapters.Single(x => x.Id == copy).Language = "fr";
            db.SaveChanges();
        }

        await ReadChaptersAsync(reader, c[3], copy);

        Assert.Equal(1, ChaptersCounted());
    }

    [Fact]
    public async Task ReadingACopyCountsWhenTheOtherLanguageWasOnlyTickedAsWatched()
    {
        var (reader, seriesId, c) = SeedRestarting();
        var copy = LinkChapters(seriesId, WriteCbz("copy.cbz", "001.jpg"), [(1m, 2)]).Single().Id;
        using (var db = _db.NewContext())
        {
            db.Chapters.Single(x => x.Id == copy).Language = "fr";
            db.SaveChanges();
        }

        await reader.MarkWatchedAsync([c[3]], CancellationToken.None);
        await ReadChaptersAsync(reader, copy);

        Assert.Equal(1, ChaptersCounted());
    }

    /// <summary>Before a second volume was listed the mark counted the first, which leaves no token on the rows.</summary>
    [Fact]
    public async Task AChapterTheMarkCountedIsNotCountedAgainAfterTheNumbersStartOver()
    {
        var (reader, seriesId, c) = SeedRestarting();
        using (var db = _db.NewContext())
        {
            db.Chapters.Where(x => x.SeriesId == seriesId && x.Volume == 2).ExecuteUpdate(u => u.SetProperty(x => x.Volume, (int?)null));
        }

        await ReadChaptersAsync(reader, c[..2]);
        Assert.Equal(2, ChaptersCounted());
        using (var db = _db.NewContext())
        {
            db.Chapters.Where(x => x.SeriesId == seriesId && x.Volume == null).ExecuteUpdate(u => u.SetProperty(x => x.Volume, 2));
        }

        await reader.ClearProgressAsync(c[1], CancellationToken.None);
        await ReadChaptersAsync(Reader(), c[1]);
        Assert.Equal(2, ChaptersCounted());

        await ReadChaptersAsync(Reader(), c[2]);
        Assert.Equal(3, ChaptersCounted());
    }

    [Fact]
    public async Task ChaptersWithoutAVolumeAfterTheLastOneAreTheEndWhenTheNumbersStartOver()
    {
        var (reader, seriesId, c) = SeedRestarting();
        var epilogue = LinkChapters(seriesId, WriteCbz("epilogue.cbz", "001.jpg"), [(4m, null)]).Single().Id;

        await ReadChaptersAsync(reader, c);
        Assert.Equal((6, 0), (ChaptersCounted(), Finishes()));

        await ReadChaptersAsync(reader, epilogue);
        Assert.Equal((7, 1), (ChaptersCounted(), Finishes()));
    }

    [Fact]
    public async Task ReadingOnlyTheLastChapterAgainIsNotAnotherFinish()
    {
        var (reader, c) = await SeedFinishableAsync();
        await ReadChaptersAsync(reader, c[1m], c[2m], c[3m]);

        await reader.ClearProgressAsync(c[3m], CancellationToken.None);
        await ReadChaptersAsync(reader, c[3m]);
        await ReadChaptersAsync(reader, c[3m]);

        Assert.Equal(1, Finishes());
    }

    [Fact]
    public async Task ASeriesMarkedReadInBulkNeedsAGenuineReadThroughToCountAsFinished()
    {
        var (reader, c) = await SeedFinishableAsync();
        await reader.MarkReadAsync([c[1m], c[2m], c[3m]], CancellationToken.None);

        await reader.ClearProgressAsync(c[3m], CancellationToken.None);
        await ReadChaptersAsync(reader, c[3m]);
        Assert.Equal(0, Finishes());

        await reader.ClearProgressAsync([c[1m], c[2m], c[3m]], CancellationToken.None);
        await ReadChaptersAsync(reader, c[1m], c[2m], c[3m]);
        Assert.Equal(1, Finishes());
    }

    [Fact]
    public async Task VolumeMarkOnlyAdvancesWhenEveryChapterInItIsRead()
    {
        var (seriesId, chapters) = SeedFromCbz("v2.cbz",
            ["S - c010 - p001.png", "S - c011 - p001.png"], [(10m, 2), (11m, 2)]);
        var reader = Reader();

        var first = await reader.SliceAsync(chapters[10m], CancellationToken.None);
        await reader.SaveProgressAsync(first!, 0, true, ReaderService.TimeReport.None, CancellationToken.None);

        using (var db = _db.NewContext())
        {
            Assert.Equal(0, db.ReadingStates.Single(r => r.SeriesId == seriesId).MaxVolume);
        }

        var second = await reader.SliceAsync(chapters[11m], CancellationToken.None);
        await reader.SaveProgressAsync(second!, 0, true, ReaderService.TimeReport.None, CancellationToken.None);

        using (var db = _db.NewContext())
        {
            Assert.Equal(2, db.ReadingStates.Single(r => r.SeriesId == seriesId).MaxVolume);
        }
    }

    [Fact]
    public async Task OneShotRecordsAReadWithoutMovingTheMark()
    {
        var seriesId = SeedSeriesAt();
        var path = WriteCbz("oneshot.cbz", "001.jpg");
        var chapterId = LinkChapters(seriesId, path, [(null, null)]).Single().Id;

        var reader = Reader();
        var slice = await reader.SliceAsync(chapterId, CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 0, true, ReaderService.TimeReport.None, CancellationToken.None);

        var e = Assert.Single(Events());
        Assert.Equal(StatsEventType.ChaptersRead, e.Type);
        Assert.Equal(1, e.Value);

        // No high-water row at all: there is no number to raise the mark to, and the library's
        // read count only ever counts numbered chapters, so the two stay consistent.
        using var db = _db.NewContext();
        Assert.Empty(db.ReadingStates.Where(r => r.SeriesId == seriesId).ToList());
    }

    [Fact]
    public async Task NativeReadPicksTheFurthestRowWhenASeriesHasSeveral()
    {
        // Two Kavita series resolving to one local series is legal, so this series carries two
        // reading states. The lagging row was touched most recently, which is exactly what the
        // Kavita pass does to every row it processes on every tick.
        var (seriesId, chapters) = SeedFromCbz("dupes.cbz", ["001.jpg", "002.jpg"], [(11m, null)]);
        using (var db = _db.NewContext())
        {
            var old = DateTime.UtcNow.AddHours(-1);
            db.ReadingStates.Add(new ReadingState
            {
                UserId = 1,
                KavitaSeriesId = 1, SeriesId = seriesId, Title = "Reader Series",
                MaxChapter = 10, LastProgressAt = old, UpdatedAt = old,
            });
            db.ReadingStates.Add(new ReadingState
            {
                UserId = 1,
                KavitaSeriesId = 2, SeriesId = seriesId, Title = "Reader Series",
                MaxChapter = 5, LastProgressAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[11m], CancellationToken.None);
        Assert.True(await reader.SaveProgressAsync(slice!, 1, null, ReaderService.TimeReport.None, CancellationToken.None));

        // One chapter read, so one chapter counted. Ordering by UpdatedAt would land on the row
        // sitting at 5 and bill Rewind for six chapters.
        var e = Assert.Single(Events());
        Assert.Equal(StatsEventType.ChaptersRead, e.Type);
        Assert.Equal(1, e.Value);

        using var after = _db.NewContext();
        Assert.Equal(11, after.ReadingStates.Single(r => r.KavitaSeriesId == 1).MaxChapter);
        Assert.Equal(5, after.ReadingStates.Single(r => r.KavitaSeriesId == 2).MaxChapter);
    }

    // ---- replayed offline writes ----

    private static readonly CancellationToken None = CancellationToken.None;

    private async Task<(ReaderService Reader, ReaderService.ChapterSlice Slice)> ThreePagesAsync(string name)
    {
        var (_, chapters) = SeedFromCbz(name, ["001.jpg", "002.jpg", "003.jpg"], [(1m, null)]);
        var reader = Reader();
        return (reader, (await reader.SliceAsync(chapters[1m], None))!);
    }

    private ChapterProgress Row()
    {
        using var db = _db.NewContext();
        return db.ChapterProgress.Single();
    }

    private void Backdate(TimeSpan by)
    {
        using var db = _db.NewContext();
        var row = db.ChapterProgress.Single();
        row.UpdatedAt -= by;
        if (row.UnreadAt is { } unread)
        {
            row.UnreadAt = unread - by;
        }

        db.SaveChanges();
    }

    [Fact]
    public async Task AReplayedOpIdChangesNothingEvenAfterALaterLiveWrite()
    {
        var (reader, slice) = await ThreePagesAsync("op-replay.cbz");

        await reader.SaveProgressAsync(slice, 0, null, new(60, false), None, opId: "a");
        await reader.SaveProgressAsync(slice, 1, null, new(30, false), None, opId: "b");
        Assert.False(await reader.SaveProgressAsync(slice, 0, null, new(60, true), None,
            DateTime.UtcNow.AddMinutes(-5), "a"));

        var row = Row();
        Assert.Equal(1, row.PageIndex);
        Assert.Equal(90, row.ReadSeconds);
        Assert.Equal("a b", row.RecentOpIds);
    }

    [Fact]
    public async Task OnlyTheLatestOpIdsAreRemembered()
    {
        var (reader, slice) = await ThreePagesAsync("op-window.cbz");

        for (var i = 0; i <= ReaderService.RecentOpIdLimit; i++)
        {
            await reader.SaveProgressAsync(slice, 0, null, new(1, false), None, opId: $"op{i}");
        }

        var ids = Row().RecentOpIds!.Split(' ');
        Assert.Equal(ReaderService.RecentOpIdLimit, ids.Length);
        Assert.DoesNotContain("op0", ids);
        Assert.Equal($"op{ReaderService.RecentOpIdLimit}", ids[^1]);
    }

    [Fact]
    public async Task AStaleWriteKeepsThePositionAndUpdatedAtButAddsItsTime()
    {
        var (reader, slice) = await ThreePagesAsync("stale.cbz");
        await reader.SaveProgressAsync(slice, 1, null, ReaderService.TimeReport.None, None);
        var before = Row();

        await reader.SaveProgressAsync(slice, 0, null, new(120, true), None, DateTime.UtcNow.AddHours(-1), "q1");

        var row = Row();
        Assert.Equal(1, row.PageIndex);
        Assert.Equal(before.UpdatedAt, row.UpdatedAt);
        Assert.Equal(120, row.ReadSeconds);
        Assert.False(row.Completed);
    }

    [Fact]
    public async Task AFreshClientTimeDatesTheWrite()
    {
        var (reader, slice) = await ThreePagesAsync("fresh.cbz");
        var at = DateTime.UtcNow.AddHours(-2);

        Assert.True(await reader.SaveProgressAsync(slice, 2, true, new(300, true), None, at, "q1"));

        var row = Row();
        Assert.Equal(at, row.UpdatedAt);
        Assert.Equal(at, row.StartedAt);
        Assert.Equal(at, row.CompletedAt);
        Assert.Equal(2, row.PageIndex);
        var events = Events();
        Assert.Equal(at, Assert.Single(events, e => e.Type == StatsEventType.ReadingTime).Timestamp);
        Assert.Equal(at, Assert.Single(events, e => e.Type == StatsEventType.ChaptersRead).Timestamp);
        Assert.Equal(at, Assert.Single(Sessions()).EndedAt);
    }

    [Fact]
    public async Task AReplayDatesOnlyItsOwnSecondsAndLeavesLiveBankedTimeForTheNextFlush()
    {
        var (reader, slice) = await ThreePagesAsync("replaytime.cbz");
        var yesterday = DateTime.UtcNow.AddDays(-1);

        await reader.SaveProgressAsync(slice, 0, null, new(100, false), None);
        Assert.Empty(Events());

        await reader.SaveProgressAsync(slice, 0, null, new(200, true), None, yesterday, "q1");

        var replayed = Assert.Single(Events(), e => e.Type == StatsEventType.ReadingTime);
        Assert.Equal(200, replayed.Value);
        Assert.Equal(yesterday, replayed.Timestamp);
        Assert.Equal(200, Row().ReportedSeconds);

        var before = DateTime.UtcNow;
        await reader.SaveProgressAsync(slice, 1, null, new(30, true), None);

        var times = Events().Where(e => e.Type == StatsEventType.ReadingTime).OrderBy(e => e.Timestamp).ToList();
        Assert.Equal(2, times.Count);
        Assert.Equal(130, times[1].Value);
        Assert.True(times[1].Timestamp >= before.AddSeconds(-1));
        Assert.Equal(330, Row().ReportedSeconds);
        Assert.Equal(330, Row().ReadSeconds);
    }

    [Fact]
    public async Task AClientTimeIsClampedToTheAcceptedWindow()
    {
        var (reader, slice) = await ThreePagesAsync("clamp.cbz");

        await reader.SaveProgressAsync(slice, 0, null, ReaderService.TimeReport.None, None, DateTime.UtcNow.AddDays(1));
        Assert.True(Row().UpdatedAt <= DateTime.UtcNow);

        await reader.SaveProgressAsync(slice, 1, null, ReaderService.TimeReport.None, None, DateTime.UtcNow.AddDays(-90));
        Assert.Equal(0, Row().PageIndex);
    }

    [Fact]
    public async Task MarkingUnreadAfterTheOfflineCompletionWins()
    {
        var (reader, slice) = await ThreePagesAsync("unread-after.cbz");
        var offline = DateTime.UtcNow.AddHours(-1);
        await reader.SaveProgressAsync(slice, 1, null, ReaderService.TimeReport.None, None);
        await reader.ClearProgressAsync(slice.Chapter.Id, None);

        Assert.False(await reader.SaveProgressAsync(slice, 2, true, new(60, true), None, offline, "q1"));

        var row = Row();
        Assert.False(row.Completed);
        Assert.NotNull(row.UnreadAt);
        Assert.Equal(0, row.PageIndex);
        Assert.Equal(60, row.ReadSeconds);
    }

    [Fact]
    public async Task MarkingUnreadBeforeTheOfflineCompletionIsUndoneByIt()
    {
        var (reader, slice) = await ThreePagesAsync("unread-before.cbz");
        await reader.SaveProgressAsync(slice, 1, null, ReaderService.TimeReport.None, None);
        await reader.ClearProgressAsync(slice.Chapter.Id, None);
        Backdate(TimeSpan.FromHours(2));

        var replay = Reader();
        Assert.True(await replay.SaveProgressAsync(slice, 2, true, new(60, true), None,
            DateTime.UtcNow.AddHours(-1), "q1"));

        var row = Row();
        Assert.True(row.Completed);
        Assert.Null(row.UnreadAt);
    }

    [Fact]
    public async Task AStaleCompletingReplayCompletesTheChapterButKeepsTheLivePosition()
    {
        var (reader, slice) = await ThreePagesAsync("stale-complete.cbz");
        var offline = DateTime.UtcNow.AddHours(-1);
        await reader.SaveProgressAsync(slice, 0, null, ReaderService.TimeReport.None, None);
        var before = Row();

        Assert.True(await reader.SaveProgressAsync(slice, 2, true, new(60, true), None, offline, "q1"));

        var row = Row();
        Assert.True(row.Completed);
        Assert.Equal(0, row.PageIndex);
        Assert.Equal(before.UpdatedAt, row.UpdatedAt);
        Assert.Equal(offline, row.CompletedAt);
        Assert.Equal(offline, Assert.Single(Events(), e => e.Type == StatsEventType.ChaptersRead).Timestamp);
    }

    [Fact]
    public async Task ALiveWriteAfterAQueuedCompletionDoesNotUncompleteIt()
    {
        var (reader, slice) = await ThreePagesAsync("sticky.cbz");
        await reader.SaveProgressAsync(slice, 2, true, new(60, true), None, DateTime.UtcNow.AddHours(-1), "q1");

        await reader.SaveProgressAsync(slice, 0, null, ReaderService.TimeReport.None, None, opId: "live");

        var row = Row();
        Assert.True(row.Completed);
        Assert.Equal(0, row.PageIndex);
    }

    [Fact]
    public async Task WritesWithoutClientTimeOrOpIdBehaveAsBefore()
    {
        var (reader, slice) = await ThreePagesAsync("plain.cbz");
        await reader.SaveProgressAsync(slice, 1, null, ReaderService.TimeReport.None, None);

        await reader.SaveProgressAsync(slice, 0, null, new(30, false), None);

        var row = Row();
        Assert.Equal(0, row.PageIndex);
        Assert.Equal(30, row.ReadSeconds);
        Assert.False(row.Completed);
        Assert.Null(row.RecentOpIds);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("3f2a9c1e-5b7d-4e8f-9a0b-1c2d3e4f5a6b", true)]
    [InlineData("", false)]
    [InlineData("two words", false)]
    public void OpIdsAreValidated(string? opId, bool valid) =>
        Assert.Equal(valid, ReaderService.IsValidOpId(opId));

    [Fact]
    public void AnOverlongOpIdIsInvalid() =>
        Assert.False(ReaderService.IsValidOpId(new string('a', ReaderService.MaxOpIdLength + 1)));

    // ---- offline copies ----

    [Fact]
    public async Task ArchiveVersionsOmitChaptersTheCallerCannotSeeAndNullTheUnreadableOnes()
    {
        var (seriesId, shared) = SeedFromCbz("granted.cbz", ["S - c001 - p001.png", "S - c002 - p001.png"],
            [(1m, null), (2m, null)]);
        var (_, hidden) = SeedFromCbz("hidden.cbz", ["001.jpg"], [(1m, null)]);
        var gonePath = WriteCbz("gone.cbz", "001.jpg");
        var gone = LinkChapters(seriesId, gonePath, [(4m, null)]).Single().Id;
        File.Delete(gonePath);
        var restricted = _db.SeedUser("restricted", MakiPermission.None, allRootFolders: false);
        int noFile;
        using (var db = _db.NewContext())
        {
            var chapter = new Chapter { SeriesId = seriesId, Number = 3m, Language = "en" };
            db.Chapters.Add(chapter);
            db.UserRootFolders.Add(new UserRootFolder
            {
                UserId = restricted,
                RootFolderId = db.Series.Single(s => s.Id == seriesId).RootFolderId
            });
            db.SaveChanges();
            noFile = chapter.Id;
        }

        var reader = Reader(scoped: _db.NewContext(restricted, allRootFolders: false));
        var versions = await reader.ArchiveVersionsAsync(
            [shared[1m], shared[2m], hidden[1m], gone, noFile, 999_999], None);

        var slice = await Reader().SliceAsync(shared[1m], None);
        var goneFileId = _db.NewContext().Chapters.Single(c => c.Id == gone).ChapterFileId!.Value;
        Assert.Equal(
            [
                (shared[1m], slice!.ChapterFileId, (string?)slice.ArchiveVersion),
                (shared[2m], slice.ChapterFileId, slice.ArchiveVersion),
                (gone, goneFileId, null)
            ],
            versions.OrderBy(v => v.ChapterId).Select(v => (v.ChapterId, v.ChapterFileId, v.ArchiveVersion)).ToList());
    }

    // ---- reading time ----

    [Fact]
    public async Task ReadingTimeBanksUntilItIsWorthAnEvent()
    {
        var (seriesId, chapters) = SeedFromCbz("clock.cbz", ["001.jpg", "002.jpg", "003.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);

        // Four minutes across two page turns is under the flush threshold: it is on the row, and
        // not yet in the log. One event per page turn would append a row every few seconds.
        await reader.SaveProgressAsync(slice!, 0, null, new(120, false), CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 1, null, new(120, false), CancellationToken.None);

        Assert.Empty(Events());
        using (var db = _db.NewContext())
        {
            var row = db.ChapterProgress.Single();
            Assert.Equal(240, row.ReadSeconds);
            Assert.Equal(0, row.ReportedSeconds);
        }

        await reader.SaveProgressAsync(slice!, 1, null, new(120, false), CancellationToken.None);

        var e = Assert.Single(Events());
        Assert.Equal(StatsEventType.ReadingTime, e.Type);
        Assert.Equal(360, e.Value);
        Assert.Equal(seriesId, e.SeriesId);

        using var after = _db.NewContext();
        Assert.Equal(360, after.ChapterProgress.Single().ReportedSeconds);
    }

    [Fact]
    public async Task FinishingAChapterFlushesTheRemainder()
    {
        // The leftover under the threshold is real time spent, and once the chapter is done no
        // further page turn will ever come along to carry it over.
        var (_, chapters) = SeedFromCbz("last.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);

        await reader.SaveProgressAsync(slice!, 0, null, new(30, false), CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 1, null, new(45, false), CancellationToken.None);

        var time = Assert.Single(Events(), e => e.Type == StatsEventType.ReadingTime);
        Assert.Equal(75, time.Value);
    }

    [Fact]
    public async Task EndingASittingFlushesAChapterThatWasNeverFinished()
    {
        // Three minutes on a chapter, then the tab closes. Waiting for the threshold would hold
        // that time until the chapter was completed, which for an abandoned one is never.
        var (_, chapters) = SeedFromCbz("abandoned.cbz",
            ["001.jpg", "002.jpg", "003.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);

        await reader.SaveProgressAsync(slice!, 0, null, new(90, false), CancellationToken.None);
        Assert.Empty(Events());

        await reader.SaveProgressAsync(slice!, 1, null, new(90, true), CancellationToken.None);

        var e = Assert.Single(Events());
        Assert.Equal(StatsEventType.ReadingTime, e.Type);
        Assert.Equal(180, e.Value);
        using var db = _db.NewContext();
        var row = db.ChapterProgress.Single();
        Assert.False(row.Completed);
        Assert.Equal(180, row.ReportedSeconds);
    }

    [Fact]
    public async Task AnEndOfSittingWriteWithNoTimeLogsNothing()
    {
        // A hide/show cycle with nothing banked must not append an empty row.
        var (_, chapters) = SeedFromCbz("nosit.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);

        await reader.SaveProgressAsync(slice!, 0, null, new(0, true), CancellationToken.None);

        Assert.Empty(Events());
    }

    [Fact]
    public async Task ASingleReportCannotBillMoreThanTheCap()
    {
        var (_, chapters) = SeedFromCbz("cap.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);

        // A client claiming a day of reading in one write gets the cap, not the day.
        await reader.SaveProgressAsync(slice!, 0, null, new(86_400, false), CancellationToken.None);

        var e = Assert.Single(Events());
        Assert.Equal(900, e.Value);
    }

    [Fact]
    public async Task ReadingTimeIsNotCountedTwiceAcrossFlushes()
    {
        var (_, chapters) = SeedFromCbz("twiceclock.cbz", ["001.jpg", "002.jpg", "003.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);

        await reader.SaveProgressAsync(slice!, 0, null, new(400, false), CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 1, null, new(400, false), CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 2, null, ReaderService.TimeReport.None, CancellationToken.None);

        var total = Events().Where(e => e.Type == StatsEventType.ReadingTime).Sum(e => e.Value);
        Assert.Equal(800, total);
        using var db = _db.NewContext();
        Assert.Equal(800, db.ChapterProgress.Single().ReadSeconds);
    }

    [Fact]
    public async Task AFullyIncognitoSeriesStoresReadingTimeWithoutShowingIt()
    {
        var (seriesId, chapters) = SeedFromCbz("hidden.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == seriesId).Incognito = IncognitoMode.Full;
            db.SaveChanges();
        }

        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 0, null, new(400, false), CancellationToken.None);

        var readingTime = Assert.Single(Events());
        Assert.Equal(StatsEventType.ReadingTime, readingTime.Type);
        Assert.Equal(400, readingTime.Value);
        using var db2 = _db.NewContext();
        Assert.Empty(db2.VisibleStatsEvents());
        var row = db2.ChapterProgress.Single();
        Assert.Equal(400, row.ReadSeconds);
        Assert.Equal(400, row.ReportedSeconds);
    }

    // ---- reading sessions ----

    private List<ReadingSession> Sessions()
    {
        using var db = _db.NewContext();
        return db.ReadingSessions.OrderBy(s => s.Id).ToList();
    }

    [Fact]
    public async Task ATimedReportOpensASession()
    {
        var (_, chapters) = SeedFromCbz("sit.cbz", ["001.jpg", "002.jpg", "003.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);

        await reader.SaveProgressAsync(slice!, 0, null, new(60, false), CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 2, null, new(30, false), CancellationToken.None);

        var session = Assert.Single(Sessions());
        Assert.Equal(TestUser, session.UserId);
        Assert.Equal(90, session.ActiveSeconds);
        Assert.Equal(1, session.ChaptersCompleted);
    }

    [Fact]
    public async Task AReportWithNoTimeOpensNoSession()
    {
        // OPDS and MarkRead report no time: a page request is not proof anyone read it.
        var (_, chapters) = SeedFromCbz("nosession.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);

        await reader.SaveProgressAsync(slice!, 1, null, ReaderService.TimeReport.None, CancellationToken.None);

        Assert.Empty(Sessions());
    }

    [Fact]
    public async Task AZeroSecondCompletionCreditsTheOpenSession()
    {
        var (_, chapters) = SeedFromCbz("zerosit.cbz", ["S - c001 - p001.jpg", "S - c001 - p002.jpg", "S - c002 - p001.jpg"], [(1m, null), (2m, null)]);
        var reader = Reader();
        var first = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        await reader.SaveProgressAsync(first!, 0, null, new(60, false), CancellationToken.None);

        var second = await reader.SliceAsync(chapters[2m], CancellationToken.None);
        await reader.SaveProgressAsync(second!, 0, true, ReaderService.TimeReport.None, CancellationToken.None);

        var session = Assert.Single(Sessions());
        Assert.Equal(60, session.ActiveSeconds);
        Assert.Equal(1, session.ChaptersCompleted);
    }

    /// <summary>
    /// A sitting is a side stat. If recording it fails, the completion it rode in on must still emit
    /// its read, or <c>wasCompleted</c> is true next time and the read is lost for good.
    /// </summary>
    [Fact]
    public async Task ASessionFailureDoesNotCostTheCompletion()
    {
        var (seriesId, chapters) = SeedFromCbz("sitfail.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        var broken = _db.NewContext(TestUser);
        await broken.DisposeAsync();
        var reader = Reader(new ReadingSessionService(broken));
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);

        var completed = await reader.SaveProgressAsync(slice!, 1, null, new(90, true), CancellationToken.None);

        Assert.True(completed);
        Assert.Contains(Events(), e => e.Type == StatsEventType.ChaptersRead && e.Value == 1);
        Assert.Contains(Events(), e => e.Type == StatsEventType.ReadingTime && e.Value == 90);
        using var db = _db.NewContext(TestUser);
        Assert.Equal(1, db.ReadingStates.Single(r => r.SeriesId == seriesId).MaxChapter);
        Assert.Empty(Sessions());
    }

    [Fact]
    public async Task AFullyIncognitoSeriesStoresItsSessionAndChapterCompletion()
    {
        var (seriesId, chapters) = SeedFromCbz("hiddensit.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == seriesId).Incognito = IncognitoMode.Full;
            db.SaveChanges();
        }

        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 1, null, new(120, true), CancellationToken.None);

        var session = Assert.Single(Sessions());
        Assert.Equal(seriesId, session.SeriesId);
        Assert.Equal(120, session.ActiveSeconds);
        Assert.Equal(1, session.ChaptersCompleted);
        Assert.Contains(Events(), e => e.Type == StatsEventType.ChaptersRead && e.SeriesId == seriesId);
        using var db2 = _db.NewContext();
        Assert.Empty(db2.VisibleStatsEvents());
        Assert.Empty(db2.VisibleReadingSessions());
    }

    [Fact]
    public async Task MarkingUnreadKeepsTheTimeAlreadySpentAndLogged()
    {
        var (_, chapters) = SeedFromCbz("keeptime.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 0, true, new(200, false), CancellationToken.None);

        await reader.ClearProgressAsync(chapters[1m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 0, null, new(50, false), CancellationToken.None);

        // 200 logged on completion, 50 banked after: never a negative delta, never a re-emit.
        var total = Events().Where(e => e.Type == StatsEventType.ReadingTime).Sum(e => e.Value);
        Assert.Equal(200, total);
        using var db = _db.NewContext();
        var row = db.ChapterProgress.Single();
        Assert.Equal(250, row.ReadSeconds);
        Assert.Equal(200, row.ReportedSeconds);
    }

    [Fact]
    public async Task NeighboursSkipChaptersWithoutAFile()
    {
        var (seriesId, chapters) = SeedFromCbz("n.cbz", ["001.jpg"], [(1m, null)]);
        var path = WriteCbz("n3.cbz", "001.jpg");
        var third = LinkChapters(seriesId, path, [(3m, null)]).Single().Id;
        using (var db = _db.NewContext())
        {
            // Chapter 2 is known but not downloaded — the reader must jump straight to 3.
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 2, Language = "en" });
            db.SaveChanges();
        }

        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        var (previous, next) = await reader.NeighboursAsync(slice!.Chapter, CancellationToken.None);

        Assert.Null(previous);
        Assert.Equal(third, next);
    }

    // Every page turn past the end asks for these, so volume 1's chapter 1 must not lead to volume 2's.
    [Fact]
    public async Task NeighboursGoVolumeByVolumeWhereTheNumbersStartOver()
    {
        var (seriesId, _) = SeedFromCbz("v1.cbz", ["001.jpg"], [(1m, 1)]);
        LinkChapters(seriesId, WriteCbz("v2.cbz", "001.jpg"), [(1m, 2)]);
        LinkChapters(seriesId, WriteCbz("v1b.cbz", "001.jpg"), [(2m, 1)]);
        LinkChapters(seriesId, WriteCbz("v2b.cbz", "001.jpg"), [(2m, 2)]);
        using var db = _db.NewContext();
        var ordered = db.Chapters.Where(c => c.SeriesId == seriesId).ToList().OrderBy(c => c.Volume).ThenBy(c => c.Number).ToList();

        for (var i = 0; i < ordered.Count; i++)
        {
            Assert.Equal(
                (i > 0 ? ordered[i - 1].Id : null, i + 1 < ordered.Count ? ordered[i + 1].Id : (int?)null),
                await Reader().NeighboursAsync(ordered[i], CancellationToken.None));
        }

        Assert.Equal(ordered.Select(c => c.Id), await Reader().ReadingOrderAsync(seriesId, ordered[0].Language, CancellationToken.None));
    }

    [Fact]
    public async Task NeighboursSkipChaptersOnDiskWithWantedOff()
    {
        var (seriesId, chapters) = SeedFromCbz("w.cbz", ["001.jpg"], [(50m, null)]);
        var special = LinkChapters(seriesId, WriteCbz("w501.cbz", "001.jpg"), [(50.1m, null)]).Single().Id;
        var next = LinkChapters(seriesId, WriteCbz("w51.cbz", "001.jpg"), [(51m, null)]).Single().Id;
        using (var db = _db.NewContext())
        {
            db.Chapters.Single(c => c.Id == special).Wanted = false;
            db.SaveChanges();
        }

        var reader = Reader();
        var from50 = await reader.NeighboursAsync((await reader.SliceAsync(chapters[50m], CancellationToken.None))!.Chapter, CancellationToken.None);
        Assert.Equal(next, from50.Next);

        // Opened on purpose, the unwanted chapter still has both neighbours.
        var fromSpecial = await reader.NeighboursAsync((await reader.SliceAsync(special, CancellationToken.None))!.Chapter, CancellationToken.None);
        Assert.Equal((chapters[50m], next), (fromSpecial.Previous, fromSpecial.Next));

        // A None series has every switch off, so there they mean nothing.
        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == seriesId).MonitorNewItems = NewChapterMonitorMode.None;
            db.SaveChanges();
        }

        from50 = await reader.NeighboursAsync((await reader.SliceAsync(chapters[50m], CancellationToken.None))!.Chapter, CancellationToken.None);
        Assert.Equal(special, from50.Next);
    }

    [Fact]
    public async Task NextLeadsFromOneWholeVolumeToTheNext()
    {
        var seriesId = SeedSeriesAt();
        var first = LinkVolume(seriesId, WriteCbz("e1.cbz", "001.jpg"), 1);
        var second = LinkVolume(seriesId, WriteCbz("e2.cbz", "001.jpg"), 2);
        var chapter = LinkChapters(seriesId, WriteCbz("e21.cbz", "001.jpg"), [(21m, null)]).Single().Id;

        var reader = Reader();
        var from = (await reader.SliceAsync(second, CancellationToken.None))!.Chapter;

        Assert.Equal((first, chapter), await reader.NeighboursAsync(from, CancellationToken.None));
        Assert.Equal(first, (await new ContinueReadingService(_db.NewContext(TestUser)).NextForAsync(seriesId, CancellationToken.None))!.ChapterId);
    }

    [Fact]
    public async Task FinishingAWholeVolumeMovesTheVolumeMarkAndCountsOneVolume()
    {
        var seriesId = SeedSeriesAt();
        var volume = LinkVolume(seriesId, WriteCbz("m3.cbz", "001.jpg"), 3);

        var reader = Reader();
        await ReadChaptersAsync(reader, volume);

        using var db = _db.NewContext();
        Assert.Equal((0, 3), db.ReadingStates.Where(r => r.SeriesId == seriesId).AsEnumerable()
            .Select(r => (r.MaxChapter, r.MaxVolume)).Single());
        var read = Assert.Single(Events());
        Assert.Equal((StatsEventType.VolumesRead, 1), (read.Type, read.Value));
    }

    [Fact]
    public async Task AVolumeWithoutChapterMarksIsReadOnceForAllItsChapters()
    {
        var (seriesId, c) = SeedFromCbz("w1.cbz", ["001.jpg", "002.jpg"], [(1m, 1), (2m, 1), (3m, 1)]);
        var after = LinkChapters(seriesId, WriteCbz("w4.cbz", "001.jpg"), [(4m, 2)]).Single().Id;

        var reader = Reader();
        var slice = (await reader.SliceAsync(c[1m], CancellationToken.None))!;
        Assert.Equal((null, after), await reader.NeighboursAsync(slice.Chapter, CancellationToken.None));
        await reader.SaveProgressAsync(slice, 1, true, ReaderService.TimeReport.None, CancellationToken.None);

        using var db = _db.NewContext();
        Assert.Equal(3, db.ChapterProgress.Count(p => p.SeriesId == seriesId && p.Completed));
        Assert.Equal((3, 1), db.ReadingStates.Where(r => r.SeriesId == seriesId).AsEnumerable()
            .Select(r => (r.MaxChapter, r.MaxVolume)).Single());
        Assert.Equal(1, Assert.Single(Events()).Value);
    }

    [Fact]
    public async Task AVolumeWithChapterMarksStillReadsOneChapterAtATime()
    {
        var (seriesId, c) = SeedFromCbz("k1.cbz", ["S - c001 - p001.png", "S - c002 - p001.png"], [(1m, 1), (2m, 1)]);

        var reader = Reader();
        var slice = (await reader.SliceAsync(c[1m], CancellationToken.None))!;
        Assert.Equal((null, c[2m]), await reader.NeighboursAsync(slice.Chapter, CancellationToken.None));
        await ReadChaptersAsync(reader, c[1m]);

        using var db = _db.NewContext();
        Assert.Equal(1, db.ChapterProgress.Count(p => p.SeriesId == seriesId && p.Completed));
    }

    // ---- watched ----

    /// <summary>
    /// The whole point of the state: it stops the chapters counting as unread without putting a
    /// day's worth of invented reading into Rewind.
    /// </summary>
    [Fact]
    public async Task MarkingWatchedCompletesTheChaptersWithoutEmittingAnything()
    {
        var (seriesId, chapters) = SeedFromCbz("watched.cbz", ["S - c001 - p001.jpg", "S - c002 - p001.jpg"],
            [(1m, null), (2m, null)]);
        var reader = Reader();

        var updated = await reader.MarkWatchedAsync([chapters[1m], chapters[2m]], CancellationToken.None);

        Assert.Equal(2, updated);
        using var db = _db.NewContext(TestUser);
        var rows = db.ChapterProgress.Where(p => p.SeriesId == seriesId).ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.True(r.Completed));
        Assert.All(rows, r => Assert.True(r.Watched));
        Assert.All(rows, r => Assert.Null(r.UnreadAt));
        Assert.Empty(Events());
    }

    public enum Was
    {
        NoRow,
        HalfWay,
        Read,
        Watched,
    }

    private static Task MarkAsync(ReaderService reader, string state, int[] ids, List<ReadMark> before) => state switch
    {
        "read" => reader.MarkReadAsync(ids, CancellationToken.None, before),
        "watched" => reader.MarkWatchedAsync(ids, CancellationToken.None, before),
        _ => reader.ClearProgressAsync(ids, CancellationToken.None, before),
    };

    /// <summary>The whole row as text, so a restore that forgets a field fails.</summary>
    private string? RowOf(int chapterId)
    {
        using var db = _db.NewContext(TestUser);
        return db.ChapterProgress.Where(p => p.ChapterId == chapterId).ToList()
            .Select(p => string.Join('|', p.PageIndex, p.PageOffset, p.PageCount, p.Completed, p.External, p.Watched,
                p.BulkMarked, p.CompletedAt?.Ticks, p.UnreadAt?.Ticks, p.UpdatedAt.Ticks, p.StartedAt.Ticks,
                p.ReadSeconds, p.CountedAt?.Ticks))
            .SingleOrDefault();
    }

    public static TheoryData<string, Was> MarksOverRows()
    {
        var data = new TheoryData<string, Was>();
        foreach (var state in new[] { "read", "watched", "unread" })
        {
            foreach (var was in Enum.GetValues<Was>())
            {
                data.Add(state, was);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(MarksOverRows))]
    public async Task RestoringABulkMarkPutsBackExactlyWhatWas(string state, Was was)
    {
        var (_, chapters) = SeedFromCbz("restore.cbz", ["001.jpg", "002.jpg", "003.jpg", "004.jpg"], [(1m, null)]);
        var id = chapters[1m];
        switch (was)
        {
            case Was.HalfWay:
                await Reader().SaveProgressAsync((await Reader().SliceAsync(id, default))!, 2, false,
                    ReaderService.TimeReport.None, default, pageOffset: 0.4);
                break;
            case Was.Read:
                await ReadAsync(Reader(), id);
                break;
            case Was.Watched:
                await Reader().MarkWatchedAsync([id], default);
                break;
        }

        var row = RowOf(id);
        var events = Events().Count;
        var before = new List<ReadMark>();
        await MarkAsync(Reader(), state, [id], before);
        // Through JSON, the way it travels to the browser and back.
        var sent = System.Text.Json.JsonSerializer.Deserialize<ReadMark[]>(
            System.Text.Json.JsonSerializer.Serialize(before))!;

        Assert.Equal(before.Count, await Reader().RestoreMarksAsync(sent, default));

        Assert.Equal(row, RowOf(id));
        Assert.Equal(events, Events().Count);
    }

    [Fact]
    public async Task RestoringDoesNotTouchAnotherReadersRow()
    {
        var (_, chapters) = SeedFromCbz("restoreother.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        var before = new List<ReadMark>();
        await Reader().MarkReadAsync([chapters[1m]], default, before);
        var row = RowOf(chapters[1m]);

        using var other = _db.NewContext(TestUser + 1);
        Assert.Equal(0, await Reader(scoped: other).RestoreMarksAsync(before, default));

        Assert.Equal(row, RowOf(chapters[1m]));
    }

    [Fact]
    public async Task RestoringLeavesAChapterChangedSinceAlone()
    {
        var (_, chapters) = SeedFromCbz("restoresince.cbz", ["S - c001 - p001.jpg", "S - c002 - p001.jpg"], [(1m, null), (2m, null)]);
        var before = new List<ReadMark>();
        await Reader().ClearProgressAsync([chapters[1m], chapters[2m]], default, before);
        Assert.Empty(before);
        await Reader().MarkReadAsync([chapters[1m], chapters[2m]], default, before);
        await Reader().ClearProgressAsync(chapters[1m], default);
        await ReadAsync(Reader(), chapters[1m]);
        var row = RowOf(chapters[1m]);

        Assert.Equal(1, await Reader().RestoreMarksAsync(before, default));

        Assert.Equal(row, RowOf(chapters[1m]));
        Assert.Null(RowOf(chapters[2m]));
    }

    /// <summary>
    /// A read made offline before the mark and sent after it moves neither the position nor
    /// <see cref="ChapterProgress.UpdatedAt"/>, so the row still looks like the one the mark wrote.
    /// </summary>
    [Theory]
    [InlineData("read", true)]
    [InlineData("watched", true)]
    [InlineData("read", false)]
    [InlineData("watched", false)]
    public async Task RestoringKeepsWhatWasReadOffline(string state, bool finished)
    {
        var (_, chapters) = SeedFromCbz("restoreoffline.cbz", ["001.jpg", "002.jpg", "003.jpg"], [(1m, null)]);
        var id = chapters[1m];
        var readAt = DateTime.UtcNow.AddMinutes(-5);
        var before = new List<ReadMark>();
        await MarkAsync(Reader(), state, [id], before);
        await Reader().SaveProgressAsync((await Reader().SliceAsync(id, default))!, finished ? 2 : 1, finished,
            new ReaderService.TimeReport(40, false), default, clientTime: readAt);

        Assert.Equal(finished ? 0 : 1, await Reader().RestoreMarksAsync(before, default));

        using var db = _db.NewContext(TestUser);
        var row = db.ChapterProgress.Single(p => p.ChapterId == id);
        Assert.Equal(finished, row.Completed);
        Assert.False(row.Watched);
        Assert.False(row.BulkMarked);
        Assert.Equal(40, row.ReadSeconds);
    }

    [Fact]
    public async Task RestoringIsNotReading()
    {
        var (seriesId, chapters) = SeedFromCbz("restorestatus.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        await ReadAsync(Reader(), chapters[1m]);
        var before = new List<ReadMark>();
        await Reader().ClearProgressAsync([chapters[1m]], default, before);
        using (var db = _db.NewContext(TestUser))
        {
            db.UserSeriesStates.Single(s => s.SeriesId == seriesId).Status = ReadingStatus.Dropped;
            db.SaveChanges();
        }

        await Reader().RestoreMarksAsync(before, default);

        using var after = _db.NewContext(TestUser);
        Assert.Equal(ReadingStatus.Dropped, after.UserSeriesStates.Single(s => s.SeriesId == seriesId).Status);
    }

    /// <summary>
    /// The mark still has to rise, or the first chapter genuinely read after a watched season would
    /// emit a delta of the whole season. It rises silently, the way the Kavita import raises it.
    /// </summary>
    [Fact]
    public async Task MarkingWatchedRaisesTheHighWaterMarkSilently()
    {
        var (seriesId, chapters) = SeedFromCbz("watchedmark.cbz", ["S - c001 - p001.jpg", "S - c002 - p001.jpg", "S - c003 - p001.jpg"],
            [(1m, null), (2m, null), (3m, null)]);
        var reader = Reader();

        await reader.MarkWatchedAsync([chapters[1m], chapters[2m]], CancellationToken.None);

        using (var db = _db.NewContext(TestUser))
        {
            Assert.Equal(2, db.ReadingStates.Single(r => r.SeriesId == seriesId).MaxChapter);
        }

        Assert.Empty(Events());

        // And the next genuine read is a delta of one, not of three.
        var slice = await reader.SliceAsync(chapters[3m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 0, true, ReaderService.TimeReport.None, CancellationToken.None);

        var read = Events().Single(e => e.Type == StatsEventType.ChaptersRead);
        Assert.Equal(1, read.Value);
    }

    /// <summary>
    /// Reading a watched chapter is what un-watches it. The sticky <c>Completed</c> flag is already
    /// set, so the completion transition has to key off <c>Watched</c> or the read would be
    /// swallowed as a re-read and record nothing.
    /// </summary>
    [Fact]
    public async Task ReadingAWatchedChapterClearsTheFlagAndCounts()
    {
        var (_, chapters) = SeedFromCbz("upgrade.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        var reader = Reader();
        await reader.MarkWatchedAsync([chapters[1m]], CancellationToken.None);

        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        var completed = await reader.SaveProgressAsync(slice!, 1, null, new(120, true), CancellationToken.None);

        Assert.True(completed);
        using var db = _db.NewContext(TestUser);
        var row = db.ChapterProgress.Single(p => p.ChapterId == chapters[1m]);
        Assert.True(row.Completed);
        Assert.False(row.Watched);
        Assert.Contains(Events(), e => e.Type == StatsEventType.ReadingTime && e.Value == 120);
    }

    [Theory]
    [InlineData(-3, 5, 0)]
    [InlineData(2, 5, 2)]
    [InlineData(99, 5, 4)]
    [InlineData(4, 0, 0)]
    public void TheStoredPageIsAlwaysInsideTheChapter(int reported, int pageCount, int expected) =>
        Assert.Equal(expected, ReaderService.ClampPage(reported, pageCount));

    [Theory]
    [InlineData(null, false, 0)]
    [InlineData(5, true, 0)]
    [InlineData(40, false, 0)]
    [InlineData(39, false, 39)]
    public void ResumePageNeverPointsPastTheChapter(int? savedPage, bool completed, int expected)
    {
        var saved = savedPage is int page
            ? new ChapterProgress { PageIndex = page, Completed = completed }
            : null;

        Assert.Equal(expected, ReaderService.ResumePageFor(saved, 40));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(39, true)]
    [InlineData(40, false)]
    public void OnlyPagesInsideTheChapterCanBeSaved(int page, bool expected) =>
        Assert.Equal(expected, ReaderService.IsPageInRange(page, 40));

    /// <summary>
    /// Opening a watched chapter is not reading it: the reader writes page 0 moments after mounting,
    /// and that must leave the ticked-off state alone. Reaching the last page is the genuine read.
    /// </summary>
    [Fact]
    public async Task OpeningAWatchedChapterLeavesItTickedOffUntilItIsFinished()
    {
        var (_, chapters) = SeedFromCbz("peek.cbz", ["001.jpg", "002.jpg", "003.jpg"], [(1m, null)]);
        var reader = Reader();
        await reader.MarkWatchedAsync([chapters[1m]], CancellationToken.None);

        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        var completed = await reader.SaveProgressAsync(slice!, 0, null, new(5, false), CancellationToken.None);

        Assert.False(completed);
        using (var db = _db.NewContext(TestUser))
        {
            var row = db.ChapterProgress.Single(p => p.ChapterId == chapters[1m]);
            Assert.True(row.Completed);
            Assert.True(row.Watched);
        }

        Assert.DoesNotContain(Events(), e => e.Type == StatsEventType.ChaptersRead);

        Assert.True(await reader.SaveProgressAsync(slice!, 2, null, new(60, true), CancellationToken.None));
        using var after = _db.NewContext(TestUser);
        var finished = after.ChapterProgress.Single(p => p.ChapterId == chapters[1m]);
        Assert.True(finished.Completed);
        Assert.False(finished.Watched);
    }

    /// <summary>An explicit not-completed write (the OPDS last-page guard) cannot un-tick a watched chapter either.</summary>
    [Fact]
    public async Task AnExplicitNotCompletedSaveKeepsAWatchedChapterTickedOff()
    {
        var (_, chapters) = SeedFromCbz("guard.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        var reader = Reader();
        await reader.MarkWatchedAsync([chapters[1m]], CancellationToken.None);

        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        Assert.False(await reader.SaveProgressAsync(slice!, 1, false, ReaderService.TimeReport.None, CancellationToken.None));

        using var db = _db.NewContext(TestUser);
        var row = db.ChapterProgress.Single(p => p.ChapterId == chapters[1m]);
        Assert.True(row.Completed);
        Assert.True(row.Watched);
    }

    /// <summary>The tick date must not survive as the read date, or finishing a watched run lands every day on it.</summary>
    [Fact]
    public async Task FinishingAWatchedChapterDatesTheReadFromThenNotFromTheTick()
    {
        var (_, chapters) = SeedFromCbz("redate.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        var reader = Reader();
        await reader.MarkWatchedAsync([chapters[1m]], CancellationToken.None);
        var ticked = DateTime.UtcNow.AddYears(-1);
        using (var db = _db.NewContext(TestUser))
        {
            db.ChapterProgress.Single(p => p.ChapterId == chapters[1m]).CompletedAt = ticked;
            db.SaveChanges();
        }

        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 1, null, new(30, false), CancellationToken.None);

        using var after = _db.NewContext(TestUser);
        Assert.True(after.ChapterProgress.Single(p => p.ChapterId == chapters[1m]).CompletedAt > ticked.AddDays(1));
    }

    /// <summary>A bulk-marked chapter read to the end in the reader is a genuine read; a peek mid-chapter is not.</summary>
    [Fact]
    public async Task ReadingABulkMarkedChapterToTheEndClearsTheFlag()
    {
        var (_, chapters) = SeedFromCbz("bulkreread.cbz", ["001.jpg", "002.jpg", "003.jpg"], [(1m, null)]);
        var reader = Reader();
        await reader.MarkReadAsync([chapters[1m]], CancellationToken.None);
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);

        await reader.SaveProgressAsync(slice!, 1, null, new(10, false), CancellationToken.None);
        using (var db = _db.NewContext(TestUser))
        {
            Assert.True(db.ChapterProgress.Single(p => p.ChapterId == chapters[1m]).BulkMarked);
        }

        await reader.SaveProgressAsync(slice!, 2, null, new(30, false), CancellationToken.None);
        using var after = _db.NewContext(TestUser);
        Assert.False(after.ChapterProgress.Single(p => p.ChapterId == chapters[1m]).BulkMarked);
    }

    /// <summary>Ticking a chapter off one at a time is the same silent bulk tick, and leaves a genuine read alone.</summary>
    [Fact]
    public async Task ASingleTickFlagsTheRowButNotAChapterThatWasAlreadyRead()
    {
        var (_, chapters) = SeedFromCbz("singletick.cbz", ["S - c001 - p001.jpg", "S - c002 - p001.jpg"], [(1m, null), (2m, null)]);
        var reader = Reader();
        var slice2 = await reader.SliceAsync(chapters[2m], CancellationToken.None);
        await reader.SaveProgressAsync(slice2!, 1, true, new(60, true), CancellationToken.None);
        var eventsBefore = Events().Count;

        await reader.MarkReadAsync([chapters[1m]], CancellationToken.None);
        await reader.MarkReadAsync([chapters[2m]], CancellationToken.None);

        using var db = _db.NewContext(TestUser);
        Assert.True(db.ChapterProgress.Single(p => p.ChapterId == chapters[1m]).BulkMarked);
        Assert.False(db.ChapterProgress.Single(p => p.ChapterId == chapters[2m]).BulkMarked);
        Assert.Equal(eventsBefore, Events().Count);
    }

    [Fact]
    public async Task ReadingAOneShotAgainAfterMarkingItUnreadCountsOnce()
    {
        var seriesId = SeedSeriesAt();
        var path = WriteCbz("oneshot-reread.cbz", "001.jpg");
        var chapterId = LinkChapters(seriesId, path, [(null, null)]).Single().Id;
        var reader = Reader();
        var slice = await reader.SliceAsync(chapterId, CancellationToken.None);

        await reader.SaveProgressAsync(slice!, 0, true, ReaderService.TimeReport.None, CancellationToken.None);
        await reader.ClearProgressAsync(chapterId, CancellationToken.None);
        var again = await reader.SaveProgressAsync(slice!, 0, true, ReaderService.TimeReport.None, CancellationToken.None);

        Assert.True(again);
        Assert.Single(Events(), e => e.Type == StatsEventType.ChaptersRead);
    }

    [Fact]
    public async Task AnExplicitNotCompletedSaveDoesNotUncompleteAFinishedChapter()
    {
        var (_, chapters) = SeedFromCbz("sticky.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 1, true, ReaderService.TimeReport.None, CancellationToken.None);

        var again = await reader.SaveProgressAsync(slice!, 1, false, ReaderService.TimeReport.None, CancellationToken.None);

        Assert.False(again);
        using var db = _db.NewContext(TestUser);
        Assert.True(db.ChapterProgress.Single().Completed);
        Assert.Single(Events(), e => e.Type == StatsEventType.ChaptersRead);
    }

    [Fact]
    public async Task AFullyIncognitoSeriesIsNotPushedToKavita()
    {
        var (seriesId, chapters) = SeedFromCbz("incognito-push.cbz", ["S - c001 - p001.jpg", "S - c002 - p001.jpg"], [(1m, null), (2m, null)]);
        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == seriesId).Incognito = IncognitoMode.Full;
            db.SaveChanges();
        }

        var pusher = InertKavitaPusher.For(_db.ScopeFactory());
        var reader = Reader(pusher: pusher);
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 0, true, ReaderService.TimeReport.None, CancellationToken.None);
        await reader.MarkReadAsync([chapters[2m]], CancellationToken.None);

        Assert.Empty(pusher.Pushes);
    }

    [Fact]
    public async Task ANormalSeriesIsPushedToKavitaOnCompletionAndBulkTick()
    {
        var (seriesId, chapters) = SeedFromCbz("normal-push.cbz", ["S - c001 - p001.jpg", "S - c002 - p001.jpg"], [(1m, null), (2m, null)]);
        var pusher = InertKavitaPusher.For(_db.ScopeFactory());
        var reader = Reader(pusher: pusher);
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 0, true, ReaderService.TimeReport.None, CancellationToken.None);
        await reader.MarkReadAsync([chapters[2m]], CancellationToken.None);

        Assert.Equal([(seriesId, chapters[1m]), (seriesId, chapters[2m])], pusher.Pushes);
    }

    [Fact]
    public async Task AChapterReadAfterItsMarkWasUndoneIsPushedToKavitaAtOnce()
    {
        var (seriesId, chapters) = SeedFromCbz("undone-push.cbz", ["S - c001 - p001.jpg", "S - c002 - p001.jpg"], [(1m, null), (2m, null)]);
        var pusher = InertKavitaPusher.For(_db.ScopeFactory());
        var before = new List<ReadMark>();
        await Reader(pusher: pusher).MarkReadAsync([chapters[1m], chapters[2m]], default, before);
        Assert.Empty(pusher.Pushes);
        Assert.Equal([(seriesId, chapters[1m]), (seriesId, chapters[2m])], pusher.Held);

        await Reader(pusher: pusher).RestoreMarksAsync(before, default);
        await ReadAsync(Reader(pusher: pusher), chapters[1m]);

        Assert.Equal([(seriesId, chapters[1m])], pusher.Pushes);
    }

    [Fact]
    public async Task AFailingCompletionSideEffectDoesNotFailTheSavedRead()
    {
        var (_, chapters) = SeedFromCbz("sidefx.cbz", ["001.jpg"], [(1m, null)]);
        var reader = Reader(progress: c => new FailingTrackProgress(c));
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);

        var completed = await reader.SaveProgressAsync(slice!, 0, true, ReaderService.TimeReport.None, CancellationToken.None);

        Assert.True(completed);
        using var db = _db.NewContext(TestUser);
        Assert.True(db.ChapterProgress.Single().Completed);
    }

    /// <summary>Ticked chapters are usually not downloaded, and the mark still has to land on them.</summary>
    [Fact]
    public async Task MarkingUndownloadedChaptersWatchedStillRaisesTheMark()
    {
        var seriesId = SeedSeriesAt();
        List<int> ids;
        using (var db = _db.NewContext())
        {
            var rows = Enumerable.Range(1, 3).Select(n => new Chapter
            {
                SeriesId = seriesId, Number = n, Language = "en"
            }).ToList();
            db.Chapters.AddRange(rows);
            db.SaveChanges();
            ids = rows.Select(r => r.Id).ToList();
        }

        var reader = Reader();
        await reader.MarkWatchedAsync(ids, CancellationToken.None);

        using var check = _db.NewContext(TestUser);
        Assert.Equal(3, check.ReadingStates.Single(r => r.SeriesId == seriesId).MaxChapter);
        Assert.Empty(Events());
    }

    /// <summary>A watched tick is not a start, so the first genuine read redates the row.</summary>
    [Fact]
    public async Task ReadingAWatchedChapterRedatesItsStart()
    {
        var (_, chapters) = SeedFromCbz("restart.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        var reader = Reader();
        await reader.MarkWatchedAsync([chapters[1m]], CancellationToken.None);
        var ticked = DateTime.UtcNow.AddYears(-1);
        using (var db = _db.NewContext(TestUser))
        {
            db.ChapterProgress.Single(p => p.ChapterId == chapters[1m]).StartedAt = ticked;
            db.SaveChanges();
        }

        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 1, null, new(30, false), CancellationToken.None);

        using var after = _db.NewContext(TestUser);
        Assert.True(after.ChapterProgress.Single(p => p.ChapterId == chapters[1m]).StartedAt > ticked.AddDays(1));
    }

    private async Task<(ReaderService Reader, int ChapterId, ReaderService.ChapterSlice Slice)> OneShotAsync(string name)
    {
        var seriesId = SeedSeriesAt();
        var path = WriteCbz(name, "001.jpg");
        var chapterId = LinkChapters(seriesId, path, [(null, null)]).Single().Id;
        var reader = Reader();
        var slice = await reader.SliceAsync(chapterId, CancellationToken.None);
        return (reader, chapterId, slice!);
    }

    [Fact]
    public async Task ABulkTickedOneShotMarkedUnreadStillCountsItsFirstGenuineRead()
    {
        var (reader, chapterId, slice) = await OneShotAsync("oneshot-ticked.cbz");
        await reader.MarkReadAsync([chapterId], CancellationToken.None);
        await reader.ClearProgressAsync(chapterId, CancellationToken.None);

        await reader.SaveProgressAsync(slice, 0, true, ReaderService.TimeReport.None, CancellationToken.None);

        Assert.Single(Events(), e => e.Type == StatsEventType.ChaptersRead);
    }

    [Fact]
    public async Task AnOpenedOneShotMarkedUnreadStillCountsItsFirstGenuineRead()
    {
        var (reader, chapterId, slice) = await OneShotAsync("oneshot-opened.cbz");
        await reader.SaveProgressAsync(slice, 0, false, ReaderService.TimeReport.None, CancellationToken.None);
        await reader.ClearProgressAsync(chapterId, CancellationToken.None);

        await reader.SaveProgressAsync(slice, 0, true, ReaderService.TimeReport.None, CancellationToken.None);

        Assert.Single(Events(), e => e.Type == StatsEventType.ChaptersRead);
    }

    [Fact]
    public async Task AOneShotReadUnreadWatchedAndReadAgainCountsOnce()
    {
        var (reader, chapterId, slice) = await OneShotAsync("oneshot-cycle.cbz");
        await reader.SaveProgressAsync(slice, 0, true, ReaderService.TimeReport.None, CancellationToken.None);
        await reader.ClearProgressAsync(chapterId, CancellationToken.None);
        await reader.MarkWatchedAsync([chapterId], CancellationToken.None);

        await reader.SaveProgressAsync(slice, 0, true, ReaderService.TimeReport.None, CancellationToken.None);

        Assert.Single(Events(), e => e.Type == StatsEventType.ChaptersRead);
    }

    [Fact]
    public async Task ABulkTickWhoseMarkNeverLandedDoesNotEmitTheWholeTickOnTheNextRead()
    {
        var (seriesId, chapters) = SeedFromCbz("ticknomark.cbz", ["S - c001 - p001.jpg", "S - c002 - p001.jpg", "S - c003 - p001.jpg", "S - c004 - p001.jpg"],
            [(1m, null), (2m, null), (3m, null), (4m, null)]);
        using (var db = _db.NewContext())
        {
            foreach (var n in new[] { 1m, 2m, 3m })
            {
                db.ChapterProgress.Add(new ChapterProgress
                {
                    UserId = TestUser, SeriesId = seriesId, ChapterId = chapters[n], PageCount = 1,
                    Completed = true, BulkMarked = true, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
                });
            }

            db.ReadingStates.Add(new ReadingState
            {
                UserId = TestUser, SeriesId = seriesId, Title = "Reader Series",
                LastProgressAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.SaveChanges();
        }

        await ReadAsync(Reader(), chapters[4m]);

        Assert.Equal([1], ChaptersRead());
    }

    /// <summary>A watched chapter re-read a second time is a plain re-read and emits nothing more.</summary>
    [Fact]
    public async Task ReadingAnUnwatchedChapterAgainIsStillIdempotent()
    {
        var (_, chapters) = SeedFromCbz("upgradetwice.cbz", ["001.jpg"], [(1m, null)]);
        var reader = Reader();
        await reader.MarkWatchedAsync([chapters[1m]], CancellationToken.None);

        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        Assert.True(await reader.SaveProgressAsync(slice!, 0, true, ReaderService.TimeReport.None, CancellationToken.None));
        Assert.False(await reader.SaveProgressAsync(slice!, 0, true, ReaderService.TimeReport.None, CancellationToken.None));
    }

    /// <summary>Marking unread has to clear both flags, or the row comes back unread-but-watched.</summary>
    [Fact]
    public async Task MarkingAWatchedChapterUnreadClearsBothFlags()
    {
        var (_, chapters) = SeedFromCbz("unwatch.cbz", ["001.jpg"], [(1m, null)]);
        var reader = Reader();
        await reader.MarkWatchedAsync([chapters[1m]], CancellationToken.None);

        await reader.ClearProgressAsync(chapters[1m], CancellationToken.None);

        using var db = _db.NewContext(TestUser);
        var row = db.ChapterProgress.Single(p => p.ChapterId == chapters[1m]);
        Assert.False(row.Completed);
        Assert.False(row.Watched);
        Assert.NotNull(row.UnreadAt);
    }

    /// <summary>
    /// A chapter that was genuinely read is left alone: re-flagging it would move a read that has
    /// already been counted in Rewind out of the progression counts.
    /// </summary>
    [Fact]
    public async Task MarkingWatchedLeavesAlreadyReadChaptersAlone()
    {
        var (_, chapters) = SeedFromCbz("keepread.cbz", ["001.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = await reader.SliceAsync(chapters[1m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 0, true, ReaderService.TimeReport.None, CancellationToken.None);

        var updated = await reader.MarkWatchedAsync([chapters[1m]], CancellationToken.None);

        Assert.Equal(0, updated);
        using var db = _db.NewContext(TestUser);
        Assert.False(db.ChapterProgress.Single(p => p.ChapterId == chapters[1m]).Watched);
    }

    /// <summary>
    /// The UI count includes watched chapters, so they stop reading as unread; the progression
    /// count excludes them, so a watched season hands out no "fully read" achievement.
    /// </summary>
    [Fact]
    public async Task ReadCountsIncludesWatchedForTheUiAndExcludesItForProgression()
    {
        var (seriesId, chapters) = SeedFromCbz("counts.cbz", ["S - c001 - p001.jpg", "S - c002 - p001.jpg"], [(1m, null), (2m, null)]);
        var reader = Reader();
        await reader.MarkWatchedAsync([chapters[1m]], CancellationToken.None);
        var slice = await reader.SliceAsync(chapters[2m], CancellationToken.None);
        await reader.SaveProgressAsync(slice!, 0, true, ReaderService.TimeReport.None, CancellationToken.None);

        using var db = _db.NewContext(TestUser);
        Assert.Equal(2, ReadCounts.Read(db).Count(p => p.SeriesId == seriesId));
        Assert.Equal(1, ReadCounts.ReadFor(db, TestUser).Count(p => p.SeriesId == seriesId));
    }

    // ---- concurrent saves ----

    /// <summary>
    /// Holds each racing save just after it has read its progress row until the other one has read
    /// too, or <see cref="Wait"/> has passed. Without a write lock both read the same row; with one,
    /// the second cannot read until the first commits, so the first's wait runs out and they go in turn.
    /// </summary>
    private sealed class ReadBarrier
    {
        private static readonly TimeSpan Wait = TimeSpan.FromMilliseconds(100);
        private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        private async Task ArriveAsync()
        {
            if (Interlocked.Increment(ref _arrived) >= 2)
            {
                _both.TrySetResult();
            }

            await Task.WhenAny(_both.Task, Task.Delay(Wait));
        }

        public sealed class Lane(ReadBarrier barrier) : DbCommandInterceptor
        {
            public bool Armed { get; set; }

            public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
                CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
            {
                if (Armed && command.CommandText.Contains("FROM \"ChapterProgress\"", StringComparison.Ordinal))
                {
                    Armed = false;
                    await barrier.ArriveAsync();
                }

                return result;
            }
        }
    }

    /// <summary>Moves this test onto a WAL database file, so each racing save can have its own connection.</summary>
    private string UseFileDb()
    {
        _db.Dispose();
        var file = Path.Combine(_root, "race.db");
        _db = new TestDb(file);
        using var db = _db.NewContext();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        return file;
    }

    /// <summary>Runs the saves at once, each through its own reader, context and connection.</summary>
    private async Task<bool[]> RaceAsync(string file, int chapterId, InertKavitaPusher pusher,
        params Func<ReaderService, ReaderService.ChapterSlice, Task<bool>>[] saves)
    {
        var barrier = new ReadBarrier();
        var lanes = saves.Select(_ => new ReadBarrier.Lane(barrier)).ToList();
        var contexts = lanes.Select(lane =>
        {
            var scope = new DataScope();
            scope.SetUser(TestUser, allRootFolders: true);
            return new MakiDbContext(new DbContextOptionsBuilder<MakiDbContext>()
                .UseSqlite($"Data Source={file};Pooling=False")
                .AddInterceptors(lane)
                .Options, scope);
        }).ToList();

        try
        {
            var readers = contexts.Select(c => Reader(pusher: pusher, scoped: c)).ToList();
            var slices = new List<ReaderService.ChapterSlice>();
            foreach (var reader in readers)
            {
                slices.Add((await reader.SliceAsync(chapterId, None))!);
            }

            lanes.ForEach(lane => lane.Armed = true);
            return await Task.WhenAll(saves.Select((save, i) => Task.Run(() => save(readers[i], slices[i]))));
        }
        finally
        {
            contexts.ForEach(c => c.Dispose());
        }
    }

    private ChapterProgress RowFor(int chapterId)
    {
        using var db = _db.NewContext(TestUser);
        return db.ChapterProgress.Single(p => p.ChapterId == chapterId);
    }

    private int ChaptersCompletedInSittings()
    {
        using var db = _db.NewContext();
        return db.ReadingSessions.IgnoreQueryFilters().Sum(s => s.ChaptersCompleted);
    }

    /// <summary>The tab-hide flush racing the write still in flight, both finishing a one-shot.</summary>
    [Fact]
    public async Task TwoFinishingSavesOfAnOpenOneShotCountItOnce()
    {
        var file = UseFileDb();
        var (reader, chapterId, slice) = await OneShotAsync("race-oneshot.cbz");
        await reader.SaveProgressAsync(slice, 0, false, new(40, false), None, opId: "open");
        var pusher = InertKavitaPusher.For(_db.ScopeFactory());

        var won = await RaceAsync(file, chapterId, pusher,
            (r, s) => r.SaveProgressAsync(s, 0, true, new(60, true), None, opId: "queued"),
            (r, s) => r.SaveProgressAsync(s, 0, true, new(30, true), None, opId: "flush"));

        Assert.Single(won, w => w);
        var events = Events();
        Assert.Single(events, e => e.Type == StatsEventType.ChaptersRead);
        Assert.Equal(130, events.Where(e => e.Type == StatsEventType.ReadingTime).Sum(e => e.Value));
        var row = RowFor(chapterId);
        Assert.True(row.Completed);
        Assert.NotNull(row.CountedAt);
        Assert.Equal(130, row.ReadSeconds);
        Assert.Equal(130, row.ReportedSeconds);
        Assert.Equal(["flush", "open", "queued"], row.RecentOpIds!.Split(' ').Order());
        Assert.Equal(1, ChaptersCompletedInSittings());
        Assert.Single(pusher.Pushes);
    }

    [Fact]
    public async Task TwoSavesFinishingAWatchedChapterReadItOnce()
    {
        var file = UseFileDb();
        var (_, chapters) = SeedFromCbz("race-watched.cbz", ["001.jpg", "002.jpg"], [(1m, null)]);
        await Reader().MarkWatchedAsync([chapters[1m]], None);
        var pusher = InertKavitaPusher.For(_db.ScopeFactory());

        var won = await RaceAsync(file, chapters[1m], pusher,
            (r, s) => r.SaveProgressAsync(s, 1, null, new(20, true), None, opId: "a"),
            (r, s) => r.SaveProgressAsync(s, 1, true, new(10, true), None, opId: "b"));

        Assert.Single(won, w => w);
        var row = RowFor(chapters[1m]);
        Assert.True(row.Completed);
        Assert.False(row.Watched);
        Assert.Equal(30, row.ReadSeconds);
        Assert.Equal(1, ChaptersCompletedInSittings());
        Assert.Single(pusher.Pushes);
    }

    [Fact]
    public async Task RacingSavesOfACompletedChapterRunNoCompletionEffects()
    {
        var file = UseFileDb();
        var (reader, chapterId, slice) = await OneShotAsync("race-done.cbz");
        await reader.SaveProgressAsync(slice, 0, true, ReaderService.TimeReport.None, None);
        var before = Events().Count;
        var pusher = InertKavitaPusher.For(_db.ScopeFactory());

        var won = await RaceAsync(file, chapterId, pusher,
            (r, s) => r.SaveProgressAsync(s, 0, true, ReaderService.TimeReport.None, None, opId: "a"),
            (r, s) => r.SaveProgressAsync(s, 0, true, ReaderService.TimeReport.None, None, opId: "b"));

        Assert.All(won, Assert.False);
        Assert.Equal(before, Events().Count);
        Assert.Empty(pusher.Pushes);
    }

    [Fact]
    public async Task RacingRereadsOfAOneShotMarkedUnreadWinOnceAndCountNothingMore()
    {
        var file = UseFileDb();
        var (reader, chapterId, slice) = await OneShotAsync("race-reread.cbz");
        await reader.SaveProgressAsync(slice, 0, true, ReaderService.TimeReport.None, None);
        await reader.ClearProgressAsync(chapterId, None);
        var pusher = InertKavitaPusher.For(_db.ScopeFactory());

        var won = await RaceAsync(file, chapterId, pusher,
            (r, s) => r.SaveProgressAsync(s, 0, true, ReaderService.TimeReport.None, None, opId: "a"),
            (r, s) => r.SaveProgressAsync(s, 0, true, ReaderService.TimeReport.None, None, opId: "b"));

        Assert.Single(won, w => w);
        Assert.Single(Events(), e => e.Type == StatsEventType.ChaptersRead);
        Assert.True(RowFor(chapterId).Completed);
        Assert.Single(pusher.Pushes);
    }

    [Fact]
    public async Task RacingCopiesOfOneOpIdAddTheirTimeOnce()
    {
        var file = UseFileDb();
        var (_, chapters) = SeedFromCbz("race-replay.cbz", ["001.jpg", "002.jpg", "003.jpg"], [(1m, null)]);
        var reader = Reader();
        var slice = (await reader.SliceAsync(chapters[1m], None))!;
        await reader.SaveProgressAsync(slice, 0, null, new(10, false), None, opId: "open");
        var pusher = InertKavitaPusher.For(_db.ScopeFactory());

        await RaceAsync(file, chapters[1m], pusher,
            (r, s) => r.SaveProgressAsync(s, 1, null, new(60, true), None, opId: "q"),
            (r, s) => r.SaveProgressAsync(s, 1, null, new(60, true), None, opId: "q"));

        var row = RowFor(chapters[1m]);
        Assert.Equal(70, row.ReadSeconds);
        Assert.Equal("open q", row.RecentOpIds);
        Assert.Equal(70, Events().Where(e => e.Type == StatsEventType.ReadingTime).Sum(e => e.Value));
    }

    // ---- seeding ----

    private int SeedSeriesAt()
    {
        var seriesId = _db.SeedSeries("Reader Series");
        using var db = _db.NewContext();
        var series = db.Series.Include(s => s.RootFolder).First(s => s.Id == seriesId);
        db.RootFolders.First(r => r.Id == series.RootFolderId).Path = _root;
        series.FolderName = "";
        db.SaveChanges();
        return seriesId;
    }

    private (int SeriesId, Dictionary<decimal, int> Chapters) SeedFromCbz(
        string cbzName, string[] entries, (decimal? Number, int? Volume)[] chapters)
    {
        var seriesId = SeedSeriesAt();
        var path = WriteCbz(cbzName, entries);
        var ids = LinkChapters(seriesId, path, chapters);
        return (seriesId, ids.Where(r => r.Number is not null)
            .ToDictionary(r => r.Number!.Value, r => r.Id));
    }

    /// <summary>A whole volume with no chapters listed (<see cref="Chapter.IsVolumeEntry"/>).</summary>
    private int LinkVolume(int seriesId, string cbzPath, int volume)
    {
        var id = LinkChapters(seriesId, cbzPath, [(null, volume)]).Single().Id;
        using var db = _db.NewContext();
        var entry = db.Chapters.Single(c => c.Id == id);
        entry.IsOneShot = false;
        entry.Wanted = false;
        db.SaveChanges();
        return id;
    }

    private List<(decimal? Number, int Id)> LinkChapters(
        int seriesId, string cbzPath, (decimal? Number, int? Volume)[] chapters)
    {
        using var db = _db.NewContext();
        var file = new ChapterFile
        {
            SeriesId = seriesId,
            RelativePath = Path.GetFileName(cbzPath),
            Size = new FileInfo(cbzPath).Length,
            SourceName = "Test",
            DateAdded = DateTime.UtcNow
        };
        db.ChapterFiles.Add(file);
        db.SaveChanges();

        var rows = chapters.Select(c => new Chapter
        {
            SeriesId = seriesId,
            Number = c.Number,
            Volume = c.Volume,
            IsOneShot = c.Number is null,
            Language = "en",
            ChapterFileId = file.Id
        }).ToList();
        db.Chapters.AddRange(rows);
        db.SaveChanges();

        return rows.Select(r => (r.Number, r.Id)).ToList();
    }
}
