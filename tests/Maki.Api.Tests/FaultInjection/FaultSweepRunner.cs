using System.Text;
using Maki.Api.Hubs;
using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Api.Services.Upscaling;
using Maki.Core.Download;
using Maki.Core.Kavita;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests.FaultInjection;

internal sealed record StepAuditOutcome(
    int Step,
    string StepName,
    CutMode Mode,
    bool OperationCompletedBeforeFault,
    IReadOnlyList<InvariantViolation> Violations,
    string? ErrorSummary);

internal sealed record SweepResult(
    string OperationName,
    CutMode Mode,
    int TotalStepsTested,
    IReadOnlyList<StepAuditOutcome> Outcomes)
{
    public IReadOnlyList<StepAuditOutcome> Failures =>
        Outcomes.Where(o => o.Violations.Count > 0).ToList();

    public string FormatSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Operation: {OperationName} | Mode: {Mode} | Steps cut: {TotalStepsTested} | Failures: {Failures.Count}");
        foreach (var f in Failures)
        {
            sb.AppendLine($"  Step {f.Step} ({f.StepName}):");
            foreach (var v in f.Violations)
            {
                sb.AppendLine($"    [Rule {v.Rule}] {v.Message}");
            }
        }

        return sb.ToString();
    }
}

/// <summary>
/// Shared startup recovery and housekeeping runner using Maki's real production services.
/// </summary>
internal static class FaultRecoveryRunner
{
    public static async Task RunStartupRecoveryAsync(
        FaultWorkspace workspace,
        FakeAppSettings? settings = null,
        bool runHousekeeping = false,
        bool ageTempFilesForHousekeeping = false,
        bool ageTrashPastRetention = false,
        CancellationToken ct = default)
    {
        workspace.ClearDbPools();
        var appSettings = settings ?? new FakeAppSettings();

        // 1. Download queue startup recovery (resets non-Torrent in-flight -> Queued, Direct+Importing -> AwaitingImport)
        var scopeFactory = workspace.CreateScopeFactory(interceptFaults: false);
        var registry = new SourceRegistry([]);
        var availability = new SourceAvailability(appSettings, registry);
        var queue = new DownloadQueueService(
            scopeFactory,
            TimeProvider.System,
            Sources.Resolver(registry, availability),
            NullLogger<DownloadQueueService>.Instance);
        using var batches = new DownloadBatchNotifier(
            new RecordingNotifications(),
            new RecordingInbox(),
            new TestLocalizer(),
            new TestUserLocaleResolver(),
            TimeProvider.System,
            NullLogger<DownloadBatchNotifier>.Instance);
        var worker = new DownloadWorkerHostedService(
            queue,
            batches,
            scopeFactory,
            NullLogger<DownloadWorkerHostedService>.Instance,
            new DownloadPauseService(appSettings, TimeProvider.System),
            new DownloadDiskHold(scopeFactory, TimeProvider.System, NullLogger<DownloadDiskHold>.Instance));
        await worker.RecoverAsync(ct);

        // 2. Health operation recovery (deleting / applying journals)
        using (var db = workspace.NewContext())
        {
            var healthOps = CreateHealthOperationService(db, workspace, appSettings);
            await healthOps.RecoverAsync(ct);
        }

        // 3. Optional HousekeepingJob (with UpgradeTrashService.PurgeAsync + tmp sweeps + backup sweeps)
        if (runHousekeeping)
        {
            if (ageTempFilesForHousekeeping)
            {
                FaultWorkspace.AgeFilesUnder(Path.Combine(workspace.LibraryDir, ".maki", "tmp"), TimeSpan.FromDays(2));
                FaultWorkspace.AgeFilesUnder(Path.Combine(workspace.SecondaryLibraryDir, ".maki", "tmp"), TimeSpan.FromDays(2));
                FaultWorkspace.AgeFilesUnder(workspace.Paths.DownloadCacheDir, TimeSpan.FromHours(2));
                FaultWorkspace.AgeFilesUnder(Path.Combine(workspace.ConfigDir, "backups"), TimeSpan.FromDays(2));
            }

            if (ageTrashPastRetention)
            {
                // Age files in .maki-trash past default 14-day retention to test whether
                // HousekeepingJob ever deletes an unreferenced or unstamped only copy!
                FaultWorkspace.AgeFilesUnder(Path.Combine(workspace.LibraryDir, ".maki-trash"), TimeSpan.FromDays(30));
            }

            using var db = workspace.NewContext();
            var trashService = new UpgradeTrashService(db, appSettings, NullLogger<UpgradeTrashService>.Instance);
            var upscaleCache = new UpscaleCache(workspace.Paths, appSettings, NullLogger<UpscaleCache>.Instance);
            var healthOps = CreateHealthOperationService(db, workspace, appSettings);
            var housekeeping = new HousekeepingJob(
                db, workspace.Paths, trashService, upscaleCache,
                NullLogger<HousekeepingJob>.Instance,
                creditNotices: null,
                healthOperations: healthOps);
            await housekeeping.Execute(new TestJobContext(ct: ct));
        }
    }

    internal static HealthOperationService CreateHealthOperationService(
        MakiDbContext db, FaultWorkspace workspace, FakeAppSettings settings)
    {
        var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance);
        var registry = new SourceRegistry([]);
        var availability = new SourceAvailability(settings, registry);
        var scopeFactory = workspace.CreateScopeFactory(interceptFaults: false);
        var resolver = Sources.Resolver(registry, availability);
        var queue = new DownloadQueueService(
            scopeFactory,
            TimeProvider.System,
            resolver,
            NullLogger<DownloadQueueService>.Instance);
        var events = new EventBroadcaster(new NoopHubContext(), scopeFactory);
        var kavita = new KavitaScanService(
            new KavitaClient(new StubHttpClientFactory("{}")),
            settings,
            scopeFactory,
            NullLogger<KavitaScanService>.Instance);
        var quality = TestQuality.Create(registry);
        return new HealthOperationService(
            db,
            queue,
            resolver,
            archives,
            events,
            kavita,
            quality,
            workspace.Paths,
            NullLogger<HealthOperationService>.Instance);
    }

    /// <summary>True when MAKI_FAULT_FULL_SWEEP=1 is set (for deep local audits); false in fast CI mode.</summary>
    public static bool IsFullSweepEnabled =>
        string.Equals(Environment.GetEnvironmentVariable("MAKI_FAULT_FULL_SWEEP"), "1", StringComparison.Ordinal);
}
