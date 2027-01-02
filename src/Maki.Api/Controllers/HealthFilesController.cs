using Maki.Api.Auth;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Maki.Api.Controllers;

/// <summary>The Files tab of Health with one row per series, what acts on a whole series at once, and the work on one file.</summary>
[ApiController]
[Authorize(Policy = Policies.Admin)]
[Route("api/v1/health/files")]
public class HealthFilesController(HealthFilesBySeries files, ICurrentUser user, ILocalizer localizer) : ControllerBase
{
    /// <summary>The filters are those of <c>GET health/files</c> and mean the same.</summary>
    [HttpGet("series")]
    public async Task<IActionResult> Series([FromQuery] int page = 1, [FromQuery] string? search = null,
        [FromQuery] int? rootId = null, [FromQuery] string? kind = null, [FromQuery] string? state = null,
        [FromQuery(Name = "case")] string? fileCase = null, CancellationToken ct = default) =>
        Ok(await files.PageAsync(new(search, rootId, kind, state, fileCase), page, ct));

    /// <summary>Every file of one series, for its map; <c>listed</c> marks those the filters cover.</summary>
    [HttpGet("series/{id:int}")]
    public async Task<IActionResult> Map(int id, [FromQuery] string? search = null,
        [FromQuery] int? rootId = null, [FromQuery] string? kind = null, [FromQuery] string? state = null,
        [FromQuery(Name = "case")] string? fileCase = null, CancellationToken ct = default) =>
        await files.MapAsync(id, new(search, rootId, kind, state, fileCase), ct) is { } map ? Ok(map) : NotFound();

    /// <param name="Groups">What to replace: <c>missing</c>, <c>damaged</c> or both.</param>
    public sealed record RepairSeries(string[] Groups, string? Search = null, int? RootId = null, string? Kind = null, string? State = null);

    /// <summary>
    /// A new copy for every missing or damaged file of a series, however many there are. All of them are
    /// queued in this one call, or it is refused with the reason.
    /// </summary>
    [HttpPost("series/{id:int}/repairs")]
    public async Task<IActionResult> Repair(int id, RepairSeries request, CancellationToken ct)
    {
        string[] groups = [.. (request.Groups ?? []).Intersect([HealthFilesBySeries.Groups.Missing, HealthFilesBySeries.Groups.Damaged])];
        if (groups.Length == 0) return this.Conflict(localizer, "error.health.reviewStale");
        try
        {
            var result = await files.RepairAsync(id, groups,
                new(request.Search, request.RootId, request.Kind, request.State), user.UserId, ct);
            return Ok(new
            {
                result.Requested,
                result.Verifying,
                failures = result.Failures.Select(f => new { f.Id, f.RelativePath, message = localizer.Get(f.Key) }),
            });
        }
        catch (HealthRefusedException ex) { return this.Conflict(localizer, ex.Key); }
    }

    /// <summary>
    /// What the details of a file say beside the file itself: the replacement or deletion under way for it and
    /// the series it belongs to. Null for what there is none of.
    /// </summary>
    [HttpGet("{id:int}/operation")]
    public async Task<IActionResult> Operation(int id, CancellationToken ct) =>
        Ok(new { operation = await files.RunningAsync(id, ct), series = await files.SeriesOfAsync(id, ct) });
}
