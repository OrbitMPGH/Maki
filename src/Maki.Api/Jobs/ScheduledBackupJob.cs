namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class ScheduledBackupJob(BackupService backups, IAppSettings settings, AppPaths paths, TimeProvider time, ILogger<ScheduledBackupJob> logger) : IJob {
    public static readonly JobKey Key = new("scheduled-backup");
    public const string Kind = "scheduled";
    static readonly TimeSpan Margin = Hours(2);
    public async Task Execute(IJobExecutionContext context) {
        var ct = context.CancellationToken;
        try { await RunAsync(ct); } catch (OperationCanceledException) when (ct.IsCancellationRequested) {

        } catch (Exception ex) {
            logger.LogWarning(ex, "Scheduled backup failed");
            context.ReportFailure(ex);
        }
    }

    public async Task<bool> RunAsync(CancellationToken ct) {
        if (await settings.GetAsync(BackupScheduled, ct) != "true") return false;
        var options = JsonSerializer.Deserialize<Maki.Api.Services.HealthOptions>(await settings.GetAsync(SettingKeys.HealthOptions, ct) ?? "{}", HealthScanService.Json) ?? new();
        var window = Days(Max(options.BackupDays, 1)) - Margin;
        var newest = BackupService.NewestBackupUtc(paths);
        if (newest != DateTime.MinValue && time.GetUtcNow().UtcDateTime - newest < window) return false;
        await backups.CreateAsync(Kind, ct);
        return true;
    }
}
