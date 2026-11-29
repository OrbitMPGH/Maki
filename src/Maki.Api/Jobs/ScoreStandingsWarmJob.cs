using Maki.Metadata.MangaBaka;
using Quartz;

namespace Maki.Api.Jobs;

/// <summary>
/// Builds <see cref="ScoreStandings"/> shortly after startup and again after a dump install, so the
/// first Discover detail card does not scan the browse table itself. On a NAS that scan landed on
/// the card's request while the search was reading its own indexes from the same disk.
/// </summary>
[DisallowConcurrentExecution]
public class ScoreStandingsWarmJob(
    ScoreStandings standings,
    ArtifactBuildGate gate,
    ILogger<ScoreStandingsWarmJob> logger) : IJob
{
    public static readonly JobKey Key = new("score-standings-warm");

    public async Task Execute(IJobExecutionContext context)
    {
        var ct = context.CancellationToken;
        try
        {
            // Behind the browse-table backfill and any dump install, which also hold the gate:
            // before the backfill the scan would read the 6 KB series rows instead.
            using var build = await gate.EnterAsync(nameof(ScoreStandingsWarmJob), ct);
            await standings.WarmAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // The detail card builds it on demand, so this only costs the first card its speed.
            logger.LogWarning(ex, "Building the score standings failed");
        }
    }
}
