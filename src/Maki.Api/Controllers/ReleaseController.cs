using Microsoft.AspNetCore.Authorization;
using Maki.Api.Auth;
using Maki.Api.Dtos;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Quality;
using Maki.Core.Security;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Controllers;

[ApiController]
[Route("api/v1/release")]
// Every action: the search hits the instance's indexers, the grab downloads, and a block keeps the
// volume search off a release. None is something a read-only account should reach.
[Authorize(Policy = Policies.DownloadChapters)]
public class ReleaseController(
    ReleaseService releaseService, ReleaseSearchCache searches, ILocalizer localizer, ILogger<ReleaseController> logger)
    : ControllerBase
{
    /// <summary>The release is named by its guid alone; the link, title and indexer come from the search.</summary>
    public record GrabRelease(string Guid);

    public record GrabRequest(int SeriesId, GrabRelease Release);

    /// <summary>
    /// Each row carries <c>parsed</c>: its span, tier, score and what the volume search would do with
    /// it. Null when the series has no upgrade profile.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Search(
        [FromQuery] int seriesId, [FromQuery] string? query, [FromServices] TorrentUpgradeService torrents,
        CancellationToken ct)
    {
        try
        {
            var result = await releaseService.SearchAsync(seriesId, query, ct);
            searches.Remember(seriesId, result.Backend, result.Releases);
            var (judgeAdditions, missing) = await torrents.AdditionsAsync(seriesId, volumeFirst: false, ct);
            var views = await torrents.EvaluateAsync(seriesId, result.Releases, ct, judgeAdditions, missing);
            var minSeeders = await torrents.MinSeedersAsync(ct);
            var byGuid = views
                .Where(v => !v.Verdict.Reasons.Contains(SpanVerdictReasons.NoProfile))
                .GroupBy(v => v.Release.Guid)
                .ToDictionary(g => g.Key, g => g.First());
            return Ok(new ReleaseSearchResponse(result.Query, result.Tried, [.. result.Releases.Select(r =>
                ReleaseResultDto.From(r, byGuid.TryGetValue(r.Guid, out var v) ? Parsed(v) : null))], minSeeders,
                result.IndexerFailed));
        }
        catch (ReleaseRefusedException ex)
        {
            return Refused(ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
            logger.LogWarning(ex, "Release search failed for series {SeriesId}", seriesId);
            return this.BadGateway(localizer, "error.release.searchFailed");
        }
    }

    [HttpPost("grab")]
    public async Task<IActionResult> Grab(
        [FromBody] GrabRequest request, [FromServices] ICurrentUser user, [FromServices] MakiDbContext db,
        [FromServices] DirectReleaseService direct, CancellationToken ct)
    {
        if (await db.Series.AnyAsync(s => s.Id == request.SeriesId && s.ArchivedAt != null, ct))
        {
            return this.Conflict(localizer, ReleaseRefusedException.SeriesArchived);
        }

        ReleaseDto? release;
        if (DirectRelease.IsGuid(request.Release.Guid))
        {
            release = await direct.FindAsync(request.SeriesId, request.Release.Guid, ct);
        }
        else
        {
            var backend = await releaseService.ActiveBackendAsync(ct);
            release = searches.Find(request.SeriesId, backend, request.Release.Guid);
        }

        if (release is null)
        {
            return this.Fail(localizer, DirectRelease.IsGuid(request.Release.Guid)
                ? ReleaseRefusedException.DirectGone
                : "error.release.searchExpired");
        }

        try
        {
            var item = await releaseService.GrabAsync(request.SeriesId, release,
                DownloadOrigin.Manual, user.UserId, null, ct);

            // Grabbed by hand from the search: a pending proposal for the same release is settled by it.
            if (await db.TorrentProposals.FirstOrDefaultAsync(p => p.SeriesId == request.SeriesId &&
                    p.ReleaseGuid == release.Guid && p.Status == TorrentProposalStatus.Pending, ct) is { } proposal)
            {
                proposal.Status = TorrentProposalStatus.Accepted;
                proposal.QueueItemId = item.Id;
                proposal.ResolvedByUserId = user.UserId;
                proposal.ResolvedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }

            return Ok(new { queueItemId = item.Id });
        }
        catch (ReleaseRefusedException ex)
        {
            return Refused(ex);
        }
        catch (TorrentClientException ex)
        {
            logger.LogWarning(ex, "The download client refused the grab for series {SeriesId}", request.SeriesId);
            return this.BadGateway(localizer, ex.Failure switch
            {
                TorrentClientFailure.LoginFailed => "error.release.downloadClientLoginFailed",
                TorrentClientFailure.Rejected => "error.release.downloadClientRejected",
                TorrentClientFailure.HeldOutsideLabel => "error.release.downloadClientHeldOutsideLabel",
                _ => "error.release.downloadClientUnreachable",
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
            logger.LogWarning(ex, "Release grab failed for series {SeriesId}", request.SeriesId);
            return this.BadGateway(localizer, "error.release.grabFailed");
        }
    }

    /// <summary>The volume archives the series' linked sources list, for the Sources panel.</summary>
    [HttpGet("direct")]
    public async Task<IActionResult> Direct(
        [FromQuery] int seriesId, [FromServices] DirectReleaseService direct, CancellationToken ct) =>
        Ok(await direct.OverviewAsync(seriesId, ct));

    public record BlockRequest(int SeriesId, string Guid);

    /// <summary>Keeps the volume search off a source's release. It can still be grabbed by hand.</summary>
    [HttpPost("direct/block")]
    public Task<IActionResult> Block(
        [FromBody] BlockRequest request, [FromServices] DirectReleaseService direct, [FromServices] ICurrentUser user,
        CancellationToken ct) => SetBlockedAsync(request, blocked: true, direct, user, ct);

    [HttpPost("direct/unblock")]
    public Task<IActionResult> Unblock(
        [FromBody] BlockRequest request, [FromServices] DirectReleaseService direct, [FromServices] ICurrentUser user,
        CancellationToken ct) => SetBlockedAsync(request, blocked: false, direct, user, ct);

    private async Task<IActionResult> SetBlockedAsync(
        BlockRequest request, bool blocked, DirectReleaseService direct, ICurrentUser user, CancellationToken ct) =>
        await direct.SetBlockedAsync(request.SeriesId, request.Guid, blocked, user.UserId, ct)
            ? NoContent()
            : this.NotFoundMessage(localizer, ReleaseRefusedException.DirectGone);

    private IActionResult Refused(ReleaseRefusedException ex) =>
        ex.Key is ReleaseRefusedException.SeriesArchived or ReleaseRefusedException.AlreadyQueued
        ? this.Conflict(localizer, ex.Key)
        : this.Fail(localizer, ex.Key);

    private static ReleaseParsedDto Parsed(TorrentCandidateView v) => new(
        ReleaseSpanDto.From(v.Parsed.Span, v.WholeSeries),
        QualityNames.Tier(v.Tier),
        v.Score,
        v.Verdict.Outcome switch
        {
            SpanOutcome.AutoGrab => "autoGrab",
            SpanOutcome.Proposal => "proposal",
            _ => "ignore"
        },
        v.Verdict.Reasons,
        v.Verdict.UpgradeCount,
        v.Verdict.AlreadyMetCount,
        v.Verdict.MissingCount,
        v.TitleMatched,
        v.RivalTitle);
}
