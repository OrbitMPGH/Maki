namespace Maki.Api.Services;

public sealed class AppIdleActivity(TimeProvider? time = null) {
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private int _inFlight;
    private long _lastActivityTimestamp;
    private int _hasActivity;
    private long _generation;
    private long _cleanedGeneration;
    private long _lastBackgroundTrimTimestamp;
    private int _hasBackgroundTrim;
    private long _lastBackgroundHeapCollectTimestamp;
    private int _hasBackgroundHeapCollect;
    public bool HasInFlightRequests => Volatile.Read(ref _inFlight) > 0;
    public bool HasPendingCleanup => Volatile.Read(ref _generation) != Volatile.Read(ref _cleanedGeneration);
    public bool UsedWithin(TimeSpan window) {
        if (HasInFlightRequests) return true;
        if (Volatile.Read(ref _hasActivity) == 0) return false;
        var last = Volatile.Read(ref _lastActivityTimestamp);
        return _time.GetElapsedTime(last) < window;
    }

    public bool IsQuiet(TimeSpan window) => !UsedWithin(window);
    public void BeginInFlight() => Interlocked.Increment(ref _inFlight);
    public void EndInFlight() => Interlocked.Decrement(ref _inFlight);
    public void BeginRequest() {
        Interlocked.Increment(ref _inFlight);
        Volatile.Write(ref _lastActivityTimestamp, _time.GetTimestamp());
        Volatile.Write(ref _hasActivity, 1);
        Interlocked.Increment(ref _generation);
    }

    public void EndRequest() {
        Volatile.Write(ref _lastActivityTimestamp, _time.GetTimestamp());
        Volatile.Write(ref _hasActivity, 1);
        Interlocked.Decrement(ref _inFlight);
    }

    public bool TryClaimIdleCleanup(TimeSpan idleFor) {
        var gen = Volatile.Read(ref _generation);
        var cleaned = Volatile.Read(ref _cleanedGeneration);
        if (gen == cleaned || UsedWithin(idleFor)) return false;
        // Re-check generation after the quiet check so a request arriving concurrently is never swallowed.
        if (Volatile.Read(ref _generation) != gen || HasInFlightRequests) return false;
        return Interlocked.CompareExchange(ref _cleanedGeneration, gen, cleaned) == cleaned;
    }

    public bool TryClaimBackgroundTrim(TimeSpan cooldown) =>
        TryClaimCooldown(cooldown, ref _hasBackgroundTrim, ref _lastBackgroundTrimTimestamp);
    public bool TryClaimBackgroundHeapCollect(TimeSpan cooldown) =>
        TryClaimCooldown(cooldown, ref _hasBackgroundHeapCollect, ref _lastBackgroundHeapCollectTimestamp);
    private bool TryClaimCooldown(TimeSpan cooldown, ref int hasStamp, ref long lastStamp) {
        var now = _time.GetTimestamp();
        if (Volatile.Read(ref hasStamp) != 0) {
            var last = Volatile.Read(ref lastStamp);
            if (_time.GetElapsedTime(last) < cooldown) return false;
            if (Interlocked.CompareExchange(ref lastStamp, now, last) != last) return false;
            return true;
        }
        if (Interlocked.CompareExchange(ref hasStamp, 1, 0) != 0) return false;
        Volatile.Write(ref lastStamp, now);
        return true;
    }

    public static RequestTrackingMode ClassifyPath(PathString path) {
        if (path.StartsWithSegments("/api/v1/system/memory", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/api/v1/logs/live", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/api/v1/health/scheduled", StringComparison.OrdinalIgnoreCase))
            return RequestTrackingMode.Bypass;
        if (path.Equals("/initialize.json", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/v1/inbox/unread-count", StringComparison.OrdinalIgnoreCase))
            return RequestTrackingMode.InFlightOnly;
        return RequestTrackingMode.TrackActivity;
    }
}

public enum RequestTrackingMode { TrackActivity, InFlightOnly, Bypass }
public sealed class BackgroundWorkProbe(
    ArtifactBuildGate buildGate, DownloadQueueService downloads, UpscaleQueue upscaleQueue, PageConversionWorker conversion,
    CreditScanWorker creditScan) {
    public bool IsBusy =>
        !buildGate.IsIdle || downloads.HasActiveWork || ImageWorkGate.IsBusy
        || upscaleQueue is { HasForegroundWork: true } or { HasBackground: true } or { IsWorking: true }
        || conversion.Working is not null
        || creditScan.Current.Working is not null;
}
