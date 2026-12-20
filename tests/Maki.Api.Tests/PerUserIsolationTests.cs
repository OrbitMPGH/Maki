namespace Maki.Api.Tests;
public sealed class PerUserIsolationTests : IDisposable {
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private ReadingProgressService ServiceFor(int userId) => new(_db.NewContext(userId), new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance);
    [Fact] public async Task TwoUsersReadingTheSameSeriesKeepSeparateMarks() {
        var alice = _db.SeedUser("alice"); var bob = _db.SeedUser("bob"); var seriesId = _db.SeedSeries(); await ServiceFor(alice).TrackNativeAsync(alice, seriesId, "Berserk", 40, 0, default);
        await ServiceFor(bob).TrackNativeAsync(bob, seriesId, "Berserk", 3, 0, default);
        using var db = _db.NewContext();
        var states = db.ReadingStates.OrderBy(r => r.Id).ToList(); Assert.Equal(2, states.Count); Assert.Equal(40, states.Single(r => r.UserId == alice).MaxChapter); Assert.Equal(3, states.Single(r => r.UserId == bob).MaxChapter);
    }
    [Fact] public void AScopedContextSeesOnlyItsOwnRows() {
        var alice = _db.SeedUser("alice"); var bob = _db.SeedUser("bob"); var seriesId = _db.SeedSeries(); var chapterId = SeedChapter(seriesId); SeedProgress(alice, seriesId, chapterId, pageIndex: 7);
        SeedProgress(bob, seriesId, chapterId, pageIndex: 2);
        using (var unrestricted = _db.NewContext()) { Assert.Equal(2, unrestricted.ChapterProgress.Count()); }
        using var asAlice = _db.NewContext(alice);
        var row = Assert.Single(asAlice.ChapterProgress.ToList()); Assert.Equal(7, row.PageIndex);
    }
    [Fact] public void RatingsAndReaderOverridesAreNotShared() {
        var alice = _db.SeedUser("alice"); var bob = _db.SeedUser("bob"); var seriesId = _db.SeedSeries();
        using (var db = _db.NewContext()) {
            db.UserSeriesStates.Add(new UserSeriesState { UserId = alice, SeriesId = seriesId, Rating = 10 });
            db.UserSeriesStates.Add(new UserSeriesState { UserId = bob, SeriesId = seriesId, Rating = 4 });
            db.SaveChanges();
        }
        using var asBob = _db.NewContext(bob);
        Assert.Equal(4, Assert.Single(asBob.UserSeriesStates.ToList()).Rating);
    }
    [Fact] public void AnInsertThatForgetsItsOwnerIsStampedFromTheScope() {
        var alice = _db.SeedUser("alice"); var seriesId = _db.SeedSeries();
        using (var asAlice = _db.NewContext(alice)) {
            asAlice.SavedFilters.Add(new SavedFilter { Name = "Ongoing", Spec = "{}" });
            asAlice.SaveChanges();
        }
        using var db = _db.NewContext();
        Assert.Equal(alice, Assert.Single(db.SavedFilters.ToList()).UserId); Assert.True(seriesId > 0);
    }
    [Fact] public void LibraryEventsStayVisibleToEveryoneAndReadEventsDoNot() {
        var alice = _db.SeedUser("alice"); var bob = _db.SeedUser("bob"); var seriesId = _db.SeedSeries();
        using (var db = _db.NewContext()) {
            db.StatsEvents.Add(new StatsEvent { Type = StatsEventType.ChapterDownloaded, Timestamp = DateTime.UtcNow, SeriesId = seriesId, SeriesTitle = "Berserk", });
            db.StatsEvents.Add(new StatsEvent { Type = StatsEventType.ChaptersRead, UserId = alice, Timestamp = DateTime.UtcNow, SeriesId = seriesId, SeriesTitle = "Berserk", });
            db.SaveChanges();
        }
        using var asBob = _db.NewContext(bob);
        var visible = asBob.StatsEvents.ToList(); Assert.Equal(StatsEventType.ChapterDownloaded, Assert.Single(visible).Type);
    }
    [Fact] public void ASeriesInAnUngrantedRootFolderIsInvisible() {
        var granted = _db.SeedUser("granted", MakiPermission.None, allRootFolders: false); var seriesId = _db.SeedSeries(); int rootFolderId;
        using (var db = _db.NewContext()) { rootFolderId = db.Series.Single(s => s.Id == seriesId).RootFolderId; }
        using (var asUser = _db.NewContext(granted, allRootFolders: false)) { Assert.Empty(asUser.Series.ToList()); }
        using (var db = _db.NewContext()) {
            db.UserRootFolders.Add(new UserRootFolder { UserId = granted, RootFolderId = rootFolderId });
            db.SaveChanges();
        }
        using (var asUser = _db.NewContext(granted, allRootFolders: false)) { Assert.Single(asUser.Series.ToList()); }
    }
    private int SeedChapter(int seriesId) {
        using var db = _db.NewContext();
        var chapter = new Chapter { SeriesId = seriesId, Number = 1, Language = "en" };
        db.Chapters.Add(chapter); db.SaveChanges(); return chapter.Id;
    }
    private void SeedProgress(int userId, int seriesId, int chapterId, int pageIndex) {
        using var db = _db.NewContext();
        db.ChapterProgress.Add(new ChapterProgress { UserId = userId, SeriesId = seriesId, ChapterId = chapterId, PageIndex = pageIndex, PageCount = 20, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, });
        db.SaveChanges();
    }
}
