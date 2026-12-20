using Maki.Core.Reading;
namespace Maki.Api.Tests;
public class ReadingProfileServiceTests : IDisposable {
    private readonly TestDb _db = new();
    private const int UserId = 1;
    [Fact] public async Task AManhwaPicksTheWebtoonProfileWithNothingConfigured() {
        var seriesId = _db.SeedSeries("Solo Leveling", configure: s => s.Type = SeriesTypes.Manhwa);
        await SeedDefaultProfilesAsync();
        var resolved = await Service().ResolveAsync(seriesId, default);
        Equal(ReaderPrefsSource.Profile, resolved.Source);
        Equal(ProfileNamed("Webtoon").Id, resolved.ProfileId);
        Equal(ReaderPrefsSpec.ModeVertical, resolved.Prefs.Mode);
        Equal(ReaderPrefsSpec.DirectionLtr, resolved.Prefs.Direction);
        Equal(ReaderPrefsSpec.FitOriginal, resolved.Prefs.Fit);
        Null(resolved.PinnedProfileId);
        Equal(resolved.ProfileId, resolved.AutoProfileId);
    }
    [Fact] public async Task ASeriesWithNoTypeYetFallsBackToTheGlobalDefaults() {
        var seriesId = _db.SeedSeries("Never Refreshed");
        await SeedDefaultProfilesAsync();
        _db.SetUserConfig(UserId, (SettingKeys.ReaderPrefs, ReaderPrefsSpec.Serialize(new ReaderPrefsSpec(Fit: ReaderPrefsSpec.FitWidth))));
        var resolved = await Service().ResolveAsync(seriesId, default);
        Equal(ReaderPrefsSource.Global, resolved.Source);
        Equal(ReaderPrefsSpec.FitWidth, resolved.Prefs.Fit);
        Null(resolved.AutoProfileId);
    }
    [Fact] public async Task APinnedProfileBeatsTheOneTheTypeWouldPick() {
        var seriesId = _db.SeedSeries("Vertical-ish", configure: s => s.Type = SeriesTypes.Manhwa);
        await SeedDefaultProfilesAsync();
        var manga = ProfileNamed("Manga");
        var webtoon = ProfileNamed("Webtoon");
        await using (var db = _db.NewContext(UserId)) {
            db.UserSeriesStates.Add(new UserSeriesState { UserId = UserId, SeriesId = seriesId, ReadingProfileId = manga.Id });
            await db.SaveChangesAsync();
        }
        var resolved = await Service().ResolveAsync(seriesId, default);
        Equal(manga.Id, resolved.ProfileId);
        Equal(manga.Id, resolved.PinnedProfileId);
        Equal(webtoon.Id, resolved.AutoProfileId);
    }
    [Fact] public async Task ASeriesOverrideBeatsEverything() {
        var seriesId = _db.SeedSeries("Odd One", configure: s => s.Type = SeriesTypes.Manhwa);
        await SeedDefaultProfilesAsync();
        await using (var db = _db.NewContext(UserId)) {
            db.UserSeriesStates.Add(new UserSeriesState { UserId = UserId, SeriesId = seriesId, ReaderPrefsJson = ReaderPrefsSpec.Serialize(new ReaderPrefsSpec(Mode: ReaderPrefsSpec.ModeDouble)), });
            await db.SaveChangesAsync();
        }
        var resolved = await Service().ResolveAsync(seriesId, default);
        Equal(ReaderPrefsSource.Series, resolved.Source);
        Equal(ReaderPrefsSpec.ModeDouble, resolved.Prefs.Mode);
        Null(resolved.ProfileId);
    }
    [Fact] public async Task AutoWebtoonDefaultsOnForGlobalAndOffForProfilesAndOverrides() {
        var untyped = _db.SeedSeries("Untyped");
        var manga = _db.SeedSeries("Typed", configure: s => s.Type = SeriesTypes.Manga);
        var overridden = _db.SeedSeries("Overridden");
        await SeedDefaultProfilesAsync();
        await using (var db = _db.NewContext(UserId)) {
            db.UserSeriesStates.Add(new UserSeriesState { UserId = UserId, SeriesId = overridden, ReaderPrefsJson = """{"mode":"paged"}""", });
            await db.SaveChangesAsync();
        }
        True((await Service().ResolveAsync(untyped, default)).Prefs.AutoWebtoon);
        False((await Service().ResolveAsync(manga, default)).Prefs.AutoWebtoon);
        False((await Service().ResolveAsync(overridden, default)).Prefs.AutoWebtoon);
    }
    [Fact] public async Task AProfileCanOptIntoAutoWebtoon() {
        var seriesId = _db.SeedSeries("Typed", configure: s => s.Type = SeriesTypes.Manga);
        await SeedDefaultProfilesAsync();
        await using (var db = _db.NewContext(UserId)) { var manga = db.ReadingProfiles.Single(p => p.Name == "Manga"); manga.PrefsJson = ReaderPrefsSpec.Serialize(new ReaderPrefsSpec(AutoWebtoon: true, SplitWide: "split")); await db.SaveChangesAsync(); }
        var resolved = await Service().ResolveAsync(seriesId, default);
        True(resolved.Prefs.AutoWebtoon);
        Equal("split", resolved.Prefs.SplitWide);
    }
    [Fact] public async Task ProfilesDoNotLeakBetweenUsers() {
        var other = _db.SeedUser("other");
        var seriesId = _db.SeedSeries("Shared", configure: s => s.Type = SeriesTypes.Manhwa);
        await SeedDefaultProfilesAsync();
        var mine = await Service().ResolveAsync(seriesId, default);
        var theirs = await Service(other).ResolveAsync(seriesId, default);
        Equal(ReaderPrefsSource.Profile, mine.Source);
        Equal(ReaderPrefsSource.Global, theirs.Source);
    }
    [Fact] public async Task DeletingAProfileUnpinsTheSeriesInsteadOfLosingItsRating() {
        var seriesId = _db.SeedSeries("Pinned", configure: s => s.Type = SeriesTypes.Manga);
        await SeedDefaultProfilesAsync();
        var webtoon = ProfileNamed("Webtoon");
        await using (var db = _db.NewContext(UserId)) {
            db.UserSeriesStates.Add(new UserSeriesState { UserId = UserId, SeriesId = seriesId, ReadingProfileId = webtoon.Id, Rating = 9 });
            await db.SaveChangesAsync();
        }
        await using (var db = _db.NewContext(UserId)) { db.ReadingProfiles.Remove(db.ReadingProfiles.Single(p => p.Id == webtoon.Id)); await db.SaveChangesAsync(); }
        await using var check = _db.NewContext(UserId);
        var state = check.UserSeriesStates.Single(s => s.SeriesId == seriesId);
        Null(state.ReadingProfileId);
        Equal(9, state.Rating);
    }
    [Fact] public async Task ASecondProfileClaimingTheSameTypeIsRefused() { await SeedDefaultProfilesAsync(); var clash = await Service().ConflictingClaimAsync([SeriesTypes.Manhua], null, default); NotNull(clash); Equal(SeriesTypes.Manhua, clash!.Value.Type); Equal("Webtoon", clash.Value.ProfileName); }
    [Fact] public async Task AProfileMayKeepItsOwnClaimWhenEdited() { await SeedDefaultProfilesAsync(); var webtoon = ProfileNamed("Webtoon"); var clash = await Service().ConflictingClaimAsync([SeriesTypes.Manhwa, SeriesTypes.Manhua], webtoon.Id, default); Null(clash); }
    private async Task SeedDefaultProfilesAsync() { await using var db = _db.NewContext(UserId); await ReadingProfileSeeder.SeedAsync(db, UserId, default); }
    private ReadingProfile ProfileNamed(string name) { return _db.Query(db => db.ReadingProfiles.Single(p => p.Name == name), UserId);}
    private ReadingProfileService Service(int userId = UserId) { var db = _db.NewContext(userId); return new ReadingProfileService(db, new UserSettingsService(db, new TestCurrentUser(userId))); }
    public void Dispose() => _db.Dispose();
}
