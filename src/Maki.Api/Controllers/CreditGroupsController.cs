namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/creditgroups"), Authorize(Policy = Policies.Admin)]
public class CreditGroupsController(CreditGroupsService groups, ILocalizer localizer) : ControllerBase {
    [HttpGet]
    public async Task<ActionResult<CreditGroupListDto>> List([FromQuery] bool all, CancellationToken ct) =>
        await groups.ListAsync(all, ct);
    [HttpPost("notices")]
    public async Task<ActionResult<CreditGroupDetailDto>> Notices([FromBody] CreditNoticeIdsRequest request, CancellationToken ct) =>
        await groups.DetailAsync(request.NoticeIds ?? [], ct);
    [HttpGet("notices/{id:int}/image")]
    public async Task<IActionResult> Image(
        int id, [FromServices] ReaderService reader, [FromServices] ReaderArchiveCache archives, CancellationToken ct,
        [FromQuery] bool large = false) {
        var width = large ? CreditGroupsService.LargeImageWidth : CreditGroupsService.ImageWidth;
        var image = await groups.ImageAsync(id, reader, archives, ct, width);
        if (image is null) return NotFound();
        Response.Headers.CacheControl = "private, max-age=86400";
        return File(image, "image/jpeg");
    }

    [HttpPut("notices/{id:int}")]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateCreditNoticeRequest request, CancellationToken ct) {
        var (notice, error) = await groups.UpdateAsync(id, request, ct);
        return error switch {
            null => Ok(notice),
            CreditGroupsService.NoticeNotFound => this.NotFoundMessage(localizer, error),
            _ => this.Fail(localizer, error),
        };
    }

    [HttpPut("name")]
    public async Task<IActionResult> Name([FromBody] NameCreditNoticesRequest request, CancellationToken ct) {
        var (named, error) = await groups.NameAsync(request.NoticeIds ?? [], request.Name, ct);
        return error switch {
            null => Ok(new { named }),
            CreditGroupsService.NoticeNotFound => this.NotFoundMessage(localizer, error),
            _ => this.Fail(localizer, error),
        };
    }

    [HttpPost("apply")]
    public async Task<IActionResult> Apply([FromBody] CreditNoticeIdsRequest request, CancellationToken ct) {
        if (request.NoticeIds is not { Count: > 0 }) return this.Fail(localizer, CreditGroupsService.NoNotices);
        return Ok(await groups.ApplyAsync(request.NoticeIds, ct));
    }
}
