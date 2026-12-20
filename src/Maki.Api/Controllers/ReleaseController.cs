namespace Maki.Api.Controllers;

[ApiController]
[Route("api/v1/release")]

[Authorize(DownloadChapters)]
public class ReleaseController(ReleaseService releaseService, ReleaseSearchCache searches, ILocalizer localizer, ILogger<ReleaseController> logger)
    : MakiControllerBase(localizer) {
    public record GrabRelease(string Guid);
    public record GrabRequest(int SeriesId, GrabRelease Release);
    [HttpGet]
    public async Task<IActionResult> Search(int seriesId, string? query, [FromServices] TorrentUpgradeService torrents, CancellationToken ct) {
        try {
            var result = await releaseService.SearchAsync(seriesId, query, ct);
            searches.Remember(seriesId, result.Backend, result.Releases);
            var (judgeAdditions, missing) = await torrents.AdditionsAsync(seriesId, volumeFirst: false, ct);
            var views = await torrents.EvaluateAsync(seriesId, result.Releases, ct, judgeAdditions, missing);
            var minSeeders = await torrents.MinSeedersAsync(ct);
            var byGuid = views.Where(v => !v.Verdict.Reasons.Contains(SpanVerdictReasons.NoProfile)).GroupBy(v => v.Release.Guid)
                .ToDictionary(g => g.Key, g => g.First());
            return Ok(new ReleaseSearchResponse(
                result.Query, result.Tried,
                [.. result.Releases.Select(r => ReleaseResultDto.From(r, byGuid.TryGetValue(r.Guid, out var v) ? Parsed(v) : null))],
                minSeeders));
        } catch (ReleaseRefusedException ex) { return Refused(ex); } catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException) {
            logger.LogWarning(ex, "Release search failed for series {SeriesId}", seriesId);
            return BadGatewayMsg("error.release.searchFailed");
        }
    }

    [HttpPost("grab")]
    public async Task<IActionResult> Grab(GrabRequest request, [FromServices] ICurrentUser user, [FromServices] MakiDbContext db, CancellationToken ct) {
        if (await db.Series.AnyAsync(s => s.Id == request.SeriesId && s.ArchivedAt != null, ct))
            return ConflictMsg(ReleaseRefusedException.SeriesArchived);
        var backend = await releaseService.ActiveBackendAsync(ct);
        if (searches.Find(request.SeriesId, backend, request.Release.Guid) is not { } release)
            return Fail("error.release.searchExpired");
        try {
            var item = await releaseService.GrabAsync(request.SeriesId, release, DownloadOrigin.Manual, user.UserId, null, ct);

            if (await db.TorrentProposals.FirstOrDefaultAsync(p => p.SeriesId == request.SeriesId && p.ReleaseGuid == release.Guid && p.Status == TorrentProposalStatus.Pending, ct) is { } proposal) {
                proposal.Status = TorrentProposalStatus.Accepted;
                proposal.QueueItemId = item.Id;
                proposal.ResolvedByUserId = user.UserId;
                proposal.ResolvedAtUtc = UtcNow;
                await db.SaveChangesAsync(ct);
            }
            return Ok(new { queueItemId = item.Id });
        } catch (ReleaseRefusedException ex) { return Refused(ex); } catch (TorrentClientException ex) {
            logger.LogWarning(ex, "The download client refused the grab for series {SeriesId}", request.SeriesId);
            return BadGatewayMsg(ex.Failure switch {
                TorrentClientFailure.LoginFailed => "error.release.downloadClientLoginFailed",
                TorrentClientFailure.Rejected => "error.release.downloadClientRejected",
                TorrentClientFailure.HeldOutsideLabel => "error.release.downloadClientHeldOutsideLabel",
                _ => "error.release.downloadClientUnreachable",
            });
        } catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException) {
            logger.LogWarning(ex, "Release grab failed for series {SeriesId}", request.SeriesId);
            return BadGatewayMsg("error.release.grabFailed");
        }
    }

    IActionResult Refused(ReleaseRefusedException ex) => ex.Key == ReleaseRefusedException.SeriesArchived
        ? ConflictMsg(ex.Key)
        : Fail(ex.Key);
    static ReleaseParsedDto Parsed(TorrentCandidateView v) => new(
        ReleaseSpanDto.From(v.Parsed.Span, v.WholeSeries),
        QualityNames.Tier(v.Tier),
        v.Score,
        v.Verdict.Outcome switch {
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
