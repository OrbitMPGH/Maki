namespace Maki.Api.Tests;

public sealed class ActivityStatsTests : IDisposable
{
    private const int TestUser = 1;
    private static readonly DateOnly Y26Start = new(2026, 1, 1);
    private static readonly DateOnly Y26End = new(2026, 12, 31);
    private readonly TestDb _db = new();
    private readonly ReadingProgressGate _gate = new();
    private readonly TimeZoneStore _timeZones = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public void Dispose() => _db.Dispose();

    private sealed class TimeZoneStore : IUserSettingsStore
    {
        private readonly Dictionary<(int, string), string?> _values = [];
        public void Set(int userId, string key, string value) => _values[(userId, key)] = value;
        public Task<string?> GetAsync(int userId, string key, CancellationToken ct = default) => FromResult(_values.GetValueOrDefault((userId, key)));
        public Task SetAsync(int userId, string key, string? value, CancellationToken ct = default)
        {
            _values[(userId, key)] = value;
            return CompletedTask;
        }
    }

    private static DateTime Utc(int y, int m, int d, int h = 0, int min = 0) => new(y, m, d, h, min, 0, DateTimeKind.Utc);
    private ReadingProgressService Progress() => new(_db.NewContext(), _gate, NullLogger<ReadingProgressService>.Instance);
    private Task<ReadingProgressService.Marks> TrackK(int kid, double ch, double vol = 0, int? sid = null, string title = "Ippo") => Progress().TrackKavitaAsync(TestUser, kid, title, sid, ch, vol, default);
    private Task<ReadingProgressService.Marks> TrackN(int sid, double ch, double vol = 0, string title = "S") => Progress().TrackNativeAsync(TestUser, sid, title, ch, vol, default);
    private List<StatsEvent> Events() => _db.Query(db => db.StatsEvents.OrderBy(e => e.Id).ToList());
    private ReadingState State() => _db.Query(db => Single(db.ReadingStates.ToList()));

    private ActivityStatsService Activity(bool kavita = false, int caller = TestUser, bool allRootFolders = true)
    {
        var settings = new FakeAppSettings();
        if (kavita) settings.Set(SettingKeys.KavitaUrl, "http://kavita").Set(SettingKeys.KavitaApiKey, "k");
        var rootIds = allRootFolders ? new HashSet<int>() : _db.Query(db => db.UserRootFolders.Where(g => g.UserId == caller).Select(g => g.RootFolderId).ToHashSet());
        return new ActivityStatsService(_db.NewContext(caller, allRootFolders), settings, _timeZones, new TestCurrentUser(caller, allRootFolders: allRootFolders, rootFolderIds: rootIds), _cache);
    }

    private Task<ActivityStatsDto> Stats(int user = TestUser, DateOnly? from = null, DateOnly? to = null, int offset = 0, bool kavita = false, int? caller = null, bool allRootFolders = true) =>
        Activity(kavita, caller ?? user, allRootFolders).StatsAsync(user, from ?? Y26Start, to ?? Y26End, offset, default);

    private Task<List<int>> Years(int user = TestUser, int offset = 0, int? caller = null, bool allRootFolders = true) =>
        Activity(false, caller ?? user, allRootFolders).YearsAsync(user, offset, default);

    private int SeedCompleted(string title, params decimal[] nums)
    {
        var id = _db.SeedSeries(title, configure: s => s.Status = SeriesStatus.Completed);
        _db.Do(db => db.Chapters.AddRange(nums.Select(n => new Chapter { SeriesId = id, Number = n, Language = "en" })));
        return id;
    }

    private void AddEvent(StatsEventType type, DateTime utc, int value = 1, int? seriesId = null, string title = "S", string? payload = null, int? userId = null) =>
        _db.Do(db => db.StatsEvents.Add(new StatsEvent { Type = type, Timestamp = utc, UserId = userId, SeriesId = seriesId, SeriesTitle = title, Value = value, PayloadJson = payload }));

    private void SetStatus(int userId, int seriesId, ReadingStatus status, DateTime at) =>
        _db.Do(db => db.UserSeriesStates.Add(new UserSeriesState { UserId = userId, SeriesId = seriesId, Status = status, StatusChangedAt = at, UpdatedAt = at }));

    private int GrantFolder(int userId, int seriesId)
    {
        var rootId = _db.Query(db => db.Series.IgnoreQueryFilters().Where(s => s.Id == seriesId).Select(s => s.RootFolderId).Single());
        _db.Do(db => db.UserRootFolders.Add(new UserRootFolder { UserId = userId, RootFolderId = rootId }));
        return rootId;
    }

    private void AddProgress(int seriesId, int pageIndex, int pageCount, bool completed, DateTime at, bool watched = false, DateTime? startedAt = null, DateTime? unreadAt = null, int userId = TestUser, int readSeconds = 60, bool bulkMarked = false)
    {
        var ch = _db.SeedChapter(seriesId, _db.Query(db => db.Chapters.Count()) + 1);
        _db.Do(db => db.ChapterProgress.Add(new ChapterProgress
        {
            UserId = userId, SeriesId = seriesId, ChapterId = ch.Id, PageIndex = pageIndex, PageCount = pageCount,
            Completed = completed, Watched = watched, UnreadAt = unreadAt, ReadSeconds = readSeconds, BulkMarked = bulkMarked,
            StartedAt = startedAt ?? at, UpdatedAt = at,
        }));
    }

    [Fact]
    public async Task FirstEncounterIsSilentBaseline()
    {
        await TrackK(7, 240);
        Empty(Events());
        var state = State();
        Equal((240.0, false), (state.MaxChapter, state.Finished));
    }

    [Fact]
    public async Task ForwardDeltaEmitsChaptersRead()
    {
        await TrackK(7, 240);
        await TrackK(7, 245.5);
        var e = Single(Events());
        Equal((StatsEventType.ChaptersRead, 5, (int?)7), (e.Type, e.Value, e.KavitaSeriesId));
    }

    [Fact]
    public async Task BackwardsMovementIsIgnored()
    {
        await TrackK(7, 240);
        var marks = await TrackK(7, 100);
        Empty(Events());
        Equal((240.0, 240.0), (marks.MaxChapter, State().MaxChapter));
    }

    [Fact]
    public async Task VolumeOnlySeriesEmitsVolumesRead()
    {
        await TrackK(9, 0, 2, title: "Omnibus");
        await TrackK(9, 0, 4, title: "Omnibus");
        var e = Single(Events());
        Equal((StatsEventType.VolumesRead, 2), (e.Type, e.Value));
    }

    [Fact]
    public async Task FinishFiresOnceForCompletedSeries()
    {
        var id = SeedCompleted("Done Series", 11, 12);
        await TrackK(7, 10, 0, id, "Done Series");
        await TrackK(7, 12, 0, id, "Done Series");
        await TrackK(7, 12, 0, id, "Done Series");
        var events = Events();
        Single(events, e => e.Type == StatsEventType.SeriesFinished);
        Single(events, e => e.Type == StatsEventType.ChaptersRead && e.Value == 2);
    }

    [Fact]
    public async Task AlreadyFinishedAtBaselineStaysSilent()
    {
        var id = SeedCompleted("Old Finish", 5);
        await TrackK(7, 5, 0, id, "Old Finish");
        await TrackK(7, 5, 0, id, "Old Finish");
        Empty(Events());
        True(State().Finished);
    }

    [Fact]
    public async Task NativeFirstReadEmitsImmediately()
    {
        var id = _db.SeedSeries("Native");
        await TrackN(id, 1, 0, "Native");
        var e = Single(Events());
        Equal((StatsEventType.ChaptersRead, 1, (int?)id, (int?)null), (e.Type, e.Value, e.SeriesId, e.KavitaSeriesId));
        var st = State();
        Equal(((int?)null, (int?)id), (st.KavitaSeriesId, st.SeriesId));
    }

    [Fact]
    public async Task KavitaAdoptsNativeRowSilentlyAndKeepsTheHigherMark()
    {
        var id = _db.SeedSeries("Shared");
        await TrackN(id, 5, 0, "Shared");
        var marks = await TrackK(20, 20, 2, id, "Shared");
        Equal((20.0, 2.0, 1), (marks.MaxChapter, marks.MaxVolume, Single(Events()).Value));
        var st = State();
        Equal(((int?)20, 20.0), (st.KavitaSeriesId, st.MaxChapter));
    }

    [Fact]
    public async Task AdoptionNeverLowersTheNativeMark()
    {
        var id = _db.SeedSeries("Ahead");
        await TrackN(id, 40, 0, "Ahead");
        Equal(40, (await TrackK(3, 12, 0, id, "Ahead")).MaxChapter);
    }

    [Fact]
    public async Task KavitaEchoOfANativeReadCountsOnce()
    {
        var id = _db.SeedSeries("Echo");
        await TrackN(id, 7, 0, "Echo");
        await TrackK(11, 7, 0, id, "Echo");
        await TrackK(11, 7, 0, id, "Echo");
        Equal(1, Single(Events()).Value);
    }

    [Fact]
    public async Task NativeReadAfterAdoptionStillEmitsAndScrobbles()
    {
        var id = _db.SeedSeries("Ongoing");
        await TrackK(4, 20, 0, id, "Ongoing");
        await TrackN(id, 25, 0, "Ongoing");
        var marks = await TrackK(4, 20, 0, id, "Ongoing");
        var e = Single(Events());
        Equal((1, (int?)4, 25.0), (e.Value, e.KavitaSeriesId, marks.MaxChapter));
    }

    [Fact]
    public async Task SpecialAdvancesTheMarkWithoutEmitting()
    {
        var id = _db.SeedSeries("Specials");
        await TrackN(id, 10);
        await TrackN(id, 10.5);
        Single(Events());
        await TrackN(id, 11);
        var events = Events();
        Equal((2, 1), (events.Count, events[1].Value));
    }

    [Fact]
    public async Task UnnumberedReadEmitsWithoutMovingTheMark()
    {
        var id = _db.SeedSeries("One Shot");
        await TrackN(id, 3);
        await Progress().RecordUnnumberedReadAsync(TestUser, id, "One Shot", default);
        var events = Events();
        Equal((2, 1, 3.0), (events.Count, events[1].Value, State().MaxChapter));
    }

    [Fact]
    public async Task ImportedKavitaHistoryStaysOutOfActivityStats()
    {
        var id = _db.SeedSeries("Imported");
        await Progress().ImportSilentAsync(TestUser, id, 12, "Imported", 300, 20, default);
        Empty(Events());
        var st = State();
        Equal((300.0, (int?)12), (st.MaxChapter, st.KavitaSeriesId));
    }

    [Fact]
    public async Task ReadingAfterAnImportIsMeasuredFromTheImportedMark()
    {
        var id = _db.SeedSeries("Imported");
        await Progress().ImportSilentAsync(TestUser, id, null, "Imported", 300, 0, default);
        await TrackN(id, 301);
        var e = Single(Events());
        Equal((StatsEventType.ChaptersRead, 1), (e.Type, e.Value));
    }

    [Fact]
    public async Task ImportNeverLowersAnExistingMark()
    {
        var id = _db.SeedSeries("Ahead");
        await TrackN(id, 50);
        await Progress().ImportSilentAsync(TestUser, id, 5, "Ahead", 10, 0, default);
        Equal(50, State().MaxChapter);
    }

    [Fact]
    public async Task NativeFinishFiresForCompletedSeries()
    {
        var id = SeedCompleted("Native Done", 1, 2);
        await TrackN(id, 2, 0, "Native Done");
        var events = Events();
        Single(events, e => e.Type == StatsEventType.SeriesFinished);
        Single(events, e => e.Type == StatsEventType.ChaptersRead && e.Value == 1);
    }

    [Fact]
    public async Task BackfillSeedsOnceAndGroupsDownloadsByDay()
    {
        var id = _db.SeedSeries("Backfilled");
        _db.Do(db => db.ChapterFiles.AddRange(
            new ChapterFile { SeriesId = id, RelativePath = "a", SourceName = "x", DateAdded = Utc(2026, 3, 10, 8) },
            new ChapterFile { SeriesId = id, RelativePath = "b", SourceName = "x", DateAdded = Utc(2026, 3, 10, 21) },
            new ChapterFile { SeriesId = id, RelativePath = "c", SourceName = "x", DateAdded = Utc(2026, 3, 11, 1) }));
        for (var i = 0; i < 2; i++)
        {
            using var db = _db.NewContext();
            await new StatsBackfillService(db, NullLogger<StatsBackfillService>.Instance).RunOnceAsync();
        }
        var events = Events();
        Single(events, e => e.Type == StatsEventType.SeriesAdded);
        var dl = events.Where(e => e.Type == StatsEventType.ChapterDownloaded).ToList();
        Equal((2, 2), (dl.Count, dl.Single(d => d.Timestamp.Day == 10).Value));
    }

    [Fact]
    public async Task A_cached_window_moves_with_a_new_read_and_new_progress()
    {
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 3, 1, 12), 2, userId: TestUser);
        var first = await Stats();
        Equal(2, first.Totals.ChaptersRead);
        Same(first, await Stats());
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 3, 2, 12), 3, userId: TestUser);
        Equal(5, (await Stats()).Totals.ChaptersRead);
    }

    [Fact]
    public async Task A_cached_window_is_not_shared_between_callers_with_different_folders()
    {
        var visible = _db.SeedSeries("Visible");
        var hidden = _db.SeedSeries("Hidden");
        var limited = _db.SeedUser("limited", MakiPermission.Admin, allRootFolders: false);
        GrantFolder(limited, visible);
        AddEvent(StatsEventType.SeriesAdded, Utc(2026, 3, 1, 12), seriesId: visible);
        AddEvent(StatsEventType.SeriesAdded, Utc(2026, 3, 1, 12), seriesId: hidden);
        Equal(2, (await Stats()).Totals.SeriesAdded);
        Equal(1, (await Stats(TestUser, caller: limited, allRootFolders: false)).Totals.SeriesAdded);
    }

    [Fact]
    public async Task OffsetShiftsEventsIntoLocalBuckets()
    {
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 3, 31, 22, 30), 3);
        AddEvent(StatsEventType.ChaptersRead, Utc(2025, 12, 31, 23), 2);
        var stats = await Stats(offset: -120);
        Equal(5, stats.Totals.ChaptersRead);
        Contains(stats.Timeline, p => p.Bucket == "2026-04" && p.ChaptersRead == 3);
        Contains(stats.Timeline, p => p.Bucket == "2026-01" && p.ChaptersRead == 2);
    }

    [Theory]
    [InlineData(1, 15, 23, 30, 4, 1, 31, "2026-01-16")]
    [InlineData(7, 16, 22, 30, 5, 7, 31, "2026-07-17")]
    public async Task StoredZoneUsesSeasonalOffset(int m, int d, int h, int min, int val, int winM, int winEnd, string expectedBucket)
    {
        _timeZones.Set(TestUser, SettingKeys.UserTimeZone, "Europe/Oslo");
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, m, d, h, min), val);
        var stats = await Stats(from: new(2026, winM, 1), to: new(2026, winM, winEnd));
        Contains(stats.Timeline, p => p.Bucket == expectedBucket && p.ChaptersRead == val);
    }

    [Fact]
    public async Task ShortRangesUseDayBucketsAndExcludeOutsideEvents()
    {
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 3, 10, 12), 4);
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 4, 2, 12), 9);
        var stats = await Stats(from: new(2026, 3, 1), to: new(2026, 3, 31));
        Equal((4, "2026-03-10"), (stats.Totals.ChaptersRead, Single(stats.Timeline).Bucket));
    }

    [Fact]
    public async Task RemovedSeriesContributeGenresViaSnapshot()
    {
        AddEvent(StatsEventType.SeriesRemoved, Utc(2026, 5, 1), title: "Gone", payload: """{"genres":["Action"],"tags":["Ninja"]}""");
        var stats = await Stats();
        Contains(stats.TopGenres, g => g.Name == "Action");
        Contains(stats.TopTags, t => t.Name == "Ninja");
        Equal(1, stats.Totals.SeriesRemoved);
    }

    [Fact]
    public async Task RemovedSeriesCarryDiscoverMetadataFromSnapshot()
    {
        AddEvent(StatsEventType.SeriesRemoved, Utc(2026, 5, 1), title: "Gone", payload: """{"genres":[],"tags":[],"providerId":"123","coverUrl":"https://covers.test/gone.jpg"}""");
        var removed = Single((await Stats()).Removed);
        Equal(("123", "https://covers.test/gone.jpg"), (removed.ProviderId, removed.CoverUrl));
    }

    [Fact]
    public async Task DroppedListsWhatTheReaderDroppedInsideRange()
    {
        var inRange = _db.SeedSeries("Dropped this year");
        var before = _db.SeedSeries("Dropped last year");
        var held = _db.SeedSeries("On hold");
        _db.Do(db => db.ReadingStates.Add(new ReadingState { UserId = TestUser, SeriesId = inRange, Title = "Dropped this year", MaxChapter = 12, LastProgressAt = Utc(2026, 1, 10) }));
        SetStatus(TestUser, inRange, ReadingStatus.Dropped, Utc(2026, 2, 1));
        SetStatus(TestUser, before, ReadingStatus.Dropped, Utc(2025, 12, 1));
        SetStatus(TestUser, held, ReadingStatus.OnHold, Utc(2026, 2, 1));
        var stats = await Stats();
        var d = Single(stats.Dropped);
        Equal(("Dropped this year", 12.0, new DateTime(2026, 2, 1), new DateTime(2026, 1, 10), 1), (d.Title, d.MaxChapter, d.DroppedAt.Date, d.LastProgressAt.Date, stats.Totals.SeriesDropped));
    }

    [Fact]
    public async Task AStalledSeriesIsNoLongerGuessedDropped()
    {
        var stalled = _db.SeedSeries("Stalled");
        _db.Do(db => db.ReadingStates.Add(new ReadingState { UserId = TestUser, SeriesId = stalled, Title = "Stalled", MaxChapter = 12, LastProgressAt = Utc(2026, 2, 1) }));
        Empty((await Stats()).Dropped);
    }

    [Fact]
    public async Task ReadingTimeTotalsAndRanksSeparatelyFromChapterCounts()
    {
        var deep = _db.SeedSeries("Slow Read");
        var quick = _db.SeedSeries("Quick Read");
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 5, 1), 40, quick, "Quick Read");
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 5, 1), 3, deep, "Slow Read");
        AddEvent(StatsEventType.ReadingTime, Utc(2026, 5, 1), 600, quick, "Quick Read");
        AddEvent(StatsEventType.ReadingTime, Utc(2026, 5, 2), 300, deep, "Slow Read");
        AddEvent(StatsEventType.ReadingTime, Utc(2026, 5, 3), 1500, deep, "Slow Read");
        var s = await Stats();
        Equal((2400, "Slow Read", 1800, 43, "Quick Read", 40), (s.Totals.ReadingSeconds, s.TopByTime[0].Title, s.TopByTime[0].Seconds, s.Totals.ChaptersRead, s.TopRead[0].Title, s.TopRead[0].Count));
    }

    [Fact]
    public async Task ReadTrackingFlagFollowsKavitaConfig()
    {
        False((await Stats()).ReadTrackingAvailable);
        True((await Stats(kavita: true)).ReadTrackingAvailable);
    }

    [Fact]
    public async Task ReadTrackingIsAvailableFromTheBuiltInReaderAlone()
    {
        var id = _db.SeedSeries("Reader Only");
        await TrackN(id, 1, 0, "Reader Only");
        True((await Stats()).ReadTrackingAvailable);
    }

    [Fact]
    public async Task ReadsBelongToOneUserButLibraryEventsBelongToEveryone()
    {
        var other = _db.SeedUser("other");
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 5, 1), 7, title: "Mine", userId: TestUser);
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 5, 1), 40, title: "Theirs", userId: other);
        AddEvent(StatsEventType.SeriesAdded, Utc(2026, 5, 2), title: "Shared");
        var mine = await Stats();
        var theirs = await Stats(other);
        Equal((7, 40, 1, 1), (mine.Totals.ChaptersRead, theirs.Totals.ChaptersRead, mine.Totals.SeriesAdded, theirs.Totals.SeriesAdded));
        DoesNotContain(mine.TopRead, s => s.Title == "Theirs");
    }

    [Fact]
    public async Task YearsAreScopedToTheUserToo()
    {
        var other = _db.SeedUser("other");
        AddEvent(StatsEventType.ChaptersRead, Utc(2024, 5, 1), userId: TestUser);
        AddEvent(StatsEventType.ChaptersRead, Utc(2019, 5, 1), userId: other);
        Equal([2024], await Years());
        Equal([2019], await Years(other));
    }

    [Theory]
    [InlineData("Europe/Oslo", 2025, 12, 31, 23, 30, 300, 2026)]
    [InlineData(null, 2025, 12, 31, 23, 30, -120, 2026)]
    [InlineData(null, 2025, 12, 31, 23, 30, 0, 2025)]
    [InlineData(null, 2026, 1, 1, 6, 0, 720, 2025)]
    public async Task YearsBucketByLocalTimeAndOffset(string? tz, int y, int m, int d, int h, int min, int offset, int expectedYear)
    {
        if (tz is not null) _timeZones.Set(TestUser, SettingKeys.UserTimeZone, tz);
        AddEvent(StatsEventType.ChaptersRead, Utc(y, m, d, h, min), userId: TestUser);
        Equal([expectedYear], await Years(offset: offset));
    }

    [Fact]
    public async Task DroppedSeriesAreScopedToTheUser()
    {
        var other = _db.SeedUser("other");
        SetStatus(TestUser, _db.SeedSeries("Mine"), ReadingStatus.Dropped, Utc(2026, 2, 1));
        SetStatus(other, _db.SeedSeries("Theirs"), ReadingStatus.Dropped, Utc(2026, 2, 1));
        Equal("Mine", Single((await Stats()).Dropped).Title);
    }

    [Fact]
    public async Task DroppedListLeavesOutFullyIncognitoSeries()
    {
        SetStatus(TestUser, _db.SeedSeries("Shown"), ReadingStatus.Dropped, Utc(2026, 2, 1));
        SetStatus(TestUser, _db.SeedSeries("Secret", configure: s => s.Incognito = IncognitoMode.Full), ReadingStatus.Dropped, Utc(2026, 2, 1));
        var stats = await Stats();
        Equal(("Shown", 1), (Single(stats.Dropped).Title, stats.Totals.SeriesDropped));
    }

    [Fact]
    public async Task SwitchingOutOfFullIncognitoRevealsSavedActivityOnItsOriginalDate()
    {
        var secret = _db.SeedSeries("Secret", configure: s => s.Incognito = IncognitoMode.Full);
        var at = Utc(2024, 5, 1);
        var day = DateOnly.FromDateTime(at);
        AddEvent(StatsEventType.ReadingTime, at, 600, secret, "Secret", userId: TestUser);
        await Progress().RecordUnnumberedReadAsync(TestUser, secret, "Secret", default, at);
        Empty(await Years());
        var hidden = await Stats(from: day, to: day);
        Equal(0, hidden.Totals.ChaptersRead);
        Empty(hidden.TopByTime);
        _db.Do(db => db.Series.Single(s => s.Id == secret).Incognito = IncognitoMode.ScrobbleOnly);
        Equal([2024], await Years());
        var vis = await Stats(from: day, to: day);
        Equal((1, "Secret"), (vis.Totals.ChaptersRead, Single(vis.TopByTime).Title));
    }

    [Fact]
    public async Task DaysActiveCountsDistinctLocalDates()
    {
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 5, 1, 8), 2);
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 5, 1, 20), 3);
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 5, 4, 12), 1);
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 5, 9, 23), 1);
        AddEvent(StatsEventType.ChapterDownloaded, Utc(2026, 6, 1, 12), 5);
        var stats = await Stats(offset: -120);
        Equal(3, stats.Totals.DaysActive);
        Contains(stats.Timeline, p => p.Bucket == "2026-05");
    }

    [Fact]
    public async Task DaysActiveCountsReadingTimeWithoutAFinishedChapter()
    {
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 5, 1, 12), 1);
        AddEvent(StatsEventType.ReadingTime, Utc(2026, 5, 1, 13), 300);
        AddEvent(StatsEventType.ReadingTime, Utc(2026, 5, 2, 12), 120);
        Equal(2, (await Stats()).Totals.DaysActive);
    }

    [Fact]
    public async Task TimelineCarriesReadingSecondsPerBucket()
    {
        AddEvent(StatsEventType.ReadingTime, Utc(2026, 3, 4, 12), 600);
        AddEvent(StatsEventType.ReadingTime, Utc(2026, 3, 9, 12), 300);
        AddEvent(StatsEventType.ReadingTime, Utc(2026, 4, 1, 12), 60);
        var s = await Stats();
        Equal((900, 60, 960), (s.Timeline.Single(p => p.Bucket == "2026-03").ReadingSeconds, s.Timeline.Single(p => p.Bucket == "2026-04").ReadingSeconds, s.Totals.ReadingSeconds));
    }

    [Fact]
    public async Task RankedSeriesCarryACoverAndRemovedOnesDoNot()
    {
        var live = _db.SeedSeries("Live", configure: s => s.CoverPath = "covers/live.jpg");
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 5, 1), 5, live, "Live");
        AddEvent(StatsEventType.ChaptersRead, Utc(2026, 5, 1), 2, null, "Gone");
        var s = await Stats();
        NotNull(s.TopRead.Single(x => x.Title == "Live").CoverUrl);
        Null(s.TopRead.Single(x => x.Title == "Gone").CoverUrl);
    }

    [Fact]
    public async Task PagesCountFinishedChaptersWholeAndOpenOnesToTheCurrentPage()
    {
        var id = _db.SeedSeries("Paged");
        var may = Utc(2026, 5, 1, 12);
        AddProgress(id, 19, 20, true, may);
        AddProgress(id, 4, 30, false, may);
        AddProgress(id, 9, 10, true, may.AddYears(-1));
        AddProgress(id, 5, 10, false, may, unreadAt: may);
        Equal(25, (await Stats()).Totals.PagesRead);
    }

    [Fact]
    public async Task A_cached_window_moves_when_a_split_renumbers_pages_in_place()
    {
        AddProgress(_db.SeedSeries("Split"), 19, 20, true, Utc(2026, 5, 1, 12));
        Equal(20, (await Stats()).Totals.PagesRead);
        _db.Do(db => db.ChapterProgress.ExecuteUpdate(u => u.SetProperty(p => p.PageIndex, 39).SetProperty(p => p.PageCount, 40)));
        Equal(40, (await Stats()).Totals.PagesRead);
    }

    [Fact]
    public async Task A_cached_window_drops_a_series_once_it_moves_out_of_the_callers_folders()
    {
        var reader = _db.SeedUser("restricted", MakiPermission.None, allRootFolders: false);
        var series = _db.SeedSeries("Moving");
        var otherRoot = _db.Query(db => db.Series.Single(s => s.Id == _db.SeedSeries("Elsewhere")).RootFolderId);
        GrantFolder(reader, series);
        AddEvent(StatsEventType.SeriesAdded, Utc(2026, 5, 1), 1, series, "Moving");
        Equal(["Moving"], (await Stats(reader, allRootFolders: false)).Added.Select(e => e.Title));
        _db.Do(db => db.Series.Single(s => s.Id == series).RootFolderId = otherRoot);
        Empty((await Stats(reader, allRootFolders: false)).Added);
    }

    [Fact]
    public async Task PagesOnlyCountChaptersTurnedInTheReader()
    {
        var id = _db.SeedSeries("Ticked");
        var may = Utc(2026, 5, 1, 12);
        AddProgress(id, 19, 20, true, may);
        AddProgress(id, 29, 30, true, may, readSeconds: 0);
        Equal(20, (await Stats()).Totals.PagesRead);
    }

    [Fact]
    public async Task PagesAndStartsIgnoreImportsWatchedAndIncognito()
    {
        var may = Utc(2026, 5, 1, 12);
        AddProgress(_db.SeedSeries("Imported"), 0, 0, true, may);
        AddProgress(_db.SeedSeries("Watched"), 0, 20, true, may, watched: true);
        AddProgress(_db.SeedSeries("Secret", configure: s => s.Incognito = IncognitoMode.Full), 19, 20, true, may);
        AddProgress(_db.SeedSeries("Theirs"), 19, 20, true, may, userId: _db.SeedUser("other", MakiPermission.None));
        var s = await Stats();
        Equal((0, 0), (s.Totals.PagesRead, s.Totals.SeriesStarted));
    }

    [Fact]
    public async Task BulkMarkedChaptersDoNotCountAsASeriesStarted()
    {
        var may = Utc(2026, 5, 1, 12);
        AddProgress(_db.SeedSeries("Ticked"), 19, 20, true, may, readSeconds: 0, bulkMarked: true);
        AddProgress(_db.SeedSeries("Read"), 19, 20, true, may);
        AddProgress(_db.SeedSeries("Streamed"), 19, 20, true, may, readSeconds: 0);
        Equal(2, (await Stats()).Totals.SeriesStarted);
    }

    [Fact]
    public async Task SeriesStartedCountsFirstReadsInsideTheWindowOnly()
    {
        var may = Utc(2026, 5, 1, 12);
        var fresh = _db.SeedSeries("Fresh");
        AddProgress(fresh, 19, 20, true, may);
        AddProgress(fresh, 19, 20, true, may.AddDays(1));
        var old = _db.SeedSeries("Old");
        AddProgress(old, 19, 20, true, may, startedAt: may.AddYears(-1));
        AddProgress(old, 19, 20, true, may);
        Equal(1, (await Stats()).Totals.SeriesStarted);
    }

    [Fact]
    public async Task LibraryEventsFromRootFoldersTheCallerCannotSeeAreHidden()
    {
        var reader = _db.SeedUser("restricted", MakiPermission.None, allRootFolders: false);
        var hidden = _db.SeedSeries("Hidden", configure: s => s.Genres = ["Horror"]);
        var granted = _db.SeedSeries("Granted", configure: s => s.Genres = ["Comedy"]);
        var grantedRoot = GrantFolder(reader, granted);
        var hiddenRoot = _db.Query(db => db.Series.Single(s => s.Id == hidden).RootFolderId);
        var at = Utc(2026, 5, 1);
        AddEvent(StatsEventType.SeriesAdded, at, 1, hidden, "Hidden");
        AddEvent(StatsEventType.SeriesAdded, at, 1, granted, "Granted");
        AddEvent(StatsEventType.ChapterDownloaded, at, 9, hidden, "Hidden");
        AddEvent(StatsEventType.ChapterDownloaded, at, 2, granted, "Granted");
        AddEvent(StatsEventType.SeriesRemoved, at, 1, null, "Gone A", $$"""{"genres":["Horror"],"rootFolderId":{{hiddenRoot}}}""");
        AddEvent(StatsEventType.SeriesRemoved, at, 1, null, "Gone B", $$"""{"genres":["Comedy"],"rootFolderId":{{grantedRoot}}}""");
        AddEvent(StatsEventType.SeriesRemoved, at, 1, null, "Gone legacy", """{"genres":["Drama"]}""");
        var stats = await Stats(reader, allRootFolders: false);
        Equal(["Granted"], stats.Added.Select(e => e.Title));
        Equal(["Gone B", "Gone legacy"], stats.Removed.Select(e => e.Title).Order());
        Equal(2, stats.Totals.ChaptersDownloaded);
        DoesNotContain(stats.TopGenres, g => g.Name == "Horror");
    }

    [Fact]
    public async Task A_removal_from_a_folder_the_caller_cannot_see_adds_no_year()
    {
        var reader = _db.SeedUser("restricted", MakiPermission.None, allRootFolders: false);
        var granted = _db.SeedSeries("Granted");
        var hiddenRoot = _db.Query(db => db.Series.Single(s => s.Id == _db.SeedSeries("Hidden")).RootFolderId);
        GrantFolder(reader, granted);
        AddEvent(StatsEventType.SeriesAdded, Utc(2026, 5, 1), 1, granted, "Granted");
        AddEvent(StatsEventType.SeriesRemoved, Utc(2024, 5, 1), 1, null, "Gone", $$"""{"rootFolderId":{{hiddenRoot}}}""");
        Equal([2026], await Years(reader, allRootFolders: false));
        Equal([2026, 2024], await Years());
    }

    [Fact]
    public async Task AnAddedThenRemovedSeriesFollowsItsRemovalSnapshotForRestrictedCallers()
    {
        var reader = _db.SeedUser("restricted", MakiPermission.None, allRootFolders: false);
        var grantedRoot = GrantFolder(reader, _db.SeedSeries("Granted"));
        var at = Utc(2026, 5, 1);
        _db.Do(db =>
        {
            db.StatsEvents.Add(new StatsEvent { Type = StatsEventType.SeriesAdded, Timestamp = at, SeriesKey = "mb:7", SeriesTitle = "Gone", Value = 1 });
            db.StatsEvents.Add(new StatsEvent { Type = StatsEventType.SeriesRemoved, Timestamp = at.AddDays(1), SeriesKey = "mb:7", SeriesTitle = "Gone", Value = 1, PayloadJson = $$"""{"rootFolderId":{{grantedRoot + 100}}}""" });
        });
        var restricted = await Stats(reader, allRootFolders: false);
        var open = await Stats();
        Empty(restricted.Added);
        Empty(restricted.Removed);
        Single(open.Added);
        Single(open.Removed);
    }

    [Fact]
    public async Task YearsOnlyHeldByHiddenFolderEventsAreNotOfferedToRestrictedCallers()
    {
        var reader = _db.SeedUser("restricted", MakiPermission.None, allRootFolders: false);
        var hidden = _db.SeedSeries("Hidden");
        var granted = _db.SeedSeries("Granted");
        GrantFolder(reader, granted);
        AddEvent(StatsEventType.SeriesAdded, Utc(2023, 5, 1), 1, hidden, "Hidden");
        AddEvent(StatsEventType.SeriesAdded, Utc(2024, 5, 1), 1, granted, "Granted");
        Equal([2024], await Years(reader, allRootFolders: false));
        Equal([2024, 2023], await Years());
    }
}
