namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class MangaBakaDumpRefreshJob(
    MangaBakaDumpService dumpService, MangaBakaDumpOptions dumpOptions, MangaBakaDumpStatus dumpStatus, EventBroadcaster events,
    ISchedulerFactory schedulerFactory, ArtifactBuildGate gate, MangaBakaDumpRetry retry, ShortlistMergeService shortlistMerge,
    ILogger<MangaBakaDumpRefreshJob> logger) : IJob {
    public static readonly JobKey Key = new("mangabaka-dump");
    static readonly TimeSpan PushInterval = Secs(1);
    public async Task Execute(IJobExecutionContext context) {
        if (dumpOptions.Shared) {
            if (File.Exists(dumpOptions.DatabasePath))
                logger.LogInformation("The MangaBaka dump at {Path} is shared; the instance that owns it refreshes it", dumpOptions.DatabasePath);
            else
                logger.LogWarning("No MangaBaka dump at the shared path {Path}; start the instance that owns it so it downloads one", dumpOptions.DatabasePath);
            return;
        }
        try {

            using var build = await gate.EnterAsync(nameof(MangaBakaDumpRefreshJob), context.CancellationToken);

            var installed = await RunWithProgressAsync(context.CancellationToken);
            await retry.OnSuccessAsync(context.Scheduler, context.CancellationToken);

            var backfilled = await dumpService.EnsureBrowseIndexesAsync(context.CancellationToken);
            if (installed || backfilled) {
                build.MarkBuilt();

                PageCache.DropAfterScan(dumpOptions.DatabasePath);
            }
            if (installed) {

                var scheduler = await schedulerFactory.GetScheduler(context.CancellationToken);
                await scheduler.TriggerJob(DiscoverCacheWarmJob.Key, context.CancellationToken);
                await scheduler.TriggerJob(ScoreStandingsWarmJob.Key, context.CancellationToken);
                await scheduler.TriggerJob(FollowedCreatorReleaseJob.Key, context.CancellationToken);
                await scheduler.TriggerJob(RelatedWorkWatchJob.Key, context.CancellationToken);

                try { await shortlistMerge.RekeyAsync(context.CancellationToken); } catch (Exception ex) when (ex is not OperationCanceledException) {
                    logger.LogWarning(ex, "Could not move shortlist entries onto merged MangaBaka ids");
                }
            }
        } catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested) {

        } catch (Exception ex) {

            logger.LogWarning(ex, "MangaBaka dump refresh failed");
            context.ReportFailure(ex);
            await ScheduleRetryAsync(context);
        }
    }

    async Task ScheduleRetryAsync(IJobExecutionContext context) {
        try {
            var unusable = dumpService.Damaged || !(await dumpService.GetStatusAsync(context.CancellationToken)).Present;
            if (await retry.OnFailureAsync(context.Scheduler, unusable, DateTimeOffset.UtcNow, context.CancellationToken)
                is { } at)
                logger.LogInformation("No usable MangaBaka dump is installed; trying again at {At:u}", at);
        } catch (Exception ex) when (!context.CancellationToken.IsCancellationRequested) {
            logger.LogWarning(ex, "Could not schedule a retry of the MangaBaka dump download");
        }
    }

    async Task<bool> RunWithProgressAsync(CancellationToken ct) {
        var refresh = dumpService.RefreshAsync(ct);
        try {
            while (!refresh.IsCompleted) {

                await Task.WhenAny(refresh, Task.Delay(PushInterval, CancellationToken.None));
                if (!refresh.IsCompleted) await PushAsync(ct);
            }
            var installed = await refresh;
            await PushAsync(ct);
            return installed;
        } catch {

            await PushAsync(CancellationToken.None);
            throw;
        }
    }

    async Task PushAsync(CancellationToken ct) {
        try { await events.DumpProgress(dumpStatus.Snapshot()); } catch (Exception ex) when (!ct.IsCancellationRequested) {

            logger.LogDebug(ex, "Could not push MangaBaka dump progress");
        }
    }
}
