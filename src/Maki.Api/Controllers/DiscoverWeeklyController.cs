using System.Globalization;
using Maki.Api.Services;
using Maki.Core.Security;
using Microsoft.AspNetCore.Mvc;

namespace Maki.Api.Controllers;

/// <summary>A batch of cards the reader actually saw on a discovery surface.</summary>
public sealed record WeeklyImpressionsRequest(IReadOnlyList<long>? Ids);

/// <summary>
/// Discover Weekly. Every answer is the caller's own: there is no user parameter, and the scope,
/// ceiling and never-show list are the caller's, applied on every read including the archive.
/// Saving, dismissing and thumbs go through the existing shortlist and feedback endpoints.
/// </summary>
[ApiController]
[Route("api/v1/recommendations/weekly")]
public class DiscoverWeeklyController(DiscoverWeeklyService weekly, ICurrentUser currentUser) : ControllerBase
{
    /// <summary>This week's picks, generated on first access if the schedule has not reached the reader yet.</summary>
    [HttpGet]
    public async Task<IActionResult> Current(CancellationToken ct) =>
        Ok(await weekly.GetAsync(currentUser, null, ct));

    /// <summary>The week starting on <paramref name="monday"/> (yyyy-MM-dd). A later date reads as this week.</summary>
    [HttpGet("{monday}")]
    public async Task<IActionResult> Week(string monday, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(monday, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            || day.DayOfWeek != DayOfWeek.Monday)
        {
            return BadRequest();
        }

        return Ok(await weekly.GetAsync(currentUser, day, ct));
    }

    /// <summary>Earlier weeks, newest first, a page at a time. <paramref name="cursor"/> is the last Monday of the previous page.</summary>
    [HttpGet("history")]
    public async Task<IActionResult> History([FromQuery] string? cursor, CancellationToken ct)
    {
        DateOnly? before = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!DateOnly.TryParseExact(cursor, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                return BadRequest();
            }

            before = day;
        }

        return Ok(await weekly.HistoryAsync(currentUser, before, ct));
    }

    /// <summary>Cards seen on a discovery surface, at most <see cref="DiscoverWeeklyService.MaxImpressions"/> per batch.</summary>
    [HttpPost("impressions")]
    public async Task<IActionResult> Impressions([FromBody] WeeklyImpressionsRequest request, CancellationToken ct)
    {
        if (request.Ids is not { Count: > 0 } ids)
        {
            return NoContent();
        }

        if (ids.Count > DiscoverWeeklyService.MaxImpressions)
        {
            return BadRequest();
        }

        await weekly.RecordSightingsAsync(currentUser.UserId, ids, ct);
        return NoContent();
    }
}
