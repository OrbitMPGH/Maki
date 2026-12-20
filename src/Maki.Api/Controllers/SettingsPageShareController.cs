namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/settings")]
public class SettingsPageShareController(IAppSettings settings, PageShareInstaller installer, PageShareCache cache, ILocalizer localizer) : MakiControllerBase(localizer) {
    public record PageShareStatus(bool Enabled, bool Installed, int SeriesCount, DateTime? GeneratedAt);
    public record PageShareRequest(bool Enabled);
    [AdminOnly, HttpGet("recommendations/page-share")]
    public async Task<IActionResult> Get(CancellationToken ct) {
        var enabled = await installer.IsEnabledAsync(ct);
        var table = enabled ? await cache.GetAsync(ct) : null;
        return Ok(
        new PageShareStatus(enabled, table is not null || (!enabled && System.IO.File.Exists(cache.DatabasePath)), table?.Count ?? 0, table?.GeneratedAt));
    }

    [AdminOnly, HttpPut("recommendations/page-share")]
    public async Task<IActionResult> Set(PageShareRequest request, CancellationToken ct) {
        await settings.SetAsync(RecommendationsPageShare, request.Enabled ? "true" : "false", ct);
        return Ok(new { request.Enabled });
    }

    [AdminOnly, HttpPost("recommendations/page-share/download")]
    public async Task<IActionResult> Download(CancellationToken ct) {
        var result = await installer.InstallAsync(force: true, ct);
        var reason = result.Reason.StartsWith("install.", Ordinal)
            ? Localizer.Get(result.Reason, result.ReasonArgs)
            : result.Reason;
        return Ok(new { installed = result.Installed, reason, rowCount = result.RowCount });
    }
}
