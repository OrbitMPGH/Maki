using Maki.Core.Io;
using Maki.Core.Quality;
using Maki.Data;

namespace Maki.Api.Services;

/// <summary>
/// The Core half of <see cref="Jobs.ArtifactIdleUnloadJob"/>'s tick. Once user requests and
/// background workers are quiet for the Core window it clears idle pooled SQLite handles, resets
/// <see cref="UpscaleDetector"/>'s pools, and picks the idle collect, the shared collect or a
/// cooldown-gated trim. The constructor's delegates are test seams; unset, each calls the real thing.
/// </summary>
public sealed class CoreIdleCleanup(
    ILogger<CoreIdleCleanup> logger,
    AppIdleActivity? activity = null,
    BackgroundWorkProbe? background = null,
    Action? collect = null,
    Action? collectIdle = null,
    Action? trim = null,
    Func<bool>? clearSqlitePools = null,
    Func<bool>? isBackgroundBusy = null,
    Func<long?>? readTrimmableBytes = null,
    Action? resetUpscalePools = null,
    Func<long>? readManagedHeapBytes = null)
{
    /// <summary>Minimum interval between background-triggered SQLite pool clears or lightweight trims.</summary>
    internal static readonly TimeSpan BackgroundTrimCooldown = TimeSpan.FromMinutes(2);

    /// <summary>Minimum interval between background-only managed heap growth collections.</summary>
    internal static readonly TimeSpan BackgroundHeapCollectCooldown = TimeSpan.FromMinutes(2);

    /// <summary>Minimum unpurged native allocator slack before an idle tick triggers a lightweight trim.</summary>
    internal const long IdleNativeTrimThresholdBytes = 2 * 1024 * 1024;

    /// <summary>Minimum managed heap growth since the last idle collect before background-only allocations trigger a quiet collect.</summary>
    internal const long IdleManagedGrowthThresholdBytes = 8 * 1024 * 1024;

    private long _lastCollectedHeapBytes;

    /// <param name="coreEnabled">Both the artifact and the Core idle windows are switched on.</param>
    /// <param name="coreIdleFor">How long requests must have been quiet.</param>
    /// <param name="collectRequested">The caller released something, or enough compiled queries expired to be worth a collect.</param>
    /// <param name="designTimeEvicted">EF design-time models went this tick, worth a collect only once Core is quiet.</param>
    /// <returns>Whether a collect ran, and whether SQLite pools were cleared.</returns>
    public (bool Collected, bool SqlitePoolsCleared) Run(
        bool coreEnabled, TimeSpan coreIdleFor, bool collectRequested, bool designTimeEvicted)
    {
        var backgroundBusy = (isBackgroundBusy ?? (background is not null ? () => background.IsBusy : null))?.Invoke() == true;
        var httpQuiet = activity is null || activity.IsQuiet(coreIdleFor);
        var coreCleanupCandidate = coreEnabled && !backgroundBusy && httpQuiet && activity?.HasPendingCleanup == true;
        var artifactOrQueryCollect = collectRequested
            || (coreEnabled && !backgroundBusy && httpQuiet && designTimeEvicted);

        var readHeap = readManagedHeapBytes ?? (() => GC.GetTotalMemory(forceFullCollection: false));
        var lastHeap = Volatile.Read(ref _lastCollectedHeapBytes);
        var currentHeap = readHeap();
        var backgroundHeapGrew = coreEnabled && !backgroundBusy && httpQuiet
            && lastHeap > 0
            && currentHeap - lastHeap >= IdleManagedGrowthThresholdBytes;

        var sqlitePoolsCleared = false;
        var backgroundTrimClaimed = false;
        var canTouchSqlitePool = coreEnabled && !backgroundBusy && httpQuiet && (activity is not null || clearSqlitePools is not null);
        if (canTouchSqlitePool)
        {
            var clearPools = clearSqlitePools ?? SqlitePragmaInterceptor.ClearIdlePools;
            if (coreCleanupCandidate || artifactOrQueryCollect || backgroundHeapGrew)
            {
                sqlitePoolsCleared = clearPools();
            }
            else if (SqlitePragmaInterceptor.HandlesConfiguredSinceClear > 1
                && (activity is null || activity.TryClaimBackgroundTrim(BackgroundTrimCooldown)))
            {
                sqlitePoolsCleared = clearPools();
                backgroundTrimClaimed = true;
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

        var backgroundIdleCollect = backgroundHeapGrew
            && (activity is null || activity.TryClaimBackgroundHeapCollect(BackgroundHeapCollectCooldown));

        if (artifactOrQueryCollect || coreIdleCollect || backgroundIdleCollect)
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
            if (coreIdleCollect || backgroundIdleCollect || (sqlitePoolsCleared && !backgroundBusy && httpQuiet))
            {
                (collectIdle ?? collect ?? NativeHeap.CollectFullyAndTrim)();
            }
            else
            {
                (collect ?? NativeHeap.CollectAndTrim)();
            }

            Volatile.Write(ref _lastCollectedHeapBytes, readHeap());
            return (true, sqlitePoolsCleared);
        }

        if (lastHeap == 0 || currentHeap < lastHeap)
        {
            Volatile.Write(ref _lastCollectedHeapBytes, currentHeap);
        }

        if (coreEnabled && !backgroundBusy && httpQuiet)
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

        return (false, sqlitePoolsCleared);
    }
}
