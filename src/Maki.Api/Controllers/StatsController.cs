using Maki.Api.Dtos;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Security;
using Microsoft.AspNetCore.Mvc;

namespace Maki.Api.Controllers;

/// <summary>
/// Everything the Stats page reports on: a window of one reader's activity and insights, where that
/// reader stands over all time, and the composition of the library itself. Progression (levels,
/// achievements, goals) is <c>ProgressController</c>, which is a resource controller with writes
/// rather than a report.
/// <para>
/// No <c>[Authorize]</c>, so the fail-closed fallback policy applies and any signed-in user reaches
/// their own numbers. The two halves scope differently on purpose: activity, insights and standing
/// are per-user and read another account only through <see cref="UserViewResolver"/> (Admin), while
/// library composition has no user at all and leans on the root-folder query filters. Keep them
/// apart: one handler holding both rules is how a scoping bug gets in.
/// </para>
/// <para>
/// Insights and standing are separate calls from activity because activity is fetched up to twice per
/// view (current and previous window), and standing does not depend on the window at all.
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/stats")]
public class StatsController(
    ILocalizer localizer,
    ActivityStatsService activity,
    StatsInsightsService insights,
    StatsStandingService standing,
    LibraryCompositionService library,
    RewindService rewind,
    ReadingDaysService days,
    ICurrentUser currentUser,
    UserViewResolver userView) : ControllerBase
{
    // Keeps the day arithmetic (to + 1 day, shifted by the offset) inside DateTime's range.
    private static readonly DateOnly EarliestDate = new(1900, 1, 1);
    private static readonly DateOnly LatestDate = new(9998, 12, 31);

    // 14 hours either side, the widest real UTC offset. int.MinValue would overflow Math.Abs.
    private static bool InvalidOffset(int utcOffsetMinutes) =>
        utcOffsetMinutes < -14 * 60 || utcOffsetMinutes > 14 * 60;

    private IActionResult? InvalidWindow(DateOnly from, DateOnly to, int utcOffsetMinutes)
    {
        if (to < from)
        {
            return this.Fail(localizer, "error.stats.invalidDateRange");
        }

        if (from < EarliestDate || to > LatestDate)
        {
            return this.Fail(localizer, "error.stats.dateOutOfRange");
        }

        if (InvalidOffset(utcOffsetMinutes))
        {
            return this.Fail(localizer, "error.stats.utcOffsetOutOfRange");
        }

        return null;
    }

    /// <summary>
    /// Distinct years with recorded activity, newest first, bucketed in the reader's stored time
    /// zone (or utcOffsetMinutes without one), for the year picker.
    /// </summary>
    [HttpGet("years")]
    public async Task<IActionResult> Years(
        [FromQuery] int utcOffsetMinutes, [FromQuery] int? userId, CancellationToken ct)
    {
        if (!userView.TryResolve(userId, out var target))
        {
            return Forbid();
        }

        if (InvalidOffset(utcOffsetMinutes))
        {
            return this.Fail(localizer, "error.stats.utcOffsetOutOfRange");
        }

        return Ok(await activity.YearsAsync(target, utcOffsetMinutes, ct));
    }

    /// <summary>
    /// Reading, downloads and library changes over an inclusive local-date range.
    /// utcOffsetMinutes uses JS getTimezoneOffset() semantics (UTC − local) so day/month
    /// buckets match the user's calendar.
    /// </summary>
    [HttpGet("activity")]
    public async Task<IActionResult> Activity(
        [FromQuery] DateOnly from, [FromQuery] DateOnly to,
        [FromQuery] int utcOffsetMinutes, [FromQuery] int? userId, CancellationToken ct)
    {
        if (!userView.TryResolve(userId, out var target))
        {
            return Forbid();
        }

        if (InvalidWindow(from, to, utcOffsetMinutes) is { } invalid)
        {
            return invalid;
        }

        return Ok(await activity.StatsAsync(target, from, to, utcOffsetMinutes, ct));
    }

    /// <summary>
    /// Every day with reading on it over an inclusive local-date range: its sums, as the timeline and the
    /// year grid have them, and up to eight of its series. Offset semantics as in <see cref="Activity"/>.
    /// </summary>
    [HttpGet("days")]
    public async Task<IActionResult> Days(
        [FromQuery] DateOnly from, [FromQuery] DateOnly to,
        [FromQuery] int utcOffsetMinutes, [FromQuery] int? userId, CancellationToken ct)
    {
        if (!userView.TryResolve(userId, out var target))
        {
            return Forbid();
        }

        if (InvalidWindow(from, to, utcOffsetMinutes) is { } invalid)
        {
            return invalid;
        }

        return Ok(await days.DaysAsync(target, from, to, utcOffsetMinutes, ct));
    }

    /// <summary>One day with all its series, its hours, and the notes the caller wrote on it.</summary>
    [HttpGet("day/{date}")]
    public async Task<IActionResult> Day(
        DateOnly date, [FromQuery] int utcOffsetMinutes, [FromQuery] int? userId, CancellationToken ct)
    {
        if (!userView.TryResolve(userId, out var target))
        {
            return Forbid();
        }

        if (InvalidWindow(date, date, utcOffsetMinutes) is { } invalid)
        {
            return invalid;
        }

        return Ok(await days.DayAsync(target, date, utcOffsetMinutes, ct));
    }

    /// <summary>
    /// When and how a reader reads over an inclusive local-date range: the weekday-by-hour rhythm,
    /// sittings, the genre/type/era mix and bookmarks. Buckets in the reader's stored time zone when
    /// they have one, else in utcOffsetMinutes (same semantics as <see cref="Activity"/>).
    /// </summary>
    [HttpGet("insights")]
    public async Task<IActionResult> Insights(
        [FromQuery] DateOnly from, [FromQuery] DateOnly to,
        [FromQuery] int utcOffsetMinutes, [FromQuery] int? userId, CancellationToken ct)
    {
        if (!userView.TryResolve(userId, out var target))
        {
            return Forbid();
        }

        if (InvalidWindow(from, to, utcOffsetMinutes) is { } invalid)
        {
            return invalid;
        }

        return Ok(await insights.GetAsync(target, from, to, utcOffsetMinutes, ct));
    }

    /// <summary>
    /// Where a reader stands over all time: behaviour, backlog, series in progress, returning
    /// creators, ratings against the community's and series fully read. No window.
    /// </summary>
    [HttpGet("standing")]
    public async Task<IActionResult> Standing([FromQuery] int? userId, CancellationToken ct)
    {
        if (!userView.TryResolve(userId, out var target))
        {
            return Forbid();
        }

        return Ok(await standing.GetAsync(target, ct));
    }

    /// <summary>
    /// One calendar year chapter by chapter, for Rewind, or with a month only that one. Asked for when it is
    /// played, and by the card on Home.
    /// </summary>
    [HttpGet("rewind")]
    public async Task<IActionResult> Rewind(
        [FromQuery] int year, [FromQuery] int utcOffsetMinutes, [FromQuery] int? userId, CancellationToken ct,
        [FromQuery] int? month = null)
    {
        if (!userView.TryResolve(userId, out var target))
        {
            return Forbid();
        }

        if (InvalidPeriod(year, month, utcOffsetMinutes) is { } invalid)
        {
            return invalid;
        }

        return Ok(await rewind.GetAsync(target, year, utcOffsetMinutes, ct, month));
    }

    /// <summary>Whether Home offers the caller a Rewind today, and where they left off.</summary>
    [HttpGet("rewind/card")]
    public async Task<IActionResult> RewindCard([FromQuery] int utcOffsetMinutes, CancellationToken ct)
    {
        if (InvalidOffset(utcOffsetMinutes))
        {
            return this.Fail(localizer, "error.stats.utcOffsetOutOfRange");
        }

        return Ok(await rewind.CardAsync(currentUser.UserId, utcOffsetMinutes, ct));
    }

    /// <summary>Records how far the caller got with the year Home offers, or that they put its card away. Any other year only counts as played.</summary>
    [HttpPut("rewind/card/{year:int}")]
    public async Task<IActionResult> SaveRewindCard(
        int year, [FromQuery] int utcOffsetMinutes, [FromBody] RewindCardUpdate update, CancellationToken ct)
    {
        if (InvalidYear(year, utcOffsetMinutes) is { } invalid)
        {
            return invalid;
        }

        await rewind.SaveCardAsync(currentUser.UserId, year, utcOffsetMinutes, update, ct);
        if (update.Page != null || update.Watched == true)
        {
            await rewind.SavePlayedAsync(currentUser.UserId, year, null, utcOffsetMinutes, ct);
        }

        return NoContent();
    }

    private IActionResult? InvalidYear(int year, int utcOffsetMinutes) =>
        year < EarliestDate.Year || year > LatestDate.Year
            ? this.Fail(localizer, "error.stats.dateOutOfRange")
            : InvalidWindow(new DateOnly(year, 1, 1), new DateOnly(year, 12, 31), utcOffsetMinutes);

    /// <summary>
    /// What the collection is made of. No userId: the library is shared, and what a caller may see
    /// is already decided by the root-folder query filters.
    /// </summary>
    [HttpGet("library")]
    public async Task<IActionResult> Library(CancellationToken ct)
    {
        return Ok(await library.GetAsync(ct));
    }

    /// <summary>
    /// Series count and disk use over an inclusive local-date range, by day or month. Windowed, so
    /// it is its own call rather than part of <see cref="Library"/>, which stays window-free.
    /// </summary>
    [HttpGet("library/growth")]
    public async Task<IActionResult> LibraryGrowth(
        [FromQuery] DateOnly from, [FromQuery] DateOnly to, [FromQuery] int utcOffsetMinutes, CancellationToken ct)
    {
        if (InvalidWindow(from, to, utcOffsetMinutes) is { } invalid)
        {
            return invalid;
        }

        return Ok(await library.GetGrowthAsync(from, to, utcOffsetMinutes, ct));
    }

    /// <summary>The years and finished months there is a Rewind for, for the shelf at the end of Reading.</summary>
    [HttpGet("rewind/shelf")]
    public async Task<IActionResult> RewindShelf(
        [FromQuery] int utcOffsetMinutes, [FromQuery] int? userId, CancellationToken ct)
    {
        if (!userView.TryResolve(userId, out var target))
        {
            return Forbid();
        }

        if (InvalidOffset(utcOffsetMinutes))
        {
            return this.Fail(localizer, "error.stats.utcOffsetOutOfRange");
        }

        return Ok(await rewind.ShelfAsync(target, utcOffsetMinutes, target == currentUser.UserId, ct));
    }

    /// <summary>The caller played this year or month, so its card on the shelf is no longer new.</summary>
    [HttpPut("rewind/played/{year:int}")]
    public async Task<IActionResult> RewindPlayed(
        int year, [FromQuery] int? month, CancellationToken ct, [FromQuery] int utcOffsetMinutes = 0)
    {
        if (InvalidPeriod(year, month, utcOffsetMinutes) is { } invalid)
        {
            return invalid;
        }

        await rewind.SavePlayedAsync(currentUser.UserId, year, month, utcOffsetMinutes, ct);
        return NoContent();
    }

    private IActionResult? InvalidPeriod(int year, int? month, int utcOffsetMinutes) =>
        month is < 1 or > 12
            ? this.Fail(localizer, "error.stats.dateOutOfRange")
            : InvalidYear(year, utcOffsetMinutes);
}
