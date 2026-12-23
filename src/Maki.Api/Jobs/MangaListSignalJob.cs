using Maki.Api.Services;
using Quartz;

namespace Maki.Api.Jobs;

/// <summary>
/// Hourly tick that reads the manga lists readers let steer recommendations.
/// <see cref="MangaListSignalService.TickAsync"/> decides which are due.
/// </summary>
[DisallowConcurrentExecution]
public class MangaListSignalJob(MangaListSignalService signals, ILogger<MangaListSignalJob> logger) : IJob
{
    public static readonly JobKey Key = new("manga-list-signals");

    public async Task Execute(IJobExecutionContext context)
    {
        try
        {
            await signals.TickAsync(context.CancellationToken);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Manga list sync failed");
            context.ReportFailure(ex);
        }
    }
}
