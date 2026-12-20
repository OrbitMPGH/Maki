namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class ChapterFileMeasureJob(ChapterFileMeasureService measure, ILogger<ChapterFileMeasureJob> logger) : IJob {
    public static readonly JobKey Key = new("chapter-file-measure");
    public async Task Execute(IJobExecutionContext context) {
        if (!await measure.RunAsync(context.CancellationToken))
            logger.LogDebug("Chapter file measurement skipped; one is already running");
    }

    public static async Task TriggerAsync(ISchedulerFactory schedulerFactory, ILogger logger) {
        try {
            var scheduler = await schedulerFactory.GetScheduler();
            await scheduler.TriggerJob(Key);
        } catch (Exception ex) { logger.LogDebug(ex, "Could not trigger chapter file measurement"); }
    }
}
