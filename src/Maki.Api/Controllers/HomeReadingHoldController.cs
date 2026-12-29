using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Controllers;

/// <summary>
/// Home's "Put 7 on hold" and its Undo. The Library's bulk status change does not say what each series
/// had before, and undoing this has to give every one of them back its own.
/// </summary>
// No permission beyond being signed in: the values live in the caller's own UserSeriesState rows.
[ApiController]
[Route("api/v1/home/reading/hold")]
public class HomeReadingHoldController(
    MakiDbContext db, ReadingStatusService readingStatuses, ScrobbleService scrobbler, ICurrentUser currentUser)
    : ControllerBase
{
    public record HoldRequest(List<int>? SeriesIds);

    /// <param name="Auto">Whether a rule had set the status rather than the reader.</param>
    public record HeldSeries(int SeriesId, string Status, bool Auto);

    public record HoldAnswer(IReadOnlyList<HeldSeries> Held);

    [HttpPost]
    public async Task<IActionResult> Hold([FromBody] HoldRequest request, CancellationToken ct)
    {
        var wanted = (request.SeriesIds ?? []).Distinct().Take(HomeController.MaxRailItems).ToList();
        var series = await VisibleAsync(wanted, ct);
        var ids = series.Select(s => s.Id).ToList();
        var before = await db.UserSeriesStates.AsNoTracking()
            .Where(s => ids.Contains(s.SeriesId))
            .Select(s => new { s.SeriesId, s.Status, s.StatusAuto })
            .ToDictionaryAsync(s => s.SeriesId, ct);

        var changed = (await readingStatuses.SetAsync(currentUser.UserId, ids, ReadingStatus.OnHold, auto: false, ct)).ToHashSet();
        Push(series.Where(s => changed.Contains(s.Id)), ReadingStatus.OnHold);
        return Ok(new HoldAnswer(
        [
            .. ids.Where(changed.Contains).Select(id => before.TryGetValue(id, out var state)
                ? new HeldSeries(id, state.Status.ToString(), state.StatusAuto)
                : new HeldSeries(id, nameof(ReadingStatus.PlanToRead), Auto: true)),
        ]));
    }

    /// <summary>Only for series that are still on hold: a status set since then is the newer wish.</summary>
    [HttpPost("undo")]
    public async Task<IActionResult> Undo([FromBody] HoldAnswer request, CancellationToken ct)
    {
        var wanted = (request.Held ?? [])
            .Take(HomeController.MaxRailItems)
            .Where(h => Enum.TryParse<ReadingStatus>(h.Status, out var status) && Enum.IsDefined(status))
            .DistinctBy(h => h.SeriesId)
            .ToDictionary(h => h.SeriesId);
        var ids = wanted.Keys.ToList();
        var onHold = await db.UserSeriesStates.AsNoTracking()
            .Where(s => ids.Contains(s.SeriesId) && s.Status == ReadingStatus.OnHold)
            .Select(s => s.SeriesId)
            .ToListAsync(ct);
        var series = await VisibleAsync(onHold, ct);
        foreach (var group in series.GroupBy(s => (Status: Enum.Parse<ReadingStatus>(wanted[s.Id].Status), wanted[s.Id].Auto)))
        {
            await readingStatuses.SetAsync(
                currentUser.UserId, [.. group.Select(s => s.Id)], group.Key.Status, group.Key.Auto, ct);
            Push(group, group.Key.Status);
        }

        return NoContent();
    }

    /// <summary>Through db.Series, so the root-folder filter drops ids this caller cannot see.</summary>
    private Task<List<Series>> VisibleAsync(List<int> ids, CancellationToken ct) =>
        db.Series.AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(ct);

    private void Push(IEnumerable<Series> series, ReadingStatus status)
    {
        if (series.ToList() is { Count: > 0 } changed)
        {
            scrobbler.QueueStatusPush(currentUser.UserId, changed, status);
        }
    }
}
