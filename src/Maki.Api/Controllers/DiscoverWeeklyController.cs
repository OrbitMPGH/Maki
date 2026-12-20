namespace Maki.Api.Controllers;

public sealed record WeeklyImpressionsRequest(IReadOnlyList<long>? Ids);

[ApiController, Route("api/v1/recommendations/weekly")]
public class DiscoverWeeklyController(DiscoverWeeklyService weekly, ICurrentUser currentUser) : ControllerBase {
    [HttpGet]
    public async Task<IActionResult> Current(CancellationToken ct) => Ok(await weekly.GetAsync(currentUser, null, ct));
    [HttpGet("{monday}")]
    public async Task<IActionResult> Week(string monday, CancellationToken ct) {
        if (!DateOnly.TryParseExact(monday, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            || day.DayOfWeek != DayOfWeek.Monday)
            return BadRequest();
        return Ok(await weekly.GetAsync(currentUser, day, ct));
    }

    [HttpGet("history")]
    public async Task<IActionResult> History([FromQuery] string? cursor, CancellationToken ct) {
        DateOnly? before = null;
        if (!string.IsNullOrEmpty(cursor)) {
            if (!DateOnly.TryParseExact(cursor, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                return BadRequest();
            before = day;
        }
        return Ok(await weekly.HistoryAsync(currentUser, before, ct));
    }

    [HttpPost("impressions")]
    public async Task<IActionResult> Impressions([FromBody] WeeklyImpressionsRequest request, CancellationToken ct) {
        if (request.Ids is not { Count: > 0 } ids) return NoContent();
        if (ids.Count > DiscoverWeeklyService.MaxImpressions) return BadRequest();
        await weekly.RecordSightingsAsync(currentUser.UserId, ids, ct);
        return NoContent();
    }
}
