namespace Maki.Api.Tests;
public sealed class ReadingProgressServiceTests : IDisposable {
    private const int TestUser = 1;
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private ReadingProgressService NewService() => new(_db.NewContext(), new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance);
    private List<StatsEvent> Events() => _db.NewContext().StatsEvents.OrderBy(e => e.Id).ToList();
    private List<ReadingState> States() => _db.NewContext().ReadingStates.OrderBy(r => r.Id).ToList();
    private void SeedChapters(int seriesId, params decimal[] numbers) {
        using var db = _db.NewContext();
        foreach (var number in numbers) {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = number, Language = "en" });
        }
        db.SaveChanges();
    }
    private void SeedState(int? kavitaSeriesId, int? seriesId, double maxChapter, double maxVolume = 0) {
        using var db = _db.NewContext();
        db.ReadingStates.Add(new ReadingState { UserId = 1, KavitaSeriesId = kavitaSeriesId, SeriesId = seriesId, Title = "Seeded", MaxChapter = maxChapter, MaxVolume = maxVolume, LastProgressAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), UpdatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        db.SaveChanges();
    }
    [Fact] public async Task AFirstKavitaSightingIsASilentBaseline() { var seriesId = _db.SeedSeries(); await NewService().TrackKavitaAsync(TestUser, 42, "Berserk", seriesId, 120, 12, default); Assert.Empty(Events()); var state = Assert.Single(States()); Assert.Equal(120, state.MaxChapter); Assert.Equal(42, state.KavitaSeriesId); }
    [Fact] public async Task ASubsequentKavitaAdvanceEmitsTheDelta() {
        var seriesId = _db.SeedSeries(); var service = NewService(); await service.TrackKavitaAsync(TestUser, 42, "Berserk", seriesId, 120, 12, default);
        await NewService().TrackKavitaAsync(TestUser, 42, "Berserk", seriesId, 123, 12, default); var read = Assert.Single(Events()); Assert.Equal(StatsEventType.ChaptersRead, read.Type); Assert.Equal(3, read.Value);
    }
    [Fact] public async Task BackwardsMovementIsIgnored() { var seriesId = _db.SeedSeries(); SeedState(42, seriesId, maxChapter: 120); await NewService().TrackKavitaAsync(TestUser, 42, "Berserk", seriesId, 100, 0, default); Assert.Empty(Events()); Assert.Equal(120, Assert.Single(States()).MaxChapter); }
    [Fact] public async Task RereportingTheSameProgressYieldsNoDelta() { var seriesId = _db.SeedSeries(); SeedState(42, seriesId, maxChapter: 120); await NewService().TrackKavitaAsync(TestUser, 42, "Berserk", seriesId, 120, 0, default); Assert.Empty(Events()); }
    [Fact] public async Task DeltasAreCountedOnWholeChapters() { var seriesId = _db.SeedSeries(); SeedState(42, seriesId, maxChapter: 10); await NewService().TrackKavitaAsync(TestUser, 42, "Berserk", seriesId, 10.5, 0, default); Assert.Empty(Events()); Assert.Equal(10.5, Assert.Single(States()).MaxChapter); }
    [Fact] public async Task AFirstKavitaSightingAdoptsTheNativeRowInsteadOfInsertingASecond() {
        var seriesId = _db.SeedSeries(); await NewService().TrackNativeAsync(TestUser, seriesId, "Berserk", 5, 0, default); await NewService().TrackKavitaAsync(TestUser, 42, "Berserk", seriesId, 3, 0, default);
        var state = Assert.Single(States()); Assert.Equal(42, state.KavitaSeriesId); Assert.Equal(seriesId, state.SeriesId);
    }
    [Fact] public async Task AdoptionTakesTheFurthestOfBothMarks() { var seriesId = _db.SeedSeries(); SeedState(null, seriesId, maxChapter: 5, maxVolume: 1); await NewService().TrackKavitaAsync(TestUser, 42, "Berserk", seriesId, 3, 0, default); var state = Assert.Single(States()); Assert.Equal(5, state.MaxChapter); Assert.Equal(1, state.MaxVolume); }
    [Fact] public async Task AdoptionEmitsNothing() { var seriesId = _db.SeedSeries(); SeedState(null, seriesId, maxChapter: 5); await NewService().TrackKavitaAsync(TestUser, 42, "Berserk", seriesId, 20, 0, default); Assert.Empty(Events()); Assert.Equal(20, Assert.Single(States()).MaxChapter); }
    [Fact] public async Task AdoptionReturnsTheMergedMarksNotKavitasRawNumbers() { var seriesId = _db.SeedSeries(); SeedState(null, seriesId, maxChapter: 5, maxVolume: 2); var marks = await NewService().TrackKavitaAsync(TestUser, 42, "Berserk", seriesId, 3, 1, default); Assert.Equal(5, marks.MaxChapter); Assert.Equal(2, marks.MaxVolume); }
    [Fact] public async Task AnOngoingKavitaTickAlsoReturnsMergedMarks() { var seriesId = _db.SeedSeries(); SeedState(42, seriesId, maxChapter: 10); var marks = await NewService().TrackKavitaAsync(TestUser, 42, "Berserk", seriesId, 4, 0, default); Assert.Equal(10, marks.MaxChapter); }
    [Fact] public async Task AFirstNativeReadEmitsImmediately() { var seriesId = _db.SeedSeries(); await NewService().TrackNativeAsync(TestUser, seriesId, "Berserk", 1, 0, default); var read = Assert.Single(Events()); Assert.Equal(StatsEventType.ChaptersRead, read.Type); Assert.Equal(1, read.Value); }
    [Fact] public async Task NativeReadPicksTheFurthestRowWhenASeriesHasSeveral() {
        var seriesId = _db.SeedSeries(); SeedState(101, seriesId, maxChapter: 3); SeedState(102, seriesId, maxChapter: 9); await NewService().TrackNativeAsync(TestUser, seriesId, "Berserk", 10, 0, default);
        var read = Assert.Single(Events()); Assert.Equal(1, read.Value); var advanced = States().Single(r => r.KavitaSeriesId == 102); Assert.Equal(10, advanced.MaxChapter);
        Assert.Equal(3, States().Single(r => r.KavitaSeriesId == 101).MaxChapter);
    }
    [Fact] public async Task ImportAdvancesTheMarkWithoutEmitting() { var seriesId = _db.SeedSeries(); await NewService().ImportSilentAsync(TestUser, seriesId, null, "Berserk", 300, 30, default); Assert.Empty(Events()); Assert.Equal(300, Assert.Single(States()).MaxChapter); }
    [Fact] public async Task AReadAfterAnImportEmitsOnlyItsOwnDelta() { var seriesId = _db.SeedSeries(); await NewService().ImportSilentAsync(TestUser, seriesId, null, "Berserk", 300, 0, default); await NewService().TrackNativeAsync(TestUser, seriesId, "Berserk", 301, 0, default); var read = Assert.Single(Events()); Assert.Equal(1, read.Value); }
    [Fact] public async Task ImportDoesNotTouchLastProgressAt() { var seriesId = _db.SeedSeries(); SeedState(null, seriesId, maxChapter: 5); var before = States().Single().LastProgressAt; await NewService().ImportSilentAsync(TestUser, seriesId, null, "Berserk", 300, 0, default); Assert.Equal(before, States().Single().LastProgressAt); }
    [Fact] public async Task ImportNeverLowersTheMark() { var seriesId = _db.SeedSeries(); SeedState(null, seriesId, maxChapter: 300); await NewService().ImportSilentAsync(TestUser, seriesId, null, "Berserk", 10, 0, default); Assert.Equal(300, Assert.Single(States()).MaxChapter); }
    [Fact] public async Task AnUnnumberedReadEmitsAnEventButNoMark() { var seriesId = _db.SeedSeries(); await NewService().RecordUnnumberedReadAsync(TestUser, seriesId, "A One-Shot", default); var read = Assert.Single(Events()); Assert.Equal(StatsEventType.ChaptersRead, read.Type); Assert.Equal(1, read.Value); Assert.Empty(States()); }
    [Fact] public async Task AnUnnumberedReadLeavesAnExistingMarkAlone() { var seriesId = _db.SeedSeries(); SeedState(42, seriesId, maxChapter: 7); await NewService().RecordUnnumberedReadAsync(TestUser, seriesId, "A One-Shot", default); Assert.Equal(7, Assert.Single(States()).MaxChapter); Assert.Equal(42, Assert.Single(Events()).KavitaSeriesId); }
    [Fact]
    public async Task AVolumeOnlySeriesCountsVolumes() { var seriesId = _db.SeedSeries(); SeedState(42, seriesId, maxChapter: 0, maxVolume: 1); await NewService().TrackKavitaAsync(TestUser, 42, "Volume Only", seriesId, 0, 3, default); var read = Assert.Single(Events()); Assert.Equal(StatsEventType.VolumesRead, read.Type); Assert.Equal(2, read.Value); }
    [Fact] public async Task ASeriesWithChapterNumbersDoesNotAlsoCountVolumes() {
        var seriesId = _db.SeedSeries(); SeedState(42, seriesId, maxChapter: 10, maxVolume: 1); await NewService().TrackKavitaAsync(TestUser, 42, "Berserk", seriesId, 20, 2, default); var read = Assert.Single(Events());
        Assert.Equal(StatsEventType.ChaptersRead, read.Type); Assert.Equal(10, read.Value);
    }
    [Fact] public async Task ReachingTheEndOfACompletedSeriesEmitsSeriesFinishedOnce() {
        var seriesId = _db.SeedSeries(configure: s => s.Status = SeriesStatus.Completed); SeedChapters(seriesId, 1, 5, 10); SeedState(42, seriesId, maxChapter: 5);
        await NewService().TrackKavitaAsync(TestUser, 42, "Berserk", seriesId, 10, 0, default); await NewService().TrackKavitaAsync(TestUser, 42, "Berserk", seriesId, 10, 0, default);
        Assert.Single(Events(), e => e.Type == StatsEventType.SeriesFinished); Assert.True(States().Single().Finished);
    }
    private Dictionary<decimal, int> SeedFinished(int seriesId, int userId, params decimal[] numbers) {
        using var db = _db.NewContext();
        var chapters = numbers.Select(n => new Chapter { SeriesId = seriesId, Number = n, Language = "en" }).ToList();
        db.Chapters.AddRange(chapters); db.SaveChanges();
        db.ChapterProgress.AddRange(chapters.Select(c => new ChapterProgress { UserId = userId, SeriesId = seriesId, ChapterId = c.Id, PageIndex = 9, PageCount = 10, Completed = true, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow }));
        db.SaveChanges(); return chapters.ToDictionary(c => c.Number!.Value, c => c.Id);
    }
    private async Task RemoveChaptersAsync(int seriesId, params int[] chapterIds) {
        var service = NewService(); var finished = await service.FinishedAmongAsync(chapterIds, default);
        await using (var db = _db.NewContext()) { await db.Chapters.Where(c => chapterIds.Contains(c.Id)).ExecuteDeleteAsync(); }
        await service.WithdrawMarksAsync(seriesId, finished, default);
    }
    [Fact] public async Task RemovingAFinishedChapterAheadOfTheRestMovesTheMarkBack() { var seriesId = _db.SeedSeries(); var ids = SeedFinished(seriesId, TestUser, 118, 119, 123); SeedState(null, seriesId, maxChapter: 123); await RemoveChaptersAsync(seriesId, ids[123]); Assert.Equal(119, States().Single().MaxChapter); }
    [Fact] public async Task AMarkAboveTheRemovedChaptersStays() { var seriesId = _db.SeedSeries(); var ids = SeedFinished(seriesId, TestUser, 118, 119, 123); SeedState(null, seriesId, maxChapter: 130); await RemoveChaptersAsync(seriesId, ids[123]); Assert.Equal(130, States().Single().MaxChapter); }
    [Fact] public async Task RemovingAChapterBelowTheMarkChangesNothing() { var seriesId = _db.SeedSeries(); var ids = SeedFinished(seriesId, TestUser, 118, 119, 120); SeedState(null, seriesId, maxChapter: 120); await RemoveChaptersAsync(seriesId, ids[118]); Assert.Equal(120, States().Single().MaxChapter); }
    [Fact] public async Task RemovingTheOnlyFinishedChapterResetsTheMark() { var seriesId = _db.SeedSeries(); var ids = SeedFinished(seriesId, TestUser, 5); SeedState(null, seriesId, maxChapter: 5); await RemoveChaptersAsync(seriesId, ids[5]); Assert.Equal(0, States().Single().MaxChapter); }
    [Fact] public async Task OnlyReadersOfTheRemovedChapterLoseTheirMark() {
        var seriesId = _db.SeedSeries(); var other = _db.SeedUser("other"); var ids = SeedFinished(seriesId, TestUser, 119, 123); SeedState(null, seriesId, maxChapter: 123);
        using (var db = _db.NewContext()) {
            db.ReadingStates.Add(new ReadingState { UserId = other, SeriesId = seriesId, Title = "Seeded", MaxChapter = 123, LastProgressAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            db.SaveChanges();
        }
        await RemoveChaptersAsync(seriesId, ids[123]); var marks = _db.NewContext().ReadingStates.IgnoreQueryFilters().ToDictionary(r => r.UserId, r => r.MaxChapter); Assert.Equal(119, marks[TestUser]); Assert.Equal(123, marks[other]);
    }
}
