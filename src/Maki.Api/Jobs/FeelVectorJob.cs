using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Localization;
using Maki.Metadata.Feel;
using Quartz;

namespace Maki.Api.Jobs;

/// <summary>
/// Installs the recommendation-only feel vectors published alongside Maki. Same shape as
/// <see cref="TasteVectorJob"/>: a missing manifest is normal before publish and logs at debug,
/// and installing invalidates the vector index so it runs right after the taste vectors under
/// <see cref="ArtifactBuildGate"/>.
/// </summary>
[DisallowConcurrentExecution]
public class FeelVectorJob(
    FeelVectorInstaller installer, ArtifactBuildGate gate, IMessageCatalog messages, ILogger<FeelVectorJob> logger) : IJob
{
    public static readonly JobKey Key = new("feel-vectors");

    public const string ForceKey = "force";

    public async Task Execute(IJobExecutionContext context)
    {
        var force = context.MergedJobDataMap.TryGetValue(ForceKey, out var flag) && flag is true;

        try
        {
            using var build = await gate.EnterAsync(nameof(FeelVectorJob), context.CancellationToken);

            var result = await installer.InstallAsync(force, context.CancellationToken);
            if (result.Installed)
            {
                build.MarkBuilt();
                logger.LogInformation("Feel vectors: {Outcome}", Outcome(result.Reason, result.ReasonArgs));
            }
            else
            {
                logger.LogDebug("Feel vectors not installed: {Outcome}", Outcome(result.Reason, result.ReasonArgs));
            }
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            // Shutdown mid-download; staged file is discarded and next run retries.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Feel vector check failed");
            context.ReportFailure(ex);
        }
    }

    private string Outcome(string reason, object? args) => messages.GetFor(SupportedLanguages.Default, reason, args);
}
