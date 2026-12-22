using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Core.Sources;
using Maki.Data;
using Maki.Metadata.Catalogue;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.ReaderCohorts;
using Maki.Metadata.RecoGraph;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

using Maki.Api.Tests;

namespace Maki.Api.Startup.Tests;

[Collection(ConfigDirCollection.Name)]
public sealed class CoreIdleCleanupTests
{
    [Fact]
    public void AppIdleActivity_tracks_in_flight_duration_and_claims_cleanup_once_after_quiet_window()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var activity = new AppIdleActivity(clock);
        var window = TimeSpan.FromMinutes(2);

        Assert.False(activity.UsedWithin(window));
        Assert.False(activity.HasPendingCleanup);
        Assert.False(activity.TryClaimIdleCleanup(window));

        // A long-running request lasting past the idle window must remain active until EndRequest().
        activity.BeginRequest();
        Assert.True(activity.HasInFlightRequests);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.True(activity.UsedWithin(window));
        Assert.False(activity.IsQuiet(window));
        Assert.False(activity.TryClaimIdleCleanup(window));

        activity.EndRequest();
        Assert.False(activity.HasInFlightRequests);
        Assert.True(activity.UsedWithin(window));

        clock.Advance(TimeSpan.FromSeconds(119));
        Assert.True(activity.UsedWithin(window));
        Assert.False(activity.TryClaimIdleCleanup(window));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(activity.IsQuiet(window));
        Assert.True(activity.TryClaimIdleCleanup(window));
        Assert.False(activity.HasPendingCleanup);
        Assert.False(activity.TryClaimIdleCleanup(window));

        // A new visit re-arms cleanup.
        activity.BeginRequest();
        activity.EndRequest();
        Assert.True(activity.HasPendingCleanup);
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(activity.TryClaimIdleCleanup(window));
    }

    [Fact]
    public void AppIdleActivity_in_flight_polls_block_collection_while_running_without_rearming_cleanup()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var activity = new AppIdleActivity(clock);
        var window = TimeSpan.FromMinutes(2);

        activity.BeginInFlight();
        Assert.True(activity.HasInFlightRequests);
        Assert.False(activity.HasPendingCleanup);
        Assert.False(activity.IsQuiet(window));

        activity.EndInFlight();
        Assert.False(activity.HasInFlightRequests);
        Assert.False(activity.HasPendingCleanup);
        Assert.True(activity.IsQuiet(window));
    }

    [Theory]
    [InlineData("/initialize.json", RequestTrackingMode.InFlightOnly)]
    [InlineData("/api/v1/inbox/unread-count", RequestTrackingMode.InFlightOnly)]
    [InlineData("/api/v1/system/memory", RequestTrackingMode.Bypass)]
    [InlineData("/api/v1/logs/live", RequestTrackingMode.Bypass)]
    [InlineData("/api/v1/health/scheduled/DEFAULT/artifact-idle-unload/run", RequestTrackingMode.Bypass)]
    [InlineData("/api/v1/series", RequestTrackingMode.TrackActivity)]
    [InlineData("/api/v1/health", RequestTrackingMode.TrackActivity)]
    public void AppIdleActivity_classifies_probes_polls_and_user_paths(string path, RequestTrackingMode expected)
    {
        Assert.Equal(expected, AppIdleActivity.ClassifyPath(new PathString(path)));
    }

    [Fact]
    public async Task Idle_job_clears_sqlite_pools_and_collects_once_after_core_visit_goes_quiet()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var activity = new AppIdleActivity(clock);
        using var cache = new EfQueryCache(TimeSpan.FromMinutes(20));
        var sharedCollects = 0;
        var idleCollects = 0;
        var trims = 0;
        var poolClears = 0;

        var job = BuildJob(
            cache,
            activity,
            collect: () => sharedCollects++,
            collectIdle: () => idleCollects++,
            trim: () => trims++,
            clearSqlitePools: () =>
            {
                poolClears++;
                return true;
            },
            resolveIdleMinutes: () => 1,
            resolveCoreIdleMinutes: () => 2,
            isBackgroundBusy: () => false,
            readTrimmableBytes: () => 0);

        activity.BeginRequest();
        activity.EndRequest();

        // Active / within 2-minute Core window (e.g. reading a page for 60s): must not collect or clear.
        clock.Advance(TimeSpan.FromSeconds(60));
        await job.Execute(null!);
        Assert.Equal(0, poolClears);
        Assert.Equal(0, idleCollects);
        Assert.Equal(0, sharedCollects);
        Assert.Equal(0, trims);

        // Quiet for full 2-minute window: clears pools and runs idle collect once.
        clock.Advance(TimeSpan.FromSeconds(60));
        await job.Execute(null!);
        Assert.Equal(1, poolClears);
        Assert.Equal(1, idleCollects);
        Assert.Equal(0, sharedCollects);
        Assert.Equal(0, trims);

        // Notification bell poll on untouched tab does not re-arm cleanup.
        activity.BeginInFlight();
        activity.EndInFlight();
        clock.Advance(TimeSpan.FromMinutes(5));
        await job.Execute(null!);
        Assert.Equal(1, idleCollects);
    }

    [Fact]
    public async Task Idle_job_skips_collect_when_a_request_arrives_between_pool_clear_and_claim()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var activity = new AppIdleActivity(clock);
        using var cache = new EfQueryCache(TimeSpan.FromMinutes(20));
        var idleCollects = 0;

        var job = BuildJob(
            cache,
            activity,
            collect: () => { },
            collectIdle: () => idleCollects++,
            trim: () => { },
            clearSqlitePools: () =>
            {
                // Simulate a new request arriving mid-tick right before the claim.
                activity.BeginRequest();
                return true;
            },
            resolveIdleMinutes: () => 1,
            resolveCoreIdleMinutes: () => 2,
            isBackgroundBusy: () => false,
            readTrimmableBytes: () => 0);

        activity.BeginRequest();
        activity.EndRequest();
        clock.Advance(TimeSpan.FromMinutes(3));

        await job.Execute(null!);

        Assert.Equal(0, idleCollects);
        Assert.True(activity.HasPendingCleanup);
        activity.EndRequest();
    }

    [Fact]
    public async Task Idle_job_holds_pool_clear_collect_and_trim_while_background_work_is_busy()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var activity = new AppIdleActivity(clock);
        using var cache = new EfQueryCache(TimeSpan.FromMinutes(20));
        var busy = true;
        var idleCollects = 0;
        var trims = 0;
        var poolClears = 0;

        var job = BuildJob(
            cache,
            activity,
            collect: () => { },
            collectIdle: () => idleCollects++,
            trim: () => trims++,
            clearSqlitePools: () =>
            {
                poolClears++;
                return true;
            },
            resolveIdleMinutes: () => 1,
            resolveCoreIdleMinutes: () => 2,
            isBackgroundBusy: () => busy,
            readTrimmableBytes: () => CoreIdleCleanup.IdleNativeTrimThresholdBytes * 2);

        activity.BeginRequest();
        activity.EndRequest();
        clock.Advance(TimeSpan.FromMinutes(5));

        await job.Execute(null!);
        Assert.Equal(0, poolClears);
        Assert.Equal(0, idleCollects);
        Assert.Equal(0, trims);
        Assert.True(activity.HasPendingCleanup);

        // Once background work finishes, the next quiet tick performs cleanup.
        busy = false;
        await job.Execute(null!);
        Assert.Equal(1, poolClears);
        Assert.Equal(1, idleCollects);
    }

    [Fact]
    public async Task Idle_job_trims_native_slack_on_cooldown_without_blocking_collect()
    {
        SqlitePragmaInterceptor.ClearIdlePools();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var activity = new AppIdleActivity(clock);
        using var cache = new EfQueryCache(TimeSpan.FromMinutes(20));
        var collects = 0;
        var trims = 0;

        var job = BuildJob(
            cache,
            activity,
            collect: () => collects++,
            collectIdle: () => collects++,
            trim: () => trims++,
            clearSqlitePools: () => false,
            resolveIdleMinutes: () => 1,
            resolveCoreIdleMinutes: () => 2,
            isBackgroundBusy: () => false,
            readTrimmableBytes: () => CoreIdleCleanup.IdleNativeTrimThresholdBytes + 1);

        await job.Execute(null!);
        Assert.Equal(0, collects);
        Assert.Equal(1, trims);

        // Within the 5-minute cooldown, does not churn NativeHeap.Trim() every minute.
        clock.Advance(TimeSpan.FromMinutes(1));
        await job.Execute(null!);
        Assert.Equal(1, trims);

        clock.Advance(CoreIdleCleanup.BackgroundTrimCooldown);
        await job.Execute(null!);
        Assert.Equal(2, trims);
    }

    [Fact]
    public void CoreIdleCleanup_tracks_heap_drops_and_collects_idle_growth_even_within_trim_cooldown()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var activity = new AppIdleActivity(clock);
        long heap = 90L * 1024 * 1024;
        var idleCollects = 0;
        var trims = 0;

        var cleanup = new CoreIdleCleanup(
            NullLogger<CoreIdleCleanup>.Instance,
            activity: activity,
            collect: () => { },
            collectIdle: () =>
            {
                idleCollects++;
                heap = 57L * 1024 * 1024;
            },
            trim: () => trims++,
            clearSqlitePools: () => false,
            isBackgroundBusy: () => false,
            readTrimmableBytes: () => 4L * 1024 * 1024,
            resetUpscalePools: () => { },
            readManagedHeapBytes: () => heap);

        // Tick 1 establishes baseline at 90 MiB and claims the native trim cooldown.
        cleanup.Run(coreEnabled: true, TimeSpan.FromMinutes(2), collectRequested: false, designTimeEvicted: false);
        Assert.Equal(0, idleCollects);
        Assert.Equal(1, trims);

        // A natural GC drops the heap to 57 MiB; the baseline must lower too instead of staying pinned at 90 MiB.
        heap = 57L * 1024 * 1024;
        clock.Advance(TimeSpan.FromMinutes(1));
        cleanup.Run(coreEnabled: true, TimeSpan.FromMinutes(2), collectRequested: false, designTimeEvicted: false);
        Assert.Equal(0, idleCollects);

        // Background growth of +32.5 MiB within the trim cooldown must still trigger idle collection immediately.
        heap = (long)(89.5 * 1024 * 1024);
        var (collected, _) = cleanup.Run(coreEnabled: true, TimeSpan.FromMinutes(2), collectRequested: false, designTimeEvicted: false);
        Assert.True(collected);
        Assert.Equal(1, idleCollects);
    }

    [Fact]
    public async Task Idle_job_skips_core_cleanup_when_disabled()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var activity = new AppIdleActivity(clock);
        using var cache = new EfQueryCache(TimeSpan.FromMinutes(20));
        var collects = 0;
        var trims = 0;
        var poolClears = 0;

        var job = BuildJob(
            cache,
            activity,
            collect: () => collects++,
            collectIdle: () => collects++,
            trim: () => trims++,
            clearSqlitePools: () =>
            {
                poolClears++;
                return true;
            },
            resolveIdleMinutes: () => 1,
            resolveCoreIdleMinutes: () => 0,
            isBackgroundBusy: () => false,
            readTrimmableBytes: () => CoreIdleCleanup.IdleNativeTrimThresholdBytes * 4);

        activity.BeginRequest();
        activity.EndRequest();
        clock.Advance(TimeSpan.FromHours(1));
        await job.Execute(null!);

        Assert.Equal(0, poolClears);
        Assert.Equal(0, collects);
        Assert.Equal(0, trims);
        Assert.True(activity.HasPendingCleanup);
    }

    [Fact]
    public void SqlitePragmaInterceptor_tracks_pooled_handles_and_clears_idle_pools_safely()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"maki-pool-idle-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<MakiDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;

        try
        {
            SqlitePragmaInterceptor.ClearIdlePools();

            using (var db = new MakiDbContext(options))
            {
                db.Database.OpenConnection();
            }

            Assert.True(SqlitePragmaInterceptor.HandlesConfiguredSinceClear >= 1);
            Assert.True(SqlitePragmaInterceptor.ClearIdlePools());
            Assert.Equal(0, SqlitePragmaInterceptor.HandlesConfiguredSinceClear);
            Assert.False(SqlitePragmaInterceptor.ClearIdlePools());

            // Subsequent query opens cleanly and receives pragmas on the new handle.
            using (var db = new MakiDbContext(options))
            {
                db.Database.OpenConnection();
                using var cmd = db.Database.GetDbConnection().CreateCommand();
                cmd.CommandText = "PRAGMA cache_size;";
                Assert.Equal(-4000L, Convert.ToInt64(cmd.ExecuteScalar()));
            }
        }
        finally
        {
            SqlitePragmaInterceptor.ClearIdlePools();
            try
            {
                if (File.Exists(dbPath))
                {
                    File.Delete(dbPath);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task Booting_an_up_to_date_database_evicts_design_time_model_and_clears_abandoned_migration_lock()
    {
        var configDir = Path.Combine(Path.GetTempPath(), $"maki-startup-skip-{Guid.NewGuid():N}");
        Directory.CreateDirectory(configDir);
        var previousConfig = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR");
        Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", configDir);
        try
        {
            // Pre-create and migrate the database outside WebApplicationFactory so the host boot
            // below is the first SqliteStartup.Prepare call for this directory (AloneAtStart=true)
            // against an already up-to-date database with a stale __EFMigrationsLock row.
            var dbPath = Path.Combine(configDir, "maki.db");
            TestMigrations.WriteHeadDatabaseFile(dbPath);
            var options = new DbContextOptionsBuilder<MakiDbContext>()
                .UseSqlite($"Data Source={dbPath};Pooling=False")
                .Options;
            using (var seed = new MakiDbContext(options))
            {
                var staleAt = DateTimeOffset.UtcNow.AddMinutes(-10);
                var literal = seed.GetService<IRelationalTypeMappingSource>()
                    .FindMapping(typeof(DateTimeOffset))!
                    .GenerateSqlLiteral(staleAt);
                #pragma warning disable EF1003
                await seed.Database.ExecuteSqlRawAsync(
                    "INSERT INTO \"__EFMigrationsLock\" (\"Id\", \"Timestamp\") VALUES (1, " + literal + ")");
                #pragma warning restore EF1003
            }

            // Boot the real host against the up-to-date DB: skips Migrate(), keeps only the
            // runtime model in EfQueryCache, and still clears the abandoned lock row.
            using var host = ConfigDirCollection.CreateQuietFactory();
            using var client = host.CreateClient();
            Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/initialize.json")).StatusCode);

            Assert.DoesNotContain(EfQueryCache.Shared.Keys, k => k is MakiModelCacheKey { DesignTime: true });
            Assert.Contains(EfQueryCache.Shared.Keys, k => k is MakiModelCacheKey { DesignTime: false });

            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var locks = db.Database
                .SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM \"__EFMigrationsLock\"")
                .AsEnumerable()
                .Single();
            Assert.Equal(0, locks);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", previousConfig);
            SqlitePragmaInterceptor.ClearIdlePools();
            try
            {
                Directory.Delete(configDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static ArtifactIdleUnloadJob BuildJob(
        EfQueryCache cache,
        AppIdleActivity activity,
        Action collect,
        Action collectIdle,
        Action trim,
        Func<bool> clearSqlitePools,
        Func<int> resolveIdleMinutes,
        Func<int> resolveCoreIdleMinutes,
        Func<bool> isBackgroundBusy,
        Func<long?> readTrimmableBytes)
    {
        var staging = Path.GetTempPath();
        var dump = new MangaBakaDumpOptions("", staging);
        return new ArtifactIdleUnloadJob(
            new CatalogueIndexCache(dump, NullLogger<CatalogueIndexCache>.Instance),
            new VectorIndexCache(
                new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base),
                dump,
                NullLogger<VectorIndexCache>.Instance),
            new CoReadCache(new CoReadOptions("", staging), NullLogger<CoReadCache>.Instance),
            new EaseCache(new EaseOptions(""), NullLogger<EaseCache>.Instance),
            new RecoGraphCache(new RecoGraphOptions("", staging), NullLogger<RecoGraphCache>.Instance),
            new ReaderCohortCache(new ReaderCohortOptions("", staging), NullLogger<ReaderCohortCache>.Instance),
            new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
            NullLogger<ArtifactIdleUnloadJob>.Instance,
            new CoreIdleCleanup(
                NullLogger<CoreIdleCleanup>.Instance,
                activity: activity,
                collect: collect,
                collectIdle: collectIdle,
                trim: trim,
                clearSqlitePools: clearSqlitePools,
                isBackgroundBusy: isBackgroundBusy,
                readTrimmableBytes: readTrimmableBytes),
            queryCache: cache,
            resolveIdleMinutes: resolveIdleMinutes,
            resolveCoreIdleMinutes: resolveCoreIdleMinutes);
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long GetTimestamp() => _now.UtcTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
