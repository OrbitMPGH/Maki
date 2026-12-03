using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>The one-time seed of sittings from historical reading-time events.</summary>
public sealed class ReadingSessionBackfillTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 3, 1, 20, 0, 0, DateTimeKind.Utc);

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private async Task Run()
    {
        await using var db = _db.NewContext();
        await new ReadingSessionBackfillService(db, NullLogger<ReadingSessionBackfillService>.Instance)
            .RunOnceAsync();
    }

    private void Time(int userId, DateTime at, int seconds)
    {
        using var db = _db.NewContext();
        db.StatsEvents.Add(new StatsEvent
        {
            Type = StatsEventType.ReadingTime,
            UserId = userId,
            Timestamp = at,
            SeriesTitle = "S",
            Value = seconds
        });
        db.SaveChanges();
    }

    private List<ReadingSession> Sessions(int userId)
    {
        using var db = _db.NewContext();
        return db.ReadingSessions.Where(s => s.UserId == userId).OrderBy(s => s.StartedAt).ToList();
    }

    [Fact]
    public async Task StitchesEachUsersEventsWithTheGapRule()
    {
        var a = _db.SeedUser("a");
        var b = _db.SeedUser("b");

        // a: two events 5 minutes apart (one sitting), then one an hour later (a second).
        Time(a, T0, 300);
        Time(a, T0.AddMinutes(5), 300);
        Time(a, T0.AddHours(1), 120);
        // b: interleaved in time with a, but must never join a's sittings.
        Time(b, T0.AddMinutes(2), 60);

        await Run();

        var sa = Sessions(a);
        Assert.Equal(2, sa.Count);
        Assert.Equal(T0.AddSeconds(-300), sa[0].StartedAt);
        Assert.Equal(T0.AddMinutes(5), sa[0].EndedAt);
        Assert.Equal(600, sa[0].ActiveSeconds);
        Assert.Equal(120, sa[1].ActiveSeconds);

        var sb = Assert.Single(Sessions(b));
        Assert.Equal(60, sb.ActiveSeconds);
    }

    [Fact]
    public async Task GivesEachSeriesItsOwnSittingsSoFullIncognitoHidesThem()
    {
        var a = _db.SeedUser("a");
        var open = _db.SeedSeries("Open");
        var hidden = _db.SeedSeries("Hidden", configure: s => s.Incognito = IncognitoMode.Full);
        using (var db = _db.NewContext())
        {
            foreach (var (series, at) in new[] { (open, T0), (hidden, T0.AddMinutes(2)), (open, T0.AddMinutes(4)) })
            {
                db.StatsEvents.Add(new StatsEvent
                {
                    Type = StatsEventType.ReadingTime, UserId = a, Timestamp = at,
                    SeriesId = series, SeriesKey = $"key-{series}", SeriesTitle = "S", Value = 60
                });
            }
            db.SaveChanges();
        }

        await Run();

        var sittings = Sessions(a);
        Assert.Equal(2, sittings.Count);
        Assert.Equal(120, Assert.Single(sittings, s => s.SeriesId == open).ActiveSeconds);
        Assert.Equal($"key-{hidden}", Assert.Single(sittings, s => s.SeriesId == hidden).SeriesKey);
        using var check = _db.NewContext();
        Assert.Equal(open, Assert.Single(check.VisibleReadingSessions().Where(s => s.UserId == a)).SeriesId);
    }

    [Fact]
    public async Task RunsOnceBehindItsMarker()
    {
        var a = _db.SeedUser("a");
        Time(a, T0, 300);

        await Run();
        await Run();

        Assert.Single(Sessions(a));
        using var db = _db.NewContext();
        Assert.Single(db.AppConfig, c => c.Key == ReadingSessionBackfillService.MarkerKey);
    }

    [Fact]
    public async Task SkipsUsersThatAlreadyHaveSessions()
    {
        var a = _db.SeedUser("a");
        var b = _db.SeedUser("b");
        using (var db = _db.NewContext())
        {
            db.ReadingSessions.Add(new ReadingSession
            {
                UserId = a, StartedAt = T0.AddDays(1), EndedAt = T0.AddDays(1).AddMinutes(5), ActiveSeconds = 300
            });
            db.SaveChanges();
        }

        Time(a, T0, 300);
        Time(b, T0, 300);

        await Run();

        Assert.Equal(T0.AddDays(1), Assert.Single(Sessions(a)).StartedAt);
        Assert.Single(Sessions(b));
    }

    private void Event(int userId, int seriesId, StatsEventType type, DateTime at, int value)
    {
        using var db = _db.NewContext();
        db.StatsEvents.Add(new StatsEvent
        {
            Type = type, UserId = userId, Timestamp = at, SeriesId = seriesId, SeriesKey = $"key-{seriesId}",
            SeriesTitle = "S", Value = value
        });
        db.SaveChanges();
    }

    private void Legacy(int userId, DateTime start, DateTime end, int seconds, int chapters)
    {
        using var db = _db.NewContext();
        db.ReadingSessions.Add(new ReadingSession
        {
            UserId = userId, StartedAt = start, EndedAt = end, ActiveSeconds = seconds, ChaptersCompleted = chapters
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task OlderSittingsTakeTheSeriesTheirEventsNameSoFullIncognitoHidesThem()
    {
        var a = _db.SeedUser("a");
        var open = _db.SeedSeries("Open");
        var hidden = _db.SeedSeries("Hidden", configure: s => s.Incognito = IncognitoMode.Full);

        // One series only: the row keeps its numbers.
        Legacy(a, T0, T0.AddMinutes(20), 1200, 2);
        Event(a, hidden, StatsEventType.ReadingTime, T0.AddMinutes(10), 600);
        Event(a, hidden, StatsEventType.ChaptersRead, T0.AddMinutes(12), 1);

        // Two series in one sitting: split by reading time, chapters where they were finished.
        var later = T0.AddHours(3);
        Legacy(a, later, later.AddMinutes(30), 1800, 3);
        Event(a, open, StatsEventType.ReadingTime, later.AddMinutes(10), 600);
        Event(a, hidden, StatsEventType.ReadingTime, later.AddMinutes(30), 300);
        Event(a, hidden, StatsEventType.ChaptersRead, later.AddMinutes(29), 3);

        // No event inside it: nothing to go on, so it stays visible.
        Legacy(a, T0.AddDays(1), T0.AddDays(1).AddMinutes(3), 180, 0);

        await Run();

        var sittings = Sessions(a);
        var first = Assert.Single(sittings, s => s.StartedAt == T0);
        Assert.Equal((hidden, $"key-{hidden}", 1200, 2), (first.SeriesId, first.SeriesKey, first.ActiveSeconds, first.ChaptersCompleted));

        var openPart = Assert.Single(sittings, s => s.SeriesId == open);
        var hiddenPart = Assert.Single(sittings, s => s.SeriesId == hidden && s.StartedAt >= later);
        Assert.Equal((1200, 0), (openPart.ActiveSeconds, openPart.ChaptersCompleted));
        Assert.Equal((600, 3), (hiddenPart.ActiveSeconds, hiddenPart.ChaptersCompleted));
        Assert.Equal(later, openPart.StartedAt);
        Assert.Equal(later.AddMinutes(30), hiddenPart.EndedAt);

        Assert.Null(Assert.Single(sittings, s => s.StartedAt == T0.AddDays(1)).SeriesId);

        using var check = _db.NewContext();
        Assert.Equal([open, null],
            check.VisibleReadingSessions().Where(s => s.UserId == a).OrderBy(s => s.StartedAt).Select(s => s.SeriesId));
        Assert.Single(check.AppConfig, c => c.Key == ReadingSessionBackfillService.AttributionMarkerKey);
    }

    [Theory]
    [InlineData(10, new[] { 1, 1, 1 }, new[] { 4, 3, 3 })]
    [InlineData(5, new[] { 0, 0 }, new[] { 5, 0 })]
    [InlineData(3, new[] { 600, 300 }, new[] { 2, 1 })]
    public void SharesAddUpToTheTotal(int total, int[] weights, int[] expected) =>
        Assert.Equal(expected, ReadingSessionBackfillService.Shares(total, weights));
}
