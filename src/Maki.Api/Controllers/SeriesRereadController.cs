using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Controllers;

/// <summary>What a finished series offers its reader: something to read after it, or the series again.</summary>
[ApiController]
[Route("api/v1/series")]
public class SeriesRereadController(MakiDbContext db, ICurrentUser currentUser, ILocalizer localizer) : ControllerBase
{
    /// <summary>The "After this" panel. 204 when it has nothing to say.</summary>
    [HttpGet("{id:int}/after")]
    public async Task<IActionResult> After(
        int id, [FromServices] SeriesAfterService after, CancellationToken ct, [FromQuery] DateTime? finishedAt = null)
    {
        if (!await db.Series.AnyAsync(s => s.Id == id, ct))
        {
            return NotFound();
        }

        var result = await after.ForAsync(id, finishedAt?.ToUniversalTime(), ct);
        return result is null ? NoContent() : Ok(result);
    }

    /// <param name="StartedAt">Puts a stopped reread back where it was. Null starts one now.</param>
    public sealed record StartRereadRequest(DateTime? StartedAt = null);

    public sealed record RereadStartedDto(DateTime StartedAt, int ChapterId);

    /// <summary>How long a start waits for work on the series' files. An import can hold them for minutes.</summary>
    private static readonly TimeSpan FilesWait = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Starts reading the series again and answers with the first chapter on disk. Read marks stay, and
    /// so does the reading status. Pressed twice, the first press stands, unless nothing on disk is left in it.
    /// </summary>
    [HttpPost("{id:int}/reread")]
    public async Task<IActionResult> Start(int id, [FromBody] StartRereadRequest? request, CancellationToken ct)
    {
        if (!await db.Series.AnyAsync(s => s.Id == id, ct))
        {
            return NotFound();
        }

        var now = DateTime.UtcNow;
        var start = request?.StartedAt?.ToUniversalTime() is { } earlier && earlier < now ? earlier : now;
        var continueReading = new ContinueReadingService(db);
        if (await RereadPass.StartAsync(db, id, ct) is { } running &&
            await continueReading.NextForAsync(id, ct, followPass: true) is { } waiting)
        {
            return Ok(new RereadStartedDto(running, waiting.ChapterId));
        }

        if (!await db.UserSeriesStates.AnyAsync(s => s.SeriesId == id, ct))
        {
            db.UserSeriesStates.Add(new UserSeriesState { SeriesId = id, UpdatedAt = now });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException e) when (DbErrors.IsUniqueViolation(e))
            {
                db.ChangeTracker.Clear();
            }
        }

        await SetAsync(id, start, ct);
        await CleanupDoneAsync(id, ct);
        if (await continueReading.NextForAsync(id, ct, followPass: true) is { } next)
        {
            return Ok(new RereadStartedDto(start, next.ChapterId));
        }

        await SetAsync(id, null, ct);
        return this.Fail(localizer, "error.series.nothingToReadAgain");
    }

    /// <summary>Stops it before the end. Chapters read this time keep their dates. Answers with when it began, for undo.</summary>
    [HttpDelete("{id:int}/reread")]
    public async Task<IActionResult> Stop(int id, CancellationToken ct)
    {
        if (!await db.Series.AnyAsync(s => s.Id == id, ct))
        {
            return NotFound();
        }

        var startedAt = await RereadPass.StartAsync(db, id, ct);
        await SetAsync(id, null, ct);
        return Ok(new { startedAt });
    }

    /// <summary>
    /// A cleanup of read files that picked its files before the start was saved deletes them now, not after
    /// one of them was answered as the chapter to open. One that comes later sees the start.
    /// </summary>
    private static async Task CleanupDoneAsync(int seriesId, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(FilesWait);
        try
        {
            (await SeriesLocks.SeriesAsync(seriesId, wait.Token)).Dispose();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Something longer than a cleanup has them.
        }
    }

    private Task SetAsync(int seriesId, DateTime? start, CancellationToken ct) =>
        db.UserSeriesStates
            .Where(s => s.SeriesId == seriesId && s.UserId == currentUser.UserId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.RereadStartedAt, start)
                .SetProperty(x => x.UpdatedAt, DateTime.UtcNow), ct);
}
