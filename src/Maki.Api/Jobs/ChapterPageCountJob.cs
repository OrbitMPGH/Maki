using Maki.Api.Services;
using Maki.Data;
using Quartz;

namespace Maki.Api.Jobs;

/// <summary>
/// Fetches the page counts pending chapter folds wait on (<see cref="ChapterPageCountService"/>), then
/// the page hashes the merges they nominate wait on (<see cref="ChapterPageHashService"/>), a budget of
/// each per run, and folds what the pages confirmed (<see cref="ChapterFoldService"/>). A chapter that
/// becomes wanted that way (specials off, listed only in parts) is queued like one a refresh found. Also
/// fired from the fold preview, so an admin does not wait for the timer.
/// </summary>
/// <remarks>
/// Deciding the folds reads every chapter link of the library, so a step decides again only after the
/// step before it wrote a page count or hash; otherwise it works from the same decisions.
/// </remarks>
[DisallowConcurrentExecution]
public class ChapterPageCountJob(
    ChapterFoldPreviewService previews,
    ChapterPageCountService counter,
    ChapterPageHashService hashes,
    ChapterFoldService folds,
    MakiDbContext db,
    IServiceProvider services,
    ILogger<ChapterPageCountJob> logger) : IJob
{
    public static readonly JobKey Key = new("chapter-page-count");

    public async Task Execute(IJobExecutionContext context)
    {
        var ct = context.CancellationToken;
        var (floors, _) = await previews.DecideAsync(null, ct);
        if ((await counter.RunAsync(ChapterPageCountService.RequestsPerRun, ct, decided: floors)).Counted > 0)
        {
            (floors, _) = await previews.DecideAsync(null, ct);
        }

        if ((await hashes.RunAsync(ChapterPageHashService.ChaptersPerRun, ct, decided: floors)).Hashed > 0)
        {
            (floors, _) = await previews.DecideAsync(null, ct);
        }

        var newlyWanted = new List<(int SeriesId, int ChapterId)>();
        await folds.ApplyAsync(null, ct, floors, newlyWanted);
        foreach (var series in newlyWanted.GroupBy(n => n.SeriesId))
        {
            try
            {
                await ActivatorUtilities.CreateInstance<RefreshMonitoredSeriesJob>(services)
                    .QueueNewChaptersAsync(services, db, series.Key, [.. series.Select(n => n.ChapterId)], ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not queue the joined chapters of series {SeriesId}", series.Key);
            }
        }
    }
}
