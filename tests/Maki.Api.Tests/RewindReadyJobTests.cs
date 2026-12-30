using Maki.Api.Auth;
using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>"Your November is ready": once per reader and month, on their own 1st, and the year before December's month.</summary>
public sealed class RewindReadyJobTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly RecordingInbox _inbox = new();
    private readonly StoppedClock _clock = new(At(11, 20));
    private readonly ServiceProvider _services;
    private readonly int _reader;

    public RewindReadyJobTests()
    {
        _reader = _db.SeedUser("reader");
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(new MangaBakaLocalStore(new MangaBakaDumpOptions("", ""), NullLogger<MangaBakaLocalStore>.Instance));
        services.AddScoped<DataScope>();
        services.AddScoped<CurrentUserContext>();
        services.AddScoped<ICurrentUser>(sp => sp.GetRequiredService<CurrentUserContext>());
        services.AddScoped(sp => new MakiDbContext(_db.Options, sp.GetRequiredService<DataScope>()));
        services.AddSingleton<IUserSettingsStore, UserSettingsStoreService>();
        services.AddScoped<RewindService>();
        _services = services.BuildServiceProvider();
        _inbox.Scopes = _services.GetRequiredService<IServiceScopeFactory>();
    }

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
    }

    private static DateTimeOffset At(int month, int day, int hour = 12, int year = 2026) => new(year, month, day, hour, 0, 0, TimeSpan.Zero);

    private async Task RunAsync(DateTimeOffset now)
    {
        _clock.Now = now;
        await new RewindReadyJob(
            _services.GetRequiredService<IServiceScopeFactory>(), _inbox, _clock,
            NullLogger<RewindReadyJob>.Instance).RunAsync(CancellationToken.None);
    }

    private void Read(int series, int month, int chapters = 10, int? user = null, int year = 2026,
        StatsEventType type = StatsEventType.ChaptersRead)
    {
        using var db = _db.NewContext();
        for (var day = 3; day <= 5; day++)
        {
            db.StatsEvents.Add(new StatsEvent
            {
                Type = type, UserId = user ?? _reader, SeriesId = series, SeriesKey = $"key:{series}", SeriesTitle = "S",
                Value = day == 3 ? chapters - 2 : 1, Timestamp = At(month, day, year: year).UtcDateTime
            });
        }

        db.SaveChanges();
    }

    private List<string?> Urls => [.. _inbox.Raised.Select(r => r.Message.Url)];

    [Fact]
    public async Task A_month_is_told_once_and_never_one_from_before_the_reader_was_first_seen()
    {
        var a = _db.SeedSeries("A");
        Read(a, 10);
        Read(a, 11, chapters: 40);

        await RunAsync(At(11, 20));
        Assert.Empty(_inbox.Raised);
        await RunAsync(At(11, 30, 23));
        Assert.Empty(_inbox.Raised);

        await RunAsync(At(12, 1, 0));
        await RunAsync(At(12, 1, 1));
        await RunAsync(At(12, 9));

        var (type, message, audience) = Assert.Single(_inbox.Raised);
        Assert.Equal(InboxEventType.RewindReady, type);
        Assert.Equal(_reader, audience.UserId);
        Assert.Equal("/stats?rewind=2026-11", message.Url);
        Assert.Equal(a, message.SeriesId);
        Assert.Equal(11, message.Params!["month"]);
        Assert.Equal(40, message.Params["count"]);
        Assert.Equal("chapters", message.Params["unit"]);
    }

    [Fact]
    public async Task A_server_that_was_off_over_the_first_tells_only_the_last_month()
    {
        var a = _db.SeedSeries("A");
        Read(a, 9);
        Read(a, 10);
        await RunAsync(At(8, 20));

        await RunAsync(At(11, 14));

        Assert.Equal(["/stats?rewind=2026-10"], Urls);
    }

    [Fact]
    public async Task Each_reader_is_told_on_their_own_first()
    {
        var a = _db.SeedSeries("A");
        var east = _db.SeedUser("east");
        var west = _db.SeedUser("west");
        _db.SetUserConfig(east, (SettingKeys.UserTimeZone, "Asia/Tokyo"));
        _db.SetUserConfig(west, (SettingKeys.UserTimeZone, "America/Los_Angeles"));
        Read(a, 11, user: east);
        Read(a, 11, user: west);
        await RunAsync(At(11, 20));

        await RunAsync(At(11, 30, 14));
        Assert.Empty(_inbox.Raised);
        await RunAsync(At(11, 30, 15));
        Assert.Equal([east], _inbox.Raised.Select(r => r.Audience.UserId));
        await RunAsync(At(12, 1, 7));
        Assert.Single(_inbox.Raised);
        await RunAsync(At(12, 1, 8));
        Assert.Equal([east, west], _inbox.Raised.Select(r => r.Audience.UserId));
    }

    [Fact]
    public async Task A_thin_month_is_passed_over_for_good()
    {
        var a = _db.SeedSeries("A");
        await RunAsync(At(10, 20));
        Read(a, 10, chapters: 9);

        await RunAsync(At(11, 1));
        Read(a, 10);
        await RunAsync(At(11, 2));

        Assert.Empty(_inbox.Raised);
    }

    [Fact]
    public async Task A_message_that_could_not_be_written_is_tried_again()
    {
        Read(_db.SeedSeries("A"), 11);
        await RunAsync(At(11, 20));
        _inbox.DurableRaiseFailures = 1;

        await RunAsync(At(12, 1));
        Assert.Empty(_inbox.Raised);
        await RunAsync(At(12, 1, 13));

        Assert.Single(_inbox.Raised);
    }

    [Fact]
    public async Task In_january_the_year_goes_first_and_december_waits_a_week()
    {
        Read(_db.SeedSeries("A"), 12, chapters: 40);
        await RunAsync(At(12, 20));

        await RunAsync(At(1, 1, year: 2027));
        await RunAsync(At(1, 7, year: 2027));
        Assert.Equal(["/stats?rewind=2026"], Urls);
        Assert.Equal("2026", _inbox.Raised[0].Message.Params!["period"]);

        await RunAsync(At(1, 8, year: 2027));
        await RunAsync(At(1, 9, year: 2027));
        Assert.Equal(["/stats?rewind=2026", "/stats?rewind=2026-12"], Urls);
    }

    [Theory]
    [InlineData("""{"year":2026,"hidden":true,"watched":false,"page":null}""")]
    [InlineData("""{"year":2026,"hidden":false,"watched":true,"page":null}""")]
    public async Task A_year_that_was_watched_or_put_away_is_not_told(string card)
    {
        Read(_db.SeedSeries("A"), 12, chapters: 40);
        await RunAsync(At(12, 20));
        _db.SetUserConfig(_reader, (SettingKeys.UiRewind, card));

        await RunAsync(At(1, 1, year: 2027));

        Assert.Equal(["/stats?rewind=2026-12"], Urls);
    }

    [Fact]
    public async Task After_the_middle_of_january_only_december_is_told()
    {
        Read(_db.SeedSeries("A"), 12, chapters: 40);
        await RunAsync(At(12, 20));

        await RunAsync(At(1, 20, year: 2027));

        Assert.Equal(["/stats?rewind=2026-12"], Urls);
    }

    [Fact]
    public async Task Only_a_series_the_reader_can_see_and_that_is_not_adult_is_named()
    {
        var adult = _db.SeedSeries("Adult", configure: s => s.ContentRating = "Pornographic");
        var hidden = _db.SeedSeries("Elsewhere");
        var member = _db.SeedUser("member", MakiPermission.None, allRootFolders: false);
        Read(adult, 11);
        Read(hidden, 11, user: member, type: StatsEventType.VolumesRead);
        await RunAsync(At(11, 20));

        await RunAsync(At(12, 1));

        Assert.Equal(2, _inbox.Raised.Count);
        Assert.All(_inbox.Raised, r => Assert.Null(r.Message.SeriesId));
        Assert.Equal("volumes", _inbox.Raised.Single(r => r.Audience.UserId == member).Message.Params!["unit"]);
    }

    [Fact]
    public async Task Muting_the_series_does_not_hold_the_message_back()
    {
        var a = _db.SeedSeries("A");
        using (var db = _db.NewContext())
        {
            db.UserSeriesStates.Add(new UserSeriesState { UserId = _reader, SeriesId = a, NotificationMode = SeriesNotificationMode.Muted });
            db.SaveChanges();
        }

        var scopes = _db.ScopeFactory();
        var inbox = new InboxService(scopes, new InboxAudienceResolver(scopes), new Maki.Api.Hubs.EventBroadcaster(new NoopHubContext(), scopes),
            new RecordingPushSender(scopes), _clock, NullLogger<InboxService>.Instance);
        await inbox.RaiseAsync(InboxEventType.RewindReady,
            new InboxMessage(InboxEventTypes.RewindKey, SeriesId: a), InboxAudience.User(_reader));

        using var read = _db.NewContext();
        Assert.Single(await read.UserNotifications.IgnoreQueryFilters().ToListAsync());
    }
}
