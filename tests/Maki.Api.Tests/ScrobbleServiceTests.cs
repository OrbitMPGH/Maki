using System.Globalization;
using System.Net;
using System.Text;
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

/// <summary>
/// Covers #98: <c>ScrobbleService.NativePassAsync</c> opened a fresh, unrestricted DI scope and never
/// narrowed <see cref="Maki.Data.DataScope"/> to the user it was syncing, so the <c>ReadingStates</c>
/// query and the plan-to-read <c>Series</c> scan returned every user's rows. Each connected user's
/// trackers then got pushed progress for everyone's reading, not just their own.
/// </summary>
public class ScrobbleServiceTests
{
    private static ScrobbleService BuildService(TestDb db, FakeUserSettingsStore userSettings) =>
        new(
            db.ScopeFactory(),
            settings: null!,
            userSettings,
            kavitaUser: null!,
            kavita: null!,
            volumeBoundaries: null!,
            anilist: null!,
            mal: null!,
            mangaBaka: null!,
            kitsu: null!,
            mangaUpdates: null!,
            logger: NullLogger<ScrobbleService>.Instance)
        { PaceOverride = TimeSpan.Zero };

    /// <summary>
    /// Builds a service whose <c>_trackers</c> array is all real (if mostly unused) instances -
    /// <see cref="ScrobbleService.FindTracker"/> throws on a null entry before it ever reaches the one
    /// the test cares about, so every slot needs a working object even when only <paramref
    /// name="mangaBaka"/> is exercised.
    /// </summary>
    private static ScrobbleService BuildService(
        TestDb db, FakeUserSettingsStore userSettings, MangaBakaTracker mangaBaka)
    {
        var noopHttp = new FakeHttpClientFactory(new HttpClient(new FakeHttpMessageHandler(
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))));
        var appSettings = new FakeAppSettings();
        var tokens = new FakeScrobbleTokenStore();
        var options = new ScrobbleTrackerOptions();

        return new ScrobbleService(
            db.ScopeFactory(),
            settings: null!,
            userSettings,
            kavitaUser: null!,
            kavita: null!,
            volumeBoundaries: null!,
            anilist: new AniListTracker(noopHttp, appSettings, tokens, options, NullLogger<AniListTracker>.Instance),
            mal: new MalTracker(noopHttp, appSettings, tokens, options, NullLogger<MalTracker>.Instance),
            mangaBaka: mangaBaka,
            kitsu: new KitsuTracker(
                noopHttp, appSettings, userSettings, tokens, options, NullLogger<KitsuTracker>.Instance),
            mangaUpdates: new MangaUpdatesTracker(
                noopHttp, userSettings, tokens, options, NullLogger<MangaUpdatesTracker>.Instance),
            logger: NullLogger<ScrobbleService>.Instance)
        { PaceOverride = TimeSpan.Zero };
    }

    /// <summary>
    /// Two users, each with a granted root folder and a <see cref="ReadingState"/> on a series in it.
    /// Syncing user A must push only A's series, at A's chapter count, never B's.
    /// </summary>
    [Fact]
    public async Task NativePassAsync_OnlyPushesTheSyncingUsersOwnSeries()
    {
        using var db = new TestDb();
        var userA = db.SeedUser("reader-a", MakiPermission.None, allRootFolders: false);
        var userB = db.SeedUser("reader-b", MakiPermission.None, allRootFolders: false);

        var seriesA = db.SeedSeries("Series A", configure: s => s.MangaBakaId = 100);
        var seriesB = db.SeedSeries("Series B", configure: s => s.MangaBakaId = 200);

        using (var seed = db.NewContext())
        {
            var rootA = seed.Series.Single(s => s.Id == seriesA).RootFolderId;
            var rootB = seed.Series.Single(s => s.Id == seriesB).RootFolderId;
            seed.UserRootFolders.Add(new UserRootFolder { UserId = userA, RootFolderId = rootA });
            seed.UserRootFolders.Add(new UserRootFolder { UserId = userB, RootFolderId = rootB });

            seed.ReadingStates.Add(new ReadingState
            {
                UserId = userA, SeriesId = seriesA, Title = "Series A",
                MaxChapter = 5, LastProgressAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            seed.ReadingStates.Add(new ReadingState
            {
                UserId = userB, SeriesId = seriesB, Title = "Series B",
                MaxChapter = 7, LastProgressAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            seed.SaveChanges();
        }

        var userSettings = new FakeUserSettingsStore(db);
        var service = BuildService(db, userSettings);
        var tracker = new FakeScrobbleTracker();

        await service.NativePassAsync(userA, [tracker], ownsKavita: false, CancellationToken.None);

        Assert.Contains(tracker.Pushes, p => p.RemoteId == "100" && p.Chapter == 5);
        Assert.DoesNotContain(tracker.Pushes, p => p.RemoteId == "200");
    }

    // A series re-matched to another tracker entry kept the old entry's sync mark, so the new entry got
    // nothing until the reader passed the old chapter (bug hunt L02-01).
    [Fact]
    public async Task NativePassAsync_PushesToANewEntryWhatTheOldEntryAlreadyHad()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var series = db.SeedSeries("Rematched", configure: s => s.MangaBakaId = 200);
        SeedReading(db, user, series, 5);
        using (var seed = db.NewContext())
        {
            seed.SeriesScrobbleStates.Add(new SeriesScrobbleState
            {
                UserId = user, SeriesId = series, Service = "mangabaka", RemoteId = "100",
                Chapter = 5, Status = "reading", SyncedAt = DateTime.UtcNow,
            });
            seed.SaveChanges();
        }

        var tracker = new FakeScrobbleTracker();
        var service = BuildService(db, new FakeUserSettingsStore(db));
        await service.NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);
        await service.NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);

        var push = Assert.Single(tracker.Pushes);
        Assert.Equal(("200", 5), (push.RemoteId, push.Chapter));
        using var read = db.NewContext();
        Assert.Equal("200", read.SeriesScrobbleStates.AsNoTracking().Single(x => x.SeriesId == series).RemoteId);
    }

    // The progress import must tell a number Maki sent from one the reader reached elsewhere (#408).
    [Fact]
    public async Task NativePassAsync_RemembersWhatItRaisedAnEntryTo_AndTheLastNumberThatWasNotMakis()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var series = db.SeedSeries("Raised", configure: s => s.MangaBakaId = 100);
        SeedReading(db, user, series, 5);
        var service = BuildService(db, new FakeUserSettingsStore(db));

        async Task<(int Chapter, int Before)> SyncAsync(int mark, int remote)
        {
            using (var write = db.NewContext())
            {
                write.ReadingStates.IgnoreQueryFilters().ExecuteUpdate(x => x.SetProperty(r => r.MaxChapter, mark));
                write.SeriesScrobbleStates.IgnoreQueryFilters().ExecuteDelete();
            }

            await service.NativePassAsync(
                user, [new FakeScrobbleTracker { Entry = new RemoteEntry(ProgressChapter: remote) }],
                ownsKavita: false, CancellationToken.None);
            using var read = db.NewContext();
            var push = Assert.Single(read.TrackerPushes.IgnoreQueryFilters());
            Assert.Equal((user, "mangabaka", "100"), (push.UserId, push.Service, push.RemoteId));
            return (push.Chapter, push.Before);
        }

        Assert.Equal((5, 3), await SyncAsync(mark: 5, remote: 3));
        Assert.Equal((6, 3), await SyncAsync(mark: 6, remote: 5)); // over Maki's own 5
        Assert.Equal((6, 3), await SyncAsync(mark: 6, remote: 9)); // the tracker is ahead, nothing raised
        Assert.Equal((12, 9), await SyncAsync(mark: 12, remote: 9));
    }

    [Fact]
    public async Task SaveMappingAsync_ToAnotherEntryForgetsWhatWasPushedToTheOldOne()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        using (var seed = db.NewContext())
        {
            seed.ScrobbleSyncStates.Add(new ScrobbleSyncState
            {
                UserId = user, KavitaSeriesId = 7, Service = "anilist", Chapter = 120, SyncedAt = DateTime.UtcNow,
            });
            seed.SaveChanges();
        }

        var service = BuildService(db, new FakeUserSettingsStore(db));
        await service.SaveMappingAsync(user, 7, "anilist", "1", "search", "Title", CancellationToken.None);
        using (var read = db.NewContext())
        {
            Assert.Single(read.ScrobbleSyncStates.AsNoTracking());
        }

        await service.SaveMappingAsync(user, 7, "anilist", "2", "manual", "Title", CancellationToken.None);

        using var after = db.NewContext();
        Assert.Empty(after.ScrobbleSyncStates.AsNoTracking());
    }

    [Fact]
    public async Task NativePassAsync_PushesVolumeProgressForASeriesReadOnlyByVolume()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var series = db.SeedSeries("Volumes only", configure: s => s.MangaBakaId = 300);
        using (var seed = db.NewContext())
        {
            seed.ReadingStates.Add(new ReadingState
            {
                UserId = user, SeriesId = series, Title = "Volumes only",
                MaxChapter = 0, MaxVolume = 3, LastProgressAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            seed.SaveChanges();
        }

        var tracker = new FakeScrobbleTracker();

        await BuildService(db, new FakeUserSettingsStore(db))
            .NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);

        Assert.Contains(tracker.Pushes, p => p.RemoteId == "300" && p.Volume == 3 && p.Status == ScrobbleStatus.Reading);
    }

    [Fact]
    public async Task NativePassAsync_SendsABatchTrackersWritesTogetherAndRecordsEachOutcome()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var good = db.SeedSeries("Good", configure: s => s.MangaUpdatesId = "pb8uwds");
        var bad = db.SeedSeries("Bad", configure: s => s.MangaUpdatesId = "pb8uwdt");
        var third = db.SeedSeries("Third", configure: s => s.MangaUpdatesId = "pb8uwdu");
        SeedReading(db, user, good, 4);
        SeedReading(db, user, bad, 5);
        SeedReading(db, user, third, 6);

        var tracker = new FakeBatchTracker { FailFor = "pb8uwdt" };

        var counts = await BuildService(db, new FakeUserSettingsStore(db))
            .NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);

        var batch = Assert.Single(tracker.Batches);
        Assert.Equal(3, batch.Count);
        Assert.Empty(tracker.Singles);
        Assert.Equal(2, counts.Updated);
        Assert.Equal(1, counts.Errors);

        using var read = db.NewContext();
        var states = read.SeriesScrobbleStates.AsNoTracking().Where(x => x.Service == "mangaupdates").ToList();
        Assert.Equal(4, states.Single(x => x.SeriesId == good).Chapter);
        Assert.True(string.IsNullOrEmpty(states.Single(x => x.SeriesId == good).Error));
        Assert.False(string.IsNullOrEmpty(states.Single(x => x.SeriesId == bad).Error));
        Assert.True(string.IsNullOrEmpty(states.Single(x => x.SeriesId == third).Error));
    }

    [Fact]
    public async Task NativePassAsync_LogsABatchTrackersBackOffOnceAsAKey_AndLeavesTheSeriesStateAlone()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var bad = db.SeedSeries("Bad", configure: s => s.MangaUpdatesId = "pb8uwdt");
        SeedReading(db, user, bad, 5);

        var tracker = new FakeBatchTracker { FailFor = "pb8uwdt", BackOff = true };

        var counts = await BuildService(db, new FakeUserSettingsStore(db))
            .NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);

        using var read = db.NewContext();
        Assert.Empty(read.SeriesScrobbleStates.AsNoTracking().Where(x => x.SeriesId == bad));
        var log = Assert.Single(read.ScrobbleLog.AsNoTracking().Where(l => l.UserId == user));
        Assert.Equal(ScrobbleService.BackedOffErrorKey, log.MessageKey);
        Assert.Equal(1, counts.Errors);
        Assert.Equal(
            "scrobble.error.backedOff(service=MangaUpdates)",
            ScrobbleService.RenderError(ScrobbleService.BackedOffErrorKey, "MangaUpdates", new TestLocalizer()));
        Assert.Equal("refused", ScrobbleService.RenderError("refused", "MangaUpdates", new TestLocalizer()));
    }

    [Fact]
    public async Task NativePassAsync_StopsAtARefusedSignIn_AndSaysSoOnce()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        foreach (var id in new[] { 100, 200, 300 })
        {
            SeedReading(db, user, db.SeedSeries($"Series {id}", configure: s => s.MangaBakaId = id), 5);
        }

        var counts = await BuildService(db, new FakeUserSettingsStore(db)).NativePassAsync(
            user, [new FakeScrobbleTracker { Throw = new TrackerSignInRefusedException("refused") }],
            ownsKavita: false, CancellationToken.None);

        using var read = db.NewContext();
        var log = Assert.Single(read.ScrobbleLog.AsNoTracking().Where(l => l.UserId == user));
        Assert.Equal(ScrobbleService.SignInRefusedErrorKey, log.MessageKey);
        Assert.Equal(1, counts.Errors);
        Assert.Empty(read.SeriesScrobbleStates.AsNoTracking());
    }

    [Fact]
    public async Task NativePassAsync_DropsABackedOffTrackerForTheRestOfThePass()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var seriesIds = new[] { 100, 200, 300 }
            .Select(id => db.SeedSeries($"Series {id}", configure: s => s.MangaBakaId = id))
            .ToList();
        foreach (var id in seriesIds)
        {
            SeedReading(db, user, id, 5);
        }

        using (var seed = db.NewContext())
        {
            foreach (var id in seriesIds)
            {
                seed.SeriesScrobbleStates.Add(new SeriesScrobbleState
                {
                    UserId = user, SeriesId = id, Service = "mangabaka", Chapter = 3, Status = "reading",
                    SyncedAt = DateTime.UtcNow,
                });
            }

            seed.SaveChanges();
        }

        var tracker = new FakeScrobbleTracker
        {
            Throw = new TrackerBackOffException("blocked", DateTimeOffset.UtcNow.AddMinutes(30)),
        };

        var counts = await BuildService(db, new FakeUserSettingsStore(db))
            .NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);

        Assert.Equal(1, tracker.Reads);
        Assert.Equal(1, counts.Errors);
        using var read = db.NewContext();
        var log = Assert.Single(read.ScrobbleLog.AsNoTracking().Where(l => l.UserId == user));
        Assert.Equal(ScrobbleService.BackedOffErrorKey, log.MessageKey);
        Assert.All(read.SeriesScrobbleStates.AsNoTracking().ToList(), state =>
        {
            Assert.Equal(3, state.Chapter);
            Assert.Null(state.Error);
        });
    }

    [Fact]
    public async Task NativePassAsync_StopsAskingForAGoneEntryUntilTheSeriesIdChanges()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var series = db.SeedSeries("Merged away", configure: s => s.MangaBakaId = 100);
        SeedReading(db, user, series, 5);

        var tracker = new FakeScrobbleTracker { Throw = new TrackerEntryNotFoundException("not found (404)") };
        var service = BuildService(db, new FakeUserSettingsStore(db));

        var first = await service.NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);
        var second = await service.NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);

        Assert.Equal(1, tracker.Reads);
        Assert.Equal(1, first.Errors);
        Assert.Equal(new ScrobbleService.PassCounts(0, 0, 0), second);
        using (var read = db.NewContext())
        {
            var error = read.SeriesScrobbleStates.AsNoTracking().Single(x => x.SeriesId == series).Error;
            Assert.Equal(
                "scrobble.error.remoteGone(service=MangaBaka, remote=100)",
                ScrobbleService.RenderError(error, "MangaBaka", new TestLocalizer()));
            var log = Assert.Single(read.ScrobbleLog.AsNoTracking().Where(l => l.UserId == user));
            Assert.Equal(ScrobbleService.RemoteGoneErrorKey, log.MessageKey);
        }

        using (var context = db.NewContext())
        {
            context.Series.Single(s => s.Id == series).MangaBakaId = 101;
            context.SaveChanges();
        }

        var fixedTracker = new FakeScrobbleTracker();
        await service.NativePassAsync(user, [fixedTracker], ownsKavita: false, CancellationToken.None);

        Assert.Contains(fixedTracker.Pushes, p => p.RemoteId == "101" && p.Chapter == 5);
        using var after = db.NewContext();
        Assert.Null(after.SeriesScrobbleStates.AsNoTracking().Single(x => x.SeriesId == series).Error);
    }

    [Fact]
    public async Task NativePassAsync_SkipsAnUpToDateSeriesAndATrackerWithReadingOff()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var synced = db.SeedSeries("Synced", configure: s => { s.MangaBakaId = 100; s.MalId = 10; });
        var behind = db.SeedSeries("Behind", configure: s => { s.MangaBakaId = 200; s.MalId = 20; });
        SeedReading(db, user, synced, 5);
        SeedReading(db, user, behind, 7);
        using (var seed = db.NewContext())
        {
            seed.SeriesScrobbleStates.Add(new SeriesScrobbleState
            {
                UserId = user, SeriesId = synced, Service = "mangabaka", Chapter = 5, Status = "reading",
                SyncedAt = DateTime.UtcNow,
            });
            seed.SaveChanges();
        }

        var userSettings = new FakeUserSettingsStore(db);
        await userSettings.SetAsync(user, SettingKeys.ScrobbleReadingKey("mal"), "false");
        var mangaBaka = new FakeScrobbleTracker();
        var mal = new FakeScrobbleTracker { TrackerName = "mal" };

        var counts = await BuildService(db, userSettings)
            .NativePassAsync(user, [mangaBaka, mal], ownsKavita: false, CancellationToken.None);

        Assert.Equal(new ScrobbleService.PassCounts(1, 1, 0), counts);
        var push = Assert.Single(mangaBaka.Pushes);
        Assert.Equal(("200", 7), (push.RemoteId, push.Chapter));
        Assert.Equal(0, mal.Reads);
        using var read = db.NewContext();
        Assert.Equal(7, read.SeriesScrobbleStates.AsNoTracking().Single(x => x.SeriesId == behind).Chapter);
    }

    [Fact]
    public async Task NativePassAsync_FlushesABatchTrackerWhenItsBatchIsFull()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        foreach (var (title, slug, chapter) in new[] { ("A", "pb8uwds", 1), ("B", "pb8uwdt", 2), ("C", "pb8uwdu", 3) })
        {
            SeedReading(db, user, db.SeedSeries(title, configure: s => s.MangaUpdatesId = slug), chapter);
        }

        var tracker = new FakeBatchTracker { Limit = 2 };

        await BuildService(db, new FakeUserSettingsStore(db))
            .NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);

        Assert.Equal([2, 1], tracker.Batches.Select(b => b.Count));
    }

    [Fact]
    public async Task NativePassAsync_SendsTwoSeriesOnOneEntryAsTheOneFurtherAlong()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        foreach (var (title, chapter) in new[] { ("A", 9), ("B", 2) })
        {
            SeedReading(db, user, db.SeedSeries(title, configure: s => s.MangaUpdatesId = "pb8uwds"), chapter);
        }

        var tracker = new FakeBatchTracker();
        await BuildService(db, new FakeUserSettingsStore(db))
            .NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);

        Assert.Equal(9, Assert.Single(Assert.Single(tracker.Batches)).Chapter);

        // Remembered as 2, the entry's 9 would read as progress made elsewhere and mark B's chapters read.
        using var read = db.NewContext();
        Assert.Equal((9, 0), read.TrackerPushes.IgnoreQueryFilters().Select(p => new { p.Chapter, p.Before }).AsEnumerable()
            .Select(p => ((int)p.Chapter, (int)p.Before)).Single());
    }

    [Fact]
    public async Task NativePassAsync_FlushesABatchTrackerWhoseOldestWriteHasWaitedTooLong()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        foreach (var (title, slug, chapter) in new[] { ("A", "pb8uwds", 1), ("B", "pb8uwdt", 2), ("C", "pb8uwdu", 3) })
        {
            SeedReading(db, user, db.SeedSeries(title, configure: s => s.MangaUpdatesId = slug), chapter);
        }

        var tracker = new FakeBatchTracker();
        var service = BuildService(db, new FakeUserSettingsStore(db));
        service.MaxBatchWait = TimeSpan.Zero;

        await service.NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);

        Assert.Equal([1, 1, 1], tracker.Batches.Select(b => b.Count));
    }

    [Fact]
    public async Task NativePassAsync_SkipsAMangaUpdatesTrackerForASeriesWithoutASlug()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var series = db.SeedSeries("No slug", configure: s => s.MangaBakaId = 100);
        SeedReading(db, user, series, 3);

        var tracker = new FakeScrobbleTracker { TrackerName = "mangaupdates" };

        await BuildService(db, new FakeUserSettingsStore(db))
            .NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);

        Assert.Empty(tracker.Pushes);
    }

    [Theory]
    [InlineData(IncognitoMode.ScrobbleOnly)]
    [InlineData(IncognitoMode.Full)]
    public async Task NativePassAsync_PushesSavedProgressOnceIncognitoIsOff(IncognitoMode mode)
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var series = db.SeedSeries("Private", configure: s =>
        {
            s.MangaUpdatesId = "pb8uwds";
            s.Incognito = mode;
        });
        SeedReading(db, user, series, 9);

        var userSettings = new FakeUserSettingsStore(db);
        await userSettings.SetAsync(user, SettingKeys.ScrobblePlanToRead, "true");
        var tracker = new FakeScrobbleTracker { TrackerName = "mangaupdates" };

        await BuildService(db, userSettings)
            .NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);

        Assert.Empty(tracker.Pushes);

        using (var context = db.NewContext())
        {
            context.Series.Single(s => s.Id == series).Incognito = IncognitoMode.Off;
            context.SaveChanges();
        }

        await BuildService(db, userSettings)
            .NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);

        var push = Assert.Single(tracker.Pushes);
        Assert.Equal("pb8uwds", push.RemoteId);
        Assert.Equal(9, push.Chapter);
    }

    private static void SeedReading(TestDb db, int userId, int seriesId, double maxChapter)
    {
        using var seed = db.NewContext();
        seed.ReadingStates.Add(new ReadingState
        {
            UserId = userId, SeriesId = seriesId, Title = "Seeded",
            MaxChapter = maxChapter, LastProgressAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        seed.SaveChanges();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NativePassAsync_KeepsTheStatusOfARepeatingEntryOnly(bool repeating)
    {
        using var db = new TestDb();
        var user = db.SeedUser("rereader", MakiPermission.None, allRootFolders: true);
        var series = db.SeedSeries("Rereading", configure: s => s.MangaBakaId = 100);
        using (var seed = db.NewContext())
        {
            seed.ReadingStates.Add(new ReadingState
            {
                UserId = user, SeriesId = series, Title = "Rereading",
                MaxChapter = 5, LastProgressAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            seed.SaveChanges();
        }

        var tracker = new FakeScrobbleTracker
        {
            Entry = new RemoteEntry(ProgressChapter: 2, Status: ScrobbleStatus.Reading, Repeating: repeating),
        };

        await BuildService(db, new FakeUserSettingsStore(db))
            .NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);

        Assert.Equal([repeating], tracker.KeptStatus);
    }

    /// <summary>
    /// Plan-to-read listing (no <see cref="ReadingState"/> at all yet) must respect root-folder grants
    /// too: a series in a folder the syncing user cannot see must never be listed on their tracker.
    /// </summary>
    [Fact]
    public async Task NativePassAsync_PlanToRead_NeverListsSeriesOutsideGrantedRootFolders()
    {
        using var db = new TestDb();
        var userA = db.SeedUser("reader-a", MakiPermission.None, allRootFolders: false);
        var userB = db.SeedUser("reader-b", MakiPermission.None, allRootFolders: false);

        var seriesA = db.SeedSeries("Series A", configure: s => s.MangaBakaId = 100);
        var seriesC = db.SeedSeries("Series C (not A's)", configure: s => s.MangaBakaId = 300);

        using (var seed = db.NewContext())
        {
            var rootA = seed.Series.Single(s => s.Id == seriesA).RootFolderId;
            var rootC = seed.Series.Single(s => s.Id == seriesC).RootFolderId;
            seed.UserRootFolders.Add(new UserRootFolder { UserId = userA, RootFolderId = rootA });
            seed.UserRootFolders.Add(new UserRootFolder { UserId = userB, RootFolderId = rootC });
            seed.SaveChanges();
        }

        var userSettings = new FakeUserSettingsStore(db);
        await userSettings.SetAsync(userA, SettingKeys.ScrobblePlanToRead, "true");

        var service = BuildService(db, userSettings);
        var tracker = new FakeScrobbleTracker();

        await service.NativePassAsync(userA, [tracker], ownsKavita: false, CancellationToken.None);

        // Series A (granted) is listed as plan-to-read; Series C (userB's folder only) never is.
        Assert.Contains(tracker.Pushes, p => p.RemoteId == "100");
        Assert.DoesNotContain(tracker.Pushes, p => p.RemoteId == "300");
    }

    /// <summary>
    /// A read unnumbered chapter (a prologue, an extra) is all an ongoing series may have downloaded,
    /// and neither Maki nor the tracker knows its total while it runs. Only a finished work is
    /// completed on that evidence; completing the ongoing one would stick, since a completed entry is
    /// never demoted.
    /// </summary>
    [Fact]
    public async Task NativePassAsync_CompletesAFinishedOneShotButNotAnOngoingSeriesWithUnknownTotals()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var ongoing = db.SeedSeries("Ongoing", configure: s =>
        {
            s.MangaBakaId = 500;
            s.Status = SeriesStatus.Ongoing;
            s.TotalChapters = null;
        });
        var oneShot = db.SeedSeries("One-shot", configure: s =>
        {
            s.MangaBakaId = 600;
            s.Status = SeriesStatus.Completed;
            s.TotalChapters = null;
        });
        SeedReadSpecial(db, user, ongoing);
        SeedReadSpecial(db, user, oneShot);

        var service = BuildService(db, new FakeUserSettingsStore(db));
        var tracker = new FakeScrobbleTracker();

        await service.NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);

        Assert.Contains(tracker.Pushes, p => p.RemoteId == "600" && p.Chapter == 1 && p.Status == ScrobbleStatus.Completed);
        Assert.DoesNotContain(tracker.Pushes, p => p.RemoteId == "500");
    }

    /// <summary>
    /// A series whose status is unknown and whose total is unknown has no positive evidence of being
    /// over (Kitsu and MangaBaka never say whether it is releasing). It must not be completed; the
    /// same series is completed once the tracker confirms it is not releasing.
    /// </summary>
    [Fact]
    public async Task NativePassAsync_DoesNotCompleteAnUnknownStatusSeriesWithoutTrackerEvidence()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var unknown = db.SeedSeries("Unknown", configure: s =>
        {
            s.MangaBakaId = 700;
            s.Status = SeriesStatus.Unknown;
            s.TotalChapters = null;
        });
        SeedReadSpecial(db, user, unknown);

        var service = BuildService(db, new FakeUserSettingsStore(db));
        var silent = new FakeScrobbleTracker();
        await service.NativePassAsync(user, [silent], ownsKavita: false, CancellationToken.None);
        Assert.DoesNotContain(silent.Pushes, p => p.RemoteId == "700");

        var confirming = new FakeScrobbleTracker { Entry = new RemoteEntry(Releasing: false) };
        await service.NativePassAsync(user, [confirming], ownsKavita: false, CancellationToken.None);
        Assert.Contains(confirming.Pushes, p => p.RemoteId == "700" && p.Chapter == 1 && p.Status == ScrobbleStatus.Completed);
    }

    /// <summary>
    /// Only an unnumbered special was read on a work the tracker lists with 20 chapters: the one-shot
    /// rule must not lift the mark to chapter 1 and push Reading.
    /// </summary>
    [Fact]
    public async Task NativePassAsync_ASpecialOnlyReadOfAMultiChapterSeriesPushesNothing()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var series = db.SeedSeries("Twenty", configure: s =>
        {
            s.MangaBakaId = 800;
            s.Status = SeriesStatus.Completed;
            s.TotalChapters = null;
        });
        SeedReadSpecial(db, user, series);

        var service = BuildService(db, new FakeUserSettingsStore(db));
        var tracker = new FakeScrobbleTracker
        {
            Entry = new RemoteEntry(Status: ScrobbleStatus.PlanToRead, TotalChapters: 20),
        };

        await service.NativePassAsync(user, [tracker], ownsKavita: false, CancellationToken.None);

        Assert.DoesNotContain(tracker.Pushes, p => p.RemoteId == "800");
    }

    private static void SeedReadSpecial(TestDb db, int userId, int seriesId)
    {
        using var seed = db.NewContext();
        var file = new ChapterFile
        {
            SeriesId = seriesId, RelativePath = $"{seriesId}/special.cbz", SourceName = "import",
            DateAdded = DateTime.UtcNow,
        };
        seed.ChapterFiles.Add(file);
        seed.SaveChanges();
        var chapter = new Chapter
        {
            SeriesId = seriesId, Number = null, IsOneShot = true, Title = "Prologue", Language = "en",
            ChapterFileId = file.Id,
        };
        seed.Chapters.Add(chapter);
        seed.SaveChanges();
        seed.ChapterProgress.Add(new ChapterProgress
        {
            UserId = userId, SeriesId = seriesId, ChapterId = chapter.Id, PageIndex = 19, PageCount = 20,
            Completed = true, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        seed.SaveChanges();
    }

    /// <summary>Covers #101: two library series whose titles normalize to the same key ("Overlord" /
    /// "OVERLORD") must not let either one's cross-ids be attributed to a Kavita series under that
    /// name - the ambiguous key is dropped from the index entirely rather than keeping whichever
    /// series was seen first.</summary>
    [Fact]
    public async Task BuildLibraryIndexAsync_CollidingNormalizedTitles_AreExcluded()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        db.SeedSeries("Overlord", configure: s => s.AniListId = 111);
        db.SeedSeries("OVERLORD", configure: s => s.AniListId = 222);
        db.SeedSeries("Unique Series", configure: s => s.AniListId = 333);

        var service = BuildService(db, new FakeUserSettingsStore(db));
        var index = await service.BuildLibraryIndexAsync(user, allRootFolders: true, CancellationToken.None);

        Assert.False(index.ContainsKey("overlord"));
        Assert.True(index.ContainsKey("unique series"));
        Assert.Equal(333, index["unique series"].AniListId);
    }

    /// <summary>
    /// Covers #103: <c>ResolveAsync</c> used to merge saved mappings into the derivation dictionary
    /// with <c>TryAdd</c> after library cross-ids, so a stale library id (from an earlier bad match)
    /// silently won over a user's saved correction whenever both named the same service. The fix
    /// assigns saved mappings first, with the indexer, so they are never displaced.
    /// </summary>
    [Fact]
    public void MergeIdsForDerivation_SavedMappingWinsOverStaleLibraryId()
    {
        var savedMappings = new Dictionary<string, string> { ["anilist"] = "123" }; // the user's correction
        var libraryIds = new Dictionary<string, string> { ["anilist"] = "999", ["mal"] = "50" }; // stale
        var webLinkIds = new Dictionary<string, string>();

        var merged = ScrobbleService.MergeIdsForDerivation(savedMappings, libraryIds, webLinkIds);

        Assert.Equal("123", merged["anilist"]); // saved mapping wins the conflict
        Assert.Equal("50", merged["mal"]); // library still fills a service with no saved mapping
    }

    /// <summary>
    /// Covers #99: the rating-import preview builder used to append directly to the list the
    /// controller reads, so a concurrent poll during a slow preview could enumerate mid-<c>Add</c> and
    /// throw. The fix builds into a private list and republishes an immutable snapshot after each add.
    /// Exercises the real <c>QueueRatingImportPreview</c>/<c>GetRatingImport</c> path end to end, with
    /// a fake HTTP handler standing in for MangaBaka so each series lookup is slow enough to race the
    /// concurrent poller below.
    /// </summary>
    [Fact]
    public async Task RatingImportPreview_ConcurrentPollDuringSlowPreview_DoesNotThrow()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        // The preview paces itself 1.2s between series (Pace), so a handful is plenty of time for the
        // poller below to race the builder without the test running for tens of seconds.
        for (var i = 0; i < 3; i++)
        {
            db.SeedSeries($"Series {i}", configure: s => s.MangaBakaId = 1000 + i);
        }

        var userSettings = new FakeUserSettingsStore(db);
        await userSettings.SetAsync(user, SettingKeys.ScrobbleMangaBakaToken, "test-pat");

        var handler = new FakeHttpMessageHandler(async (request, ct) =>
        {
            await Task.Delay(15, ct); // slow enough for the poller below to race the builder
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/v2/series/", StringComparison.Ordinal))
            {
                return JsonResponse("""{"data":{"titles_romaji":["Test"]}}""");
            }

            if (path.StartsWith("/v1/my/library/", StringComparison.Ordinal))
            {
                var remoteId = int.Parse(path.Split('/')[^1]);
                var rating = remoteId % 10 + 1;
                return JsonResponse(
                    "{\"status\":200,\"data\":{\"rating\":" + rating.ToString(CultureInfo.InvariantCulture) + "}}");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var mangaBaka = new MangaBakaTracker(
            new FakeHttpClientFactory(new HttpClient(handler)), userSettings, new FakeScrobbleTokenStore(),
            new ScrobbleTrackerOptions(), NullLogger<MangaBakaTracker>.Instance);
        var service = BuildService(db, userSettings, mangaBaka);

        service.QueueRatingImportPreview(user, allRootFolders: true, "mangabaka");

        var pollFailures = new List<Exception>();
        var pollCts = new CancellationTokenSource();
        var poller = Task.Run(() =>
        {
            while (!pollCts.IsCancellationRequested)
            {
                try
                {
                    // Enumerating while the background task republishes the reference is exactly what
                    // ApplyRatingImportAsync/GetRatingImport do; a torn read here is the bug.
                    foreach (var item in service.GetRatingImport(user, "mangabaka").Items)
                    {
                        _ = item.SeriesId;
                    }
                }
                catch (Exception e)
                {
                    pollFailures.Add(e);
                }
            }
        });

        while (service.GetRatingImport(user, "mangabaka").Running)
        {
            await Task.Delay(5);
        }

        pollCts.Cancel();
        await poller;

        Assert.Empty(pollFailures);
    }

    // Every unmatched Kavita series was searched on every tracker on every 30-minute tick (bug hunt L02-02).
    [Fact]
    public async Task ResolveAsync_DoesNotSearchATitleAgainThatFoundNothingLately()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var searches = 0;
        var handler = new FakeHttpMessageHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.StartsWith("/v2/series/match", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref searches);
            }

            return Task.FromResult(JsonResponse("{\"status\":200,\"data\":[]}"));
        });
        var settings = new FakeUserSettingsStore(db);
        var mangaBaka = new MangaBakaTracker(
            new FakeHttpClientFactory(new HttpClient(handler)), settings, new FakeScrobbleTokenStore(),
            new ScrobbleTrackerOptions(), NullLogger<MangaBakaTracker>.Instance);
        var service = BuildService(db, settings, mangaBaka);

        await service.ResolveAsync(user, 7, "Unknown Title", null, [], ["mangabaka"], [], CancellationToken.None);
        Assert.Equal(1, searches);

        await service.ResolveAsync(user, 7, "Unknown Title", null, [], ["mangabaka"], [], CancellationToken.None);
        Assert.Equal(1, searches);

        await service.ResolveAsync(user, 7, "Renamed Title", null, [], ["mangabaka"], [], CancellationToken.None);
        Assert.Equal(2, searches);
    }

    private static (ScrobbleService Service, FakeUserSettingsStore Settings, List<string> Writes) MangaBakaHarness(TestDb db)
    {
        var writes = new List<string>();
        var handler = new FakeHttpMessageHandler((request, _) =>
        {
            if (request.Method != HttpMethod.Get)
            {
                lock (writes)
                {
                    writes.Add(request.RequestUri!.AbsolutePath);
                }
            }

            return Task.FromResult(JsonResponse("{\"status\":200,\"data\":{}}"));
        });
        var settings = new FakeUserSettingsStore(db);
        var mangaBaka = new MangaBakaTracker(
            new FakeHttpClientFactory(new HttpClient(handler)), settings, new FakeScrobbleTokenStore(),
            new ScrobbleTrackerOptions(), NullLogger<MangaBakaTracker>.Instance);
        return (BuildService(db, settings, mangaBaka), settings, writes);
    }

    [Fact]
    public async Task SoFarAsk_names_a_signed_in_rating_tracker_until_it_is_answered()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var (service, settings, _) = MangaBakaHarness(db);

        using (var scoped = db.NewContext(user))
        {
            Assert.Empty(await service.SoFarAskAsync(scoped, user));
        }

        await settings.SetAsync(user, SettingKeys.ScrobbleMangaBakaToken, "test-pat");
        using (var scoped = db.NewContext(user))
        {
            Assert.Equal(["mangabaka"], (await service.SoFarAskAsync(scoped, user)).Select(t => t.Service));
        }

        await settings.SetAsync(user, SettingKeys.ScrobbleSoFarKey("mangabaka"), "false");
        using (var scoped = db.NewContext(user))
        {
            Assert.Empty(await service.SoFarAskAsync(scoped, user));
        }
    }

    [Fact]
    public async Task SoFarAsk_skips_a_tracker_with_rating_sync_off()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var (service, settings, _) = MangaBakaHarness(db);
        await settings.SetAsync(user, SettingKeys.ScrobbleMangaBakaToken, "test-pat");
        await settings.SetAsync(user, SettingKeys.ScrobbleRatingsKey("mangabaka"), "false");

        using var scoped = db.NewContext(user);
        Assert.Empty(await service.SoFarAskAsync(scoped, user));
    }

    [Fact]
    public async Task A_so_far_score_reaches_only_trackers_with_the_switch_on()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);
        var (service, settings, writes) = MangaBakaHarness(db);
        await settings.SetAsync(user, SettingKeys.ScrobbleMangaBakaToken, "test-pat");
        var series = new Series { Id = 1, Title = "Vinland Saga", MangaBakaId = 9100 };

        Assert.Empty(await service.PushRatingAsync(user, series, 7, soFar: true));
        Assert.Empty(writes);

        await settings.SetAsync(user, SettingKeys.ScrobbleSoFarKey("mangabaka"), "true");
        Assert.Single(await service.PushRatingAsync(user, series, 7, soFar: true));
        Assert.NotEmpty(writes);
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    /// <summary>
    /// While the live hub is connected, the Kavita pass after a full sweep asks Kavita for the
    /// volumes of the series the hub reported only; without the hub every pass asks for all of them.
    /// </summary>
    [Theory]
    [InlineData(true, 4)]
    [InlineData(false, 6)]
    public async Task The_kavita_pass_fetches_only_reported_series_while_the_hub_is_connected(
        bool connected, int expectedVolumeCalls)
    {
        using var db = new TestDb();
        db.SeedUser();
        var scopes = db.ScopeFactory();
        var settings = new SettingsService(scopes);
        await settings.SetAsync(SettingKeys.KavitaUrl, "http://kavita.test");
        await settings.SetAsync(SettingKeys.KavitaApiKey, "key");

        const string SeriesJson =
            """[{"id":1,"name":"One","libraryId":1,"pages":10,"pagesRead":2},{"id":2,"name":"Two","libraryId":1,"pages":10,"pagesRead":2},{"id":3,"name":"Three","libraryId":1,"pages":10,"pagesRead":2}]""";
        var volumeCalls = 0;
        var kavitaHandler = new FakeHttpMessageHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var json = path.Contains("Plugin/authenticate") ? """{"token":"jwt"}"""
                : path.Contains("all-v2") ? request.RequestUri.Query.Contains("PageNumber=1")
                    ? SeriesJson
                    : "[]"
                : path.Contains("Series/volumes")
                    ? """[{"number":1,"maxNumber":1,"pages":10,"pagesRead":2,"chapters":[{"number":"1","maxNumber":"1","pages":10,"pagesRead":2,"isSpecial":false}]}]"""
                    : null;
            if (path.Contains("Series/volumes"))
            {
                Interlocked.Increment(ref volumeCalls);
            }

            return Task.FromResult(json is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        });
        var noopHttp = new FakeHttpClientFactory(new HttpClient(new FakeHttpMessageHandler(
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))));
        var appSettings = new FakeAppSettings();
        var tokens = new FakeScrobbleTokenStore();
        var options = new ScrobbleTrackerOptions();
        var userSettings = new FakeUserSettingsStore(db);
        var coverage = new KavitaLiveCoverage(TimeProvider.System);
        if (connected)
        {
            coverage.Connected();
        }

        var service = new ScrobbleService(
            scopes, settings, userSettings, new KavitaUserResolver(scopes, settings),
            new Maki.Core.Kavita.KavitaClient(new HandlerClientFactory(kavitaHandler)),
            new VolumeBoundaryService(scopes),
            new AniListTracker(noopHttp, appSettings, tokens, options, NullLogger<AniListTracker>.Instance),
            new MalTracker(noopHttp, appSettings, tokens, options, NullLogger<MalTracker>.Instance),
            new MangaBakaTracker(noopHttp, userSettings, tokens, options, NullLogger<MangaBakaTracker>.Instance),
            new KitsuTracker(noopHttp, appSettings, userSettings, tokens, options, NullLogger<KitsuTracker>.Instance),
            new MangaUpdatesTracker(noopHttp, userSettings, tokens, options, NullLogger<MangaUpdatesTracker>.Instance),
            NullLogger<ScrobbleService>.Instance,
            coverage);

        var summary = await service.SyncAsync();
        Assert.True(3 == volumeCalls, summary);

        coverage.Saw(2);
        await service.SyncAsync();

        Assert.Equal(expectedVolumeCalls, volumeCalls);
    }

    /// <summary>
    /// Kavita numbers a renumbered Tapas series by its old files, so what it reports as chapter 3 is another
    /// episode. Neither the reads nor the mark may come over until the files are rewritten, and after that not
    /// the one the renumbering marked unread, which Kavita goes on reporting.
    /// </summary>
    [Theory]
    [InlineData("old", 1)]
    [InlineData("old", null)]
    [InlineData("2026-12-01T00:00:00Z", 1)]
    [InlineData(null, 1)]
    public async Task The_kavita_pass_leaves_a_series_with_old_numbers_in_its_files_alone(string? hold, int? adoptedAs)
    {
        using var db = new TestDb();
        var user = db.SeedUser();
        var series = db.SeedSeries("One");
        using (var seed = db.NewContext())
        {
            seed.AppConfig.Add(new AppConfigEntry { Key = SettingKeys.KavitaUrl, Value = "http://kavita.test" });
            seed.AppConfig.Add(new AppConfigEntry { Key = SettingKeys.KavitaApiKey, Value = "key" });
            if (hold is not null)
            {
                seed.AppConfig.Add(new AppConfigEntry { Key = KavitaNumberHold.For(series).Key, Value = hold });
            }

            var chapter = new Chapter
            {
                SeriesId = series, Number = 3, Language = "en",
                ChapterFile = new ChapterFile { SeriesId = series, RelativePath = "One Ch.4.cbz" },
            };
            seed.Chapters.Add(chapter);
            seed.SaveChanges();
            if (hold is not (null or "old"))
            {
                seed.AppConfig.Add(KavitaNumberHold.OldReads(series, 3));
                seed.ChapterProgress.Add(new ChapterProgress
                {
                    UserId = user, SeriesId = series, ChapterId = chapter.Id, UnreadAt = DateTime.UtcNow,
                    StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                });
            }

            seed.ReadingStates.Add(new ReadingState
            {
                UserId = user, SeriesId = series, KavitaSeriesId = adoptedAs, Title = "One", MaxChapter = 2,
                LastProgressAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            seed.SaveChanges();
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => db.NewContext());
        services.AddSingleton<ReadingProgressGate>();
        services.AddScoped<ReadingProgressService>();
        services.AddSingleton<ExternalReadSyncService>();
        using var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var settings = new SettingsService(scopes);
        var kavitaHttp = new FakeHttpMessageHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return Task.FromResult(JsonResponse(path.Contains("Plugin/authenticate") ? """{"token":"jwt"}"""
                : path.Contains("all-v2") ? request.RequestUri.Query.Contains("PageNumber=1")
                    ? """[{"id":1,"name":"One","libraryId":1,"pages":10,"pagesRead":10}]"""
                    : "[]"
                : path.Contains("Series/volumes")
                    ? """[{"number":1,"maxNumber":1,"pages":10,"pagesRead":10,"chapters":[{"number":"3","maxNumber":"3","pages":10,"pagesRead":10,"isSpecial":false}]}]"""
                    : "{}"));
        });
        var noopHttp = new FakeHttpClientFactory(new HttpClient(new FakeHttpMessageHandler(
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))));
        var appSettings = new FakeAppSettings();
        var tokens = new FakeScrobbleTokenStore();
        var options = new ScrobbleTrackerOptions();
        var userSettings = new FakeUserSettingsStore(db);
        var service = new ScrobbleService(
            scopes, settings, userSettings, new KavitaUserResolver(scopes, settings),
            new Maki.Core.Kavita.KavitaClient(new HandlerClientFactory(kavitaHttp)),
            new VolumeBoundaryService(scopes),
            new AniListTracker(noopHttp, appSettings, tokens, options, NullLogger<AniListTracker>.Instance),
            new MalTracker(noopHttp, appSettings, tokens, options, NullLogger<MalTracker>.Instance),
            new MangaBakaTracker(noopHttp, userSettings, tokens, options, NullLogger<MangaBakaTracker>.Instance),
            new KitsuTracker(noopHttp, appSettings, userSettings, tokens, options, NullLogger<KitsuTracker>.Instance),
            new MangaUpdatesTracker(noopHttp, userSettings, tokens, options, NullLogger<MangaUpdatesTracker>.Instance),
            NullLogger<ScrobbleService>.Instance);

        await service.SyncAsync();

        using var after = db.NewContext();
        var state = after.ReadingStates.IgnoreQueryFilters().Single();
        Assert.Equal(hold is not null ? (0, 2d, adoptedAs) : (1, 3d, adoptedAs),
            (after.ChapterProgress.IgnoreQueryFilters().Count(p => p.Completed), state.MaxChapter, state.KavitaSeriesId));
    }

    private sealed class FakeHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct) => respond(request, ct);
    }

    private sealed class HandlerClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FakeHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class FakeScrobbleTokenStore : IScrobbleTokenStore
    {
        public Task<ScrobbleToken?> GetAsync(int userId, string service, CancellationToken ct = default) =>
            Task.FromResult<ScrobbleToken?>(null);

        public Task SaveAsync(ScrobbleToken token, CancellationToken ct = default) => Task.CompletedTask;

        public Task DeleteAsync(int userId, string service, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeAppSettings : IAppSettings
    {
        public Task<string?> GetAsync(string key, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public Task SetAsync(string key, string? value, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>
    /// Covers #102: <c>MatchByTitleAsync</c> used to search the alternate title only when the primary
    /// search returned zero candidates - a primary search that came back with unrelated results never
    /// got a second chance, even though the alt title's own search would have found a confident match.
    /// The fix also tries the alt title when no primary candidate passes <c>BestCandidate</c>, and
    /// scores the combined set.
    /// </summary>
    [Fact]
    public async Task MatchByTitleAsync_TriesAltTitle_WhenPrimaryCandidatesAllFailBestCandidate()
    {
        using var db = new TestDb();
        var user = db.SeedUser("reader", MakiPermission.None);

        var tracker = new ConfigurableScrobbleTracker
        {
            ResultsByQuery = new Dictionary<string, IReadOnlyList<ScrobbleCandidate>>
            {
                // Primary title returns candidates, but nothing close enough to auto-accept.
                ["Frieren: Beyond Journey's End"] =
                    [new ScrobbleCandidate("1", "Some Unrelated Manga", [], "")],
                // The alt (native/original) title finds the real series.
                ["Sousou no Frieren"] =
                    [new ScrobbleCandidate("9", "Sousou no Frieren", [], "")],
            },
        };

        var service = BuildService(db, new FakeUserSettingsStore(db));

        var remoteId = await service.MatchByTitleAsync(
            user, kavitaSeriesId: 1, "Frieren: Beyond Journey's End", "Sousou no Frieren", tracker,
            CancellationToken.None);

        Assert.Equal("9", remoteId);
    }

    private sealed class ConfigurableScrobbleTracker : IScrobbleTracker
    {
        public required Dictionary<string, IReadOnlyList<ScrobbleCandidate>> ResultsByQuery { get; init; }

        public string Name => "anilist";
        public string Label => "AniList";
        public bool UsesOAuth => true;

        public Task<bool> ConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default) => Task.FromResult(true);
        public Task<string?> UsernameAsync(int userId, CancellationToken ct = default) =>
            Task.FromResult<string?>("fake");

        public Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default) =>
            Task.FromResult(new RemoteEntry());

        public Task UpdateAsync(
            int userId, string remoteId, int chapter, int volume, ScrobbleStatus status,
            CancellationToken ct = default, bool keepStatus = false) => Task.CompletedTask;

        public Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(
            int userId, string title, CancellationToken ct = default) =>
            Task.FromResult(ResultsByQuery.GetValueOrDefault(title, []));

        public string EntryUrl(string remoteId) => $"https://example.test/{remoteId}";
    }

    private sealed class FakeScrobbleTracker : IScrobbleTracker
    {
        public List<(string RemoteId, int Chapter, int Volume, ScrobbleStatus Status)> Pushes { get; } = [];
        public List<bool> KeptStatus { get; } = [];
        public RemoteEntry Entry { get; init; } = new();
        public string TrackerName { get; init; } = "mangabaka";
        public Exception? Throw { get; init; }
        public int Reads { get; private set; }

        public string Name => TrackerName;
        public string Label => "MangaBaka";
        public bool UsesOAuth => false;

        public Task<bool> ConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default) => Task.FromResult(true);
        public Task<string?> UsernameAsync(int userId, CancellationToken ct = default) =>
            Task.FromResult<string?>("fake");

        public Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default)
        {
            Reads++;
            return Throw is null ? Task.FromResult(Entry) : Task.FromException<RemoteEntry>(Throw);
        }

        public Task UpdateAsync(
            int userId, string remoteId, int chapter, int volume, ScrobbleStatus status,
            CancellationToken ct = default, bool keepStatus = false)
        {
            Pushes.Add((remoteId, chapter, volume, status));
            KeptStatus.Add(keepStatus);
            return Task.CompletedTask;
        }

        public Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(
            int userId, string title, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ScrobbleCandidate>>([]);

        public string EntryUrl(string remoteId) => $"https://example.test/{remoteId}";
    }

    private sealed class FakeBatchTracker : IBatchScrobbleTracker
    {
        public List<List<ScrobbleWrite>> Batches { get; } = [];
        public List<string> Singles { get; } = [];
        public string? FailFor { get; init; }
        public int Limit { get; init; } = 25;

        public string Name => "mangaupdates";
        public string Label => "MangaUpdates";
        public bool UsesOAuth => false;
        public int MaxBatch => Limit;
        public bool BackOff { get; init; }

        public Task<bool> ConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default) => Task.FromResult(true);
        public Task<string?> UsernameAsync(int userId, CancellationToken ct = default) =>
            Task.FromResult<string?>("fake");

        public Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default) =>
            Task.FromResult(new RemoteEntry());

        public Task UpdateAsync(
            int userId, string remoteId, int chapter, int volume, ScrobbleStatus status,
            CancellationToken ct = default, bool keepStatus = false)
        {
            Singles.Add(remoteId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<Exception?>> UpdateManyAsync(
            int userId, IReadOnlyList<ScrobbleWrite> writes, CancellationToken ct = default)
        {
            Batches.Add([.. writes]);
            return Task.FromResult<IReadOnlyList<Exception?>>(
                [.. writes.Select(w => w.RemoteId == FailFor ? (BackOff ? new TrackerBackOffException("backed off", DateTimeOffset.UtcNow.AddMinutes(30)) : new TrackerException("refused")) : (Exception?)null)]);
        }

        public Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(
            int userId, string title, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ScrobbleCandidate>>([]);

        public string EntryUrl(string remoteId) => $"https://example.test/{remoteId}";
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
}
