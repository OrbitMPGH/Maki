namespace Maki.Api.Tests;
public sealed class TitleLanguageTests : IDisposable {
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private static Series Berserk() => new() { Id = 1, Title = "Berserk", SortTitle = "berserk", OriginalTitle = "ベルセルク", AltTitles = [new LocalizedTitle("Kentaro Miura's Berserk", null), new LocalizedTitle("Berserk: La Edición Definitiva", "es"), new LocalizedTitle("Kenrou Densetsu Berserk", "ja-latn"),], FolderName = "Berserk (1989)", };
    [Theory] [InlineData(null, "Berserk")]
    [InlineData("es", "Berserk: La Edición Definitiva")]
    [InlineData("fr,en", "Berserk")]
    [InlineData("native", "ベルセルク")]
    [InlineData("ja", "Berserk")]
    [InlineData("ja-latn", "Kenrou Densetsu Berserk")]
    public void Display_title_follows_the_preference(string? preference, string expected) { var dto = SeriesDto.FromEntity(Berserk(), titleLanguage: preference); Assert.Equal(expected, dto.DisplayTitle); }
    [Fact] public void The_canonical_title_and_sort_key_are_untouched_by_a_preference() { var dto = SeriesDto.FromEntity(Berserk(), titleLanguage: "es"); Assert.Equal("Berserk: La Edición Definitiva", dto.DisplayTitle); Assert.Equal("Berserk", dto.Title); Assert.Equal("berserk", dto.SortTitle); Assert.Equal("Berserk (1989)", dto.FolderName); }
    private SettingsController Controller(int userId) {
        var db = _db.NewContext();
        return new SettingsController(localizer: new TestLocalizer(), userLocales: new TestUserLocaleResolver(), settings: null!, naming: null!, flareSolverr: null!, indexers: null!, torrentClients: null!, kavita: null!, sourceRegistry: null!, sourceAvailability: null!, mangaBakaDump: null!, embeddingModel: null!, embeddingStore: null!, embeddingStatus: null!,
            embeddingIndexer: null!, prebuiltIndex: null!, recoGraph: null!,
            recoGraphCache: null!, coReadInstaller: null!, coReadCache: null!, easeInstaller: null!, easeCache: null!, readerCohortInstaller: null!,
            readerCohortCache: null!, tasteVectorInstaller: null!, vectorIndexCache: null!,
            modelSwitcher: null!, db: db, updateCheck: null!, currentUser: new TestCurrentUser(userId),
            userSettings: new UserSettingsService(db, new TestCurrentUser(userId)),
            kavitaUser: null!, kavitaLive: null!, schedulerFactory: null!, scopeFactory: _db.ScopeFactory(),
            logger: NullLogger<SettingsController>.Instance);
    }
    private static SettingsController.UiSettings Body(IActionResult result) => Assert.IsType<SettingsController.UiSettings>(Assert.IsType<OkObjectResult>(result).Value);
    [Fact] public async Task The_preference_round_trips_through_the_ui_settings_endpoint() {
        var alice = _db.SeedUser("alice"); var written = Body(await Controller(alice).SetUi(new SettingsController.UiSettings("library", HomeLayoutSpec.Default, null, " JA , en "), CancellationToken.None));
        Assert.Equal("ja,en", written.TitleLanguage); Assert.Equal("ja,en", Body(await Controller(alice).GetUi(CancellationToken.None)).TitleLanguage);
    }
    [Fact] public async Task Clearing_the_preference_deletes_the_row_rather_than_storing_a_default() {
        var alice = _db.SeedUser("alice"); await Controller(alice).SetUi(new SettingsController.UiSettings("library", HomeLayoutSpec.Default, null, "ja"), CancellationToken.None);
        await Controller(alice).SetUi(new SettingsController.UiSettings("library", HomeLayoutSpec.Default, null, ""), CancellationToken.None);
        using var db = _db.NewContext();
        Assert.DoesNotContain(db.UserSettings.ToList(), row => row.Key == SettingKeys.UiTitleLanguage);
    }
    [Fact]
    public async Task One_users_preference_is_not_another_users() { var alice = _db.SeedUser("alice"); var bob = _db.SeedUser("bob"); await Controller(alice).SetUi(new SettingsController.UiSettings("library", HomeLayoutSpec.Default, null, "ja"), CancellationToken.None); Assert.Null(Body(await Controller(bob).GetUi(CancellationToken.None)).TitleLanguage); }
}
