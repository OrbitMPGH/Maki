using Maki.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace Maki.Api.Controllers;

/// <summary>
/// The series page's story row. Series visibility rides the global query filter, so a series outside
/// the caller's root folders reads as missing.
/// </summary>
[ApiController]
[Route("api/v1/series/{id:int}/story")]
public class SeriesStoryController(SeriesStoryService stories) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(int id, CancellationToken ct) =>
        await stories.ForSeriesAsync(id, ct) is { } story ? Ok(story) : NotFound();
}
