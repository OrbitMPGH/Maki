using Maki.Api.Dtos;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data.Identity;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>Where a reader stands overall: backlog, what is nearest its end, creators, ratings.</summary>
public sealed class StatsStandingServiceTests : IDisposable
{
    private const int Owner = 1;
    private static readonly DateTime Now = new(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private sealed class NoSettings : IUserSettingsStore
    {
        public Task<string?> GetAsync(int userId, string key, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public Task SetAsync(int userId, string key, string? value, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private StatsStandingService Service(int caller = Owner)
    {
        var settings = new NoSettings();
        var clock = new StoppedClock(new DateTimeOffset(Now));
        var cache = new MemoryCache(new MemoryCacheOptions());
        var db = _db.NewContext(caller);
        return new StatsStandingService(
            db,
            new ReadingBehaviourService(_db.ScopeFactory(), settings, NullLogger<ReadingBehaviourService>.Instance),
            new UserMetricsService(_db.NewContext(), settings, cache, clock),
            new MangaBakaLocalStore(new MangaBakaDumpOptions("", ""),
                NullLogger<MangaBakaLocalStore>.Instance),
            new TestCurrentUser(caller),
            cache);
    }

    private Task<StatsStandingDto> StandingAsync(int userId = Owner, int caller = Owner) =>
        Service(caller).GetAsync(userId, CancellationToken.None);

    private int SeedSeries(string title, Action<Series>? configure = null) =>
        _db.SeedSeries(title, configure: configure);

    /// <summary>
    /// <paramref name="downloaded"/> chapters on disk, the first <paramref name="read"/> completed, of
    /// which the first <paramref name="watched"/> are only ticked off.
    /// </summary>
    private void Seed(int seriesId, int downloaded, int read, int watched = 0, DateTime? at = null,
        int readSeconds = 300, int userId = Owner)
    {
        using var db = _db.NewContext();
        for (var i = 1; i <= downloaded; i++)
        {
            var file = new ChapterFile { SeriesId = seriesId, RelativePath = $"{seriesId}-{i}.cbz", DateAdded = Now };
            db.ChapterFiles.Add(file);
            db.SaveChanges();

            var chapter = new Chapter { SeriesId = seriesId, Number = i, ChapterFileId = file.Id };
            db.Chapters.Add(chapter);
            db.SaveChanges();

            if (i > read)
            {
                continue;
            }

            var isWatched = i <= watched;
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = userId,
                SeriesId = seriesId,
                ChapterId = chapter.Id,
                PageCount = isWatched ? 0 : 20,
                Completed = true,
                Watched = isWatched,
                ReadSeconds = isWatched ? 0 : readSeconds,
                StartedAt = at ?? Now,
                UpdatedAt = at ?? Now
            });
            db.SaveChanges();
        }
    }

    // ---- backlog ----

    [Fact]
    public async Task Watched_chapters_count_as_read_in_the_backlog()
    {
        Seed(SeedSeries("Anime first"), downloaded: 10, read: 4, watched: 2);

        var backlog = (await StandingAsync()).Backlog;

        Assert.Equal(6, backlog.UnreadChapters);
        Assert.Equal(1, backlog.SeriesWithUnread);
        Assert.Null(backlog.HoursAtPace); // four timed chapters is no pace yet
    }

    [Fact]
    public async Task Hours_at_pace_use_the_median_chapter()
    {
        Seed(SeedSeries("Long"), downloaded: 24, read: 12, readSeconds: 300);
        Seed(SeedSeries("Unopened"), downloaded: 6, read: 0);

        var standing = await StandingAsync();

        // The unopened series' six chapters are part of what is left.
        Assert.Equal(18 * 300 / 3600.0, standing.Backlog.HoursAtPace!.Value, 5);
        Assert.Equal(12 * 300, Assert.Single(standing.FinishNext).EtaSeconds);
    }

    [Fact]
    public async Task Fully_incognito_series_stay_out_of_the_backlog()
    {
        Seed(SeedSeries("Secret", s => s.Incognito = IncognitoMode.Full), downloaded: 10, read: 2);
        Seed(SeedSeries("Secret unopened", s => s.Incognito = IncognitoMode.Full), downloaded: 10, read: 0);

        var standing = await StandingAsync();

        Assert.Equal(0, standing.Backlog.UnreadChapters);
        Assert.Equal(0, standing.Backlog.SeriesWithUnread);
        Assert.Empty(standing.FinishNext);
        Assert.Null(standing.LastRead);
    }

    [Fact]
    public async Task Unstarted_series_count_toward_totals_but_are_not_next_to_finish()
    {
        Seed(SeedSeries("Untouched"), downloaded: 10, read: 0);
        Seed(SeedSeries("Done"), downloaded: 5, read: 5);
        Seed(SeedSeries("Started"), downloaded: 6, read: 2);

        var standing = await StandingAsync();

        Assert.Equal(14, standing.Backlog.UnreadChapters);
        Assert.Equal(2, standing.Backlog.SeriesWithUnread);
        Assert.Equal("Started", Assert.Single(standing.FinishNext).Title);
    }

    // ---- finish next ----

    private void SetStatus(int seriesId, ReadingStatus status, int userId = Owner)
    {
        using var db = _db.NewContext();
        // Reading a chapter already made the row.
        var state = db.UserSeriesStates.IgnoreQueryFilters()
            .SingleOrDefault(s => s.UserId == userId && s.SeriesId == seriesId);
        if (state is null)
        {
            state = new UserSeriesState { UserId = userId, SeriesId = seriesId };
            db.UserSeriesStates.Add(state);
        }

        state.Status = status;
        db.SaveChanges();
    }

    [Fact]
    public async Task Finish_next_starts_with_the_shortest_way_to_the_end_however_long_ago_it_was_read()
    {
        Seed(SeedSeries("Far"), downloaded: 40, read: 12);
        Seed(SeedSeries("Near"), downloaded: 10, read: 8, at: Now.AddYears(-1));
        Seed(SeedSeries("Done"), downloaded: 5, read: 5);

        var next = (await StandingAsync()).FinishNext;

        Assert.Equal(["Near", "Far"], next.Select(s => s.Title));
        Assert.Equal((8, 2, 600), (next[0].Read, next[0].Left, next[0].EtaSeconds));
    }

    [Fact]
    public async Task Finish_next_leaves_out_shelved_archived_and_watched_series()
    {
        var held = SeedSeries("On hold");
        var dropped = SeedSeries("Dropped");
        var planned = SeedSeries("Planned");
        foreach (var id in new[] { held, dropped, planned, SeedSeries("Archived", s => s.ArchivedAt = Now) })
        {
            Seed(id, downloaded: 10, read: 3);
        }

        Seed(SeedSeries("Watched only"), downloaded: 10, read: 3, watched: 3);
        SetStatus(held, ReadingStatus.OnHold);
        SetStatus(dropped, ReadingStatus.Dropped);
        SetStatus(planned, ReadingStatus.PlanToRead);

        Assert.Equal("Planned", Assert.Single((await StandingAsync()).FinishNext).Title);
    }

    [Fact]
    public async Task Finish_next_is_kept_to_the_nearest()
    {
        for (var i = 1; i <= StatsStandingService.FinishNextTop + 1; i++)
        {
            Seed(SeedSeries($"S{i:00}"), downloaded: 1 + i, read: 1);
        }

        var next = (await StandingAsync()).FinishNext;

        Assert.Equal(StatsStandingService.FinishNextTop, next.Count);
        Assert.DoesNotContain(next, s => s.Title == $"S{StatsStandingService.FinishNextTop + 1:00}");
    }

    [Fact]
    public async Task What_is_left_is_counted_as_the_reader_counts_it()
    {
        var id = SeedSeries("Two languages");
        Seed(id, downloaded: 4, read: 2);
        using (var db = _db.NewContext())
        {
            var file = db.ChapterFiles.First(f => f.SeriesId == id).Id;
            // Read in English already, switched off, and a whole volume, which always has the switch off.
            db.Chapters.Add(new Chapter { SeriesId = id, Number = 1, Language = "fr", ChapterFileId = file });
            db.Chapters.Add(new Chapter { SeriesId = id, Number = 3.5m, Wanted = false, ChapterFileId = file });
            db.Chapters.Add(new Chapter { SeriesId = id, Volume = 9, Wanted = false, ChapterFileId = file });
            db.Chapters.Add(new Chapter { SeriesId = id, Number = 5 });
            db.SaveChanges();
        }

        var standing = await StandingAsync();

        Assert.Equal(3, Assert.Single(standing.FinishNext).Left);
        var reader = await new ContinueReadingService(_db.NewContext(Owner)).NextForAsync(id, CancellationToken.None);
        Assert.Equal(3, reader!.UnreadChapters);
    }

    [Fact]
    public async Task Only_a_complete_series_wholly_on_disk_is_finished_by_its_last_chapter()
    {
        Seed(SeedSeries("Whole", s => s.Status = SeriesStatus.Completed), downloaded: 5, read: 4);
        Seed(SeedSeries("Longer", s => { s.Status = SeriesStatus.Completed; s.TotalChapters = 90; }), downloaded: 5, read: 4);
        Seed(SeedSeries("Running", s => s.Status = SeriesStatus.Ongoing), downloaded: 5, read: 4);
        var gap = SeedSeries("Gap", s => s.Status = SeriesStatus.Completed);
        Seed(gap, downloaded: 5, read: 4);
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter { SeriesId = gap, Number = 6 });
            db.SaveChanges();
        }

        // Five entries of a series of five, and no chapter 3 among them.
        var hole = SeedSeries("Hole", s => { s.Status = SeriesStatus.Completed; s.TotalChapters = 5; });
        Seed(hole, downloaded: 5, read: 4);
        using (var db = _db.NewContext())
        {
            db.Chapters.Single(c => c.SeriesId == hole && c.Number == 3).Number = 4.5m;
            db.SaveChanges();
        }

        var next = (await StandingAsync()).FinishNext;

        Assert.Equal(5, next.Count);
        Assert.Equal("Whole", Assert.Single(next, s => s.Finishes).Title);
    }

    [Fact]
    public async Task The_last_series_read_is_dated_by_reading_not_by_ticks_or_imports()
    {
        var read = SeedSeries("Really read");
        Seed(read, downloaded: 10, read: 3, at: Now.AddDays(-40));
        Seed(SeedSeries("Watched"), downloaded: 10, read: 3, watched: 3, at: Now);
        var ticked = SeedSeries("Ticked");
        Seed(ticked, downloaded: 10, read: 3, at: Now);
        var dropped = SeedSeries("Dropped");
        Seed(dropped, downloaded: 10, read: 3, at: Now);
        SetStatus(dropped, ReadingStatus.Dropped);
        using (var db = _db.NewContext())
        {
            foreach (var row in db.ChapterProgress.Where(p => p.SeriesId == ticked))
            {
                row.BulkMarked = true;
            }

            db.SaveChanges();
        }

        var last = (await StandingAsync()).LastRead!;

        Assert.Equal("Really read", last.Title);
        Assert.Equal(7, last.Left);
        Assert.Equal(Now.AddDays(-40), last.LastReadAt);
    }

    [Fact]
    public async Task A_typical_sitting_needs_three_timed_ones()
    {
        var id = SeedSeries("Read");
        void Sit(int day, int seconds)
        {
            using var db = _db.NewContext();
            db.ReadingSessions.Add(new ReadingSession
            {
                UserId = Owner, SeriesId = id, StartedAt = Now.AddDays(-day), EndedAt = Now.AddDays(-day).AddSeconds(seconds),
                ActiveSeconds = seconds
            });
            db.SaveChanges();
        }

        Sit(1, 600);
        Sit(2, 1800);
        Assert.Null((await StandingAsync()).MedianSittingSeconds);

        Sit(3, 1200);
        Assert.Equal(1200, (await StandingAsync()).MedianSittingSeconds);
    }

    // ---- creators ----

    [Fact]
    public async Task Creators_split_credits_and_need_two_series()
    {
        Seed(SeedSeries("One", s => { s.AuthorStory = "Ana, Bo"; s.AuthorArt = "Ana"; }), downloaded: 3, read: 2);
        Seed(SeedSeries("Two", s => s.AuthorStory = " Ana "), downloaded: 3, read: 1);
        Seed(SeedSeries("Three", s => s.AuthorArt = "bo"), downloaded: 3, read: 3);
        Seed(SeedSeries("Solo", s => s.AuthorStory = "Cy"), downloaded: 3, read: 3);
        // Watched only: not a creator somebody reads.
        Seed(SeedSeries("Watched", s => s.AuthorStory = "Cy"), downloaded: 3, read: 3, watched: 3);

        var creators = (await StandingAsync()).Creators;

        Assert.Equal(["Bo", "Ana"], creators.Select(c => c.Name));
        var ana = creators[1];
        Assert.True(ana.Story);
        Assert.True(ana.Art);
        Assert.Equal(2, ana.SeriesRead);
        Assert.Equal(3, ana.ChaptersRead);
        var bo = creators[0];
        Assert.True(bo.Story);
        Assert.True(bo.Art);
        Assert.Equal(5, bo.ChaptersRead);
    }

    // ---- ratings ----

    [Fact]
    public async Task Ratings_are_null_without_the_dump()
    {
        for (var i = 1; i <= 4; i++)
        {
            var id = SeedSeries($"Rated {i}", s => s.MangaBakaId = 100 + i);
            using var db = _db.NewContext();
            db.UserSeriesStates.Add(new UserSeriesState { UserId = Owner, SeriesId = id, Rating = 7 });
            db.SaveChanges();
        }

        Assert.Null((await StandingAsync()).Ratings);
    }

    [Fact]
    public void Rating_gap_needs_three_pairs_and_ranks_by_distance()
    {
        RatedSeriesDto Pair(int id, int yours, double community) => new(id, $"S{id}", null, yours, community);

        Assert.Null(StatsStandingService.RatingGap([Pair(1, 8, 7), Pair(2, 5, 7)]));

        var gap = StatsStandingService.RatingGap([Pair(1, 8, 7), Pair(2, 4, 7.5), Pair(3, 9, 9)])!;

        Assert.Equal(3, gap.Rated);
        Assert.Equal((1 - 3.5 + 0) / 3, gap.MeanGap, 5);
        Assert.Equal([2, 1, 3], gap.Series.Select(s => s.SeriesId));
    }

    // ---- scoping ----

    [Fact]
    public async Task Admin_sees_the_named_readers_standing()
    {
        var other = _db.SeedUser("other", MakiPermission.None);
        Seed(SeedSeries("Theirs"), downloaded: 10, read: 4, userId: other);
        Seed(SeedSeries("Mine"), downloaded: 10, read: 1);

        var standing = await StandingAsync(userId: other, caller: Owner);

        Assert.Equal("Theirs", Assert.Single(standing.FinishNext).Title);
        Assert.Equal("Theirs", standing.LastRead!.Title);
        Assert.Equal(4, standing.Behaviour.ChaptersRead);
    }

    [Fact]
    public async Task Series_outside_the_callers_root_folders_are_left_out()
    {
        var reader = _db.SeedUser("restricted", MakiPermission.None, allRootFolders: false);
        var hidden = SeedSeries("Hidden");
        var granted = SeedSeries("Granted");
        using (var db = _db.NewContext())
        {
            db.UserRootFolders.Add(new UserRootFolder
            {
                UserId = reader, RootFolderId = db.Series.Single(s => s.Id == granted).RootFolderId
            });
            db.SaveChanges();
        }

        Seed(hidden, downloaded: 10, read: 2, userId: reader);
        Seed(granted, downloaded: 10, read: 2, userId: reader);

        var settings = new NoSettings();
        var clock = new StoppedClock(new DateTimeOffset(Now));
        var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new StatsStandingService(
            _db.NewContext(reader, allRootFolders: false),
            new ReadingBehaviourService(_db.ScopeFactory(), settings, NullLogger<ReadingBehaviourService>.Instance),
            new UserMetricsService(_db.NewContext(), settings, cache, clock),
            new MangaBakaLocalStore(new MangaBakaDumpOptions("", ""),
                NullLogger<MangaBakaLocalStore>.Instance),
            new RestrictedUser(reader),
            cache);

        var standing = await service.GetAsync(reader, CancellationToken.None);

        Assert.Equal("Granted", Assert.Single(standing.FinishNext).Title);
        Assert.Equal("Granted", standing.LastRead!.Title);
        Assert.Equal(8, standing.Backlog.UnreadChapters);
        Assert.Equal(2, standing.Behaviour.ChaptersRead);
    }

    [Fact]
    public async Task Behaviour_lists_are_trimmed_to_the_callers_folders_when_viewing_someone_else()
    {
        var admin = _db.SeedUser("folder-admin", MakiPermission.Admin, allRootFolders: false);
        var target = _db.SeedUser("target", MakiPermission.None);
        var hidden = SeedSeries("Hidden");
        var granted = SeedSeries("Granted");
        using (var db = _db.NewContext())
        {
            db.UserRootFolders.Add(new UserRootFolder
            {
                UserId = admin, RootFolderId = db.Series.Single(s => s.Id == granted).RootFolderId
            });
            db.SaveChanges();
        }

        Seed(hidden, downloaded: 10, read: 4, userId: target, readSeconds: 900);
        Seed(granted, downloaded: 10, read: 4, userId: target);
        var gone = SeedSeries("Hidden and dropped");
        Seed(gone, downloaded: 10, read: 4, userId: target, readSeconds: 900, at: Now.AddDays(1));
        SetStatus(gone, ReadingStatus.Dropped, target);

        var settings = new NoSettings();
        var clock = new StoppedClock(new DateTimeOffset(Now));
        var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new StatsStandingService(
            _db.NewContext(admin, allRootFolders: false),
            new ReadingBehaviourService(_db.ScopeFactory(), settings, NullLogger<ReadingBehaviourService>.Instance),
            new UserMetricsService(_db.NewContext(), settings, cache, clock),
            new MangaBakaLocalStore(new MangaBakaDumpOptions("", ""),
                NullLogger<MangaBakaLocalStore>.Instance),
            new RestrictedUser(admin),
            cache);

        var standing = await service.GetAsync(target, CancellationToken.None);
        var behaviour = standing.Behaviour;

        // The aggregates are the target's own; the named series are only the caller's.
        Assert.Equal(12, behaviour.ChaptersRead);
        Assert.Empty(behaviour.Dropped!);
        Assert.Equal("Granted", Assert.Single(standing.FinishNext).Title);
        Assert.Equal("Granted", standing.LastRead!.Title);
        Assert.Equal("Granted", Assert.Single(behaviour.Abandoned).Title);
        // A series is named as slow or as fast, never both, so the one the caller may see is in one.
        var paced = behaviour.Savoured.Concat(behaviour.Devoured).ToList();
        Assert.Equal("Granted", Assert.Single(paced).Title);
    }

    [Fact]
    public async Task Binge_examples_and_format_pace_are_trimmed_to_the_callers_folders()
    {
        var admin = _db.SeedUser("folder-admin", MakiPermission.Admin, allRootFolders: false);
        var target = _db.SeedUser("target", MakiPermission.None);
        var hidden = SeedSeries("Hidden", s => s.Type = SeriesTypes.Manhwa);
        var paged = SeedSeries("Granted paged", s => s.Type = SeriesTypes.Manga);
        var strip = SeedSeries("Granted strip", s => s.Type = SeriesTypes.Manhwa);
        using (var db = _db.NewContext())
        {
            foreach (var id in new[] { paged, strip })
            {
                db.UserRootFolders.Add(new UserRootFolder
                {
                    UserId = admin, RootFolderId = db.Series.Single(s => s.Id == id).RootFolderId
                });
            }

            db.SaveChanges();
        }

        Seed(hidden, downloaded: 12, read: 12, readSeconds: 900, userId: target);
        Seed(paged, downloaded: 12, read: 12, readSeconds: 200, userId: target);
        Seed(strip, downloaded: 12, read: 12, readSeconds: 400, userId: target);

        var settings = new NoSettings();
        var clock = new StoppedClock(new DateTimeOffset(Now));
        var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new StatsStandingService(
            _db.NewContext(admin, allRootFolders: false),
            new ReadingBehaviourService(_db.ScopeFactory(), settings, NullLogger<ReadingBehaviourService>.Instance),
            new UserMetricsService(_db.NewContext(), settings, cache, clock),
            new MangaBakaLocalStore(new MangaBakaDumpOptions("", ""),
                NullLogger<MangaBakaLocalStore>.Instance),
            new RestrictedUser(admin),
            cache);

        var behaviour = (await service.GetAsync(target, CancellationToken.None)).Behaviour;

        // The target's own aggregates still count all three series.
        Assert.NotNull(behaviour.Binge);
        Assert.Equal(3, behaviour.Binge.Series);
        Assert.NotNull(behaviour.PaceByFormat);
        var named = behaviour.Binge.Examples.Select(e => e.SeriesId)
            .Concat(behaviour.PaceByFormat.SelectMany(f => f.Savoured.Concat(f.Devoured)).Select(b => b.SeriesId))
            .ToList();
        Assert.NotEmpty(named);
        Assert.DoesNotContain(hidden, named);
    }

    private sealed class RestrictedUser(int userId) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public int UserId => userId;
        public string UserName => "restricted";
        public MakiPermission Permissions => MakiPermission.None;
        public bool AllRootFolders => false;
        public IReadOnlySet<int> RootFolderIds => new HashSet<int>();
        public string MaxContentRating => "erotica";
    }
}
