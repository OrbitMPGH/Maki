using System.Collections.Concurrent;
using Quartz;
using Quartz.Listener;

namespace Maki.Api.Jobs;

/// <summary>A job pulled in once the artifact chain is done, <see cref="After"/> later.</summary>
public sealed record StartupFollower(string Trigger, TimeSpan After);

/// <summary>
/// Runs the startup jobs one after another instead of at fixed offsets.
///
/// <para>
/// The artifact jobs (<see cref="Chain"/>) run back to back in this order, each as soon as the one
/// before it has finished. They hold <see cref="ArtifactBuildGate"/> for their whole download and
/// install, so running them closer together changes nothing about peak memory or bandwidth; on a
/// restart with nothing new to install the chain takes seconds. Once it is done and the gate is
/// idle, the jobs that open a headless browser or walk the library (<see cref="Followers"/>) are
/// pulled in behind it, which keeps them out of the build window the way their old +10 to +30
/// minute offsets did.
/// </para>
///
/// <para>
/// Nothing gets a trigger of its own. The sequence moves each job's registered trigger earlier
/// (same identity and repeat schedule), and only one that has not fired yet. A job whose turn has
/// not come by its registered start time still fires then, so a stuck step never delays anything
/// past the old fixed schedule. <c>MAKI_STARTUP_SEQUENCE=0</c> turns it off.
/// </para>
/// </summary>
public sealed class StartupSequence(ArtifactBuildGate gate, ILogger<StartupSequence> logger)
{
    public const string DisableVariable = "MAKI_STARTUP_SEQUENCE";

    /// <summary>After the host has started, before the first step.</summary>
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
        "ranker-trigger",
        "search-profiles-trigger",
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
        // Clear of the first scrobble pass at +3, so the two don't hit the trackers together;
        // offset off the whole minute so its per-minute repeat does not collide with other followers.
        new("import-lists-trigger", TimeSpan.FromSeconds(250)),
        new("koreader-document-index-trigger", TimeSpan.FromMinutes(4)),
        // A scan probes sources too, so it waits for the first monitored sync to get going.
        new("upgrade-scan-trigger", TimeSpan.FromMinutes(5)),
        // After the first monitored sync has had its turn at the sources.
        new("chapter-page-count-trigger", TimeSpan.FromMinutes(10)),
        new("release-contents-trigger", TimeSpan.FromMinutes(12)),
    ];

    /// <summary>
    /// How long one step may take before the next one is pulled in anyway. A first dump download can
    /// take minutes on a slow line; moving on early is harmless, since the next job waits on the gate.
    /// </summary>
    internal TimeSpan StepTimeout { get; init; } = TimeSpan.FromMinutes(20);

    /// <summary>How long the followers wait for the gate to go idle after the chain.</summary>
    internal TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(20);

    public static bool Enabled => Environment.GetEnvironmentVariable(DisableVariable) != "0";

    public Task RunAsync(IScheduler scheduler, CancellationToken ct) => RunAsync(scheduler, Chain, Followers, ct);

    internal async Task RunAsync(
        IScheduler scheduler, IReadOnlyList<string> chain, IReadOnlyList<StartupFollower> followers, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        // Quartz builds the listener itself from AddJobListener, so it is found on the scheduler
        // rather than injected.
        var runs = scheduler.ListenerManager.GetJobListener(StartupRuns.ListenerName) as StartupRuns
                   ?? throw new InvalidOperationException($"{nameof(StartupRuns)} is not registered with the scheduler");
        foreach (var name in chain)
        {
            await RunStepAsync(scheduler, runs, new TriggerKey(name), ct);
        }

        try
        {
            await gate.WaitUntilIdleAsync(ct).WaitAsync(IdleTimeout, ct);
        }
        catch (TimeoutException)
        {
            logger.LogInformation("Artifact builds still running {Minutes} minutes after the startup chain; starting the rest anyway",
                IdleTimeout.TotalMinutes);
        }

        var done = DateTimeOffset.UtcNow;
        foreach (var follower in followers)
        {
            await PullForwardAsync(scheduler, new TriggerKey(follower.Trigger), done + follower.After, ct);
        }

        Maki.Core.Io.NativeHeap.Trim();
        logger.LogInformation("Startup artifact jobs finished in {Seconds:0} s", (done - started).TotalSeconds);
    }

    private async Task RunStepAsync(IScheduler scheduler, StartupRuns runs, TriggerKey key, CancellationToken ct)
    {
        // StartupRuns has listened since the scheduler was built, so a run that fired before this
        // step (the boot-time dump download), or that Quartz has dispatched but not begun, is
        // still waited for.
        var finished = runs.FirstRun(key);
        if (finished.IsCompleted)
        {
            return;
        }

        var trigger = await scheduler.GetTrigger(key, ct);
        if (trigger is null)
        {
            // A one-shot is removed only after its listeners heard it finish, so this trigger was
            // never registered.
            return;
        }

        if (trigger.GetPreviousFireTimeUtc() is null)
        {
            await PullForwardAsync(scheduler, key, DateTimeOffset.UtcNow, ct);
        }

        try
        {
            await finished.WaitAsync(StepTimeout, ct);
        }
        catch (TimeoutException)
        {
            // By now every chain trigger has passed its registered offset and fired on its own,
            // so moving on pulls nothing forward; the runs queue on the gate as they always did.
            logger.LogInformation("Startup job {Trigger} still running after {Minutes} minutes; moving on",
                key.Name, StepTimeout.TotalMinutes);
        }
    }

    /// <summary>
    /// A trigger due this soon is left to fire by itself, so reading it and replacing it can never
    /// straddle its fire time.
    /// </summary>
    internal static readonly TimeSpan DueMargin = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Moves a trigger that has not fired yet to <paramref name="at"/>, keeping its identity and
    /// repeat schedule. Leaves alone one that has fired or is due before then anyway.
    /// </summary>
    internal static async Task<bool> PullForwardAsync(IScheduler scheduler, TriggerKey key, DateTimeOffset at, CancellationToken ct)
    {
        var trigger = await scheduler.GetTrigger(key, ct);
        if (trigger is null || trigger.GetPreviousFireTimeUtc() is not null)
        {
            return false;
        }

        if (trigger.GetNextFireTimeUtc() is { } next && next <= at + DueMargin)
        {
            return true;
        }

        // Last, so nothing is scheduled once shutdown has begun.
        ct.ThrowIfCancellationRequested();
        var moved = trigger.GetTriggerBuilder().StartAt(at).Build();
        return await scheduler.RescheduleJob(key, moved, ct) is not null;
    }
}

/// <summary>
/// Remembers when each startup chain trigger first finished a run. Registered with Quartz itself
/// (<c>AddJobListener</c>), so it hears runs that fired before <see cref="StartupSequence"/>
/// started and runs Quartz has dispatched but not yet begun.
/// </summary>
public sealed class StartupRuns : JobListenerSupport
{
    private static readonly HashSet<string> Tracked = [.. StartupSequence.Chain];
    private readonly ConcurrentDictionary<TriggerKey, TaskCompletionSource> _runs = new();

    public const string ListenerName = "startup-runs";

    public override string Name => ListenerName;

    /// <summary>Tests track every trigger rather than only the startup chain's.</summary>
    internal bool TrackAll { get; init; }

    public Task FirstRun(TriggerKey key) => Completion(key).Task;

    private TaskCompletionSource Completion(TriggerKey key) =>
        _runs.GetOrAdd(key, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    public override Task JobWasExecuted(
        IJobExecutionContext context, JobExecutionException? jobException, CancellationToken cancellationToken = default)
    {
        var key = context.Trigger.Key;
        if (TrackAll || Tracked.Contains(key.Name))
        {
            Completion(key).TrySetResult();
        }

        return Task.CompletedTask;
    }
}

/// <summary>Starts <see cref="StartupSequence"/> once the host is up.</summary>
public sealed class StartupSequenceService(
    ISchedulerFactory schedulers,
    StartupSequence sequence,
    IHostApplicationLifetime lifetime,
    ILogger<StartupSequenceService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!StartupSequence.Enabled)
        {
            return;
        }

        // ApplicationStopping too: QuartzShutdownInterrupter interrupts the jobs running at that
        // moment, so nothing may be pulled in after it.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        try
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
            {
                await started.Task.WaitAsync(stop.Token);
            }

            await Task.Delay(StartupSequence.Start, stop.Token);
            await sequence.RunAsync(await schedulers.GetScheduler(stop.Token), stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // The registered start times still apply, so a failure here only costs the head start.
            logger.LogWarning(ex, "Startup job sequence failed; the remaining jobs keep their fixed start times");
        }
    }
}
