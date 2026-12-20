namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class ScoreStandingsWarmJob(ScoreStandings standings, ArtifactBuildGate gate, ILogger<ScoreStandingsWarmJob> logger) : IJob {
    public static readonly JobKey Key = new("score-standings-warm");
    public async Task Execute(IJobExecutionContext context) {
        var ct = context.CancellationToken;
        try {

            using var build = await gate.EnterAsync(nameof(ScoreStandingsWarmJob), ct);
            await standings.WarmAsync(ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { } catch (Exception ex) {

            logger.LogWarning(ex, "Building the score standings failed");
        }
    }
}
