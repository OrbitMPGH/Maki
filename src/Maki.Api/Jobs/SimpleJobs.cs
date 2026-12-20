namespace Maki.Api.Jobs;

internal static class JobRun {
    public static async Task GuardedAsync(IJobExecutionContext context, ILogger logger, string failureMessage, Func<CancellationToken, Task> action) {
        try { await action(context.CancellationToken); } catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested) { } catch (Exception ex) { logger.LogWarning(ex, "{Message}", failureMessage); context.ReportFailure(ex); }
    }
}

[DisallowConcurrentExecution]
public class CustomSourceRepositoryJob(CustomRepositoryService repositories) : IJob {
    public Task Execute(IJobExecutionContext context) => repositories.RunDailyAsync(context.CancellationToken);
}

[DisallowConcurrentExecution]
public class ReadFileCleanupJob(ReadFileCleanupService cleanup, ILogger<ReadFileCleanupJob> logger) : IJob {
    public async Task Execute(IJobExecutionContext context) {
        var deleted = await cleanup.RunAsync(context.CancellationToken);
        if (deleted > 0) logger.LogInformation("Read file cleanup deleted {Count} files", deleted);
    }
}

[DisallowConcurrentExecution]
public class ImageCacheRebuildJob(ImageCacheRebuildService rebuild, ILogger<ImageCacheRebuildJob> logger) : IJob {
    public static readonly JobKey Key = new("image-cache-rebuild");
    public const string ForceKey = "force";
    public async Task Execute(IJobExecutionContext context) {
        var force = context.MergedJobDataMap.TryGetValue(ForceKey, out var flag) && flag is true;
        logger.LogInformation("Image cache rebuild starting (force: {Force})", force);
        if (!await rebuild.RunAsync(force, context.CancellationToken))
            logger.LogDebug("Image cache rebuild skipped; one is already running");
    }
}

[DisallowConcurrentExecution]
public class ReadingStatusAutoJob(ReadingStatusAutoService rules, ILogger<ReadingStatusAutoJob> logger) : IJob {
    public static readonly JobKey Key = new("reading-status-rules");
    public Task Execute(IJobExecutionContext context) => JobRun.GuardedAsync(context, logger, "Reading status rules failed", rules.RunAsync);
}

[DisallowConcurrentExecution]
public class ImportListJob(ImportListService importLists, ILogger<ImportListJob> logger) : IJob {
    public static readonly JobKey Key = new("import-lists");
    public Task Execute(IJobExecutionContext context) => JobRun.GuardedAsync(context, logger, "Import list pass failed", importLists.TickAsync);
}

[DisallowConcurrentExecution]
public class DropFolderImportJob(DropFolderImportService dropFolder, ILogger<DropFolderImportJob> logger) : IJob {
    public static readonly JobKey Key = new("drop-folder-import");
    public Task Execute(IJobExecutionContext context) => JobRun.GuardedAsync(context, logger, "Drop folder pass failed", ct => dropFolder.TickAsync(force: false, ct));
}

[DisallowConcurrentExecution]
public class FollowedCreatorReleaseJob(FollowedCreatorReleaseService releases, ILogger<FollowedCreatorReleaseJob> logger) : IJob {
    public static readonly JobKey Key = new("followed-creator-releases");
    public Task Execute(IJobExecutionContext context) => JobRun.GuardedAsync(context, logger, "Follow release check failed", releases.RunAsync);
}

[DisallowConcurrentExecution]
public class RelatedWorkWatchJob(RelatedWorkWatchService watch, ILogger<RelatedWorkWatchJob> logger) : IJob {
    public static readonly JobKey Key = new("related-work-watch");
    public Task Execute(IJobExecutionContext context) => JobRun.GuardedAsync(context, logger, "Related work check failed", watch.RunAsync);
}

[DisallowConcurrentExecution]
public class AnimeSignalJob(AnimeSignalSyncService signals, ILogger<AnimeSignalJob> logger) : IJob {
    public static readonly JobKey Key = new("anime-signals");
    public const string ForceKey = "force";
    public Task Execute(IJobExecutionContext context) =>
        JobRun.GuardedAsync(context, logger, "Anime signal sync failed", ct => signals.TickAsync(context.MergedJobDataMap.GetBooleanValue(ForceKey), ct));
}

[DisallowConcurrentExecution]
public class ScrobbleJob(ScrobbleService scrobbler, ILogger<ScrobbleJob> logger) : IJob {
    public static readonly JobKey Key = new("scrobble");
    public const string ForceKey = "force";
    public Task Execute(IJobExecutionContext context) =>
        JobRun.GuardedAsync(context, logger, "Scrobble sync failed", ct => scrobbler.TickAsync(context.MergedJobDataMap.GetBooleanValue(ForceKey), ct));
}

[DisallowConcurrentExecution]
public class CheckForUpdatesJob(UpdateCheckService updateCheck, IAppSettings settings, ILogger<CheckForUpdatesJob> logger) : IJob {
    public static readonly JobKey Key = new("check-for-updates");
    public async Task Execute(IJobExecutionContext context) {
        if (await settings.GetAsync(SettingKeys.UpdatesCheckForUpdates, context.CancellationToken) == "false") return;
        await JobRun.GuardedAsync(context, logger, "Update check failed", updateCheck.CheckAsync);
    }
}
