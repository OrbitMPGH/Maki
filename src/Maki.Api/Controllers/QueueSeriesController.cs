using Maki.Api.Auth;
using Maki.Api.Dtos;
using Maki.Api.Hubs;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Controllers;

/// <summary>
/// The download queue one series at a time, for Activity. Reading it is open to anyone signed in, like
/// <see cref="QueueController.List"/>, and shows only series the caller may see.
/// </summary>
[ApiController]
[Route("api/v1/queue")]
public class QueueSeriesController(
    ILocalizer localizer,
    MakiDbContext db,
    QueueSeriesList list,
    QueueSeriesOrder order,
    DownloadQueueService queue,
    EventBroadcaster events,
    ILogger<QueueSeriesController> logger) : ControllerBase
{
    /// <summary>What downloads now, and one entry per series for the rest.</summary>
    /// <param name="all">Every series, for the search of a queue too long to send whole each time.</param>
    [HttpGet("series")]
    public async Task<ActionResult<QueueSeriesPageDto>> List(CancellationToken ct, [FromQuery] bool all = false) =>
        await list.BuildAsync(db, ct, all);

    /// <summary>
    /// Every row of one series that is not downloading, in the order the workers take them, with failed and
    /// parked ones last. Unpaged, for the list's row opening.
    /// </summary>
    [HttpGet("series/{seriesId:int}/waiting")]
    public async Task<ActionResult<IReadOnlyList<QueueItemDto>>> Waiting(int seriesId, CancellationToken ct)
    {
        var rows = await QueueController.Rows(db.DownloadQueue
                .Where(q => q.SeriesId == seriesId &&
                            (q.Status == QueueStatus.Queued || q.Status == QueueStatus.Resolving ||
                             q.Status == QueueStatus.RateLimited || q.Status == QueueStatus.Waiting ||
                             q.Status == QueueStatus.Failed || q.Status == QueueStatus.AwaitingImport))
                .OrderBy(q => q.Status == QueueStatus.Failed || q.Status == QueueStatus.AwaitingImport)
                .ThenBy(q => q.Priority)
                .ThenBy(q => q.SortOrder)
                .ThenBy(q => q.QueuedAt)
                .ThenBy(q => q.Id))
            .ToListAsync(ct);
        return rows.Where(r => r.Series is not null)
            .Select(r => QueueItemDto.FromEntity(r.Item, r.Chapter, r.Series!, r.SourceName))
            .ToList();
    }

    /// <summary>Puts every waiting chapter of a series before everything else that waits, and resumes a series paused on its own.</summary>
    [Authorize(Policy = Policies.ManageDownloadQueue)]
    [HttpPost("series/{seriesId:int}/next")]
    public async Task<IActionResult> Next(int seriesId, CancellationToken ct)
    {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct))
        {
            return NotFound();
        }

        if (await order.NextAsync(seriesId, ct) is not { } next)
        {
            return this.Conflict(localizer, "error.queue.nothingWaiting");
        }

        await AnnounceAsync(seriesId, next.Resumed);
        return Ok(new QueueNextDto(next.Moved, next.Undo, next.Resumed));
    }

    /// <summary>Puts the rows a Download next moved back, those that still wait, and pauses the series again when it was.</summary>
    [Authorize(Policy = Policies.ManageDownloadQueue)]
    [HttpPost("series/{seriesId:int}/next/{undo:guid}/undo")]
    public async Task<IActionResult> UndoNext(int seriesId, Guid undo, CancellationToken ct)
    {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct))
        {
            return NotFound();
        }

        if (await order.UndoSeriesAsync(undo, ct) != seriesId || await order.UndoAsync(undo, ct) is not { } undone)
        {
            return this.Conflict(localizer, "error.queue.nothingToUndo");
        }

        await AnnounceAsync(seriesId, undone.Paused);
        return Ok(new QueueNextUndoneDto(undone.Restored, undone.Paused));
    }

    /// <summary>Moves a series past the one above or below it, as the caller sees them. Nothing happens at either end.</summary>
    [Authorize(Policy = Policies.ManageDownloadQueue)]
    [HttpPost("series/{seriesId:int}/move")]
    public async Task<IActionResult> Move(int seriesId, [FromBody] QueueMoveDto request, CancellationToken ct)
    {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct))
        {
            return NotFound();
        }

        if (await list.NeighbourAsync(db, seriesId, request.Up, ct) is not { } pair)
        {
            return NoContent();
        }

        // Moving down is the one below moving up, so the rows that end up first keep their own class.
        var moved = request.Up
            ? await order.MoveBeforeAsync(pair.Moved, pair.Neighbour, ct)
            : await order.MoveBeforeAsync(pair.Neighbour, pair.Moved, ct);
        if (moved)
        {
            await AnnounceAsync(seriesId, pauseChanged: false);
        }

        return NoContent();
    }

    /// <summary>Takes a series' waiting and failed chapters off the queue. What downloads now, and whole releases, stay.</summary>
    [Authorize(Policy = Policies.ManageDownloadQueue)]
    [HttpDelete("series/{seriesId:int}")]
    public async Task<IActionResult> Remove(int seriesId, CancellationToken ct, [FromServices] QueueSeriesRemoval removal)
    {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct))
        {
            return NotFound();
        }

        var result = await removal.RemoveAsync(seriesId, ct);
        if (result.Removed > 0)
        {
            await AnnounceAsync(seriesId, pauseChanged: false);
        }

        return Ok(result);
    }

    /// <summary>Undo for <see cref="Remove"/>.</summary>
    [Authorize(Policy = Policies.ManageDownloadQueue)]
    [HttpPost("series/{seriesId:int}/restore/{undo:guid}")]
    public async Task<IActionResult> Restore(int seriesId, Guid undo, CancellationToken ct, [FromServices] QueueSeriesRemoval removal)
    {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct))
        {
            return NotFound();
        }

        if (await removal.RestoreAsync(seriesId, undo, ct) is not { } result)
        {
            return this.Conflict(localizer, "error.queue.nothingToUndo");
        }

        await AnnounceAsync(seriesId, pauseChanged: false);
        return Ok(result);
    }

    /// <summary>The latest finished downloads, one entry per series.</summary>
    [HttpGet("finished")]
    public async Task<ActionResult<IReadOnlyList<QueueFinishedDto>>> Finished(
        [FromServices] QueueIdleReader idle, CancellationToken ct, [FromQuery] int count = 4) =>
        Ok(await idle.FinishedAsync(Math.Clamp(count, 1, 20), ct));

    /// <summary>
    /// When Maki last looked for new chapters, when it looks next and how many are missing. Its own endpoint so that
    /// someone who may not see the schedule learns this and nothing else about it.
    /// </summary>
    [HttpGet("idle")]
    public async Task<ActionResult<QueueIdleDto>> Idle([FromServices] QueueIdleReader idle, CancellationToken ct) =>
        await idle.IdleAsync(ct);

    /// <summary>Tells open pages once. The change is saved by now, so a failure only leaves them to their next poll.</summary>
    private async Task AnnounceAsync(int seriesId, bool pauseChanged)
    {
        try
        {
            await events.QueueReordered(seriesId);
            if (pauseChanged)
            {
                await events.QueuePauseChanged();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not broadcast the queue change of series {SeriesId}", seriesId);
        }

        if (pauseChanged)
        {
            queue.WakePoll();
            await queue.WakeWorkersAsync(CancellationToken.None);
        }
    }
}
