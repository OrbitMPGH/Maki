using Maki.Api.Auth;
using Maki.Core.Configuration;
using Maki.Api.Localization;
using Maki.Metadata.Ranking;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Maki.Api.Controllers;

/// <summary>
/// The personal-shelf ranker's switch and status, beside the page-share table's endpoints under
/// <c>settings/recommendations</c>. On by default and no UI, same as the page-share switch.
/// </summary>
[ApiController]
[Route("api/v1/settings")]
public class SettingsRankerController(
    IAppSettings settings,
    RankerInstaller installer,
    RankerCache cache,
    ILocalizer localizer) : ControllerBase
{
    public record RankerStatus(bool Enabled, bool Installed, string? ModelKind, int TreeCount, int PageShareSeries, DateTime? GeneratedAt);

    public record RankerRequest(bool Enabled);

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("recommendations/ranker")]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var enabled = await installer.IsEnabledAsync(ct);
        var bundle = enabled ? await cache.GetAsync(ct) : null;
        return Ok(new RankerStatus(
            enabled,
            bundle is not null || (!enabled && System.IO.File.Exists(cache.DatabasePath)),
            bundle?.Model.ModelKind,
            bundle?.Model.TreeCount ?? 0,
            bundle?.PageShare.Count ?? 0,
            bundle?.GeneratedAt));
    }

    /// <summary>
    /// Turns the ranker off: whole-shelf requests go back to the hand-set blend on the next uncached
    /// pool, since the flag is part of the cache key. Off also stops the download.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("recommendations/ranker")]
    public async Task<IActionResult> Set([FromBody] RankerRequest request, CancellationToken ct)
    {
        await settings.SetAsync(SettingKeys.RecommendationsRanker, request.Enabled ? "true" : "false", ct);
        return Ok(new { request.Enabled });
    }

    /// <summary>Downloads the bundle now, ignoring the freshness check but not the safety ones.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("recommendations/ranker/download")]
    public async Task<IActionResult> Download(CancellationToken ct)
    {
        var result = await installer.InstallAsync(force: true, ct);
        var reason = result.Reason.StartsWith("install.", StringComparison.Ordinal)
            ? localizer.Get(result.Reason, result.ReasonArgs)
            : result.Reason;
        return Ok(new { installed = result.Installed, reason, rowCount = result.RowCount });
    }
}
