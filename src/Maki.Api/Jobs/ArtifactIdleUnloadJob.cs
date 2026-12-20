namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class ArtifactIdleUnloadJob(
    CatalogueIndexCache catalogue, VectorIndexCache vectors, CoReadCache coRead, EaseCache ease, RecoGraphCache recoGraph,
    ReaderCohortCache cohorts, SourceChapterListCache chapterLists, ILogger<ArtifactIdleUnloadJob> logger, CoreIdleCleanup core,
    RecommendationService? recommendations = null, SimilarSeriesService? similarSeries = null, MangaBakaLocalStore? dump = null,
    EfQueryCache? queryCache = null, Services.Watermarks.WatermarkPages? watermarks = null, RabbitHoleService? rabbitHole = null,
    Func<int>? resolveIdleMinutes = null, Func<int>? resolveCoreIdleMinutes = null, IMemoryCache? memoryCache = null,
    SuwayomiMangaIdCache? suwayomiIds = null, SeriesReviewService? reviews = null,
    SourceMatchSearchCache? sourceMatchCache = null, ReaderRecapCache? readerRecap = null, SemanticRecommender? semantic = null) : IJob {
    public static readonly JobKey Key = new("artifact-idle-unload");
    public const string IdleMinutesVariable = "MAKI_ARTIFACT_IDLE_MINUTES";
    public const string VectorIdleMinutesVariable = "MAKI_VECTOR_IDLE_MINUTES";
    public const string CoreIdleMinutesVariable = "MAKI_CORE_IDLE_MINUTES";
    private const int DefaultIdleMinutes = 1;
    private const int DefaultVectorIdleMinutes = 1;
    private const int DefaultCoreIdleMinutes = 2;
    private static readonly TimeSpan PoolIdleWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan InteractivePoolIdleWindow = TimeSpan.FromHours(2);
    internal static readonly TimeSpan DumpPageCacheIdleWindow = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan WatermarkTemplateIdleWindow = TimeSpan.FromMinutes(15);
    public Task Execute(IJobExecutionContext context) {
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
        if (minutes > 0) {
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
            var cacheIdle = TimeSpan.FromMinutes(Math.Max(minutes, DefaultCoreIdleMinutes));
            released += dump?.ReleaseDetailCacheIfIdle(cacheIdle) == true ? 1 : 0;
            released += semantic?.ReleaseIdleTagTables(cacheIdle) == true ? 1 : 0;
            var dumpIdle = TimeSpan.FromMinutes(Math.Max(minutes, DumpPageCacheIdleWindow.TotalMinutes));
            if (dump?.DropScanCacheIfIdle(dumpIdle) == true)
                logger.LogDebug("Dropped idle MangaBaka dump page cache after {Minutes:F0} minute(s)", dumpIdle.TotalMinutes);
            // Small (about half a megabyte a stamp), so it never asks for the collect below on its own.
            if (watermarks?.ForgetTemplatesIfIdle(TimeSpan.FromMinutes(Math.Max(minutes, WatermarkTemplateIdleWindow.TotalMinutes))) == true)
                logger.LogDebug("Dropped idle watermark templates");
            suwayomiIds?.ReleaseIfIdle(poolIdle);
            readerRecap?.ReleaseIfIdle(poolIdle);
        }
        if (vectorMinutes > 0) released += vectors.ReleaseIfIdle(TimeSpan.FromMinutes(vectorMinutes)) ? 1 : 0;
        var collectRequested = released > 0 || queriesEvicted >= EfQueryCache.MinEvictionsToCollect;
        var (collected, sqlitePoolsCleared) = core.Run(coreEnabled, coreIdleFor, collectRequested, designTimeEvicted > 0);
        if (collected) {
            cache.Collected(queriesEvicted);
            logger.LogDebug(
                "Released {Count} idle discovery artifact(s), {Queries} compiled EF Core quer(ies), sqlitePoolsCleared={SqlitePoolsCleared}",
                released, queriesEvicted, sqlitePoolsCleared);
        }
        return Task.CompletedTask;
    }

    internal static int Resolve(string? value) => IdleWindow.Resolve(value, DefaultIdleMinutes);
    internal static int ResolveVector(string? value) => IdleWindow.Resolve(value, DefaultVectorIdleMinutes);
    internal static int ResolveCore(string? value) => IdleWindow.Resolve(value, DefaultCoreIdleMinutes);
}
