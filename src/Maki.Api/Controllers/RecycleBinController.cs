namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/recyclebin"), Authorize(DeleteSeries)]
public class RecycleBinController(MakiDbContext db, RecycleBinService bin, IAppSettings settings, ILocalizer localizer) : MakiControllerBase(localizer) {
    public record ChapterRef(decimal? Number, int? Volume, string Language);
    public record EntryDto(
        int Id, int SeriesId, string SeriesTitle, bool SeriesExists, string FileName, string RelativePath, long Size,
        string Reason, DateTime DeletedAt, string? DeletedBy, DateTime ExpiresAt, bool Missing, IReadOnlyList<ChapterRef> Chapters);
    public record BinDto(int RetentionDays, long TotalBytes, IReadOnlyList<EntryDto> Entries);
    public record RetentionRequest(int Days);
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) {
        var days = await bin.RetentionDaysAsync(ct);
        var entries = await db.RecycleBin.AsNoTracking().OrderBy(e => e.SeriesTitle).ThenByDescending(e => e.DeletedAtUtc).ToListAsync(ct);
        var seriesIds = entries.Select(e => e.SeriesId).Distinct().ToList();
        var live = (await db.Series.Where(s => seriesIds.Contains(s.Id)).Select(s => new { s.Id, s.RootFolderId }).ToListAsync(ct))
            .ToDictionary(s => s.Id, s => s.RootFolderId);
        var dtos = entries.Select(
        e => new EntryDto(
            e.Id, e.SeriesId, e.SeriesTitle, live.TryGetValue(e.SeriesId, out var root) && root == e.RootFolderId,
            e.RelativePath.Replace('\\', '/').Split('/')[^1], e.RelativePath, e.Size, ReasonName(e.Reason), e.DeletedAtUtc,
            e.DeletedByName, e.DeletedAtUtc.AddDays(days), Missing(e),
            RecycleBinService.Chapters(e).Select(c => new ChapterRef(c.Number, c.Volume, c.Language)).ToList()))
            .ToList();
        return Ok(new BinDto(days, entries.Sum(e => e.Size), dtos));
    }

    [HttpPost("{id:int}/restore")]
    public async Task<IActionResult> Restore(int id, CancellationToken ct) {
        var result = await bin.RestoreAsync(id, ct);
        return result.Status switch {
            RecycleBinService.RestoreStatus.Linked => Ok(new { linked = true, chapters = result.ChaptersLinked }),
            RecycleBinService.RestoreStatus.Unlinked => Ok(new { linked = false, chapters = 0 }),
            RecycleBinService.RestoreStatus.NotFound => NotFoundMsg("error.recycleBin.notFound"),
            RecycleBinService.RestoreStatus.FileMissing => GoneMsg("error.recycleBin.fileMissing"),
            RecycleBinService.RestoreStatus.TargetExists => ConflictMsg("error.recycleBin.targetExists"),
            RecycleBinService.RestoreStatus.TargetInvalid => Fail("error.recycleBin.targetInvalid"),
            RecycleBinService.RestoreStatus.CrossVolume => Fail("error.recycleBin.crossVolume"),
            _ => ServerErrorMsg("error.recycleBin.restoreFailed")
        };
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct) {
        var entry = await db.RecycleBin.FirstOrDefaultAsync(e => e.Id == id, ct);
        if (entry is null) return NotFoundMsg("error.recycleBin.notFound");
        return await bin.DeleteAsync(entry, ct) switch {
            RecycleBinService.DeleteStatus.Deleted => NoContent(),
            RecycleBinService.DeleteStatus.StillMoving => ConflictMsg("error.recycleBin.stillMoving"),
            _ => ServerErrorMsg("error.recycleBin.deleteFailed")
        };
    }

    [HttpDelete]
    public async Task<IActionResult> EmptyBin(CancellationToken ct) {
        var (deleted, failed) = await bin.EmptyAsync(ct);
        return Ok(new { deleted, failed });
    }

    [HttpGet("retention")]
    public async Task<IActionResult> GetRetention(CancellationToken ct) => Ok(new { days = await bin.RetentionDaysAsync(ct) });
    [AdminOnly, HttpPut("retention")]
    public async Task<IActionResult> SetRetention(RetentionRequest request, CancellationToken ct) {
        if (request.Days is < 0 or > 365)
            return Fail("error.recycleBin.retentionRange", new { min = 0, max = 365 });
        await settings.SetAsync(RecycleBinRetentionDays, request.Days.ToString(Inv), ct);
        return NoContent();
    }

    static bool Missing(RecycleBinEntry entry) {
        try { return RecycleBinService.BinFile(entry) is not { } path || !SameVolumeMove.Occupied(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    static string ReasonName(RecycleReason reason) => reason switch {
        RecycleReason.RemoveChapter => "removeChapter",
        RecycleReason.SeriesDelete => "seriesDelete",
        RecycleReason.SeriesArchive => "seriesArchive",
        _ => "deleteFile"
    };
}
