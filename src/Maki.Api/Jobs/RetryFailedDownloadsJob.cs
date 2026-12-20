namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class RetryFailedDownloadsJob(DownloadQueueService queue, SettingsService settings, ILogger<RetryFailedDownloadsJob> logger) : IJob {
    private const int DefaultMaxAttempts = 5;
    public async Task Execute(IJobExecutionContext context) {
        var ct = context.CancellationToken;
        var orphaned = await queue.SweepOrphanedAsync(ct);
        if (orphaned > 0) logger.LogWarning("Re-queued {Count} download(s) left in flight with no worker", orphaned);
        if (await settings.GetAsync(SettingKeys.DownloadRetryEnabled, ct) == "false") return;
        var maxAttempts = int.TryParse(await settings.GetAsync(SettingKeys.DownloadRetryMaxAttempts, ct), out var n)
            ? n
            : DefaultMaxAttempts;
        var requeued = await queue.RequeueEligibleFailuresAsync(maxAttempts, ct);
        if (requeued > 0) logger.LogInformation("Re-queued {Count} failed download(s) for automatic retry", requeued);
    }
}
