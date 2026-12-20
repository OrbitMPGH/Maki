namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/preview")]
public class PreviewController(ILocalizer localizer, MangaBakaLocalStore store, SeriesPreviewService previews, ICurrentUser currentUser) : MakiControllerBase(localizer) {
    [HttpPost("{providerId:long}")]
    public async Task<IActionResult> Start(long providerId, CancellationToken ct) {
        if (!await store.IsAvailableAsync(ct)) return Fail("error.recommendation.localDbUnavailable");

        var detail = await store.GetDetailAsync(providerId, ct);
        var metadata = detail is null ? null : await store.GetAsync(detail.ProviderId, ct);
        if (detail is null || metadata is null) return NotFound();

        if (!ContentRating.Permits(detail.ContentRating, currentUser.MaxContentRating))
            return ForbiddenMsg("error.preview.contentRating");
        try {
            return Ok(previews.Start(providerId, SeriesMetadataMapper.NewFromMetadata(metadata), currentUser.UserId, Localizer));
        } catch (InvalidOperationException) { return ConflictMsg("error.preview.busy"); }
    }

    [HttpGet("{providerId:long}")]
    public IActionResult Get(long providerId) =>
        previews.Snapshot(providerId, currentUser.UserId, Localizer) is { } snapshot ? Ok(snapshot) : NotFound();
    [HttpDelete("{providerId:long}")]
    public IActionResult Release(long providerId) {
        previews.Release(providerId, currentUser.UserId);
        return NoContent();
    }

    [HttpGet("{providerId:long}/page/{index:int}")]
    public IActionResult Page(long providerId, int index) {
        if (previews.PageFile(providerId, currentUser.UserId, index) is not { } path) return NotFound();

        Response.Headers.CacheControl = "private, max-age=3600";
        return PhysicalFile(path, CbzReader.ContentType(path));
    }
}
