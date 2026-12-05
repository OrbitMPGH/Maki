using Maki.Api.Services;
using Maki.Core.Io;
using Maki.Core.Quality;
using Maki.Core.Sources;
using Maki.Data;
using Maki.Metadata.Catalogue;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.ReaderCohorts;
using Maki.Metadata.RecoGraph;
using Maki.Sources.Suwayomi;
using Microsoft.Extensions.Caching.Memory;
using Quartz;

namespace Maki.Api.Jobs;

/// <summary>
/// Gives back the memory the discovery artifacts hold once nothing has read them for a while.
///
/// <para>
/// Measured on a 126,865-row catalogue, as live bytes: the catalogue indexes are 33.5 MB, the
/// co-read graph 30.1 MB, the reader cohorts 6.5 MB and the co-recommendation graph 4.7 MB, and
/// releasing all four gave back 74.2 MB of managed heap and 71.9 MB of RSS. So an instance nobody
/// is browsing was holding ~72 MB it had no use for. That matters because this ships to NAS
/// hardware where 8 GB is common and Maki sitting at most of a gigabyte is not something a user can
/// shrug off.
/// </para>
///
/// <para>
/// Quoted as LIVE bytes on purpose. Each artifact's RSS delta as it loads is larger — 52 MB for the
/// catalogue indexes rather than 33.5 — because that figure includes the heap the build churned
/// through on the way, which is not memory the unload can hand back.
/// </para>
///
/// <para>
/// The price is the reload on the next read. The window was thirty minutes when that meant nine
/// seconds of rebuilding the catalogue indexes, then ten. It is one minute since the vector index,
/// the catalogue indexes and the co-read graph reload from mapped snapshots: measured on the real
/// catalogue, 0.04 to 0.17 s per artifact, against an instance holding a visit's memory for ten
/// minutes or more after it. <c>MAKI_ARTIFACT_IDLE_MINUTES=0</c> keeps everything loaded forever,
/// which is what a machine with RAM to spare wants.
/// </para>
///
/// <para>
/// The search vectors go too, on their own window (<c>MAKI_VECTOR_IDLE_MINUTES</c>, default 1). They
/// were originally left out on the grounds that every recommendation and every search needs them,
/// and later given a longer window because a rebuild read every vector BLOB. The snapshot reload
/// (about 0.1 s) took that reason away; the separate variable stays so a search-heavy install can
/// keep them longer than the rest.
/// </para>
/// </summary>
[DisallowConcurrentExecution]
public class ArtifactIdleUnloadJob(
    CatalogueIndexCache catalogue,
    VectorIndexCache vectors,
    CoReadCache coRead,
    EaseCache ease,
    RecoGraphCache recoGraph,
    ReaderCohortCache cohorts,
    SourceChapterListCache chapterLists,
    ILogger<ArtifactIdleUnloadJob> logger,
    RecommendationService? recommendations = null,
    SimilarSeriesService? similarSeries = null,
    MangaBakaLocalStore? dump = null,
    EfQueryCache? queryCache = null,
    Services.Watermarks.WatermarkPages? watermarks = null,
    Action? collect = null,
    RabbitHoleService? rabbitHole = null,
    AppIdleActivity? activity = null,
    BackgroundWorkProbe? background = null,
    Action? collectIdle = null,
    Action? trim = null,
    Func<bool>? clearSqlitePools = null,
    Func<int>? resolveIdleMinutes = null,
    Func<int>? resolveCoreIdleMinutes = null,
    Func<bool>? isBackgroundBusy = null,
    Func<long?>? readTrimmableBytes = null,
    IMemoryCache? memoryCache = null,
    SuwayomiMangaIdCache? suwayomiIds = null,
    SeriesReviewService? reviews = null,
    SourceMatchSearchCache? sourceMatchCache = null,
    ReaderRecapCache? readerRecap = null,
    ScoreStandings? scoreStandings = null,
    Action? resetUpscalePools = null) : IJob
{
    public static readonly JobKey Key = new("artifact-idle-unload");

    public const string IdleMinutesVariable = "MAKI_ARTIFACT_IDLE_MINUTES";

    public const string VectorIdleMinutesVariable = "MAKI_VECTOR_IDLE_MINUTES";

    public const string CoreIdleMinutesVariable = "MAKI_CORE_IDLE_MINUTES";

    private const int DefaultIdleMinutes = 1;

    private const int DefaultVectorIdleMinutes = 1;

    /// <summary>Longer than a single-page reading pause so active readers are not stalled.</summary>
    private const int DefaultCoreIdleMinutes = 2;

    private static readonly TimeSpan PoolIdleWindow = TimeSpan.FromMinutes(15);

    /// <summary>Above the client's one-hour staleTime, so a Discover feed is never reset under a reader.</summary>
    private static readonly TimeSpan InteractivePoolIdleWindow = TimeSpan.FromHours(2);

    /// <summary>Quiet period before dropping OS page cache accumulated on <c>mangabaka.db</c> by searches and lookups.</summary>
    internal static readonly TimeSpan DumpPageCacheIdleWindow = TimeSpan.FromMinutes(30);

    /// <summary>Quiet period before the watermark templates a page clean loaded are dropped.</summary>
    internal static readonly TimeSpan WatermarkTemplateIdleWindow = TimeSpan.FromMinutes(15);

    /// <summary>Minimum interval between background-triggered SQLite pool clears or lightweight trims.</summary>
    internal static readonly TimeSpan BackgroundTrimCooldown = TimeSpan.FromMinutes(5);

    /// <summary>Minimum unpurged native allocator slack before an idle tick triggers a lightweight trim.</summary>
    internal const long IdleNativeTrimThresholdBytes = 2 * 1024 * 1024;

    public Task Execute(IJobExecutionContext context)
    {
        // Not an artifact, but the same kind of leftover: chapter lists the scout and measure
        // passes fetched, kept past their five-minute life until the cache filled up.
        chapterLists.DropExpired();
        TorrentUpgradeService.DropExpiredVolumeMaps(DateTimeOffset.UtcNow);
        SourceCatalog.DropAllExpired();
        sourceMatchCache?.DropExpired();
        reviews?.DropExpired();
        // Compact(0) scans and evicts only already-expired IMemoryCache entries (zero live eviction).
        (memoryCache as MemoryCache)?.Compact(0);

        // EF Core's compiled queries left unused past their window (EfQueryCache). The background
        // jobs query every 15 s, so this is swept on every tick rather than when the app is idle.
        var cache = queryCache ?? EfQueryCache.Shared;
        var designTimeEvicted = cache.EvictDesignTimeModels();
        var queriesEvicted = cache.Sweep();

        var minutes = (resolveIdleMinutes ?? (() => Resolve(Environment.GetEnvironmentVariable(IdleMinutesVariable))))();
        var vectorMinutes = ResolveVector(Environment.GetEnvironmentVariable(VectorIdleMinutesVariable));
        var coreMinutes = (resolveCoreIdleMinutes ?? (() => ResolveCore(Environment.GetEnvironmentVariable(CoreIdleMinutesVariable))))();
        var coreEnabled = minutes > 0 && coreMinutes > 0;
        var coreIdleFor = TimeSpan.FromMinutes(Math.Max(minutes, coreMinutes));
        var released = 0;
        if (minutes > 0)
        {
            var idleFor = TimeSpan.FromMinutes(minutes);
            released += catalogue.ReleaseIfIdle(idleFor) ? 1 : 0;
            released += coRead.ReleaseIfIdle(idleFor) ? 1 : 0;
            released += ease.ReleaseIfIdle(idleFor) ? 1 : 0;
            released += recoGraph.ReleaseIfIdle(idleFor) ? 1 : 0;
            released += cohorts.ReleaseIfIdle(idleFor) ? 1 : 0;
            var poolIdle = TimeSpan.FromMinutes(Math.Max(minutes, PoolIdleWindow.TotalMinutes));
            var interactivePoolIdle = TimeSpan.FromMinutes(Math.Max(minutes, InteractivePoolIdleWindow.TotalMinutes));
            released += (recommendations?.ReleaseIdlePools(poolIdle, interactivePoolIdle) ?? 0) > 0 ? 1 : 0;
            released += (similarSeries?.ReleaseIdle(poolIdle) ?? 0) > 0 ? 1 : 0;
            released += (rabbitHole?.ReleaseIdle(poolIdle) ?? 0) > 0 ? 1 : 0;
            var dumpIdle = TimeSpan.FromMinutes(Math.Max(minutes, DumpPageCacheIdleWindow.TotalMinutes));
            if (dump?.DropScanCacheIfIdle(dumpIdle) == true)
            {
                logger.LogDebug("Dropped idle MangaBaka dump page cache after {Minutes:F0} minute(s)", dumpIdle.TotalMinutes);
            }

            // Small (about half a megabyte a stamp), so it never asks for the collect below on its own.
            if (watermarks?.ForgetTemplatesIfIdle(TimeSpan.FromMinutes(Math.Max(minutes, WatermarkTemplateIdleWindow.TotalMinutes))) == true)
            {
                logger.LogDebug("Dropped idle watermark templates");
            }

            suwayomiIds?.ReleaseIfIdle(poolIdle);
            readerRecap?.ReleaseIfIdle(poolIdle);
            scoreStandings?.ReleaseIfIdle(poolIdle);
        }

        if (vectorMinutes > 0)
        {
            released += vectors.ReleaseIfIdle(TimeSpan.FromMinutes(vectorMinutes)) ? 1 : 0;
        }

        var backgroundBusy = (isBackgroundBusy ?? (background is not null ? () => background.IsBusy : null))?.Invoke() == true;
        var httpQuiet = activity is null || activity.IsQuiet(coreIdleFor);
        var coreCleanupCandidate = coreEnabled && !backgroundBusy && httpQuiet && activity?.HasPendingCleanup == true;
        var artifactOrQueryCollect = released > 0
            || queriesEvicted >= EfQueryCache.MinEvictionsToCollect
            || (coreEnabled && !backgroundBusy && httpQuiet && designTimeEvicted > 0);

        var sqlitePoolsCleared = false;
        var backgroundTrimClaimed = false;
        var canTouchSqlitePool = coreEnabled && !backgroundBusy && httpQuiet && (activity is not null || clearSqlitePools is not null);
        if (canTouchSqlitePool)
        {
            var clearPools = clearSqlitePools ?? SqlitePragmaInterceptor.ClearIdlePools;
            if (coreCleanupCandidate || artifactOrQueryCollect)
            {
                sqlitePoolsCleared = clearPools();
            }
            else if (SqlitePragmaInterceptor.HandlesConfiguredSinceClear > 1
                && (activity is null || activity.TryClaimBackgroundTrim(BackgroundTrimCooldown)))
            {
                sqlitePoolsCleared = clearPools();
                backgroundTrimClaimed = sqlitePoolsCleared;
            }
        }

        // Re-check quietness and atomically claim Core cleanup right before collecting so an HTTP
        // request arriving mid-tick is never stalled behind a blocking compaction.
        var coreIdleCollect = coreCleanupCandidate && activity!.TryClaimIdleCleanup(coreIdleFor);
        if (coreEnabled && !backgroundBusy && httpQuiet)
        {
            // Release UpscaleDetector's LOH tile/FFT pools once traffic and background workers are quiet.
            (resetUpscalePools ?? UpscaleDetector.ResetPools)();
        }

        if (artifactOrQueryCollect || coreIdleCollect)
        {
            // Dropping the references only frees managed heap; without this the process keeps every
            // page and the number an operator actually watches does not move. Measured on a real
            // instance: the catalogue indexes unloaded and RSS sat at 459 MB for a further nine
            // minutes, then drifted UP. Collecting here recovers them.
            //
            // A forced blocking compaction is normally the wrong tool, and it is the right one
            // here for a reason specific to this job: it runs only when something was actually
            // released, which by definition means the instance has been idle for the whole window,
            // so there is no request to stall. The large object heap needs asking separately - it
            // is not compacted by default, and these artifacts are mostly large arrays. Aggressive
            // also decommits the freed regions instead of keeping them for reuse: 127 MB less RSS
            // right after an unload than Forced, measured on WSL2, back to the fresh-start level.
            if (coreIdleCollect || (sqlitePoolsCleared && !backgroundBusy && httpQuiet))
            {
                (collectIdle ?? collect ?? NativeHeap.CollectFullyAndTrim)();
            }
            else
            {
                (collect ?? NativeHeap.CollectAndTrim)();
            }

            cache.Collected(queriesEvicted);
            logger.LogDebug(
                "Released {Count} idle discovery artifact(s), {Queries} compiled EF Core quer(ies), sqlitePoolsCleared={SqlitePoolsCleared}",
                released,
                queriesEvicted,
                sqlitePoolsCleared);
        }
        else if (coreEnabled && !backgroundBusy && httpQuiet)
        {
            var trimmable = (readTrimmableBytes ?? (() => NativeHeap.Read()?.TrimmableBytes))();
            var slackExceedsThreshold = (activity is not null || readTrimmableBytes is not null)
                && trimmable >= IdleNativeTrimThresholdBytes;
            var shouldTrim = sqlitePoolsCleared
                || (slackExceedsThreshold
                    && (backgroundTrimClaimed || activity is null || activity.TryClaimBackgroundTrim(BackgroundTrimCooldown)));
            if (shouldTrim)
            {
                (trim ?? NativeHeap.Trim)();
                logger.LogDebug(
                    "Trimmed idle native heap (sqlitePoolsCleared={SqlitePoolsCleared}, trimmableBytes={TrimmableBytes})",
                    sqlitePoolsCleared,
                    trimmable);
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Minutes of idleness before an artifact goes. Zero disables the unload; anything unparseable
    /// or negative falls back to the default rather than being read as "never", since a typo in an
    /// environment variable should not silently pin a hundred megabytes.
    /// </summary>
    internal static int Resolve(string? value) => IdleWindow.Resolve(value, DefaultIdleMinutes);

    /// <summary>The same for the search vectors, which keep their own variable.</summary>
    internal static int ResolveVector(string? value) => IdleWindow.Resolve(value, DefaultVectorIdleMinutes);

    /// <summary>The same for Core idle SQLite pool release and heap compaction.</summary>
    internal static int ResolveCore(string? value) => IdleWindow.Resolve(value, DefaultCoreIdleMinutes);
}
