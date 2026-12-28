using Maki.Api.Auth;
using Maki.Api.Services;
using Maki.Core.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Maki.Api.Controllers;

/// <summary>
/// How far the caller's trackers are. Apart from <see cref="ScrobbleController.Status"/>, which the page asks for
/// every few seconds: this goes over every series and only changes with a sync.
/// </summary>
[ApiController]
[Route("api/v1/scrobble/standing")]
[Authorize(Policy = Policies.UseTrackers)]
public class ScrobbleStandingController(ScrobbleService scrobbler, ICurrentUser currentUser) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<ScrobbleStandingDto>> Get(CancellationToken ct) =>
        await scrobbler.StandingAsync(
            currentUser.UserId, await scrobbler.OwnsKavitaAsync(currentUser.UserId, ct), ct);
}
