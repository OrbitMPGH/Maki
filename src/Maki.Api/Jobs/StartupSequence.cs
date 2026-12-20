using Quartz.Listener;

namespace Maki.Api.Jobs;

public sealed record StartupFollower(string Trigger, TimeSpan After);

public sealed class StartupSequence(ArtifactBuildGate gate, ILogger<StartupSequence> logger) {
    public const string DisableVariable = "MAKI_STARTUP_SEQUENCE";
    public static readonly TimeSpan Start = TimeSpan.FromSeconds(10);
    public static readonly IReadOnlyList<string> Chain =
    [
        "mangabaka-table-backfill-trigger",
        "score-standings-warm-trigger",
        MangaBakaDumpRetry.ScheduleTriggerKey.Name,
        "prebuilt-index-trigger",
        "reco-graph-trigger",
        "coread-graph-trigger",
        "taste-vectors-trigger",
        "feel-vectors-trigger",
        // After the taste and feel vectors: installing either invalidates the vector index and its
        // snapshot, so the warm builds it once, with both layers, and stamps the files it used.
        DiscoverCacheWarmJob.ScheduledTriggerName,
        "ease-table-trigger",
        "page-share-trigger",
        "reader-cohorts-trigger",
    ];
    public static readonly IReadOnlyList<StartupFollower> Followers =
    [
        new("metadata-refresh", TimeSpan.FromSeconds(30)),
        new("refresh-monitored", TimeSpan.FromMinutes(1)),
        new("followed-creator-releases-trigger", TimeSpan.FromSeconds(90)),
        new("related-work-watch-trigger", TimeSpan.FromMinutes(2)),
        new("reading-status-rules-trigger", TimeSpan.FromMinutes(2)),
        new("custom-source-health", TimeSpan.FromSeconds(150)),
        new("custom-source-repositories", TimeSpan.FromMinutes(3)),
        new("chapter-file-measure-trigger", TimeSpan.FromMinutes(3)),
        // Clear of the first scrobble pass at +3, so the two don't hit the trackers together.
        new("import-lists-trigger", TimeSpan.FromMinutes(4)),
        new("koreader-document-index-trigger", TimeSpan.FromMinutes(4)),
        // A scan probes sources too, so it waits for the first monitored sync to get going.
        new("upgrade-scan-trigger", TimeSpan.FromMinutes(5)),
        // After the first monitored sync has had its turn at the sources.
        new("chapter-page-count-trigger", TimeSpan.FromMinutes(10)),
    ];
    internal TimeSpan StepTimeout { get; init; } = TimeSpan.FromMinutes(20);
    internal TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(20);
    public static bool Enabled => Environment.GetEnvironmentVariable(DisableVariable) != "0";
    public Task RunAsync(IScheduler scheduler, CancellationToken ct) => RunAsync(scheduler, Chain, Followers, ct);
    internal async Task RunAsync(IScheduler scheduler, IReadOnlyList<string> chain, IReadOnlyList<StartupFollower> followers, CancellationToken ct) {
        var started = DateTimeOffset.UtcNow;
        // Quartz builds the listener itself from AddJobListener, so it is found on the scheduler
        // rather than injected.
        var runs = scheduler.ListenerManager.GetJobListener(StartupRuns.ListenerName) as StartupRuns
                   ?? throw new InvalidOperationException($"{nameof(StartupRuns)} is not registered with the scheduler");
        foreach (var name in chain) await RunStepAsync(scheduler, runs, new TriggerKey(name), ct);
        try { await gate.WaitUntilIdleAsync(ct).WaitAsync(IdleTimeout, ct); } catch (TimeoutException) {
            logger.LogInformation("Artifact builds still running {Minutes} minutes after the startup chain; starting the rest anyway",
                IdleTimeout.TotalMinutes);
        }
        var done = DateTimeOffset.UtcNow;
        foreach (var follower in followers)
            await PullForwardAsync(scheduler, new TriggerKey(follower.Trigger), done + follower.After, ct);
        Maki.Core.Io.NativeHeap.Trim();
        logger.LogInformation("Startup artifact jobs finished in {Seconds:0} s", (done - started).TotalSeconds);
    }

    private async Task RunStepAsync(IScheduler scheduler, StartupRuns runs, TriggerKey key, CancellationToken ct) {
        // StartupRuns has listened since the scheduler was built, so a run that fired before this
        // step (the boot-time dump download), or that Quartz has dispatched but not begun, is
        // still waited for.
        var finished = runs.FirstRun(key);
        if (finished.IsCompleted) return;
        var trigger = await scheduler.GetTrigger(key, ct);
        if (trigger is null) {
            // A one-shot is removed only after its listeners heard it finish, so this trigger was
            // never registered.
            return;
        }
        if (trigger.GetPreviousFireTimeUtc() is null) await PullForwardAsync(scheduler, key, DateTimeOffset.UtcNow, ct);
        try { await finished.WaitAsync(StepTimeout, ct); } catch (TimeoutException) {
            // By now every chain trigger has passed its registered offset and fired on its own,
            // so moving on pulls nothing forward; the runs queue on the gate as they always did.
            logger.LogInformation("Startup job {Trigger} still running after {Minutes} minutes; moving on", key.Name, StepTimeout.TotalMinutes);
        }
    }

    internal static readonly TimeSpan DueMargin = TimeSpan.FromSeconds(5);
    internal static async Task<bool> PullForwardAsync(IScheduler scheduler, TriggerKey key, DateTimeOffset at, CancellationToken ct) {
        var trigger = await scheduler.GetTrigger(key, ct);
        if (trigger is null || trigger.GetPreviousFireTimeUtc() is not null) return false;
        if (trigger.GetNextFireTimeUtc() is { } next && next <= at + DueMargin) return true;
        // Last, so nothing is scheduled once shutdown has begun.
        ct.ThrowIfCancellationRequested();
        var moved = trigger.GetTriggerBuilder().StartAt(at).Build();
        return await scheduler.RescheduleJob(key, moved, ct) is not null;
    }
}

public sealed class StartupRuns : JobListenerSupport {
    private static readonly HashSet<string> Tracked = [.. StartupSequence.Chain];
    private readonly ConcurrentDictionary<TriggerKey, TaskCompletionSource> _runs = new();
    public const string ListenerName = "startup-runs";
    public override string Name => ListenerName;
    internal bool TrackAll { get; init; }
    public Task FirstRun(TriggerKey key) => Completion(key).Task;
    private TaskCompletionSource Completion(TriggerKey key) =>
        _runs.GetOrAdd(key, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    public override Task JobWasExecuted(IJobExecutionContext context, JobExecutionException? jobException, CancellationToken cancellationToken = default) {
        var key = context.Trigger.Key;
        if (TrackAll || Tracked.Contains(key.Name)) Completion(key).TrySetResult();
        return Task.CompletedTask;
    }
}

public sealed class StartupSequenceService(
    ISchedulerFactory schedulers, StartupSequence sequence, IHostApplicationLifetime lifetime,
    ILogger<StartupSequenceService> logger) : BackgroundService {
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!StartupSequence.Enabled) return;
        // ApplicationStopping too: QuartzShutdownInterrupter interrupts the jobs running at that
        // moment, so nothing may be pulled in after it.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        try {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
                await started.Task.WaitAsync(stop.Token);
            await Task.Delay(StartupSequence.Start, stop.Token);
            await sequence.RunAsync(await schedulers.GetScheduler(stop.Token), stop.Token);
        } catch (OperationCanceledException) when (stop.IsCancellationRequested) { } catch (Exception ex) {
            // The registered start times still apply, so a failure here only costs the head start.
            logger.LogWarning(ex, "Startup job sequence failed; the remaining jobs keep their fixed start times");
        }
    }
}
