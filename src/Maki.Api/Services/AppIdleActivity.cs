namespace Maki.Api.Services;

public sealed class AppIdleActivity(TimeProvider? time = null) {
    readonly TimeProvider _time = time ?? TimeProvider.System;
    int _inFlight;
    long _lastActivityTimestamp;
    int _hasActivity;
    long _generation;
    long _cleanedGeneration;
    long _lastBackgroundTrimTimestamp;
    int _hasBackgroundTrim;
    long _lastBackgroundHeapCollectTimestamp;
    int _hasBackgroundHeapCollect;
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

        if (Volatile.Read(ref _generation) != gen || HasInFlightRequests) return false;
        return Interlocked.CompareExchange(ref _cleanedGeneration, gen, cleaned) == cleaned;
    }

    public bool TryClaimBackgroundTrim(TimeSpan cooldown) =>
        TryClaimCooldown(cooldown, ref _hasBackgroundTrim, ref _lastBackgroundTrimTimestamp);
    public bool TryClaimBackgroundHeapCollect(TimeSpan cooldown) =>
        TryClaimCooldown(cooldown, ref _hasBackgroundHeapCollect, ref _lastBackgroundHeapCollectTimestamp);
    bool TryClaimCooldown(TimeSpan cooldown, ref int hasStamp, ref long lastStamp) {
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
        if (path.StartsWithSegments("/api/v1/system/memory", OrdinalIgnoreCase)
            || path.StartsWithSegments("/api/v1/logs/live", OrdinalIgnoreCase)
            || path.StartsWithSegments("/api/v1/health/scheduled", OrdinalIgnoreCase))
            return RequestTrackingMode.Bypass;
        if (path.Equals("/initialize.json", OrdinalIgnoreCase)
            || path.Equals("/api/v1/inbox/unread-count", OrdinalIgnoreCase))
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
