using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Scrobbling;
using Maki.Core.Security;
using Maki.Data;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// "84 of 86" on a tracker's card, held against what the sync itself does: the series counted are the ones it
/// would send, and in step are the ones it then leaves alone.
/// </summary>
public sealed class ScrobbleStandingTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly int _alice;
    private readonly int _bob;

    public ScrobbleStandingTests()
    {
        _alice = _db.SeedUser("alice", MakiPermission.UseTrackers);
        _bob = _db.SeedUser("bob", MakiPermission.UseTrackers);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task A_series_is_in_step_once_the_sync_has_sent_it_and_behind_after_more_is_read()
    {
        var series = Series("Read", 100);
        Reading(_alice, series, 5);
        Assert.Equal((1, 0, 1), Counts(await OneAsync(_alice)));

        var tracker = new Tracker();
        await SyncAsync(_alice, tracker);
        Assert.Equal((1, 1, 0), Counts(await OneAsync(_alice)));

        ReadOn(series, 6);
        Assert.Equal((1, 0, 1), Counts(await OneAsync(_alice)));

        await SyncAsync(_alice, tracker);
        Assert.Equal((1, 1, 0), Counts(await OneAsync(_alice)));
        Assert.Equal([5, 6], tracker.Sent);
    }

    [Fact]
    public async Task What_the_tracker_refused_is_failed_and_an_entry_that_is_gone_is_not_found()
    {
        Reading(_alice, Series("Refused", 100), 5);
        await SyncAsync(_alice, new Tracker { Throw = new TrackerException("refused") });
        var refused = await OneAsync(_alice);
        Assert.Equal((1, 1, 0), (refused.Total, refused.Failed, refused.InStep));

        await SyncAsync(_alice, new Tracker { Throw = new TrackerEntryNotFoundException("gone") });
        var gone = await OneAsync(_alice);
        Assert.Equal((1, 1, 0), (gone.Total, gone.NotFound, gone.Failed));
    }

    [Fact]
    public async Task Hidden_series_and_series_without_an_id_there_are_not_counted()
    {
        Reading(_alice, Series("Private", 100, s => s.Incognito = IncognitoMode.ScrobbleOnly), 5);
        Reading(_alice, Series("Elsewhere", null, s => s.AniListId = 7), 5);

        Assert.Equal((0, 0, 0), Counts(await OneAsync(_alice)));
        Assert.Equal((1, 0, 1), Counts(await OneAsync(_alice, "anilist")));
    }

    [Fact]
    public async Task Unread_series_count_only_with_the_plan_to_read_switched_on()
    {
        Series("Unread", 100);
        Series("Archived", 101, s => s.ArchivedAt = DateTime.UtcNow);
        Assert.Equal((0, 0, 0), Counts(await OneAsync(_alice)));

        _db.SetUserConfig(_alice, (SettingKeys.ScrobblePlanToRead, "true"));
        Assert.Equal((1, 0, 1), Counts(await OneAsync(_alice)));

        await SyncAsync(_alice, new Tracker());
        Assert.Equal((1, 1, 0), Counts(await OneAsync(_alice)));
    }

    [Fact]
    public async Task A_tracker_with_reading_sync_off_counts_nothing()
    {
        Reading(_alice, Series("Read", 100, s => s.AniListId = 7), 5);
        _db.SetUserConfig(_alice, (SettingKeys.ScrobbleReadingKey("mangabaka"), "false"));

        Assert.Equal((0, 0, 0), Counts(await OneAsync(_alice)));
        Assert.Equal((1, 0, 1), Counts(await OneAsync(_alice, "anilist")));
    }

    [Fact]
    public async Task Two_people_each_have_their_own_count()
    {
        var series = Series("Shared", 100, s => s.AniListId = 7);
        Reading(_alice, series, 5);
        Reading(_bob, series, 9);
        await SyncAsync(_alice, new Tracker());
        await SyncAsync(_bob, new Tracker("anilist"));

        Assert.Equal((1, 1, 0), Counts(await OneAsync(_alice)));
        Assert.Equal((1, 0, 1), Counts(await OneAsync(_alice, "anilist")));
        Assert.Equal((1, 0, 1), Counts(await OneAsync(_bob)));
        Assert.Equal((1, 1, 0), Counts(await OneAsync(_bob, "anilist")));
    }

    [Fact]
    public async Task Kavita_series_count_for_the_person_whose_reading_it_is()
    {
        KavitaReading(1, "Sent", 5);
        KavitaReading(2, "Behind", 5);
        KavitaReading(3, "Ignored", 5);
        KavitaReading(4, "Unmatched", 5);
        KavitaReading(5, "Unread", 0);
        using (var db = _db.NewContext())
        {
            db.ScrobbleSyncStates.AddRange(KavitaState(1, 5), KavitaState(2, 4));
            db.ScrobbleMappings.Add(new ScrobbleMapping
            {
                UserId = _alice, KavitaSeriesId = 3, Service = "mangabaka", RemoteId = "", Method = "ignored", Title = "Ignored",
            });
            db.ScrobbleUnmatched.Add(new ScrobbleUnmatched
            {
                UserId = _alice, KavitaSeriesId = 4, Service = "mangabaka", Title = "Unmatched",
            });
            db.SaveChanges();
        }

        var standing = await Service().StandingAsync(_alice, ownsKavita: true);
        var tracker = standing.Trackers.Single(t => t.Service == "mangabaka");
        Assert.Equal((3, 1, 1, 1), (tracker.Total, tracker.InStep, tracker.ToSend, tracker.NotFound));
        Assert.Equal(4, standing.KavitaSeries);

        Assert.Null((await Service().StandingAsync(_bob, ownsKavita: false)).KavitaSeries);
    }

    [Fact]
    public async Task The_log_tells_the_syncs_apart_and_when_each_tracker_last_got_something()
    {
        var service = Service();
        await LogAsync(service, "scrobble.log.pushed", "A");
        await LogAsync(service, "scrobble.log.addedToList", "B", "anilist");
        await LogAsync(service, "scrobble.log.readerPass");
        await LogAsync(service, "scrobble.log.pushed", "C");
        await LogAsync(service, "scrobble.log.pushed", "A");
        await LogAsync(service, "scrobble.log.kavitaPass");
        await LogAsync(service, "scrobble.log.readerPass");
        await LogAsync(service, "scrobble.log.rated", "D", "mal");
        await LogAsync(service, "scrobble.log.readerPass");

        var standing = await service.StandingAsync(_alice, ownsKavita: false);

        Assert.Equal([3, 0, 0], standing.Syncs.Select(s => s.Series));
        Assert.Equal(
            ["anilist", "mal", "mangabaka"],
            standing.Trackers.Where(t => t.LastSentAt is not null).Select(t => t.Service).Order());
        Assert.Empty((await service.StandingAsync(_bob, ownsKavita: false)).Syncs);
    }

    [Fact]
    public async Task Only_the_last_syncs_are_listed()
    {
        var service = Service();
        for (var i = 0; i < ScrobbleService.SyncsShown + 3; i++)
        {
            await LogAsync(service, "scrobble.log.readerPass");
        }

        Assert.Equal(ScrobbleService.SyncsShown, (await service.StandingAsync(_alice, ownsKavita: false)).Syncs.Count);
    }

    private static (int Total, int InStep, int ToSend) Counts(TrackerStandingDto standing) =>
        (standing.Total, standing.InStep, standing.ToSend);

    private async Task<TrackerStandingDto> OneAsync(int userId, string service = "mangabaka") =>
        (await Service().StandingAsync(userId, ownsKavita: false)).Trackers.Single(t => t.Service == service);

    private Task SyncAsync(int userId, IScrobbleTracker tracker) =>
        Service().NativePassAsync(userId, [tracker], ownsKavita: false, CancellationToken.None);

    private Task LogAsync(ScrobbleService service, string key, string title = "", string tracker = "mangabaka") =>
        service.AddKeyedLogAsync(_alice, "info", tracker, title, key, null, CancellationToken.None);

    private int Series(string title, int? mangaBakaId, Action<Series>? configure = null) =>
        _db.SeedSeries(title, configure: s =>
        {
            s.MangaBakaId = mangaBakaId;
            configure?.Invoke(s);
        });

    private void Reading(int userId, int seriesId, double chapter) => AddReading(userId, seriesId, null, "Read", chapter);

    private void KavitaReading(int kavitaSeriesId, string title, double chapter) =>
        AddReading(_alice, null, kavitaSeriesId, title, chapter);

    private void AddReading(int userId, int? seriesId, int? kavitaSeriesId, string title, double chapter)
    {
        using var db = _db.NewContext();
        db.ReadingStates.Add(new ReadingState
        {
            UserId = userId, SeriesId = seriesId, KavitaSeriesId = kavitaSeriesId, Title = title, MaxChapter = chapter,
            LastProgressAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        db.SaveChanges();
    }

    private void ReadOn(int seriesId, double chapter)
    {
        using var db = _db.NewContext();
        db.ReadingStates.Single(r => r.UserId == _alice && r.SeriesId == seriesId).MaxChapter = chapter;
        db.SaveChanges();
    }

    private ScrobbleSyncState KavitaState(int kavitaSeriesId, int chapter) => new()
    {
        UserId = _alice, KavitaSeriesId = kavitaSeriesId, Service = "mangabaka", Chapter = chapter, Status = "reading",
        Title = "Kavita", SyncedAt = DateTime.UtcNow, Pushed = true,
    };

    private ScrobbleService Service()
    {
        var http = new NoHttpClientFactory();
        var appSettings = new NoSettings();
        var tokens = new ScrobbleTokenStore(_db.ScopeFactory());
        var userSettings = new UserSettingsStoreService(_db.ScopeFactory());
        var options = new ScrobbleTrackerOptions();
        return new ScrobbleService(
            _db.ScopeFactory(), settings: null!, userSettings, kavitaUser: null!, kavita: null!, volumeBoundaries: null!,
            anilist: new AniListTracker(http, appSettings, tokens, options, NullLogger<AniListTracker>.Instance),
            mal: new MalTracker(http, appSettings, tokens, options, NullLogger<MalTracker>.Instance),
            mangaBaka: new MangaBakaTracker(http, userSettings, tokens, options, NullLogger<MangaBakaTracker>.Instance),
            kitsu: new KitsuTracker(http, appSettings, userSettings, tokens, options, NullLogger<KitsuTracker>.Instance),
            mangaUpdates: new MangaUpdatesTracker(http, userSettings, tokens, options, NullLogger<MangaUpdatesTracker>.Instance),
            logger: NullLogger<ScrobbleService>.Instance)
        { PaceOverride = TimeSpan.Zero };
    }

    private sealed class NoHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new NotSupportedException();
    }

    private sealed class NoSettings : IAppSettings
    {
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);

        public Task SetAsync(string key, string? value, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class Tracker(string name = "mangabaka") : IScrobbleTracker
    {
        public List<int> Sent { get; } = [];
        public Exception? Throw { get; init; }

        public string Name => name;
        public string Label => name;
        public bool UsesOAuth => false;

        public Task<bool> ConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default) => Task.FromResult(true);
        public Task<string?> UsernameAsync(int userId, CancellationToken ct = default) => Task.FromResult<string?>(null);

        public Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default) =>
            Throw is null ? Task.FromResult(new RemoteEntry()) : Task.FromException<RemoteEntry>(Throw);

        public Task UpdateAsync(
            int userId, string remoteId, int chapter, int volume, ScrobbleStatus status,
            CancellationToken ct = default, bool keepStatus = false)
        {
            Sent.Add(chapter);
            return Task.CompletedTask;
        }

        public Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(
            int userId, string title, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ScrobbleCandidate>>([]);

        public string EntryUrl(string remoteId) => $"https://example.test/{remoteId}";
    }
}
