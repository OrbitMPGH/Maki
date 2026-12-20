namespace Maki.Api.Jobs;

public abstract class ArtifactInstallJobBase(ArtifactBuildGate gate, IMessageCatalog messages, ILogger logger, string gateName, string label, string failLabel) : IJob {
    public const string ForceKey = "force";
    public async Task Execute(IJobExecutionContext context) {
        var force = context.MergedJobDataMap.TryGetValue(ForceKey, out var flag) && flag is true;
        try {

            using var build = await gate.EnterAsync(gateName, context.CancellationToken);
            var (installed, reason, args) = await InstallCoreAsync(force, context.CancellationToken);
            if (installed) {
                build.MarkBuilt();
                logger.LogInformation("{Label}: {Outcome}", label, Outcome(reason, args));
            } else {
                // Prebuilt artifacts cannot be built locally, so routine "skipped/not installed" outcomes stay at Debug.
                logger.LogDebug("{Label} not installed: {Outcome}", label, Outcome(reason, args));
            }
        } catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested) { } catch (Exception ex) {
            logger.LogWarning(ex, "{FailLabel} check failed", failLabel);
            context.ReportFailure(ex);
        }
    }

    protected abstract Task<(bool Installed, string Reason, object? Args)> InstallCoreAsync(bool force, CancellationToken ct);
    protected string Outcome(string reason, object? args) => messages.GetFor(SupportedLanguages.Default, reason, args);
}

[DisallowConcurrentExecution]
public class RecoGraphJob(RecoGraphInstaller installer, ArtifactBuildGate gate, IMessageCatalog messages, ILogger<RecoGraphJob> logger)
    : ArtifactInstallJobBase(gate, messages, logger, nameof(RecoGraphJob), "Co-recommendation graph", "Co-recommendation graph") {
    public static readonly JobKey Key = new("reco-graph");
    protected override async Task<(bool, string, object?)> InstallCoreAsync(bool force, CancellationToken ct) { var r = await installer.InstallAsync(force, ct); return (r.Installed, r.Reason, r.ReasonArgs); }
}

[DisallowConcurrentExecution]
public class CoReadJob(CoReadInstaller installer, ArtifactBuildGate gate, IMessageCatalog messages, ILogger<CoReadJob> logger)
    : ArtifactInstallJobBase(gate, messages, logger, nameof(CoReadJob), "Co-read graph", "Co-read graph") {
    public static readonly JobKey Key = new("coread-graph");
    protected override async Task<(bool, string, object?)> InstallCoreAsync(bool force, CancellationToken ct) { var r = await installer.InstallAsync(force, ct); return (r.Installed, r.Reason, r.ReasonArgs); }
}

[DisallowConcurrentExecution]
public class EaseJob(EaseInstaller installer, ArtifactBuildGate gate, IMessageCatalog messages, ILogger<EaseJob> logger)
    : ArtifactInstallJobBase(gate, messages, logger, nameof(EaseJob), "Also-finished table", "Also-finished table") {
    public static readonly JobKey Key = new("ease-table");
    protected override async Task<(bool, string, object?)> InstallCoreAsync(bool force, CancellationToken ct) { var r = await installer.InstallAsync(force, ct); return (r.Installed, r.Reason, r.ReasonArgs); }
}

[DisallowConcurrentExecution]
public class PrebuiltIndexJob(PrebuiltIndexInstaller installer, ArtifactBuildGate gate, IMessageCatalog messages, ILogger<PrebuiltIndexJob> logger)
    : ArtifactInstallJobBase(gate, messages, logger, nameof(PrebuiltIndexJob), "Prebuilt embedding index", "Prebuilt embedding index") {
    public static readonly JobKey Key = new("prebuilt-index");
    protected override async Task<(bool, string, object?)> InstallCoreAsync(bool force, CancellationToken ct) { var r = await installer.InstallAsync(force, ct); return (r.Installed, r.Reason, r.ReasonArgs); }
}

[DisallowConcurrentExecution]
public class ReaderCohortJob(ReaderCohortInstaller installer, ArtifactBuildGate gate, IMessageCatalog messages, ILogger<ReaderCohortJob> logger)
    : ArtifactInstallJobBase(gate, messages, logger, nameof(ReaderCohortJob), "Reader cohorts", "Reader cohort") {
    public static readonly JobKey Key = new("reader-cohorts");
    protected override async Task<(bool, string, object?)> InstallCoreAsync(bool force, CancellationToken ct) { var r = await installer.InstallAsync(force, ct); return (r.Installed, r.Reason, r.ReasonArgs); }
}

[DisallowConcurrentExecution]
public class TasteVectorJob(TasteVectorInstaller installer, ArtifactBuildGate gate, IMessageCatalog messages, ILogger<TasteVectorJob> logger)
    : ArtifactInstallJobBase(gate, messages, logger, nameof(TasteVectorJob), "Behavioural vectors", "Behavioural vector") {
    public static readonly JobKey Key = new("taste-vectors");
    protected override async Task<(bool, string, object?)> InstallCoreAsync(bool force, CancellationToken ct) { var r = await installer.InstallAsync(force, ct); return (r.Installed, r.Reason, r.ReasonArgs); }
}

[DisallowConcurrentExecution]
public class FeelVectorJob(FeelVectorInstaller installer, ArtifactBuildGate gate, IMessageCatalog messages, ILogger<FeelVectorJob> logger)
    : ArtifactInstallJobBase(gate, messages, logger, nameof(FeelVectorJob), "Feel vectors", "Feel vector") {
    public static readonly JobKey Key = new("feel-vectors");
    protected override async Task<(bool, string, object?)> InstallCoreAsync(bool force, CancellationToken ct) { var r = await installer.InstallAsync(force, ct); return (r.Installed, r.Reason, r.ReasonArgs); }
}

[DisallowConcurrentExecution]
public class PageShareJob(
    PageShareInstaller installer, ArtifactBuildGate gate, IMessageCatalog messages, ILogger<PageShareJob> logger,
    FeelPageShare? feel = null) : IJob {
    public static readonly JobKey Key = new("page-share");
    public const string ForceKey = "force";
    public async Task Execute(IJobExecutionContext context) {
        var force = context.MergedJobDataMap.TryGetValue(ForceKey, out var flag) && flag is true;
        try {
            using var build = await gate.EnterAsync(nameof(PageShareJob), context.CancellationToken);
            PageShareInstaller[] installers = feel is null ? [installer] : [installer, feel.Installer];
            foreach (var each in installers) {
                var r = await each.InstallAsync(force, context.CancellationToken);
                var text = messages.GetFor(SupportedLanguages.Default, r.Reason, r.ReasonArgs);
                if (r.Installed) { build.MarkBuilt(); logger.LogInformation("Page-share table ({Tag}): {Outcome}", each.Tag, text); } else logger.LogDebug("Page-share table ({Tag}) not installed: {Outcome}", each.Tag, text);
            }
        } catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested) { } catch (Exception ex) { logger.LogWarning(ex, "Page-share table check failed"); context.ReportFailure(ex); }
    }
}
