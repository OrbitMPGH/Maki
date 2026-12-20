namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/stats")]
public class StatsController(
    ILocalizer localizer, ActivityStatsService activity, StatsInsightsService insights, StatsStandingService standing,
    LibraryCompositionService library, UserViewResolver userView) : MakiControllerBase(localizer) {

    static readonly DateOnly EarliestDate = new(1900, 1, 1);
    static readonly DateOnly LatestDate = new(9998, 12, 31);

    static bool InvalidOffset(int utcOffsetMinutes) => utcOffsetMinutes < -14 * 60 || utcOffsetMinutes > 14 * 60;
    IActionResult? InvalidWindow(DateOnly from, DateOnly to, int utcOffsetMinutes) {
        if (to < from) return Fail("error.stats.invalidDateRange");
        if (from < EarliestDate || to > LatestDate) return Fail("error.stats.dateOutOfRange");
        if (InvalidOffset(utcOffsetMinutes)) return Fail("error.stats.utcOffsetOutOfRange");
        return null;
    }

    [HttpGet("years")]
    public async Task<IActionResult> Years(int utcOffsetMinutes, int? userId, CancellationToken ct) {
        if (!userView.TryResolve(userId, out var target)) return Forbid();
        if (InvalidOffset(utcOffsetMinutes)) return Fail("error.stats.utcOffsetOutOfRange");
        return Ok(await activity.YearsAsync(target, utcOffsetMinutes, ct));
    }

    [HttpGet("activity")]
    public async Task<IActionResult> Activity(
        DateOnly from, DateOnly to,
        int utcOffsetMinutes, int? userId, CancellationToken ct) {
        if (!userView.TryResolve(userId, out var target)) return Forbid();
        if (InvalidWindow(from, to, utcOffsetMinutes) is { } invalid) return invalid;
        return Ok(await activity.StatsAsync(target, from, to, utcOffsetMinutes, ct));
    }

    [HttpGet("insights")]
    public async Task<IActionResult> Insights(
        DateOnly from, DateOnly to,
        int utcOffsetMinutes, int? userId, CancellationToken ct) {
        if (!userView.TryResolve(userId, out var target)) return Forbid();
        if (InvalidWindow(from, to, utcOffsetMinutes) is { } invalid) return invalid;
        return Ok(await insights.GetAsync(target, from, to, utcOffsetMinutes, ct));
    }

    [HttpGet("standing")]
    public async Task<IActionResult> Standing(int? userId, CancellationToken ct) {
        if (!userView.TryResolve(userId, out var target)) return Forbid();
        return Ok(await standing.GetAsync(target, ct));
    }

    [HttpGet("library")]
    public async Task<IActionResult> Library(CancellationToken ct) => Ok(await library.GetAsync(ct));
    [HttpGet("library/growth")]
    public async Task<IActionResult> LibraryGrowth(DateOnly from, DateOnly to, int utcOffsetMinutes, CancellationToken ct) {
        if (InvalidWindow(from, to, utcOffsetMinutes) is { } invalid) return invalid;
        return Ok(await library.GetGrowthAsync(from, to, utcOffsetMinutes, ct));
    }
}
