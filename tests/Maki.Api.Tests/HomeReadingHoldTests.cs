using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Scrobbling;
using Maki.Core.Security;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>Home's "Put 7 on hold": one request, and an Undo that gives every series back the status it had.</summary>
public sealed class HomeReadingHoldTests : IDisposable
{
    private const int User = 1;

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new NotSupportedException();
    }

    private HomeReadingHoldController Controller(int userId = User, bool allRootFolders = true)
    {
        var http = new NoHttp();
        var settings = new FakeAppSettings();
        var tokens = new ScrobbleTokenStore(_db.ScopeFactory());
        var userSettings = new UserSettingsStoreService(_db.ScopeFactory());
        var options = new ScrobbleTrackerOptions();
        var scrobbler = new ScrobbleService(
            _db.ScopeFactory(), settings: null!, userSettings, kavitaUser: null!, kavita: null!,
            volumeBoundaries: null!,
            anilist: new AniListTracker(http, settings, tokens, options, NullLogger<AniListTracker>.Instance),
            mal: new MalTracker(http, settings, tokens, options, NullLogger<MalTracker>.Instance),
            mangaBaka: new MangaBakaTracker(http, userSettings, tokens, options, NullLogger<MangaBakaTracker>.Instance),
            kitsu: new KitsuTracker(http, settings, userSettings, tokens, options, NullLogger<KitsuTracker>.Instance),
            mangaUpdates: new MangaUpdatesTracker(http, userSettings, tokens, options, NullLogger<MangaUpdatesTracker>.Instance),
            logger: NullLogger<ScrobbleService>.Instance);
        var db = _db.NewContext(userId, allRootFolders);
        return new HomeReadingHoldController(db, new ReadingStatusService(db), scrobbler, new TestCurrentUser(userId));
    }

    private int Seed(string title, ReadingStatus? status, bool auto = false)
    {
        var seriesId = _db.SeedSeries(title);
        if (status is { } value)
        {
            using var db = _db.NewContext();
            db.UserSeriesStates.Add(new UserSeriesState
            {
                UserId = User, SeriesId = seriesId, Status = value, StatusAuto = auto,
                StatusChangedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        return seriesId;
    }

    private (ReadingStatus Status, bool Auto) State(int seriesId)
    {
        using var db = _db.NewContext();
        var state = db.UserSeriesStates.AsNoTracking().Single(s => s.UserId == User && s.SeriesId == seriesId);
        return (state.Status, state.StatusAuto);
    }

    private static HomeReadingHoldController.HoldAnswer Answer(IActionResult result) =>
        Assert.IsType<HomeReadingHoldController.HoldAnswer>(Assert.IsType<OkObjectResult>(result).Value);

    [Fact]
    public async Task Undo_gives_every_series_the_status_it_had_and_who_had_set_it()
    {
        var chosen = Seed("Chosen", ReadingStatus.Reading);
        var ruled = Seed("Ruled", ReadingStatus.Completed, auto: true);
        var untouched = Seed("Untouched", status: null);
        var already = Seed("Already", ReadingStatus.OnHold);

        var answer = Answer(await Controller().Hold(new([chosen, ruled, untouched, already]), default));

        Assert.Equal([chosen, ruled, untouched], answer.Held.Select(h => h.SeriesId).Order());
        Assert.All([chosen, ruled, untouched, already], id => Assert.Equal((ReadingStatus.OnHold, false), State(id)));

        Assert.IsType<NoContentResult>(await Controller().Undo(answer, default));

        Assert.Equal((ReadingStatus.Reading, false), State(chosen));
        Assert.Equal((ReadingStatus.Completed, true), State(ruled));
        Assert.Equal((ReadingStatus.PlanToRead, true), State(untouched));
        Assert.Equal((ReadingStatus.OnHold, false), State(already));
    }

    [Fact]
    public async Task Undo_leaves_a_series_alone_that_got_another_status_since()
    {
        var series = Seed("Berserk", ReadingStatus.Reading);
        var answer = Answer(await Controller().Hold(new([series]), default));
        using (var db = _db.NewContext())
        {
            db.UserSeriesStates.Single(s => s.SeriesId == series).Status = ReadingStatus.Dropped;
            db.SaveChanges();
        }

        await Controller().Undo(answer, default);

        Assert.Equal(ReadingStatus.Dropped, State(series).Status);
    }

    [Fact]
    public async Task A_member_cannot_hold_a_series_in_a_folder_closed_to_them()
    {
        var series = Seed("Hidden", status: null);
        var member = _db.SeedUser("member", MakiPermission.None, allRootFolders: false);

        Assert.Empty(Answer(await Controller(member, allRootFolders: false).Hold(new([series]), default)).Held);
        await Controller(member, allRootFolders: false).Undo(new([new(series, "Reading", false)]), default);

        using var db = _db.NewContext();
        Assert.Empty(db.UserSeriesStates.IgnoreQueryFilters());
    }

    [Fact]
    public async Task Nonsense_in_an_undo_changes_nothing()
    {
        var series = Seed("Berserk", ReadingStatus.OnHold);

        await Controller().Undo(new([new(series, "42", false), new(series, "nothing", true)]), default);
        await Controller().Undo(new(null!), default);

        Assert.Equal((ReadingStatus.OnHold, false), State(series));
    }
}
