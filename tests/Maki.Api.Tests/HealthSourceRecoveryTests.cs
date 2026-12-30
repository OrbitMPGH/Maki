using Maki.Api.Jobs;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Notifications;
using Maki.Core.Sources;
using Maki.Data;
using Maki.Sources.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public class HealthSourceRecoveryTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Recovery_syncs_only_the_failing_source_mapping_and_queues_new_chapters()
    {
        var failingCalls = 0;
        var otherCalls = 0;

        var failingSource = new FakeSource
        {
            Name = "atsumaru",
            OnListChapters = _ =>
            {
                failingCalls++;
                return [new SourceChapter("atsumaru", "s-a", "c1", "1", 1m, null, "Ch 1", "en", null, "https://atsu.moe/1")];
            }
        };
        var otherSource = new FakeSource
        {
            Name = "mangafire",
            OnListChapters = _ =>
            {
                otherCalls++;
                return [new SourceChapter("mangafire", "s-m", "m1", "1", 1m, null, "Ch 1", "en", null, "https://mangafire.to/1")];
            }
        };

        var seriesId = _db.SeedSeries(
            monitor: NewChapterMonitorMode.All,
            mappings:
            [
                new SourceMapping
                {
                    SourceName = "atsumaru",
                    SourceSeriesId = "s-a",
                    Url = "https://atsu.moe/s-a",
                    Enabled = true,
                    LastError = "Rate limited"
                },
                new SourceMapping
                {
                    SourceName = "mangafire",
                    SourceSeriesId = "s-m",
                    Url = "https://mangafire.to/s-m",
                    Enabled = true,
                    LastError = null
                },
            ]);

        var browser = new StubIdleBrowser();
        var (provider, _, batches) = BuildServices([failingSource, otherSource], browser);
        using var _ = batches;
        await using var sp = provider;

        var recovery = new HealthSourceRecovery(
            sp, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<HealthSourceRecovery>.Instance);

        await recovery.RunAsync("atsumaru", CancellationToken.None);

        Assert.Equal(1, failingCalls);
        Assert.Equal(0, otherCalls);

        using var db = _db.NewContext();
        var failingMapping = db.SourceMappings.Single(m => m.SeriesId == seriesId && m.SourceName == "atsumaru");
        Assert.Null(failingMapping.LastError);
        Assert.Single(db.Chapters.Where(c => c.SeriesId == seriesId));
        Assert.Equal(1, db.DownloadQueue.Count(q => q.SeriesId == seriesId));
    }

    [Fact]
    public async Task Recovery_closes_idle_browsers_after_pass_when_queue_is_idle()
    {
        var failingSource = new FakeSource
        {
            Name = "mangafire",
            OnListChapters = _ =>
                [new SourceChapter("mangafire", "s-m", "m1", "1", 1m, null, "Ch 1", "en", null, "https://mangafire.to/1")]
        };

        _db.SeedSeries(
            monitor: NewChapterMonitorMode.None,
            mappings:
            [
                new SourceMapping
                {
                    SourceName = "mangafire",
                    SourceSeriesId = "s-m",
                    Url = "https://mangafire.to/s-m",
                    Enabled = true,
                    LastError = "Timeout"
                },
            ]);

        var browser = new StubIdleBrowser();
        var (provider, queue, batches) = BuildServices([failingSource], browser);
        using var _ = batches;
        await using var sp = provider;

        // Mark the download queue idle so ReleaseBrowsersIfIdleAsync is allowed to close browsers.
        Assert.Null(await queue.ClaimNextAsync(CancellationToken.None));
        Assert.False(queue.Busy);

        var recovery = new HealthSourceRecovery(
            sp, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<HealthSourceRecovery>.Instance);

        await recovery.RunAsync("mangafire", CancellationToken.None);

        Assert.Equal(1, browser.ReleaseCalls);
        Assert.Equal(TimeSpan.Zero, browser.LastIdleFor);
    }

    [Fact]
    public void BackgroundWorkProbe_reports_busy_while_source_recovery_is_queued_or_running()
    {
        var recovery = new HealthSourceRecovery(
            new ServiceCollection().BuildServiceProvider(),
            _db.ScopeFactory(),
            NullLogger<HealthSourceRecovery>.Instance);

        var gate = new ArtifactBuildGate(NullLogger<ArtifactBuildGate>.Instance);
        var queue = new DownloadQueueService(
            _db.ScopeFactory(), TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance);
        var upscaleQueue = new UpscaleQueue();
        var conversion = new PageConversionWorker(
            _db.ScopeFactory(), new FakeAppSettings(), NullLogger<PageConversionWorker>.Instance);
        var creditScan = new CreditScanWorker(
            _db.ScopeFactory(), new FakeAppSettings(), null!, null!, null!, conversion, null!, null!,
            NullLogger<CreditScanWorker>.Instance);

        var probe = new BackgroundWorkProbe(gate, queue, upscaleQueue, conversion, creditScan, recovery);

        Assert.False(recovery.IsBusy);
        Assert.False(probe.IsBusy);

        Assert.True(recovery.Enqueue("atsumaru"));
        Assert.True(recovery.IsBusy);
        Assert.True(probe.IsBusy);
    }

    private (ServiceProvider Provider, DownloadQueueService Queue, DownloadBatchNotifier Batches) BuildServices(
        ISource[] sources, IIdleBrowser browser)
    {
        var registry = new SourceRegistry(sources);
        var chapterLists = new SourceChapterListCache(
            TimeProvider.System, NullLogger<SourceChapterListCache>.Instance);
        var resolver = new ChapterSourceResolver(
            registry, Sources.AllEnabled, chapterLists, new SourceOrderService(registry, TestQuality.Create(registry)));
        var queue = new DownloadQueueService(
            _db.ScopeFactory(), TimeProvider.System, resolver,
            NullLogger<DownloadQueueService>.Instance);
        var batches = new DownloadBatchNotifier(
            new RecordingNotifications(), new RecordingInbox(), new TestLocalizer(), new TestUserLocaleResolver(),
            TimeProvider.System, NullLogger<DownloadBatchNotifier>.Instance);
        var settings = new FakeAppSettings();

        var services = new ServiceCollection();
        services.AddScoped(_ => _db.NewContext());
        services.AddSingleton(registry);
        services.AddSingleton(Sources.AllEnabled);
        services.AddSingleton(chapterLists);
        services.AddSingleton<IAppSettings>(settings);
        services.AddSingleton(new VolumeFirstSearches(TimeProvider.System));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(queue);
        services.AddSingleton<NotificationService>(new RecordingNotifications());
        services.AddSingleton<InboxService>(new RecordingInbox());
        services.AddSingleton(batches);
        services.AddSingleton<IMessageCatalog>(new TestLocalizer());
        services.AddSingleton<IUserLocaleResolver>(new TestUserLocaleResolver());
        services.AddSingleton(browser);
        services.AddScoped(sp => new TorrentUpgradeService(sp.GetRequiredService<MakiDbContext>(), null!, null!, null!,
            settings, TimeProvider.System, null!, NullLogger<TorrentUpgradeService>.Instance));
        services.AddScoped<VolumeFirstGate>();
        services.AddScoped<ChapterSyncService>();
        services.AddLogging();

        return (services.BuildServiceProvider(), queue, batches);
    }

    private sealed class StubIdleBrowser : IIdleBrowser
    {
        public string BrowserName => "Stub";
        public bool IsRunning => ReleaseCalls == 0;
        public int ReleaseCalls { get; private set; }
        public TimeSpan? LastIdleFor { get; private set; }

        public Task<bool> ReleaseIfIdleAsync(TimeSpan idleFor)
        {
            ReleaseCalls++;
            LastIdleFor = idleFor;
            return Task.FromResult(true);
        }

        public Task<bool> ReleaseIfEvictedAsync() => Task.FromResult(false);
    }
}
