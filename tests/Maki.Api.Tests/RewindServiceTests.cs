using Maki.Api.Dtos;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>The year Rewind draws: one record per read, and the card Home offers it with.</summary>
public sealed class RewindServiceTests : IDisposable
{
    private const int Reader = 1;
    private static readonly DateTime Christmas = new(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

    private readonly TestDb _db = new();
    private readonly Settings _settings = new();

    public void Dispose() => _db.Dispose();

    private sealed class Settings : IUserSettingsStore
    {
        public readonly Dictionary<(int, string), string?> Values = [];

        /// <summary>Held up after reading, so that two saves at once both see the old value unless they take turns.</summary>
        public TimeSpan Reading;

        public async Task<string?> GetAsync(int userId, string key, CancellationToken ct = default)
        {
            var value = Values.GetValueOrDefault((userId, key));
            if (Reading > TimeSpan.Zero && key == SettingKeys.UiRewind)
            {
                await Task.Delay(Reading, ct);
            }

            return value;
        }

        public Task SetAsync(int userId, string key, string? value, CancellationToken ct = default)
        {
            Values[(userId, key)] = value;
            return Task.CompletedTask;
        }
    }

    private sealed class Caller(IReadOnlySet<int>? folders) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public int UserId => Reader;
        public string UserName => "reader";
        public MakiPermission Permissions => MakiPermission.None;
        public bool AllRootFolders => folders is null;
        public IReadOnlySet<int> RootFolderIds => folders ?? new HashSet<int>();
        public string MaxContentRating => "pornographic";
    }

    /// <param name="folders">The root folders the caller may see, or null for all of them.</param>
    private RewindService Service(DateTime? now = null, MakiDbContext? db = null, IReadOnlySet<int>? folders = null,
        MangaBakaLocalStore? catalogue = null) => new(
        db ?? _db.NewContext(Reader), _settings,
        catalogue ?? new MangaBakaLocalStore(new MangaBakaDumpOptions("", ""), NullLogger<MangaBakaLocalStore>.Instance),
        new Caller(folders),
        new StoppedClock(new DateTimeOffset(now ?? Christmas)));

    private Task<RewindDto> YearAsync(int year = 2026, DateTime? now = null) =>
        Service(now).GetAsync(Reader, year, 0, CancellationToken.None);

    private void Read(int? seriesId, DateTime at, int count = 1, StatsEventType type = StatsEventType.ChaptersRead,
        string? key = null, string title = "Series", int? userId = Reader, string? payload = null)
    {
        using var db = _db.NewContext();
        db.StatsEvents.Add(new StatsEvent
        {
            Type = type, UserId = userId, SeriesId = seriesId, SeriesKey = key ?? $"key:{seriesId}", SeriesTitle = title,
            Value = count, Timestamp = at, PayloadJson = payload
        });
        db.SaveChanges();
    }

    private void Progress(int seriesId, int chapters, int read, DateTime started)
    {
        using var db = _db.NewContext();
        for (var i = 1; i <= chapters; i++)
        {
            var chapter = new Chapter { SeriesId = seriesId, Number = i };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            if (i <= read)
            {
                db.ChapterProgress.Add(new ChapterProgress
                {
                    UserId = Reader, SeriesId = seriesId, ChapterId = chapter.Id, PageCount = 20, Completed = true,
                    StartedAt = started, UpdatedAt = started
                });
            }
        }

        db.SaveChanges();
    }

    private static DateTime Utc(int month, int day, int hour = 12, int minute = 0, int year = 2026) =>
        new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Reads_come_in_order_with_their_day_minute_and_count()
    {
        var a = _db.SeedSeries("A");
        var b = _db.SeedSeries("B");
        Read(b, Utc(7, 21, 3, 36), 2);
        Read(a, Utc(7, 19, 22, 5));

        var year = await YearAsync();

        Assert.Equal(3, year.Chapters);
        Assert.Equal(new DateOnly(2026, 7, 19), year.FirstDay);
        Assert.Equal(new DateOnly(2026, 12, 27), year.LastDay);
        Assert.Equal([0, 0, 22 * 60 + 5, 1], year.Reads[0]);
        Assert.Equal([1, 2, 3 * 60 + 36, 2], year.Reads[1]);
        Assert.Equal([a, b], year.Series.Select(s => s.SeriesId!.Value));
    }

    [Fact]
    public async Task The_year_starts_on_the_first_of_january_for_somebody_who_read_before()
    {
        var a = _db.SeedSeries("A");
        Read(a, Utc(12, 30, year: 2025));
        Read(a, Utc(3, 2));

        var year = await YearAsync();

        Assert.Equal(new DateOnly(2026, 1, 1), year.FirstDay);
        Assert.Equal(60, Assert.Single(year.Reads)[1]);
        Assert.False(year.Series[0].Started);
    }

    [Fact]
    public async Task A_past_year_ends_on_new_years_eve()
    {
        Read(_db.SeedSeries("A"), Utc(3, 2, year: 2025));

        Assert.Equal(new DateOnly(2025, 12, 31), (await YearAsync(2025)).LastDay);
    }

    [Fact]
    public async Task Days_and_minutes_are_the_readers_own()
    {
        _settings.Values[(Reader, SettingKeys.UserTimeZone)] = "Europe/Berlin";
        var a = _db.SeedSeries("A");
        // 23:30 UTC on New Year's Eve is half past midnight in Berlin.
        Read(a, Utc(12, 31, 23, 30, 2025));

        var year = await YearAsync();

        Assert.Equal([0, 0, 30, 1], Assert.Single(year.Reads));
        Assert.Empty((await YearAsync(2025)).Reads);
    }

    [Fact]
    public async Task Volumes_are_pieces_too_but_counted_apart()
    {
        var a = _db.SeedSeries("A");
        Read(a, Utc(5, 1), 2, StatsEventType.VolumesRead);
        Read(a, Utc(5, 2), 600, StatsEventType.ReadingTime);

        var year = await YearAsync();

        Assert.Equal(0, year.Chapters);
        Assert.Equal(2, year.Volumes);
        Assert.Equal(600, year.ReadingSeconds);
        Assert.Equal(2, Assert.Single(year.Reads)[3]);
    }

    [Fact]
    public async Task Incognito_series_and_other_readers_stay_out()
    {
        Read(_db.SeedSeries("Secret", configure: s => s.Incognito = IncognitoMode.Full), Utc(5, 1));
        Read(_db.SeedSeries("Theirs"), Utc(5, 1), userId: _db.SeedUser());

        var year = await YearAsync();

        Assert.Empty(year.Reads);
        Assert.Empty(year.Series);
    }

    [Fact]
    public async Task A_removed_series_keeps_its_title_and_genres()
    {
        Read(null, Utc(5, 1), key: "gone", title: "Gone", payload: """{"genres":["Drama"]}""");

        var series = Assert.Single((await YearAsync()).Series);

        Assert.Null(series.SeriesId);
        Assert.Equal("Gone", series.Title);
        Assert.Equal(["Drama"], series.Genres);
        Assert.Null(series.Left);
        Assert.Null(series.Mature);
    }

    private void Removed(string key, DateTime at, string payload) =>
        Read(null, at, type: StatsEventType.SeriesRemoved, key: key, title: "Gone", userId: null, payload: payload);

    [Fact]
    public async Task A_removed_series_keeps_the_cover_and_genres_its_removal_saved()
    {
        Read(null, Utc(5, 1), key: "mb:7", title: "Gone");
        Removed("mb:7", Utc(6, 1), """{"providerId":"7","coverUrl":"https://covers/old","genres":["Action"],"rootFolderId":1}""");
        // Removed, added and removed again: the last time counts.
        Removed("mb:7", Utc(8, 1), """{"providerId":"7","coverUrl":"https://covers/raw","genres":["Drama","Comedy"],"rootFolderId":1}""");

        var series = Assert.Single((await YearAsync()).Series);

        Assert.Null(series.SeriesId);
        Assert.Equal("https://covers/raw", series.CoverUrl);
        Assert.Equal(["Drama", "Comedy"], series.Genres);
    }

    [Fact]
    public async Task A_removed_series_takes_the_small_cover_when_the_catalogue_has_it()
    {
        using var dump = new DumpDbBuilder();
        dump.AddSeries(7, "Gone");
        using (var conn = new SqliteConnection($"Data Source={dump.Path};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE series SET cover_x250_x2 = 'https://covers/small'";
            cmd.ExecuteNonQuery();
        }

        Read(null, Utc(5, 1), key: "mb:7", title: "Gone");
        Removed("mb:7", Utc(6, 1), """{"providerId":"7","coverUrl":"https://covers/raw","rootFolderId":1}""");
        var catalogue = new MangaBakaLocalStore(
            new MangaBakaDumpOptions(dump.Path, ""), NullLogger<MangaBakaLocalStore>.Instance);

        var year = await Service(catalogue: catalogue).GetAsync(Reader, 2026, 0, CancellationToken.None);

        Assert.Equal("https://covers/small", Assert.Single(year.Series).CoverUrl);
    }

    [Theory]
    [InlineData(1, "https://covers/raw", new[] { "Drama" })]
    [InlineData(2, null, new string[0])]
    public async Task A_removed_series_shows_more_than_its_title_only_to_those_who_could_see_its_folder(
        int folder, string? cover, string[] genres)
    {
        Read(null, Utc(5, 1), key: "mb:7", title: "Gone");
        Removed("mb:7", Utc(6, 1), $$"""{"providerId":"7","coverUrl":"https://covers/raw","genres":["Drama"],"rootFolderId":{{folder}}}""");

        var year = await Service(folders: new HashSet<int> { 1 }).GetAsync(Reader, 2026, 0, CancellationToken.None);

        var series = Assert.Single(year.Series);
        Assert.Equal(cover, series.CoverUrl);
        Assert.Equal(genres, series.Genres);
    }

    [Fact]
    public async Task A_series_added_again_where_the_caller_cannot_see_it_gets_no_cover_from_its_removal()
    {
        var id = _db.SeedSeries("Hidden");
        Read(id, Utc(4, 1), key: "mb:7", title: "Hidden");
        Removed("mb:7", Utc(3, 1), """{"providerId":"7","coverUrl":"https://covers/raw"}""");

        var year = await Service(db: _db.NewContext(Reader, allRootFolders: false), folders: new HashSet<int>())
            .GetAsync(Reader, 2026, 0, CancellationToken.None);

        Assert.Null(Assert.Single(year.Series).CoverUrl);
    }

    [Fact]
    public async Task A_series_in_a_folder_the_caller_cannot_see_keeps_only_its_title()
    {
        var id = _db.SeedSeries("Hidden", configure: s => s.ContentRating = "Safe");
        Progress(id, chapters: 30, read: 2, Utc(4, 1));
        Read(id, Utc(4, 1), 2, title: "Hidden");

        var year = await Service(db: _db.NewContext(Reader, allRootFolders: false)).GetAsync(Reader, 2026, 0, CancellationToken.None);

        var series = Assert.Single(year.Series);
        Assert.Equal("Hidden", series.Title);
        Assert.Null(series.SeriesId);
        Assert.Null(series.CoverUrl);
        Assert.Null(series.Left);
        Assert.Null(series.Mature);
        Assert.Null(series.Rating);
        Assert.Equal(2, year.Chapters);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("Safe", false)]
    [InlineData("Pornographic", true)]
    public async Task A_series_without_a_rating_is_not_taken_for_a_safe_one(string? rating, bool? mature)
    {
        Read(_db.SeedSeries("A", configure: s => s.ContentRating = rating), Utc(5, 1));

        Assert.Equal(mature, Assert.Single((await YearAsync()).Series).Mature);
    }

    [Fact]
    public async Task What_was_read_in_a_later_year_does_not_change_where_a_series_began()
    {
        var id = _db.SeedSeries("A");
        Progress(id, chapters: 10, read: 4, Utc(4, 1, year: 2025));
        Read(id, Utc(4, 1, year: 2025), 4);
        Progress(id, chapters: 20, read: 6, Utc(2, 1));
        Read(id, Utc(2, 1), 6);

        Assert.True(Assert.Single((await YearAsync(2025)).Series).Started);
        Assert.False(Assert.Single((await YearAsync()).Series).Started);
    }

    [Fact]
    public async Task A_series_says_what_is_left_whether_it_is_new_and_what_it_was_rated()
    {
        var fresh = _db.SeedSeries("Fresh", configure: s => s.ContentRating = "Erotica");
        Progress(fresh, chapters: 30, read: 2, Utc(4, 1));
        Read(fresh, Utc(4, 1), 2);
        // Two hundred chapters came in as already read; only one of them was read here.
        var imported = _db.SeedSeries("Imported");
        Progress(imported, chapters: 210, read: 201, Utc(4, 1));
        Read(imported, Utc(4, 2));
        Read(imported, Utc(4, 3), type: StatsEventType.SeriesFinished);
        using (var db = _db.NewContext())
        {
            // Reading it already made the row.
            db.UserSeriesStates.Single(s => s.SeriesId == fresh).Rating = 8;
            db.SaveChanges();
        }

        var series = (await YearAsync()).Series;

        Assert.Equal(28, series[0].Left);
        Assert.True(series[0].Started);
        Assert.True(series[0].Mature);
        Assert.False(series[0].Finished);
        Assert.Equal(8, series[0].Rating);
        Assert.Null(series[0].CommunityRating);
        Assert.Equal(9, series[1].Left);
        Assert.False(series[1].Started);
        Assert.True(series[1].Finished);
    }

    [Theory]
    [InlineData(NewChapterMonitorMode.All, null, 17)]
    // The metadata knows all thirty, but ten of them were turned down.
    [InlineData(NewChapterMonitorMode.All, 30, 17)]
    [InlineData(NewChapterMonitorMode.All, 40, 27)]
    // Every chapter of an unmonitored series is stamped off, which says nothing about the reader.
    [InlineData(NewChapterMonitorMode.None, null, 27)]
    [InlineData(NewChapterMonitorMode.None, 40, 37)]
    public async Task Chapters_switched_off_are_not_left(NewChapterMonitorMode mode, int? total, int left)
    {
        var id = _db.SeedSeries("A", configure: s =>
        {
            s.MonitorNewItems = mode;
            s.TotalChapters = total;
        });
        Progress(id, chapters: 30, read: 3, Utc(4, 1));
        Read(id, Utc(4, 1), 3);
        using (var db = _db.NewContext())
        {
            foreach (var chapter in db.Chapters.Where(c => c.SeriesId == id).ToList())
            {
                chapter.Wanted = mode != NewChapterMonitorMode.None && chapter.Number <= 20;
            }

            db.SaveChanges();
        }

        Assert.Equal(left, Assert.Single((await YearAsync()).Series).Left);
    }

    // ---- the card on Home ----

    [Theory]
    [InlineData(12, 19, null)]
    [InlineData(12, 20, 2026)]
    [InlineData(12, 31, 2026)]
    [InlineData(1, 1, 2025)]
    [InlineData(1, 15, 2025)]
    [InlineData(1, 16, null)]
    [InlineData(6, 1, null)]
    public void The_card_is_there_around_new_year(int month, int day, int? year) =>
        Assert.Equal(year, RewindService.SeasonYear(new DateOnly(2026, month, day)));

    [Fact]
    public async Task The_card_needs_twenty_chapters()
    {
        var a = _db.SeedSeries("A");
        Read(a, Utc(5, 1), 19);
        Assert.False((await Service().CardAsync(Reader, 0, CancellationToken.None)).Show);

        Read(a, Utc(5, 2));
        Assert.True((await Service().CardAsync(Reader, 0, CancellationToken.None)).Show);
        Assert.False((await Service(Utc(12, 1)).CardAsync(Reader, 0, CancellationToken.None)).Show);
    }

    [Fact]
    public async Task The_card_remembers_where_somebody_left_off_until_the_next_year()
    {
        Read(_db.SeedSeries("A"), Utc(5, 1), 40);
        var service = Service();

        await service.SaveCardAsync(Reader, 2026, 0, new RewindCardUpdate(Page: "dial"), CancellationToken.None);
        Assert.Equal(new RewindCardDto(true, 2026, false, "dial"), await service.CardAsync(Reader, 0, CancellationToken.None));

        await service.SaveCardAsync(Reader, 2026, 0, new RewindCardUpdate(Hidden: true), CancellationToken.None);
        Assert.False((await service.CardAsync(Reader, 0, CancellationToken.None)).Show);

        await service.SaveCardAsync(Reader, 2026, 0, new RewindCardUpdate(Hidden: false), CancellationToken.None);
        Assert.Equal(new RewindCardDto(true, 2026, false, "dial"), await service.CardAsync(Reader, 0, CancellationToken.None));

        // Watching an older year from the Stats page leaves this year's card alone.
        await service.SaveCardAsync(Reader, 2025, 0, new RewindCardUpdate(Watched: true), CancellationToken.None);
        Assert.True((await service.CardAsync(Reader, 0, CancellationToken.None)).Show);

        await service.SaveCardAsync(Reader, 2026, 0, new RewindCardUpdate(Watched: true), CancellationToken.None);
        Assert.Equal(new RewindCardDto(false, 2026, true, null), await service.CardAsync(Reader, 0, CancellationToken.None));

        using var db = _db.NewContext();
        db.StatsEvents.Add(new StatsEvent
        {
            Type = StatsEventType.ChaptersRead, UserId = Reader, SeriesKey = "x", SeriesTitle = "X", Value = 40,
            Timestamp = Utc(3, 1, year: 2027)
        });
        db.SaveChanges();
        Assert.Equal(new RewindCardDto(true, 2027, false, null),
            await Service(Utc(12, 24, year: 2027)).CardAsync(Reader, 0, CancellationToken.None));
    }

    [Fact]
    public async Task Only_the_year_on_offer_is_remembered()
    {
        Read(_db.SeedSeries("A"), Utc(5, 1), 40);

        // Played from the Stats page in June: the finished year is still offered in December.
        await Service(Utc(6, 1)).SaveCardAsync(Reader, 2026, 0, new RewindCardUpdate(Watched: true), CancellationToken.None);
        Assert.True((await Service().CardAsync(Reader, 0, CancellationToken.None)).Show);

        // Put away, and in January the new year is looked at from the Stats page: the old one stays away.
        var january = Service(Utc(1, 5, year: 2027));
        await january.SaveCardAsync(Reader, 2026, 0, new RewindCardUpdate(Hidden: true), CancellationToken.None);
        await january.SaveCardAsync(Reader, 2027, 0, new RewindCardUpdate(Page: "dial"), CancellationToken.None);
        Assert.Equal(new RewindCardDto(false, 2026, false, null), await january.CardAsync(Reader, 0, CancellationToken.None));
    }

    // Offsets as the browser sends them: -540 is UTC+9, where the 20th has begun at 16:00 UTC on the 19th.
    [Fact]
    public async Task Without_a_stored_zone_the_card_is_put_away_on_the_readers_own_day()
    {
        Read(_db.SeedSeries("A"), Utc(5, 1), 40);
        var evening = Service(new DateTime(2026, 12, 19, 16, 0, 0, DateTimeKind.Utc));
        Assert.True((await evening.CardAsync(Reader, -540, CancellationToken.None)).Show);

        await evening.SaveCardAsync(Reader, 2026, -540, new RewindCardUpdate(Hidden: true), CancellationToken.None);

        Assert.False((await evening.CardAsync(Reader, -540, CancellationToken.None)).Show);
    }

    [Fact]
    public async Task Two_saves_at_once_keep_what_the_other_wrote()
    {
        Read(_db.SeedSeries("A"), Utc(5, 1), 40);
        _settings.Reading = TimeSpan.FromMilliseconds(30);

        await Task.WhenAll(
            Service().SaveCardAsync(Reader, 2026, 0, new RewindCardUpdate(Page: "dial"), CancellationToken.None),
            Service().SaveCardAsync(Reader, 2026, 0, new RewindCardUpdate(Hidden: true), CancellationToken.None));

        Assert.Equal(new RewindCardDto(false, 2026, false, "dial"), await Service().CardAsync(Reader, 0, CancellationToken.None));
    }

    [Fact]
    public async Task A_card_state_that_does_not_parse_reads_as_unseen()
    {
        Read(_db.SeedSeries("A"), Utc(5, 1), 40);
        _settings.Values[(Reader, SettingKeys.UiRewind)] = "{nonsense";

        Assert.Equal(new RewindCardDto(true, 2026, false, null), await Service().CardAsync(Reader, 0, CancellationToken.None));
    }

    private Task<RewindDto> MonthAsync(int month, int year = 2026, DateTime? now = null) =>
        Service(now).GetAsync(Reader, year, 0, CancellationToken.None, month);

    [Fact]
    public async Task A_month_holds_its_own_reads_and_days()
    {
        var a = _db.SeedSeries("A");
        var b = _db.SeedSeries("B");
        Read(a, Utc(10, 31, 23, 59));
        Read(a, Utc(11, 1));
        Read(b, Utc(11, 30, 23, 59), 3);
        Read(b, Utc(12, 1));

        var month = await MonthAsync(11);

        Assert.Equal(11, month.Month);
        Assert.Equal(new DateOnly(2026, 11, 1), month.FirstDay);
        Assert.Equal(new DateOnly(2026, 11, 30), month.LastDay);
        Assert.Equal(4, month.Chapters);
        Assert.Equal([0, 29], month.Reads.Select(r => r[1]));
        Assert.Equal([false, true], month.Series.Select(s => s.Started));
        Assert.Null((await YearAsync()).Month);
    }

    [Fact]
    public async Task A_running_month_ends_today()
    {
        var a = _db.SeedSeries("A");
        Read(a, Utc(11, 5));
        Read(a, Utc(12, 5));

        Assert.Equal(new DateOnly(2026, 12, 27), (await MonthAsync(12)).LastDay);
    }

    /// <summary>Enough for a Rewind: ten chapters on three days.</summary>
    private void Month(int seriesId, int month, int year = 2026, int chapters = 10)
    {
        Read(seriesId, Utc(month, 3, year: year), chapters - 2);
        Read(seriesId, Utc(month, 4, year: year));
        Read(seriesId, Utc(month, 5, year: year));
    }

    private int Covered(string title) => _db.SeedSeries(title, configure: s => s.CoverPath = "cover.jpg");

    private async Task<List<string>> ShelfAsync(DateTime? now = null) =>
        [.. (await Service(now).ShelfAsync(Reader, 0, own: true, CancellationToken.None))
            .Select(c => c.Month == null ? $"{c.Year}" : $"{c.Year}-{c.Month}")];

    [Fact]
    public async Task The_shelf_has_this_year_then_finished_months_then_the_years_before()
    {
        var a = Covered("A");
        Month(a, 2, 2025);
        Month(a, 10);
        Month(a, 11);
        Month(a, 12);

        Assert.Equal(["2026", "2026-11", "2026-10", "2025-2", "2025"], await ShelfAsync());
        // On the 1st the month that ended is there. The new year has nothing to play yet.
        Assert.Equal(["2026-12", "2026-11", "2026-10", "2025-2", "2026", "2025"], await ShelfAsync(Utc(1, 1, year: 2027)));
    }

    [Fact]
    public async Task The_shelf_holds_twelve_months()
    {
        var a = Covered("A");
        for (var month = 1; month <= 12; month++)
        {
            Month(a, month, 2025);
        }

        Month(a, 1);
        Month(a, 2);

        var shelf = await ShelfAsync();
        Assert.Equal(12, shelf.Count(c => c.Contains('-')));
        Assert.Contains("2025-3", shelf);
        Assert.DoesNotContain("2025-2", shelf);
    }

    [Fact]
    public async Task A_month_needs_three_days_and_ten_chapters()
    {
        var a = Covered("A");
        Read(a, Utc(9, 1), 30);
        Read(a, Utc(9, 2), 30);
        Month(a, 10, chapters: 9);
        Month(a, 11);

        Assert.Equal(["2026", "2026-11"], await ShelfAsync());
    }

    [Fact]
    public async Task The_shelf_follows_the_readers_own_days()
    {
        _settings.Values[(Reader, SettingKeys.UserTimeZone)] = "Pacific/Kiritimati";
        var a = Covered("A");
        Month(a, 11);
        // Already 1 December there, still 30 November in UTC.
        Read(a, Utc(11, 30, 12), 40);

        var november = (await Service(Utc(11, 30, 12)).ShelfAsync(Reader, 0, own: true, CancellationToken.None)).Single(c => c.Month == 11);

        Assert.Equal(10, november.Chapters);
    }

    [Fact]
    public async Task A_card_shows_the_four_most_read_covers_there_are()
    {
        var ids = Enumerable.Range(1, 6).Select(i => Covered($"S{i}")).ToList();
        var bare = _db.SeedSeries("No cover");
        Month(bare, 11, chapters: 50);
        for (var i = 0; i < ids.Count; i++)
        {
            Read(ids[i], Utc(11, 10 + i), i + 1);
        }

        var card = (await Service().ShelfAsync(Reader, 0, own: true, CancellationToken.None)).Single(c => c.Month == 11);

        Assert.Equal(71, card.Chapters);
        Assert.Equal(new[] { ids[5], ids[4], ids[3], ids[2] }.Select(id => $"/api/v1/mediacover/{id}/cover.jpg"),
            card.Covers.Select(c => c.Split('?', '#')[0]));
        // Somebody without the folder gets the card and no picture.
        var blind = await Service(db: _db.NewContext(Reader, allRootFolders: false)).ShelfAsync(Reader, 0, own: true, CancellationToken.None);
        Assert.Empty(blind.Single(c => c.Month == 11).Covers);
    }

    [Fact]
    public async Task Incognito_reads_do_not_make_a_card()
    {
        Month(_db.SeedSeries("Secret", configure: s => s.Incognito = IncognitoMode.Full), 11);

        Assert.Empty(await ShelfAsync());
    }

    [Fact]
    public async Task A_finished_card_is_new_until_it_was_played_and_only_to_its_reader()
    {
        var a = Covered("A");
        Month(a, 10);
        Month(a, 11);
        Month(a, 5, 2025);

        async Task<List<string>> New(bool own = true) =>
            [.. (await Service().ShelfAsync(Reader, 0, own, CancellationToken.None))
                .Where(c => c.New).Select(c => c.Month == null ? $"{c.Year}" : $"{c.Year}-{c.Month}")];

        // The running year is never new.
        Assert.Equal(["2026-11", "2026-10", "2025-5", "2025"], await New());

        await Service().SavePlayedAsync(Reader, 2026, 11, 0, CancellationToken.None);
        await Service().SavePlayedAsync(Reader, 2026, 11, 0, CancellationToken.None);
        await Service().SavePlayedAsync(Reader, 2025, null, 0, CancellationToken.None);
        // Not over yet, so it is still new when it is.
        await Service().SavePlayedAsync(Reader, 2026, 12, 0, CancellationToken.None);
        await Service().SavePlayedAsync(Reader, 2026, null, 0, CancellationToken.None);

        Assert.Equal("2025,2026-11", _settings.Values[(Reader, SettingKeys.UiRewindPlayed)]);
        Assert.Equal(["2026-10", "2025-5"], await New());
        Assert.Empty(await New(own: false));
    }
}
