using System.Collections.Concurrent;
using System.Collections.Specialized;
using Maki.Api.Jobs;
using Microsoft.Extensions.Logging.Abstractions;
using Quartz;
using Quartz.Impl;
using Quartz.Impl.Triggers;

namespace Maki.Api.Tests;

public class StartupSequenceTests : IAsyncLifetime
{
    private IScheduler _scheduler = null!;
    private readonly ConcurrentQueue<string> _log = new();
    private readonly StartupRuns _runs = new() { TrackAll = true };

    public async Task InitializeAsync()
    {
        _scheduler = await new StdSchedulerFactory(new NameValueCollection
        {
            ["quartz.scheduler.instanceName"] = "startup-sequence-" + Guid.NewGuid().ToString("N"),
        }).GetScheduler();
        _scheduler.Context[RecordingJob.LogKey] = _log;
        _scheduler.ListenerManager.AddJobListener(_runs);
    }

    public Task DisposeAsync() => _scheduler.Shutdown(waitForJobsToComplete: false);

    private StartupSequence Sequence(TimeSpan? stepTimeout = null) =>
        new(new ArtifactBuildGate(NullLogger<ArtifactBuildGate>.Instance), NullLogger<StartupSequence>.Instance)
        {
            StepTimeout = stepTimeout ?? TimeSpan.FromSeconds(10),
        };

    /// <summary>A job named <paramref name="name"/> whose trigger, of the same name, repeats daily from an hour out.</summary>
    private Task AddAsync(string name, int runMs = 50, TimeSpan? startIn = null) => _scheduler.ScheduleJob(
        JobBuilder.Create<RecordingJob>()
            .WithIdentity(name)
            .UsingJobData(RecordingJob.RunMsKey, runMs)
            .Build(),
        TriggerBuilder.Create()
            .WithIdentity(name)
            .StartAt(DateTimeOffset.UtcNow + (startIn ?? TimeSpan.FromHours(1)))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow())
            .Build());

    private async Task WaitForAsync(string entry)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!_log.Contains(entry))
        {
            Assert.True(DateTime.UtcNow < deadline, $"{entry} never happened; log: {string.Join(", ", _log)}");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Pulling_a_trigger_forward_keeps_its_identity_and_repeat_schedule()
    {
        await AddAsync("job");
        var at = DateTimeOffset.UtcNow.AddMinutes(1);

        Assert.True(await StartupSequence.PullForwardAsync(_scheduler, new TriggerKey("job"), at, default));

        var moved = Assert.IsType<SimpleTriggerImpl>(await _scheduler.GetTrigger(new TriggerKey("job")));
        Assert.Equal(new JobKey("job"), moved.JobKey);
        Assert.Equal(TimeSpan.FromHours(24), moved.RepeatInterval);
        Assert.Equal(SimpleTriggerImpl.RepeatIndefinitely, moved.RepeatCount);
        Assert.Equal(MisfireInstruction.SimpleTrigger.FireNow, moved.MisfireInstruction);
        Assert.Equal(at.ToUnixTimeSeconds(), moved.GetNextFireTimeUtc()!.Value.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task A_trigger_due_sooner_or_missing_is_left_alone()
    {
        await AddAsync("job");
        var due = (await _scheduler.GetTrigger(new TriggerKey("job")))!.GetNextFireTimeUtc();

        Assert.True(await StartupSequence.PullForwardAsync(_scheduler, new TriggerKey("job"), DateTimeOffset.UtcNow.AddHours(2), default));
        Assert.Equal(due, (await _scheduler.GetTrigger(new TriggerKey("job")))!.GetNextFireTimeUtc());

        Assert.False(await StartupSequence.PullForwardAsync(_scheduler, new TriggerKey("missing"), DateTimeOffset.UtcNow, default));
    }

    [Fact]
    public async Task A_trigger_about_to_fire_is_not_replaced()
    {
        await AddAsync("soon", startIn: StartupSequence.DueMargin / 2);
        var due = (await _scheduler.GetTrigger(new TriggerKey("soon")))!.GetNextFireTimeUtc();

        Assert.True(await StartupSequence.PullForwardAsync(_scheduler, new TriggerKey("soon"), DateTimeOffset.UtcNow, default));
        Assert.Equal(due, (await _scheduler.GetTrigger(new TriggerKey("soon")))!.GetNextFireTimeUtc());
    }

    [Fact]
    public async Task Nothing_is_moved_once_shutdown_has_begun()
    {
        await AddAsync("job");
        var due = (await _scheduler.GetTrigger(new TriggerKey("job")))!.GetNextFireTimeUtc();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            StartupSequence.PullForwardAsync(_scheduler, new TriggerKey("job"), DateTimeOffset.UtcNow, new CancellationToken(canceled: true)));
        Assert.Equal(due, (await _scheduler.GetTrigger(new TriggerKey("job")))!.GetNextFireTimeUtc());
    }

    [Fact]
    public async Task The_chain_runs_one_job_at_a_time_in_order_then_pulls_the_followers_in()
    {
        await AddAsync("a", runMs: 300);
        await AddAsync("b");
        await AddAsync("c");
        await AddAsync("follower");
        await _scheduler.Start();

        await Sequence().RunAsync(
            _scheduler, ["a", "missing", "b", "c"], [new StartupFollower("follower", TimeSpan.FromSeconds(1))], default);

        Assert.Equal(["start:a", "end:a", "start:b", "end:b", "start:c", "end:c"], _log.Take(6));

        // Each chain trigger keeps repeating from where it was pulled to, not from its old hour.
        var next = (await _scheduler.GetTrigger(new TriggerKey("a")))!.GetNextFireTimeUtc()!.Value;
        Assert.InRange(next - DateTimeOffset.UtcNow, TimeSpan.FromHours(23), TimeSpan.FromHours(24));

        await WaitForAsync("end:follower");
        Assert.Equal("start:follower", _log.ToArray()[6]);
    }

    [Fact]
    public async Task A_step_that_runs_too_long_does_not_hold_up_the_rest()
    {
        await AddAsync("slow", runMs: 3000);
        await AddAsync("next");
        await _scheduler.Start();

        await Sequence(stepTimeout: TimeSpan.FromMilliseconds(300)).RunAsync(_scheduler, ["slow", "next"], [], default);

        Assert.Equal(["start:slow", "start:next", "end:next"], _log.ToArray());
    }

    [Fact]
    public async Task A_job_already_running_from_its_own_trigger_is_waited_for()
    {
        await _scheduler.ScheduleJob(
            JobBuilder.Create<RecordingJob>().WithIdentity("early").UsingJobData(RecordingJob.RunMsKey, 300).Build(),
            TriggerBuilder.Create().WithIdentity("early").StartNow().Build());
        await AddAsync("after");
        await _scheduler.Start();
        await WaitForAsync("start:early");

        await Sequence().RunAsync(_scheduler, ["early", "after"], [], default);

        Assert.Equal(["start:early", "end:early", "start:after", "end:after"], _log.ToArray());
    }

    [DisallowConcurrentExecution]
    public sealed class RecordingJob : IJob
    {
        public const string LogKey = "log";
        public const string RunMsKey = "runMs";

        public async Task Execute(IJobExecutionContext context)
        {
            var log = (ConcurrentQueue<string>)context.Scheduler.Context[LogKey];
            var name = context.JobDetail.Key.Name;
            log.Enqueue("start:" + name);
            await Task.Delay(context.MergedJobDataMap.GetInt(RunMsKey));
            log.Enqueue("end:" + name);
        }
    }
}
