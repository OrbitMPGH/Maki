using System.Collections.Concurrent;
using System.Collections.Specialized;
using Quartz;
using Quartz.Impl;
using Quartz.Impl.Triggers;
namespace Maki.Api.Tests;
public class StartupSequenceTests : IAsyncLifetime {
    private IScheduler _scheduler = null!;
    private readonly ConcurrentQueue<string> _log = new();
    private readonly StartupRuns _runs = new() { TrackAll = true };
    public async Task InitializeAsync() {
        _scheduler = await new StdSchedulerFactory(new NameValueCollection { ["quartz.scheduler.instanceName"] = "startup-sequence-" + Guid.NewGuid().ToString("N"), }).GetScheduler();
        _scheduler.Context[RecordingJob.LogKey] = _log;
        _scheduler.ListenerManager.AddJobListener(_runs);
    }
    public Task DisposeAsync() => _scheduler.Shutdown(waitForJobsToComplete: false);
    private StartupSequence Sequence(TimeSpan? stepTimeout = null) => new(new ArtifactBuildGate(NullLogger<ArtifactBuildGate>.Instance), NullLogger<StartupSequence>.Instance) { StepTimeout = stepTimeout ?? Secs(10), };
    private Task AddAsync(string name, int runMs = 50, TimeSpan? startIn = null) => _scheduler.ScheduleJob(JobBuilder.Create<RecordingJob>().WithIdentity(name).UsingJobData(RecordingJob.RunMsKey, runMs).Build(), TriggerBuilder.Create().WithIdentity(name).StartAt(DateTimeOffset.UtcNow + (startIn ?? Hours(1)))
            .WithSimpleSchedule(s => s.WithIntervalInHours(24).RepeatForever().WithMisfireHandlingInstructionFireNow()).Build());
    private async Task WaitForAsync(string entry) {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!_log.Contains(entry)) {
            True(DateTime.UtcNow < deadline, $"{entry} never happened; log: {string.Join(", ", _log)}");
            await Task.Delay(20);
        }
    }
    [Fact] public async Task Pulling_a_trigger_forward_keeps_its_identity_and_repeat_schedule() {
        await AddAsync("job");
        var at = DateTimeOffset.UtcNow.AddMinutes(1);
        True(await StartupSequence.PullForwardAsync(_scheduler, new TriggerKey("job"), at, default));
        var moved = IsType<SimpleTriggerImpl>(await _scheduler.GetTrigger(new TriggerKey("job")));
        Equal(new JobKey("job"), moved.JobKey);
        Equal(Hours(24), moved.RepeatInterval);
        Equal(SimpleTriggerImpl.RepeatIndefinitely, moved.RepeatCount);
        Equal(MisfireInstruction.SimpleTrigger.FireNow, moved.MisfireInstruction);
        Equal(at.ToUnixTimeSeconds(), moved.GetNextFireTimeUtc()!.Value.ToUnixTimeSeconds());
    }
    [Fact] public async Task A_trigger_due_sooner_or_missing_is_left_alone() {
        await AddAsync("job");
        var due = (await _scheduler.GetTrigger(new TriggerKey("job")))!.GetNextFireTimeUtc();
        True(await StartupSequence.PullForwardAsync(_scheduler, new TriggerKey("job"), DateTimeOffset.UtcNow.AddHours(2), default));
        Equal(due, (await _scheduler.GetTrigger(new TriggerKey("job")))!.GetNextFireTimeUtc());
        False(await StartupSequence.PullForwardAsync(_scheduler, new TriggerKey("missing"), DateTimeOffset.UtcNow, default));
    }
    [Fact] public async Task A_trigger_about_to_fire_is_not_replaced() {
        await AddAsync("soon", startIn: StartupSequence.DueMargin / 2);
        var due = (await _scheduler.GetTrigger(new TriggerKey("soon")))!.GetNextFireTimeUtc();
        True(await StartupSequence.PullForwardAsync(_scheduler, new TriggerKey("soon"), DateTimeOffset.UtcNow, default));
        Equal(due, (await _scheduler.GetTrigger(new TriggerKey("soon")))!.GetNextFireTimeUtc());
    }
    [Fact] public async Task Nothing_is_moved_once_shutdown_has_begun() {
        await AddAsync("job");
        var due = (await _scheduler.GetTrigger(new TriggerKey("job")))!.GetNextFireTimeUtc();
        await ThrowsAnyAsync<OperationCanceledException>(() => StartupSequence.PullForwardAsync(_scheduler, new TriggerKey("job"), DateTimeOffset.UtcNow, new CancellationToken(canceled: true)));
        Equal(due, (await _scheduler.GetTrigger(new TriggerKey("job")))!.GetNextFireTimeUtc());
    }
    [Fact] public async Task The_chain_runs_one_job_at_a_time_in_order_then_pulls_the_followers_in() {
        await AddAsync("a", runMs: 300);
        await AddAsync("b");
        await AddAsync("c");
        await AddAsync("follower");
        await _scheduler.Start();
        await Sequence().RunAsync(_scheduler, ["a", "missing", "b", "c"], [new StartupFollower("follower", Secs(1))], default);
        Equal(["start:a", "end:a", "start:b", "end:b", "start:c", "end:c"], _log.Take(6));
        var next = (await _scheduler.GetTrigger(new TriggerKey("a")))!.GetNextFireTimeUtc()!.Value;
        InRange(next - DateTimeOffset.UtcNow, Hours(23), Hours(24));
        await WaitForAsync("end:follower");
        Equal("start:follower", _log.ToArray()[6]);
    }
    [Fact] public async Task A_step_that_runs_too_long_does_not_hold_up_the_rest() { await AddAsync("slow", runMs: 3000); await AddAsync("next"); await _scheduler.Start(); await Sequence(stepTimeout: Ms(300)).RunAsync(_scheduler, ["slow", "next"], [], default); Equal(["start:slow", "start:next", "end:next"], _log.ToArray()); }
    [Fact] public async Task A_job_already_running_from_its_own_trigger_is_waited_for() {
        await _scheduler.ScheduleJob(JobBuilder.Create<RecordingJob>().WithIdentity("early").UsingJobData(RecordingJob.RunMsKey, 300).Build(), TriggerBuilder.Create().WithIdentity("early").StartNow().Build());
        await AddAsync("after");
        await _scheduler.Start();
        await WaitForAsync("start:early");
        await Sequence().RunAsync(_scheduler, ["early", "after"], [], default);
        Equal(["start:early", "end:early", "start:after", "end:after"], _log.ToArray());
    }
    [DisallowConcurrentExecution]
    public sealed class RecordingJob : IJob {
        public const string LogKey = "log";
        public const string RunMsKey = "runMs";
        public async Task Execute(IJobExecutionContext context) { var log = (ConcurrentQueue<string>)context.Scheduler.Context[LogKey]; var name = context.JobDetail.Key.Name; log.Enqueue("start:" + name); await Task.Delay(context.MergedJobDataMap.GetInt(RunMsKey)); log.Enqueue("end:" + name); }
    }
}
