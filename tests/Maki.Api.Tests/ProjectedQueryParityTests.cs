using Maki.Api.Configuration;
using Maki.Api.Dtos;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Metadata;
using Maki.Core.Sources;
using Maki.Metadata;
using Maki.Metadata.MangaBaka;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public class ProjectedQueryParityTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maki-proj-parity-" + Guid.NewGuid().ToString("N"));

    public ProjectedQueryParityTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task LibraryListRows_projected_query_matches_overview_truncation_and_all_fields()
    {
        var exact240 = new string('a', 240);
        var over240Words = string.Join(" ", Enumerable.Repeat("worldbuilding", 25)); // > 240 chars with spaces
        var over240NoSpace = new string('z', 300);
        var withEmoji = string.Concat(Enumerable.Repeat("🔥", 130)); // 130 code points = 260 UTF-16 chars

        int s1Id, s2Id, s3Id, s4Id, s5Id;
        using (var seed = _db.NewContext())
        {
            var root = new RootFolder { Path = _dir };
            seed.RootFolders.Add(root);
            seed.SaveChanges();

            Series Make(string title, string? overview, SeriesMetadataField locked = SeriesMetadataField.None) => new()
            {
                Title = title,
                SortTitle = title.ToLowerInvariant(),
                OriginalTitle = "原題",
                AltTitles = [new LocalizedTitle("Spanish Title", "es"), new LocalizedTitle("Romaji Title", "ja-ro")],
                Overview = overview,
                Status = SeriesStatus.Ongoing,
                Type = "manga",
                Year = 2021,
                Genres = ["Action", "Fantasy"],
                Tags = ["Magic"],
                ContentRating = ContentRating.Safe,
                MonitorNewItems = NewChapterMonitorMode.All,
                RootFolderId = root.Id,
                FolderName = title,
                TotalChapters = 50,
                TotalVolumes = 5,
                AuthorStory = "Writer",
                AuthorArt = "Artist",
                Publisher = "Pub",
                MangaBakaId = 100,
                AniListId = 200,
                MalId = 300,
                KitsuId = 400,
                MangaUpdatesId = "mu1",
                MangaDexUuid = "md1",
                HasAnime = true,
                AnimeName = "The Anime",
                AnimeStart = "Ch 1",
                AnimeEnd = "Ch 12",
                PreferredGroups = ["G1"],
                BlockedGroups = ["B1"],
                LockedFields = locked,
                LastUpgradeScanUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
                LastUpgradeScanProbed = 3,
                LastUpgradeScanQueued = 1,
                LastUpgradeScanChecked = 10,
                LastUpgradeScanSkipsJson = "{\"cutoff\":2}",
                ReadFileCleanup = ReadFileCleanup.Off,
                PageConversion = PageConversionOverride.Never,
                Incognito = IncognitoMode.ScrobbleOnly,
            };

            var s1 = seed.Series.Add(Make("A Exact240", exact240, SeriesMetadataField.Cover | SeriesMetadataField.Title)).Entity;
            var s2 = seed.Series.Add(Make("B Words", over240Words)).Entity;
            var s3 = seed.Series.Add(Make("C NoSpace", over240NoSpace)).Entity;
            var s4 = seed.Series.Add(Make("D Emoji", withEmoji)).Entity;
            var s5 = seed.Series.Add(Make("E Null", null)).Entity;
            seed.SaveChanges();
            (s1Id, s2Id, s3Id, s4Id, s5Id) = (s1.Id, s2.Id, s3.Id, s4.Id, s5.Id);
        }

        using var db = _db.NewContext();
        var settings = new FakeAppSettings();
        var avail = new SourceAvailability(settings, new SourceRegistry([]));
        var store = new MangaBakaLocalStore(new MangaBakaDumpOptions(Path.Combine(_dir, "missing.db"), _dir), NullLogger<MangaBakaLocalStore>.Instance);

        var rows = await LibraryListRows.BuildAsync(db, avail, store, settings, "es", NullLogger.Instance, null, default);

        Assert.Equal(5, rows.Count);
        var byId = rows.ToDictionary(r => r.Id);

        // Exact 240 chars: untouched, no ellipsis.
        Assert.Equal(exact240, byId[s1Id].Overview);
        Assert.Equal("Spanish Title", byId[s1Id].DisplayTitle);
        Assert.Equal(["Spanish Title", "Romaji Title"], byId[s1Id].AltTitleNames);
        Assert.Null(byId[s1Id].AltTitles);
        Assert.Null(byId[s1Id].Links);
        Assert.Null(byId[s1Id].AniListId);
        Assert.Null(byId[s1Id].MalId);
        Assert.Null(byId[s1Id].KitsuId);
        Assert.Null(byId[s1Id].TotalVolumes);
        Assert.Null(byId[s1Id].AnimeName);
        Assert.True(byId[s1Id].HasAnime);
        Assert.Equal(["title", "cover"], byId[s1Id].LockedFields);
        Assert.NotNull(byId[s1Id].LastUpgradeScan);
        Assert.Equal(2, byId[s1Id].LastUpgradeScan!.Skipped["cutoff"]);

        // Word-boundary truncation matches TruncateOverview(over240Words, 240).
        var expectedCut = over240Words.LastIndexOf(' ', 240);
        Assert.Equal(over240Words[..expectedCut].TrimEnd() + "…", byId[s2Id].Overview);
        Assert.Empty(byId[s2Id].LockedFields);

        // Hard cut at 240 when no space exists.
        Assert.Equal(over240NoSpace[..240] + "…", byId[s3Id].Overview);

        // Surrogate-pair string (> 240 UTF-16 chars) still truncates identically to in-memory TruncateOverview.
        Assert.Equal(withEmoji[..240] + "…", byId[s4Id].Overview);

        // Null overview stays null.
        Assert.Null(byId[s5Id].Overview);
    }

    [Fact]
    public async Task ActivityStatsService_projected_queries_preserve_payload_dependent_outputs_and_years()
    {
        int root1Id, root2Id, liveSeriesId;
        var at = new DateTime(2025, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        using (var seed = _db.NewContext())
        {
            var r1 = seed.RootFolders.Add(new RootFolder { Path = Path.Combine(_dir, "r1") }).Entity;
            var r2 = seed.RootFolders.Add(new RootFolder { Path = Path.Combine(_dir, "r2") }).Entity;
            seed.SaveChanges();
            (root1Id, root2Id) = (r1.Id, r2.Id);

            var live = seed.Series.Add(new Series
            {
                Title = "Live Manga",
                SortTitle = "live manga",
                RootFolderId = root1Id,
                FolderName = "Live",
                Genres = ["Action"],
                Tags = ["Mecha"],
            }).Entity;
            seed.SaveChanges();
            liveSeriesId = live.Id;

            seed.StatsEvents.AddRange(
                new StatsEvent
                {
                    Type = StatsEventType.ChaptersRead,
                    UserId = 1,
                    SeriesId = liveSeriesId,
                    SeriesKey = "mb:10",
                    SeriesTitle = "Live Manga",
                    Value = 5,
                    Timestamp = at,
                    PayloadJson = "{\"genres\":[\"ShouldNotOverrideLive\"]}",
                },
                new StatsEvent
                {
                    Type = StatsEventType.ChapterDownloaded,
                    UserId = null,
                    SeriesId = liveSeriesId,
                    SeriesKey = "mb:10",
                    SeriesTitle = "Live Manga",
                    Value = 3,
                    Timestamp = at.AddHours(1),
                    PayloadJson = "{\"ignored\":true}",
                },
                new StatsEvent
                {
                    Type = StatsEventType.ReadingTime,
                    UserId = 1,
                    SeriesId = liveSeriesId,
                    SeriesKey = "mb:10",
                    SeriesTitle = "Live Manga",
                    Value = 600,
                    Timestamp = at.AddHours(2),
                    PayloadJson = "{\"ignored\":true}",
                },
                new StatsEvent
                {
                    Type = StatsEventType.SeriesRemoved,
                    UserId = null,
                    SeriesId = null,
                    SeriesKey = "mb:20",
                    SeriesTitle = "Removed Visible",
                    Value = 1,
                    Timestamp = at.AddHours(3),
                    PayloadJson = $$"""{"genres":["Horror"],"tags":["Ghost"],"providerId":"20","coverUrl":"/c/20.jpg","rootFolderId":{{root1Id}}}""",
                },
                new StatsEvent
                {
                    Type = StatsEventType.SeriesRemoved,
                    UserId = null,
                    SeriesId = null,
                    SeriesKey = "mb:30",
                    SeriesTitle = "Removed Hidden Folder",
                    Value = 1,
                    Timestamp = new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc),
                    PayloadJson = $$"""{"genres":["Secret"],"providerId":"30","rootFolderId":{{root2Id}}}""",
                });
            seed.SaveChanges();
        }

        // Restricted user sees root1 only: 2024 hidden-folder removal stays out of YearsAsync and StatsAsync.
        using (var grant = _db.NewContext())
        {
            grant.UserRootFolders.Add(new Maki.Data.Identity.UserRootFolder { UserId = 1, RootFolderId = root1Id });
            grant.SaveChanges();
        }

        var restricted = new TestCurrentUser(1, allRootFolders: false, rootFolderIds: new HashSet<int> { root1Id });
        using var db = _db.NewContext(1, allRootFolders: false);
        var svc = new ActivityStatsService(db, new FakeAppSettings(), new StubUserSettingsStore(), restricted);

        var years = await svc.YearsAsync(1, 0, default);
        Assert.Equal([2025], years);

        var stats = await svc.StatsAsync(1, new DateOnly(2024, 1, 1), new DateOnly(2025, 12, 31), 0, default);
        Assert.Equal(5, stats.Totals.ChaptersRead);
        Assert.Equal(3, stats.Totals.ChaptersDownloaded);
        Assert.Equal(600, stats.Totals.ReadingSeconds);
        Assert.Equal(1, stats.Totals.SeriesRemoved);
        var removedEvent = Assert.Single(stats.Removed);
        Assert.Equal("Removed Visible", removedEvent.Title);
        Assert.Equal("20", removedEvent.ProviderId);
        Assert.Equal("/c/20.jpg", removedEvent.CoverUrl);
        Assert.Contains(stats.TopGenres, g => g.Name == "Action" && g.Weight == 5);
    }

    [Fact]
    public async Task ImageCacheRebuildService_keeps_change_tracker_empty_after_rebuilding_covers()
    {
        var paths = new AppPaths(Path.Combine(_dir, "config"));
        _db.SeedSeries("Missing 1", configure: s => s.MangaBakaId = 1);
        _db.SeedSeries("Missing 2", configure: s => s.MangaBakaId = 2);
        _db.SeedSeries("Locked", configure: s => { s.MangaBakaId = 3; s.LockedFields = SeriesMetadataField.Cover; });
        _db.SeedSeries("Manual", configure: s => s.MangaBakaId = null);

        using var db = _db.NewContext();
        var jpeg = new Raster(4, 4).EncodeJpeg(75);
        var covers = new CoverService(new StaticBytesHttpFactory(jpeg), paths, new FakeAppSettings(), NullLogger<CoverService>.Instance);
        var refresh = new SeriesMetadataRefreshService([new StubMetadataProvider()], covers);
        var status = new ImageCacheRebuildStatus();
        var rebuild = new ImageCacheRebuildService(db, paths, covers, refresh, status, NullLogger<ImageCacheRebuildService>.Instance);

        Assert.True(await rebuild.RunAsync(force: false, CancellationToken.None));
        var snap = status.Snapshot();
        Assert.Equal(4, snap.Total);
        Assert.Equal(2, snap.Downloaded);
        Assert.Equal(2, snap.Skipped);
        Assert.Equal(0, snap.Failed);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void SqliteKeeper_attaches_to_wal_database_with_minimal_cache_size_pragma()
    {
        var dbPath = Path.Combine(_dir, "keeper-test.db");
        using (var init = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            init.Open();
            using var cmd = init.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE t (id INTEGER PRIMARY KEY);";
            cmd.ExecuteNonQuery();
        }

        var keeper = new SqliteKeeper(dbPath, enabled: true);
        using (keeper.Suspend())
        {
            keeper.Attach();
            Assert.False(keeper.IsOpen);
        }

        keeper.Attach();
        Assert.True(keeper.IsOpen);
        keeper.Suspend().Dispose();
        Assert.False(keeper.IsOpen);
    }

    private sealed class StaticBytesHttpFactory(byte[] bytes) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(bytes));

        private sealed class Handler(byte[] bytes) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(bytes) });
        }
    }

    private sealed class StubMetadataProvider : IMetadataProvider
    {
        public string Name => "Stub";
        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string query, string maxContentRating, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);
        public Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default) =>
            Task.FromResult<SeriesMetadata?>(new SeriesMetadata
            {
                ProviderId = providerId,
                Title = "Title",
                CoverUrl = "http://stub/cover.jpg",
            });
    }

    private sealed class StubUserSettingsStore : IUserSettingsStore
    {
        public Task<string?> GetAsync(int userId, string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SetAsync(int userId, string key, string? value, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyDictionary<int, string>> GetForUsersAsync(string key, IReadOnlyCollection<int> userIds, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<int, string>>(new Dictionary<int, string>());
    }
}
