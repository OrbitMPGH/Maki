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
        // Before the taste and feel vectors: installing them invalidates the vector index this builds.
        DiscoverCacheWarmJob.ScheduledTriggerName,
        "taste-vectors-trigger",
        "feel-vectors-trigger",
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
        new("custom-source-health", TimeSpan.FromSeconds(150)),
        new("custom-source-repositories", TimeSpan.FromMinutes(3)),
        new("chapter-file-measure-trigger", TimeSpan.FromMinutes(3)),
        new("koreader-document-index-trigger", TimeSpan.FromMinutes(4)),
        // A scan probes sources too, so it waits for the first monitored sync to get going.
        new("upgrade-scan-trigger", TimeSpan.FromMinutes(5)),
        // After the first monitored sync has had its turn at the sources.
        new("chapter-page-count-trigger", TimeSpan.FromMinutes(10)),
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
        var runs = new RunListener();
        scheduler.ListenerManager.AddJobListener(runs);
        try
        {
            foreach (var name in chain)
            {
                await RunStepAsync(scheduler, runs, new TriggerKey(name), ct);
            }
        }
        finally
        {
            scheduler.ListenerManager.RemoveJobListener(runs.Name);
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

        logger.LogInformation("Startup artifact jobs finished in {Seconds:0} s", (done - started).TotalSeconds);
    }

    private async Task RunStepAsync(IScheduler scheduler, RunListener runs, TriggerKey key, CancellationToken ct)
    {
        // Listen before moving the trigger, so a run that starts and ends at once is still seen.
        var finished = runs.Expect(key);
        try
        {
            if (!await PullForwardAsync(scheduler, key, DateTimeOffset.UtcNow, ct) && !await RunningAsync(scheduler, key, ct))
            {
                // Fired already and done (a boot-time dump download, a one-shot that is gone), or
                // not registered at all.
                return;
            }

            await finished.WaitAsync(StepTimeout, ct);
        }
        catch (TimeoutException)
        {
            logger.LogInformation("Startup job {Trigger} still running after {Minutes} minutes; moving on",
                key.Name, StepTimeout.TotalMinutes);
        }
        finally
        {
            runs.Forget(key);
        }
    }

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

        if (trigger.GetNextFireTimeUtc() is { } next && next <= at)
        {
            return true;
        }

        var moved = trigger.GetTriggerBuilder().StartAt(at).Build();
        return await scheduler.RescheduleJob(key, moved, ct) is not null;
    }

    private static async Task<bool> RunningAsync(IScheduler scheduler, TriggerKey key, CancellationToken ct) =>
        (await scheduler.GetCurrentlyExecutingJobs(ct)).Any(c => c.Trigger.Key.Equals(key));

    private sealed class RunListener : JobListenerSupport
    {
        private readonly ConcurrentDictionary<TriggerKey, TaskCompletionSource> _waiting = new();

        public override string Name => "startup-sequence";

        public Task Expect(TriggerKey key) =>
            _waiting.GetOrAdd(key, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public void Forget(TriggerKey key) => _waiting.TryRemove(key, out _);

        public override Task JobWasExecuted(
            IJobExecutionContext context, JobExecutionException? jobException, CancellationToken cancellationToken = default)
        {
            if (_waiting.TryGetValue(context.Trigger.Key, out var done))
            {
                done.TrySetResult();
            }

            return Task.CompletedTask;
        }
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

        try
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
            {
                await started.Task.WaitAsync(stoppingToken);
            }

            await Task.Delay(StartupSequence.Start, stoppingToken);
            await sequence.RunAsync(await schedulers.GetScheduler(stoppingToken), stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // The registered start times still apply, so a failure here only costs the head start.
            logger.LogWarning(ex, "Startup job sequence failed; the remaining jobs keep their fixed start times");
        }
    }
}
