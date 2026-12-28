using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Localization;
using Maki.Metadata.SearchProfiles;
using Quartz;

namespace Maki.Api.Jobs;

/// <summary>
/// Installs the descriptive search profiles (<c>search-profiles.db</c>) published alongside Maki.
/// Swaps in place without invalidating the main vector index.
/// </summary>
[DisallowConcurrentExecution]
public class SearchProfileJob(
    SearchProfileInstaller installer, ArtifactBuildGate gate, IMessageCatalog messages, ILogger<SearchProfileJob> logger) : IJob
{
    public static readonly JobKey Key = new("search-profiles");

    public const string ForceKey = "force";

    public async Task Execute(IJobExecutionContext context)
    {
        var force = context.MergedJobDataMap.TryGetValue(ForceKey, out var flag) && flag is true;

        try
        {
            // One heavy build at a time across every job here; see ArtifactBuildGate.
            using var build = await gate.EnterAsync(nameof(SearchProfileJob), context.CancellationToken);
            var result = await installer.InstallAsync(force, context.CancellationToken);
            if (result.Installed)
            {
                build.MarkBuilt();
                logger.LogInformation("Search profiles: {Outcome}", Outcome(result.Reason, result.ReasonArgs));
            }
            else
            {
                logger.LogDebug("Search profiles not installed: {Outcome}", Outcome(result.Reason, result.ReasonArgs));
            }
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            // Shutdown mid-download; staged file is discarded and next run retries.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Search profile check failed");
            context.ReportFailure(ex);
        }
    }

    private string Outcome(string reason, object? args) => messages.GetFor(SupportedLanguages.Default, reason, args);
}
