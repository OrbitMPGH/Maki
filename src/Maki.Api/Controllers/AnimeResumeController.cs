namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/series/{seriesId:int}/anime-resume")]
public class AnimeResumeController(ILocalizer localizer, AnimeResumeService animeResume) : MakiControllerBase(localizer) {
    public record ApplyRequest(bool MarkWatched, decimal? CoveredTo = null);
    [HttpGet]
    public async Task<IActionResult> Get(int seriesId, CancellationToken ct) {
        if (!await animeResume.SeriesVisibleAsync(seriesId, ct))
            return NotFoundMsg("error.animeResume.seriesNotFound");
        var resume = await animeResume.ForSeriesAsync(seriesId, ct);
        return resume is null ? NoContent() : Ok(resume);
    }

    [HttpPost("apply")]
    public async Task<IActionResult> Apply(int seriesId, ApplyRequest request, CancellationToken ct) {
        var (error, result) = await animeResume.ApplyAsync(seriesId, request.MarkWatched, request.CoveredTo, ct);
        return error == AnimeResumeError.None ? Ok(result) : Failure(error);
    }

    [HttpPost("dismiss")]
    public async Task<IActionResult> Dismiss(int seriesId, CancellationToken ct) {
        var error = await animeResume.DismissAsync(seriesId, ct);
        return error == AnimeResumeError.None ? NoContent() : Failure(error);
    }

    [HttpDelete("dismiss")]
    public async Task<IActionResult> Undismiss(int seriesId, CancellationToken ct) {
        var error = await animeResume.UndismissAsync(seriesId, ct);
        return error == AnimeResumeError.None ? NoContent() : Failure(error);
    }

    IActionResult Failure(AnimeResumeError error) => error switch {
        AnimeResumeError.SeriesNotFound => NotFoundMsg("error.animeResume.seriesNotFound"),
        AnimeResumeError.NotEnabled => Fail("error.animeResume.notEnabled"),
        _ => NotFoundMsg("error.animeResume.unavailable"),
    };
}
