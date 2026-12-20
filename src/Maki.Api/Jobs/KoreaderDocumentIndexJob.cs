namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class KoreaderDocumentIndexJob(KoreaderDocumentIndexer indexer, KoreaderPushWriter pushes) : IJob {
    public static readonly JobKey Key = new("koreader-document-index");
    static readonly TimeSpan TriggerAtMostEvery = Mins(10);
    const string Early = "early";
    static long _lastTriggerTicks;
    public async Task Execute(IJobExecutionContext context) {

        var early = context.MergedJobDataMap.TryGetValue(Early, out var flag) && flag is true;
        var added = await indexer.RunAsync(context.CancellationToken, onlyNew: early);
        pushes.RetryWaiting(failedOnly: added == 0);
    }

    public static async Task TriggerSoonAsync(ISchedulerFactory schedulerFactory, ILogger logger, Func<Task<bool>> needed) {
        try {
            var now = UtcNow.Ticks;
            var last = Interlocked.Read(ref _lastTriggerTicks);
            if (now - last < TriggerAtMostEvery.Ticks || !await needed() ||
                Interlocked.CompareExchange(ref _lastTriggerTicks, now, last) != last)
                return;
            var scheduler = await schedulerFactory.GetScheduler();
            await scheduler.TriggerJob(Key, new JobDataMap { [Early] = true });
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.LogDebug(ex, "Could not trigger the KOReader document index");
        }
    }
}
