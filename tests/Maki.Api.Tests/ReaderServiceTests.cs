using System.Data.Common;
using Maki.Core.Parsing;
using Maki.Core.Reading;

namespace Maki.Api.Tests;

public sealed class ReaderServiceTests : IDisposable
{
    private const int TestUser = 1;
    private static readonly string[] P1 = ["001.jpg"];
    private static readonly string[] P2 = ["001.jpg", "002.jpg"];
    private static readonly string[] P3 = ["001.jpg", "002.jpg", "003.jpg"];
    private static readonly ReaderService.TimeReport NoTime = ReaderService.TimeReport.None;

    private TestDb _db = new();
    private readonly ReadingProgressGate _gate = new();
    private readonly ReaderArchiveCache _archives = new(NullLogger<ReaderArchiveCache>.Instance);
    private readonly TempDir _root = new("maki-reader-");

    public void Dispose()
    {
        _db.Dispose();
        _root.Dispose();
    }

    private ReaderService Reader(
        ReadingSessionService? sessions = null,
        InertKavitaPusher? pusher = null,
        Func<MakiDbContext, ReadingProgressService>? progress = null,
        MakiDbContext? scoped = null,
        ICurrentUser? currentUser = null)
    {
        var context = scoped ?? _db.NewContext(TestUser);
        pusher ??= InertKavitaPusher.For(_db.ScopeFactory());
        return new ReaderService(
            context,
            _archives,
            progress?.Invoke(context) ?? new ReadingProgressService(context, _gate, NullLogger<ReadingProgressService>.Instance),
            pusher,
            sessions ?? new ReadingSessionService(context),
            NullLogger<ReaderService>.Instance,
            currentUser: currentUser);
    }

    private sealed class FailingTrackProgress(MakiDbContext context)
        : ReadingProgressService(context, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance)
    {
        public override Task<Marks> TrackNativeAsync(int userId, int seriesId, string title, double maxChapter, double maxVolume, CancellationToken ct, DateTime? at = null) =>
            throw new TimeoutException("gate");
    }

    private List<StatsEvent> Events() => _db.Query(db => db.StatsEvents.OrderBy(e => e.Id).ToList());
    private List<ReadingSession> Sessions() => _db.Query(db => db.ReadingSessions.OrderBy(s => s.Id).ToList());
    private List<int> ChaptersRead() => Events().Where(e => e.Type == StatsEventType.ChaptersRead).Select(e => e.Value).ToList();
    private int Finishes() => Events().Count(e => e.Type == StatsEventType.SeriesFinished);
    private ChapterProgress Row() => _db.Query(db => db.ChapterProgress.AsNoTracking().Single());
    private ChapterProgress RowFor(int chapterId) => _db.Query(db => db.ChapterProgress.Single(p => p.ChapterId == chapterId), TestUser);
    private double MaxCh(int seriesId) => _db.Query(db => db.ReadingStates.Single(r => r.SeriesId == seriesId).MaxChapter, TestUser);
    private int ChaptersCompletedInSittings() => _db.Query(db => db.ReadingSessions.IgnoreQueryFilters().Sum(s => s.ChaptersCompleted));
    private string WriteCbz(string name, params string[] entries) => TestCbz.Write(Combine(_root, name), entries);

    private static Task<bool> SaveAsync(
        ReaderService reader,
        ReaderService.ChapterSlice slice,
        int page,
        bool? completed = null,
        ReaderService.TimeReport? time = null,
        DateTime? at = null,
        string? opId = null,
        double? pageOffset = null) =>
        reader.SaveProgressAsync(slice, page, completed, time ?? NoTime, default, at, opId, pageOffset);

    private static async Task ReadChaptersAsync(ReaderService reader, params int[] chapterIds)
    {
        foreach (var id in chapterIds)
        {
            var slice = await reader.SliceAsync(id, default);
            await SaveAsync(reader, slice!, 0, true);
        }
    }

    private async Task ReadAsync(ReaderService reader, int chapterId)
    {
        var slice = await reader.SliceAsync(chapterId, default);
        True(await SaveAsync(reader, slice!, 0, true));
    }

    private async Task<(ReaderService Reader, ReaderService.ChapterSlice Slice)> ThreePagesAsync(string name)
    {
        var (_, chapters) = SeedFromCbz(name, P3, [(1m, null)]);
        var reader = Reader();
        return (reader, (await reader.SliceAsync(chapters[1m], default))!);
    }

    private async Task<(ReaderService Reader, int SeriesId, Dictionary<decimal, int> Chapters, ReaderService.ChapterSlice Slice)> SeedOneAsync(string name, string[]? pages = null, decimal ch = 1m)
    {
        var (seriesId, chapters) = SeedFromCbz(name, pages ?? P2, [(ch, null)]);
        var reader = Reader();
        return (reader, seriesId, chapters, (await reader.SliceAsync(chapters[ch], default))!);
    }

    private async Task<(ReaderService Reader, int ChapterId, ReaderService.ChapterSlice Slice)> OneShotAsync(string name)
    {
        var seriesId = SeedSeriesAt();
        var chapterId = LinkChapters(seriesId, WriteCbz(name, "001.jpg"), [(null, null)]).Single().Id;
        var reader = Reader();
        return (reader, chapterId, (await reader.SliceAsync(chapterId, default))!);
    }

    private (ReaderService Reader, Dictionary<decimal, int> Chapters) SeedFinishable()
    {
        var (seriesId, chapters) = SeedFromCbz("reread.cbz", P1, [(1m, null), (2m, null), (3m, null)]);
        _db.Do(db => db.Series.Single(s => s.Id == seriesId).Status = SeriesStatus.Completed);
        return (Reader(), chapters);
    }

    private void Backdate(TimeSpan by) => _db.Do(db =>
    {
        var row = db.ChapterProgress.Single();
        row.UpdatedAt -= by;
        if (row.UnreadAt is { } unread) { row.UnreadAt = unread - by; }
    });

    [Fact]
    public void PageNamesMatchTheVolumeScannersOrdering()
    {
        var path = WriteCbz("order.cbz", "Series - c002 - p002.png", "ComicInfo.xml", "Series - c001 - p010.png", "Series - c001 - p002.png", "Series - c002 - p001.png");
        var pages = CbzReader.PageNames(path);
        var (total, boundaries) = VolumeChapterScanner.ScanCbzBoundaries(path);
        Equal((total, 4, "Series - c001 - p002.png"), (pages.Count, pages.Count, pages[0]));
        Equal([(1m, 0), (2m, 2)], boundaries);
    }

    [Fact]
    public async Task SingleChapterArchiveServesEveryPage()
    {
        var (seriesId, chapters) = SeedFromCbz("solo.cbz", P3, [(7m, null)]);
        var slice = await Reader().SliceAsync(chapters[7m], default);
        NotNull(slice);
        Equal((0, 3, seriesId), (slice.StartPage, slice.PageCount, slice.Series.Id));
    }

    [Fact]
    public async Task VolumeArchiveSlicesEachChapterToItsOwnPages()
    {
        var (_, chapters) = SeedFromCbz("vol1.cbz", ["S - c001 - p001.png", "S - c001 - p002.png", "S - c002 - p001.png", "S - c003 - p001.png", "S - c003 - p002.png", "S - c003 - p003.png"], [(1m, 1), (2m, 1), (3m, 1)]);
        var reader = Reader();
        var first = await reader.SliceAsync(chapters[1m], default);
        var middle = await reader.SliceAsync(chapters[2m], default);
        var last = await reader.SliceAsync(chapters[3m], default);
        Equal((0, 2), (first!.StartPage, first.PageCount));
        Equal((2, 1), (middle!.StartPage, middle.PageCount));
        Equal((3, 3), (last!.StartPage, last.PageCount));
    }

    [Fact]
    public async Task PageSliceMatchesTheFullSlice()
    {
        var (_, chapters) = SeedFromCbz("vol2.cbz", ["S - c001 - p001.png", "S - c002 - p001.png", "S - c002 - p002.png"], [(1m, 2), (2m, 2)]);
        var reader = Reader();
        foreach (var chapterId in chapters.Values)
        {
            var full = await reader.SliceAsync(chapterId, default);
            NotNull(full);
            Equal(new ReaderService.PageSlice(chapterId, full.ChapterFileId, full.ArchivePath, full.ArchiveSize, full.Pages, full.StartPage, full.PageCount, full.ArchiveStamp), await reader.PageSliceAsync(chapterId, default));
        }
    }

    [Fact]
    public async Task ASameSizeReplacementChangesTheArchiveVersion()
    {
        var (_, chapters) = SeedFromCbz("replaced.cbz", P1, [(1m, null)]);
        var reader = Reader();
        var before = await reader.PageSliceAsync(chapters[1m], default);
        File.SetLastWriteTimeUtc(before!.ArchivePath, File.GetLastWriteTimeUtc(before.ArchivePath).AddMinutes(5));
        var after = await reader.PageSliceAsync(chapters[1m], default);
        Equal(before.ArchiveSize, after!.ArchiveSize);
        NotEqual(before.ArchiveVersion, after.ArchiveVersion);
    }

    [Fact]
    public async Task PageSliceCacheRespectsRootFolderScopeOnWarmHit()
    {
        var (seriesId, chapters) = SeedFromCbz("scoped.cbz", P2, [(1m, null)]);
        var chapterId = chapters[1m];
        var folderId = _db.Query(db => db.Series.Single(s => s.Id == seriesId).RootFolderId);
        var warm = await Reader().PageSliceAsync(chapterId, default);
        NotNull(warm);
        var otherUserId = _db.SeedUser("restricted");
        using var deniedCtx = _db.NewContext(otherUserId, allRootFolders: false);
        Null(await Reader(scoped: deniedCtx, currentUser: new TestCurrentUser(otherUserId, "restricted", MakiPermission.None, allRootFolders: false, rootFolderIds: new HashSet<int> { folderId + 999 })).PageSliceAsync(chapterId, default));
        using var grantedCtx = _db.NewContext(otherUserId, allRootFolders: false);
        var granted = await Reader(scoped: grantedCtx, currentUser: new TestCurrentUser(otherUserId, "restricted", MakiPermission.None, allRootFolders: false, rootFolderIds: new HashSet<int> { folderId })).PageSliceAsync(chapterId, default);
        Equal(warm.ChapterFileId, granted!.ChapterFileId);
    }

    [Fact]
    public async Task PageSliceCacheServesWarmHitAndEvictsOnSeriesInvalidation()
    {
        var (seriesId, chapters) = SeedFromCbz("evict.cbz", P2, [(1m, null)]);
        var chapterId = chapters[1m];
        var first = await Reader().PageSliceAsync(chapterId, default);
        NotNull(first);
        _db.Do(db => db.Chapters.Single(c => c.Id == chapterId).ChapterFileId = null);
        Equal(first.ChapterFileId, (await Reader().PageSliceAsync(chapterId, default))!.ChapterFileId);
        _archives.InvalidateSeriesPageSlices(seriesId);
        Null(await Reader().PageSliceAsync(chapterId, default));
    }

    [Fact]
    public async Task PageSliceCacheDetectsSameTimestampFileSizeChange()
    {
        var (_, chapters) = SeedFromCbz("resize.cbz", P1, [(1m, null)]);
        var chapterId = chapters[1m];
        var before = await Reader().PageSliceAsync(chapterId, default);
        var stamp = File.GetLastWriteTimeUtc(before!.ArchivePath);
        File.Copy(WriteCbz("resize-new.cbz", "001.jpg", "002.jpg"), before.ArchivePath, overwrite: true);
        File.SetLastWriteTimeUtc(before.ArchivePath, stamp);
        _db.Do(db => db.ChapterFiles.Single(f => f.Id == before.ChapterFileId).Size = new FileInfo(before.ArchivePath).Length);
        var after = await Reader().PageSliceAsync(chapterId, default);
        Equal(2, after!.PageCount);
        NotEqual(before.ArchiveSize, after.ArchiveSize);
    }

    [Theory]
    [InlineData("gap.cbz", new[] { "S - c001 - p001.png", "S - c002 - p001.png" }, 1, 9, 9, 2)]
    [InlineData("split.cbz", new[] { "a - c001 - p001.png", "b - c002 - p001.png", "c - c001 - p002.png" }, 1, 2, 1, 3)]
    public async Task UnmarkedOrNonContiguousChapterFallsBackToWholeArchive(string cbz, string[] pages, int c1, int c2, int target, int expectedCount)
    {
        var (_, chapters) = SeedFromCbz(cbz, pages, [(c1, 1), (c2, 1)]);
        var slice = await Reader().SliceAsync(chapters[target], default);
        Equal((0, expectedCount), (slice!.StartPage, slice.PageCount));
    }

    [Fact]
    public async Task CompletingAChapterAdvancesTheSharedMark()
    {
        var (reader, seriesId, _, slice) = await SeedOneAsync("read.cbz", P2, 4m);
        False(await SaveAsync(reader, slice, 0));
        True(await SaveAsync(reader, slice, 1));
        var e = Single(Events());
        Equal((StatsEventType.ChaptersRead, 1, 4d), (e.Type, e.Value, MaxCh(seriesId)));
    }

    [Theory]
    [InlineData("midway.cbz", new[] { 150.0, 151.0 }, new[] { 151.0 }, 151.0)]
    [InlineData("skip.cbz", new[] { 5.0, 100.0 }, new[] { 5.0, 100.0 }, 100.0)]
    [InlineData("next.cbz", new[] { 5.0, 6.0 }, new[] { 5.0, 6.0 }, 6.0)]
    [InlineData("decimal.cbz", new[] { 10.0, 10.5, 11.0 }, new[] { 10.0, 10.5, 11.0 }, 11.0)]
    public async Task ReadingChaptersCountsEachGenuineReadAsOne(string cbz, double[] all, double[] read, double expectedMax)
    {
        var (seriesId, chapters) = SeedFromCbz(cbz, P1, all.Select(n => ((decimal?)n, (int?)null)).ToArray());
        var reader = Reader();
        foreach (var n in read) { await ReadAsync(reader, chapters[(decimal)n]); }
        Equal(Enumerable.Repeat(1, read.Length), ChaptersRead());
        Equal(expectedMax, MaxCh(seriesId));
    }

    [Fact]
    public async Task BulkMarkReadIsSilentAndRaisesTheMark()
    {
        var (seriesId, chapters) = SeedFromCbz("bulk.cbz", P2, [(1m, null), (2m, null), (3m, null)]);
        var reader = Reader();
        Equal(2, await reader.MarkReadAsync([chapters[1m], chapters[2m]], default));
        Empty(Events());
        var rows = _db.Query(db => db.ChapterProgress.Where(p => p.SeriesId == seriesId).ToList(), TestUser);
        Equal(2, rows.Count);
        All(rows, r => True(r is { Completed: true, Watched: false, PageCount: 2, PageIndex: 1, BulkMarked: true }));
        Equal(2, MaxCh(seriesId));
        await ReadAsync(reader, chapters[3m]);
        Equal([1], ChaptersRead());
        False(RowFor(chapters[3m]).BulkMarked);
    }

    [Fact]
    public async Task ReadingABulkMarkedChapterAfterMarkingItUnreadIsAGenuineRead()
    {
        var (_, chapters) = SeedFromCbz("bulkunread.cbz", P2, [(1m, null)]);
        var reader = Reader();
        await reader.MarkReadAsync([chapters[1m]], default);
        await reader.ClearProgressAsync(chapters[1m], default);
        await ReadAsync(reader, chapters[1m]);
        var row = RowFor(chapters[1m]);
        Equal((true, false), (row.Completed, row.BulkMarked));
    }

    [Fact]
    public async Task BulkMarkReadUsesTheMeasuredPageCountWithoutOpeningTheArchive()
    {
        var (seriesId, chapters) = SeedFromCbz("measured.cbz", P1, [(1m, null)]);
        _db.Do(db => db.ChapterFiles.Single(f => f.SeriesId == seriesId).PageCount = 24);
        File.Delete(Combine(_root, "measured.cbz"));
        Equal(1, await Reader().MarkReadAsync([chapters[1m]], default));
        Equal(24, RowFor(chapters[1m]).PageCount);
    }

    [Fact]
    public async Task BulkMarkUnreadTombstonesEveryRow()
    {
        var (seriesId, chapters) = SeedFromCbz("bulkunread.cbz", P1, [(1m, null), (2m, null)]);
        var reader = Reader();
        await reader.MarkReadAsync([chapters[1m], chapters[2m]], default);
        await reader.ClearProgressAsync([chapters[1m], chapters[2m]], default);
        var rows = _db.Query(db => db.ChapterProgress.Where(p => p.SeriesId == seriesId).ToList(), TestUser);
        Equal(2, rows.Count);
        All(rows, r => True(r is { Completed: false, Watched: false, PageIndex: 0 } && r.UnreadAt is not null));
    }

    [Fact]
    public async Task IndependentWritersForOneChapterShareASingleRow()
    {
        var (_, chapters) = SeedFromCbz("race.cbz", ["001.jpg", "002.jpg", "003.jpg", "004.jpg", "005.jpg"], [(1m, null)]);
        foreach (var page in (int[])[0, 2, 1, 3])
        {
            var reader = Reader();
            await SaveAsync(reader, (await reader.SliceAsync(chapters[1m], default))!, page);
        }
        var row = Row();
        Equal((chapters[1m], 3, false), (row.ChapterId, row.PageIndex, row.Completed));
    }

    [Fact]
    public async Task ReachingTheLastPageTwiceOnlyCountsOnce()
    {
        var (reader, _, _, slice) = await SeedOneAsync("twice.cbz");
        True(await SaveAsync(reader, slice, 1));
        False(await SaveAsync(reader, slice, 1));
        Single(Events());
    }

    [Fact]
    public async Task AnOffsetWithinThePageIsStoredClampedAndResumed()
    {
        var (reader, slice) = await ThreePagesAsync("offset.cbz");
        await SaveAsync(reader, slice, 1, pageOffset: 0.625);
        Equal(0.625, Row().PageOffset);
        Equal(0.625, ReaderService.ResumeOffsetFor(Row(), slice.PageCount));
        await SaveAsync(reader, slice, 1, pageOffset: 3);
        Equal(1, Row().PageOffset);
        await SaveAsync(reader, slice, 1, pageOffset: double.NaN);
        Equal(0, Row().PageOffset);
    }

    [Fact]
    public async Task AWriteWithoutAnOffsetPutsThePositionAtThePagesTop()
    {
        var (reader, slice) = await ThreePagesAsync("external.cbz");
        await SaveAsync(reader, slice, 1, pageOffset: 0.5);
        await SaveAsync(reader, slice, 1);
        var row = Row();
        Equal((1, 0d), (row.PageIndex, row.PageOffset));
    }

    [Fact]
    public async Task AStaleReplayKeepsTheStoredOffsetWithTheStoredPage()
    {
        var (reader, slice) = await ThreePagesAsync("stale.cbz");
        await SaveAsync(reader, slice, 1, pageOffset: 0.4);
        await SaveAsync(reader, slice, 0, at: DateTime.UtcNow.AddHours(-1), opId: "old", pageOffset: 0.9);
        var row = Row();
        Equal((1, 0.4), (row.PageIndex, row.PageOffset));
    }

    [Fact]
    public async Task NoOffsetResumesAFinishedChapterOrOneMarkedUnread()
    {
        var (reader, slice) = await ThreePagesAsync("done.cbz");
        await SaveAsync(reader, slice, 1, true, pageOffset: 0.5);
        Equal(0, ReaderService.ResumeOffsetFor(Row(), slice.PageCount));
        await reader.ClearProgressAsync(slice.Chapter.Id, default);
        Equal(0, Row().PageOffset);
        await SaveAsync(reader, slice, 2, pageOffset: 0.5);
        Equal(0, ReaderService.ResumeOffsetFor(Row(), pageCount: 2));
        Equal(0, ReaderService.ResumeOffsetFor(null, slice.PageCount));
    }

    [Fact]
    public async Task MarkingUnreadLeavesATombstoneAndNeverLowersTheSharedMark()
    {
        var (reader, seriesId, chapters, slice) = await SeedOneAsync("unread.cbz", P1, 6m);
        await SaveAsync(reader, slice, 0, true);
        await reader.ClearProgressAsync(chapters[6m], default);
        var row = Row();
        Equal((false, 0, 6d), (row.Completed, row.PageIndex, MaxCh(seriesId)));
        NotNull(row.UnreadAt);
    }

    [Fact]
    public async Task ReadingAgainAfterMarkingUnreadClearsTheTombstone()
    {
        var (reader, _, chapters, slice) = await SeedOneAsync("again.cbz", P1, 6m);
        await SaveAsync(reader, slice, 0, true);
        await reader.ClearProgressAsync(chapters[6m], default);
        await SaveAsync(reader, slice, 0, true);
        var row = Row();
        True(row.Completed);
        Null(row.UnreadAt);
    }

    [Fact]
    public async Task ReadingASeriesAgainFromTheStartCountsASecondFinish()
    {
        var (reader, c) = SeedFinishable();
        await ReadChaptersAsync(reader, c[1m], c[2m], c[3m]);
        Equal(1, Finishes());
        await reader.ClearProgressAsync([c[1m], c[2m], c[3m]], default);
        await ReadChaptersAsync(reader, c[1m]);
        Equal(1, Finishes());
        await ReadChaptersAsync(reader, c[2m], c[3m]);
        Equal(2, Finishes());
    }

    [Fact]
    public async Task ReadingOnlyTheLastChapterAgainIsNotAnotherFinish()
    {
        var (reader, c) = SeedFinishable();
        await ReadChaptersAsync(reader, c[1m], c[2m], c[3m]);
        await reader.ClearProgressAsync(c[3m], default);
        await ReadChaptersAsync(reader, c[3m], c[3m]);
        Equal(1, Finishes());
    }

    [Fact]
    public async Task ASeriesMarkedReadInBulkNeedsAGenuineReadThroughToCountAsFinished()
    {
        var (reader, c) = SeedFinishable();
        await reader.MarkReadAsync([c[1m], c[2m], c[3m]], default);
        await reader.ClearProgressAsync(c[3m], default);
        await ReadChaptersAsync(reader, c[3m]);
        Equal(0, Finishes());
        await reader.ClearProgressAsync([c[1m], c[2m], c[3m]], default);
        await ReadChaptersAsync(reader, c[1m], c[2m], c[3m]);
        Equal(1, Finishes());
    }

    [Fact]
    public async Task VolumeMarkOnlyAdvancesWhenEveryChapterInItIsRead()
    {
        var (seriesId, chapters) = SeedFromCbz("v2.cbz", ["S - c010 - p001.png", "S - c011 - p001.png"], [(10m, 2), (11m, 2)]);
        var reader = Reader();
        await ReadAsync(reader, chapters[10m]);
        Equal(0, _db.Query(db => db.ReadingStates.Single(r => r.SeriesId == seriesId).MaxVolume));
        await ReadAsync(reader, chapters[11m]);
        Equal(2, _db.Query(db => db.ReadingStates.Single(r => r.SeriesId == seriesId).MaxVolume));
    }

    [Fact]
    public async Task OneShotRecordsAReadWithoutMovingTheMark()
    {
        var (reader, _, slice) = await OneShotAsync("oneshot.cbz");
        await SaveAsync(reader, slice, 0, true);
        var e = Single(Events());
        Equal((StatsEventType.ChaptersRead, 1), (e.Type, e.Value));
        Empty(_db.Query(db => db.ReadingStates.Where(r => r.SeriesId == slice.Series.Id).ToList()));
    }

    [Fact]
    public async Task NativeReadPicksTheFurthestRowWhenASeriesHasSeveral()
    {
        var (reader, seriesId, _, slice) = await SeedOneAsync("dupes.cbz", P2, 11m);
        _db.Do(db =>
        {
            var old = DateTime.UtcNow.AddHours(-1);
            db.ReadingStates.Add(new ReadingState { UserId = 1, KavitaSeriesId = 1, SeriesId = seriesId, Title = "Reader Series", MaxChapter = 10, LastProgressAt = old, UpdatedAt = old });
            db.ReadingStates.Add(new ReadingState { UserId = 1, KavitaSeriesId = 2, SeriesId = seriesId, Title = "Reader Series", MaxChapter = 5, LastProgressAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        });
        True(await SaveAsync(reader, slice, 1));
        var e = Single(Events());
        Equal((StatsEventType.ChaptersRead, 1), (e.Type, e.Value));
        Equal((11d, 5d), _db.Query(db => (db.ReadingStates.Single(r => r.KavitaSeriesId == 1).MaxChapter, db.ReadingStates.Single(r => r.KavitaSeriesId == 2).MaxChapter)));
    }

    [Fact]
    public async Task AReplayedOpIdChangesNothingEvenAfterALaterLiveWrite()
    {
        var (reader, slice) = await ThreePagesAsync("op-replay.cbz");
        await SaveAsync(reader, slice, 0, time: new(60, false), opId: "a");
        await SaveAsync(reader, slice, 1, time: new(30, false), opId: "b");
        False(await SaveAsync(reader, slice, 0, time: new(60, true), at: DateTime.UtcNow.AddMinutes(-5), opId: "a"));
        var row = Row();
        Equal((1, 90L, "a b"), (row.PageIndex, row.ReadSeconds, row.RecentOpIds));
    }

    [Fact]
    public async Task OnlyTheLatestOpIdsAreRemembered()
    {
        var (reader, slice) = await ThreePagesAsync("op-window.cbz");
        for (var i = 0; i <= ReaderService.RecentOpIdLimit; i++) { await SaveAsync(reader, slice, 0, time: new(1, false), opId: $"op{i}"); }
        var ids = Row().RecentOpIds!.Split(' ');
        Equal(ReaderService.RecentOpIdLimit, ids.Length);
        DoesNotContain("op0", ids);
        Equal($"op{ReaderService.RecentOpIdLimit}", ids[^1]);
    }

    [Fact]
    public async Task AStaleWriteKeepsThePositionAndUpdatedAtButAddsItsTime()
    {
        var (reader, slice) = await ThreePagesAsync("stale.cbz");
        await SaveAsync(reader, slice, 1);
        var before = Row();
        await SaveAsync(reader, slice, 0, time: new(120, true), at: DateTime.UtcNow.AddHours(-1), opId: "q1");
        var row = Row();
        Equal((1, before.UpdatedAt, 120L, false), (row.PageIndex, row.UpdatedAt, row.ReadSeconds, row.Completed));
    }

    [Fact]
    public async Task AFreshClientTimeDatesTheWrite()
    {
        var (reader, slice) = await ThreePagesAsync("fresh.cbz");
        var at = DateTime.UtcNow.AddHours(-2);
        True(await SaveAsync(reader, slice, 2, true, new(300, true), at, "q1"));
        var row = Row();
        Equal((at, at, (DateTime?)at, 2), (row.UpdatedAt, row.StartedAt, row.CompletedAt, row.PageIndex));
        var events = Events();
        Equal(at, Single(events, e => e.Type == StatsEventType.ReadingTime).Timestamp);
        Equal(at, Single(events, e => e.Type == StatsEventType.ChaptersRead).Timestamp);
        Equal(at, Single(Sessions()).EndedAt);
    }

    [Fact]
    public async Task AReplayDatesOnlyItsOwnSecondsAndLeavesLiveBankedTimeForTheNextFlush()
    {
        var (reader, slice) = await ThreePagesAsync("replaytime.cbz");
        var yesterday = DateTime.UtcNow.AddDays(-1);
        await SaveAsync(reader, slice, 0, time: new(100, false));
        Empty(Events());
        await SaveAsync(reader, slice, 0, time: new(200, true), at: yesterday, opId: "q1");
        var replayed = Single(Events(), e => e.Type == StatsEventType.ReadingTime);
        Equal((200, yesterday, 200L), (replayed.Value, replayed.Timestamp, Row().ReportedSeconds));
        var before = DateTime.UtcNow;
        await SaveAsync(reader, slice, 1, time: new(30, true));
        var times = Events().Where(e => e.Type == StatsEventType.ReadingTime).OrderBy(e => e.Timestamp).ToList();
        Equal((2, 130), (times.Count, times[1].Value));
        True(times[1].Timestamp >= before.AddSeconds(-1));
        Equal((330L, 330L), (Row().ReportedSeconds, Row().ReadSeconds));
    }

    [Fact]
    public async Task AClientTimeIsClampedToTheAcceptedWindow()
    {
        var (reader, slice) = await ThreePagesAsync("clamp.cbz");
        await SaveAsync(reader, slice, 0, at: DateTime.UtcNow.AddDays(1));
        True(Row().UpdatedAt <= DateTime.UtcNow);
        await SaveAsync(reader, slice, 1, at: DateTime.UtcNow.AddDays(-90));
        Equal(0, Row().PageIndex);
    }

    [Fact]
    public async Task MarkingUnreadAfterTheOfflineCompletionWins()
    {
        var (reader, slice) = await ThreePagesAsync("unread-after.cbz");
        var offline = DateTime.UtcNow.AddHours(-1);
        await SaveAsync(reader, slice, 1);
        await reader.ClearProgressAsync(slice.Chapter.Id, default);
        False(await SaveAsync(reader, slice, 2, true, new(60, true), offline, "q1"));
        var row = Row();
        Equal((false, 0, 60L), (row.Completed, row.PageIndex, row.ReadSeconds));
        NotNull(row.UnreadAt);
    }

    [Fact]
    public async Task MarkingUnreadBeforeTheOfflineCompletionIsUndoneByIt()
    {
        var (reader, slice) = await ThreePagesAsync("unread-before.cbz");
        await SaveAsync(reader, slice, 1);
        await reader.ClearProgressAsync(slice.Chapter.Id, default);
        Backdate(Hours(2));
        True(await SaveAsync(Reader(), slice, 2, true, new(60, true), DateTime.UtcNow.AddHours(-1), "q1"));
        var row = Row();
        True(row.Completed);
        Null(row.UnreadAt);
    }

    [Fact]
    public async Task AStaleCompletingReplayCompletesTheChapterButKeepsTheLivePosition()
    {
        var (reader, slice) = await ThreePagesAsync("stale-complete.cbz");
        var offline = DateTime.UtcNow.AddHours(-1);
        await SaveAsync(reader, slice, 0);
        var before = Row();
        True(await SaveAsync(reader, slice, 2, true, new(60, true), offline, "q1"));
        var row = Row();
        Equal((true, 0, before.UpdatedAt, (DateTime?)offline), (row.Completed, row.PageIndex, row.UpdatedAt, row.CompletedAt));
        Equal(offline, Single(Events(), e => e.Type == StatsEventType.ChaptersRead).Timestamp);
    }

    [Fact]
    public async Task ALiveWriteAfterAQueuedCompletionDoesNotUncompleteIt()
    {
        var (reader, slice) = await ThreePagesAsync("sticky.cbz");
        await SaveAsync(reader, slice, 2, true, new(60, true), DateTime.UtcNow.AddHours(-1), "q1");
        await SaveAsync(reader, slice, 0, opId: "live");
        Equal((true, 0), (Row().Completed, Row().PageIndex));
    }

    [Fact]
    public async Task WritesWithoutClientTimeOrOpIdBehaveAsBefore()
    {
        var (reader, slice) = await ThreePagesAsync("plain.cbz");
        await SaveAsync(reader, slice, 1);
        await SaveAsync(reader, slice, 0, time: new(30, false));
        var row = Row();
        Equal((0, 30L, false, (string?)null), (row.PageIndex, row.ReadSeconds, row.Completed, row.RecentOpIds));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("3f2a9c1e-5b7d-4e8f-9a0b-1c2d3e4f5a6b", true)]
    [InlineData("", false)]
    [InlineData("two words", false)]
    public void OpIdsAreValidated(string? opId, bool valid) => Equal(valid, ReaderService.IsValidOpId(opId));

    [Fact]
    public void AnOverlongOpIdIsInvalid() => False(ReaderService.IsValidOpId(new string('a', ReaderService.MaxOpIdLength + 1)));

    [Fact]
    public async Task ArchiveVersionsOmitChaptersTheCallerCannotSeeAndNullTheUnreadableOnes()
    {
        var (seriesId, shared) = SeedFromCbz("granted.cbz", ["S - c001 - p001.png", "S - c002 - p001.png"], [(1m, null), (2m, null)]);
        var (_, hidden) = SeedFromCbz("hidden.cbz", P1, [(1m, null)]);
        var gonePath = WriteCbz("gone.cbz", "001.jpg");
        var gone = LinkChapters(seriesId, gonePath, [(4m, null)]).Single().Id;
        File.Delete(gonePath);
        var restricted = _db.SeedUser("restricted", MakiPermission.None, allRootFolders: false);
        var noFile = 0;
        _db.Do(db =>
        {
            var chapter = new Chapter { SeriesId = seriesId, Number = 3m, Language = "en" };
            db.Chapters.Add(chapter);
            db.UserRootFolders.Add(new UserRootFolder { UserId = restricted, RootFolderId = db.Series.Single(s => s.Id == seriesId).RootFolderId });
            db.SaveChanges();
            noFile = chapter.Id;
        });
        var versions = await Reader(scoped: _db.NewContext(restricted, allRootFolders: false)).ArchiveVersionsAsync([shared[1m], shared[2m], hidden[1m], gone, noFile, 999_999], default);
        var slice = await Reader().SliceAsync(shared[1m], default);
        var goneFileId = _db.Query(db => db.Chapters.Single(c => c.Id == gone).ChapterFileId!.Value);
        Equal([(shared[1m], slice!.ChapterFileId, (string?)slice.ArchiveVersion), (shared[2m], slice.ChapterFileId, slice.ArchiveVersion), (gone, goneFileId, null)], versions.OrderBy(v => v.ChapterId).ToList());
    }

    [Fact]
    public async Task ReadingTimeBanksUntilItIsWorthAnEvent()
    {
        var (reader, seriesId, _, slice) = await SeedOneAsync("clock.cbz", P3);
        await SaveAsync(reader, slice, 0, time: new(120, false));
        await SaveAsync(reader, slice, 1, time: new(120, false));
        Empty(Events());
        Equal((240L, 0L), (Row().ReadSeconds, Row().ReportedSeconds));
        await SaveAsync(reader, slice, 1, time: new(120, false));
        var e = Single(Events());
        Equal((StatsEventType.ReadingTime, 360, (int?)seriesId, 360L), (e.Type, e.Value, e.SeriesId, Row().ReportedSeconds));
    }

    [Fact]
    public async Task FinishingAChapterFlushesTheRemainder()
    {
        var (reader, _, _, slice) = await SeedOneAsync("last.cbz");
        await SaveAsync(reader, slice, 0, time: new(30, false));
        await SaveAsync(reader, slice, 1, time: new(45, false));
        Equal(75, Single(Events(), e => e.Type == StatsEventType.ReadingTime).Value);
    }

    [Fact]
    public async Task EndingASittingFlushesAChapterThatWasNeverFinished()
    {
        var (reader, slice) = await ThreePagesAsync("abandoned.cbz");
        await SaveAsync(reader, slice, 0, time: new(90, false));
        Empty(Events());
        await SaveAsync(reader, slice, 1, time: new(90, true));
        var e = Single(Events());
        Equal((StatsEventType.ReadingTime, 180, false, 180L), (e.Type, e.Value, Row().Completed, Row().ReportedSeconds));
    }

    [Fact]
    public async Task AnEndOfSittingWriteWithNoTimeLogsNothing()
    {
        var (reader, _, _, slice) = await SeedOneAsync("nosit.cbz");
        await SaveAsync(reader, slice, 0, time: new(0, true));
        Empty(Events());
    }

    [Fact]
    public async Task ASingleReportCannotBillMoreThanTheCap()
    {
        var (reader, _, _, slice) = await SeedOneAsync("cap.cbz");
        await SaveAsync(reader, slice, 0, time: new(86_400, false));
        Equal(900, Single(Events()).Value);
    }

    [Fact]
    public async Task ReadingTimeIsNotCountedTwiceAcrossFlushes()
    {
        var (reader, slice) = await ThreePagesAsync("twiceclock.cbz");
        await SaveAsync(reader, slice, 0, time: new(400, false));
        await SaveAsync(reader, slice, 1, time: new(400, false));
        await SaveAsync(reader, slice, 2);
        Equal(800, Events().Where(e => e.Type == StatsEventType.ReadingTime).Sum(e => e.Value));
        Equal(800, Row().ReadSeconds);
    }

    [Fact]
    public async Task AFullyIncognitoSeriesStoresReadingTimeWithoutShowingIt()
    {
        var (reader, seriesId, _, slice) = await SeedOneAsync("hidden.cbz");
        _db.Do(db => db.Series.Single(s => s.Id == seriesId).Incognito = IncognitoMode.Full);
        await SaveAsync(reader, slice, 0, time: new(400, false));
        var e = Single(Events());
        Equal((StatsEventType.ReadingTime, 400, 400L, 400L), (e.Type, e.Value, Row().ReadSeconds, Row().ReportedSeconds));
        Empty(_db.Query(db => db.VisibleStatsEvents().ToList()));
    }

    [Fact]
    public async Task ATimedReportOpensASession()
    {
        var (reader, slice) = await ThreePagesAsync("sit.cbz");
        await SaveAsync(reader, slice, 0, time: new(60, false));
        await SaveAsync(reader, slice, 2, time: new(30, false));
        var session = Single(Sessions());
        Equal((TestUser, 90, 1), (session.UserId, session.ActiveSeconds, session.ChaptersCompleted));
    }

    [Fact]
    public async Task AReportWithNoTimeOpensNoSession()
    {
        var (reader, _, _, slice) = await SeedOneAsync("nosession.cbz");
        await SaveAsync(reader, slice, 1);
        Empty(Sessions());
    }

    [Fact]
    public async Task AZeroSecondCompletionCreditsTheOpenSession()
    {
        var (_, chapters) = SeedFromCbz("zerosit.cbz", P2, [(1m, null), (2m, null)]);
        var reader = Reader();
        await SaveAsync(reader, (await reader.SliceAsync(chapters[1m], default))!, 0, time: new(60, false));
        await SaveAsync(reader, (await reader.SliceAsync(chapters[2m], default))!, 0, true);
        var session = Single(Sessions());
        Equal((60, 1), (session.ActiveSeconds, session.ChaptersCompleted));
    }

    [Fact]
    public async Task ASessionFailureDoesNotCostTheCompletion()
    {
        var (seriesId, chapters) = SeedFromCbz("sitfail.cbz", P2, [(1m, null)]);
        var broken = _db.NewContext(TestUser);
        await broken.DisposeAsync();
        var reader = Reader(new ReadingSessionService(broken));
        True(await SaveAsync(reader, (await reader.SliceAsync(chapters[1m], default))!, 1, time: new(90, true)));
        Contains(Events(), e => e.Type == StatsEventType.ChaptersRead && e.Value == 1);
        Contains(Events(), e => e.Type == StatsEventType.ReadingTime && e.Value == 90);
        Equal(1, MaxCh(seriesId));
        Empty(Sessions());
    }

    [Fact]
    public async Task AFullyIncognitoSeriesStoresItsSessionAndChapterCompletion()
    {
        var (reader, seriesId, _, slice) = await SeedOneAsync("hiddensit.cbz");
        _db.Do(db => db.Series.Single(s => s.Id == seriesId).Incognito = IncognitoMode.Full);
        await SaveAsync(reader, slice, 1, time: new(120, true));
        var session = Single(Sessions());
        Equal((seriesId, 120, 1), (session.SeriesId, session.ActiveSeconds, session.ChaptersCompleted));
        Contains(Events(), e => e.Type == StatsEventType.ChaptersRead && e.SeriesId == seriesId);
        Empty(_db.Query(db => db.VisibleStatsEvents().ToList()));
        Empty(_db.Query(db => db.VisibleReadingSessions().ToList()));
    }

    [Fact]
    public async Task MarkingUnreadKeepsTheTimeAlreadySpentAndLogged()
    {
        var (reader, _, chapters, slice) = await SeedOneAsync("keeptime.cbz");
        await SaveAsync(reader, slice, 0, true, new(200, false));
        await reader.ClearProgressAsync(chapters[1m], default);
        await SaveAsync(reader, slice, 0, time: new(50, false));
        Equal(200, Events().Where(e => e.Type == StatsEventType.ReadingTime).Sum(e => e.Value));
        Equal((250L, 200L), (Row().ReadSeconds, Row().ReportedSeconds));
    }

    [Fact]
    public async Task NeighboursSkipChaptersWithoutAFile()
    {
        var (seriesId, chapters) = SeedFromCbz("n.cbz", P1, [(1m, null)]);
        var third = LinkChapters(seriesId, WriteCbz("n3.cbz", "001.jpg"), [(3m, null)]).Single().Id;
        _db.Do(db => db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 2, Language = "en" }));
        var reader = Reader();
        var (previous, next) = await reader.NeighboursAsync((await reader.SliceAsync(chapters[1m], default))!.Chapter, default);
        Equal(((int?)null, (int?)third), (previous, next));
    }

    [Fact]
    public async Task NeighboursSkipChaptersOnDiskWithWantedOff()
    {
        var (seriesId, chapters) = SeedFromCbz("w.cbz", P1, [(50m, null)]);
        var special = LinkChapters(seriesId, WriteCbz("w501.cbz", "001.jpg"), [(50.1m, null)]).Single().Id;
        var next = LinkChapters(seriesId, WriteCbz("w51.cbz", "001.jpg"), [(51m, null)]).Single().Id;
        _db.Do(db => db.Chapters.Single(c => c.Id == special).Wanted = false);
        var reader = Reader();
        Equal(next, (await reader.NeighboursAsync((await reader.SliceAsync(chapters[50m], default))!.Chapter, default)).Next);
        var fromSpecial = await reader.NeighboursAsync((await reader.SliceAsync(special, default))!.Chapter, default);
        Equal((chapters[50m], next), (fromSpecial.Previous, fromSpecial.Next));
        _db.Do(db => db.Series.Single(s => s.Id == seriesId).MonitorNewItems = NewChapterMonitorMode.None);
        Equal(special, (await reader.NeighboursAsync((await reader.SliceAsync(chapters[50m], default))!.Chapter, default)).Next);
    }

    [Fact]
    public async Task MarkingWatchedCompletesTheChaptersWithoutEmittingAnything()
    {
        var (seriesId, chapters) = SeedFromCbz("watched.cbz", P2, [(1m, null), (2m, null)]);
        Equal(2, await Reader().MarkWatchedAsync([chapters[1m], chapters[2m]], default));
        var rows = _db.Query(db => db.ChapterProgress.Where(p => p.SeriesId == seriesId).ToList(), TestUser);
        Equal(2, rows.Count);
        All(rows, r => True(r is { Completed: true, Watched: true, UnreadAt: null }));
        Empty(Events());
    }

    [Fact]
    public async Task MarkingWatchedRaisesTheHighWaterMarkSilently()
    {
        var (seriesId, chapters) = SeedFromCbz("watchedmark.cbz", P1, [(1m, null), (2m, null), (3m, null)]);
        var reader = Reader();
        await reader.MarkWatchedAsync([chapters[1m], chapters[2m]], default);
        Equal(2, MaxCh(seriesId));
        Empty(Events());
        await ReadAsync(reader, chapters[3m]);
        Equal(1, Single(Events(), e => e.Type == StatsEventType.ChaptersRead).Value);
    }

    [Fact]
    public async Task ReadingAWatchedChapterClearsTheFlagAndCounts()
    {
        var (reader, _, chapters, slice) = await SeedOneAsync("upgrade.cbz");
        await reader.MarkWatchedAsync([chapters[1m]], default);
        True(await SaveAsync(reader, slice, 1, time: new(120, true)));
        var row = RowFor(chapters[1m]);
        Equal((true, false), (row.Completed, row.Watched));
        Contains(Events(), e => e.Type == StatsEventType.ReadingTime && e.Value == 120);
    }

    [Theory]
    [InlineData(-3, 5, 0)]
    [InlineData(2, 5, 2)]
    [InlineData(99, 5, 4)]
    [InlineData(4, 0, 0)]
    public void TheStoredPageIsAlwaysInsideTheChapter(int reported, int pageCount, int expected) =>
        Equal(expected, ReaderService.ClampPage(reported, pageCount));

    [Theory]
    [InlineData(null, false, 0)]
    [InlineData(5, true, 0)]
    [InlineData(40, false, 0)]
    [InlineData(39, false, 39)]
    public void ResumePageNeverPointsPastTheChapter(int? savedPage, bool completed, int expected) =>
        Equal(expected, ReaderService.ResumePageFor(savedPage is int page ? new ChapterProgress { PageIndex = page, Completed = completed } : null, 40));

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(39, true)]
    [InlineData(40, false)]
    public void OnlyPagesInsideTheChapterCanBeSaved(int page, bool expected) =>
        Equal(expected, ReaderService.IsPageInRange(page, 40));

    [Fact]
    public async Task OpeningAWatchedChapterLeavesItTickedOffUntilItIsFinished()
    {
        var (reader, slice) = await ThreePagesAsync("peek.cbz");
        var id = slice.Chapter.Id;
        await reader.MarkWatchedAsync([id], default);
        False(await SaveAsync(reader, slice, 0, time: new(5, false)));
        Equal((true, true), (RowFor(id).Completed, RowFor(id).Watched));
        DoesNotContain(Events(), e => e.Type == StatsEventType.ChaptersRead);
        True(await SaveAsync(reader, slice, 2, time: new(60, true)));
        Equal((true, false), (RowFor(id).Completed, RowFor(id).Watched));
    }

    [Fact]
    public async Task AnExplicitNotCompletedSaveKeepsAWatchedChapterTickedOff()
    {
        var (reader, _, chapters, slice) = await SeedOneAsync("guard.cbz");
        await reader.MarkWatchedAsync([chapters[1m]], default);
        False(await SaveAsync(reader, slice, 1, false));
        var row = RowFor(chapters[1m]);
        Equal((true, true), (row.Completed, row.Watched));
    }

    [Fact]
    public async Task FinishingAWatchedChapterDatesTheReadFromThenNotFromTheTick()
    {
        var (reader, _, chapters, slice) = await SeedOneAsync("redate.cbz");
        await reader.MarkWatchedAsync([chapters[1m]], default);
        var ticked = DateTime.UtcNow.AddYears(-1);
        _db.Do(db => db.ChapterProgress.Single(p => p.ChapterId == chapters[1m]).CompletedAt = ticked, TestUser);
        await SaveAsync(reader, slice, 1, time: new(30, false));
        True(RowFor(chapters[1m]).CompletedAt > ticked.AddDays(1));
    }

    [Fact]
    public async Task ReadingABulkMarkedChapterToTheEndClearsTheFlag()
    {
        var (reader, slice) = await ThreePagesAsync("bulkreread.cbz");
        var id = slice.Chapter.Id;
        await reader.MarkReadAsync([id], default);
        await SaveAsync(reader, slice, 1, time: new(10, false));
        True(RowFor(id).BulkMarked);
        await SaveAsync(reader, slice, 2, time: new(30, false));
        False(RowFor(id).BulkMarked);
    }

    [Fact]
    public async Task ASingleTickFlagsTheRowButNotAChapterThatWasAlreadyRead()
    {
        var (_, chapters) = SeedFromCbz("singletick.cbz", P2, [(1m, null), (2m, null)]);
        var reader = Reader();
        await SaveAsync(reader, (await reader.SliceAsync(chapters[2m], default))!, 1, true, new(60, true));
        var eventsBefore = Events().Count;
        await reader.MarkReadAsync([chapters[1m]], default);
        await reader.MarkReadAsync([chapters[2m]], default);
        Equal((true, false, eventsBefore), (RowFor(chapters[1m]).BulkMarked, RowFor(chapters[2m]).BulkMarked, Events().Count));
    }

    [Fact]
    public async Task ReadingAOneShotAgainAfterMarkingItUnreadCountsOnce()
    {
        var (reader, chapterId, slice) = await OneShotAsync("oneshot-reread.cbz");
        await SaveAsync(reader, slice, 0, true);
        await reader.ClearProgressAsync(chapterId, default);
        True(await SaveAsync(reader, slice, 0, true));
        Single(Events(), e => e.Type == StatsEventType.ChaptersRead);
    }

    [Fact]
    public async Task AnExplicitNotCompletedSaveDoesNotUncompleteAFinishedChapter()
    {
        var (reader, _, _, slice) = await SeedOneAsync("sticky.cbz");
        await SaveAsync(reader, slice, 1, true);
        False(await SaveAsync(reader, slice, 1, false));
        True(Row().Completed);
        Single(Events(), e => e.Type == StatsEventType.ChaptersRead);
    }

    [Fact]
    public async Task AFullyIncognitoSeriesIsNotPushedToKavita()
    {
        var (seriesId, chapters) = SeedFromCbz("incognito-push.cbz", P2, [(1m, null), (2m, null)]);
        _db.Do(db => db.Series.Single(s => s.Id == seriesId).Incognito = IncognitoMode.Full);
        var pusher = InertKavitaPusher.For(_db.ScopeFactory());
        var reader = Reader(pusher: pusher);
        await ReadAsync(reader, chapters[1m]);
        await reader.MarkReadAsync([chapters[2m]], default);
        Empty(pusher.Pushes);
    }

    [Fact]
    public async Task ANormalSeriesIsPushedToKavitaOnCompletionAndBulkTick()
    {
        var (seriesId, chapters) = SeedFromCbz("normal-push.cbz", P2, [(1m, null), (2m, null)]);
        var pusher = InertKavitaPusher.For(_db.ScopeFactory());
        var reader = Reader(pusher: pusher);
        await ReadAsync(reader, chapters[1m]);
        await reader.MarkReadAsync([chapters[2m]], default);
        Equal([(seriesId, (decimal?)1m), (seriesId, (decimal?)2m)], pusher.Pushes);
    }

    [Fact]
    public async Task AFailingCompletionSideEffectDoesNotFailTheSavedRead()
    {
        var (_, chapters) = SeedFromCbz("sidefx.cbz", P1, [(1m, null)]);
        var reader = Reader(progress: c => new FailingTrackProgress(c));
        True(await SaveAsync(reader, (await reader.SliceAsync(chapters[1m], default))!, 0, true));
        True(Row().Completed);
    }

    [Fact]
    public async Task MarkingUndownloadedChaptersWatchedStillRaisesTheMark()
    {
        var seriesId = SeedSeriesAt();
        List<int> ids = [];
        _db.Do(db =>
        {
            var rows = Enumerable.Range(1, 3).Select(n => new Chapter { SeriesId = seriesId, Number = n, Language = "en" }).ToList();
            db.Chapters.AddRange(rows);
            db.SaveChanges();
            ids = [.. rows.Select(r => r.Id)];
        });
        await Reader().MarkWatchedAsync(ids, default);
        Equal(3, MaxCh(seriesId));
        Empty(Events());
    }

    [Fact]
    public async Task ReadingAWatchedChapterRedatesItsStart()
    {
        var (reader, _, chapters, slice) = await SeedOneAsync("restart.cbz");
        await reader.MarkWatchedAsync([chapters[1m]], default);
        var ticked = DateTime.UtcNow.AddYears(-1);
        _db.Do(db => db.ChapterProgress.Single(p => p.ChapterId == chapters[1m]).StartedAt = ticked, TestUser);
        await SaveAsync(reader, slice, 1, time: new(30, false));
        True(RowFor(chapters[1m]).StartedAt > ticked.AddDays(1));
    }

    [Theory]
    [InlineData("oneshot-ticked.cbz", "bulk")]
    [InlineData("oneshot-opened.cbz", "open")]
    [InlineData("oneshot-cycle.cbz", "cycle")]
    public async Task OneShotEdgeCasesCountFirstGenuineReadOnce(string cbz, string mode)
    {
        var (reader, chapterId, slice) = await OneShotAsync(cbz);
        if (mode == "bulk") { await reader.MarkReadAsync([chapterId], default); }
        else if (mode == "open") { await SaveAsync(reader, slice, 0, false); }
        else { await SaveAsync(reader, slice, 0, true); }
        await reader.ClearProgressAsync(chapterId, default);
        if (mode == "cycle") { await reader.MarkWatchedAsync([chapterId], default); }
        await SaveAsync(reader, slice, 0, true);
        Single(Events(), e => e.Type == StatsEventType.ChaptersRead);
    }

    [Fact]
    public async Task ABulkTickWhoseMarkNeverLandedDoesNotEmitTheWholeTickOnTheNextRead()
    {
        var (seriesId, chapters) = SeedFromCbz("ticknomark.cbz", P1, [(1m, null), (2m, null), (3m, null), (4m, null)]);
        _db.Do(db =>
        {
            foreach (var n in new[] { 1m, 2m, 3m })
            {
                db.ChapterProgress.Add(new ChapterProgress { UserId = TestUser, SeriesId = seriesId, ChapterId = chapters[n], PageCount = 1, Completed = true, BulkMarked = true, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            }
            db.ReadingStates.Add(new ReadingState { UserId = TestUser, SeriesId = seriesId, Title = "Reader Series", LastProgressAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        });
        await ReadAsync(Reader(), chapters[4m]);
        Equal([1], ChaptersRead());
    }

    [Fact]
    public async Task ReadingAnUnwatchedChapterAgainIsStillIdempotent()
    {
        var (reader, _, chapters, slice) = await SeedOneAsync("upgradetwice.cbz", P1);
        await reader.MarkWatchedAsync([chapters[1m]], default);
        True(await SaveAsync(reader, slice, 0, true));
        False(await SaveAsync(reader, slice, 0, true));
    }

    [Fact]
    public async Task MarkingAWatchedChapterUnreadClearsBothFlags()
    {
        var (reader, _, chapters, _) = await SeedOneAsync("unwatch.cbz", P1);
        await reader.MarkWatchedAsync([chapters[1m]], default);
        await reader.ClearProgressAsync(chapters[1m], default);
        var row = RowFor(chapters[1m]);
        Equal((false, false), (row.Completed, row.Watched));
        NotNull(row.UnreadAt);
    }

    [Fact]
    public async Task MarkingWatchedLeavesAlreadyReadChaptersAlone()
    {
        var (reader, _, chapters, slice) = await SeedOneAsync("keepread.cbz", P1);
        await SaveAsync(reader, slice, 0, true);
        Equal(0, await reader.MarkWatchedAsync([chapters[1m]], default));
        False(RowFor(chapters[1m]).Watched);
    }

    [Fact]
    public async Task ReadCountsIncludesWatchedForTheUiAndExcludesItForProgression()
    {
        var (seriesId, chapters) = SeedFromCbz("counts.cbz", P1, [(1m, null), (2m, null)]);
        var reader = Reader();
        await reader.MarkWatchedAsync([chapters[1m]], default);
        await ReadAsync(reader, chapters[2m]);
        Equal((2, 1), _db.Query(db => (ReadCounts.Read(db).Count(p => p.SeriesId == seriesId), ReadCounts.ReadFor(db, TestUser).Count(p => p.SeriesId == seriesId))));
    }

    private sealed class ReadBarrier
    {
        private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        private async Task ArriveAsync()
        {
            if (Interlocked.Increment(ref _arrived) >= 2) { _both.TrySetResult(); }
            await WhenAny(_both.Task, Delay(Ms(100)));
        }

        public sealed class Lane(ReadBarrier barrier) : DbCommandInterceptor
        {
            public bool Armed { get; set; }

            public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
            {
                if (Armed && command.CommandText.Contains("FROM \"ChapterProgress\"", Ordinal))
                {
                    Armed = false;
                    await barrier.ArriveAsync();
                }
                return result;
            }
        }
    }

    private string UseFileDb()
    {
        _db.Dispose();
        var file = Combine(_root, "race.db");
        _db = new TestDb(file);
        using var db = _db.NewContext();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        return file;
    }

    private async Task<bool[]> RaceAsync(string file, int chapterId, InertKavitaPusher pusher, params Func<ReaderService, ReaderService.ChapterSlice, Task<bool>>[] saves)
    {
        var barrier = new ReadBarrier();
        var lanes = saves.Select(_ => new ReadBarrier.Lane(barrier)).ToList();
        var contexts = lanes.Select(lane =>
        {
            var scope = new DataScope();
            scope.SetUser(TestUser, allRootFolders: true);
            return new MakiDbContext(new DbContextOptionsBuilder<MakiDbContext>().UseSqlite($"Data Source={file};Pooling=False").AddInterceptors(lane).Options, scope);
        }).ToList();
        try
        {
            var readers = contexts.Select(c => Reader(pusher: pusher, scoped: c)).ToList();
            var slices = new List<ReaderService.ChapterSlice>();
            foreach (var reader in readers) { slices.Add((await reader.SliceAsync(chapterId, default))!); }
            lanes.ForEach(lane => lane.Armed = true);
            return await WhenAll(saves.Select((save, i) => Task.Run(() => save(readers[i], slices[i]))));
        }
        finally
        {
            contexts.ForEach(c => c.Dispose());
        }
    }

    [Fact]
    public async Task TwoFinishingSavesOfAnOpenOneShotCountItOnce()
    {
        var file = UseFileDb();
        var (reader, chapterId, slice) = await OneShotAsync("race-oneshot.cbz");
        await SaveAsync(reader, slice, 0, false, new(40, false), opId: "open");
        var pusher = InertKavitaPusher.For(_db.ScopeFactory());
        var won = await RaceAsync(file, chapterId, pusher, (r, s) => SaveAsync(r, s, 0, true, new(60, true), opId: "queued"), (r, s) => SaveAsync(r, s, 0, true, new(30, true), opId: "flush"));
        Single(won, w => w);
        var events = Events();
        Single(events, e => e.Type == StatsEventType.ChaptersRead);
        Equal(130, events.Where(e => e.Type == StatsEventType.ReadingTime).Sum(e => e.Value));
        var row = RowFor(chapterId);
        Equal((true, 130L, 130L), (row.Completed, row.ReadSeconds, row.ReportedSeconds));
        NotNull(row.CountedAt);
        Equal(["flush", "open", "queued"], row.RecentOpIds!.Split(' ').Order());
        Equal(1, ChaptersCompletedInSittings());
        Single(pusher.Pushes);
    }

    [Fact]
    public async Task TwoSavesFinishingAWatchedChapterReadItOnce()
    {
        var file = UseFileDb();
        var (_, chapters) = SeedFromCbz("race-watched.cbz", P2, [(1m, null)]);
        await Reader().MarkWatchedAsync([chapters[1m]], default);
        var pusher = InertKavitaPusher.For(_db.ScopeFactory());
        var won = await RaceAsync(file, chapters[1m], pusher, (r, s) => SaveAsync(r, s, 1, time: new(20, true), opId: "a"), (r, s) => SaveAsync(r, s, 1, true, new(10, true), opId: "b"));
        Single(won, w => w);
        var row = RowFor(chapters[1m]);
        Equal((true, false, 30L, 1), (row.Completed, row.Watched, row.ReadSeconds, ChaptersCompletedInSittings()));
        Single(pusher.Pushes);
    }

    [Fact]
    public async Task RacingSavesOfACompletedChapterRunNoCompletionEffects()
    {
        var file = UseFileDb();
        var (reader, chapterId, slice) = await OneShotAsync("race-done.cbz");
        await SaveAsync(reader, slice, 0, true);
        var before = Events().Count;
        var pusher = InertKavitaPusher.For(_db.ScopeFactory());
        var won = await RaceAsync(file, chapterId, pusher, (r, s) => SaveAsync(r, s, 0, true, opId: "a"), (r, s) => SaveAsync(r, s, 0, true, opId: "b"));
        All(won, False);
        Equal(before, Events().Count);
        Empty(pusher.Pushes);
    }

    [Fact]
    public async Task RacingRereadsOfAOneShotMarkedUnreadWinOnceAndCountNothingMore()
    {
        var file = UseFileDb();
        var (reader, chapterId, slice) = await OneShotAsync("race-reread.cbz");
        await SaveAsync(reader, slice, 0, true);
        await reader.ClearProgressAsync(chapterId, default);
        var pusher = InertKavitaPusher.For(_db.ScopeFactory());
        var won = await RaceAsync(file, chapterId, pusher, (r, s) => SaveAsync(r, s, 0, true, opId: "a"), (r, s) => SaveAsync(r, s, 0, true, opId: "b"));
        Single(won, w => w);
        Single(Events(), e => e.Type == StatsEventType.ChaptersRead);
        True(RowFor(chapterId).Completed);
        Single(pusher.Pushes);
    }

    [Fact]
    public async Task RacingCopiesOfOneOpIdAddTheirTimeOnce()
    {
        var file = UseFileDb();
        var (reader, _, chapters, slice) = await SeedOneAsync("race-replay.cbz", P3);
        await SaveAsync(reader, slice, 0, time: new(10, false), opId: "open");
        await RaceAsync(file, chapters[1m], InertKavitaPusher.For(_db.ScopeFactory()), (r, s) => SaveAsync(r, s, 1, time: new(60, true), opId: "q"), (r, s) => SaveAsync(r, s, 1, time: new(60, true), opId: "q"));
        var row = RowFor(chapters[1m]);
        Equal((70L, "open q", 70), (row.ReadSeconds, row.RecentOpIds, Events().Where(e => e.Type == StatsEventType.ReadingTime).Sum(e => e.Value)));
    }

    private int SeedSeriesAt()
    {
        var seriesId = _db.SeedSeries("Reader Series");
        _db.Do(db =>
        {
            var series = db.Series.Include(s => s.RootFolder).First(s => s.Id == seriesId);
            db.RootFolders.First(r => r.Id == series.RootFolderId).Path = _root;
            series.FolderName = "";
        });
        return seriesId;
    }

    private (int SeriesId, Dictionary<decimal, int> Chapters) SeedFromCbz(string cbzName, string[] entries, (decimal? Number, int? Volume)[] chapters)
    {
        var seriesId = SeedSeriesAt();
        var ids = LinkChapters(seriesId, WriteCbz(cbzName, entries), chapters);
        return (seriesId, ids.Where(r => r.Number is not null).ToDictionary(r => r.Number!.Value, r => r.Id));
    }

    private List<(decimal? Number, int Id)> LinkChapters(int seriesId, string cbzPath, (decimal? Number, int? Volume)[] chapters)
    {
        var file = _db.SeedFile(seriesId, GetFileName(cbzPath), new FileInfo(cbzPath).Length, "Test");
        List<(decimal? Number, int Id)> res = [];
        _db.Do(db =>
        {
            var rows = chapters.Select(c => new Chapter { SeriesId = seriesId, Number = c.Number, Volume = c.Volume, IsOneShot = c.Number is null, Language = "en", ChapterFileId = file.Id }).ToList();
            db.Chapters.AddRange(rows);
            db.SaveChanges();
            res = [.. rows.Select(r => (r.Number, r.Id))];
        });
        return res;
    }
}
