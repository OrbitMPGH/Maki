namespace Maki.Api.Services;

public sealed class CoreIdleCleanup(
    ILogger<CoreIdleCleanup> logger, AppIdleActivity? activity = null, BackgroundWorkProbe? background = null,
    Action? collect = null, Action? collectIdle = null, Action? trim = null, Func<bool>? clearSqlitePools = null,
    Func<bool>? isBackgroundBusy = null, Func<long?>? readTrimmableBytes = null, Action? resetUpscalePools = null,
    Func<long>? readManagedHeapBytes = null) {
    internal static readonly TimeSpan BackgroundTrimCooldown = Mins(2);
    internal static readonly TimeSpan BackgroundHeapCollectCooldown = Mins(2);
    internal const long IdleNativeTrimThresholdBytes = 2 * 1024 * 1024;
    internal const long IdleManagedGrowthThresholdBytes = 8 * 1024 * 1024;
    long _lastCollectedHeapBytes;
    public (bool Collected, bool SqlitePoolsCleared) Run(bool coreEnabled, TimeSpan coreIdleFor, bool collectRequested, bool designTimeEvicted) {
        var backgroundBusy = (isBackgroundBusy ?? (background is not null ? () => background.IsBusy : null))?.Invoke() == true;
        var httpQuiet = activity is null || activity.IsQuiet(coreIdleFor);
        var coreCleanupCandidate = coreEnabled && !backgroundBusy && httpQuiet && activity?.HasPendingCleanup == true;
        var artifactOrQueryCollect = collectRequested || (coreEnabled && !backgroundBusy && httpQuiet && designTimeEvicted);
        var readHeap = readManagedHeapBytes ?? (() => GC.GetTotalMemory(forceFullCollection: false));
        var lastHeap = Volatile.Read(ref _lastCollectedHeapBytes);
        var currentHeap = readHeap();
        var backgroundHeapGrew = coreEnabled && !backgroundBusy && httpQuiet && lastHeap > 0
            && currentHeap - lastHeap >= IdleManagedGrowthThresholdBytes;
        var sqlitePoolsCleared = false;
        var backgroundTrimClaimed = false;
        var canTouchSqlitePool = coreEnabled && !backgroundBusy && httpQuiet && (activity is not null || clearSqlitePools is not null);
        if (canTouchSqlitePool) {
            var clearPools = clearSqlitePools ?? SqlitePragmaInterceptor.ClearIdlePools;
            if (coreCleanupCandidate || artifactOrQueryCollect || backgroundHeapGrew) sqlitePoolsCleared = clearPools();
            else if (SqlitePragmaInterceptor.HandlesConfiguredSinceClear > 1
                && (activity is null || activity.TryClaimBackgroundTrim(BackgroundTrimCooldown))) {
                sqlitePoolsCleared = clearPools();
                backgroundTrimClaimed = true;
            }
        }

        var coreIdleCollect = coreCleanupCandidate && activity!.TryClaimIdleCleanup(coreIdleFor);
        if (coreEnabled && !backgroundBusy && httpQuiet) {

            (resetUpscalePools ?? UpscaleDetector.ResetPools)();
        }
        var backgroundIdleCollect = backgroundHeapGrew
            && (activity is null || activity.TryClaimBackgroundHeapCollect(BackgroundHeapCollectCooldown));
        if (artifactOrQueryCollect || coreIdleCollect || backgroundIdleCollect) {

            if (coreIdleCollect || backgroundIdleCollect || (sqlitePoolsCleared && !backgroundBusy && httpQuiet))
                (collectIdle ?? collect ?? NativeHeap.CollectFullyAndTrim)();
            else (collect ?? NativeHeap.CollectAndTrim)();
            Volatile.Write(ref _lastCollectedHeapBytes, readHeap());
            return (true, sqlitePoolsCleared);
        }
        if (lastHeap == 0 || currentHeap < lastHeap) Volatile.Write(ref _lastCollectedHeapBytes, currentHeap);
        if (coreEnabled && !backgroundBusy && httpQuiet) {
            var trimmable = (readTrimmableBytes ?? (() => NativeHeap.Read()?.TrimmableBytes))();
            var slackExceedsThreshold = (activity is not null || readTrimmableBytes is not null) && trimmable >= IdleNativeTrimThresholdBytes;
            var shouldTrim = sqlitePoolsCleared
                || (slackExceedsThreshold
                    && (backgroundTrimClaimed || activity is null || activity.TryClaimBackgroundTrim(BackgroundTrimCooldown)));
            if (shouldTrim) {
                (trim ?? NativeHeap.Trim)();
                logger.LogDebug(
                    "Trimmed idle native heap (sqlitePoolsCleared={SqlitePoolsCleared}, trimmableBytes={TrimmableBytes})",
                    sqlitePoolsCleared, trimmable);
            }
        }
        return (false, sqlitePoolsCleared);
    }
}
