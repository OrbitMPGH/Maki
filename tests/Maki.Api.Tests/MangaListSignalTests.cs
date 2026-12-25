using System.Globalization;
using System.Reflection;
using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Core.Scrobbling;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.Tests;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Quartz;

namespace Maki.Api.Tests;

/// <summary>Reading a tracker's manga list, and what the seeds make of it.</summary>
public sealed class MangaListSignalTests : IDisposable
{
    private const int UserId = 1;
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    private readonly TestDb _db = new();
    private readonly DumpDbBuilder _dump = new();

    public MangaListSignalTests()
    {
        using var db = _db.NewContext();
        db.Users.Single(u => u.Id == UserId).Permissions = MakiPermission.UseTrackers;
        db.SaveChanges();
    }

    public void Dispose()
    {
        _dump.Dispose();
        _db.Dispose();
    }

    // ---- helpers ----

    private MangaBakaLocalStore Store(bool available = true) => new(
        new MangaBakaDumpOptions(available ? _dump.Path : "", Path.GetTempPath()), NullLogger<MangaBakaLocalStore>.Instance);

    private MangaListSignalService Sync(MangaBakaLocalStore store, params IScrobbleTracker[] trackers) =>
        new(_db.ScopeFactory(), trackers, store, NullLogger<MangaListSignalService>.Instance);

    private void OptIn(string service = "anilist", int userId = UserId)
    {
        using var db = _db.NewContext();
        UserSettingsStore.SetAsync(db, userId, SettingKeys.RecommendationsMangaListsSourceKey(service), "true").GetAwaiter().GetResult();
    }

    private string? Setting(string key)
    {
        using var db = _db.NewContext();
        return UserSettingsStore.GetAsync(db, UserId, key).GetAwaiter().GetResult();
    }

    /// <summary>Whether the list counts as read, so the next tick leaves it alone.</summary>
    private bool ReadBefore() => DateTime.TryParse(
        Setting(SettingKeys.RecommendationsMangaListsLastSyncKey("anilist")), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _);

    private async Task<long> RevisionAsync()
    {
        using var db = _db.NewContext(UserId);
        return (await RecommendationFeedbackService.VersionsAsync(db, UserId, default)).SignalRevision;
    }

    private void Row(long mangaBakaId, MangaListStatus status = MangaListStatus.Completed, double? score = null,
        int? chapters = 40, int? daysAgo = null, string service = "anilist", int userId = UserId)
    {
        using var db = _db.NewContext();
        db.MangaListSignals.Add(new MangaListSignal
        {
            UserId = userId, Service = service, RemoteId = $"r{mangaBakaId}", MangaBakaId = mangaBakaId, Status = status,
            Score = score, ChaptersRead = chapters, LastReadOn = daysAgo is { } d ? Today.AddDays(-d) : null,
        });
        db.SaveChanges();
    }

    private List<MangaListSignal> Rows()
    {
        using var db = _db.NewContext();
        return db.MangaListSignals.AsNoTracking().OrderBy(x => x.Id).ToList();
    }

    private int Library(int mangaBakaId, int addedDaysAgo = 1000, int readChapters = 0, int readDaysAgo = 0, double? rating = null,
        ReadingStatus? status = null, int? year = null, bool bulkMarked = false)
    {
        var id = _db.SeedSeries($"Series {mangaBakaId}", configure: s =>
        {
            s.MangaBakaId = mangaBakaId;
            s.Added = DateTime.UtcNow.AddDays(-addedDaysAgo);
            s.Year = year;
        });
        using var db = _db.NewContext();
        var chapters = Enumerable.Range(1, readChapters).Select(i => new Chapter { SeriesId = id, Number = i, FileRemovedAt = DateTime.UtcNow }).ToList();
        db.Chapters.AddRange(chapters);
        db.SaveChanges();
        db.ChapterProgress.AddRange(chapters.Select(c => new ChapterProgress
        {
            UserId = UserId, SeriesId = id, ChapterId = c.Id, Completed = true, UpdatedAt = DateTime.UtcNow.AddDays(-readDaysAgo),
            BulkMarked = bulkMarked,
        }));

        if (rating is not null || status is not null)
        {
            db.UserSeriesStates.Add(new UserSeriesState
            {
                UserId = UserId, SeriesId = id, Rating = rating, Status = status ?? ReadingStatus.PlanToRead,
                StatusChangedAt = status is null ? null : DateTime.UtcNow,
            });
        }

        db.SaveChanges();
        return id;
    }

    private void SyncedByMaki(int seriesId, string service = "anilist", bool pushed = true)
    {
        using var db = _db.NewContext();
        db.SeriesScrobbleStates.Add(new SeriesScrobbleState
        {
            UserId = UserId, SeriesId = seriesId, Service = service, Chapter = 40, SyncedAt = DateTime.UtcNow, Pushed = pushed,
        });
        db.SaveChanges();
    }

    private async Task<SeedSnapshot> SnapshotAsync(MangaBakaLocalStore? catalogue = null, string ceiling = "erotica", int userId = UserId)
    {
        using var db = _db.NewContext(userId);
        return await new SeedWeightService(
                new BehavioralTasteService(TasteTuning.Default), TasteTuning.Default, new FakeAppSettings(), catalogue)
            .SnapshotAsync(db, new TestCurrentUser(userId, maxContentRating: ceiling));
    }

    /// <summary>The whole-shelf weight of each library title, 1 where it has none of its own.</summary>
    private async Task<Func<long, double>> ShelfAsync(int userId = UserId)
    {
        var shelf = (await SnapshotAsync(userId: userId)).Effective.ShelfWeights!;
        return id => shelf.GetValueOrDefault(id, TasteWeights.Neutral);
    }

    private void State(int seriesId, int userId = UserId, int? addedDaysAgo = null, int? statusDaysAgo = null, bool auto = false)
    {
        using var db = _db.NewContext();
        db.UserSeriesStates.Add(new UserSeriesState
        {
            UserId = userId, SeriesId = seriesId, StatusAuto = auto,
            AddedToLibraryAtUtc = addedDaysAgo is { } a ? DateTime.UtcNow.AddDays(-a) : null,
            StatusChangedAt = statusDaysAgo is { } s ? DateTime.UtcNow.AddDays(-s) : null,
        });
        db.SaveChanges();
    }

    /// <summary>Progress in a chapter without a file. Moved in directly, so the title's status stays as it was.</summary>
    private void Opened(int seriesId, int daysAgo, Action<ChapterProgress>? configure = null, int userId = UserId)
    {
        using var db = _db.NewContext();
        using var moving = db.MovingReads();
        var chapter = new Chapter { SeriesId = seriesId, Number = 1 };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        var progress = new ChapterProgress
        {
            UserId = userId, SeriesId = seriesId, ChapterId = chapter.Id, PageIndex = 5, PageCount = 60,
            UpdatedAt = DateTime.UtcNow.AddDays(-daysAgo),
        };
        configure?.Invoke(progress);
        db.ChapterProgress.Add(progress);
        db.SaveChanges();
    }

    private static RemoteListEntry Entry(long aniListId, ScrobbleStatus status = ScrobbleStatus.Completed, int? finishedDaysAgo = null,
        double? score = null) =>
        new($"{aniListId}", status, "Title", AniListId: aniListId, Score: score, Chapters: 10,
            FinishedOn: finishedDaysAgo is { } d ? Today.AddDays(-d) : null);

    // ---- sync ----

    [Fact]
    public async Task A_sync_stores_matched_titles_without_their_names_and_reads_no_planned_ones()
    {
        _dump.AddSeries(700, "A", aniListId: 1).AddSeries(701, "B", type: "novel", aniListId: 2);
        OptIn();
        var tracker = new FakeTracker("anilist")
        {
            Entries =
            [
                Entry(1, finishedDaysAgo: 30, score: 8.5), Entry(2), Entry(3), Entry(4, ScrobbleStatus.PlanToRead),
                Entry(5, ScrobbleStatus.Other),
            ],
        };

        Assert.Equal(MangaListSyncOutcome.Synced, await Sync(Store(), tracker).SyncAsync(UserId, "anilist"));

        Assert.DoesNotContain(ScrobbleStatus.PlanToRead, tracker.Asked);
        var rows = Rows();
        Assert.Equal(["1", "2", "3"], rows.Select(r => r.RemoteId));
        Assert.Equal([700, null, null], rows.Select(r => r.MangaBakaId));
        Assert.Equal((8.5, 10, Today.AddDays(-30)), (rows[0].Score, rows[0].ChaptersRead, rows[0].LastReadOn));
        using var db = _db.NewContext();
        Assert.Empty(db.Series);
    }

    [Fact]
    public async Task A_resync_updates_adds_and_removes()
    {
        _dump.AddSeries(700, "A", aniListId: 1).AddSeries(701, "B", aniListId: 2).AddSeries(702, "C", aniListId: 3);
        OptIn();
        var tracker = new FakeTracker("anilist") { Entries = [Entry(1, ScrobbleStatus.Reading), Entry(2)] };
        var sync = Sync(Store(), tracker);
        await sync.SyncAsync(UserId, "anilist");

        tracker.Entries = [Entry(1), Entry(3)];
        await sync.SyncAsync(UserId, "anilist");

        Assert.Equal([(700L, MangaListStatus.Completed), (702L, MangaListStatus.Completed)],
            Rows().Select(r => (r.MangaBakaId!.Value, r.Status)));
    }

    [Fact]
    public async Task A_list_cut_short_updates_what_it_saw_and_removes_nothing()
    {
        Row(700);
        OptIn();
        _dump.AddSeries(701, "B", aniListId: 2);
        var tracker = new FakeTracker("anilist") { Entries = [Entry(2)], Truncated = true };

        await Sync(Store(), tracker).SyncAsync(UserId, "anilist");

        Assert.Equal([700, 701], Rows().Select(r => r.MangaBakaId));
    }

    public static TheoryData<string> Failures => ["tracker", "rate-limit", "network", "timeout"];

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_failed_read_keeps_the_stored_list_and_is_tried_again_next_hour(string kind)
    {
        Row(700);
        OptIn();
        var tracker = new FakeTracker("anilist")
        {
            Failure = kind switch
            {
                "tracker" => new TrackerException("no"),
                "rate-limit" => new TrackerBackOffException("slow down", DateTimeOffset.UtcNow.AddMinutes(5)),
                "network" => new HttpRequestException("down"),
                _ => new TaskCanceledException("timed out"),
            },
        };
        var sync = Sync(Store(), tracker);

        Assert.Equal(MangaListSyncOutcome.Failed, await sync.SyncAsync(UserId, "anilist"));
        await sync.TickAsync();

        Assert.Equal(700, Assert.Single(Rows()).MangaBakaId);
        Assert.False(ReadBefore());
        Assert.Null(Setting(SettingKeys.RecommendationsMangaListsLastSyncKey("anilist")));
        Assert.Equal(2, tracker.Reads);
    }

    [Fact]
    public async Task One_tracker_failing_does_not_stop_the_other_and_a_read_list_waits_a_day()
    {
        _dump.AddSeries(700, "A", aniListId: 1);
        OptIn("mal");
        OptIn();
        var broken = new FakeTracker("mal") { Failure = new InvalidOperationException("unexpected") };
        var fine = new FakeTracker("anilist") { Entries = [Entry(1)] };
        var sync = Sync(Store(), broken, fine);

        await sync.TickAsync();
        await sync.TickAsync();

        Assert.Equal((2, 1), (broken.Reads, fine.Reads));
        Assert.Single(Rows());

        using (var db = _db.NewContext())
        {
            await UserSettingsStore.SetAsync(db, UserId, SettingKeys.RecommendationsMangaListsLastSyncKey("anilist"),
                DateTime.UtcNow.AddHours(-25).ToString("O", CultureInfo.InvariantCulture));
        }

        await sync.TickAsync();
        Assert.Equal(2, fine.Reads);
    }

    [Theory]
    [InlineData(false, true, MangaListSyncOutcome.NotConnected)]
    [InlineData(true, false, MangaListSyncOutcome.NoCatalogue)]
    public async Task Nothing_is_read_or_deleted_while_signed_out_or_without_a_catalogue(
        bool signedIn, bool catalogue, MangaListSyncOutcome expected)
    {
        Row(700);
        OptIn();
        var tracker = new FakeTracker("anilist") { SignedIn = signedIn };

        Assert.Equal(expected, await Sync(Store(catalogue), tracker).SyncAsync(UserId, "anilist"));

        Assert.Equal(0, tracker.Reads);
        Assert.Single(Rows());
    }

    [Fact]
    public async Task A_list_nobody_opted_in_is_never_read()
    {
        _db.SeedUser("other");
        OptIn("mal");
        var tracker = new FakeTracker("anilist") { Entries = [Entry(1)] };

        await Sync(Store(), tracker).TickAsync();

        Assert.Equal(0, tracker.Reads);
    }

    [Fact]
    public async Task A_list_switched_off_while_it_is_being_read_is_not_stored()
    {
        _dump.AddSeries(700, "A", aniListId: 1);
        Row(700);
        OptIn();
        var tracker = new FakeTracker("anilist") { Entries = [Entry(1)] };
        tracker.OnRead = async () =>
        {
            using var db = _db.NewContext();
            await MangaListSignalService.ForgetAsync(db, UserId, "anilist", optOut: true, default);
        };

        Assert.Equal(MangaListSyncOutcome.Off, await Sync(Store(), tracker).SyncAsync(UserId, "anilist"));

        Assert.Empty(Rows());
        Assert.False(ReadBefore());
    }

    /// <summary>The switch stays on when only the account changes, so the switch alone cannot tell.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_old_accounts_list_is_not_stored_when_the_account_changes_during_the_read(bool readBefore)
    {
        _dump.AddSeries(700, "A", aniListId: 1).AddSeries(701, "B", aniListId: 2);
        OptIn();
        var tracker = new FakeTracker("anilist") { Entries = [Entry(1)] };
        var sync = Sync(Store(), tracker);
        if (readBefore)
        {
            await sync.SyncAsync(UserId, "anilist");
        }

        tracker.OnRead = async () =>
        {
            using var db = _db.NewContext();
            await MangaListSignalService.ForgetAsync(db, UserId, "anilist", optOut: false, default);
        };
        Assert.Equal(MangaListSyncOutcome.Off, await sync.SyncAsync(UserId, "anilist"));
        Assert.Empty(Rows());

        (tracker.OnRead, tracker.Entries) = (null, [Entry(2)]);
        await sync.TickAsync();
        Assert.Equal(701, Assert.Single(Rows()).MangaBakaId);
        Assert.True(ReadBefore());
    }

    [Fact]
    public async Task A_read_that_finds_the_same_list_writes_no_row_and_keeps_the_signal_revision()
    {
        _dump.AddSeries(700, "A", aniListId: 1);
        OptIn();
        var tracker = new FakeTracker("anilist") { Entries = [Entry(1, finishedDaysAgo: 30, score: 8.5)] };
        var sync = Sync(Store(), tracker);
        await sync.SyncAsync(UserId, "anilist");
        var (written, revision) = (Rows()[0].UpdatedAtUtc, await RevisionAsync());

        await sync.SyncAsync(UserId, "anilist");
        Assert.Equal((written, revision), (Rows()[0].UpdatedAtUtc, await RevisionAsync()));

        tracker.Entries = [Entry(1, finishedDaysAgo: 30, score: 9)];
        await sync.SyncAsync(UserId, "anilist");
        Assert.True(await RevisionAsync() > revision);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task A_reader_without_the_trackers_permission_or_a_disabled_one_is_not_read(bool allowed, bool disabled)
    {
        var reader = _db.SeedUser("reader", allowed ? MakiPermission.UseTrackers : MakiPermission.None);
        using (var db = _db.NewContext())
        {
            db.Users.Single(u => u.Id == reader).Disabled = disabled;
            db.SaveChanges();
        }

        OptIn(userId: reader);
        var tracker = new FakeTracker("anilist") { Entries = [Entry(1)] };

        await Sync(Store(), tracker).TickAsync();

        Assert.Equal(0, tracker.Reads);
    }

    [Fact]
    public async Task A_failed_read_never_logs_what_the_tracker_answered()
    {
        OptIn();
        var log = new RecordingLogger();
        var tracker = new FakeTracker("anilist") { Failure = new TrackerException("AniList API error (400): Secret Title") };

        await new MangaListSignalService(_db.ScopeFactory(), [tracker], Store(), log).SyncAsync(UserId, "anilist");

        Assert.Contains(nameof(TrackerException), Assert.Single(log.Lines));
        Assert.DoesNotContain("Secret Title", log.Lines[0]);
    }

    [Fact]
    public async Task Two_thousand_titles_land_in_one_sync()
    {
        OptIn();
        using (_dump.BeginBatch())
        {
            for (var i = 1; i <= 2000; i++)
            {
                _dump.AddSeries(10_000 + i, $"S{i}", aniListId: i);
            }
        }

        var tracker = new FakeTracker("anilist") { Entries = [.. Enumerable.Range(1, 2000).Select(i => Entry(i, finishedDaysAgo: i))] };
        await Sync(Store(), tracker).SyncAsync(UserId, "anilist");

        Assert.Equal(2000, Rows().Count(r => r.MangaBakaId is not null));

        var snapshot = await SnapshotAsync(Store());
        Assert.Equal(2000, snapshot.ReadElsewhere.Count);
        Assert.Equal(TrackerListPolicy.MaxSeeds, snapshot.Effective.EligibleIds.Count);
        // The most recent ones are the ones that stay.
        Assert.Equal(Enumerable.Range(1, TrackerListPolicy.MaxSeeds).Select(i => 10_000L + i), snapshot.Effective.EligibleIds);
        Assert.Equal(snapshot.Effective.EligibleIds.Order(), snapshot.Effective.ShelfWeights!.Keys.Order());
    }

    // ---- switching off and unlinking ----

    [Fact]
    public async Task Forgetting_a_tracker_deletes_its_rows_only_and_moves_the_signal_revision()
    {
        var other = _db.SeedUser("other");
        OptIn();
        Row(700);
        Row(700, service: "mal");
        Row(700, userId: other);
        using var db = _db.NewContext(UserId);
        var before = (await RecommendationFeedbackService.VersionsAsync(db, UserId, default)).SignalRevision;

        await MangaListSignalService.ForgetAsync(db, UserId, "anilist", optOut: true, default);

        Assert.Equal([("mal", UserId), ("anilist", other)], Rows().Select(r => (r.Service, r.UserId)));
        Assert.Null(Setting(SettingKeys.RecommendationsMangaListsSourceKey("anilist")));
        Assert.True((await RecommendationFeedbackService.VersionsAsync(db, UserId, default)).SignalRevision > before);
    }

    [Fact]
    public async Task Disconnecting_and_switching_off_both_forget_the_list()
    {
        var tokens = new ScrobbleTokenStore(_db.ScopeFactory());
        using var db = _db.NewContext(UserId);
        var current = new TestCurrentUser(UserId, permissions: MakiPermission.UseTrackers);
        var controller = new ScrobbleController(
            new TestLocalizer(), Scrobbler(tokens), animeSources: null!, tokens, settings: null!,
            new UserSettingsService(db, current), db, current, schedulerFactory: null!, NullLogger<ScrobbleController>.Instance);

        OptIn();
        Row(700);
        Assert.IsType<OkObjectResult>(await controller.Disconnect("anilist", default));
        Assert.Empty(Rows());
        Assert.Null(Setting(SettingKeys.RecommendationsMangaListsSourceKey("anilist")));

        OptIn("mal");
        Row(701, service: "mal");
        Assert.IsType<OkObjectResult>(await controller.SetPreferences("mal", new(true, true), default));
        Assert.Single(Rows());
        Assert.IsType<OkObjectResult>(await controller.SetPreferences("mal", new(true, true, MangaList: false), default));
        Assert.Empty(Rows());
        Assert.Null(Setting(SettingKeys.RecommendationsMangaListsSourceKey("mal")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Connecting_an_account_drops_the_list_of_the_one_before_and_reads_it_again(bool on)
    {
        var tokens = new ScrobbleTokenStore(_db.ScopeFactory());
        using var db = _db.NewContext(UserId);
        var current = new TestCurrentUser(UserId, permissions: MakiPermission.UseTrackers);
        var scheduler = DispatchProxy.Create<IScheduler, SchedulerProxy>();
        var factory = DispatchProxy.Create<ISchedulerFactory, SchedulerProxy>();
        ((SchedulerProxy)(object)factory).Scheduler = scheduler;
        var controller = new ScrobbleController(
            new TestLocalizer(), Scrobbler(tokens), animeSources: null!, tokens, settings: null!,
            new UserSettingsService(db, current), db, current, factory, NullLogger<ScrobbleController>.Instance);
        if (on)
        {
            OptIn();
        }

        Row(700);
        await controller.AccountConnectedAsync("anilist", null, default);

        Assert.Equal(on ? 0 : 1, Rows().Count);
        Assert.Equal(on ? "true" : null, Setting(SettingKeys.RecommendationsMangaListsSourceKey("anilist")));
        Assert.Equal(on ? 1 : 0, ((SchedulerProxy)(object)scheduler).Calls);
    }

    public class SchedulerProxy : DispatchProxy
    {
        public IScheduler? Scheduler { get; set; }
        public int Calls { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Calls++;
            return method!.Name == nameof(ISchedulerFactory.GetScheduler) ? Task.FromResult(Scheduler!) : Task.CompletedTask;
        }
    }

    private ScrobbleService Scrobbler(ScrobbleTokenStore tokens)
    {
        var app = new FakeAppSettings();
        var user = new UserSettingsStoreService(_db.ScopeFactory());
        var options = new ScrobbleTrackerOptions();
        return new ScrobbleService(
            _db.ScopeFactory(), settings: null!, user, kavitaUser: null!, kavita: null!, volumeBoundaries: null!,
            new AniListTracker(null!, app, tokens, options, NullLogger<AniListTracker>.Instance),
            new MalTracker(null!, app, tokens, options, NullLogger<MalTracker>.Instance),
            new MangaBakaTracker(null!, user, tokens, options, NullLogger<MangaBakaTracker>.Instance),
            new KitsuTracker(null!, app, user, tokens, options, NullLogger<KitsuTracker>.Instance),
            new MangaUpdatesTracker(null!, user, tokens, options, NullLogger<MangaUpdatesTracker>.Instance),
            NullLogger<ScrobbleService>.Instance);
    }

    // ---- seeds ----

    [Fact]
    public async Task A_title_read_elsewhere_seeds_by_its_score_and_leaves_pages_without_joining_the_library()
    {
        OptIn();
        Row(500, score: 9, daysAgo: 10);
        Row(501, daysAgo: 10);

        var snapshot = await SnapshotAsync();

        Assert.Equal([500, 501], snapshot.Effective.EligibleIds);
        Assert.Equal(1.8, snapshot.Effective.Weights[500], 8);
        Assert.True(snapshot.Effective.Weights[501] > 1);
        Assert.Equal([500, 501], snapshot.KnownIds);
        Assert.Empty(snapshot.Effective.LibraryIds);
        Assert.Empty(snapshot.Observed.EligibleIds);
        Assert.Empty(snapshot.Signals);
    }

    [Fact]
    public async Task Rows_of_a_tracker_that_is_off_and_another_readers_rows_count_for_nothing()
    {
        var other = _db.SeedUser("other");
        OptIn("mal");
        OptIn("anilist", other);
        Row(500);
        Row(501, service: "mal", userId: other);

        var snapshot = await SnapshotAsync();

        Assert.Empty(snapshot.Effective.EligibleIds);
        Assert.Empty(snapshot.KnownIds);
    }

    [Fact]
    public async Task Dropped_low_scored_unopened_ignored_and_disliked_titles_never_seed_but_stay_off_pages()
    {
        OptIn();
        Row(500, MangaListStatus.Dropped);
        Row(501, MangaListStatus.Dropped, score: 2);
        Row(502, score: 3);
        Row(503, MangaListStatus.Reading, chapters: 0);
        Row(504);
        Row(505, score: 10);
        using (var db = _db.NewContext())
        {
            db.RecommendationSignalOverrides.Add(new RecommendationSignalOverride { UserId = UserId, ProviderId = 504, IgnoreAsSeed = true });
            db.RecommendationFeedback.Add(new RecommendationFeedback { UserId = UserId, ProviderId = 505, Sentiment = RecommendationSentiment.Disliked });
            db.SaveChanges();
        }

        var snapshot = await SnapshotAsync();

        Assert.Empty(snapshot.Effective.EligibleIds);
        Assert.Equal([500, 501, 502, 503, 504, 505], snapshot.KnownIds);
        Assert.Equal([501, 502, 505], snapshot.Avoided.Keys.Order());
        Assert.Equal((0.75, 0.5, 1.0), (snapshot.Avoided[501], snapshot.Avoided[502], snapshot.Avoided[505]));
    }

    [Fact]
    public async Task The_content_ceiling_applies_to_titles_outside_the_library()
    {
        _dump.AddSeries(500, "Safe").AddSeries(501, "Not", contentRating: "erotica");
        OptIn();
        Row(500);
        Row(501);

        Assert.Equal([500], (await SnapshotAsync(Store(), ceiling: "suggestive")).Effective.EligibleIds);
        Assert.Equal([500, 501], (await SnapshotAsync(Store())).Effective.EligibleIds);
    }

    [Fact]
    public async Task The_list_fills_in_a_library_title_and_never_overrides_what_was_said_here()
    {
        OptIn();
        Library(500); // nothing here, finished and scored there
        Library(501, rating: 6); // rated here
        Library(502, status: ReadingStatus.Reading); // dropped there, being read here
        Library(503); // dropped there, untouched here
        Library(504, status: ReadingStatus.Dropped); // dropped here
        Library(505, rating: 9); // dropped there, rated here
        Row(500, score: 9, daysAgo: 30);
        Row(501, score: 10);
        Row(502, MangaListStatus.Dropped);
        Row(503, MangaListStatus.Dropped);
        Row(504, score: 10);
        Row(505, MangaListStatus.Dropped);

        var snapshot = await SnapshotAsync();

        Assert.Equal([500, 501, 502, 505], snapshot.Effective.EligibleIds);
        Assert.Equal((1.8, 1.2), (snapshot.Effective.Weights[500], snapshot.Effective.Weights[501]));
        Assert.Equal(Today.AddDays(-30), DateOnly.FromDateTime(snapshot.EffectiveSignals![500].LastReadAt!.Value));
        // The shelf's own charts keep describing what was read in Maki.
        Assert.Empty(snapshot.Signals);
        Assert.DoesNotContain(500L, snapshot.Observed.Weights.Keys);
    }

    [Fact]
    public async Task A_later_read_on_the_list_moves_a_library_title_and_an_earlier_one_does_not()
    {
        OptIn();
        Library(500, readChapters: 5, readDaysAgo: 200);
        Library(501, readChapters: 5, readDaysAgo: 10);
        Row(500, chapters: 30, daysAgo: 20);
        Row(501, chapters: 3, daysAgo: 400);

        var signals = (await SnapshotAsync()).EffectiveSignals!;

        Assert.Equal((30, Today.AddDays(-20)), (signals[500].Completed, DateOnly.FromDateTime(signals[500].LastReadAt!.Value)));
        Assert.Equal((5, Today.AddDays(-10)), (signals[501].Completed, DateOnly.FromDateTime(signals[501].LastReadAt!.Value)));
    }

    [Fact]
    public async Task What_Maki_sent_to_the_tracker_does_not_come_back_as_reading()
    {
        OptIn();
        SyncedByMaki(Library(500, addedDaysAgo: 100));
        SyncedByMaki(Library(501, addedDaysAgo: 100));
        SyncedByMaki(Library(502, addedDaysAgo: 100), service: "mal");
        Row(500, score: 10, daysAgo: 0); // dated by Maki's own push
        Row(501, daysAgo: 300); // from before the series was here
        Row(502, daysAgo: 5); // Maki only ever wrote to the other tracker

        var snapshot = await SnapshotAsync();

        Assert.Equal([501, 502], snapshot.EffectiveSignals!.Keys.Order());
        Assert.DoesNotContain(500L, snapshot.Effective.Weights.Keys);
    }

    /// <summary>These leave no sync record, and move the edit date an unfinished entry is dated by.</summary>
    [Fact]
    public async Task A_rating_or_status_sent_to_the_tracker_does_not_date_the_title()
    {
        OptIn();
        Library(500, addedDaysAgo: 100, rating: 9);
        Library(501, addedDaysAgo: 100, status: ReadingStatus.OnHold);
        Library(502, addedDaysAgo: 100);
        Library(503, addedDaysAgo: 100, rating: 9);
        Library(504, addedDaysAgo: 100, rating: 9);
        Row(500, MangaListStatus.Reading, daysAgo: 0);
        Row(501, MangaListStatus.Paused, daysAgo: 0);
        Row(502, MangaListStatus.Reading, daysAgo: 3); // nothing said here, so nothing was sent
        Row(503, MangaListStatus.Reading, daysAgo: 300); // from before the series was here
        Row(504, daysAgo: 5); // a finish date is the reader's own

        var signals = (await SnapshotAsync()).EffectiveSignals!;

        Assert.Equal([null, null, Today.AddDays(-3), Today.AddDays(-300), Today.AddDays(-5)],
            Enumerable.Range(500, 5).Select(id => signals[id].LastReadAt is { } at ? DateOnly.FromDateTime(at) : (DateOnly?)null));
        Assert.Equal(40, signals[500].Completed);
    }

    [Fact]
    public async Task Progress_only_read_from_a_tracker_leaves_its_score_and_date_the_readers_own()
    {
        OptIn();
        SyncedByMaki(Library(500, addedDaysAgo: 100), pushed: false);
        SyncedByMaki(Library(501, addedDaysAgo: 100));
        Row(500, score: 9, daysAgo: 3);
        Row(501, score: 9, daysAgo: 3);

        var signals = (await SnapshotAsync()).EffectiveSignals!;

        Assert.Equal(Today.AddDays(-3), DateOnly.FromDateTime(signals[500].LastReadAt!.Value));
        Assert.DoesNotContain(501L, signals.Keys);
    }

    /// <summary>4 and below is a dislike, so half a point above it is a score like any other.</summary>
    [Fact]
    public async Task A_score_just_above_a_dislike_weighs_what_it_says()
    {
        OptIn();
        Row(900, score: 4.5, daysAgo: 3);
        Row(901, score: 5, daysAgo: 3);

        var weights = (await SnapshotAsync()).Effective.Weights;

        Assert.Equal(0.9, weights[900] / weights[901], 6);
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData("Reader", 2)]
    [InlineData("someone else", 1)]
    public async Task Connecting_another_account_forgets_what_was_sent_to_the_one_before(string? previous, int kept)
    {
        var tokens = new ScrobbleTokenStore(_db.ScopeFactory());
        await tokens.SaveAsync(new ScrobbleToken { UserId = UserId, Service = "anilist", AccessToken = "t", Username = "reader" });
        using var db = _db.NewContext(UserId);
        db.TrackerPushes.AddRange(
            new TrackerPush { UserId = UserId, Service = "anilist", RemoteId = "1", Chapter = 5 },
            new TrackerPush { UserId = UserId, Service = "mal", RemoteId = "1", Chapter = 5 });
        db.SaveChanges();
        var current = new TestCurrentUser(UserId, permissions: MakiPermission.UseTrackers);
        var controller = new ScrobbleController(
            new TestLocalizer(), Scrobbler(tokens), animeSources: null!, tokens, settings: null!,
            new UserSettingsService(db, current), db, current, schedulerFactory: null!, NullLogger<ScrobbleController>.Instance);

        await controller.AccountConnectedAsync("anilist", previous, default);

        Assert.Equal(kept, db.TrackerPushes.Count());

        await controller.Disconnect("anilist", default);

        Assert.Equal("mal", Assert.Single(db.TrackerPushes.AsNoTracking()).Service);
    }

    [Fact]
    public async Task A_kavita_push_is_recognised_by_its_mapping()
    {
        OptIn();
        Library(500, addedDaysAgo: 100);
        Row(500, daysAgo: 0);
        using (var db = _db.NewContext())
        {
            db.ScrobbleMappings.Add(new ScrobbleMapping { UserId = UserId, KavitaSeriesId = 9, Service = "anilist", RemoteId = "r500" });
            db.ScrobbleSyncStates.Add(new ScrobbleSyncState { UserId = UserId, KavitaSeriesId = 9, Service = "anilist", SyncedAt = DateTime.UtcNow, Pushed = true });
            db.SaveChanges();
        }

        Assert.Empty((await SnapshotAsync()).EffectiveSignals!);
    }

    [Fact]
    public async Task Undated_titles_stop_seeding_once_the_reader_has_enough_dated_ones()
    {
        OptIn();
        Row(900);
        for (var i = 1; i < TrackerListPolicy.EnoughDatedReads; i++)
        {
            Row(500 + i, daysAgo: i);
        }

        Assert.Contains(900L, (await SnapshotAsync()).Effective.EligibleIds);

        Row(599, daysAgo: 50);
        var enough = await SnapshotAsync();

        Assert.DoesNotContain(900L, enough.Effective.EligibleIds);
        Assert.Contains(900L, enough.KnownIds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // MangaUpdates gives no dates at all
    public async Task A_long_list_leaves_unread_library_titles_half_the_weight(bool dated)
    {
        OptIn();
        for (var i = 1; i <= 50; i++)
        {
            Library(i, addedDaysAgo: 0);
        }

        for (var i = 1; i <= 250; i++)
        {
            Row(1000 + i, daysAgo: dated ? i : null);
        }

        var shelf = (await SnapshotAsync()).Effective.ShelfWeights!;

        // Added on the newest day, and without release years all alike.
        Assert.Equal(1.0, shelf.GetValueOrDefault(1, TasteWeights.Neutral));
        Assert.InRange(shelf.Where(x => x.Key > 1000).Sum(x => x.Value), 48, 52);
    }

    [Fact]
    public async Task A_long_list_is_held_to_what_faded_unread_titles_still_weigh()
    {
        OptIn();
        for (var i = 1; i <= 100; i++)
        {
            Library(i, addedDaysAgo: 360);
        }

        for (var i = 1; i <= 250; i++)
        {
            Row(1000 + i, daysAgo: i);
        }

        var shelf = (await SnapshotAsync()).Effective.ShelfWeights!;

        var unread = shelf.Where(x => x.Key <= 1000).Sum(x => x.Value);
        Assert.InRange(unread, 30, 36); // from 100
        Assert.InRange(shelf.Where(x => x.Key > 1000).Sum(x => x.Value), unread - 2, unread + 2);
    }

    [Fact]
    public async Task Unread_library_titles_fade_with_the_time_since_they_were_added()
    {
        Library(1, addedDaysAgo: 0);
        Library(2, addedDaysAgo: 2000);
        Library(3, addedDaysAgo: 2000, rating: 8);
        Library(4, addedDaysAgo: 2000, readChapters: 5);
        Library(5, addedDaysAgo: 2000);
        using (var db = _db.NewContext())
        {
            db.RecommendationFeedback.Add(new RecommendationFeedback
            {
                UserId = UserId, ProviderId = 5, Sentiment = RecommendationSentiment.Liked, UpdatedAtUtc = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        var snapshot = await SnapshotAsync();
        var shelf = snapshot.Effective.ShelfWeights!;

        Assert.Equal(1.0, shelf.GetValueOrDefault(1, TasteWeights.Neutral));
        Assert.InRange(shelf[2], 0.09, 0.12);
        Assert.Equal(1.6, shelf[3]);
        Assert.True(shelf[4] > 1);
        Assert.Equal(RecommendationFeedbackPolicy.LikedWeight, shelf[5]);
        // Rows with chosen seeds and the charts read these.
        Assert.DoesNotContain(2L, snapshot.Effective.Weights.Keys);
        Assert.DoesNotContain(2L, snapshot.Observed.Weights.Keys);
    }

    [Fact]
    public async Task An_unread_title_goes_by_the_readers_own_add_before_the_librarys()
    {
        State(Library(1, addedDaysAgo: 2000), addedDaysAgo: 1);
        State(Library(2, addedDaysAgo: 0), addedDaysAgo: 2000);

        var weight = await ShelfAsync();

        Assert.True(weight(1) > 1.4); // with the extra weight of a recent add
        Assert.InRange(weight(2), 0.09, 0.12);
    }

    [Fact]
    public async Task Each_reader_of_a_shared_title_has_their_own_date()
    {
        var other = _db.SeedUser("other");
        Library(1, addedDaysAgo: 0);
        var shared = Library(2, addedDaysAgo: 2000);
        State(shared, addedDaysAgo: 2000);
        State(shared, other, addedDaysAgo: 0);
        var chosen = Library(3, addedDaysAgo: 2000);
        State(chosen, addedDaysAgo: 2000);
        State(chosen, other, statusDaysAgo: 0);
        State(Library(4), addedDaysAgo: 0);

        var (mine, theirs) = (await ShelfAsync(), await ShelfAsync(other));

        Assert.InRange(mine(2), 0.09, 0.12);
        Assert.InRange(mine(3), 0.09, 0.12);
        Assert.True(theirs(2) > 1.4);
        Assert.Equal(1.0, theirs(3));
    }

    [Fact]
    public async Task Of_two_copies_of_a_title_the_newer_add_counts()
    {
        Library(1, addedDaysAgo: 2000);
        _db.SeedSeries("Second copy", configure: s =>
        {
            s.MangaBakaId = 1;
            s.Added = DateTime.UtcNow;
        });
        Library(2, addedDaysAgo: 2000);

        var weight = await ShelfAsync();

        Assert.Equal(1.0, weight(1));
        Assert.InRange(weight(2), 0.09, 0.12);
    }

    [Fact]
    public async Task A_status_the_reader_set_dates_an_unread_title_and_an_automatic_one_does_not()
    {
        Library(1, addedDaysAgo: 0);
        State(Library(2, addedDaysAgo: 2000), statusDaysAgo: 0);
        State(Library(3, addedDaysAgo: 2000), statusDaysAgo: 0, auto: true);
        State(Library(4, addedDaysAgo: 0), statusDaysAgo: 2000); // the add is the later one

        var weight = await ShelfAsync();

        Assert.Equal(1.0, weight(2));
        Assert.InRange(weight(3), 0.09, 0.12);
        Assert.Equal(1.0, weight(4));
    }

    [Fact]
    public async Task An_opened_title_without_a_finished_chapter_goes_by_when_it_was_last_open()
    {
        Library(1, addedDaysAgo: 0);
        Opened(Library(2, addedDaysAgo: 2000), 0);
        Opened(Library(3, addedDaysAgo: 2000), 0, p => p.Completed = true); // marked read, no file
        Opened(Library(4, addedDaysAgo: 2000), 180);
        Opened(Library(5, addedDaysAgo: 2000), 0, p => (p.Completed, p.Watched) = (true, true));
        Opened(Library(6, addedDaysAgo: 2000), 0, p => p.UnreadAt = DateTime.UtcNow);
        Opened(Library(7, addedDaysAgo: 2000), 0, p => p.PageIndex = 0);
        Opened(Library(8, addedDaysAgo: 2000), 0, userId: _db.SeedUser("other", configure: u => u.Disabled = true));

        var weight = await ShelfAsync();

        Assert.Equal(1.0, weight(2));
        Assert.Equal(1.0, weight(3));
        Assert.InRange(weight(4), 0.54, 0.56);
        Assert.All([5, 6, 7, 8], id => Assert.InRange(weight(id), 0.09, 0.12));
    }

    [Fact]
    public async Task Imported_read_marks_do_not_date_an_unread_title()
    {
        Library(1, addedDaysAgo: 0);
        var imported = Library(2, addedDaysAgo: 2000);
        using (var db = _db.NewContext())
        {
            var chapter = new Chapter { SeriesId = imported, Number = 1 };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = UserId, SeriesId = imported, ChapterId = chapter.Id,
                Completed = true, BulkMarked = true, External = true, UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            var state = db.UserSeriesStates.IgnoreQueryFilters().Single(u => u.UserId == UserId && u.SeriesId == imported);
            Assert.Equal((ReadingStatus.Reading, false), (state.Status, state.StatusAuto));
        }

        Assert.InRange((await ShelfAsync())(2), 0.09, 0.12);
    }

    [Fact]
    public async Task Any_number_of_unread_titles_fits_in_the_progress_query()
    {
        Library(1);
        using (var db = _db.NewContext())
        {
            // One more than SQLite takes as parameters of one statement, copied in SQL because EF needs seconds for it.
            var rest = string.Join(", ", db.Model.FindEntityType(typeof(Series))!.GetProperties().Select(p => p.GetColumnName())
                .Except(["Id", "MangaBakaId", "FolderName"]).Select(c => $"\"{c}\""));
            var sql = $"""
                WITH RECURSIVE n(i) AS (SELECT 2 UNION ALL SELECT i + 1 FROM n WHERE i < 32767)
                INSERT INTO "Series" ("MangaBakaId", "FolderName", {rest})
                SELECT i, 'Title ' || i, {rest} FROM n, "Series" WHERE "MangaBakaId" = 1
                """;
            Assert.Equal(32_766, await db.Database.ExecuteSqlRawAsync(sql));
        }

        Assert.NotNull((await SnapshotAsync()).Effective.ShelfWeights);
    }

    [Fact]
    public async Task A_title_dated_in_the_future_does_not_age_the_rest()
    {
        Library(1, addedDaysAgo: -2000);
        Library(2, addedDaysAgo: 0);
        Library(3, addedDaysAgo: 180);

        var weight = await ShelfAsync();

        Assert.Equal(1.0, weight(1));
        Assert.Equal(1.0, weight(2));
        Assert.InRange(weight(3), 0.54, 0.56);
    }

    [Fact]
    public async Task A_fresh_date_on_a_list_ages_unread_library_titles()
    {
        OptIn();
        Library(1, addedDaysAgo: 180);
        Assert.Equal(1.0, (await ShelfAsync())(1));

        Row(1000, daysAgo: 0);

        Assert.InRange((await ShelfAsync())(1), 0.54, 0.56);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_change_of_only_the_year_or_the_add_date_changes_the_fingerprint(bool year)
    {
        Library(1, addedDaysAgo: 0);
        Library(2, addedDaysAgo: 400);
        Library(3, readChapters: 5, bulkMarked: true, year: 2000);
        Library(4, readChapters: 5, bulkMarked: true, year: 2000);
        var before = (await SnapshotAsync()).Fingerprint();
        using (var db = _db.NewContext())
        {
            if (year)
            {
                db.Series.Single(s => s.MangaBakaId == 3).Year = Today.Year;
            }
            else
            {
                db.Series.Single(s => s.MangaBakaId == 2).Added = DateTime.UtcNow.AddDays(-100);
            }

            db.SaveChanges();
        }

        Assert.NotEqual(before, (await SnapshotAsync()).Fingerprint());
    }

    [Fact]
    public async Task Release_years_stand_in_where_a_date_says_nothing()
    {
        for (var i = 1; i <= 20; i++)
        {
            Library(i, addedDaysAgo: 300, year: Today.Year - (i == 1 ? 0 : 18));
        }

        Library(30, readChapters: 5, bulkMarked: true, year: Today.Year);
        Library(31, readChapters: 5, bulkMarked: true, year: Today.Year - 18);

        var snapshot = await SnapshotAsync();
        var shelf = snapshot.Effective.ShelfWeights!;

        // (2 / 20) to the power of -0.4 is 2.5.
        Assert.InRange(shelf[1] / shelf[2], 2.3, 2.7); // imported on one day
        Assert.InRange(shelf[30] / shelf[31], 2.3, 2.7); // marked as read
        Assert.DoesNotContain(1L, snapshot.Effective.Weights.Keys);
        Assert.Equal(snapshot.Effective.Weights[30], snapshot.Effective.Weights[31]);
    }

    [Fact]
    public async Task Undated_titles_of_a_list_go_by_the_year_in_the_catalogue()
    {
        _dump.AddSeries(700, "A", year: Today.Year, aniListId: 1).AddSeries(701, "B", year: Today.Year - 18, aniListId: 2);
        OptIn();
        for (var i = 1; i <= 8; i++)
        {
            Library(i, addedDaysAgo: 0);
        }

        Row(700);
        Row(701);

        var shelf = (await SnapshotAsync(Store())).Effective.ShelfWeights!;

        Assert.True(shelf[700] > 2 * shelf[701]);
    }

    [Fact]
    public async Task One_fresh_title_on_the_list_does_not_take_over_a_library_paused_for_years()
    {
        OptIn();
        for (var i = 1; i <= 30; i++)
        {
            Library(i, addedDaysAgo: 3000, readChapters: 3, readDaysAgo: 1400 + i);
        }

        Row(1000, daysAgo: 1);

        var snapshot = await SnapshotAsync();
        var shelf = snapshot.Effective.ShelfWeights!;

        Assert.InRange(shelf[1000] / shelf.Values.Sum(), 0.2, 0.26);
        Assert.Equal(Today.AddDays(-1), DateOnly.FromDateTime(snapshot.NewestRead!.Value));
    }

    [Fact]
    public async Task A_reader_without_a_tracker_list_gets_the_same_weights_as_before()
    {
        Library(1, readChapters: 5, readDaysAgo: 10);
        Library(2, readChapters: 5, readDaysAgo: 900);
        Library(3, rating: 9);
        var before = await SnapshotAsync();
        Row(1000, daysAgo: 1); // stored, but the tracker is off

        var after = await SnapshotAsync();

        Assert.Equal(before.Effective.ShelfWeights, after.Effective.ShelfWeights);
        Assert.Equal(before.Fingerprint(), after.Fingerprint());
    }

    [Fact]
    public async Task A_manga_list_entry_replaces_what_the_anime_said_about_it()
    {
        OptIn();
        Row(500, MangaListStatus.Dropped);
        using (var db = _db.NewContext())
        {
            db.AnimeSignals.Add(new AnimeSignal
            {
                UserId = UserId, Service = "anilist", AnimeId = 1, Title = "Anime", Score = 10,
                Status = AnimeWatchStatus.Completed, MangaBakaId = 500,
            });
            await UserSettingsStore.SetAsync(db, UserId, SettingKeys.RecommendationsAnimeSignalsEnabled, "true");
        }

        Assert.Empty((await SnapshotAsync()).Effective.EligibleIds);
    }

    [Fact]
    public async Task A_later_date_on_a_scored_title_changes_the_fingerprint()
    {
        OptIn();
        Row(500, score: 8, daysAgo: 400);
        Row(501, score: 8, daysAgo: 300);
        var before = (await SnapshotAsync()).Fingerprint();
        using (var db = _db.NewContext())
        {
            db.MangaListSignals.Single(x => x.MangaBakaId == 500).LastReadOn = Today;
            db.SaveChanges();
        }

        Assert.NotEqual(before, (await SnapshotAsync()).Fingerprint());
    }

    private sealed class RecordingLogger : ILogger<MangaListSignalService>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add($"{formatter(state, exception)} {exception}");
    }

    private sealed class FakeTracker(string name) : IScrobbleTracker
    {
        public List<RemoteListEntry> Entries { get; set; } = [];
        public bool Truncated { get; set; }
        public Exception? Failure { get; set; }
        public Func<Task>? OnRead { get; set; }
        public bool SignedIn { get; set; } = true;
        public int Reads { get; private set; }
        public IReadOnlyCollection<ScrobbleStatus> Asked { get; private set; } = [];

        public string Name => name;
        public string Label => name;
        public bool UsesOAuth => false;
        public Task<bool> ConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default) => Task.FromResult(SignedIn);
        public Task<string?> UsernameAsync(int userId, CancellationToken ct = default) => Task.FromResult<string?>(null);

        public async Task<RemoteList> ReadListAsync(
            int userId, IReadOnlyCollection<ScrobbleStatus> statuses, CancellationToken ct = default)
        {
            Reads++;
            Asked = statuses;
            if (OnRead is { } hook) await hook();
            if (Failure is { } failure) throw failure;
            return new RemoteList([.. Entries], Truncated);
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
}
