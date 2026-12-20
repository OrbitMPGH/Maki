namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class MangaBakaTableBackfillJob(
    MangaBakaDumpService dumpService, MangaBakaDumpOptions dumpOptions, ArtifactBuildGate gate,
    ILogger<MangaBakaTableBackfillJob> logger) : IJob {
    public static readonly JobKey Key = new("mangabaka-table-backfill");
    public async Task Execute(IJobExecutionContext context) {
        var ct = context.CancellationToken;
        if (dumpOptions.Shared) return;
        try {
            using var build = await gate.EnterAsync(nameof(MangaBakaTableBackfillJob), ct);
            if (await dumpService.EnsureBrowseIndexesAsync(ct)) {
                build.MarkBuilt();
                PageCache.DropAfterScan(dumpOptions.DatabasePath);
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // Shutdown mid-backfill: the transaction rolls back and the next start tries again.
        } catch (Exception ex) {
            // The dump refresh backfills as well, so this only delays the speed-up.
            logger.LogWarning(ex, "Backfilling the MangaBaka browse and franchise tables failed");
        }
    }
}
