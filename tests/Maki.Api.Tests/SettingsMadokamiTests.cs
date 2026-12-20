using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public sealed class SettingsMadokamiTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private SettingsController Controller(SettingsService settings)
    {
        var db = _db.NewContext();
        return new SettingsController(
            localizer: new TestLocalizer(), userLocales: new TestUserLocaleResolver(),
            settings: settings, naming: null!, flareSolverr: null!, indexers: null!, torrentClients: null!,
            kavita: null!, sourceRegistry: null!, sourceAvailability: null!,
            mangaBakaDump: null!, embeddingModel: null!, embeddingStore: null!, embeddingStatus: null!,
            embeddingIndexer: null!, prebuiltIndex: null!, recoGraph: null!,
            recoGraphCache: null!, coReadInstaller: null!, coReadCache: null!, easeInstaller: null!, easeCache: null!, readerCohortInstaller: null!,
            readerCohortCache: null!, tasteVectorInstaller: null!, vectorIndexCache: null!,
            modelSwitcher: null!, db: db, updateCheck: null!, currentUser: new TestCurrentUser(1),
            userSettings: null!, kavitaUser: null!, kavitaLive: null!, schedulerFactory: null!, scopeFactory: _db.ScopeFactory(),
            logger: NullLogger<SettingsController>.Instance);
    }

    [Fact]
    public async Task The_first_login_switches_on_a_source_an_earlier_order_save_left_off()
    {
        var settings = new SettingsService(_db.ScopeFactory());
        await settings.SetAsync(SettingKeys.SourcePriorityOrder, "mangadex,madokami");
        await settings.SetAsync(SettingKeys.SourcesDisabled, "madokami,toonily");

        await Controller(settings).SetMadokami(new("reader", "secret"), CancellationToken.None);

        Assert.Equal("toonily", await settings.GetAsync(SettingKeys.SourcesDisabled));
        Assert.Equal("reader", await settings.GetAsync(SettingKeys.MadokamiUsername));
    }

    [Fact]
    public async Task Changing_a_saved_login_keeps_a_source_switched_off_by_hand()
    {
        var settings = new SettingsService(_db.ScopeFactory());
        await settings.SetAsync(SettingKeys.MadokamiUsername, "reader");
        await settings.SetAsync(SettingKeys.MadokamiPassword, "old");
        await settings.SetAsync(SettingKeys.SourcesDisabled, "madokami");

        await Controller(settings).SetMadokami(new("reader", "new"), CancellationToken.None);

        Assert.Equal("madokami", await settings.GetAsync(SettingKeys.SourcesDisabled));
        Assert.Equal("new", await settings.GetAsync(SettingKeys.MadokamiPassword));
    }
}
