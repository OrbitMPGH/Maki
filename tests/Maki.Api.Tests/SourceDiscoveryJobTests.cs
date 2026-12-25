using Maki.Api.Hubs;
using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// <see cref="SourceDiscoveryJob"/> end to end over a real container: which series and sources a run
/// picks, what it links and records, and what it leaves alone.
/// </summary>
public class SourceDiscoveryJobTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeRelatedTitles _store = new();
    private readonly SourceMatchQueue _matchQueue = new();
    private ServiceProvider? _services;

    public void Dispose()
    {
        _services?.Dispose();
        _db.Dispose();
    }

    private SourceDiscoveryJob Job(FakeAppSettings? settings = null, SourceAvailability? availability = null, params ISource[] sources)
    {
        settings ??= new FakeAppSettings();
        settings.Set(SettingKeys.SourcePriorityOrder, string.Join(",", sources.Select(s => s.Name)));
        availability ??= Sources.AllEnabled;
        var registry = new SourceRegistry(sources);
        var downloads = new DownloadQueueService(
            _db.ScopeFactory(), TimeProvider.System, Sources.Resolver(registry), NullLogger<DownloadQueueService>.Instance);

        var collection = new ServiceCollection();
        collection.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        collection.AddScoped<MakiDbContext>(_ => _db.NewContext());
        collection.AddSingleton(registry);
        collection.AddSingleton<IAppSettings>(settings);
        collection.AddSingleton(availability);
        collection.AddSingleton(downloads);
        collection.AddSingleton(new SourceExternalIdCache(TimeProvider.System));
        collection.AddSingleton(new SourceMatchSearchCache(TimeProvider.System));
        collection.AddSingleton(_store.Provider());
        collection.AddSingleton(new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance));
        collection.AddScoped<SourceMatchService>();
        collection.AddScoped<ChapterSyncService>();
        // What RefreshMonitoredSeriesJob.QueueNewChaptersAsync needs, so queueing runs for real.
        collection.AddSingleton<NotificationService>(new RecordingNotifications());
        collection.AddSingleton<InboxService>(new RecordingInbox());
        collection.AddSingleton(new DownloadBatchNotifier(new RecordingNotifications(), new RecordingInbox(),
            new TestLocalizer(), new TestUserLocaleResolver(), TimeProvider.System, NullLogger<DownloadBatchNotifier>.Instance));
        collection.AddSingleton<Maki.Api.Localization.IMessageCatalog>(new TestLocalizer());
        collection.AddSingleton<Maki.Api.Localization.IUserLocaleResolver>(new TestUserLocaleResolver());
        _services = collection.BuildServiceProvider();

        var scopes = _db.ScopeFactory();
        var events = new EventBroadcaster(new NoopHubContext(), scopes);
        var inbox = new InboxService(scopes, new InboxAudienceResolver(scopes), events,
            new RecordingPushSender(scopes), TimeProvider.System, NullLogger<InboxService>.Instance);

        return new SourceDiscoveryJob(
            _services.GetRequiredService<IServiceScopeFactory>(), registry, availability, _matchQueue, downloads,
            new SourceDiscoveryGovernor(TimeProvider.System), settings, inbox, events, TimeProvider.System,
            NullLogger<SourceDiscoveryJob>.Instance);
    }

    private static SourceSeriesResult Hit(string id, string title) => new(id, title, $"https://x.test/{id}");

    private static IReadOnlyList<SourceChapter> OneChapter(string source, string id) =>
        [new SourceChapter(source, id, "c1", "1", 1m, null, "Chapter 1", "en", null)];

    private List<SourceMapping> MappingsOf(int seriesId)
    {
        using var db = _db.NewContext();
        return db.SourceMappings.Where(m => m.SeriesId == seriesId).OrderBy(m => m.Priority).ToList();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_source_switched_on_without_its_login_is_not_recorded_as_searched(bool loggedIn)
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", monitor: NewChapterMonitorMode.None,
            mappings: new SourceMapping { SourceName = "old", SourceSeriesId = "o", Priority = 1 });
        var archives = new FakeArchiveSource { Capabilities = SourceCapabilities.NeedsLogin, LoggedIn = loggedIn, OnSearch = () => [] };
        var old = new FakeSource { Name = "old", OnListChapters = id => OneChapter("old", id) };

        await Job(sources: [archives, old]).RunAsync(default);

        using var db = _db.NewContext();
        Assert.Equal(loggedIn ? 1 : 0, db.SourceSearchStates.Count(s => s.SeriesId == seriesId && s.SourceName == archives.Name));
    }

    [Fact]
    public async Task A_new_source_is_found_linked_after_the_existing_ones_and_listed()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", monitor: NewChapterMonitorMode.None,
            mappings: new SourceMapping { SourceName = "old", SourceSeriesId = "o", Priority = 1 });
        var newcomer = new FakeSource
        {
            Name = "newcomer",
            OnSearch = _ => [Hit("n", "Hajime no Ippo")],
            OnListChapters = id => OneChapter("newcomer", id)
        };
        var old = new FakeSource { Name = "old", OnListChapters = id => OneChapter("old", id) };

        await Job(sources: [newcomer, old]).RunAsync(default);

        var mapping = Assert.Single(MappingsOf(seriesId), m => m.SourceName == "newcomer");
        Assert.Equal(2, mapping.Priority);
        Assert.NotNull(mapping.DiscoveredAt);
        Assert.NotNull(mapping.ChapterSnapshotAt);
        Assert.Null(mapping.ListingRetryAt);
        Assert.Equal(0, old.SearchCalls);
        Assert.Equal(1, newcomer.ListCalls);
        Assert.Equal(0, old.ListCalls);
    }

    [Fact]
    public async Task A_run_takes_three_series_per_source_and_the_next_run_takes_the_rest()
    {
        foreach (var title in new[] { "One", "Two", "Three", "Four", "Five" })
        {
            _db.SeedSeries(title);
        }

        var source = new FakeSource { Name = "site", OnSearch = _ => [] };
        var job = Job(sources: source);

        await job.RunAsync(default);
        Assert.Equal(3, source.SearchCalls);

        await job.RunAsync(default);
        Assert.Equal(5, source.SearchCalls);

        await job.RunAsync(default);
        Assert.Equal(5, source.SearchCalls);

        using var db = _db.NewContext();
        Assert.Equal(5, db.SourceSearchStates.Count());
    }

    [Fact]
    public async Task A_finished_series_with_everything_on_disk_is_not_searched()
    {
        var seriesId = _db.SeedSeries("Done", configure: s =>
        {
            s.Status = SeriesStatus.Completed;
            s.TotalChapters = 1;
        });
        using (var db = _db.NewContext())
        {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 1, Language = "en", Wanted = false });
            db.SaveChanges();
        }

        var source = new FakeSource { Name = "site", OnSearch = _ => [] };

        await Job(sources: source).RunAsync(default);

        Assert.Equal(0, source.SearchCalls);
    }

    [Fact]
    public async Task A_series_the_match_worker_holds_is_skipped()
    {
        var seriesId = _db.SeedSeries("Held");
        var source = new FakeSource { Name = "site", OnSearch = _ => [] };
        var job = Job(sources: source);
        var held = new TaskCompletionSource();
        Assert.True(_matchQueue.TryBeginMatch(seriesId, held.Task));

        await job.RunAsync(default);

        Assert.Equal(0, source.SearchCalls);
        _matchQueue.EndMatch(seriesId);
    }

    [Fact]
    public async Task Archived_series_and_switched_off_sources_are_left_alone()
    {
        _db.SeedSeries("Archived", configure: s => s.ArchivedAt = DateTime.UtcNow);
        _db.SeedSeries("Live");
        var off = new FakeSource { Name = "off", OnSearch = _ => [] };
        var on = new FakeSource { Name = "on", OnSearch = _ => [] };

        await Job(availability: Sources.Disabled("off"), sources: [off, on]).RunAsync(default);

        Assert.Equal(0, off.SearchCalls);
        Assert.Equal(1, on.SearchCalls);
    }

    [Fact]
    public async Task A_discovered_source_whose_listing_failed_is_listed_again_later_not_every_run()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo");
        var source = new FakeSource
        {
            Name = "site",
            OnSearch = _ => [Hit("n", "Hajime no Ippo")],
            ListThrows = new HttpRequestException("down")
        };
        var job = Job(sources: source);

        await job.RunAsync(default);
        var mapping = Assert.Single(MappingsOf(seriesId));
        Assert.Null(mapping.ChapterSnapshotAt);
        Assert.NotNull(mapping.ListingRetryAt);
        Assert.True(mapping.ListingRetryAt > DateTime.UtcNow.AddMinutes(50));
        var listed = source.ListCalls;

        await job.RunAsync(default);
        Assert.Equal(listed, source.ListCalls);

        using (var db = _db.NewContext())
        {
            db.SourceMappings.Single(m => m.Id == mapping.Id).ListingRetryAt = DateTime.UtcNow.AddMinutes(-1);
            db.SaveChanges();
        }

        await job.RunAsync(default);
        Assert.Equal(listed + 1, source.ListCalls);
    }

    [Fact]
    public async Task A_listed_discovered_mapping_that_loses_its_snapshot_later_is_left_to_the_refresh()
    {
        // A language change clears the snapshot too; that is not a missed first listing.
        var seriesId = _db.SeedSeries("Hajime no Ippo", monitor: NewChapterMonitorMode.None,
            mappings: new SourceMapping
            {
                SourceName = "site", SourceSeriesId = "n", DiscoveredAt = DateTime.UtcNow.AddDays(-3)
            });
        var source = new FakeSource { Name = "site", OnListChapters = id => OneChapter("site", id) };

        await Job(sources: source).RunAsync(default);

        Assert.Equal(0, source.ListCalls);
    }

    [Fact]
    public async Task A_run_stops_before_the_next_series_once_heavy_work_starts()
    {
        _db.SeedSeries("One");
        _db.SeedSeries("Two");
        var source = new FakeSource { Name = "site", OnSearch = _ => [] };
        var asked = 0;

        await Job(sources: source).RunAsync(default, _ => Task.FromResult(++asked > 1));

        Assert.Equal(1, source.SearchCalls);
    }

    [Fact]
    public async Task A_source_that_keeps_failing_is_paused()
    {
        for (var i = 0; i < 10; i++)
        {
            _db.SeedSeries($"Series {i}");
        }

        var source = new FakeSource { Name = "site", OnSearch = _ => throw new HttpRequestException("down") };
        var job = Job(sources: source);

        // Paused at the fifth failure, so the sixth planned search of the second run is not made.
        await job.RunAsync(default);
        await job.RunAsync(default);
        Assert.Equal(5, source.SearchCalls);

        await job.RunAsync(default);
        Assert.Equal(5, source.SearchCalls);
    }

    [Fact]
    public async Task First_listing_retries_count_against_the_total()
    {
        var retries = new Dictionary<string, int> { ["a"] = 3, ["b"] = 3 };
        var sources = Enumerable.Range(0, 20).Select(i => new DiscoverySource($"s{i}", false, false))
            .Append(new DiscoverySource("a", false, true)).Append(new DiscoverySource("b", false, true)).ToList();

        var pairs = SourceDiscoveryPlanner.Plan(sources,
            [.. Enumerable.Range(1, 10).Select(id => new DiscoveryCandidate(id, 2))],
            new HashSet<(int, string)>(), new Dictionary<(int, string), DiscoveryState>(), retries,
            DateTime.UtcNow, 1, 0, false);

        Assert.Equal(SourceDiscoveryPlanner.TotalPerRun - 6, pairs.Count);
        Assert.DoesNotContain(pairs, p => p.SourceName is "a" or "b");
    }

    private int Queued(int seriesId)
    {
        using var db = _db.NewContext();
        return db.DownloadQueue.Count(q => q.SeriesId == seriesId);
    }

    private static IReadOnlyList<SourceChapter> Chapters(string source, string id, int count) =>
        [.. Enumerable.Range(1, count).Select(n =>
            new SourceChapter(source, id, $"c{n}", $"{n}", n, null, $"Chapter {n}", "en", null))];

    [Fact]
    public async Task Only_chapters_the_new_source_created_are_queued()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", monitor: NewChapterMonitorMode.All);
        using (var db = _db.NewContext())
        {
            // Wanted and missing already, with no source: gaining a link is not a reason to queue it.
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 1, Language = "en", Wanted = true });
            db.SaveChanges();
        }

        var source = new FakeSource
        {
            Name = "site",
            OnSearch = _ => [Hit("n", "Hajime no Ippo")],
            OnListChapters = id => Chapters("site", id, 3)
        };

        await Job(sources: source).RunAsync(default);

        Assert.Equal(2, Queued(seriesId));
    }

    [Fact]
    public async Task A_burst_from_a_new_source_waits_under_the_bulk_hold()
    {
        var seriesId = _db.SeedSeries("Hajime no Ippo", monitor: NewChapterMonitorMode.All);
        var source = new FakeSource
        {
            Name = "site",
            OnSearch = _ => [Hit("n", "Hajime no Ippo")],
            OnListChapters = id => Chapters("site", id, 12)
        };

        await Job(sources: source).RunAsync(default);

        Assert.Equal(0, Queued(seriesId));
        using var db = _db.NewContext();
        Assert.Equal(12, db.Chapters.Count(c => c.SeriesId == seriesId && c.Wanted));
    }
}
