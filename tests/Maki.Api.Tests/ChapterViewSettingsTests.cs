using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>How the chapter list is drawn: kept per person, and safe from a client that doesn't know it.</summary>
public sealed class ChapterViewSettingsTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private SettingsController Settings(int userId)
    {
        var db = _db.NewContext(userId);
        return new SettingsController(
            localizer: new TestLocalizer(), userLocales: new TestUserLocaleResolver(),
            settings: null!, naming: null!, flareSolverr: null!, indexers: null!, torrentClients: null!,
            kavita: null!, sourceRegistry: null!, sourceAvailability: null!,
            mangaBakaDump: null!, embeddingModel: null!, embeddingStore: null!, embeddingStatus: null!,
            embeddingIndexer: null!, prebuiltIndex: null!, recoGraph: null!,
            recoGraphCache: null!, coReadInstaller: null!, coReadCache: null!, easeInstaller: null!, easeCache: null!,
            readerCohortInstaller: null!,
            readerCohortCache: null!, tasteVectorInstaller: null!, vectorIndexCache: null!,
            modelSwitcher: null!, db: db, updateCheck: null!, currentUser: new TestCurrentUser(userId),
            userSettings: new UserSettingsService(db, new TestCurrentUser(userId)),
            kavitaUser: null!, kavitaLive: null!, schedulerFactory: null!, scopeFactory: _db.ScopeFactory(),
            logger: NullLogger<SettingsController>.Instance);
    }

    private static SettingsController.UiSettings Body(IActionResult result) =>
        Assert.IsType<SettingsController.UiSettings>(Assert.IsType<OkObjectResult>(result).Value);

    private async Task<SettingsController.UiSettings> Get(int userId) => Body(await Settings(userId).GetUi(default));

    [Fact]
    public async Task Starts_as_a_plain_list_and_stays_with_the_person_who_changed_it()
    {
        var alice = _db.SeedUser("alice");
        var bob = _db.SeedUser("bob");
        Assert.Equal(ChapterViewSpec.Default, (await Get(alice)).ChapterView);

        var chosen = new ChapterViewSpec(FoldFinished: true, HideUnwanted: true, ShowAs: ChapterViewSpec.Shelf);
        var answer = Body(await Settings(alice).SetUi((await Get(alice)) with { ChapterView = chosen }, default));

        Assert.Equal(chosen, answer.ChapterView);
        Assert.Equal(chosen, (await Get(alice)).ChapterView);
        Assert.Equal(ChapterViewSpec.Default, (await Get(bob)).ChapterView);
    }

    [Fact]
    public async Task A_save_that_leaves_it_out_keeps_what_is_stored()
    {
        var alice = _db.SeedUser("alice");
        var chosen = new ChapterViewSpec(FoldFinished: true);
        await Settings(alice).SetUi((await Get(alice)) with { ChapterView = chosen }, default);

        var answer = Body(await Settings(alice).SetUi((await Get(alice)) with { ChapterView = null }, default));

        Assert.Equal(chosen, answer.ChapterView);
        Assert.Equal(chosen, (await Get(alice)).ChapterView);
    }
}
