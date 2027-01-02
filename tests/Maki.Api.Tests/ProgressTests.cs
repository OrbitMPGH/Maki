using Maki.Api.Dtos;
using Maki.Data.Identity;
using Maki.Api.Services;
using Maki.Api.Controllers;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Progress;
using Maki.Data;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// The metrics recompute and the achievement evaluator.
/// <para>
/// Progression uses only visible activity. The evaluator can run on a chapter completion or page
/// load. Unlocks remain recorded even if a metric later decreases.
/// </para>
/// </summary>
public sealed class ProgressTests : IDisposable
{
    private const int UserId = 1;
    private static readonly DateTime Now = new(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    private sealed class StoppedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private readonly TestDb _db = new();
    private readonly StoppedClock _clock = new(Now);
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public ProgressTests() => _db.SeedUser();

    public void Dispose()
    {
        _cache.Dispose();
        _db.Dispose();
    }

    private UserMetricsService Metrics(MakiDbContext? db = null) =>
        new(db ?? _db.NewContext(), new TestUserSettingsStore(_db), _cache, _clock);

    private readonly RecordingInbox _inbox = new();

    private AchievementService Achievements(MakiDbContext db) =>
        new(db, Metrics(db), new TestUserSettingsStore(_db), _inbox, _clock,
            NullLogger<AchievementService>.Instance);

    /// <summary>Reads and writes the real UserSettings rows, so the master switch is exercised for real.</summary>
    private sealed class TestUserSettingsStore(TestDb db) : IUserSettingsStore
    {
        public Task<string?> GetAsync(int userId, string key, CancellationToken ct = default)
        {
            using var context = db.NewContext();
            return Task.FromResult(context.UserSettings
                .Where(s => s.UserId == userId && s.Key == key)
                .Select(s => s.Value)
                .FirstOrDefault());
        }

        /// <summary>
        /// Upserts, like the real store: the key is (UserId, Key), so a plain Add throws on the
        /// second write of the same setting. Anything that writes a key more than once — the
        /// last-notified level, which moves every time somebody levels up — needs that.
        /// </summary>
        public Task SetAsync(int userId, string key, string? value, CancellationToken ct = default)
        {
            db.SetUserConfig(userId, (key, value ?? string.Empty));
            return Task.CompletedTask;
        }
    }

    private void SeedRead(int? seriesId, int chapters, DateTime at, int userId = UserId)
    {
        using var db = _db.NewContext();
        db.StatsEvents.Add(new StatsEvent
        {
            Type = StatsEventType.ChaptersRead,
            UserId = userId,
            SeriesId = seriesId,
            SeriesTitle = "Seeded",
            Timestamp = at,
            Value = chapters
        });
        db.SaveChanges();
    }

    private void SeedReadingTime(int? seriesId, int seconds, DateTime at, int userId = UserId)
    {
        using var db = _db.NewContext();
        db.StatsEvents.Add(new StatsEvent
        {
            Type = StatsEventType.ReadingTime,
            UserId = userId,
            SeriesId = seriesId,
            SeriesTitle = "Seeded",
            Timestamp = at,
            Value = seconds
        });
        db.SaveChanges();
    }

    // ---- The central guarantee -------------------------------------------------------------

    [Fact]
    public async Task FullyIncognitoReadingCountsTowardProgressionAfterItBecomesVisible()
    {
        var incognito = _db.SeedSeries("Hidden", configure: s => s.Incognito = IncognitoMode.Full);
        SeedRead(incognito, 500, Now);

        var hidden = await Metrics().GetAsync(UserId);
        Assert.Equal(0, hidden.ChaptersRead);
        Assert.Equal(0, hidden.DaysRead);

        using (var db = _db.NewContext())
        {
            db.Series.Single(s => s.Id == incognito).Incognito = IncognitoMode.Off;
            await db.SaveChangesAsync();
        }
        StatsEventService.InvalidateVisibility();

        var visible = await Metrics().GetAsync(UserId);
        Assert.Equal(500, visible.ChaptersRead);
        Assert.Equal(1, visible.DaysRead);
    }

    private void SeedChapters(int seriesId, int onDisk, int removedRead, int removedUnread = 0)
    {
        using var db = _db.NewContext();
        var n = 0;
        var files = new List<ChapterFile>(onDisk);
        for (var i = 0; i < onDisk; i++)
        {
            files.Add(new ChapterFile { SeriesId = seriesId, RelativePath = $"{seriesId}-{++n}.cbz", DateAdded = Now });
        }

        if (files.Count > 0)
        {
            db.ChapterFiles.AddRange(files);
        }

        var removedChapters = new List<Chapter>(removedRead + removedUnread);
        for (var i = 0; i < removedRead + removedUnread; i++)
        {
            removedChapters.Add(new Chapter { SeriesId = seriesId, Number = ++n, FileRemovedAt = Now });
        }

        if (removedChapters.Count > 0)
        {
            db.Chapters.AddRange(removedChapters);
        }

        db.SaveChanges();

        for (var i = 0; i < files.Count; i++)
        {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = i + 1, ChapterFileId = files[i].Id });
        }

        for (var i = 0; i < removedRead; i++)
        {
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = UserId, SeriesId = seriesId, ChapterId = removedChapters[i].Id,
                PageCount = 20, Completed = true, StartedAt = Now, UpdatedAt = Now
            });
        }

        db.SaveChanges();
    }

    private void ReadOnDisk(int seriesId)
    {
        using var db = _db.NewContext();
        foreach (var chapter in db.Chapters.Where(c => c.SeriesId == seriesId && c.ChapterFileId != null).ToList())
        {
            db.ChapterProgress.Add(new ChapterProgress
            {
                UserId = UserId, SeriesId = seriesId, ChapterId = chapter.Id,
                PageCount = 20, Completed = true, StartedAt = Now, UpdatedAt = Now
            });
        }

        db.SaveChanges();
    }

    [Fact]
    public async Task ReadChaptersWhoseFilesWereRemovedDoNotMakeAHalfReadSeriesFullyRead()
    {
        var series = _db.SeedSeries("Cleaned");
        SeedChapters(series, onDisk: 50, removedRead: 50);

        var metrics = await Metrics().GetAsync(UserId);

        Assert.Equal(0, metrics.SeriesFullyRead);
    }

    [Fact]
    public async Task ASeriesIsFullyReadOnceEveryRemainingChapterIsReadToo()
    {
        var series = _db.SeedSeries("Done");
        SeedChapters(series, onDisk: 3, removedRead: 5);
        ReadOnDisk(series);

        var metrics = await Metrics().GetAsync(UserId);

        Assert.Equal(1, metrics.SeriesFullyRead);
    }

    [Fact]
    public async Task AChapterNeverDownloadedStaysOutOfTheFullyReadCount()
    {
        var series = _db.SeedSeries("Partly wanted");
        SeedChapters(series, onDisk: 2, removedRead: 0);
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter { SeriesId = series, Number = 3, Wanted = true });
            db.SaveChanges();
        }

        ReadOnDisk(series);

        var metrics = await Metrics().GetAsync(UserId);

        Assert.Equal(1, metrics.SeriesFullyRead);
    }

    // ---- Evaluation -----------------------------------------------------------------------

    [Fact]
    public async Task EvaluatingTwiceUnlocksOnce()
    {
        SeedRead(null, 12, Now);

        using var db = _db.NewContext();
        var service = Achievements(db);

        var first = await service.EvaluateAsync(UserId);
        Assert.Contains(first, a => a.Key == "reader" && a.Tier == 1);
        Assert.Contains(first, a => a.Key == "first-page");

        var second = await service.EvaluateAsync(UserId);
        Assert.Empty(second);

        Assert.Equal(
            first.Count,
            _db.NewContext().UserAchievements.Count(a => a.UserId == UserId));
    }

    // ---- Notifications --------------------------------------------------------------------

    [Fact]
    public async Task TheFirstEvaluationSeedsTheLevelSilently()
    {
        // Otherwise shipping the feature hands every existing account a level-up for a level they
        // reached months ago.
        SeedRead(null, 500, Now);

        using var db = _db.NewContext();
        await Achievements(db).EvaluateAsync(UserId);

        Assert.DoesNotContain(_inbox.Raised, r => r.Type == InboxEventType.LevelUp);
        Assert.True(int.TryParse(await new TestUserSettingsStore(_db).GetAsync(
            UserId, SettingKeys.ProgressLastNotifiedLevel), out _));
    }

    [Fact]
    public async Task ClimbingALevelAnnouncesItExactlyOnce()
    {
        SeedRead(null, 12, Now);
        using (var seed = _db.NewContext())
        {
            await Achievements(seed).EvaluateAsync(UserId);
        }

        _inbox.Raised.Clear();
        SeedRead(null, 500, Now);
        _cache.Remove($"metrics:{UserId}");

        using (var db = _db.NewContext())
        {
            await Achievements(db).EvaluateAsync(UserId);
        }

        var levelUp = Assert.Single(_inbox.Raised, r => r.Type == InboxEventType.LevelUp);
        Assert.Equal(InboxAudienceKind.User, levelUp.Audience.Kind);
        Assert.Equal(UserId, levelUp.Audience.UserId);

        // Re-evaluating changes nothing, so a page load does not re-announce it.
        _inbox.Raised.Clear();
        using (var again = _db.NewContext())
        {
            await Achievements(again).EvaluateAsync(UserId);
        }

        Assert.DoesNotContain(_inbox.Raised, r => r.Type == InboxEventType.LevelUp);
    }

    /// <summary>Runs the first evaluation with nothing read, so the next one is an ordinary one.</summary>
    private async Task SeedBaselineAsync()
    {
        using var db = _db.NewContext();
        await Achievements(db).EvaluateAsync(UserId);
        _inbox.Raised.Clear();
        _cache.Remove($"metrics:{UserId}");
    }

    [Fact]
    public async Task UnlocksAreAnnouncedOncePerAchievementNotOncePerTier()
    {
        // The evaluator awards every rung up to the one earned; three rows saying Bronze, Silver,
        // Gold of the same badge is a worse record of the same fact.
        await SeedBaselineAsync();
        SeedRead(null, 3000, Now);

        using var db = _db.NewContext();
        await Achievements(db).EvaluateAsync(UserId);

        var unlocks = _inbox.Raised.Where(r => r.Type == InboxEventType.AchievementUnlocked).ToList();

        Assert.NotEmpty(unlocks);
        // One notification per achievement, identified by which achievement it names rather than by
        // its wording: the sentence is assembled in the reader's language at read time now.
        var named = unlocks.Select(u => u.Message.Params?["achievement"]).ToList();
        Assert.Equal(unlocks.Count, named.Distinct().Count());
        Assert.Contains("reader", named);
    }

    [Fact]
    public async Task TheFirstEvaluationAwardsSilently()
    {
        // Somebody with years of history would otherwise get a notification for every badge at once.
        SeedRead(null, 3000, Now);

        using var db = _db.NewContext();
        var unlocked = await Achievements(db).EvaluateAsync(UserId);

        Assert.NotEmpty(unlocked);
        Assert.NotEmpty(_db.NewContext().UserAchievements.Where(a => a.UserId == UserId));
        Assert.Empty(_inbox.Raised);
    }

    [Fact]
    public async Task SwitchingProgressBackOnAwardsTheBacklogSilentlyThenAnnouncesAsBefore()
    {
        await SeedBaselineAsync();
        var store = new TestUserSettingsStore(_db);
        await store.SetAsync(UserId, SettingKeys.UserGamification,
            ProgressSpec.Serialize(new ProgressSpec(Enabled: false)));

        SeedRead(null, 3000, Now);
        using (var off = _db.NewContext())
        {
            await Achievements(off).EvaluateAsync(UserId);
        }

        await store.SetAsync(UserId, SettingKeys.UserGamification, ProgressSpec.Serialize(new ProgressSpec()));
        using (var reset = _db.NewContext())
        {
            await Achievements(reset).ResetNotificationBaselineAsync(UserId);
        }

        using (var back = _db.NewContext())
        {
            Assert.NotEmpty(await Achievements(back).EvaluateAsync(UserId));
        }

        Assert.Empty(_inbox.Raised);

        SeedReadingTime(null, 400 * 3600, Now);
        _cache.Remove($"metrics:{UserId}");
        using (var later = _db.NewContext())
        {
            Assert.NotEmpty(await Achievements(later).EvaluateAsync(UserId));
        }

        Assert.Contains(_inbox.Raised, r => r.Type == InboxEventType.AchievementUnlocked);
    }

    [Fact]
    public async Task EveryTierBelowTheOneEarnedIsRecorded()
    {
        // Somebody who first switches this on years in has genuinely passed the lower rungs, and a
        // grid showing Diamond with Bronze still locked would be nonsense.
        var thresholds = AchievementCatalog.Find("reader")!.Tiers;
        SeedRead(null, (int)thresholds[^2], Now);

        using var db = _db.NewContext();
        await Achievements(db).EvaluateAsync(UserId);

        var tiers = _db.NewContext().UserAchievements
            .Where(a => a.UserId == UserId && a.Key == "reader")
            .Select(a => a.Tier)
            .OrderBy(t => t)
            .ToList();

        Assert.Equal(Enumerable.Range(1, thresholds.Count - 1), tiers);
    }

    [Fact]
    public async Task AnUnlockSurvivesTheMetricFallingBackBelowIt()
    {
        SeedRead(null, (int)AchievementCatalog.Find("reader")!.Tiers[1], Now);
        using (var db = _db.NewContext())
        {
            await Achievements(db).EvaluateAsync(UserId);
        }

        Assert.Equal(2, _db.NewContext().UserAchievements.Count(a => a.Key == "reader"));

        // The log is append-only in production; deleting here stands in for a series being removed
        // and taking its events' series link with it.
        using (var db = _db.NewContext())
        {
            db.StatsEvents.RemoveRange(db.StatsEvents);
            db.SaveChanges();
        }

        _cache.Remove($"metrics:{UserId}");
        using (var db = _db.NewContext())
        {
            Assert.Empty(await Achievements(db).EvaluateAsync(UserId));
        }

        Assert.Equal(2, _db.NewContext().UserAchievements.Count(a => a.Key == "reader"));
    }

    [Fact]
    public async Task NothingIsWrittenWhileTheFeatureIsOff()
    {
        await new TestUserSettingsStore(_db).SetAsync(
            UserId, SettingKeys.UserGamification,
            ProgressSpec.Serialize(new ProgressSpec(Enabled: false)));

        SeedRead(null, 500, Now);

        using var db = _db.NewContext();
        Assert.Empty(await Achievements(db).EvaluateAsync(UserId));
        Assert.Empty(_db.NewContext().UserAchievements.ToList());
    }

    // ---- Per-user isolation ----------------------------------------------------------------

    [Fact]
    public async Task OneUsersReadingNeverMovesAnothersLevel()
    {
        var other = _db.SeedUser("second");
        SeedRead(null, 5000, Now, userId: other);

        var mine = await Metrics().GetAsync(UserId);
        var theirs = await Metrics().GetAsync(other);

        Assert.Equal(0, mine.ChaptersRead);
        Assert.Equal(5000, theirs.ChaptersRead);
    }

    [Fact]
    public async Task LibraryCountersAreSharedRatherThanAttributedToWhoeverIsSignedIn()
    {
        // ChapterDownloaded carries a null UserId by design: it describes the instance. Both users
        // must see the same figure, and neither must see it as their own reading.
        var other = _db.SeedUser("second");
        using (var db = _db.NewContext())
        {
            db.StatsEvents.Add(new StatsEvent
            {
                Type = StatsEventType.ChapterDownloaded,
                UserId = null,
                SeriesTitle = "Seeded",
                Timestamp = Now,
                Value = 250
            });
            db.SaveChanges();
        }

        var mine = await Metrics().GetAsync(UserId);
        var theirs = await Metrics().GetAsync(other);

        Assert.Equal(250, mine.ChaptersDownloaded);
        Assert.Equal(250, theirs.ChaptersDownloaded);
        Assert.Equal(0, mine.ChaptersRead);
    }

    // ---- Days, streaks and goals -----------------------------------------------------------

    [Fact]
    public async Task DaysAreBucketedInTheUsersOwnTimeZone()
    {
        // 23:30 UTC on the 14th is already the 15th in Tokyo. Bucketing in UTC would put these two
        // reads on different days and break a streak that never lapsed.
        await new TestUserSettingsStore(_db).SetAsync(UserId, SettingKeys.UserTimeZone, "Asia/Tokyo");

        SeedRead(null, 1, new DateTime(2026, 6, 14, 23, 30, 0, DateTimeKind.Utc));
        SeedRead(null, 1, new DateTime(2026, 6, 15, 1, 0, 0, DateTimeKind.Utc));

        var metrics = await Metrics().GetAsync(UserId);
        Assert.Equal(1, metrics.DaysRead);
    }

    [Fact]
    public async Task SeedingAZoneIsVisibleToTheNextMetricsReadWithoutWaitingOutTheCache()
    {
        // 02:00 local in Tokyo is 17:00 UTC the day before: only a snapshot computed with the zone
        // sees an after-midnight read.
        SeedRead(null, 1, new DateTime(2026, 6, 14, 17, 0, 0, DateTimeKind.Utc));

        var before = await Metrics().GetAsync(UserId);
        Assert.False(before.ReadAfterMidnight);

        await UserTimeZone.SeedAsync(new TestUserSettingsStore(_db), UserId, "Asia/Tokyo");

        var after = await Metrics().GetAsync(UserId);
        Assert.True(after.ReadAfterMidnight);
    }

    [Fact]
    public async Task SeedingNeverOverwritesAStoredZone()
    {
        var store = new TestUserSettingsStore(_db);
        await store.SetAsync(UserId, SettingKeys.UserTimeZone, "Asia/Tokyo");

        await UserTimeZone.SeedAsync(store, UserId, "Europe/Paris");

        Assert.Equal("Asia/Tokyo", await store.GetAsync(UserId, SettingKeys.UserTimeZone));
    }

    [Fact]
    public async Task AnUnknownTimeZoneFallsBackToUtcRatherThanThrowing()
    {
        await new TestUserSettingsStore(_db).SetAsync(
            UserId, SettingKeys.UserTimeZone, "Middle/Earth");

        var tz = await Metrics().TimeZoneForAsync(UserId);
        Assert.Equal(TimeZoneInfo.Utc, tz);
    }

    [Theory]
    // Ending yesterday still counts as current: the day is not over for the reader.
    [InlineData(new[] { -3, -2, -1 }, 3, 3)]
    // A two-day hole is a break, not a grace day.
    [InlineData(new[] { -10, -9, -3, -2, -1 }, 3, 3)]
    // One missed day is forgiven, and the skipped day counts toward the run.
    [InlineData(new[] { -4, -3, -1, 0 }, 5, 5)]
    // Ended a week ago: longest survives, current is zero.
    [InlineData(new[] { -9, -8, -7 }, 0, 3)]
    // Skipped yesterday: reading today would still be forgiven, so the run is not shown as lost.
    [InlineData(new[] { -4, -3, -2 }, 3, 3)]
    // The week's grace is already spent, so a second hole cannot be forgiven.
    [InlineData(new[] { -5, -3, -2 }, 0, 4)]
    public void StreaksForgiveOneDayAWeekAndNeverPunishToday(int[] offsets, long current, long longest)
    {
        var today = new DateOnly(2026, 6, 15);
        var dates = offsets.Select(o => today.AddDays(o)).ToList();

        var (actualCurrent, actualLongest) = UserMetricsService.Streaks(dates, today);

        Assert.Equal(current, actualCurrent);
        Assert.Equal(longest, actualLongest);
    }

    [Fact]
    public void NoReadingIsNoStreak()
    {
        Assert.Equal((0, 0), UserMetricsService.Streaks([], new DateOnly(2026, 6, 15)));
    }

    [Theory]
    [InlineData(GoalPeriod.Day, 2026, 6, 15)]
    // 15 June 2026 is a Monday, so the week starts on it rather than on the Sunday before.
    [InlineData(GoalPeriod.Week, 2026, 6, 15)]
    [InlineData(GoalPeriod.Month, 2026, 6, 1)]
    [InlineData(GoalPeriod.Year, 2026, 1, 1)]
    public void GoalPeriodsStartWhereTheUsersCalendarSaysTheyDo(
        GoalPeriod period, int year, int month, int day)
    {
        var start = UserMetricsService.PeriodStart(new DateOnly(2026, 6, 15), period);
        Assert.Equal(new DateOnly(year, month, day), start);
    }

    [Fact]
    public void WeeksStartOnMondayEvenWhenTodayIsSunday()
    {
        // 21 June 2026 is a Sunday. A naive DayOfWeek subtraction would start the week on it.
        var start = UserMetricsService.PeriodStart(new DateOnly(2026, 6, 21), GoalPeriod.Week);
        Assert.Equal(new DateOnly(2026, 6, 15), start);
    }

    [Fact]
    public async Task ReadingTimeCountsTowardTheDayItWasSpentOn()
    {
        SeedReadingTime(null, 4 * 3600, Now);

        var metrics = await Metrics().GetAsync(UserId);

        Assert.Equal(4 * 3600, metrics.ReadingSeconds);
        Assert.Equal(4 * 3600, metrics.BestDaySeconds);
        Assert.Equal(1, metrics.DaysRead);
    }

    [Fact]
    public async Task PickingASeriesBackUpAfterThreeMonthsIsNoticed()
    {
        var seriesId = _db.SeedSeries();
        SeedRead(seriesId, 1, Now.AddDays(-200));
        SeedRead(seriesId, 1, Now.AddDays(-95));

        var metrics = await Metrics().GetAsync(UserId);
        Assert.True(metrics.ResumedAbandonedSeries);
    }

    [Fact]
    public async Task ReadingSteadilyIsNotAComeback()
    {
        var seriesId = _db.SeedSeries();
        SeedRead(seriesId, 1, Now.AddDays(-30));
        SeedRead(seriesId, 1, Now.AddDays(-20));

        var metrics = await Metrics().GetAsync(UserId);
        Assert.False(metrics.ResumedAbandonedSeries);
    }

    [Fact]
    public async Task GenresAndTypesComeFromTheSeriesActuallyRead()
    {
        var read = _db.SeedSeries("Read", configure: s =>
        {
            s.Genres = ["Action", "Drama"];
            s.Type = SeriesTypes.Manhwa;
        });
        _db.SeedSeries("Unread", configure: s =>
        {
            s.Genres = ["Comedy"];
            s.Type = SeriesTypes.Manga;
        });

        SeedRead(read, 3, Now);

        var metrics = await Metrics().GetAsync(UserId);

        Assert.Equal(2, metrics.DistinctGenres);
        Assert.Equal([SeriesTypes.Manhwa], metrics.TypesRead);
    }

    // ---- Wave 3 edges --------------------------------------------------------------------

    private sealed class SlowStore(string lastLevel) : IUserSettingsStore
    {
        private readonly Dictionary<string, string> _values = new()
        {
            [SettingKeys.ProgressLastNotifiedLevel] = lastLevel
        };

        public async Task<string?> GetAsync(int userId, string key, CancellationToken ct = default)
        {
            string? value;
            lock (_values)
            {
                value = _values.GetValueOrDefault(key);
            }

            // Long enough that an unserialised second evaluation reads the same stale level.
            await Task.Delay(150, ct);
            return value;
        }

        public Task SetAsync(int userId, string key, string? value, CancellationToken ct = default)
        {
            lock (_values)
            {
                _values[key] = value ?? string.Empty;
            }

            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task TwoRacingEvaluationsAnnounceALevelOnce()
    {
        var store = new SlowStore("1");
        using var db = _db.NewContext();
        var service = new AchievementService(db, Metrics(db), store, _inbox, _clock,
            NullLogger<AchievementService>.Instance);
        var snapshot = new UserMetrics { ChaptersRead = 5000 };

        await Task.WhenAll(
            service.NotifyLevelAsync(UserId, snapshot, [], default),
            service.NotifyLevelAsync(UserId, snapshot, [], default));

        Assert.Single(_inbox.Raised, r => r.Type == InboxEventType.LevelUp);
    }

    [Fact]
    public void HiddenAchievementsJoinTheBadgeTotalOnlyOnceEarned()
    {
        var hidden = AchievementCatalog.All.Where(a => a.Hidden).ToList();
        Assert.NotEmpty(hidden);
        var visibleTiers = AchievementCatalog.All.Where(a => !a.Hidden).Sum(a => a.Tiers.Count);

        var (noneEarned, noneTotal) = ProgressController.BadgeCounts([]);
        Assert.Equal(0, noneEarned);
        Assert.Equal(visibleTiers, noneTotal);

        var secret = hidden[0];
        var (earned, total) = ProgressController.BadgeCounts(
            [new UserAchievement { UserId = UserId, Key = secret.Key, Tier = 1, UnlockedAt = Now }]);
        Assert.Equal(1, earned);
        Assert.Equal(visibleTiers + secret.Tiers.Count, total);
    }

    private ProgressController Controller(MakiDbContext db, int userId = UserId)
    {
        var currentUser = new TestCurrentUser(userId);
        return new ProgressController(new TestLocalizer(), db, Metrics(db), Achievements(db),
            new UserSettingsService(db, currentUser), new TestUserSettingsStore(_db), currentUser,
            new UserViewResolver(currentUser), _clock);
    }

    [Fact]
    public async Task TheLeaderboardLeavesOutTheStreakOfSomebodyWhoHidStreaks()
    {
        var other = _db.SeedUser("second");
        _db.SetUserConfig(UserId, (SettingKeys.UserGamification,
            ProgressSpec.Serialize(new ProgressSpec(ShowStreaks: false, ShowOnLeaderboard: true))));
        _db.SetUserConfig(other, (SettingKeys.UserGamification,
            ProgressSpec.Serialize(new ProgressSpec(ShowOnLeaderboard: true))));
        SeedRead(null, 5, Now, UserId);
        SeedRead(null, 5, Now, other);

        using var db = _db.NewContext(other);
        var result = await Controller(db, other).Leaderboard(default);

        var rows = Assert.IsAssignableFrom<IEnumerable<LeaderboardRowDto>>(
            Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result).Value).ToList();
        Assert.Null(rows.Single(r => r.UserId == UserId).CurrentStreak);
        Assert.NotNull(rows.Single(r => r.UserId == other).CurrentStreak);
    }

    [Fact]
    public async Task TurningProgressBackOnForgetsTheNotificationBaseline()
    {
        await SeedBaselineAsync();
        _db.SetUserConfig(UserId, (SettingKeys.UserGamification,
            ProgressSpec.Serialize(new ProgressSpec(Enabled: false))));

        using (var db = _db.NewContext(UserId))
        {
            await Controller(db).SaveSettings(new ProgressController.ProgressSettingsDto(true, true, false, ""), default);
        }

        // The real store deletes the row on null; this one writes it blank. Either reads back as unseeded.
        Assert.False(int.TryParse(await new TestUserSettingsStore(_db).GetAsync(
            UserId, SettingKeys.ProgressLastNotifiedLevel), out _));

        // Saving again while already on leaves it alone, or every settings change would silence the next unlock.
        await SeedBaselineAsync();
        using (var db = _db.NewContext(UserId))
        {
            await Controller(db).SaveSettings(new ProgressController.ProgressSettingsDto(true, false, false, ""), default);
        }

        Assert.True(int.TryParse(await new TestUserSettingsStore(_db).GetAsync(
            UserId, SettingKeys.ProgressLastNotifiedLevel), out _));
    }

    [Fact]
    public void TheGridKeepsAHeldTierWhenTheMetricFallsBack()
    {
        var librarian = AchievementCatalog.Find("librarian")!;
        var unlockedAt = Now.AddDays(-3);
        var held = new List<UserAchievement>
        {
            new() { UserId = UserId, Key = "librarian", Tier = 1, UnlockedAt = Now.AddDays(-9) },
            new() { UserId = UserId, Key = "librarian", Tier = 2, UnlockedAt = unlockedAt },
        };

        var (tier, at) = ProgressController.DisplayedTier(
            librarian, new UserMetrics { LibrarySeries = librarian.Tiers[0] - 1 }, held);

        Assert.Equal(2, tier);
        Assert.Equal(unlockedAt, at);
    }

    [Fact]
    public void EveryTierSaysWhenItWasReached()
    {
        var librarian = AchievementCatalog.Find("librarian")!;
        var held = new List<UserAchievement>
        {
            new() { UserId = UserId, Key = "librarian", Tier = 2, UnlockedAt = Now },
            new() { UserId = UserId, Key = "librarian", Tier = 1, UnlockedAt = Now.AddDays(-9) },
            new() { UserId = UserId, Key = "archivist", Tier = 3, UnlockedAt = Now.AddDays(-1) },
        };

        var days = ProgressController.ReachedAt(librarian, held);

        Assert.Equal(librarian.Tiers.Count, days.Count);
        Assert.Equal([Now.AddDays(-9), Now], days.Take(2));
        Assert.All(days.Skip(2), Assert.Null);
    }

    [Fact]
    public void TheGridShowsTheCurrentTierWhenItIsAheadOfWhatWasHeld()
    {
        var librarian = AchievementCatalog.Find("librarian")!;

        var (tier, at) = ProgressController.DisplayedTier(
            librarian, new UserMetrics { LibrarySeries = librarian.Tiers[1] }, []);

        Assert.Equal(2, tier);
        Assert.Null(at);
    }

    [Fact]
    public async Task ASeriesFinishedGoalSurvivesADstJumpOverMidnight()
    {
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById("America/Santiago");
        }
        catch (TimeZoneNotFoundException)
        {
            Assert.Fail("America/Santiago is not available on this host, so the DST case cannot be exercised");
            return;
        }

        // Chile springs forward at local midnight on the first Sunday of September.
        var transition = new DateTime(2026, 9, 6, 0, 0, 0, DateTimeKind.Unspecified);
        Assert.True(zone.IsInvalidTime(transition), "Local midnight on the Santiago transition day should not exist");

        _db.SetUserConfig(UserId, (SettingKeys.UserTimeZone, "America/Santiago"));
        var metrics = new UserMetricsService(_db.NewContext(), new TestUserSettingsStore(_db), _cache,
            new StoppedClock(new DateTimeOffset(2026, 9, 6, 15, 0, 0, TimeSpan.Zero)));

        var progress = await metrics.GoalProgressAsync(UserId, GoalPeriod.Day, GoalMetric.SeriesFinished);

        Assert.Equal(0, progress);
    }

    [Fact]
    public async Task Library_counters_leave_out_folders_the_user_cannot_open()
    {
        var restricted = _db.SeedUser("restricted", allRootFolders: false);
        var seen = _db.SeedSeries("Seen");
        var hidden = _db.SeedSeries("Hidden");
        using (var db = _db.NewContext())
        {
            var folderOf = db.Series.ToDictionary(s => s.Id, s => s.RootFolderId);
            db.UserRootFolders.Add(new UserRootFolder { UserId = restricted, RootFolderId = folderOf[seen] });
            StatsEvent Event(StatsEventType type, int value, int? series = null, string? key = null, string? payload = null) => new()
            {
                Type = type, SeriesId = series, SeriesKey = key, SeriesTitle = "t", Timestamp = Now, Value = value, PayloadJson = payload,
            };
            db.StatsEvents.AddRange(
                Event(StatsEventType.ChapterDownloaded, 5, seen),
                Event(StatsEventType.ChapterDownloaded, 70, hidden),
                Event(StatsEventType.ChapterDownloaded, 3, key: "gone-seen"),
                Event(StatsEventType.ChapterDownloaded, 90, key: "gone-hidden"),
                Event(StatsEventType.SeriesRemoved, 1, key: "gone-seen", payload: $$"""{"rootFolderId":{{folderOf[seen]}}}"""),
                Event(StatsEventType.SeriesRemoved, 1, key: "gone-hidden", payload: $$"""{"rootFolderId":{{folderOf[hidden]}}}"""));
            db.SaveChanges();
        }

        var limited = await Metrics().GetAsync(restricted);
        var full = await Metrics().GetAsync(UserId);

        Assert.Equal((1, 8), (limited.LibrarySeries, limited.ChaptersDownloaded));
        Assert.Equal((2, 168), (full.LibrarySeries, full.ChaptersDownloaded));
    }
}
