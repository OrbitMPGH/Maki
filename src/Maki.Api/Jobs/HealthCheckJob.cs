namespace Maki.Api.Jobs;
[DisallowConcurrentExecution]
public class HealthCheckJob(HealthMonitor monitor) : IJob {
    public static readonly JobKey Key = new("health-check");
    private static long _lastRequested = long.MinValue;
    public Task Execute(IJobExecutionContext context) => monitor.RefreshAsync(context.CancellationToken);
    public static async Task RequestSoonAsync(ISchedulerFactory schedulerFactory, ILogger logger) {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastRequested);
        if ((last != long.MinValue && now - last < 60_000) || Interlocked.CompareExchange(ref _lastRequested, now, last) != last)
            return;
        try {
            var scheduler = await schedulerFactory.GetScheduler();
            await scheduler.TriggerJob(Key);
        } catch (Exception ex) { logger.LogDebug(ex, "Could not trigger an early health check"); }
    }
}
