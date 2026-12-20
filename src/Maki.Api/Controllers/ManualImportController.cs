namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/manualimport"), Authorize(ImportLibrary)]
public class ManualImportController(
    ILocalizer localizer, ManualImportService manualImport, ISchedulerFactory schedulerFactory,
    ILogger<ManualImportController> logger) : MakiControllerBase(localizer) {
    public record PlanRequest(string Path, int SeriesId);
    public record ImportRequest(
        string Path, int SeriesId, ImportDecision Mode, IReadOnlyList<string>? SkipFiles = null, bool Move = false,
        string? ParsingFingerprint = null);
    [HttpGet("browse")]
    public async Task<IActionResult> Browse(string? path, CancellationToken ct) {
        try {
            return await manualImport.BrowseAsync(path, ct) is { } listing
                ? Ok(listing)
                : Fail("error.rootFolder.doesNotExist", new { path });
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return Fail("error.rootFolder.notReadable", new { path });
        }
    }

    [HttpPost("plan")]
    public async Task<IActionResult> Plan(PlanRequest request, CancellationToken ct) {
        if (await manualImport.ReadablePathAsync(request.Path, ct) is not { } full)
            return Fail("error.rootFolder.doesNotExist", new { path = request.Path });
        var parsingFingerprint = NameParsingProfile.Current.Fingerprint;
        var plan = await manualImport.PlanAsync(full, request.SeriesId, ct);
        if (plan is null) return NotFound();
        return Ok(
        new { parsingFingerprint, path = full, plan.SeriesId, plan.SeriesTitle, plan.ReleaseName, plan.Files, error = plan.ErrorKey is not null ? Localizer.Get(plan.ErrorKey, plan.ErrorArgs) : null, plan.HasConflicts, plan.NewChapterCount, plan.ReplacedFileCount, plan.Chapters});
    }

    [HttpPost("import")]
    public async Task<IActionResult> Import(ImportRequest request, CancellationToken ct) {
        if (request.Mode == ImportDecision.Reject) return NoContent();
        if (await manualImport.ReadablePathAsync(request.Path, ct) is not { } full)
            return Fail("error.rootFolder.doesNotExist", new { path = request.Path });
        if (request.ParsingFingerprint is { } reviewed && reviewed != NameParsingProfile.Current.Fingerprint)
            return ConflictMsg("error.queue.planStale");
        var result = await manualImport.ImportAsync(
            full, request.SeriesId,
            request.Mode == ImportDecision.Replace ? TorrentImportMode.Replace : TorrentImportMode.SkipExisting,
            request.SkipFiles is { Count: > 0 } skip ? skip.ToHashSet(Ord) : null,
            request.Move ? ImportPlacement.Move : ImportPlacement.LinkOrCopy, ct);
        if (result is null) return NotFound();
        if (!result.Applied) {
            var rendered = Localizer.Get(result.ErrorKey!, result.ErrorArgs) + (result.Detail is null ? "" : $": {result.Detail}");
            return Conflict(new { error = rendered });
        }
        if (result.Imported > 0) await ChapterFileMeasureJob.TriggerAsync(schedulerFactory, logger);
        return Ok(new ImportDecisionResultDto(result.Imported, result.Linked, result.Skipped, result.Deleted));
    }
}
