namespace Maki.Api.Tests;
public sealed class SeriesIdentityTests : IDisposable {
    private const int TestUser = 1;
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private SeriesIdentityService Identity() => new(_db.NewContext(), NullLogger<SeriesIdentityService>.Instance);
    private ActivityStatsService Activity() => new(_db.NewContext(), new FakeAppSettings(), new NoStoredTimeZones(), new TestCurrentUser(1));
    private sealed class NoStoredTimeZones : IUserSettingsStore { public Task<string?> GetAsync(int userId, string key, CancellationToken ct = default) => Task.FromResult<string?>(null); public Task SetAsync(int userId, string key, string? value, CancellationToken ct = default) => CompletedTask; }
    private static readonly DateOnly Y26Start = new(2026, 1, 1);
    private static readonly DateOnly Y26End = new(2026, 12, 31);
    private void AddEvent(StatsEventType type, DateTime utc, string key, string title, int value = 1, int? seriesId = null, int? userId = null) {
        using var db = _db.NewContext();
        db.StatsEvents.Add(new StatsEvent { Type = type, Timestamp = utc, UserId = userId, SeriesId = seriesId, SeriesKey = key, SeriesTitle = title, Value = value });
        db.SaveChanges();
    }
    [Fact] public void ProviderIdBeatsTitleSoARenameDoesNotSplitAHistory() {
        var before = new Series { Title = "Old Name", MangaBakaId = 42 };
        var after = new Series { Title = "Completely Different", MangaBakaId = 42 };
        Equal(SeriesIdentity.For(before), SeriesIdentity.For(after));
        Equal("mb:42", SeriesIdentity.For(after));
    }
    [Fact] public void ProviderIdsFallThroughInPriorityOrder() {
        Equal("md:abc", SeriesIdentity.For(new Series { Title = "T", MangaDexUuid = "abc" }));
        Equal("al:7", SeriesIdentity.For(new Series { Title = "T", AniListId = 7 }));
        Equal("mal:9", SeriesIdentity.For(new Series { Title = "T", MalId = 9 }));
        Equal("t:t", SeriesIdentity.For(new Series { Title = "T" }));
    }
    [Fact] public void TitleKeyIgnoresCasePunctuationAccentsAndSpacing() { Equal(SeriesIdentity.ForTitle("Naruto: The Seventh Hokage"), SeriesIdentity.ForTitle("naruto - the  seventh hokage!")); Equal(SeriesIdentity.ForTitle("Pokemon"), SeriesIdentity.ForTitle("Pokémon")); }
    [Fact] public void DifferentTitlesStayApart() { NotEqual(SeriesIdentity.ForTitle("Naruto"), SeriesIdentity.ForTitle("Naruto: The Seventh Hokage")); }
    [Fact] public async Task ReAddedSeriesAdoptsTheOrphanedHalfOfItsHistory() {
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 3, 1), "mb:42", "Naruto", 40, seriesId: null, userId: TestUser);
        AddEvent(StatsEventType.ReadingTime, Utc(2026, 3, 1), "mb:42", "Naruto", 1_800, seriesId: null, userId: TestUser);
        var readded = _db.SeedSeries("Naruto", configure: s => { s.MangaBakaId = 42; s.CoverPath = "covers/naruto.jpg"; });
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 6, 1), "mb:42", "Naruto", 5, seriesId: readded, userId: TestUser);
        using (var db = _db.NewContext()) { await Identity().AdoptOrphansAsync(db.Series.Single(s => s.Id == readded), default); }
        var stats = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, default);
        var read = Single(stats.TopRead);
        Equal(45, read.Count);
        Equal(readded, read.SeriesId);
        NotNull(read.CoverUrl);
        var time = Single(stats.TopByTime);
        Equal(1_800, time.Seconds);
        Equal(readded, time.SeriesId);
    }
    [Fact] public async Task AdoptionMatchesOnTitleWhenTheOrphanHasNoProviderId() {
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 3, 1), SeriesIdentity.ForTitle("Naruto: The Seventh Hokage"), "Naruto: The Seventh Hokage", 12, userId: TestUser);
        var readded = _db.SeedSeries("naruto  the seventh hokage", configure: s => s.MangaBakaId = 42);
        using (var db = _db.NewContext()) { await Identity().AdoptOrphansAsync(db.Series.Single(s => s.Id == readded), default); }
        using var check = _db.NewContext();
        All(check.StatsEvents.ToList(), e => Equal(readded, e.SeriesId));
        All(check.StatsEvents.ToList(), e => Equal("mb:42", e.SeriesKey));
    }
    [Fact] public async Task AdoptedOrphanMergesIntoOneStatsEntryDespiteDifferentKeys() {
        AddEvent(StatsEventType.ReadingTime, Utc(2026, 3, 1), SeriesIdentity.ForTitle("Naruto"), "Naruto", 1_200, userId: TestUser);
        var readded = _db.SeedSeries("Naruto", configure: s => s.MangaBakaId = 42);
        AddEvent(StatsEventType.ReadingTime, Utc(2026, 6, 1), "mb:42", "Naruto", 600, seriesId: readded, userId: TestUser);
        using (var db = _db.NewContext()) { await Identity().AdoptOrphansAsync(db.Series.Single(s => s.Id == readded), default); }
        var stats = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, default);
        var time = Single(stats.TopByTime);
        Equal(1_800, time.Seconds);
        Equal(readded, time.SeriesId);
    }
    [Fact] public async Task AdoptionNeverTouchesADifferentSeries() {
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 3, 1), "mb:99", "Bleach", 10, userId: TestUser);
        var naruto = _db.SeedSeries("Naruto", configure: s => s.MangaBakaId = 42);
        using (var db = _db.NewContext()) { await Identity().AdoptOrphansAsync(db.Series.Single(s => s.Id == naruto), default); }
        using var check = _db.NewContext();
        Null(check.StatsEvents.Single().SeriesId);
    }
    [Fact] public async Task AdoptionLeavesAlreadyLinkedEventsAlone() {
        var other = _db.SeedSeries("Other", configure: s => s.MangaBakaId = 42);
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 3, 1), "mb:42", "Other", 10, seriesId: other, userId: TestUser);
        var readded = _db.SeedSeries("Readded", configure: s => s.MangaBakaId = 42);
        using (var db = _db.NewContext()) { await Identity().AdoptOrphansAsync(db.Series.Single(s => s.Id == readded), default); }
        using var check = _db.NewContext();
        Equal(other, check.StatsEvents.Single().SeriesId);
    }
    [Fact] public async Task TombstonedReadingMarkIsAdoptedSoProgressDoesNotRestart() {
        _db.Do(db =>
{
db.ReadingStates.Add(new ReadingState { UserId = TestUser, Title = "Naruto", MaxChapter = 200, MaxVolume = 20, Finished = true, LastProgressAt = Utc(2026, 3, 1), UpdatedAt = Utc(2026, 3, 1) });
});
        var readded = _db.SeedSeries("Naruto", configure: s => s.MangaBakaId = 42);
        using (var db = _db.NewContext()) { await Identity().AdoptOrphansAsync(db.Series.Single(s => s.Id == readded), default); }
        using var check = _db.NewContext();
        var state = Single(check.ReadingStates.ToList());
        Equal(readded, state.SeriesId);
        Equal(200, state.MaxChapter);
        True(state.Finished);
    }
    [Fact] public async Task TombstoneMergesIntoALiveRowTakingTheFurtherMark() {
        var readded = _db.SeedSeries("Naruto", configure: s => s.MangaBakaId = 42);
        _db.Do(db =>
{
db.ReadingStates.AddRange(new ReadingState { UserId = TestUser, Title = "Naruto", MaxChapter = 200, LastProgressAt = Utc(2026, 3, 1) }, new ReadingState { UserId = TestUser, SeriesId = readded, KavitaSeriesId = 7, Title = "Naruto", MaxChapter = 3, LastProgressAt = Utc(2026, 6, 1) });
});
        using (var db = _db.NewContext()) { await Identity().AdoptOrphansAsync(db.Series.Single(s => s.Id == readded), default); }
        using var check = _db.NewContext();
        var state = Single(check.ReadingStates.ToList());
        Equal(200, state.MaxChapter);
        Equal(7, state.KavitaSeriesId);
        Equal(Utc(2026, 6, 1), state.LastProgressAt);
    }
    [Fact] public async Task OneUsersTombstoneIsNeverAdoptedIntoAnother() {
        var otherUser = _db.SeedUser("other");
        var readded = _db.SeedSeries("Naruto", configure: s => s.MangaBakaId = 42);
        _db.Do(db =>
{
db.ReadingStates.AddRange(new ReadingState { UserId = TestUser, Title = "Naruto", MaxChapter = 200, LastProgressAt = Utc(2026, 3, 1) }, new ReadingState { UserId = otherUser, Title = "Naruto", MaxChapter = 5, LastProgressAt = Utc(2026, 3, 1) });
});
        using (var db = _db.NewContext()) { await Identity().AdoptOrphansAsync(db.Series.Single(s => s.Id == readded), default); }
        using var check = _db.NewContext();
        var states = check.ReadingStates.IgnoreQueryFilters().ToList();
        Equal(2, states.Count);
        Equal(200, states.Single(s => s.UserId == TestUser).MaxChapter);
        Equal(5, states.Single(s => s.UserId == otherUser).MaxChapter);
    }
    [Fact] public async Task RepairKeysUnkeyedRowsAndAdoptsThemIntoTheLiveSeries() {
        var live = _db.SeedSeries("Naruto", configure: s => s.MangaBakaId = 42);
        _db.Do(db =>
{
db.StatsEvents.AddRange(new StatsEvent { Type = StatsEventType.ChaptersRead, UserId = TestUser, Timestamp = Utc(2026, 3, 1), SeriesTitle = "Naruto", Value = 40 }, new StatsEvent { Type = StatsEventType.ChaptersRead, UserId = TestUser, Timestamp = Utc(2026, 6, 1), SeriesId = live, SeriesTitle = "Naruto", Value = 5
                });
});
        await new SeriesIdentityRepairService(_db.NewContext(), Identity(), NullLogger<SeriesIdentityRepairService>.Instance).RunOnceAsync();
        using var check = _db.NewContext();
        var rows = check.StatsEvents.ToList();
        All(rows, e => NotNull(e.SeriesKey));
        All(rows, e => Equal(live, e.SeriesId));
        Contains(rows, e => e.SeriesKey == "mb:42");
    }
    [Fact] public async Task RepairRunsOnlyOnce() {
        var repair = new SeriesIdentityRepairService(_db.NewContext(), Identity(), NullLogger<SeriesIdentityRepairService>.Instance);
        await repair.RunOnceAsync();
        _db.Do(db =>
{
db.StatsEvents.Add(new StatsEvent { Type = StatsEventType.ChaptersRead, Timestamp = Utc(2026, 3, 1), SeriesTitle = "Later", Value = 1 });
});
        await new SeriesIdentityRepairService(_db.NewContext(), Identity(), NullLogger<SeriesIdentityRepairService>.Instance).RunOnceAsync();
        using var check = _db.NewContext();
        Null(check.StatsEvents.Single().SeriesKey);
    }
    [Fact] public async Task RepairRealignsKeysLeftMismatchedByThePreFixAdoption() {
        var live = _db.SeedSeries("Naruto", configure: s => s.MangaBakaId = 42);
        _db.Do(db =>
{
db.AppConfig.Add(new AppConfigEntry { Key = SeriesIdentityRepairService.MarkerKey, Value = DateTime.UtcNow.ToString("O") });
            db.StatsEvents.AddRange(new StatsEvent { Type = StatsEventType.ReadingTime, UserId = TestUser, Timestamp = Utc(2026, 3, 1), SeriesId = live, SeriesTitle = "Naruto", SeriesKey = SeriesIdentity.ForTitle("Naruto"), Value = 1_200 }, new StatsEvent { Type = StatsEventType.ReadingTime, UserId = TestUser,
                    Timestamp = Utc(2026, 6, 1),
                    SeriesId = live, SeriesTitle = "Naruto", SeriesKey = "mb:42", Value = 600
                });
});
        await new SeriesIdentityRepairService(_db.NewContext(), Identity(), NullLogger<SeriesIdentityRepairService>.Instance).RunOnceAsync();
        using var check = _db.NewContext();
        All(check.StatsEvents.ToList(), e => Equal("mb:42", e.SeriesKey));
        var stats = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, default);
        var time = Single(stats.TopByTime);
        Equal(1_800, time.Seconds);
    }
}
