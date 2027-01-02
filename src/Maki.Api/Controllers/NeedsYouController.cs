using Maki.Api.Services.NeedsYou;
using Microsoft.AspNetCore.Mvc;

namespace Maki.Api.Controllers;

/// <summary>
/// What stays stuck until a person acts. Open to anyone signed in: an entry only reaches a caller with the
/// permission its action takes, so someone with none gets an empty list.
/// </summary>
[ApiController]
[Route("api/v1/needs-you")]
public class NeedsYouController(NeedsYouService needsYou) : ControllerBase
{
    /// <summary>The number of entries and the worst one, for a badge.</summary>
    [HttpGet("summary")]
    public async Task<ActionResult<NeedsYouSummary>> Summary(CancellationToken ct) => await needsYou.SummaryAsync(ct);

    /// <param name="area">One of <see cref="NeedsYouArea"/>; everything when left out.</param>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<NeedsYouEntry>>> List([FromQuery] string? area, CancellationToken ct) =>
        Ok(await needsYou.ListAsync(area, ct));
}
