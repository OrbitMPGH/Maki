namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class ChapterPageCountJob(ChapterFoldPreviewService previews, ChapterPageCountService counter, ChapterPageHashService hashes, ChapterFoldService folds) : IJob {
    public static readonly JobKey Key = new("chapter-page-count");
    public async Task Execute(IJobExecutionContext context) {
        var ct = context.CancellationToken;
        var (floors, _) = await previews.DecideAsync(null, ct);
        if ((await counter.RunAsync(ChapterPageCountService.RequestsPerRun, ct, decided: floors)).Counted > 0)
            (floors, _) = await previews.DecideAsync(null, ct);
        if ((await hashes.RunAsync(ChapterPageHashService.ChaptersPerRun, ct, decided: floors)).Hashed > 0)
            (floors, _) = await previews.DecideAsync(null, ct);
        await folds.ApplyAsync(null, ct, floors);
    }
}
