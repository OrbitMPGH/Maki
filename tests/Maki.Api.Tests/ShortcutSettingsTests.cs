namespace Maki.Api.Tests;
public sealed class ShortcutSettingsTests : IDisposable {
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private SettingsController Settings(int userId) {
        var db = _db.NewContext(userId);
        return new SettingsController(localizer: Loc, userLocales: LocaleRes, settings: null!, naming: null!, flareSolverr: null!, indexers: null!, torrentClients: null!, kavita: null!, sourceRegistry: null!, sourceAvailability: null!, mangaBakaDump: null!, embeddingModel: null!, embeddingStore: null!, embeddingStatus: null!,
            embeddingIndexer: null!, prebuiltIndex: null!, recoGraph: null!,
            recoGraphCache: null!, coReadInstaller: null!, coReadCache: null!, easeInstaller: null!, easeCache: null!,
            readerCohortInstaller: null!,
            readerCohortCache: null!, tasteVectorInstaller: null!, vectorIndexCache: null!,
            modelSwitcher: null!, db: db, updateCheck: null!, currentUser: new TestCurrentUser(userId),
            userSettings: new UserSettingsService(db, new TestCurrentUser(userId)),
            kavitaUser: null!, kavitaLive: null!, schedulerFactory: null!, scopeFactory: _db.ScopeFactory(),
            logger: NullLogger<SettingsController>.Instance);
    }
    private async Task<SettingsController.ShortcutSettings> Get(int userId) => IsType<SettingsController.ShortcutSettings>(IsType<OkObjectResult>(await Settings(userId).GetShortcuts(default)).Value);
    [Fact] public async Task Shortcuts_round_trip_trimmed_and_stay_per_user() {
        var alice = _db.SeedUser("alice");
        var bob = _db.SeedUser("bob");
        var request = new SettingsController.ShortcutSettingsRequest(new() { ["reader.next"] = [" j ", "j", "Shift+ArrowDown"], ["reader.bookmark"] = [], });
        IsType<OkObjectResult>(await Settings(alice).SetShortcuts(request, default));
        var saved = (await Get(alice)).Bindings;
        Equal(["j", "Shift+ArrowDown"], saved["reader.next"]);
        Empty(saved["reader.bookmark"]);
        Empty((await Get(bob)).Bindings);
        IsType<OkObjectResult>(await Settings(alice).SetShortcuts(new(new()), default));
        Empty((await Get(alice)).Bindings);
        Null(await new UserSettingsService(_db.NewContext(alice), new TestCurrentUser(alice)).GetAsync(SettingKeys.UiShortcuts));
    }
    [Theory] [InlineData("bad id", "k")]
    [InlineData("reader.next", "")]
    [InlineData("reader.next", "this key name is far too long to be any real key")]
    public async Task Shortcuts_refuse_a_bad_action_or_key(string action, string key) {
        var alice = _db.SeedUser("alice");
        var request = new SettingsController.ShortcutSettingsRequest(new() { [action] = [key] });
        BadReq(await Settings(alice).SetShortcuts(request, default));
    }
    [Fact] public async Task Shortcuts_refuse_too_many_keys_for_one_action() {
        var alice = _db.SeedUser("alice");
        var request = new SettingsController.ShortcutSettingsRequest(new() { ["reader.next"] = ["a", "b", "c", "d", "e"] });
        BadReq(await Settings(alice).SetShortcuts(request, default));
    }
}
