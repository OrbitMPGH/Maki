namespace Maki.Api.Tests;
public sealed class SettingsHomeRailsTests : IDisposable {
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private SettingsController Controller(int userId) {
        var db = _db.NewContext(userId);
        return new SettingsController(localizer: Loc, userLocales: LocaleRes, settings: null!, naming: null!, flareSolverr: null!, indexers: null!, torrentClients: null!, kavita: null!, sourceRegistry: null!, sourceAvailability: null!, mangaBakaDump: null!, embeddingModel: null!, embeddingStore: null!, embeddingStatus: null!,
            embeddingIndexer: null!, prebuiltIndex: null!, recoGraph: null!,
            recoGraphCache: null!, coReadInstaller: null!, coReadCache: null!, easeInstaller: null!, easeCache: null!, readerCohortInstaller: null!,
            readerCohortCache: null!, tasteVectorInstaller: null!, vectorIndexCache: null!,
            modelSwitcher: null!, db: db, updateCheck: null!, currentUser: new TestCurrentUser(userId),
            userSettings: new UserSettingsService(db, new TestCurrentUser(userId)),
            kavitaUser: null!, kavitaLive: null!, schedulerFactory: null!, scopeFactory: _db.ScopeFactory(),
            logger: NullLogger<SettingsController>.Instance);
    }
    private static SettingsController.UiSettings Body(IActionResult result) => IsType<SettingsController.UiSettings>(IsType<OkObjectResult>(result).Value);
    private int SeedHomeRail(int userId, string name = "My rail", int sortOrder = 0) => SeedRail(userId, SavedFilter.HomeRailScope, name, sortOrder);
    private int SeedDiscoverRail(int userId, string name = "My discover rail", int sortOrder = 0) => SeedRail(userId, SavedFilter.DiscoverRailScope, name, sortOrder);
    private int SeedRail(int userId, string scope, string name, int sortOrder) {
        using var db = _db.NewContext(userId);
        var rail = new SavedFilter { Name = name, Scope = scope, Spec = CustomRailSpec.Serialize(new CustomRailSpec(Source: CustomRailSources.Catalogue)), SortOrder = sortOrder, Created = DateTime.UtcNow, };
        db.SavedFilters.Add(rail);
        db.SaveChanges();
        return rail.Id;
    }
    [Fact] public async Task GetUi_does_not_leak_another_users_home_rail() { var alice = _db.SeedUser("alice"); var bob = _db.SeedUser("bob"); var railId = SeedHomeRail(bob); var ui = Body(await Controller(alice).GetUi(default)); DoesNotContain(ui.HomeLayout.Sections!, s => s.Key == HomeSections.RailKey(railId)); }
    [Fact] public async Task SetUi_keeps_the_callers_chosen_rail_order() {
        var alice = _db.SeedUser("alice");
        var first = SeedHomeRail(alice, "First", sortOrder: 0);
        var second = SeedHomeRail(alice, "Second", sortOrder: 1);
        var requested = new SettingsController.UiSettings("library", new HomeLayoutSpec(true, [new PageSection(HomeSections.RailKey(second)), new PageSection(HomeSections.RailKey(first)),]));
        var written = Body(await Controller(alice).SetUi(requested, default));
        var reread = Body(await Controller(alice).GetUi(default));
        Equal([HomeSections.RailKey(second), HomeSections.RailKey(first)], written.HomeLayout.Sections!.Take(2).Select(s => s.Key));
        Equal([HomeSections.RailKey(second), HomeSections.RailKey(first)], reread.HomeLayout.Sections!.Take(2).Select(s => s.Key));
    }
    [Fact] public async Task GetUi_returns_discover_layout_with_the_callers_discover_rails_before_trending() {
        var alice = _db.SeedUser("alice");
        var railId = SeedDiscoverRail(alice);
        var ui = Body(await Controller(alice).GetUi(default));
        var keys = ui.DiscoverLayout!.Sections!.Select(s => s.Key).ToList();
        var railAt = keys.IndexOf(HomeSections.RailKey(railId));
        True(railAt >= 0);
        True(railAt < keys.IndexOf(DiscoverSections.Trending));
    }
    [Fact] public async Task Home_and_discover_rails_do_not_cross_into_each_others_layout() {
        var alice = _db.SeedUser("alice");
        var homeRail = SeedHomeRail(alice);
        var discoverRail = SeedDiscoverRail(alice);
        var ui = Body(await Controller(alice).GetUi(default));
        Contains(ui.HomeLayout.Sections!, s => s.Key == HomeSections.RailKey(homeRail));
        DoesNotContain(ui.HomeLayout.Sections!, s => s.Key == HomeSections.RailKey(discoverRail));
        Contains(ui.DiscoverLayout!.Sections!, s => s.Key == HomeSections.RailKey(discoverRail));
        DoesNotContain(ui.DiscoverLayout!.Sections!, s => s.Key == HomeSections.RailKey(homeRail));
    }
    [Fact] public async Task SetUi_with_null_discover_layout_leaves_the_stored_discover_layout_untouched() {
        var alice = _db.SeedUser("alice");
        var requestedDiscover = new DiscoverLayoutSpec([new PageSection(DiscoverSections.Genres, Enabled: false)]);
        await Controller(alice).SetUi(new SettingsController.UiSettings("library", HomeLayoutSpec.Default, DiscoverLayout: requestedDiscover), default);
        var written = Body(await Controller(alice).SetUi(new SettingsController.UiSettings("library", HomeLayoutSpec.Default, DiscoverLayout: null), default));
        var reread = Body(await Controller(alice).GetUi(default));
        False(written.DiscoverLayout!.Sections!.Single(s => s.Key == DiscoverSections.Genres).Enabled);
        False(reread.DiscoverLayout!.Sections!.Single(s => s.Key == DiscoverSections.Genres).Enabled);
    }
    [Fact] public async Task SetUi_persists_hero_flags_and_options_and_folds_a_glance_section_into_continue() {
        var alice = _db.SeedUser("alice");
        var requested = new SettingsController.UiSettings("library", new HomeLayoutSpec(true, [new PageSection(HomeSections.ContinueReading, Hero: false, Options: new Dictionary<string, bool> { [HomeHeroOptions.NextUpBeside] = true }), new PageSection(HomeSections.Glance, Enabled: false, Panels: [new PagePanel(HomeGlancePanels.ToRead), new PagePanel(HomeGlancePanels.Progress, Enabled: false),
                new PagePanel(HomeGlancePanels.Stats),
            ]),
        ]));
        await Controller(alice).SetUi(requested, default);
        var reread = Body(await Controller(alice).GetUi(default));
        var cont = reread.HomeLayout.Sections!.Single(s => s.Key == HomeSections.ContinueReading);
        False(cont.Hero);
        True(cont.Options![HomeHeroOptions.NextUpBeside]);
        False(cont.Options[HomeHeroOptions.Glance]);
        DoesNotContain(reread.HomeLayout.Sections!, s => s.Key == HomeSections.Glance);
        All(reread.HomeLayout.Sections!, s => Null(s.Panels));
    }
    [Fact] public async Task GetUi_migrates_a_stored_legacy_home_blob_into_continues_glance_switch() {
        var alice = _db.SeedUser("alice");
        _db.SetUserConfig(alice, (SettingKeys.UiHomeSections, """{"enabled":true,"sections":[{"key":"stats","enabled":true},{"key":"continue","enabled":true}]}"""));
        var ui = Body(await Controller(alice).GetUi(default));
        var keys = ui.HomeLayout.Sections!.Select(s => s.Key).ToList();
        DoesNotContain("stats", keys);
        DoesNotContain(HomeSections.Glance, keys);
        var cont = ui.HomeLayout.Sections!.Single(s => s.Key == HomeSections.ContinueReading);
        True(cont.Options![HomeHeroOptions.Glance]);
        Null(cont.Panels);
    }
    [Fact] public async Task GetUi_folds_a_stored_jump_back_in_section_into_continue() {
        var alice = _db.SeedUser("alice");
        _db.SetUserConfig(alice, (SettingKeys.UiHomeSections, """{"enabled":true,"sections":[{"key":"continue","enabled":false},{"key":"recent","enabled":true},{"key":"jumpback","enabled":true,"hero":true}]}"""));
        var ui = Body(await Controller(alice).GetUi(default));
        var keys = ui.HomeLayout.Sections!.Select(s => s.Key).ToList();
        DoesNotContain(HomeSections.JumpBackIn, keys);
        Equal([HomeSections.RecentlyAdded, HomeSections.ContinueReading], keys.Take(2));
        var cont = ui.HomeLayout.Sections!.Single(s => s.Key == HomeSections.ContinueReading);
        True(cont.Enabled);
        True(cont.Hero);
    }
}
