using Maki.Api.Auth;
using Maki.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Maki.Api.Controllers;

/// <summary>What the Health page opens on.</summary>
[ApiController]
[Authorize(Policy = Policies.Admin)]
[Route("api/v1/health")]
public class HealthAreasController(HealthAreaService areas) : ControllerBase
{
    /// <summary>A state and one figure for each of the six areas.</summary>
    [HttpGet("areas")]
    public async Task<ActionResult<HealthAreas>> Areas(CancellationToken ct) => await areas.ReadAsync(ct);

    /// <summary>The last few problems that went away.</summary>
    [HttpGet("fixed")]
    public async Task<ActionResult<IReadOnlyList<HealthFixed>>> Fixed(CancellationToken ct) => Ok(await areas.FixedAsync(ct));
}
