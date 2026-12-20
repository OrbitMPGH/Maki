namespace Maki.Api.Controllers;

[ApiController, Authorize(Policy = Policies.Admin), Route("api/v1/chapterfolds")]
public class ChapterFoldsController(ChapterFoldPreviewService previews, ISchedulerFactory schedulers) : ControllerBase {
    [HttpGet]
    public async Task<IActionResult> Library(CancellationToken ct) => Ok(await previews.ForLibraryAsync(ct));
    [HttpGet("{seriesId:int}")]
    public async Task<IActionResult> Series(int seriesId, CancellationToken ct) =>
        await previews.ForSeriesAsync(seriesId, ct) is { } preview ? Ok(preview) : NotFound();
    [HttpPost("count")]
    public async Task<IActionResult> Count(CancellationToken ct) {
        var scheduler = await schedulers.GetScheduler(ct);
        await scheduler.TriggerJob(ChapterPageCountJob.Key, ct);
        return Accepted();
    }
}
