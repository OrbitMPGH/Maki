using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// The activity-stats pipeline: read-delta tracking (<see cref="ReadingProgressService"/>),
/// the one-time backfill, and ActivityStatsService aggregation/bucketing.
/// </summary>
public sealed class ActivityStatsTests : IDisposable
{
    /// <summary>Activity stats are per-user; every read these tests record belongs to this one.</summary>
    private const int TestUser = 1;

    private readonly TestDb _db = new();
    private readonly ReadingProgressGate _gate = new();
    private readonly TimeZoneStore _timeZones = new();

    public void Dispose() => _db.Dispose();

    private sealed class TimeZoneStore : IUserSettingsStore
    {
        private readonly Dictionary<(int, string), string?> _values = [];

        public void Set(int userId, string key, string value) => _values[(userId, key)] = value;

        public Task<string?> GetAsync(int userId, string key, CancellationToken ct = default) =>
            Task.FromResult(_values.GetValueOrDefault((userId, key)));

        public Task SetAsync(int userId, string key, string? value, CancellationToken ct = default)
        {
            _values[(userId, key)] = value;
            return Task.CompletedTask;
        }
    }

    /// <summary>A tracker over a fresh context, mirroring the per-scope usage in production.</summary>
    private ReadingProgressService Progress() =>
        new(_db.NewContext(), _gate, NullLogger<ReadingProgressService>.Instance);

    private List<StatsEvent> Events()
    {
        using var db = _db.NewContext();
        return db.StatsEvents.OrderBy(e => e.Id).ToList();
    }

    // ---- read tracking: the Kavita source ----

    [Fact]
    public async Task FirstEncounterIsSilentBaseline()
    {
        await Progress().TrackKavitaAsync(TestUser, 7, "Ippo", null, 240, 0, CancellationToken.None);

        Assert.Empty(Events());
        using var db = _db.NewContext();
        var state = Assert.Single(db.ReadingStates.ToList());
        Assert.Equal(240, state.MaxChapter);
        Assert.False(state.Finished);
    }

    [Fact]
    public async Task ForwardDeltaEmitsChaptersRead()
    {
        await Progress().TrackKavitaAsync(TestUser, 7, "Ippo", null, 240, 0, CancellationToken.None);
        await Progress().TrackKavitaAsync(TestUser, 7, "Ippo", null, 245.5, 0, CancellationToken.None);

        var e = Assert.Single(Events());
        Assert.Equal(StatsEventType.ChaptersRead, e.Type);
        Assert.Equal(5, e.Value);
        Assert.Equal(7, e.KavitaSeriesId);
    }

    [Fact]
    public async Task BackwardsMovementIsIgnored()
    {
        await Progress().TrackKavitaAsync(TestUser, 7, "Ippo", null, 240, 0, CancellationToken.None);
        var marks = await Progress().TrackKavitaAsync(TestUser, 7, "Ippo", null, 100, 0, CancellationToken.None);

        Assert.Empty(Events());
        Assert.Equal(240, marks.MaxChapter);
        using var db = _db.NewContext();
        Assert.Equal(240, db.ReadingStates.Single().MaxChapter);
    }

    [Fact]
    public async Task VolumeOnlySeriesEmitsVolumesRead()
    {
        await Progress().TrackKavitaAsync(TestUser, 9, "Omnibus", null, 0, 2, CancellationToken.None);
        await Progress().TrackKavitaAsync(TestUser, 9, "Omnibus", null, 0, 4, CancellationToken.None);

        var e = Assert.Single(Events());
        Assert.Equal(StatsEventType.VolumesRead, e.Type);
        Assert.Equal(2, e.Value);
    }

    [Fact]
    public async Task FinishFiresOnceForCompletedSeries()
    {
        var seriesId = SeedCompleted("Done Series", 11, 12);

        await Progress().TrackKavitaAsync(TestUser, 7, "Done Series", seriesId, 10, 0, CancellationToken.None);
        await Progress().TrackKavitaAsync(TestUser, 7, "Done Series", seriesId, 12, 0, CancellationToken.None);
        await Progress().TrackKavitaAsync(TestUser, 7, "Done Series", seriesId, 12, 0, CancellationToken.None);

        var events = Events();
        Assert.Single(events, e => e.Type == StatsEventType.SeriesFinished);
        Assert.Single(events, e => e.Type == StatsEventType.ChaptersRead && e.Value == 2);
    }

    [Fact]
    public async Task AlreadyFinishedAtBaselineStaysSilent()
    {
        var seriesId = SeedCompleted("Old Finish", 5);

        await Progress().TrackKavitaAsync(TestUser, 7, "Old Finish", seriesId, 5, 0, CancellationToken.None);
        await Progress().TrackKavitaAsync(TestUser, 7, "Old Finish", seriesId, 5, 0, CancellationToken.None);

        Assert.Empty(Events());
        using var db2 = _db.NewContext();
        Assert.True(db2.ReadingStates.Single().Finished);
    }

    // ---- read tracking: the built-in reader, and the merge between the two ----

    [Fact]
    public async Task NativeFirstReadEmitsImmediately()
    {
        // No silent baseline on the native path: nothing predates Maki here, the read just
        // happened in it.
        var seriesId = _db.SeedSeries("Native");

        await Progress().TrackNativeAsync(TestUser, seriesId, "Native", 1, 0, CancellationToken.None);

        var e = Assert.Single(Events());
        Assert.Equal(StatsEventType.ChaptersRead, e.Type);
        Assert.Equal(1, e.Value);
        Assert.Equal(seriesId, e.SeriesId);
        Assert.Null(e.KavitaSeriesId);

        using var db = _db.NewContext();
        var state = Assert.Single(db.ReadingStates.ToList());
        Assert.Null(state.KavitaSeriesId);
        Assert.Equal(seriesId, state.SeriesId);
    }

    [Fact]
    public async Task KavitaAdoptsNativeRowSilentlyAndKeepsTheHigherMark()
    {
        var seriesId = _db.SeedSeries("Shared");
        await Progress().TrackNativeAsync(TestUser, seriesId, "Shared", 5, 0, CancellationToken.None);

        // Kavita shows up carrying 20 chapters of pre-Maki history for the same series.
        var marks = await Progress().TrackKavitaAsync(TestUser, 20, "Shared", seriesId, 20, 2, CancellationToken.None);

        Assert.Equal(20, marks.MaxChapter);
        Assert.Equal(2, marks.MaxVolume);

        // Only the native read is recorded, and it is one chapter: adoption itself emits nothing.
        var e = Assert.Single(Events());
        Assert.Equal(1, e.Value);

        using var db = _db.NewContext();
        var state = Assert.Single(db.ReadingStates.ToList());
        Assert.Equal(20, state.KavitaSeriesId);
        Assert.Equal(20, state.MaxChapter);
    }

    [Fact]
    public async Task AdoptionNeverLowersTheNativeMark()
    {
        var seriesId = _db.SeedSeries("Ahead");
        await Progress().TrackNativeAsync(TestUser, seriesId, "Ahead", 40, 0, CancellationToken.None);

        var marks = await Progress().TrackKavitaAsync(TestUser, 3, "Ahead", seriesId, 12, 0, CancellationToken.None);

        Assert.Equal(40, marks.MaxChapter);
    }

    [Fact]
    public async Task KavitaEchoOfANativeReadCountsOnce()
    {
        // The anti-double-count property: read natively, then let Kavita report the same
        // number on its next tick. The delta against the stored mark is zero.
        var seriesId = _db.SeedSeries("Echo");
        await Progress().TrackNativeAsync(TestUser, seriesId, "Echo", 7, 0, CancellationToken.None);
        await Progress().TrackKavitaAsync(TestUser, 11, "Echo", seriesId, 7, 0, CancellationToken.None);
        await Progress().TrackKavitaAsync(TestUser, 11, "Echo", seriesId, 7, 0, CancellationToken.None);

        var e = Assert.Single(Events());
        Assert.Equal(1, e.Value);
    }

    [Fact]
    public async Task NativeReadAfterAdoptionStillEmitsAndScrobbles()
    {
        var seriesId = _db.SeedSeries("Ongoing");
        await Progress().TrackKavitaAsync(TestUser, 4, "Ongoing", seriesId, 20, 0, CancellationToken.None);

        // Reading on in Maki must both record stats and raise the mark the Kavita pass
        // scrobbles, otherwise those chapters never reach a tracker.
        await Progress().TrackNativeAsync(TestUser, seriesId, "Ongoing", 25, 0, CancellationToken.None);
        var marks = await Progress().TrackKavitaAsync(TestUser, 4, "Ongoing", seriesId, 20, 0, CancellationToken.None);

        // Skipping from 20 to 25 is one chapter read, not five.
        var e = Assert.Single(Events());
        Assert.Equal(1, e.Value);
        Assert.Equal(4, e.KavitaSeriesId);
        Assert.Equal(25, marks.MaxChapter);
    }

    [Fact]
    public async Task SpecialAdvancesTheMarkWithoutEmitting()
    {
        var seriesId = _db.SeedSeries("Specials");
        await Progress().TrackNativeAsync(TestUser, seriesId, "Specials", 10, 0, CancellationToken.None);
        await Progress().TrackNativeAsync(TestUser, seriesId, "Specials", 10.5, 0, CancellationToken.None);

        Assert.Single(Events());

        // ...and the next whole chapter is still worth exactly one.
        await Progress().TrackNativeAsync(TestUser, seriesId, "Specials", 11, 0, CancellationToken.None);
        var events = Events();
        Assert.Equal(2, events.Count);
        Assert.Equal(1, events[1].Value);
    }

    [Fact]
    public async Task UnnumberedReadEmitsWithoutMovingTheMark()
    {
        var seriesId = _db.SeedSeries("One Shot");
        await Progress().TrackNativeAsync(TestUser, seriesId, "One Shot", 3, 0, CancellationToken.None);
        await Progress().RecordUnnumberedReadAsync(TestUser, seriesId, "One Shot", CancellationToken.None);

        var events = Events();
        Assert.Equal(2, events.Count);
        Assert.Equal(1, events[1].Value);

        using var db = _db.NewContext();
        Assert.Equal(3, db.ReadingStates.Single().MaxChapter);
    }

    [Fact]
    public async Task ImportedKavitaHistoryStaysOutOfActivityStats()
    {
        var seriesId = _db.SeedSeries("Imported");

        await Progress().ImportSilentAsync(TestUser, seriesId, 12, "Imported", 300, 20, CancellationToken.None);

        // Kavita can't say when those 300 chapters were read; dating them today would pile a whole
        // back catalogue onto one day of the year in review.
        Assert.Empty(Events());

        using var db = _db.NewContext();
        var state = Assert.Single(db.ReadingStates.ToList());
        Assert.Equal(300, state.MaxChapter);
        Assert.Equal(12, state.KavitaSeriesId);
    }

    [Fact]
    public async Task ReadingAfterAnImportIsMeasuredFromTheImportedMark()
    {
        // The reason the import must still raise the mark: without it the next genuine read would
        // emit a delta of hundreds.
        var seriesId = _db.SeedSeries("Imported");
        await Progress().ImportSilentAsync(TestUser, seriesId, null, "Imported", 300, 0, CancellationToken.None);

        await Progress().TrackNativeAsync(TestUser, seriesId, "Imported", 301, 0, CancellationToken.None);

        var e = Assert.Single(Events());
        Assert.Equal(StatsEventType.ChaptersRead, e.Type);
        Assert.Equal(1, e.Value);
    }

    [Fact]
    public async Task ImportNeverLowersAnExistingMark()
    {
        var seriesId = _db.SeedSeries("Ahead");
        await Progress().TrackNativeAsync(TestUser, seriesId, "Ahead", 50, 0, CancellationToken.None);

        await Progress().ImportSilentAsync(TestUser, seriesId, 5, "Ahead", 10, 0, CancellationToken.None);

        using var db = _db.NewContext();
        Assert.Equal(50, db.ReadingStates.Single().MaxChapter);
    }

    [Fact]
    public async Task NativeFinishFiresForCompletedSeries()
    {
        var seriesId = SeedCompleted("Native Done", 1, 2);

        await Progress().TrackNativeAsync(TestUser, seriesId, "Native Done", 2, 0, CancellationToken.None);

        var events = Events();
        Assert.Single(events, e => e.Type == StatsEventType.SeriesFinished);
        Assert.Single(events, e => e.Type == StatsEventType.ChaptersRead && e.Value == 1);
    }

    private int SeedCompleted(string title, params decimal[] chapterNumbers)
    {
        var seriesId = _db.SeedSeries(title, configure: s => s.Status = SeriesStatus.Completed);
        using var db = _db.NewContext();
        db.Chapters.AddRange(chapterNumbers.Select(n =>
            new Chapter { SeriesId = seriesId, Number = n, Language = "en" }));
        db.SaveChanges();
        return seriesId;
    }

    // ---- backfill ----

    [Fact]
    public async Task BackfillSeedsOnceAndGroupsDownloadsByDay()
    {
        var seriesId = _db.SeedSeries("Backfilled");
        using (var db = _db.NewContext())
        {
            db.ChapterFiles.AddRange(
                new ChapterFile { SeriesId = seriesId, RelativePath = "a", SourceName = "x", DateAdded = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc) },
                new ChapterFile { SeriesId = seriesId, RelativePath = "b", SourceName = "x", DateAdded = new DateTime(2026, 3, 10, 21, 0, 0, DateTimeKind.Utc) },
                new ChapterFile { SeriesId = seriesId, RelativePath = "c", SourceName = "x", DateAdded = new DateTime(2026, 3, 11, 1, 0, 0, DateTimeKind.Utc) });
            db.SaveChanges();
        }

        using (var db = _db.NewContext())
        {
            await new StatsBackfillService(db, NullLogger<StatsBackfillService>.Instance).RunOnceAsync();
        }

        using (var db = _db.NewContext())
        {
            await new StatsBackfillService(db, NullLogger<StatsBackfillService>.Instance).RunOnceAsync();
        }

        var events = Events();
        Assert.Single(events, e => e.Type == StatsEventType.SeriesAdded);
        var downloads = events.Where(e => e.Type == StatsEventType.ChapterDownloaded).ToList();
        Assert.Equal(2, downloads.Count); // two distinct days
        Assert.Equal(2, downloads.Single(d => d.Timestamp.Day == 10).Value);
    }

    // ---- aggregation ----

    private ActivityStatsService Activity(bool kavita = false,
        int caller = TestUser, bool allRootFolders = true)
    {
        var settings = new FakeAppSettings();
        if (kavita)
        {
            settings.Set(SettingKeys.KavitaUrl, "http://kavita").Set(SettingKeys.KavitaApiKey, "k");
        }

        var rootFolderIds = allRootFolders
            ? new HashSet<int>()
            : _db.NewContext().UserRootFolders.Where(g => g.UserId == caller).Select(g => g.RootFolderId).ToHashSet();
        return new ActivityStatsService(_db.NewContext(caller, allRootFolders), settings, _timeZones,
            new TestCurrentUser(caller, allRootFolders: allRootFolders, rootFolderIds: rootFolderIds), _cache);
    }

    // One per test, shared by every service a test builds, so each test also proves the cache
    // never hands back an answer from before a change.
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    [Fact]
    public async Task A_cached_window_moves_with_a_new_read_and_new_progress()
    {
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc), 2, userId: TestUser);
        var first = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None);
        Assert.Equal(2, first.Totals.ChaptersRead);
        Assert.Same(first, await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None));

        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 3, 2, 12, 0, 0, DateTimeKind.Utc), 3, userId: TestUser);
        var second = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None);
        Assert.Equal(5, second.Totals.ChaptersRead);
    }

    [Fact]
    public async Task A_cached_window_is_not_shared_between_callers_with_different_folders()
    {
        var visible = _db.SeedSeries("Visible");
        var hidden = _db.SeedSeries("Hidden");
        var limited = _db.SeedUser("limited", MakiPermission.Admin, allRootFolders: false);
        using (var db = _db.NewContext())
        {
            var folder = db.Series.IgnoreQueryFilters().Where(s => s.Id == visible).Select(s => s.RootFolderId).Single();
            db.UserRootFolders.Add(new UserRootFolder { UserId = limited, RootFolderId = folder });
            db.SaveChanges();
        }

        AddEvent(StatsEventType.SeriesAdded, new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc), seriesId: visible);
        AddEvent(StatsEventType.SeriesAdded, new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc), seriesId: hidden);

        var everything = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None);
        var some = await Activity(caller: limited, allRootFolders: false).StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None);

        Assert.Equal(2, everything.Totals.SeriesAdded);
        Assert.Equal(1, some.Totals.SeriesAdded);
    }

    /// <summary>
    /// Defaults to a library-wide event (null user), matching what <c>StatsEventService</c> writes.
    /// Pass <paramref name="userId"/> for the reader-owned kinds.
    /// </summary>
    private void AddEvent(StatsEventType type, DateTime utc, int value = 1, int? seriesId = null,
        string title = "S", string? payload = null, int? userId = null)
    {
        using var db = _db.NewContext();
        db.StatsEvents.Add(new StatsEvent
        {
            Type = type,
            Timestamp = utc,
            UserId = userId,
            SeriesId = seriesId,
            SeriesTitle = title,
            Value = value,
            PayloadJson = payload
        });
        db.SaveChanges();
    }

    private static readonly DateOnly Y26Start = new(2026, 1, 1);
    private static readonly DateOnly Y26End = new(2026, 12, 31);

    [Fact]
    public async Task OffsetShiftsEventsIntoLocalBuckets()
    {
        // UTC+2 (offset −120): 22:30 UTC on 31 March is already 1 April locally.
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 3, 31, 22, 30, 0, DateTimeKind.Utc), 3);
        // And 23:00 UTC on 31 Dec 2025 belongs to 2026 locally.
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2025, 12, 31, 23, 0, 0, DateTimeKind.Utc), 2);

        var stats = await Activity().StatsAsync(
            TestUser, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), -120, CancellationToken.None);

        Assert.Equal(5, stats.Totals.ChaptersRead);
        Assert.Contains(stats.Timeline, p => p.Bucket == "2026-04" && p.ChaptersRead == 3);
        Assert.Contains(stats.Timeline, p => p.Bucket == "2026-01" && p.ChaptersRead == 2);
    }

    [Fact]
    public async Task StoredZoneUsesWinterOffset()
    {
        _timeZones.Set(TestUser, SettingKeys.UserTimeZone, "Europe/Oslo");
        // 23:30 UTC in January is already the next day in Oslo (CET, UTC+1).
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 1, 15, 23, 30, 0, DateTimeKind.Utc), 4);

        // The offset argument is ignored once a zone is stored.
        var stats = await Activity().StatsAsync(
            TestUser, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), 0, CancellationToken.None);

        Assert.Contains(stats.Timeline, p => p.Bucket == "2026-01-16" && p.ChaptersRead == 4);
    }

    [Fact]
    public async Task StoredZoneUsesSummerOffsetNotTheWinterOne()
    {
        _timeZones.Set(TestUser, SettingKeys.UserTimeZone, "Europe/Oslo");
        // 22:30 UTC in July is already the next day in Oslo (CEST, UTC+2), so a single offset frozen
        // from winter (CET, UTC+1) would still leave this on the same UTC day.
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 7, 16, 22, 30, 0, DateTimeKind.Utc), 5);

        var stats = await Activity().StatsAsync(
            TestUser, new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31), 0, CancellationToken.None);

        Assert.Contains(stats.Timeline, p => p.Bucket == "2026-07-17" && p.ChaptersRead == 5);
    }

    [Fact]
    public async Task ShortRangesUseDayBucketsAndExcludeOutsideEvents()
    {
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc), 4);
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 4, 2, 12, 0, 0, DateTimeKind.Utc), 9);

        var stats = await Activity().StatsAsync(
            TestUser, new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31), 0, CancellationToken.None);

        Assert.Equal(4, stats.Totals.ChaptersRead);
        var point = Assert.Single(stats.Timeline);
        Assert.Equal("2026-03-10", point.Bucket);
    }

    [Fact]
    public async Task RemovedSeriesContributeGenresViaSnapshot()
    {
        AddEvent(StatsEventType.SeriesRemoved, new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            title: "Gone", payload: """{"genres":["Action"],"tags":["Ninja"]}""");

        var stats = await Activity().StatsAsync(
            TestUser, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 0, CancellationToken.None);

        Assert.Contains(stats.TopGenres, g => g.Name == "Action");
        Assert.Contains(stats.TopTags, t => t.Name == "Ninja");
        Assert.Equal(1, stats.Totals.SeriesRemoved);
    }

    [Fact]
    public async Task RemovedSeriesCarryDiscoverMetadataFromSnapshot()
    {
        AddEvent(StatsEventType.SeriesRemoved, new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            title: "Gone", payload: """{"genres":[],"tags":[],"providerId":"123","coverUrl":"https://covers.test/gone.jpg"}""");

        var stats = await Activity().StatsAsync(
            TestUser, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 0, CancellationToken.None);

        var removed = Assert.Single(stats.Removed);
        Assert.Equal("123", removed.ProviderId);
        Assert.Equal("https://covers.test/gone.jpg", removed.CoverUrl);
    }

    private void SetStatus(int userId, int seriesId, ReadingStatus status, DateTime changedAt)
    {
        using var db = _db.NewContext();
        db.UserSeriesStates.Add(new UserSeriesState
        {
            UserId = userId, SeriesId = seriesId, Status = status, StatusChangedAt = changedAt, UpdatedAt = changedAt,
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task DroppedListsWhatTheReaderDroppedInsideRange()
    {
        var inRange = _db.SeedSeries("Dropped this year");
        var before = _db.SeedSeries("Dropped last year");
        var held = _db.SeedSeries("On hold");
        var lastRead = new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc);
        using (var db = _db.NewContext())
        {
            db.ReadingStates.Add(new ReadingState
            {
                UserId = TestUser, SeriesId = inRange, Title = "Dropped this year", MaxChapter = 12, LastProgressAt = lastRead,
            });
            db.SaveChanges();
        }

        SetStatus(TestUser, inRange, ReadingStatus.Dropped, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        SetStatus(TestUser, before, ReadingStatus.Dropped, new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        SetStatus(TestUser, held, ReadingStatus.OnHold, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));

        var stats = await Activity().StatsAsync(
            TestUser, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 0, CancellationToken.None);

        var dropped = Assert.Single(stats.Dropped);
        Assert.Equal("Dropped this year", dropped.Title);
        Assert.Equal(12, dropped.MaxChapter);
        Assert.Equal(new DateTime(2026, 2, 1), dropped.DroppedAt.Date);
        Assert.Equal(new DateTime(2026, 1, 10), dropped.LastProgressAt.Date);
        Assert.Equal(1, stats.Totals.SeriesDropped);
    }

    [Fact]
    public async Task AStalledSeriesIsNoLongerGuessedDropped()
    {
        var stalled = _db.SeedSeries("Stalled");
        using (var db = _db.NewContext())
        {
            db.ReadingStates.Add(new ReadingState
            {
                UserId = TestUser, SeriesId = stalled, Title = "Stalled", MaxChapter = 12,
                LastProgressAt = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            db.SaveChanges();
        }

        var stats = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None);

        Assert.Empty(stats.Dropped);
    }

    [Fact]
    public async Task ReadingTimeTotalsAndRanksSeparatelyFromChapterCounts()
    {
        var deep = _db.SeedSeries("Slow Read");
        var quick = _db.SeedSeries("Quick Read");
        // The two orders disagree on purpose: Quick Read wins on chapters, Slow Read on minutes.
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 40, quick, "Quick Read");
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 3, deep, "Slow Read");
        AddEvent(StatsEventType.ReadingTime, new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 600, quick, "Quick Read");
        AddEvent(StatsEventType.ReadingTime, new DateTime(2026, 5, 2, 0, 0, 0, DateTimeKind.Utc), 300, deep, "Slow Read");
        AddEvent(StatsEventType.ReadingTime, new DateTime(2026, 5, 3, 0, 0, 0, DateTimeKind.Utc), 1500, deep, "Slow Read");

        var stats = await Activity().StatsAsync(
            TestUser, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 0, CancellationToken.None);

        Assert.Equal(2400, stats.Totals.ReadingSeconds);
        Assert.Equal("Slow Read", stats.TopByTime[0].Title);
        Assert.Equal(1800, stats.TopByTime[0].Seconds);

        // And seconds never leak into the chapter counts they sit beside in the same log.
        Assert.Equal(43, stats.Totals.ChaptersRead);
        Assert.Equal("Quick Read", stats.TopRead[0].Title);
        Assert.Equal(40, stats.TopRead[0].Count);

        // Each list carries the other's number too.
        Assert.Equal(600, stats.TopRead[0].Seconds);
        Assert.Equal(3, stats.TopByTime[0].Count);
    }

    [Fact]
    public async Task ReadTrackingFlagFollowsKavitaConfig()
    {
        var without = await Activity().StatsAsync(
            TestUser, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 0, CancellationToken.None);
        var with = await Activity(kavita: true).StatsAsync(
            TestUser, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 0, CancellationToken.None);

        Assert.False(without.ReadTrackingAvailable);
        Assert.True(with.ReadTrackingAvailable);
    }

    [Fact]
    public async Task ReadTrackingIsAvailableFromTheBuiltInReaderAlone()
    {
        var seriesId = _db.SeedSeries("Reader Only");
        await Progress().TrackNativeAsync(TestUser, seriesId, "Reader Only", 1, 0, CancellationToken.None);

        var stats = await Activity().StatsAsync(
            TestUser, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 0, CancellationToken.None);

        Assert.True(stats.ReadTrackingAvailable);
    }

    // ---- per-user scoping ----

    [Fact]
    public async Task ReadsBelongToOneUserButLibraryEventsBelongToEveryone()
    {
        var otherUser = _db.SeedUser("other");
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 7,
            title: "Mine", userId: TestUser);
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 40,
            title: "Theirs", userId: otherUser);
        // Null user: a fact about the instance, so it counts for both of them.
        AddEvent(StatsEventType.SeriesAdded, new DateTime(2026, 5, 2, 0, 0, 0, DateTimeKind.Utc),
            title: "Shared");

        var mine = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None);
        var theirs = await Activity().StatsAsync(otherUser, Y26Start, Y26End, 0, CancellationToken.None);

        Assert.Equal(7, mine.Totals.ChaptersRead);
        Assert.Equal(40, theirs.Totals.ChaptersRead);
        Assert.DoesNotContain(mine.TopRead, s => s.Title == "Theirs");
        Assert.Equal(1, mine.Totals.SeriesAdded);
        Assert.Equal(1, theirs.Totals.SeriesAdded);
    }

    [Fact]
    public async Task YearsAreScopedToTheUserToo()
    {
        var otherUser = _db.SeedUser("other");
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            userId: TestUser);
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2019, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            userId: otherUser);

        Assert.Equal([2024], await Activity().YearsAsync(TestUser, 0, CancellationToken.None));
        Assert.Equal([2019], await Activity().YearsAsync(otherUser, 0, CancellationToken.None));
    }

    [Fact]
    public async Task YearsBucketByLocalTimeAcrossDst()
    {
        _timeZones.Set(TestUser, SettingKeys.UserTimeZone, "Europe/Oslo");
        // 23:30 UTC on 31 Dec 2025 is already 1 Jan 2026 in Oslo (CET, UTC+1).
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2025, 12, 31, 23, 30, 0, DateTimeKind.Utc), userId: TestUser);

        // The offset argument is ignored once a zone is stored.
        Assert.Equal([2026], await Activity().YearsAsync(TestUser, 300, CancellationToken.None));
    }

    [Fact]
    public async Task YearsWithoutAStoredZoneUseTheBrowserOffset()
    {
        // 23:30 UTC at UTC+2 (offset -120) is already the next day locally.
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2025, 12, 31, 23, 30, 0, DateTimeKind.Utc), userId: TestUser);

        Assert.Equal([2026], await Activity().YearsAsync(TestUser, -120, CancellationToken.None));
        Assert.Equal([2025], await Activity().YearsAsync(TestUser, 0, CancellationToken.None));
    }

    [Fact]
    public async Task YearsBucketBackwardAcrossTheStartOfYearBoundary()
    {
        // The only event of the year: 06:00 UTC on 1 Jan 2026 at UTC-12 is still 31 Dec 2025 locally.
        // This is the mirror of the forward DST case above, and the year it lands in must be the only
        // one returned - not the UTC year the row is stored under.
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 1, 1, 6, 0, 0, DateTimeKind.Utc), userId: TestUser);

        Assert.Equal([2025], await Activity().YearsAsync(TestUser, 720, CancellationToken.None));
    }

    [Fact]
    public async Task DroppedSeriesAreScopedToTheUser()
    {
        var otherUser = _db.SeedUser("other");
        var mine = _db.SeedSeries("Mine");
        var theirs = _db.SeedSeries("Theirs");
        var at = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        SetStatus(TestUser, mine, ReadingStatus.Dropped, at);
        SetStatus(otherUser, theirs, ReadingStatus.Dropped, at);

        var stats = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None);

        var dropped = Assert.Single(stats.Dropped);
        Assert.Equal("Mine", dropped.Title);
    }

    [Fact]
    public async Task DroppedListLeavesOutFullyIncognitoSeries()
    {
        var shown = _db.SeedSeries("Shown");
        var secret = _db.SeedSeries("Secret", configure: s => s.Incognito = IncognitoMode.Full);
        var at = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        SetStatus(TestUser, shown, ReadingStatus.Dropped, at);
        SetStatus(TestUser, secret, ReadingStatus.Dropped, at);

        var stats = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None);

        Assert.Equal("Shown", Assert.Single(stats.Dropped).Title);
        Assert.Equal(1, stats.Totals.SeriesDropped);
    }

    // ---- the new headline numbers ----

    [Fact]
    public async Task SwitchingOutOfFullIncognitoRevealsSavedActivityOnItsOriginalDate()
    {
        const string title = "Secret";
        var secret = _db.SeedSeries(title, configure: s => s.Incognito = IncognitoMode.Full);
        var at = new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        var day = DateOnly.FromDateTime(at);
        AddEvent(StatsEventType.ReadingTime, at, 600, secret, title, userId: TestUser);
        await Progress().RecordUnnumberedReadAsync(TestUser, secret, title, CancellationToken.None, at);

        Assert.Empty(await Activity().YearsAsync(TestUser, 0, CancellationToken.None));
        var hidden = await Activity().StatsAsync(TestUser, day, day, 0, CancellationToken.None);
        Assert.Equal(0, hidden.Totals.ChaptersRead);
        Assert.Empty(hidden.TopByTime);

        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == secret).Incognito = IncognitoMode.ScrobbleOnly;
            db.SaveChanges();
        }

        Assert.Equal([2024], await Activity().YearsAsync(TestUser, 0, CancellationToken.None));
        var visible = await Activity().StatsAsync(TestUser, day, day, 0, CancellationToken.None);
        Assert.Equal(1, visible.Totals.ChaptersRead);
        Assert.Equal(title, Assert.Single(visible.TopByTime).Title);
    }

    [Fact]
    public async Task DaysActiveCountsDistinctLocalDates()
    {
        // Two events on one local day, one on another, plus a UTC timestamp that crosses midnight
        // into a third local day at UTC+2 — three distinct local dates, four events.
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc), 2);
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 5, 1, 20, 0, 0, DateTimeKind.Utc), 3);
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 5, 4, 12, 0, 0, DateTimeKind.Utc), 1);
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 5, 9, 23, 0, 0, DateTimeKind.Utc), 1);
        // Downloads are not reading and must not raise the count.
        AddEvent(StatsEventType.ChapterDownloaded, new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc), 5);

        var stats = await Activity().StatsAsync(TestUser, Y26Start, Y26End, -120, CancellationToken.None);

        Assert.Equal(3, stats.Totals.DaysActive);
        // The 23:00 UTC read landed on 10 May locally, not 9 May.
        Assert.Contains(stats.Timeline, p => p.Bucket == "2026-05");
    }

    [Fact]
    public async Task DaysActiveCountsReadingTimeWithoutAFinishedChapter()
    {
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc), 1);
        AddEvent(StatsEventType.ReadingTime, new DateTime(2026, 5, 1, 13, 0, 0, DateTimeKind.Utc), 300);
        AddEvent(StatsEventType.ReadingTime, new DateTime(2026, 5, 2, 12, 0, 0, DateTimeKind.Utc), 120);

        var stats = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None);

        Assert.Equal(2, stats.Totals.DaysActive);
    }

    [Fact]
    public async Task TimelineCarriesReadingSecondsPerBucket()
    {
        AddEvent(StatsEventType.ReadingTime, new DateTime(2026, 3, 4, 12, 0, 0, DateTimeKind.Utc), 600);
        AddEvent(StatsEventType.ReadingTime, new DateTime(2026, 3, 9, 12, 0, 0, DateTimeKind.Utc), 300);
        AddEvent(StatsEventType.ReadingTime, new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc), 60);

        var stats = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None);

        Assert.Equal(900, stats.Timeline.Single(p => p.Bucket == "2026-03").ReadingSeconds);
        Assert.Equal(60, stats.Timeline.Single(p => p.Bucket == "2026-04").ReadingSeconds);
        Assert.Equal(960, stats.Totals.ReadingSeconds);
    }

    [Fact]
    public async Task RankedSeriesCarryACoverAndRemovedOnesDoNot()
    {
        var live = _db.SeedSeries("Live");
        using (var db = _db.NewContext())
        {
            var series = db.Series.Single(s => s.Id == live);
            series.CoverPath = "covers/live.jpg";
            db.SaveChanges();
        }

        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 5, live, "Live");
        // No SeriesId: the row survives its series, so it ranks with a null cover rather than none.
        AddEvent(StatsEventType.ChaptersRead, new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 2, null, "Gone");

        var stats = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None);

        Assert.NotNull(stats.TopRead.Single(s => s.Title == "Live").CoverUrl);
        Assert.Null(stats.TopRead.Single(s => s.Title == "Gone").CoverUrl);
    }
    private void AddProgress(int seriesId, int pageIndex, int pageCount, bool completed, DateTime at,
        bool watched = false, DateTime? startedAt = null, DateTime? unreadAt = null, int userId = TestUser,
        int readSeconds = 60, bool bulkMarked = false)
    {
        using var db = _db.NewContext();
        var chapter = new Chapter { SeriesId = seriesId, Number = db.Chapters.Count() + 1 };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        db.ChapterProgress.Add(new ChapterProgress
        {
            UserId = userId,
            SeriesId = seriesId,
            ChapterId = chapter.Id,
            PageIndex = pageIndex,
            PageCount = pageCount,
            Completed = completed,
            Watched = watched,
            UnreadAt = unreadAt,
            ReadSeconds = readSeconds,
            BulkMarked = bulkMarked,
            StartedAt = startedAt ?? at,
            UpdatedAt = at
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task PagesCountFinishedChaptersWholeAndOpenOnesToTheCurrentPage()
    {
        var seriesId = _db.SeedSeries("Paged");
        var may = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        AddProgress(seriesId, 19, 20, completed: true, may);
        AddProgress(seriesId, 4, 30, completed: false, may);
        AddProgress(seriesId, 9, 10, completed: true, may.AddYears(-1)); // outside the window
        AddProgress(seriesId, 5, 10, completed: false, may, unreadAt: may); // marked unread

        var stats = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None);

        Assert.Equal(25, stats.Totals.PagesRead);
    }

    [Fact]
    public async Task A_cached_window_moves_when_a_split_renumbers_pages_in_place()
    {
        var seriesId = _db.SeedSeries("Split");
        var may = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        AddProgress(seriesId, 19, 20, completed: true, may);
        Assert.Equal(20, (await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None)).Totals.PagesRead);

        // What a page split writes: new indices and counts, UpdatedAt untouched.
        using (var db = _db.NewContext())
        {
            db.ChapterProgress.ExecuteUpdate(u => u.SetProperty(p => p.PageIndex, 39).SetProperty(p => p.PageCount, 40));
        }

        Assert.Equal(40, (await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None)).Totals.PagesRead);
    }

    [Fact]
    public async Task A_cached_window_drops_a_series_once_it_moves_out_of_the_callers_folders()
    {
        var reader = _db.SeedUser("restricted", Maki.Core.Security.MakiPermission.None, allRootFolders: false);
        var series = _db.SeedSeries("Moving");
        var elsewhere = _db.SeedSeries("Elsewhere");
        int otherRoot;
        using (var db = _db.NewContext())
        {
            var root = db.Series.Single(s => s.Id == series).RootFolderId;
            otherRoot = db.Series.Single(s => s.Id == elsewhere).RootFolderId;
            db.UserRootFolders.Add(new UserRootFolder { UserId = reader, RootFolderId = root });
            db.SaveChanges();
        }

        AddEvent(StatsEventType.SeriesAdded, new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 1, series, "Moving");
        var before = await Activity(caller: reader, allRootFolders: false).StatsAsync(reader, Y26Start, Y26End, 0, CancellationToken.None);
        Assert.Equal(["Moving"], before.Added.Select(e => e.Title));

        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == series).RootFolderId = otherRoot;
            db.SaveChanges();
        }

        var after = await Activity(caller: reader, allRootFolders: false).StatsAsync(reader, Y26Start, Y26End, 0, CancellationToken.None);
        Assert.Empty(after.Added);
    }

    [Fact]
    public async Task PagesOnlyCountChaptersTurnedInTheReader()
    {
        var seriesId = _db.SeedSeries("Ticked");
        var may = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        AddProgress(seriesId, 19, 20, completed: true, may);
        // Mark-read, bulk mark-read, external sync and OPDS all land with no reader time.
        AddProgress(seriesId, 29, 30, completed: true, may, readSeconds: 0);

        var stats = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None);

        Assert.Equal(20, stats.Totals.PagesRead);
    }

    [Fact]
    public async Task PagesAndStartsIgnoreImportsWatchedAndIncognito()
    {
        var may = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        var imported = _db.SeedSeries("Imported");
        AddProgress(imported, 0, 0, completed: true, may);
        var watched = _db.SeedSeries("Watched");
        AddProgress(watched, 0, 20, completed: true, may, watched: true);
        var secret = _db.SeedSeries("Secret", configure: s => s.Incognito = IncognitoMode.Full);
        AddProgress(secret, 19, 20, completed: true, may);
        var other = _db.SeedUser("other", Maki.Core.Security.MakiPermission.None);
        var theirs = _db.SeedSeries("Theirs");
        AddProgress(theirs, 19, 20, completed: true, may, userId: other);

        var stats = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None);

        Assert.Equal(0, stats.Totals.PagesRead);
        Assert.Equal(0, stats.Totals.SeriesStarted);
    }

    [Fact]
    public async Task BulkMarkedChaptersDoNotCountAsASeriesStarted()
    {
        var may = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        var ticked = _db.SeedSeries("Ticked");
        AddProgress(ticked, 19, 20, completed: true, may, readSeconds: 0, bulkMarked: true);
        var read = _db.SeedSeries("Read");
        AddProgress(read, 19, 20, completed: true, may);
        var streamed = _db.SeedSeries("Streamed");
        AddProgress(streamed, 19, 20, completed: true, may, readSeconds: 0);

        var stats = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None);

        Assert.Equal(2, stats.Totals.SeriesStarted);
    }

    [Fact]
    public async Task SeriesStartedCountsFirstReadsInsideTheWindowOnly()
    {
        var may = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        var fresh = _db.SeedSeries("Fresh");
        AddProgress(fresh, 19, 20, completed: true, may);
        AddProgress(fresh, 19, 20, completed: true, may.AddDays(1));
        var old = _db.SeedSeries("Old");
        AddProgress(old, 19, 20, completed: true, may, startedAt: may.AddYears(-1));
        AddProgress(old, 19, 20, completed: true, may);

        var stats = await Activity().StatsAsync(TestUser, Y26Start, Y26End, 0, CancellationToken.None);

        Assert.Equal(1, stats.Totals.SeriesStarted);
    }

    [Fact]
    public async Task LibraryEventsFromRootFoldersTheCallerCannotSeeAreHidden()
    {
        var reader = _db.SeedUser("restricted", Maki.Core.Security.MakiPermission.None, allRootFolders: false);
        var hidden = _db.SeedSeries("Hidden", configure: s => s.Genres = ["Horror"]);
        var granted = _db.SeedSeries("Granted", configure: s => s.Genres = ["Comedy"]);
        int grantedRoot, hiddenRoot;
        using (var db = _db.NewContext())
        {
            grantedRoot = db.Series.Single(s => s.Id == granted).RootFolderId;
            hiddenRoot = db.Series.Single(s => s.Id == hidden).RootFolderId;
            db.UserRootFolders.Add(new UserRootFolder { UserId = reader, RootFolderId = grantedRoot });
            db.SaveChanges();
        }

        var at = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        AddEvent(StatsEventType.SeriesAdded, at, 1, hidden, "Hidden");
        AddEvent(StatsEventType.SeriesAdded, at, 1, granted, "Granted");
        AddEvent(StatsEventType.ChapterDownloaded, at, 9, hidden, "Hidden");
        AddEvent(StatsEventType.ChapterDownloaded, at, 2, granted, "Granted");
        AddEvent(StatsEventType.SeriesRemoved, at, 1, null, "Gone A",
            payload: $$"""{"genres":["Horror"],"rootFolderId":{{hiddenRoot}}}""");
        AddEvent(StatsEventType.SeriesRemoved, at, 1, null, "Gone B",
            payload: $$"""{"genres":["Comedy"],"rootFolderId":{{grantedRoot}}}""");
        AddEvent(StatsEventType.SeriesRemoved, at, 1, null, "Gone legacy", payload: """{"genres":["Drama"]}""");

        var stats = await Activity(caller: reader, allRootFolders: false).StatsAsync(
            reader, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 0, CancellationToken.None);

        Assert.Equal(["Granted"], stats.Added.Select(e => e.Title));
        Assert.Equal(["Gone B", "Gone legacy"], stats.Removed.Select(e => e.Title).Order());
        Assert.Equal(2, stats.Totals.ChaptersDownloaded);
        Assert.DoesNotContain(stats.TopGenres, g => g.Name == "Horror");
    }

    [Fact]
    public async Task A_removal_from_a_folder_the_caller_cannot_see_adds_no_year()
    {
        var reader = _db.SeedUser("restricted", Maki.Core.Security.MakiPermission.None, allRootFolders: false);
        var granted = _db.SeedSeries("Granted");
        var hidden = _db.SeedSeries("Hidden");
        int hiddenRoot;
        using (var db = _db.NewContext())
        {
            hiddenRoot = db.Series.Single(s => s.Id == hidden).RootFolderId;
            var grantedRoot = db.Series.Single(s => s.Id == granted).RootFolderId;
            db.UserRootFolders.Add(new UserRootFolder { UserId = reader, RootFolderId = grantedRoot });
            db.SaveChanges();
        }

        AddEvent(StatsEventType.SeriesAdded, new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 1, granted, "Granted");
        // A row written before series keys: only its payload names the folder.
        AddEvent(StatsEventType.SeriesRemoved, new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc), 1, null, "Gone",
            payload: $$"""{"rootFolderId":{{hiddenRoot}}}""");

        Assert.Equal([2026], await Activity(caller: reader, allRootFolders: false).YearsAsync(reader, 0, CancellationToken.None));
        Assert.Equal([2026, 2024], await Activity().YearsAsync(TestUser, 0, CancellationToken.None));
    }

    [Fact]
    public async Task AnAddedThenRemovedSeriesFollowsItsRemovalSnapshotForRestrictedCallers()
    {
        var reader = _db.SeedUser("restricted", Maki.Core.Security.MakiPermission.None, allRootFolders: false);
        var granted = _db.SeedSeries("Granted");
        int grantedRoot;
        using (var db = _db.NewContext())
        {
            grantedRoot = db.Series.Single(s => s.Id == granted).RootFolderId;
            db.UserRootFolders.Add(new UserRootFolder { UserId = reader, RootFolderId = grantedRoot });
            db.SaveChanges();
        }

        var at = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        using (var db = _db.NewContext())
        {
            db.StatsEvents.Add(new StatsEvent
            {
                Type = StatsEventType.SeriesAdded, Timestamp = at, SeriesKey = "mb:7", SeriesTitle = "Gone", Value = 1
            });
            db.StatsEvents.Add(new StatsEvent
            {
                Type = StatsEventType.SeriesRemoved, Timestamp = at.AddDays(1), SeriesKey = "mb:7",
                SeriesTitle = "Gone", Value = 1, PayloadJson = $$"""{"rootFolderId":{{grantedRoot + 100}}}"""
            });
            db.SaveChanges();
        }

        var restricted = await Activity(caller: reader, allRootFolders: false).StatsAsync(
            reader, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 0, CancellationToken.None);
        var open = await Activity().StatsAsync(
            TestUser, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 0, CancellationToken.None);

        Assert.Empty(restricted.Added);
        Assert.Empty(restricted.Removed);
        Assert.Single(open.Added);
        Assert.Single(open.Removed);
    }

    [Fact]
    public async Task YearsOnlyHeldByHiddenFolderEventsAreNotOfferedToRestrictedCallers()
    {
        var reader = _db.SeedUser("restricted", Maki.Core.Security.MakiPermission.None, allRootFolders: false);
        var hidden = _db.SeedSeries("Hidden");
        var granted = _db.SeedSeries("Granted");
        using (var db = _db.NewContext())
        {
            db.UserRootFolders.Add(new UserRootFolder
            {
                UserId = reader, RootFolderId = db.Series.Single(s => s.Id == granted).RootFolderId
            });
            db.SaveChanges();
        }

        AddEvent(StatsEventType.SeriesAdded, new DateTime(2023, 5, 1, 0, 0, 0, DateTimeKind.Utc), 1, hidden, "Hidden");
        AddEvent(StatsEventType.SeriesAdded, new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc), 1, granted, "Granted");

        var restricted = await Activity(caller: reader, allRootFolders: false)
            .YearsAsync(reader, 0, CancellationToken.None);
        var open = await Activity().YearsAsync(TestUser, 0, CancellationToken.None);

        Assert.Equal([2024], restricted);
        Assert.Equal([2024, 2023], open);
    }
}
