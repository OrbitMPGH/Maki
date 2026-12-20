using Quartz.Listener;

namespace Maki.Api.Jobs;

public sealed record StartupFollower(string Trigger, TimeSpan After);

public sealed class StartupSequence(ArtifactBuildGate gate, ILogger<StartupSequence> logger) {
    public const string DisableVariable = "MAKI_STARTUP_SEQUENCE";
    public static readonly TimeSpan Start = Secs(10);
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

        DiscoverCacheWarmJob.ScheduledTriggerName,
        "ease-table-trigger",
        "page-share-trigger",
        "reader-cohorts-trigger",
    ];
    public static readonly IReadOnlyList<StartupFollower> Followers =
    [
        new("metadata-refresh", Secs(30)),
        new("refresh-monitored", Mins(1)),
        new("followed-creator-releases-trigger", Secs(90)),
        new("related-work-watch-trigger", Mins(2)),
        new("reading-status-rules-trigger", Mins(2)),
        new("custom-source-health", Secs(150)),
        new("custom-source-repositories", Mins(3)),
        new("chapter-file-measure-trigger", Mins(3)),

        new("import-lists-trigger", Mins(4)),
        new("koreader-document-index-trigger", Mins(4)),

        new("upgrade-scan-trigger", Mins(5)),

        new("chapter-page-count-trigger", Mins(10)),
    ];
    internal TimeSpan StepTimeout { get; init; } = Mins(20);
    internal TimeSpan IdleTimeout { get; init; } = Mins(20);
    public static bool Enabled => Environment.GetEnvironmentVariable(DisableVariable) != "0";
    public Task RunAsync(IScheduler scheduler, CancellationToken ct) => RunAsync(scheduler, Chain, Followers, ct);
    internal async Task RunAsync(IScheduler scheduler, IReadOnlyList<string> chain, IReadOnlyList<StartupFollower> followers, CancellationToken ct) {
        var started = DateTimeOffset.UtcNow;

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
        NativeHeap.Trim();
        logger.LogInformation("Startup artifact jobs finished in {Seconds:0} s", (done - started).TotalSeconds);
    }

    async Task RunStepAsync(IScheduler scheduler, StartupRuns runs, TriggerKey key, CancellationToken ct) {

        var finished = runs.FirstRun(key);
        if (finished.IsCompleted) return;
        var trigger = await scheduler.GetTrigger(key, ct);
        if (trigger is null) {

            return;
        }
        if (trigger.GetPreviousFireTimeUtc() is null) await PullForwardAsync(scheduler, key, DateTimeOffset.UtcNow, ct);
        try { await finished.WaitAsync(StepTimeout, ct); } catch (TimeoutException) {

            logger.LogInformation("Startup job {Trigger} still running after {Minutes} minutes; moving on", key.Name, StepTimeout.TotalMinutes);
        }
    }

    internal static readonly TimeSpan DueMargin = Secs(5);
    internal static async Task<bool> PullForwardAsync(IScheduler scheduler, TriggerKey key, DateTimeOffset at, CancellationToken ct) {
        var trigger = await scheduler.GetTrigger(key, ct);
        if (trigger is null || trigger.GetPreviousFireTimeUtc() is not null) return false;
        if (trigger.GetNextFireTimeUtc() is { } next && next <= at + DueMargin) return true;

        ct.ThrowIfCancellationRequested();
        var moved = trigger.GetTriggerBuilder().StartAt(at).Build();
        return await scheduler.RescheduleJob(key, moved, ct) is not null;
    }
}

public sealed class StartupRuns : JobListenerSupport {
    static readonly HashSet<string> Tracked = [.. StartupSequence.Chain];
    readonly ConcurrentDictionary<TriggerKey, TaskCompletionSource> _runs = new();
    public const string ListenerName = "startup-runs";
    public override string Name => ListenerName;
    internal bool TrackAll { get; init; }
    public Task FirstRun(TriggerKey key) => Completion(key).Task;
    TaskCompletionSource Completion(TriggerKey key) =>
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

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        try {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
                await started.Task.WaitAsync(stop.Token);
            await Task.Delay(StartupSequence.Start, stop.Token);
            await sequence.RunAsync(await schedulers.GetScheduler(stop.Token), stop.Token);
        } catch (OperationCanceledException) when (stop.IsCancellationRequested) { } catch (Exception ex) {

            logger.LogWarning(ex, "Startup job sequence failed; the remaining jobs keep their fixed start times");
        }
    }
}
