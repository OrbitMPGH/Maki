using Maki.Api.Jobs;
using Maki.Api.Services.Upscaling;
using Maki.Core.Images;

namespace Maki.Api.Services;

/// <summary>
/// Tracks HTTP traffic using a monotonic clock so idle cleanup runs only after user requests have
/// finished and gone quiet, without letting health probes, notification polls, or diagnostics polls
/// repeatedly re-arm cleanup on an untouched tab.
/// </summary>
public sealed class AppIdleActivity(TimeProvider? time = null)
{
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

    /// <summary>Whether any tracked or DB-backed HTTP request is currently executing.</summary>
    public bool HasInFlightRequests => Volatile.Read(ref _inFlight) > 0;

    /// <summary>Whether user-driven HTTP requests have occurred since the last idle cleanup.</summary>
    public bool HasPendingCleanup => Volatile.Read(ref _generation) != Volatile.Read(ref _cleanedGeneration);

    /// <summary>
    /// Whether user-driven traffic is currently executing or finished less than
    /// <paramref name="window"/> ago.
    /// </summary>
    public bool UsedWithin(TimeSpan window)
    {
        if (HasInFlightRequests)
        {
            return true;
        }

        if (Volatile.Read(ref _hasActivity) == 0)
        {
            return false;
        }

        var last = Volatile.Read(ref _lastActivityTimestamp);
        return _time.GetElapsedTime(last) < window;
    }

    /// <summary>True when no request is in flight and user-driven traffic has been quiet for at least <paramref name="window"/>.</summary>
    public bool IsQuiet(TimeSpan window) => !UsedWithin(window);

    /// <summary>Starts an in-flight request that does not count as user activity (such as a health or badge poll).</summary>
    public void BeginInFlight() => Interlocked.Increment(ref _inFlight);

    /// <summary>Completes a request started with <see cref="BeginInFlight"/>.</summary>
    public void EndInFlight() => Interlocked.Decrement(ref _inFlight);

    /// <summary>Starts a user-driven HTTP request, marking the app active and arming post-visit idle cleanup.</summary>
    public void BeginRequest()
    {
        Interlocked.Increment(ref _inFlight);
        Volatile.Write(ref _lastActivityTimestamp, _time.GetTimestamp());
        Volatile.Write(ref _hasActivity, 1);
        Interlocked.Increment(ref _generation);
    }

    /// <summary>Completes a user-driven HTTP request and stamps its finish time so long requests stay active until completion.</summary>
    public void EndRequest()
    {
        Volatile.Write(ref _lastActivityTimestamp, _time.GetTimestamp());
        Volatile.Write(ref _hasActivity, 1);
        Interlocked.Decrement(ref _inFlight);
    }

    /// <summary>
    /// Atomically consumes the pending post-visit cleanup flag once no request is in flight and
    /// user-driven traffic has been quiet for at least <paramref name="idleFor"/>.
    /// </summary>
    public bool TryClaimIdleCleanup(TimeSpan idleFor)
    {
        var gen = Volatile.Read(ref _generation);
        var cleaned = Volatile.Read(ref _cleanedGeneration);
        if (gen == cleaned || UsedWithin(idleFor))
        {
            return false;
        }

        // Re-check generation after the quiet check so a request arriving concurrently is never swallowed.
        if (Volatile.Read(ref _generation) != gen || HasInFlightRequests)
        {
            return false;
        }

        return Interlocked.CompareExchange(ref _cleanedGeneration, gen, cleaned) == cleaned;
    }

    /// <summary>
    /// Returns true at most once per <paramref name="cooldown"/> so background-only SQLite pool
    /// clears or native trims cannot churn on every minute tick.
    /// </summary>
    public bool TryClaimBackgroundTrim(TimeSpan cooldown) =>
        TryClaimCooldown(cooldown, ref _hasBackgroundTrim, ref _lastBackgroundTrimTimestamp);

    /// <summary>
    /// Returns true at most once per <paramref name="cooldown"/> so background-only managed heap
    /// growth cannot trigger repeated blocking Gen2 collections on every minute tick.
    /// </summary>
    public bool TryClaimBackgroundHeapCollect(TimeSpan cooldown) =>
        TryClaimCooldown(cooldown, ref _hasBackgroundHeapCollect, ref _lastBackgroundHeapCollectTimestamp);

    private bool TryClaimCooldown(TimeSpan cooldown, ref int hasStamp, ref long lastStamp)
    {
        var now = _time.GetTimestamp();
        if (Volatile.Read(ref hasStamp) != 0)
        {
            var last = Volatile.Read(ref lastStamp);
            if (_time.GetElapsedTime(last) < cooldown)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref lastStamp, now, last) != last)
            {
                return false;
            }

            return true;
        }

        if (Interlocked.CompareExchange(ref hasStamp, 1, 0) != 0)
        {
            return false;
        }

        Volatile.Write(ref lastStamp, now);
        return true;
    }

    /// <summary>
    /// Classifies a request path for idle tracking:
    /// <see cref="RequestTrackingMode.Bypass"/> for diagnostics/admin polls that should pass through untouched,
    /// <see cref="RequestTrackingMode.InFlightOnly"/> for DB-backed probes/polls that must not collide with
    /// idle collection but must not keep an untouched instance awake, and
    /// <see cref="RequestTrackingMode.TrackActivity"/> for all user-driven traffic.
    /// </summary>
    public static RequestTrackingMode ClassifyPath(PathString path)
    {
        if (path.StartsWithSegments("/api/v1/system/memory", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/api/v1/logs/live", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/api/v1/health/scheduled", StringComparison.OrdinalIgnoreCase))
        {
            return RequestTrackingMode.Bypass;
        }

        if (path.Equals("/initialize.json", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/v1/inbox/unread-count", StringComparison.OrdinalIgnoreCase))
        {
            return RequestTrackingMode.InFlightOnly;
        }

        return RequestTrackingMode.TrackActivity;
    }
}

public enum RequestTrackingMode
{
    TrackActivity,
    InFlightOnly,
    Bypass,
}

/// <summary>
/// Reports whether any background worker or build is active so idle SQLite pool clearing, native
/// heap trimming, and Core visit compaction never interrupt ongoing background throughput.
/// </summary>
public sealed class BackgroundWorkProbe(
    ArtifactBuildGate buildGate,
    DownloadQueueService downloads,
    UpscaleQueue upscaleQueue,
    PageConversionWorker conversion,
    CreditScanWorker creditScan,
    HealthSourceRecovery? sourceRecovery = null)
{
    public bool IsBusy =>
        !buildGate.IsIdle
        || downloads.HasActiveWork
        || ImageWorkGate.IsBusy
        || upscaleQueue is { HasForegroundWork: true } or { HasBackground: true } or { IsWorking: true }
        || conversion.Working is not null
        || creditScan.Current.Working is not null
        || sourceRecovery is { IsBusy: true };
}
