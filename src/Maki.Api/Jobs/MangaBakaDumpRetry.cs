namespace Maki.Api.Jobs;

public sealed class MangaBakaDumpRetry(TimeSpan? firstDelay = null) {
    public static readonly TriggerKey RetryTriggerKey = new("mangabaka-dump-retry");
    public static readonly TriggerKey ScheduleTriggerKey = new("mangabaka-dump-trigger");
    public static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MaxDelay = TimeSpan.FromHours(6);
    private readonly TimeSpan _firstDelay = firstDelay ?? FirstDelay;
    private int _failures;
    public static TimeSpan DelayAfter(int failures, TimeSpan? firstDelay = null) {
        var delay = firstDelay ?? FirstDelay;
        for (var i = 1; i < failures && delay < MaxDelay; i++) delay *= 2;
        return delay < MaxDelay ? delay : MaxDelay;
    }

    public async Task<DateTimeOffset?> OnFailureAsync(IScheduler scheduler, bool dumpUnusable, DateTimeOffset now, CancellationToken ct) {
        if (!dumpUnusable) {
            Interlocked.Exchange(ref _failures, 0);
            return null;
        }
        var at = now + DelayAfter(Interlocked.Increment(ref _failures), _firstDelay);
        if ((await scheduler.GetTrigger(ScheduleTriggerKey, ct))?.GetNextFireTimeUtc() is { } next && next <= at) return null;
        var trigger = TriggerBuilder.Create().WithIdentity(RetryTriggerKey).ForJob(MangaBakaDumpRefreshJob.Key).StartAt(at).Build();
        // Quartz keeps a trigger rescheduled from inside the run it fired rather than deleting it.
        if (await scheduler.CheckExists(RetryTriggerKey, ct)) await scheduler.RescheduleJob(RetryTriggerKey, trigger, ct);
        else await scheduler.ScheduleJob(trigger, ct);
        return at;
    }

    public async Task OnSuccessAsync(IScheduler scheduler, CancellationToken ct) {
        Interlocked.Exchange(ref _failures, 0);
        await scheduler.UnscheduleJob(RetryTriggerKey, ct);
    }
}
