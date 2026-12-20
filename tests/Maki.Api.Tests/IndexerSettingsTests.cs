using Maki.Core.Download;
namespace Maki.Api.Tests;
public sealed class IndexerSettingsTests : IDisposable {
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private SettingsController Controller(SettingsService settings) => new(localizer: Loc, userLocales: LocaleRes, settings: settings, naming: null!, flareSolverr: null!, indexers: TestIndexers.Registry(new StubHttpClientFactory("[]")), torrentClients: new TorrentClientRegistry([new FakeTorrentClient()]),
        kavita: null!, sourceRegistry: null!, sourceAvailability: null!,
        mangaBakaDump: null!, embeddingModel: null!, embeddingStore: null!, embeddingStatus: null!,
        embeddingIndexer: null!, prebuiltIndex: null!, recoGraph: null!,
        recoGraphCache: null!, coReadInstaller: null!, coReadCache: null!, easeInstaller: null!, easeCache: null!, readerCohortInstaller: null!,
        readerCohortCache: null!, tasteVectorInstaller: null!, vectorIndexCache: null!,
        modelSwitcher: null!, db: _db.NewContext(), updateCheck: null!, currentUser: new TestCurrentUser(1),
        userSettings: null!,
        kavitaUser: new KavitaUserResolver(_db.ScopeFactory(), settings),
        kavitaLive: new KavitaLiveReadSync(settings, null!, null!, null!, null!, null!, NullLogger<KavitaLiveReadSync>.Instance),
        schedulerFactory: null!, scopeFactory: null!,
        logger: NullLogger<SettingsController>.Instance);
    private static T Body<T>(IActionResult result) => Ok<T>(result);
    [Fact] public async Task Get_reads_the_active_backend_unless_another_is_named() {
        _db.SetConfig((SettingKeys.ProwlarrUrl, "http://prowlarr:9696"), (SettingKeys.ProwlarrApiKey, "pkey"), (SettingKeys.JackettUrl, "http://jackett:9117"), (SettingKeys.JackettApiKey, "jkey"));
        var controller = Controller(new SettingsService(_db.ScopeFactory()));
        Equal(new SettingsController.IndexerConnection("prowlarr", "http://prowlarr:9696", "pkey"), Body<SettingsController.IndexerConnection>(await controller.GetIndexer(null, default)));
        Equal(new SettingsController.IndexerConnection("jackett", "http://jackett:9117", "jkey"), Body<SettingsController.IndexerConnection>(await controller.GetIndexer("jackett", default)));
        IsNotType<OkObjectResult>(await controller.GetIndexer("torznab", default));
    }
    [Fact] public async Task Put_switches_backend_and_keeps_the_other_backends_values() {
        _db.SetConfig((SettingKeys.ProwlarrUrl, "http://prowlarr:9696"), (SettingKeys.ProwlarrApiKey, "pkey"), (SettingKeys.ProwlarrIndexerIds, "1,2"));
        var settings = new SettingsService(_db.ScopeFactory());
        var controller = Controller(settings);
        Equal("jackett", Body<SettingsController.IndexerConnection>(await controller.SetIndexer(new SettingsController.IndexerConnection("Jackett", "http://jackett:9117", "jkey"), default)).Backend);
        Equal("jackett", await settings.GetAsync(SettingKeys.IndexerBackend));
        Equal("http://jackett:9117", await settings.GetAsync(SettingKeys.JackettUrl));
        Equal("http://prowlarr:9696", await settings.GetAsync(SettingKeys.ProwlarrUrl));
        Equal(new SettingsController.IndexerOptions(null, null), Body<SettingsController.IndexerOptions>(await controller.GetIndexerOptions(null, default)));
        await controller.SetIndexerOptions(new SettingsController.IndexerOptions("nyaasi", "7030"), default);
        Equal("nyaasi", await settings.GetAsync(SettingKeys.JackettIndexerIds));
        Equal("1,2", await settings.GetAsync(SettingKeys.ProwlarrIndexerIds));
    }
    [Theory] [InlineData(null)]
    [InlineData("nzbhydra")]
    public async Task Put_without_a_known_backend_changes_nothing(string? backend) {
        _db.SetConfig((SettingKeys.IndexerBackend, "jackett"));
        var settings = new SettingsService(_db.ScopeFactory());
        Equal(400, IsAssignableFrom<ObjectResult>(await Controller(settings).SetIndexer(new SettingsController.IndexerConnection(backend, "http://x:1", "k"), default)).StatusCode);
        Equal("jackett", await settings.GetAsync(SettingKeys.IndexerBackend));
    }
    [Fact] public async Task Listing_indexers_of_an_unconfigured_backend_is_refused() {
        _db.SetConfig((SettingKeys.IndexerBackend, "jackett"), (SettingKeys.ProwlarrUrl, "http://prowlarr:9696"), (SettingKeys.ProwlarrApiKey, "pkey"));
        Equal(400, IsAssignableFrom<ObjectResult>(await Controller(new SettingsService(_db.ScopeFactory())).GetIndexerList(null, default)).StatusCode);
    }
    [Fact] public async Task Options_read_and_write_the_named_backend_without_touching_the_active_one() {
        _db.SetConfig((SettingKeys.IndexerBackend, "jackett"), (SettingKeys.ProwlarrIndexerIds, "1,2"), (SettingKeys.ProwlarrCategories, "7030"), (SettingKeys.JackettIndexerIds, "nyaasi"));
        var settings = new SettingsService(_db.ScopeFactory());
        var controller = Controller(settings);
        Equal(new SettingsController.IndexerOptions("1,2", "7030"), Body<SettingsController.IndexerOptions>(await controller.GetIndexerOptions("prowlarr", default)));
        Equal("nyaasi", Body<SettingsController.IndexerOptions>(await controller.GetIndexerOptions("", default)).IndexerIds);
        await controller.SetIndexerOptions(new SettingsController.IndexerOptions("5", "8000", "prowlarr"), default);
        Equal("5", await settings.GetAsync(SettingKeys.ProwlarrIndexerIds));
        Equal("8000", await settings.GetAsync(SettingKeys.ProwlarrCategories));
        Equal("nyaasi", await settings.GetAsync(SettingKeys.JackettIndexerIds));
    }
    [Fact] public async Task An_unknown_backend_is_refused_by_the_options_and_list_routes() {
        var controller = Controller(new SettingsService(_db.ScopeFactory()));
        Equal(400, IsAssignableFrom<ObjectResult>(await controller.GetIndexerOptions("torznab", default)).StatusCode);
        Equal(400, IsAssignableFrom<ObjectResult>(await controller.SetIndexerOptions(new SettingsController.IndexerOptions("1", null, "torznab"), default)).StatusCode);
        Equal(400, IsAssignableFrom<ObjectResult>(await controller.GetIndexerList("torznab", default)).StatusCode);
    }
    [Fact] public async Task The_list_of_a_non_active_backend_uses_that_backends_connection() {
        _db.SetConfig((SettingKeys.IndexerBackend, "jackett"), (SettingKeys.ProwlarrUrl, "http://prowlarr:9696"), (SettingKeys.ProwlarrApiKey, "pkey"));
        Empty(IsAssignableFrom<IReadOnlyList<Maki.Core.Indexers.IndexerInfo>>(IsType<OkObjectResult>(await Controller(new SettingsService(_db.ScopeFactory())).GetIndexerList("prowlarr", default)).Value));
    }
}
