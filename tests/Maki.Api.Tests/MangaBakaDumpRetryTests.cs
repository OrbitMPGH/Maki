using System.Collections.Specialized;
using Quartz;
using Quartz.Impl;
using Quartz.Spi;
namespace Maki.Api.Tests;
public class MangaBakaDumpRetryTests : IAsyncLifetime {
    private readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds());
    private IScheduler _scheduler = null!;
    public async Task InitializeAsync() {
        _scheduler = await new StdSchedulerFactory(new NameValueCollection { ["quartz.scheduler.instanceName"] = "dump-retry-" + Guid.NewGuid().ToString("N"), }).GetScheduler();
        await _scheduler.AddJob(JobBuilder.Create<MangaBakaDumpRefreshJob>().WithIdentity(MangaBakaDumpRefreshJob.Key).StoreDurably().Build(), replace: true);
    }
    public Task DisposeAsync() => _scheduler.Shutdown();
    private Task ScheduleRegularAt(DateTimeOffset at) => _scheduler.ScheduleJob(TriggerBuilder.Create().WithIdentity(MangaBakaDumpRetry.ScheduleTriggerKey).ForJob(MangaBakaDumpRefreshJob.Key).StartAt(at).WithSimpleSchedule(s => s.WithIntervalInHours(6).RepeatForever()).Build());
    private async Task<DateTimeOffset?> RetryAt() => (await _scheduler.GetTrigger(MangaBakaDumpRetry.RetryTriggerKey))?.GetNextFireTimeUtc();
    [Fact] public void The_delay_starts_at_the_first_delay_and_grows_until_it_reaches_the_schedule() {
        Equal(MangaBakaDumpRetry.FirstDelay, MangaBakaDumpRetry.DelayAfter(1));
        var delays = Enumerable.Range(1, 40).Select(n => MangaBakaDumpRetry.DelayAfter(n)).ToList();
        for (var i = 1; i < delays.Count; i++) {
            True(delays[i] >= delays[i - 1], $"delay {i + 1} shrank");
            if (delays[i - 1] < MangaBakaDumpRetry.MaxDelay) {
                True(delays[i] > delays[i - 1], $"delay {i + 1} did not grow below the cap");
            }
        }
        All(delays, d => True(d <= MangaBakaDumpRetry.MaxDelay));
        Equal(MangaBakaDumpRetry.MaxDelay, delays[^1]);
    }
    [Fact] public async Task A_failed_first_download_retries_sooner_each_time_backing_off() {
        await ScheduleRegularAt(Now.AddHours(6));
        var retry = new MangaBakaDumpRetry();
        var first = await retry.OnFailureAsync(_scheduler, dumpUnusable: true, Now, default);
        Equal(Now + MangaBakaDumpRetry.FirstDelay, first);
        Equal(first, await RetryAt());
        var second = await retry.OnFailureAsync(_scheduler, dumpUnusable: true, Now, default);
        True(second > first);
        Equal(second, await RetryAt());
    }
    [Fact] public async Task No_retry_is_added_when_the_schedule_runs_first() { await ScheduleRegularAt(Now.AddMinutes(10)); Null(await new MangaBakaDumpRetry().OnFailureAsync(_scheduler, dumpUnusable: true, Now, default)); Null(await RetryAt()); }
    [Fact] public async Task A_failed_refresh_of_an_installed_dump_keeps_the_schedule() { await ScheduleRegularAt(Now.AddHours(6)); Null(await new MangaBakaDumpRetry().OnFailureAsync(_scheduler, dumpUnusable: false, Now, default)); Null(await RetryAt()); }
    [Fact] public async Task A_failed_run_schedules_a_retry_that_reschedules_itself_when_it_fails_too() {
        var dir = Directory.CreateDirectory(Combine(GetTempPath(), "maki-dump-retry-" + Guid.NewGuid().ToString("N")));
        try {
            var http = new FailingDumpHttp();
            var status = new MangaBakaDumpStatus();
            var dumpOptions = new MangaBakaDumpOptions(Combine(dir.FullName, "mangabaka.db"), dir.FullName);
            var dumpService = new MangaBakaDumpService(http, dumpOptions, new FakeAppSettings(), status, NullLogger<MangaBakaDumpService>.Instance);
            var job = new MangaBakaDumpRefreshJob(dumpService, dumpOptions, status, new EventBroadcaster(null!, null!), schedulerFactory: null!, new ArtifactBuildGate(NullLogger<ArtifactBuildGate>.Instance), new MangaBakaDumpRetry(Ms(200)), new ShortlistMergeService(null!, new MangaBakaLocalStore(dumpOptions, NullLogger<MangaBakaLocalStore>.Instance),
                    NullLogger<ShortlistMergeService>.Instance),
                NullLogger<MangaBakaDumpRefreshJob>.Instance);
            _scheduler.JobFactory = new OneJob(job);
            await _scheduler.Start();
            await _scheduler.TriggerJob(MangaBakaDumpRefreshJob.Key);
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (http.Calls < 3 && DateTime.UtcNow < deadline) { await Task.Delay(50); }
            True(http.Calls >= 3, $"only {http.Calls} attempts");
            NotNull(status.Snapshot().LastError);
        } finally {
            await _scheduler.Shutdown(waitForJobsToComplete: true);
            try { dir.Delete(recursive: true); } catch (IOException) { }
        }
    }
    [Fact] public async Task Success_resets_the_backoff_and_drops_the_pending_retry() {
        await ScheduleRegularAt(Now.AddHours(6));
        var retry = new MangaBakaDumpRetry();
        await retry.OnFailureAsync(_scheduler, dumpUnusable: true, Now, default);
        await retry.OnFailureAsync(_scheduler, dumpUnusable: true, Now, default);
        await retry.OnSuccessAsync(_scheduler, default);
        Null(await RetryAt());
        Equal(Now + MangaBakaDumpRetry.FirstDelay, await retry.OnFailureAsync(_scheduler, dumpUnusable: true, Now, default));
    }
    private sealed class OneJob(IJob job) : IJobFactory {
        public IJob NewJob(TriggerFiredBundle bundle, IScheduler scheduler) => job;
        public void ReturnJob(IJob job) {
        }
    }
    private sealed class FailingDumpHttp : IHttpClientFactory {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public HttpClient CreateClient(string name) => new(new Handler(this)) { BaseAddress = new Uri("https://fixture.test/") };
        private sealed class Handler(FailingDumpHttp owner) : HttpMessageHandler {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { Interlocked.Increment(ref owner._calls); return FromResult(new HttpResponseMessage(ServiceUnavailable)); }
        }
    }
}
