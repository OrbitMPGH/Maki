namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/chapter-files")]
public class ChapterFilesController(MakiDbContext db) : ControllerBase {
    [Authorize(Policy = Policies.DownloadChapters), HttpPost("{id:int}/trusted")]
    public async Task<IActionResult> SetTrusted(int id, [FromBody] SetTrustedRequest request, CancellationToken ct) {
        var updated = await db.ChapterFiles.Where(f => f.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.Trusted, request.Trusted), ct);
        return updated == 0 ? NotFound() : Ok(new TrustedDto(request.Trusted));
    }
}
