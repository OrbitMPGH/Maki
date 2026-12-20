namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/dropfolder"), AdminOnly]
public class DropFolderController(ILocalizer localizer, IAppSettings settings, DropFolderImportService dropFolder, MakiDbContext db) : MakiControllerBase(localizer) {
    public record DropFolderSettings(bool Enabled, string? Path, int IntervalMinutes, string Placement);
    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings(CancellationToken ct) =>
        Ok(
        new DropFolderSettings(
        await settings.GetAsync(ImportDropFolderEnabled, ct) == "true",
        await settings.GetAsync(ImportDropFolderPath, ct), await dropFolder.IntervalMinutesAsync(ct),
        await settings.GetAsync(ImportDropFolderPlacement, ct) == "move" ? "move" : "copy"));
    [HttpPut("settings")]
    public async Task<IActionResult> SetSettings(DropFolderSettings request, CancellationToken ct) {
        var path = Blank(request.Path) ? null : request.Path.Trim();
        if (request.Enabled && path is null) return Fail("error.rootFolder.pathRequired");
        if (path is not null) {
            if (!Directory.Exists(path)) return Fail("error.rootFolder.doesNotExist", new { path });

            var roots = await db.RootFolders.AsNoTracking().Select(r => r.Path).ToListAsync(ct);
            if (roots.Any(r => ManualImportService.IsWithin(r, path)))
                return Fail("error.import.holdsRootFolder");
        }
        await settings.SetAsync(ImportDropFolderEnabled, request.Enabled ? "true" : "false", ct);
        await settings.SetAsync(ImportDropFolderPath, path ?? "", ct);
        await settings.SetAsync(ImportDropFolderIntervalMinutes,
            Clamp(request.IntervalMinutes, 1, 1440).ToString(Inv), ct);
        await settings.SetAsync(ImportDropFolderPlacement, request.Placement == "move" ? "move" : "copy", ct);
        return await GetSettings(ct);
    }

    [HttpGet]
    public async Task<IActionResult> Status(CancellationToken ct) => Ok(Rendered(await dropFolder.StatusAsync(ct)));
    [HttpPost("run")]
    public async Task<IActionResult> Run(CancellationToken ct) {
        await dropFolder.TickAsync(force: true, ct);
        return Ok(Rendered(await dropFolder.StatusAsync(ct)));
    }

    DropFolderStatus Rendered(DropFolderStatus status) => status with {
        Pending = status.Pending.Select(p => p.Detail is null ? p : p with { Detail = Localizer.Get(p.Detail, p.DetailArgs) })
            .ToList(),
    };
}
