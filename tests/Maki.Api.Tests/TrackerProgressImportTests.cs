using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Scrobbling;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>Marking chapters read up to a tracker's number (#408).</summary>
public sealed class TrackerProgressImportTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly ServiceProvider _services;
    private readonly int _user;

    public TrackerProgressImportTests()
    {
        _services = new ServiceCollection()
            .AddLogging()
            .AddScoped(_ => _db.NewContext())
            .AddSingleton<ReadingProgressGate>()
            .AddScoped<ReadingProgressService>()
            .AddScoped<ReadingStatusService>()
            .BuildServiceProvider();
        _user = _db.SeedUser("reader", MakiPermission.None);
    }

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
    }

    private TrackerProgressImportService Importer() =>
        new(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TrackerProgressImportService>.Instance);

    private Task<IReadOnlyList<TrackerProgressImportService.ImportedSeries>> ImportAsync(
        ListTracker tracker, bool ownsKavita = false, bool allRootFolders = true, IReadOnlySet<int>? skip = null) =>
        Importer().ImportAsync(
            _user, allRootFolders, ownsKavita, tracker, () => Task.FromResult(true), CancellationToken.None, skip);

    private static ListTracker Tracker(
        int chapters, ScrobbleStatus status = ScrobbleStatus.Reading, string remoteId = "100", string name = "anilist") =>
        new(name) { Entries = [new RemoteListEntry(remoteId, status, "Remote", Chapters: chapters)] };

    private int Series(params decimal?[] numbers)
    {
        var id = _db.SeedSeries("Series", configure: s => s.AniListId = 100);
        AddChapters(id, numbers);
        return id;
    }

    private void AddChapters(int seriesId, params decimal?[] numbers)
    {
        using var db = _db.NewContext();
        db.Chapters.AddRange(numbers.Select(n => new Chapter
        {
            SeriesId = seriesId, Number = n, Language = "en", Title = n is null ? "Special" : null,
        }));
        db.SaveChanges();
    }

    private void Progress(int seriesId, decimal number, Action<ChapterProgress> configure)
    {
        using var db = _db.NewContext();
        var chapter = db.Chapters.IgnoreQueryFilters().AsEnumerable()
            .Single(c => c.SeriesId == seriesId && c.Number == number);
        var row = new ChapterProgress
        {
            UserId = _user, SeriesId = seriesId, ChapterId = chapter.Id,
            StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        configure(row);
        db.ChapterProgress.Add(row);
        db.SaveChanges();
    }

    private void Status(int seriesId, ReadingStatus status)
    {
        using var db = _db.NewContext();
        db.UserSeriesStates.IgnoreQueryFilters()
            .Where(s => s.UserId == _user && s.SeriesId == seriesId).ExecuteDelete();
        db.UserSeriesStates.Add(new UserSeriesState
        {
            UserId = _user, SeriesId = seriesId, Status = status, UpdatedAt = DateTime.UtcNow,
        });
        db.SaveChanges();
    }

    private void Mark(int seriesId, double maxChapter, int? kavitaSeriesId = null)
    {
        using var db = _db.NewContext();
        db.ReadingStates.Add(new ReadingState
        {
            UserId = _user, SeriesId = seriesId, Title = "Series", MaxChapter = maxChapter,
            KavitaSeriesId = kavitaSeriesId,
            LastProgressAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        db.SaveChanges();
    }

    private void Pushed(int chapter, int before)
    {
        using var db = _db.NewContext();
        db.TrackerPushes.Add(new TrackerPush
        {
            UserId = _user, Service = "anilist", RemoteId = "100", Chapter = chapter, Before = before,
        });
        db.SaveChanges();
    }

    private List<decimal?> Read(int seriesId)
    {
        using var db = _db.NewContext();
        return (from p in db.ChapterProgress.IgnoreQueryFilters()
                join c in db.Chapters.IgnoreQueryFilters() on p.ChapterId equals c.Id
                where p.UserId == _user && p.SeriesId == seriesId && p.Completed
                select c.Number).AsEnumerable().Order().ToList();
    }

    private double? MarkOf(int seriesId)
    {
        using var db = _db.NewContext();
        return db.ReadingStates.IgnoreQueryFilters()
            .Where(r => r.SeriesId == seriesId).Select(r => (double?)r.MaxChapter).Max();
    }

    private ReadingStatus? StatusOf(int seriesId)
    {
        using var db = _db.NewContext();
        return db.UserSeriesStates.IgnoreQueryFilters()
            .Where(s => s.UserId == _user && s.SeriesId == seriesId).Select(s => (ReadingStatus?)s.Status).FirstOrDefault();
    }

    [Fact]
    public async Task Marks_every_chapter_up_to_the_number_and_keeps_out_of_the_stats()
    {
        var series = Series(1, 2, 2.5m, 3, 3.5m, 4, null);

        var imported = await ImportAsync(Tracker(3));

        Assert.Equal([1m, 2m, 2.5m, 3m], Read(series));
        Assert.Equal(3, MarkOf(series));
        Assert.Equal(ReadingStatus.Reading, StatusOf(series));
        var row = Assert.Single(imported);
        Assert.Equal((4, 3m), (row.Marked, row.Chapter));
        using var db = _db.NewContext();
        Assert.Empty(db.StatsEvents.IgnoreQueryFilters());
        Assert.All(db.ChapterProgress.IgnoreQueryFilters(), p => Assert.True(p is { External: true, BulkMarked: true, PageCount: 0 }));
    }

    [Fact]
    public async Task A_second_run_changes_nothing()
    {
        Series(1, 2, 3);
        await ImportAsync(Tracker(2));

        Assert.Empty(await ImportAsync(Tracker(2)));
    }

    // The mark must not pass the listing: Smart Download starts after it.
    [Fact]
    public async Task A_number_past_the_listing_stops_the_mark_at_the_last_listed_chapter_and_catches_up_later()
    {
        var series = Series(1, 2);

        await ImportAsync(Tracker(500));
        Assert.Equal(2, MarkOf(series));

        AddChapters(series, 3);
        await ImportAsync(Tracker(500));
        Assert.Equal([1m, 2m, 3m], Read(series));
    }

    [Fact]
    public async Task Never_goes_back_and_leaves_a_chapter_marked_unread_alone()
    {
        var series = Series(1, 2, 3, 4);
        Mark(series, 4);
        Progress(series, 4, p => p.Completed = true);
        Progress(series, 2, p => p.UnreadAt = DateTime.UtcNow);

        await ImportAsync(Tracker(3));

        Assert.Equal([1m, 3m, 4m], Read(series));
        Assert.Equal(4, MarkOf(series));
    }

    [Fact]
    public async Task A_half_read_chapter_is_finished_with_its_position_kept()
    {
        var series = Series(1);
        Progress(series, 1, p => { p.PageIndex = 7; p.PageCount = 20; });

        await ImportAsync(Tracker(1));

        using var db = _db.NewContext();
        var row = db.ChapterProgress.IgnoreQueryFilters().Single(p => p.SeriesId == series);
        Assert.True(row is { Completed: true, PageIndex: 7, PageCount: 20, BulkMarked: true, External: true });
    }

    // A bogus chapter 123 was pushed before it was removed, or the full count of a series marked Completed.
    [Fact]
    public async Task A_number_Maki_sent_counts_as_the_one_it_replaced()
    {
        var series = Series(1, 2, 3, 4, 5);
        Mark(series, 123);
        Pushed(123, before: 2);

        await ImportAsync(Tracker(123));
        Assert.Equal([1m, 2m], Read(series));

        // The reader moved the entry since, in either direction.
        await ImportAsync(Tracker(3));
        Assert.Equal([1m, 2m, 3m], Read(series));
        await ImportAsync(Tracker(124));
        Assert.Equal([1m, 2m, 3m, 4m, 5m], Read(series));
    }

    [Fact]
    public async Task A_number_Maki_sent_to_one_tracker_says_nothing_about_the_same_number_on_another()
    {
        var series = _db.SeedSeries("Series", configure: s => { s.AniListId = 100; s.MalId = 100; });
        AddChapters(series, 1, 2, 3);
        Pushed(3, before: 0);

        Assert.Empty(await ImportAsync(Tracker(3)));
        await ImportAsync(Tracker(3, name: "mal"));

        Assert.Equal([1m, 2m, 3m], Read(series));
    }

    [Fact]
    public async Task A_series_whose_Kavita_progress_could_not_be_read_waits_for_the_next_sync()
    {
        var series = Series(1);

        Assert.Empty(await ImportAsync(Tracker(1), skip: new HashSet<int> { series }));
        Assert.Empty(Read(series));
        Assert.Null(MarkOf(series));
    }

    // The tracker is ahead, but only of the listing: no chapter past the mark was read.
    [Fact]
    public async Task Filling_a_gap_behind_the_mark_does_not_resume_a_series_on_hold()
    {
        var series = Series(1, 2, 5);
        Mark(series, 5);
        Progress(series, 1, p => p.Completed = true);
        Progress(series, 5, p => p.Completed = true);
        Status(series, ReadingStatus.OnHold);

        await ImportAsync(Tracker(500));

        Assert.Equal([1m, 2m, 5m], Read(series));
        Assert.Equal(ReadingStatus.OnHold, StatusOf(series));
    }

    [Theory]
    // Unstarted here: the tracker's hold or drop comes along, or the other trackers would get Reading.
    [InlineData(ReadingStatus.PlanToRead, ScrobbleStatus.Dropped, 0, ReadingStatus.Dropped)]
    [InlineData(ReadingStatus.PlanToRead, ScrobbleStatus.Paused, 0, ReadingStatus.OnHold)]
    // Read further elsewhere: resumed.
    [InlineData(ReadingStatus.OnHold, ScrobbleStatus.Reading, 1, ReadingStatus.Reading)]
    // Only filling in chapters behind the mark, or no sign of resuming.
    [InlineData(ReadingStatus.OnHold, ScrobbleStatus.Reading, 2, ReadingStatus.OnHold)]
    [InlineData(ReadingStatus.Dropped, ScrobbleStatus.Dropped, 1, ReadingStatus.Dropped)]
    [InlineData(ReadingStatus.Completed, ScrobbleStatus.Completed, 1, ReadingStatus.Completed)]
    public async Task Moves_the_reading_status_only_when_the_tracker_shows_new_reading(
        ReadingStatus before, ScrobbleStatus remote, int mark, ReadingStatus after)
    {
        var series = Series(1, 2, 3);
        Status(series, before);
        if (mark > 0)
        {
            Mark(series, mark);
        }

        await ImportAsync(Tracker(2, remote));

        Assert.Equal([1m, 2m], Read(series));
        Assert.Equal(after, StatusOf(series));
    }

    [Fact]
    public async Task Skips_incognito_series_and_ones_outside_the_readers_folders()
    {
        var incognito = _db.SeedSeries("Hidden", configure: s => { s.AniListId = 100; s.Incognito = IncognitoMode.Full; });
        AddChapters(incognito, 1);
        Assert.Empty(await ImportAsync(Tracker(1)));

        var elsewhere = Series(1);
        Assert.Empty(await ImportAsync(Tracker(1), allRootFolders: false));
        Assert.Empty(Read(elsewhere));
    }

    [Fact]
    public async Task Reads_the_entry_a_Kavita_series_was_mapped_to_and_none_when_it_is_ignored()
    {
        var series = Series(1, 2, 3);
        Mark(series, 0, kavitaSeriesId: 9);
        void Map(string remoteId)
        {
            using var db = _db.NewContext();
            db.ScrobbleMappings.IgnoreQueryFilters().ExecuteDelete();
            db.ScrobbleMappings.Add(new ScrobbleMapping
            {
                UserId = _user, KavitaSeriesId = 9, Service = "anilist", RemoteId = remoteId, Method = "manual",
                UpdatedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        Map("");
        Assert.Empty(await ImportAsync(Tracker(3), ownsKavita: true));

        Map("200");
        Assert.Empty(await ImportAsync(Tracker(3), ownsKavita: true));
        await ImportAsync(Tracker(2, remoteId: "200"), ownsKavita: true);
        Assert.Equal([1m, 2m], Read(series));
    }

    [Theory]
    [InlineData("anilist", "11")]
    [InlineData("mal", "12")]
    [InlineData("mangabaka", "13")]
    [InlineData("kitsu", "14")]
    [InlineData("mangaupdates", "ABC1")]
    public async Task Matches_every_tracker_by_its_own_id(string service, string remoteId)
    {
        var series = _db.SeedSeries("Series", configure: s =>
        {
            s.AniListId = 11;
            s.MalId = 12;
            s.MangaBakaId = 13;
            s.KitsuId = 14;
            s.MangaUpdatesId = "abc1";
        });
        AddChapters(series, 1);

        await ImportAsync(Tracker(1, remoteId: remoteId, name: service));

        Assert.Equal([1m], Read(series));
    }

    private ScrobbleService Scrobbler(FakeUserSettingsStore settings) =>
        new(_services.GetRequiredService<IServiceScopeFactory>(), null!, settings, null!, null!, null!, null!, null!, null!,
            null!, null!, NullLogger<ScrobbleService>.Instance);

    [Fact]
    public async Task The_pass_runs_only_for_trackers_switched_on_and_survives_one_that_fails()
    {
        var series = Series(1, 2);
        var settings = new FakeUserSettingsStore(_db);
        var off = new ListTracker("mal") { Entries = [] };
        var broken = new ListTracker("kitsu") { Throw = new TrackerException("Kitsu said no") };
        var on = Tracker(2);
        await settings.SetAsync(_user, SettingKeys.ScrobbleImportProgressKey("kitsu"), "true");
        await settings.SetAsync(_user, SettingKeys.ScrobbleImportProgressKey("anilist"), "true");

        var chapters = await Scrobbler(settings).ImportPassAsync(
            _user, [off, broken, on], ownsKavita: false, Importer(), [], CancellationToken.None);

        Assert.Equal(2, chapters);
        Assert.Equal(0, off.Lists);
        Assert.Equal([1m, 2m], Read(series));
        using var db = _db.NewContext();
        Assert.Equal(["scrobble.log.importFailed", "scrobble.log.imported"],
            db.ScrobbleLog.IgnoreQueryFilters().OrderBy(l => l.Id).Select(l => l.MessageKey!).ToList());
    }

    // Otherwise a first import of a long list has the next sync ask the tracker about every series in it.
    [Fact]
    public async Task The_next_push_pass_does_not_ask_the_tracker_about_a_series_just_imported()
    {
        var series = Series(1, 2, 3);
        var settings = new FakeUserSettingsStore(_db);
        var tracker = Tracker(3);
        await settings.SetAsync(_user, SettingKeys.ScrobbleImportProgressKey("anilist"), "true");
        var service = Scrobbler(settings);

        await service.ImportPassAsync(_user, [tracker], ownsKavita: false, Importer(), [], CancellationToken.None);
        var counts = await service.NativePassAsync(_user, [tracker], ownsKavita: false, CancellationToken.None);

        // GetEntryAsync throws here, which would count as an error.
        Assert.Equal(new ScrobbleService.PassCounts(0, 1, 0), counts);
        using var db = _db.NewContext();
        var state = db.SeriesScrobbleStates.IgnoreQueryFilters().Single(s => s.SeriesId == series);
        Assert.Equal(("100", 3, ""), (state.RemoteId, state.Chapter, state.Error ?? ""));
        Assert.False(state.Pushed);
        Assert.Empty(db.TrackerPushes.IgnoreQueryFilters());
    }

    [Fact]
    public async Task Switched_off_while_the_list_was_read_marks_nothing()
    {
        var series = Series(1);

        await Importer().ImportAsync(
            _user, true, false, Tracker(1), () => Task.FromResult(false), CancellationToken.None);

        Assert.Empty(Read(series));
    }

    private sealed class FakeUserSettingsStore(TestDb db) : IUserSettingsStore
    {
        public Task<string?> GetAsync(int userId, string key, CancellationToken ct = default)
        {
            using var context = db.NewContext();
            return Task.FromResult(context.UserSettings
                .Where(s => s.UserId == userId && s.Key == key)
                .Select(s => s.Value)
                .FirstOrDefault());
        }

        public Task SetAsync(int userId, string key, string? value, CancellationToken ct = default)
        {
            using var context = db.NewContext();
            var row = context.UserSettings.FirstOrDefault(s => s.UserId == userId && s.Key == key);
            if (row is null)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    context.UserSettings.Add(new UserSetting { UserId = userId, Key = key, Value = value });
                }
            }
            else if (string.IsNullOrWhiteSpace(value))
            {
                context.UserSettings.Remove(row);
            }
            else
            {
                row.Value = value;
            }

            context.SaveChanges();
            return Task.CompletedTask;
        }
    }

    private sealed class ListTracker(string name) : IScrobbleTracker
    {
        public IReadOnlyList<RemoteListEntry> Entries { get; init; } = [];
        public Exception? Throw { get; init; }
        public int Lists { get; private set; }

        public string Name => name;
        public string Label => name;
        public bool UsesOAuth => false;
        public Task<bool> ConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default) => Task.FromResult(true);
        public Task<string?> UsernameAsync(int userId, CancellationToken ct = default) => Task.FromResult<string?>(null);

        public Task<IReadOnlyList<RemoteListEntry>> ListAsync(
            int userId, IReadOnlyCollection<ScrobbleStatus> statuses, CancellationToken ct = default)
        {
            Lists++;
            return Throw is null ? Task.FromResult(Entries) : Task.FromException<IReadOnlyList<RemoteListEntry>>(Throw);
        }

        public Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task UpdateAsync(int userId, string remoteId, int chapter, int volume, ScrobbleStatus status,
            CancellationToken ct = default, bool keepStatus = false) => throw new NotSupportedException();
        public Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(int userId, string title, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public string EntryUrl(string remoteId) => remoteId;
    }

    [Fact]
    public async Task Nothing_is_marked_where_the_numbers_start_over_in_each_volume()
    {
        var id = _db.SeedSeries("Series", configure: s => s.AniListId = 100);
        using (var db = _db.NewContext())
        {
            db.Chapters.AddRange(from v in Enumerable.Range(1, 2) from n in Enumerable.Range(1, 3)
                select new Chapter { SeriesId = id, Number = n, Volume = v, Language = "en" });
            db.SaveChanges();
        }

        await ImportAsync(Tracker(2));

        Assert.Empty(Read(id));
    }
}
