using Maki.Api.Services;
using Maki.Api.Localization;
using Maki.Core.Localization;
using Maki.Metadata.Ranking;
using Quartz;

namespace Maki.Api.Jobs;

/// <summary>
/// Installs the personal-shelf ranker published alongside Maki (<c>ranker-v1-latest</c>). Same shape
/// as <see cref="PageShareJob"/>: the bundle cannot be built locally, so a missing one is every
/// install's normal state and logs at debug.
/// </summary>
[DisallowConcurrentExecution]
public class RankerJob(
    RankerInstaller installer, ArtifactBuildGate gate, IMessageCatalog messages, ILogger<RankerJob> logger) : IJob
{
    public static readonly JobKey Key = new("ranker");

    /// <summary>Job-data flag set by the manual trigger: run even when the freshness check would skip.</summary>
    public const string ForceKey = "force";

    public async Task Execute(IJobExecutionContext context)
    {
        var force = context.MergedJobDataMap.TryGetValue(ForceKey, out var flag) && flag is true;

        try
        {
            using var build = await gate.EnterAsync(nameof(RankerJob), context.CancellationToken);
            var result = await installer.InstallAsync(force, context.CancellationToken);
            if (result.Installed)
            {
                build.MarkBuilt();
                logger.LogInformation("Ranker: {Outcome}", Outcome(result.Reason, result.ReasonArgs));
            }
            else
            {
                logger.LogDebug("Ranker not installed: {Outcome}", Outcome(result.Reason, result.ReasonArgs));
            }
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Ranker check failed");
            context.ReportFailure(ex);
        }
    }

    private string Outcome(string reason, object? args) => messages.GetFor(SupportedLanguages.Default, reason, args);
}
