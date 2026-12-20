namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/creditgroups"), AdminOnly]
public class CreditGroupsController(CreditGroupsService groups, ILocalizer localizer) : MakiControllerBase(localizer) {
    [HttpGet]
    public async Task<ActionResult<CreditGroupListDto>> List(bool all, CancellationToken ct) =>
        await groups.ListAsync(all, ct);
    [HttpPost("notices")]
    public async Task<ActionResult<CreditGroupDetailDto>> Notices(CreditNoticeIdsRequest request, CancellationToken ct) =>
        await groups.DetailAsync(request.NoticeIds ?? [], ct);
    [HttpGet("notices/{id:int}/image")]
    public async Task<IActionResult> Image(
        int id, [FromServices] ReaderService reader, [FromServices] ReaderArchiveCache archives, CancellationToken ct,
        bool large = false) {
        var width = large ? CreditGroupsService.LargeImageWidth : CreditGroupsService.ImageWidth;
        var image = await groups.ImageAsync(id, reader, archives, ct, width);
        if (image is null) return NotFound();
        Response.Headers.CacheControl = "private, max-age=86400";
        return File(image, "image/jpeg");
    }

    [HttpPut("notices/{id:int}")]
    public async Task<IActionResult> Update(int id, UpdateCreditNoticeRequest request, CancellationToken ct) {
        var (notice, error) = await groups.UpdateAsync(id, request, ct);
        return error switch {
            null => Ok(notice),
            CreditGroupsService.NoticeNotFound => NotFoundMsg(error),
            _ => Fail(error),
        };
    }

    [HttpPut("name")]
    public async Task<IActionResult> Name(NameCreditNoticesRequest request, CancellationToken ct) {
        var (named, error) = await groups.NameAsync(request.NoticeIds ?? [], request.Name, ct);
        return error switch {
            null => Ok(new { named }),
            CreditGroupsService.NoticeNotFound => NotFoundMsg(error),
            _ => Fail(error),
        };
    }

    [HttpPost("apply")]
    public async Task<IActionResult> Apply(CreditNoticeIdsRequest request, CancellationToken ct) {
        if (request.NoticeIds is not { Count: > 0 }) return Fail(CreditGroupsService.NoNotices);
        return Ok(await groups.ApplyAsync(request.NoticeIds, ct));
    }
}
