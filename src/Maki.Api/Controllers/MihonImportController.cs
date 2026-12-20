using Maki.Core.Mihon;

namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/mihonimport"), Authorize(ImportLibrary)]
public class MihonImportController(ILocalizer localizer, MihonImportService mihon) : MakiControllerBase(localizer) {
    public const int MaxItemsPerRequest = 50;
    public const long MaxUploadBytes = 100L * 1024 * 1024;
    [HttpPost("parse"), RequestSizeLimit(MaxUploadBytes), RequestFormLimits(MultipartBodyLengthLimit = MaxUploadBytes)]
    public async Task<IActionResult> Parse(IFormFile? file, CancellationToken ct) {
        if (!await mihon.DumpAvailableAsync(ct)) return ConflictMsg("error.mihon.dumpUnavailable");
        if (file is null || file.Length == 0) return Fail("error.system.noFileUploaded");
        MihonBackup backup;
        try {

            await using var upload = file.OpenReadStream();
            backup = MihonBackupReader.Read(upload);
        } catch (MihonBackupException ex) {
            return Fail(ex.Reason switch {
                MihonBackupFailure.JsonBackup => "error.mihon.jsonBackup",
                MihonBackupFailure.TooLarge => "error.mihon.tooLarge",
                MihonBackupFailure.Corrupt => "error.mihon.corrupt",
                _ => "error.mihon.notABackup",
            });
        }
        return Ok(new MihonParseResponse(backup.Manga.Select(MihonParsedManga.From).ToList(), backup.SkippedNonLibrary, backup.CategoryCount));
    }

    [HttpPost("resolve")]
    public async Task<IActionResult> Resolve(MihonResolveRequest request, CancellationToken ct) {
        var items = request.Items ?? [];
        if (items.Count > MaxItemsPerRequest)
            return Fail("error.mihon.tooManyItems", new { count = items.Count, max = MaxItemsPerRequest });
        if (!await mihon.DumpAvailableAsync(ct)) return ConflictMsg("error.mihon.dumpUnavailable");
        return Ok(new MihonResolveResponse(await mihon.ResolveAsync(items, ct)));
    }

    [HttpPost("import")]
    public async Task<IActionResult> Import(MihonImportRequest request, CancellationToken ct) {
        var items = request.Items ?? [];
        if (items.Count > MaxItemsPerRequest)
            return Fail("error.mihon.tooManyItems", new { count = items.Count, max = MaxItemsPerRequest });
        if (Blank(request.RunId)) return Fail("error.mihon.runIdRequired");
        if (!await mihon.DumpAvailableAsync(ct)) return ConflictMsg("error.mihon.dumpUnavailable");
        if (request.RootFolderId is int rootFolderId && !await mihon.CanUseRootFolderAsync(rootFolderId, ct))
            return Fail("error.series.rootFolderNotFound");
        return Ok(new MihonImportResponse(await mihon.ImportAsync(request, ct)));
    }
}
