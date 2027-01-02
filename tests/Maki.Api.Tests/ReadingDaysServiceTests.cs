using Maki.Api.Dtos;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Tests;

/// <summary>What was read on a day, and that its sums are those of the timeline and the year grid.</summary>
public sealed class ReadingDaysServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly Settings _settings = new();
    private readonly int _reader;
    private readonly int _other;

    public ReadingDaysServiceTests()
    {
        _reader = _db.SeedUser("reader", MakiPermission.None);
        _other = _db.SeedUser("other", MakiPermission.Admin);
    }

    public void Dispose() => _db.Dispose();

    private sealed class Settings : IUserSettingsStore
    {
        public string? Zone { get; set; }

        public Task<string?> GetAsync(int userId, string key, CancellationToken ct = default) =>
            Task.FromResult(key == SettingKeys.UserTimeZone ? Zone : null);

        public Task SetAsync(int userId, string key, string? value, CancellationToken ct = default) => Task.CompletedTask;
    }

    private ReadingDaysService Service(int? caller = null, IReadOnlySet<int>? folders = null)
    {
        var id = caller ?? _reader;
        return new ReadingDaysService(
            _db.NewContext(id, folders is null), _settings,
            new TestCurrentUser(id, allRootFolders: folders is null, rootFolderIds: folders));
    }

    private Task<IReadOnlyList<ReadingDayDto>> DaysAsync(DateOnly from, DateOnly to) =>
        Service().DaysAsync(_reader, from, to, 0, CancellationToken.None);

    private Task<ReadingDayDetailDto> DayAsync(DateOnly date) =>
        Service().DayAsync(_reader, date, 0, CancellationToken.None);

    private static DateTime Utc(int month, int day, int hour = 12, int minute = 0) =>
        new(2026, month, day, hour, minute, 0, DateTimeKind.Utc);

    private void Add(
        int? seriesId, DateTime at, int value = 1, StatsEventType type = StatsEventType.ChaptersRead,
        string title = "Series", int? userId = -1, string? key = null, bool hidden = false)
    {
        using var db = _db.NewContext();
        db.StatsEvents.Add(new StatsEvent
        {
            Type = type, UserId = userId == -1 ? _reader : userId, SeriesId = seriesId, SeriesKey = key,
            SeriesTitle = title, Value = value, Timestamp = at, HiddenAfterRemoval = hidden,
        });
        db.SaveChanges();
    }

    [Theory]
    [InlineData("Europe/Berlin")]
    [InlineData("America/New_York")]
    [InlineData("Pacific/Auckland")]
    public async Task A_day_sums_to_its_bar_and_its_square_over_a_whole_range(string zone)
    {
        _settings.Zone = zone;
        var open = Enumerable.Range(0, 12).Select(i => _db.SeedSeries($"S{i}")).ToList();
        var secret = _db.SeedSeries("Secret", configure: s => s.Incognito = IncognitoMode.Full);
        var random = new Random(11);
        // Both changes of the clock of 2026 lie inside.
        var from = new DateOnly(2026, 1, 1);
        var to = new DateOnly(2026, 12, 20);
        StatsEventType[] types =
        [
            StatsEventType.ChaptersRead, StatsEventType.ChaptersRead, StatsEventType.VolumesRead,
            StatsEventType.ReadingTime, StatsEventType.ReadingTime, StatsEventType.ChapterDownloaded
        ];
        using (var db = _db.NewContext())
        {
            for (var i = 0; i < 1500; i++)
            {
                var type = types[random.Next(types.Length)];
                var seriesId = random.Next(12) switch { 0 => (int?)null, 1 => secret, _ => open[random.Next(open.Count)] };
                db.StatsEvents.Add(new StatsEvent
                {
                    Type = type,
                    UserId = type == StatsEventType.ChapterDownloaded ? null : random.Next(6) == 0 ? _other : _reader,
                    SeriesId = seriesId,
                    SeriesTitle = $"T{seriesId}",
                    HiddenAfterRemoval = seriesId is null && random.Next(2) == 0,
                    Value = type == StatsEventType.ReadingTime ? random.Next(0, 4000) : random.Next(0, 5),
                    Timestamp = Utc(1, 1).AddMinutes(random.Next(352 * 24 * 60)),
                });
            }

            db.SaveChanges();
        }

        var days = await DaysAsync(from, to);

        using var context = _db.NewContext(_reader);
        var activity = new ActivityStatsService(
            context, new FakeAppSettings(), _settings, new TestCurrentUser(_reader));
        var bars = new List<ActivityTimelinePointDto>();
        for (var start = from; start <= to; start = start.AddDays(60))
        {
            var end = start.AddDays(59) < to ? start.AddDays(59) : to;
            bars.AddRange((await activity.StatsAsync(_reader, start, end, 0, CancellationToken.None)).Timeline);
        }

        Assert.True(days.Count > 250);
        Assert.Contains(days, d => d.Volumes > 0);
        Assert.Contains(days, d => d.Chapters == 0 && d.Seconds > 0);
        Assert.Equal(
            bars.Where(b => b.ChaptersRead > 0 || b.ReadingSeconds > 0).Select(b => (b.Bucket, b.ChaptersRead, b.ReadingSeconds)),
            days.Where(d => d.Chapters > d.Volumes || d.Seconds > 0)
                .Select(d => (d.Date.ToString("yyyy-MM-dd"), d.Chapters - d.Volumes, d.Seconds)));

        var metrics = await new UserMetricsService(
                _db.NewContext(), _settings, new MemoryCache(new MemoryCacheOptions()),
                new StoppedClock(new DateTimeOffset(Utc(12, 20))))
            .GetAsync(_reader);
        Assert.Equal(
            metrics.Days.OrderBy(d => d.Date).Select(d => (d.Date, (long)d.Chapters, (long)d.Seconds)),
            days.Select(d => (d.Date, (long)d.Chapters, (long)d.Seconds)));

        foreach (var day in days.Where((_, i) => i % 7 == 0))
        {
            var detail = await DayAsync(day.Date);
            Assert.Equal((day.Chapters, day.Seconds, day.SeriesCount), (detail.Chapters, detail.Seconds, detail.Series.Count));
            Assert.Equal(day.Series, detail.Series.Take(8));
            Assert.Equal(day.Seconds, detail.Hours.Sum());
            Assert.Equal(day.Chapters, detail.Series.Sum(s => s.Chapters));
            Assert.Equal(day.Seconds, detail.Series.Sum(s => s.Seconds));
        }
    }

    [Fact]
    public async Task Series_come_by_chapters_then_time_and_stop_at_eight()
    {
        var ids = Enumerable.Range(0, 10).Select(i => _db.SeedSeries($"S{i}")).ToList();
        foreach (var id in ids)
        {
            Add(id, Utc(5, 1), 2, title: $"S{ids.IndexOf(id)}");
        }

        Add(ids[9], Utc(5, 1, 13), 3, title: "S9");
        Add(ids[4], Utc(5, 1, 13), 600, StatsEventType.ReadingTime, title: "S4");

        var day = Assert.Single(await DaysAsync(new(2026, 5, 1), new(2026, 5, 1)));

        Assert.Equal(["S9", "S4", "S0", "S1", "S2", "S3", "S5", "S6"], day.Series.Select(s => s.Title));
        Assert.Equal(10, day.SeriesCount);
        Assert.Equal(10, (await DayAsync(new(2026, 5, 1))).Series.Count);
        Assert.Equal((5, 0), (day.Series[0].Chapters, day.Series[0].Seconds));
    }

    [Fact]
    public async Task Time_without_a_finished_chapter_makes_a_day()
    {
        Add(_db.SeedSeries(), Utc(5, 1), 90, StatsEventType.ReadingTime);

        var day = Assert.Single(await DaysAsync(new(2026, 1, 1), new(2026, 12, 31)));

        Assert.Equal((0, 90), (day.Chapters, day.Seconds));
    }

    [Fact]
    public async Task A_day_without_reading_is_empty_and_missing_from_the_list()
    {
        Assert.Empty(await DaysAsync(new(2026, 5, 1), new(2026, 5, 3)));

        var day = await DayAsync(new(2026, 5, 2));

        Assert.Equal((0, 0, 0), (day.Chapters, day.Seconds, day.Pages));
        Assert.Equal(24, day.Hours.Count);
        Assert.Empty(day.Series);
    }

    [Fact]
    public async Task A_sitting_over_midnight_stays_on_the_day_it_ended_and_counts_in_its_first_hour()
    {
        Add(_db.SeedSeries(), Utc(5, 2, 0, 10), 3000, StatsEventType.ReadingTime);
        Add(_db.SeedSeries("B"), Utc(5, 2, 9, 10), 1800, StatsEventType.ReadingTime);

        var day = await DayAsync(new(2026, 5, 2));

        Assert.Equal((3000, 1800), (day.Hours[0], day.Hours[8]));
        Assert.Equal(4800, day.Seconds);
    }

    [Fact]
    public async Task A_series_deleted_and_added_again_is_one_series_and_one_out_of_reach_keeps_only_its_title()
    {
        var back = _db.SeedSeries("Back", configure: s => s.CoverPath = "x.jpg");
        var away = _db.SeedSeries("Away", configure: s => s.CoverPath = "y.jpg");
        Add(null, Utc(5, 1, 10), 1, title: "Back", key: "mb:1");
        Add(back, Utc(5, 1, 9), 4, title: "Back", key: "mb:1");
        Add(away, Utc(5, 1), 2, title: "Away", key: "mb:2");
        int folder;
        using (var db = _db.NewContext())
        {
            folder = db.Series.Single(s => s.Id == back).RootFolderId;
            db.UserRootFolders.Add(new() { UserId = _reader, RootFolderId = folder });
            db.SaveChanges();
        }

        var day = Assert.Single(await Service(folders: new HashSet<int> { folder })
            .DaysAsync(_reader, new(2026, 5, 1), new(2026, 5, 1), 0, CancellationToken.None));

        Assert.Equal([(back, "Back", 5), (null, "Away", 2)], day.Series.Select(s => ((int?)s.SeriesId, s.Title, s.Chapters)));
        Assert.NotNull(day.Series[0].CoverUrl);
        Assert.Null(day.Series[1].CoverUrl);
        Assert.Equal(7, day.Chapters);
    }

    [Fact]
    public async Task Pages_are_those_of_the_activity_total()
    {
        var series = _db.SeedSeries();
        Add(series, Utc(5, 1));
        using (var db = _db.NewContext())
        {
            foreach (var (number, completed, seconds, day) in new[] { (1, true, 60, 1), (2, false, 60, 1), (3, true, 0, 1), (4, true, 60, 9) })
            {
                var chapter = new Chapter { SeriesId = series, Number = number };
                db.Chapters.Add(chapter);
                db.SaveChanges();
                db.ChapterProgress.Add(new ChapterProgress
                {
                    UserId = _reader, SeriesId = series, ChapterId = chapter.Id, PageCount = 20, PageIndex = 4,
                    Completed = completed, ReadSeconds = seconds, StartedAt = Utc(5, day), UpdatedAt = Utc(5, day),
                });
            }

            db.SaveChanges();
        }

        Assert.Equal(25, (await DayAsync(new(2026, 5, 1))).Pages);
        using var context = _db.NewContext(_reader);
        var activity = await new ActivityStatsService(context, new FakeAppSettings(), _settings, new TestCurrentUser(_reader))
            .StatsAsync(_reader, new(2026, 5, 1), new(2026, 5, 1), 0, CancellationToken.None);
        Assert.Equal(25, activity.Totals.PagesRead);
    }

    [Fact]
    public async Task Notes_are_the_callers_own_of_that_day_and_never_another_readers()
    {
        var series = _db.SeedSeries("S");
        var secret = _db.SeedSeries("Secret", configure: s => s.Incognito = IncognitoMode.Full);
        Add(series, Utc(5, 1));
        using (var db = _db.NewContext())
        {
            var chapter = new Chapter { SeriesId = series, Number = 3, Volume = 1, Title = "Rain" };
            var hidden = new Chapter { SeriesId = secret, Number = 1 };
            db.Chapters.AddRange(chapter, hidden);
            db.SaveChanges();
            ChapterNote Note(int author, string text, DateTime at, NoteVisibility seen = NoteVisibility.Private, Chapter? on = null) => new()
            {
                AuthorId = author, SeriesId = (on ?? chapter).SeriesId, ChapterId = (on ?? chapter).Id, Body = text, CreatedAt = at, Visibility = seen,
            };
            db.ChapterNotes.AddRange(
                Note(_reader, "late", Utc(5, 1, 22)),
                Note(_reader, "early", Utc(5, 1, 8), NoteVisibility.Shared),
                Note(_reader, "day after", Utc(5, 2)),
                Note(_reader, "incognito", Utc(5, 1), on: hidden),
                Note(_other, "theirs, shared", Utc(5, 1), NoteVisibility.Shared),
                Note(_other, "theirs", Utc(5, 1)));
            db.SaveChanges();
        }

        var day = await DayAsync(new(2026, 5, 1));

        Assert.Equal(["early", "late"], day.Notes.Select(n => n.Text));
        Assert.Equal(("S", 3m, 1, "Rain"), (day.Notes[0].SeriesTitle, day.Notes[0].ChapterNumber, day.Notes[0].Volume, day.Notes[0].ChapterTitle));

        // An admin looking at the reader's day sees the reading, and neither person's notes.
        var seen = await Service(_other).DayAsync(_reader, new(2026, 5, 1), 0, CancellationToken.None);
        Assert.Equal(1, seen.Chapters);
        Assert.Empty(seen.Notes);
    }
}
