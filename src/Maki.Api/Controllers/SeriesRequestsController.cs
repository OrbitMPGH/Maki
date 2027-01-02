using System.Data;
using System.Globalization;
using Maki.Api.Auth;
using Maki.Api.Dtos;
using Maki.Api.Hubs;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Metadata;
using Maki.Core.Notifications;
using Maki.Core.Security;
using Maki.Core.Text;
using Maki.Data;
using Maki.Data.Identity;
using Maki.Metadata.MangaBaka;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Controllers;

/// <summary>
/// The other half of the permission model: a user without <see cref="MakiPermission.AddSeries"/> or
/// <see cref="MakiPermission.DownloadChapters"/> gets a request form where the button that would
/// answer 403 used to be, and an admin actions it from one page.
/// <para>
/// Creating a request needs no permission — the whole point is that it is what someone with no
/// permissions does. Reading and resolving is admin-only, except that a requester can always see and
/// cancel their own; that split is why the list endpoint is one action with two shapes rather than
/// two endpoints, and why it reaches for <c>IgnoreQueryFilters</c> exactly once, under an explicit
/// admin test.
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/requests")]
public class SeriesRequestsController(
    ILocalizer localizer,
    IUserLocaleResolver locales,
    MakiDbContext db,
    SeriesCreationService seriesCreation,
    DownloadQueueService downloadQueue,
    DownloadBatchNotifier downloadBatches,
    InboxService inbox,
    NotificationService notifications,
    SeriesRequestSubmitter submitter,
    ICurrentUser currentUser,
    ILogger<SeriesRequestsController> logger,
    IAppSettings? appSettings = null,
    MangaBakaLocalStore? catalogue = null,
    EventBroadcaster? events = null) : ControllerBase
{
    private bool IsAdmin => currentUser.Has(MakiPermission.Admin);

    /// <summary>
    /// Admins get every request; everyone else gets the ones they are on. <paramref name="status"/> is
    /// "pending" (the default the page opens on), "resolved", or "all".
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string status = "all", CancellationToken ct = default)
    {
        // First, so that the rows below no longer name who kept one that is back.
        if (IsAdmin)
        {
            await ReleaseStaleClaimsAsync(ct);
            await AnnounceReturnedAsync(ct);
        }

        // The global query filter narrows to the caller's own rows, which is exactly right for a
        // requester and exactly wrong for the admin page this endpoint also serves.
        var query = IsAdmin ? db.SeriesRequests.IgnoreQueryFilters() : db.SeriesRequests;

        query = status.ToLowerInvariant() switch
        {
            "pending" => query.Where(r =>
                r.Status == SeriesRequestStatus.Pending || r.Status == SeriesRequestStatus.Processing),
            "resolved" => query.Where(r =>
                r.Status != SeriesRequestStatus.Pending && r.Status != SeriesRequestStatus.Processing),
            _ => query,
        };

        var rows = await query
            .AsNoTracking()
            // Pending first, then newest — the queue an admin works through, not a chronology.
            .OrderBy(r => r.Status == SeriesRequestStatus.Pending || r.Status == SeriesRequestStatus.Processing ? 0 : 1)
            .ThenByDescending(r => r.Created)
            .Take(500)
            .ToListAsync(ct);

        return Ok(await WithTrackAsync(await ToDtosAsync(rows, ct), ct));
    }

    /// <summary>More than the first picks and one window ever ask about at once.</summary>
    private const int MaxAsked = 40;

    /// <summary>
    /// Which of these catalogue series somebody else has asked for and is still waiting on, so that the
    /// caller can join them. Only that and since when: no name, no note, no number of people and no
    /// request id. A request for some of the chapters is left out, since joining it would ask for less
    /// than the caller sees, and so is every series the caller's content rating limit hides or whose
    /// rating is unknown.
    /// </summary>
    [HttpGet("asked")]
    public async Task<IActionResult> Asked([FromQuery] string? ids, CancellationToken ct)
    {
        var wanted = (ids ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(id => long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .Where(id => id > 0)
            .Distinct()
            .Take(MaxAsked)
            .ToList();
        var facts = await FactsAsync(wanted, ct);
        var allowed = wanted
            .Where(id => ContentRating.Permits(facts.GetValueOrDefault(id)?.ContentRating, currentUser.MaxContentRating))
            .Select(id => id.ToString(CultureInfo.InvariantCulture))
            .ToList();

        var open = await db.SeriesRequests.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.Kind == SeriesRequestKind.NewSeries &&
                        (r.Status == SeriesRequestStatus.Pending || r.Status == SeriesRequestStatus.Processing) &&
                        r.ChapterStart == null && r.ChapterEnd == null &&
                        r.MetadataProviderId != null && allowed.Contains(r.MetadataProviderId))
            .Select(r => new
            {
                ProviderId = r.MetadataProviderId!, r.Created, Mine = r.People.Any(p => p.UserId == currentUser.UserId),
            })
            .ToListAsync(ct);

        return Ok(open
            .GroupBy(r => r.ProviderId)
            .Where(g => !g.Any(r => r.Mine))
            .Select(g => new AskedForDto(g.Key, g.Min(r => r.Created)))
            .ToList());
    }

    /// <summary>What waits for an answer now, for the nav badge. Cheap enough to poll; admin-only, like the page.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("pendingcount")]
    public async Task<IActionResult> PendingCount(CancellationToken ct)
    {
        await ReleaseStaleClaimsAsync(ct);
        await AnnounceReturnedAsync(ct);
        var now = DateTime.UtcNow;
        var count = await db.SeriesRequests
            .IgnoreQueryFilters()
            .CountAsync(r => r.Status == SeriesRequestStatus.Pending && (r.ReturnsAt == null || r.ReturnsAt <= now), ct);

        return Ok(new { count });
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateSeriesRequestBody body, CancellationToken ct)
    {
        if (!Enum.TryParse<SeriesRequestKind>(body.Kind, true, out var kind) || !Enum.IsDefined(kind))
        {
            return this.Fail(localizer, "error.requests.unknownKind");
        }

        var (start, end) = NormalizeRange(body.ChapterStart, body.ChapterEnd);
        if (start is not null && end is not null && end < start)
        {
            return this.Fail(localizer, "error.requests.chapterRangeInvalid");
        }

        if (Trimmed(body.Note) is { Length: > SeriesRequest.NoteMaxLength })
        {
            return this.Fail(localizer, "error.requests.noteTooLong", new { max = SeriesRequest.NoteMaxLength });
        }

        var request = new SeriesRequest
        {
            UserId = currentUser.UserId,
            Kind = kind,
            Status = SeriesRequestStatus.Pending,
            ChapterStart = start,
            ChapterEnd = end,
            Note = Trimmed(body.Note),
            Created = DateTime.UtcNow,
        };

        if (kind == SeriesRequestKind.NewSeries)
        {
            if (string.IsNullOrWhiteSpace(body.MetadataProviderId))
            {
                return this.Fail(localizer, "error.requests.seriesRequired");
            }

            if (await submitter.FillNewSeriesAsync(
                    request, body.MetadataProviderId, ct, currentUser.MaxContentRating) is { } failed)
            {
                if (failed.Error == SeriesRequestSubmitError.SeriesAlreadyExists)
                {
                    return await SeriesAlreadyHereAsync(failed.ExistingSeriesId, ct);
                }

                if (failed.Error == SeriesRequestSubmitError.ContentRatingTooHigh)
                {
                    return this.Forbidden(localizer, "error.requests.contentRating");
                }

                return this.Fail(localizer, "error.requests.metadataNotFound");
            }
        }
        else
        {
            if (body.SeriesId is not int seriesId)
            {
                return this.Fail(localizer, "error.requests.seriesIdRequired");
            }

            // Through the filter on purpose: a user may only request chapters of a series they can
            // actually see.
            var series = await db.Series
                .Where(s => s.Id == seriesId)
                .Select(s => new { s.Id, s.Title, s.Year })
                .FirstOrDefaultAsync(ct);

            if (series is null)
            {
                return NotFound();
            }

            request.SeriesId = series.Id;
            request.Title = series.Title;
            request.Year = series.Year;
        }

        var submitted = await submitter.SubmitOrJoinAsync(request, currentUser.UserName, ct);
        if (submitted.Error == SeriesRequestSubmitError.SeriesAlreadyExists)
        {
            return await SeriesAlreadyHereAsync(submitted.ExistingSeriesId, ct);
        }

        if (submitted.Request is not { } saved)
        {
            return this.Conflict(localizer, "error.requests.alreadyPending");
        }

        var dto = (await WithTrackAsync(await ToDtosAsync([saved], ct), ct))[0];
        return CreatedAtAction(nameof(List), new { id = saved.Id }, dto);
    }

    private async Task<IActionResult> SeriesAlreadyHereAsync(int? seriesId, CancellationToken ct)
    {
        const string key = "error.requests.seriesAlreadyExists";
        // The id is only worth handing back when this user can open that series.
        int? visibleId = seriesId is int existingId && await db.Series.AnyAsync(s => s.Id == existingId, ct)
            ? existingId
            : null;
        return Conflict(new { code = key, error = localizer.Get(key), seriesId = visibleId });
    }

    /// <summary>
    /// Narrows what a pending request asks for before approving it — "everything" trimmed to the
    /// first ten chapters. Pending only: once approved the chapters are queued and the recorded
    /// range is a record of what was actually done, so editing it afterwards would make it a lie.
    /// <para>
    /// The requester's original bounds are snapshotted on the first edit, so the page can say
    /// "asked for everything, trimmed to 1–10" rather than presenting the admin's range as theirs.
    /// </para>
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("{id:int}")]
    public async Task<IActionResult> Edit(int id, [FromBody] EditSeriesRequestBody body, CancellationToken ct)
    {
        var request = await db.SeriesRequests.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == id, ct);
        if (request is null)
        {
            return NotFound();
        }

        if (request.Status != SeriesRequestStatus.Pending)
        {
            // Same disambiguation Approve and Reject use: a request another admin is still claiming
            // reads as "in progress", not "already resolved". The conditional update below would
            // draw that line anyway, so asking it directly here keeps the two answers consistent.
            return await ResolveClaimConflictAsync(id, ct);
        }

        var (start, end) = NormalizeRange(body.ChapterStart, body.ChapterEnd);
        if (start is not null && end is not null && end < start)
        {
            return this.Fail(localizer, "error.requests.chapterRangeInvalid");
        }

        if (start == request.ChapterStart && end == request.ChapterEnd)
        {
            // No change: don't stamp an edit that didn't happen, or a saved-with-no-edits dialog
            // would permanently label the request as adjusted.
            return Ok((await ToDtosAsync([request], ct))[0]);
        }

        // Conditional write, same reason Approve claims this way: reading Pending and saving on the
        // tracked entity can overwrite an approval that finishes in between. On 0 rows either Approve
        // has already claimed it or another admin resolved it first: either way there is no range
        // left to edit.
        var editedAt = DateTime.UtcNow;
        int affected;
        try
        {
            affected = await db.SeriesRequests.IgnoreQueryFilters()
                .Where(r => r.Id == id && r.Status == SeriesRequestStatus.Pending)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(r => r.OriginalChapterStart,
                        r => r.EditedAt == null ? r.ChapterStart : r.OriginalChapterStart)
                    .SetProperty(r => r.OriginalChapterEnd,
                        r => r.EditedAt == null ? r.ChapterEnd : r.OriginalChapterEnd)
                    .SetProperty(r => r.ChapterStart, start)
                    .SetProperty(r => r.ChapterEnd, end)
                    .SetProperty(r => r.EditedAt, editedAt)
                    .SetProperty(r => r.EditedByUserId, currentUser.UserId), ct);
        }
        catch (Exception e) when (DbErrors.IsUniqueViolation(e))
        {
            // The new range matches another Pending request of this user's for the same series
            // (or the same provider id): the partial unique index refuses the row, same as a
            // fresh submit would. Same answer either way. ExecuteUpdateAsync doesn't wrap this in a
            // DbUpdateException the way SaveChangesAsync does, hence catching Exception itself.
            return this.Conflict(localizer, "error.requests.alreadyPending");
        }

        if (affected != 1)
        {
            return await ResolveClaimConflictAsync(id, ct);
        }

        var edited = await db.SeriesRequests.IgnoreQueryFilters().AsNoTracking()
            .FirstAsync(r => r.Id == id, ct);

        logger.LogInformation(
            "{User} edited request {Id} to chapters {Start}–{End}",
            currentUser.UserName, id, start, end);

        inbox.Raise(InboxEventType.RequestEdited, new InboxMessage(
                Key: "inbox.request.edited",
                Params: InboxMessage.Args(new { title = edited.Title, range = RangeKey(start, end), start = ChapterLabel(start), end = ChapterLabel(end) }),
                Url: PageOf(id)),
            InboxAudience.Request(edited.Id));
        await TellPeopleAsync(id);

        return Ok((await ToDtosAsync([edited], ct))[0]);
    }

    /// <summary>How long an approval holds its request before another may take over one that never finished.</summary>
    internal static readonly TimeSpan ApprovalClaimLifetime = TimeSpan.FromMinutes(30);

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("{id:int}/approve")]
    public async Task<IActionResult> Approve(int id, [FromBody] ApproveSeriesRequestBody body, CancellationToken ct)
    {
        var request = await db.SeriesRequests.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (request is null)
        {
            return NotFound();
        }

        var claim = new ApprovalClaim(id, DateTime.UtcNow);
        var staleBefore = claim.At - ApprovalClaimLifetime;
        var anyRange = body.Seen is null;
        var (seenStart, seenEnd) = (body.Seen?.ChapterStart, body.Seen?.ChapterEnd);
        var claimed = await db.SeriesRequests.IgnoreQueryFilters()
            .Where(r => r.Id == id && (r.Status == SeriesRequestStatus.Pending ||
                r.Status == SeriesRequestStatus.Processing && r.ApprovalClaimedAtUtc < staleBefore))
            // Another admin may have changed the range since this one read it.
            .Where(r => anyRange || (r.ChapterStart == seenStart && r.ChapterEnd == seenEnd))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(r => r.Status, SeriesRequestStatus.Processing)
                .SetProperty(r => r.ApprovalClaimedAtUtc, claim.At), ct);
        if (claimed != 1)
        {
            // The claim is the guard now, so it has to answer both questions the old
            // Status != Pending check answered: a request somebody already resolved reads as
            // resolved, and only one that is still Pending and held by another admin reads as
            // in progress.
            return !anyRange && await db.SeriesRequests.IgnoreQueryFilters().AnyAsync(
                    r => r.Id == id && r.Status == SeriesRequestStatus.Pending &&
                         !(r.ChapterStart == seenStart && r.ChapterEnd == seenEnd), ct)
                ? this.Conflict(localizer, "error.requests.changedMeanwhile")
                : await ResolveClaimConflictAsync(id, ct);
        }
        // The claim went through ExecuteUpdate, which the change tracker never sees, so this
        // entity still holds its pre-claim values. Assigning them by hand instead of reloading
        // leaves the tracker thinking Processing was always the original: setting Status back to
        // Pending on a failure then looks like no change at all and the release writes nothing,
        // stranding the request until the stale window expires.
        await db.Entry(request).ReloadAsync(CancellationToken.None);

        int queued;
        try
        {
            if (request.Kind == SeriesRequestKind.NewSeries && request.SeriesId is null)
            {
                // Inside the claim-release try: a throw from CreateAsync (provider call, folder
                // naming, first save) used to leave the request in Processing for the whole 30-minute
                // stale window with nothing to release it early.
                // No folder chosen: the root folder rules pick one among those the approving admin can use.
                var result = await seriesCreation.CreateAsync(
                    request.MetadataProviderId!, body.RootFolderId, monitored: true, body.MonitorNewItems, ct,
                    attributedUserId: request.UserId, addedFrom: "request", originatingRequest: request,
                    clientMutationId: SeriesCreationResult.MutationIdFor(request),
                    usableRootFolderIds: currentUser.AllRootFolders || currentUser.Has(MakiPermission.Admin)
                        ? null
                        : currentUser.RootFolderIds);

                if (result.Series is null)
                {
                    // Everything except "somebody already added it" leaves the request unresolved, so
                    // the claim has to go back or it sits in Processing until the stale window expires.
                    if (result.Error is SeriesCreationError.ArchivedInLibrary && result.ExistingSeriesId is int archivedId
                        && await db.Series.AnyAsync(s => s.Id == archivedId, ct))
                    {
                        await ReleaseClaimAsync(request, claim.At);
                        return this.ArchivedExists(localizer, archivedId);
                    }

                    if (result.Error is not (SeriesCreationError.AlreadyInLibrary or SeriesCreationError.ArchivedInLibrary))
                    {
                        await ReleaseClaimAsync(request, claim.At);
                        return result.Error switch
                        {
                            SeriesCreationError.RootFolderNotFound => this.Fail(localizer, body.RootFolderId is null
                                ? "error.requests.rootFolderRequired"
                                : "error.requests.rootFolderNotFound"),
                            SeriesCreationError.MetadataNotFound =>
                                this.Fail(localizer, "error.requests.metadataNotFound"),
                            // An earlier approval of this request committed a series that has since
                            // been deleted. Not "already in library" and not a fresh add either: the
                            // receipt that makes approval retry-safe is keyed on the request, so
                            // creating again here would mean honouring it after its result was thrown
                            // away.
                            SeriesCreationError.OperationResultGone =>
                                this.Conflict(localizer, "error.requests.approvedSeriesDeleted"),
                            SeriesCreationError.MutationIdReused =>
                                this.Conflict(localizer, "error.requests.approvedElsewhere"),
                            _ => this.Fail(localizer, "error.requests.metadataNotFound"),
                        };
                    }

                    // Somebody added it between the request and the approval. Nothing to do, but the
                    // request is genuinely satisfied — resolve it rather than making the admin reject
                    // a request whose outcome already happened. The series it already landed under is
                    // still worth linking: dropping it here is exactly the bug this branch exists to
                    // avoid.
                    if (result.ExistingSeriesId is int existingSeriesId)
                    {
                        request.SeriesId = existingSeriesId;
                        request.Title = result.ExistingSeriesTitle ?? request.Title;
                    }
                    return await ResolveAsAlreadyPresentAsync(request, claim, ct);
                }

                request.SeriesId = result.Series.Id;
                // The title the series actually landed under, which is what the requester will
                // look for.
                request.Title = result.Series.Title;

                if (result.Warnings.Count > 0)
                {
                    logger.LogWarning(
                        "Approving request {Id} added {Title} with warnings: {Warnings}",
                        request.Id, result.Series.Title, string.Join(" ", result.Warnings));
                }
            }

            if (request.SeriesId is not int seriesId)
            {
                // A chapters request whose series was deleted since: nothing to queue, so approving
                // it would only tell the requester their chapters are on the way.
                await ReleaseClaimAsync(request, claim.At);
                return this.Conflict(localizer, "error.requests.seriesGone");
            }

            // The queue would drop every chapter of an archived series, and the request would read
            // as approved with nothing on the way.
            // Unfiltered, or a series outside the caller's root folders reads as active.
            if (await db.Series.IgnoreQueryFilters().AnyAsync(s => s.Id == seriesId && s.ArchivedAt != null, ct))
            {
                await ReleaseClaimAsync(request, claim.At);
                // Like Add: the id only goes to a caller who can open the series.
                return await db.Series.AnyAsync(s => s.Id == seriesId, ct)
                    ? this.ArchivedExists(localizer, seriesId)
                    : this.Conflict(localizer, "error.series.alreadyExists");
            }

            queued = await QueueRangeAsync(
                seriesId, request.Title, request.ChapterStart, request.ChapterEnd, request.UserId, claim, ct);

            if (!await CompleteAsync(request, claim, queued, Trimmed(body.Note), ct))
            {
                return await ResolveClaimConflictAsync(id, ct);
            }
        }
        catch (Exception ex)
        {
            // Only the write above clears the claim, so any throw here (including cancellation, e.g.
            // an admin closing the tab mid-approval) must release it or the request stays stuck
            // reading Processing, refusing Reject, Delete and retried approvals until it expires.
            logger.LogWarning(ex, "Releasing the approval claim on request {Id} after a failure", request.Id);
            await ReleaseClaimAsync(request, claim.At);
            throw;
        }

        await NotifyResolvedAsync(request, approved: true, queued, ct);

        return Ok((await ToDtosAsync([request], ct))[0]);
    }

    /// <summary>The claim one approval holds on its request. A newer one on the row means somebody else took it over.</summary>
    private sealed class ApprovalClaim(int requestId, DateTime at)
    {
        public int RequestId { get; } = requestId;
        public DateTime At { get; set; } = at;
    }

    /// <summary>How old a claim may get before the approval holding it renews it.</summary>
    private static readonly TimeSpan ApprovalClaimRenewal = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Renews the claim of an approval that takes long, so its request is not opened again under it. False once
    /// somebody else has it, or has answered the request.
    /// </summary>
    private async Task<bool> HoldAsync(ApprovalClaim claim, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (now - claim.At < ApprovalClaimRenewal)
        {
            return true;
        }

        var held = claim.At;
        if (await db.SeriesRequests.IgnoreQueryFilters()
                .Where(r => r.Id == claim.RequestId && r.Status == SeriesRequestStatus.Processing && r.ApprovalClaimedAtUtc == held)
                .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.ApprovalClaimedAtUtc, now), ct) != 1)
        {
            return false;
        }

        claim.At = now;
        return true;
    }

    /// <summary>Approves the request while <paramref name="claim"/> still holds it. Nobody is told here.</summary>
    private async Task<bool> CompleteAsync(
        SeriesRequest request, ApprovalClaim claim, int queued, string? note, CancellationToken ct)
    {
        var held = claim.At;
        var written = await db.SeriesRequests.IgnoreQueryFilters()
            .Where(r => r.Id == request.Id && r.Status == SeriesRequestStatus.Processing && r.ApprovalClaimedAtUtc == held)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(r => r.Status, SeriesRequestStatus.Approved)
                .SetProperty(r => r.ApprovalClaimedAtUtc, (DateTime?)null)
                .SetProperty(r => r.ReturnsAt, (DateTime?)null)
                .SetProperty(r => r.SeriesId, request.SeriesId)
                .SetProperty(r => r.Title, request.Title)
                .SetProperty(r => r.QueuedCount, queued)
                .SetProperty(r => r.ResolvedAt, DateTime.UtcNow)
                .SetProperty(r => r.ResolvedByUserId, currentUser.UserId)
                .SetProperty(r => r.ResolutionNote, note), ct) == 1;
        // The entity still has what it held before, and a later save would write that.
        await db.Entry(request).ReloadAsync(CancellationToken.None);
        if (!written)
        {
            logger.LogWarning("Request {Id} was answered by somebody else while its approval was running", request.Id);
        }

        return written;
    }

    /// <summary>
    /// The claim on a resolve action (approve, reject, edit) lost the race: answers whether that is
    /// because another admin is still mid-approval, or because the request was already resolved one
    /// way or another. Shared so the three call sites agree on the same read.
    /// </summary>
    private async Task<IActionResult> ResolveClaimConflictAsync(int id, CancellationToken ct)
    {
        var status = await db.SeriesRequests.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.Id == id).Select(r => (SeriesRequestStatus?)r.Status)
            .FirstOrDefaultAsync(ct);
        if (status is null)
        {
            return NotFound();
        }

        return status is SeriesRequestStatus.Pending or SeriesRequestStatus.Processing
            ? this.Conflict(localizer, "error.requests.approvalInProgress")
            : this.Conflict(localizer, "error.requests.alreadyResolved");
    }

    /// <summary>
    /// Opens the requests whose approval never ended, because Maki was stopped in the middle of it. Nothing else
    /// does, and the page has no buttons for one that is being approved.
    /// </summary>
    private async Task ReleaseStaleClaimsAsync(CancellationToken ct)
    {
        var staleBefore = DateTime.UtcNow - ApprovalClaimLifetime;
        var stale = await db.SeriesRequests.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.Status == SeriesRequestStatus.Processing && r.ApprovalClaimedAtUtc < staleBefore)
            .ToListAsync(ct);
        foreach (var request in stale)
        {
            logger.LogInformation("The approval of request {Id} never ended; it waits for an answer again", request.Id);
            await ReleaseClaimAsync(request, request.ApprovalClaimedAtUtc!.Value);
        }
    }

    /// <summary>
    /// Puts a claimed request back to Pending so it can be approved, rejected or withdrawn again.
    /// <para>
    /// Written straight to the row rather than through the change tracker: the tracked entity may be
    /// holding a half-applied Approved state from the save that just failed, and a second
    /// <c>SaveChangesAsync</c> on it would either write that or fail the same way. The series id and
    /// title ride along because a NewSeries approval may have committed the series before the
    /// failure — dropping them would orphan it from the request, and the mutation receipt keyed on
    /// the request would refuse to create it again.
    /// </para>
    /// <para>
    /// Takes no cancellation token on purpose. The commonest way to get here is the request's own
    /// token being cancelled, and passing it on would cancel the release as well — stranding the
    /// claim in exactly the case this exists for. Best effort otherwise: a release that cannot be
    /// written leaves the stale window as the backstop.
    /// </para>
    /// <para>
    /// The submitter's pre-check treats a Processing request as already pending, but that read is
    /// itself best-effort: an identical request can still land as Pending while this one is
    /// Processing, and putting this one back to Pending then collides with it on the partial unique
    /// index. That is a genuine duplicate by then, not a claim worth holding, so it resolves as one
    /// instead of sitting Processing until the stale window expires.
    /// </para>
    /// </summary>
    /// <param name="claimedAt">The claim to release. One that somebody else has taken since stays.</param>
    private async Task ReleaseClaimAsync(SeriesRequest request, DateTime claimedAt)
    {
        try
        {
            await db.SeriesRequests.IgnoreQueryFilters()
                .Where(r => r.Id == request.Id && r.Status == SeriesRequestStatus.Processing &&
                            r.ApprovalClaimedAtUtc == claimedAt)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(r => r.Status, SeriesRequestStatus.Pending)
                    .SetProperty(r => r.ApprovalClaimedAtUtc, (DateTime?)null)
                    .SetProperty(r => r.SeriesId, request.SeriesId)
                    .SetProperty(r => r.Title, request.Title), CancellationToken.None);
        }
        catch (Exception ex) when (DbErrors.IsUniqueViolation(ex))
        {
            logger.LogWarning(ex,
                "Request {Id} could not be released to Pending, a duplicate is already pending; rejecting it instead",
                request.Id);
            await ResolveAsDuplicateAsync(request, claimedAt);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not release the approval claim on request {Id}", request.Id);
        }
    }

    /// <summary>
    /// Rejects a Processing request that lost the race to an identical Pending one instead of
    /// leaving it stranded. Best effort like <see cref="ReleaseClaimAsync"/>: a failure here still
    /// has the stale window as its backstop.
    /// </summary>
    private async Task ResolveAsDuplicateAsync(SeriesRequest request, DateTime claimedAt)
    {
        try
        {
            var note = localizer.GetFor(
                await locales.ResolveAsync(request.UserId, CancellationToken.None),
                "error.requests.alreadyPending");
            await db.SeriesRequests.IgnoreQueryFilters()
                .Where(r => r.Id == request.Id && r.Status == SeriesRequestStatus.Processing &&
                            r.ApprovalClaimedAtUtc == claimedAt)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(r => r.Status, SeriesRequestStatus.Rejected)
                    .SetProperty(r => r.ApprovalClaimedAtUtc, (DateTime?)null)
                    .SetProperty(r => r.ResolvedAt, DateTime.UtcNow)
                    .SetProperty(r => r.ResolutionNote, note), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not resolve request {Id} as a duplicate after a failed release", request.Id);
        }
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("{id:int}/reject")]
    public async Task<IActionResult> Reject(int id, [FromBody] RejectSeriesRequestBody body, CancellationToken ct)
    {
        var exists = await db.SeriesRequests.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(r => r.Id == id, ct);
        if (!exists)
        {
            return NotFound();
        }

        // Conditional write instead of read-then-save on a tracked entity: a Chapters approval that
        // completes between the read and this save used to be overwritten by Rejected here, telling
        // the requester their request was declined when it had just been granted. On 0 rows the
        // request is either mid-approval or already resolved one way or another.
        var resolvedAt = DateTime.UtcNow;
        var note = Trimmed(body.Note);
        var affected = await db.SeriesRequests.IgnoreQueryFilters()
            .Where(r => r.Id == id && r.Status == SeriesRequestStatus.Pending)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(r => r.Status, SeriesRequestStatus.Rejected)
                .SetProperty(r => r.ReturnsAt, (DateTime?)null)
                .SetProperty(r => r.ResolvedAt, resolvedAt)
                .SetProperty(r => r.ResolvedByUserId, currentUser.UserId)
                .SetProperty(r => r.ResolutionNote, note), ct);

        if (affected != 1)
        {
            return await ResolveClaimConflictAsync(id, ct);
        }

        var request = await db.SeriesRequests.IgnoreQueryFilters().AsNoTracking()
            .FirstAsync(r => r.Id == id, ct);

        await NotifyResolvedAsync(request, approved: false, queued: 0, ct);

        return Ok((await ToDtosAsync([request], ct))[0]);
    }

    /// <summary>
    /// Keeps a request for later: it stays open for whoever asked, leaves the admins' list, and is back on it
    /// after a month. Until its return is announced, <see cref="SeriesRequest.ResolvedAt"/> and
    /// <see cref="SeriesRequest.ResolvedByUserId"/> hold when it was kept and by whom.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("{id:int}/later")]
    public Task<IActionResult> KeepForLater(int id, CancellationToken ct) =>
        SetReturnAsync(id, DateTime.UtcNow.AddMonths(1), currentUser.UserId, ct);

    /// <summary>Puts a request kept for later back on the list at once.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpDelete("{id:int}/later")]
    public Task<IActionResult> DecideNow(int id, CancellationToken ct) => SetReturnAsync(id, null, null, ct);

    private async Task<IActionResult> SetReturnAsync(int id, DateTime? returnsAt, int? keptBy, CancellationToken ct)
    {
        DateTime? keptAt = keptBy is null ? null : DateTime.UtcNow;
        // Conditional like Reject: an approval that finishes in between must not be left with a return date.
        var affected = await db.SeriesRequests.IgnoreQueryFilters()
            .Where(r => r.Id == id && r.Status == SeriesRequestStatus.Pending)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(r => r.ReturnsAt, returnsAt)
                .SetProperty(r => r.ResolvedAt, keptAt)
                .SetProperty(r => r.ResolvedByUserId, keptBy), ct);
        var request = await db.SeriesRequests.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (request is null)
        {
            return NotFound();
        }

        if (affected != 1)
        {
            return await ResolveClaimConflictAsync(id, ct);
        }

        await TellPeopleAsync(id);
        return Ok((await ToDtosAsync([request], ct))[0]);
    }

    /// <summary>
    /// Tells the admins about each request whose month is over. No job looks for them: the list and the nav
    /// badge do when an admin's app asks. Clearing when it was kept is the claim, so it is told once. Who kept
    /// it can't be: that account may be gone by now.
    /// </summary>
    private async Task AnnounceReturnedAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var returned = await db.SeriesRequests.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.Status == SeriesRequestStatus.Pending && r.ReturnsAt <= now && r.ResolvedAt != null)
            .Select(r => new
            {
                r.Id,
                r.Title,
                User = db.Users.Where(u => u.Id == r.UserId).Select(u => u.DisplayName ?? u.UserName).FirstOrDefault(),
            })
            .ToListAsync(ct);
        foreach (var request in returned)
        {
            var claimed = await db.SeriesRequests.IgnoreQueryFilters()
                .Where(r => r.Id == request.Id && r.Status == SeriesRequestStatus.Pending && r.ReturnsAt <= now &&
                            r.ResolvedAt != null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(r => r.ResolvedAt, (DateTime?)null)
                    .SetProperty(r => r.ResolvedByUserId, (int?)null), ct);
            if (claimed == 1)
            {
                inbox.Raise(InboxEventType.RequestSubmitted, new InboxMessage(
                        Key: "inbox.request.returned",
                        Params: InboxMessage.Args(new { user = request.User ?? string.Empty, title = request.Title }),
                        Url: PageOf(request.Id)),
                    InboxAudience.Admins);
            }
        }
    }

    /// <summary>
    /// The sentences the four reasons for a no start from, in the language of whoever asked first. The admin
    /// can change them before they are sent.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("{id:int}/reasons")]
    public async Task<IActionResult> Reasons(int id, CancellationToken ct)
    {
        var userId = await db.SeriesRequests.IgnoreQueryFilters()
            .Where(r => r.Id == id).Select(r => (int?)r.UserId).FirstOrDefaultAsync(ct);
        if (userId is null)
        {
            return NotFound();
        }

        var locale = await locales.ResolveAsync(userId.Value, ct);
        return Ok(new RequestReasonsDto(
            localizer.GetFor(locale, "inbox.request.reason.onlyRaws"),
            localizer.GetFor(locale, "inbox.request.reason.noRoom"),
            localizer.GetFor(locale, "inbox.request.reason.notForUs"),
            localizer.GetFor(locale, "error.requests.alreadyInLibrary")));
    }

    /// <summary>
    /// How many chapters a yes would queue, by request, for the open ones whose series is in the library: the
    /// same chapters <see cref="QueueRangeAsync"/> takes, unwanted ones included, without those on their way.
    /// 0 when all of them are here or on their way.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("missing")]
    public async Task<IActionResult> Missing(CancellationToken ct)
    {
        var missing = await (
                from r in db.SeriesRequests.IgnoreQueryFilters()
                join c in db.Chapters.IgnoreQueryFilters() on r.SeriesId equals c.SeriesId
                where r.Status == SeriesRequestStatus.Pending && c.ChapterFileId == null &&
                      ((r.ChapterStart == null && r.ChapterEnd == null) ||
                       (c.Number != null &&
                        (r.ChapterStart == null || c.Number >= r.ChapterStart) &&
                        (r.ChapterEnd == null || c.Number <= r.ChapterEnd))) &&
                      !db.DownloadQueue.Any(q => q.ActiveChapterId == c.Id)
                group c by r.Id
                into g
                select new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var open = await db.SeriesRequests.IgnoreQueryFilters()
            .Where(r => r.Status == SeriesRequestStatus.Pending && r.SeriesId != null)
            .Select(r => r.Id)
            .ToListAsync(ct);
        return Ok(open.ToDictionary(id => id, id => missing.GetValueOrDefault(id)));
    }

    /// <summary>The Requests page, opened on this one.</summary>
    internal static string PageOf(int requestId) => $"/requests?request={requestId}";

    /// <summary>
    /// A requester taking themselves off a pending request, which goes when nobody else is on it, or an
    /// admin clearing any row. A requester may not delete one that has been resolved: the resolution note
    /// is the answer they were given.
    /// </summary>
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        // Holds the write lock from here on, or somebody who joins between the read and the save would
        // go with the request of the last one leaving it.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

        // Unfiltered with its people, or the one leaving would look like the last one on it.
        var request = await db.SeriesRequests.IgnoreQueryFilters()
            .Include(r => r.People)
            .Where(r => IsAdmin || r.People.Any(p => p.UserId == currentUser.UserId))
            .FirstOrDefaultAsync(r => r.Id == id, ct);

        if (request is null)
        {
            return NotFound();
        }

        if (request.Status == SeriesRequestStatus.Processing)
        {
            return this.Conflict(localizer, "error.requests.approvalInProgress");
        }

        if (!IsAdmin && request.Status != SeriesRequestStatus.Pending)
        {
            return this.Conflict(localizer, "error.requests.alreadyResolved");
        }

        var people = request.People.Select(p => p.UserId).ToList();
        if (IsAdmin)
        {
            db.SeriesRequests.Remove(request);
            await db.SaveChangesAsync(ct);
        }
        else
        {
            await SeriesRequestPeople.LeaveAsync(db, request, currentUser.UserId, ct);
        }

        await transaction.CommitAsync(ct);
        await TellPeopleAsync(id, people);
        return NoContent();
    }

    /// <summary>
    /// Queues every chapter of <paramref name="seriesId"/> in range that has no file yet.
    /// <para>
    /// The range is filtered in memory rather than in SQL: <c>Chapter.Number</c> is a nullable
    /// decimal stored as REAL, and a one-shot's null number is not comparable — it belongs to an
    /// unbounded request ("everything") and to nothing else, which no <c>WHERE</c> clause says
    /// cleanly. A series' chapter list is small enough that this costs nothing.
    /// </para>
    /// </summary>
    /// <param name="requesterId">
    /// Whose request this is, recorded on every queue row. Deliberately not the approving admin: the
    /// download is on the requester's behalf, and they are who the outcome should reach.
    /// </param>
    private async Task<int> QueueRangeAsync(
        int seriesId, string title, decimal? start, decimal? end, int requesterId, ApprovalClaim claim,
        CancellationToken ct)
    {
        var candidates = await db.Chapters
            .IgnoreQueryFilters()
            .Where(c => c.SeriesId == seriesId && c.ChapterFileId == null)
            .Select(c => new { c.Id, c.Number })
            .ToListAsync(ct);

        var wanted = candidates
            .Where(c => InRange(c.Number, start, end))
            .Select(c => c.Id)
            .ToList();

        var queuedItemIds = new List<int>();
        foreach (var chapterId in wanted)
        {
            if (!await HoldAsync(claim, ct))
            {
                break;
            }

            try
            {
                if (await downloadQueue.EnqueueChapterAsync(
                        chapterId, ct, DownloadOrigin.RequestApproval, requesterId) is { } item)
                {
                    queuedItemIds.Add(item.Id);
                }
            }
            catch (InvalidOperationException ex)
            {
                // A cooldown or a source that can't serve this series. Everything queued so far
                // stands, and the count the admin sees is the honest one.
                logger.LogWarning(ex, "Stopped queueing request chapters for series {SeriesId}", seriesId);
                break;
            }
        }

        await downloadBatches.QueuedAsync(seriesId, title, queuedItemIds, DownloadOrigin.RequestApproval);
        return queuedItemIds.Count;
    }

    private static bool InRange(decimal? number, decimal? start, decimal? end)
    {
        if (start is null && end is null)
        {
            return true;
        }

        // Unnumbered (one-shots, unparsed specials): there is no number to compare, so a bounded
        // request cannot be asking for it.
        if (number is not decimal n)
        {
            return false;
        }

        return (start is null || n >= start) && (end is null || n <= end);
    }

    private async Task<IActionResult> ResolveAsAlreadyPresentAsync(SeriesRequest request, ApprovalClaim claim, CancellationToken ct)
    {
        // Rendered now, in the requester's own language, rather than carrying a key: ResolutionNote
        // is also where an admin's free-text rejection note lives, and the requests page and the
        // inbox notification both show it verbatim (see NotifyResolved). A stored key would have
        // nowhere to fall back to for that free-text case.
        var note = localizer.GetFor(
            await locales.ResolveAsync(request.UserId, ct), "error.requests.alreadyInLibrary");
        if (!await CompleteAsync(request, claim, queued: 0, note, ct))
        {
            return await ResolveClaimConflictAsync(request.Id, ct);
        }

        await NotifyResolvedAsync(request, approved: true, queued: 0, ct);

        return Ok((await ToDtosAsync([request], ct))[0]);
    }

    /// <summary>Call after everything that changes what the people on a request see of it.</summary>
    private Task TellPeopleAsync(int requestId, IReadOnlyList<int>? people = null) =>
        events is null ? Task.CompletedTask : SeriesRequestPeople.TellAsync(db, events, requestId, logger, people);

    /// <summary>
    /// Tells everybody on the request what happened to it. Always them, never the admin who
    /// acted: an admin resolving their own request would otherwise get told about it by themselves.
    /// The resolution note is carried through verbatim, because on a rejection it <em>is</em> the
    /// answer — the request page shows the same text.
    /// </summary>
    private async Task NotifyResolvedAsync(SeriesRequest request, bool approved, int queued, CancellationToken ct)
    {
        // Three sentences rather than one built by concatenation: "approved and queued", "approved,
        // already here" and "declined" are different statements, and a language that reorders them
        // cannot do so if they arrive as fragments. The resolution note rides along as `note`, which
        // the renderer appends verbatim: it is the admin's own words and is not ours to translate.
        var key = approved
            ? queued > 0 ? "inbox.request.approvedQueued" : "inbox.request.approvedInLibrary"
            : "inbox.request.declined";

        InboxMessage Message(string sentence, bool toSeries, int? count) => new(
            Key: sentence,
            Params: InboxMessage.Args(new
            {
                title = request.Title,
                queued = count,
                note = request.ResolutionNote is { Length: > 0 } n ? n : null,
            }),
            Level: approved ? NotificationLevel.Info : NotificationLevel.Warning,
            SeriesId: toSeries ? request.SeriesId : null,
            Url: toSeries ? $"/series/{request.SeriesId}" : PageOf(request.Id));

        // Somebody on the request may not have the folder the series went to. They get the answer, and
        // nothing about a series that is closed to them.
        var people = approved && request.SeriesId is not null
            ? await db.SeriesRequestPeople.IgnoreQueryFilters()
                .Where(p => p.RequestId == request.Id)
                .Join(db.Users, p => p.UserId, u => u.Id, (_, u) => u)
                .Select(u => new
                {
                    u.Id,
                    Opens = u.AllRootFolders || db.UserRootFolders.Any(g => g.UserId == u.Id &&
                        db.Series.IgnoreQueryFilters().Any(s => s.Id == request.SeriesId && s.RootFolderId == g.RootFolderId)),
                })
                .ToListAsync(ct)
            : [];
        if (people.All(p => p.Opens))
        {
            inbox.Raise(
                approved ? InboxEventType.RequestApproved : InboxEventType.RequestRejected,
                Message(key, approved && request.SeriesId is not null, queued),
                InboxAudience.Request(request.Id));
        }
        else
        {
            foreach (var person in people)
            {
                inbox.Raise(
                    InboxEventType.RequestApproved,
                    person.Opens ? Message(key, true, queued) : Message("inbox.request.approvedInLibrary", false, null),
                    InboxAudience.User(person.Id));
            }
        }

        await TellPeopleAsync(request.Id);

        // Outbound goes to the admins' channel rather than the requester, so it names who asked.
        // The resolution is already saved, so a failure here must not turn it into an error response.
        try
        {
            var requester = await db.Users.Where(u => u.Id == request.UserId)
                .Select(u => u.DisplayName ?? u.UserName).FirstOrDefaultAsync(ct);
            var locale = await locales.DefaultAsync(ct);
            notifications.Dispatch(NotificationEventType.RequestResolved, new NotificationMessage(
                NotificationEventType.RequestResolved,
                Title: localizer.GetFor(locale, "notify.request.resolved.title"),
                Body: localizer.GetFor(locale, "notify.request.resolved.body", new
                {
                    outcome = approved ? "approved" : "rejected",
                    user = requester ?? string.Empty,
                    series = request.Title,
                }),
                Level: approved ? NotificationLevel.Info : NotificationLevel.Warning,
                SeriesTitle: request.Title,
                SeriesId: request.SeriesId,
                Url: request.SeriesId is { } seriesId ? $"/series/{seriesId}" : "/requests"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not send the resolved notification for request {Id}", request.Id);
        }
    }

    /// <summary>The catalogue key for an edited chapter range, which <c>InboxRenderer</c> words at read time.</summary>
    private static string RangeKey(decimal? start, decimal? end) => (start, end) switch
    {
        (null, null) => "inbox.request.range.all",
        (not null, null) => "inbox.request.range.from",
        (null, not null) => "inbox.request.range.upTo",
        _ => "inbox.request.range.between",
    };

    private static string ChapterLabel(decimal? number) =>
        number?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;

    private const int SynopsisLength = 400;

    /// <summary>
    /// Fills in the names, the people, the catalogue's facts and the chapters. Every lookup is one query
    /// for the whole page, so five hundred requests cost as many queries as one.
    /// </summary>
    private async Task<List<SeriesRequestDto>> ToDtosAsync(IReadOnlyList<SeriesRequest> rows, CancellationToken ct)
    {
        var requestIds = rows.Select(r => r.Id).ToList();
        // Unfiltered for the count of others. Whose names and notes leave the server is decided below.
        var people = (await db.SeriesRequestPeople.IgnoreQueryFilters().AsNoTracking()
                .Where(p => requestIds.Contains(p.RequestId))
                .OrderBy(p => p.Created).ThenBy(p => p.UserId)
                .ToListAsync(ct))
            .ToLookup(p => p.RequestId);
        var admin = IsAdmin;
        var shown = rows.ToDictionary(
            r => r.Id,
            r => people[r.Id].Where(p => admin || p.UserId == currentUser.UserId).ToList());

        var ids = rows
            .SelectMany(r => new int?[] { r.ResolvedByUserId, r.EditedByUserId, admin ? r.UserId : null })
            .OfType<int>()
            .Concat(shown.Values.SelectMany(p => p.Select(x => x.UserId)))
            .Distinct()
            .ToList();

        var loginNamesVisible = await UserNameVisibility.LoginNamesVisibleAsync(appSettings, ct);
        var names = (await db.Users
                .Where(u => ids.Contains(u.Id))
                .Select(u => new { u.Id, u.DisplayName, u.UserName })
                .ToListAsync(ct))
            .ToDictionary(
                u => u.Id,
                u => UserNameVisibility.For(currentUser, u.Id, u.DisplayName, u.UserName, loginNamesVisible));
        string NameOf(int userId) => names.GetValueOrDefault(userId) ?? localizer.Get("error.requests.unknownUser");

        // Through the filter: how much of a series is here is not for somebody who cannot open it.
        var seriesIds = rows.Select(r => r.SeriesId).OfType<int>().Distinct().ToList();
        var catalogueIds = await db.Series.AsNoTracking()
            .Where(s => seriesIds.Contains(s.Id))
            .Select(s => new { s.Id, s.MangaBakaId, s.CoverPath, s.LastMetadataRefresh })
            .ToDictionaryAsync(s => s.Id, ct);
        var chapters = await ChaptersAsync(requestIds, [.. catalogueIds.Keys], ct);

        long? CatalogueId(SeriesRequest r) =>
            long.TryParse(r.MetadataProviderId, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                ? id
                : r.SeriesId is int seriesId ? catalogueIds.GetValueOrDefault(seriesId)?.MangaBakaId : null;
        var facts = await FactsAsync([.. rows.Select(CatalogueId).OfType<long>().Distinct()], ct);

        return [.. rows.Select(r =>
        {
            var on = shown[r.Id];
            var own = on.FirstOrDefault(p => p.UserId == currentUser.UserId);
            var fact = CatalogueId(r) is long id ? facts.GetValueOrDefault(id) : null;
            var here = r.SeriesId is int seriesId && catalogueIds.ContainsKey(seriesId);
            var counts = chapters.GetValueOrDefault(r.Id);
            var closed = !admin && !here && r.SeriesId is not null;
            var answered = r.Status is SeriesRequestStatus.Approved or SeriesRequestStatus.Rejected;
            return new SeriesRequestDto(
                r.Id,
                r.Kind.ToString(),
                r.Status.ToString(),
                // A member reads the request as theirs, whoever asked first.
                admin ? r.UserId : currentUser.UserId,
                NameOf(admin ? r.UserId : currentUser.UserId),
                r.MetadataProviderId,
                closed ? null : r.SeriesId,
                r.Title,
                // A request for chapters has no cover of its own.
                r.CoverUrl ?? (r.SeriesId is int inLibrary && catalogueIds.TryGetValue(inLibrary, out var series)
                    ? SeriesDto.CoverUrlFor(inLibrary, series.CoverPath, series.LastMetadataRefresh)
                    : null),
                r.Year,
                r.ChapterStart,
                r.ChapterEnd,
                admin ? r.Note : own?.Note,
                admin ? r.Created : own?.Created ?? r.Created,
                answered ? r.ResolvedAt : null,
                // On an open request this is who kept it for later, which stays with the admins.
                r.ResolvedByUserId is int by && (admin || answered) ? names.GetValueOrDefault(by) : null,
                r.ResolutionNote,
                closed ? null : r.QueuedCount,
                r.EditedAt,
                r.EditedByUserId is int editor ? names.GetValueOrDefault(editor) : null,
                // Only meaningful once edited: null is a legitimate bound, so the flag is EditedAt.
                r.EditedAt is null ? null : r.OriginalChapterStart,
                r.EditedAt is null ? null : r.OriginalChapterEnd,
                r.ReturnsAt,
                fact?.Type,
                admin || ContentRating.Permits(fact?.ContentRating, currentUser.MaxContentRating)
                    ? PlainSynopsis.Of(fact?.Description, SynopsisLength)
                    : null,
                fact?.Status.ToString(),
                fact?.TotalChapters,
                fact?.ContentRating,
                here ? counts?.Have ?? 0 : null,
                here ? counts?.Wanted ?? 0 : null,
                here ? counts?.Waiting ?? 0 : null,
                here ? counts?.FirstChapterId : null,
                [.. on.Select(p => new RequestPersonDto(p.UserId, NameOf(p.UserId), p.Note, p.Created))],
                people[r.Id].Count(p => p.UserId != currentUser.UserId),
                own is not null) { Hidden = closed };
        })];
    }

    /// <summary>
    /// What the track on a member's page needs on top: the number of the first chapter, and how many of
    /// the missing ones came out after the answer. Somebody who joined after an admin had changed the
    /// range asked for the range as it was then, so the earlier one, somebody else's, is taken out.
    /// </summary>
    private async Task<List<SeriesRequestDto>> WithTrackAsync(List<SeriesRequestDto> requests, CancellationToken ct)
    {
        var firstIds = requests.Select(r => r.FirstChapterId).OfType<int>().Distinct().ToList();
        var numbers = firstIds.Count == 0
            ? []
            : await db.Chapters.AsNoTracking()
                .Where(c => firstIds.Contains(c.Id))
                .Select(c => new { c.Id, c.Number })
                .ToDictionaryAsync(c => c.Id, c => c.Number, ct);

        // Counted only for requests whose series passed the caller's filter: the others have no counts.
        var unfinished = requests
            .Where(r => r.Status == nameof(SeriesRequestStatus.Approved) && r.Have < r.Wanted)
            .Select(r => r.Id)
            .ToList();
        var newer = unfinished.Count == 0
            ? []
            : await (
                    from r in db.SeriesRequests.IgnoreQueryFilters()
                    join c in db.Chapters on r.SeriesId equals c.SeriesId
                    where unfinished.Contains(r.Id) && c.ReleaseDate > r.ResolvedAt &&
                          c.ChapterFileId == null &&
                          ((c.Wanted && c.FileRemovedAt == null) ||
                           db.DownloadQueue.Any(q => q.ActiveChapterId == c.Id)) &&
                          ((r.ChapterStart == null && r.ChapterEnd == null) ||
                           (c.Number != null &&
                            (r.ChapterStart == null || c.Number >= r.ChapterStart) &&
                            (r.ChapterEnd == null || c.Number <= r.ChapterEnd)))
                    group c by r.Id
                    into g
                    select new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Key, g => g.Count, ct);

        return [.. requests.Select(r =>
        {
            var told = r with
            {
                FirstChapterNumber = r.FirstChapterId is int first ? numbers.GetValueOrDefault(first) : null,
                Newer = newer.GetValueOrDefault(r.Id),
            };
            return !IsAdmin && r.Created > r.EditedAt
                ? told with { EditedAt = null, EditedBy = null, OriginalChapterStart = null, OriginalChapterEnd = null }
                : told;
        })];
    }

    private sealed record RequestChapters(int RequestId, int Have, int Wanted, int Waiting, int? FirstChapterId);

    /// <summary>
    /// The chapters in each request's range, on the rule of <see cref="InRange"/>, for the series given.
    /// Those have passed the caller's filter already, which one query over several tables cannot keep on
    /// for the series alone.
    /// </summary>
    private async Task<Dictionary<int, RequestChapters>> ChaptersAsync(
        IReadOnlyList<int> requestIds, IReadOnlyList<int> seriesIds, CancellationToken ct)
    {
        var inRange =
            from r in db.SeriesRequests.IgnoreQueryFilters()
            join c in db.Chapters on r.SeriesId equals c.SeriesId
            where requestIds.Contains(r.Id) && seriesIds.Contains(c.SeriesId) &&
                  ((r.ChapterStart == null && r.ChapterEnd == null) ||
                   (c.Number != null &&
                    (r.ChapterStart == null || c.Number >= r.ChapterStart) &&
                    (r.ChapterEnd == null || c.Number <= r.ChapterEnd)))
            select new { RequestId = r.Id, Chapter = c };

        return await inRange
            .GroupBy(x => x.RequestId)
            .Select(g => new RequestChapters(
                g.Key,
                g.Count(x => x.Chapter.ChapterFileId != null),
                // A chapter nobody wants, or one whose file was deleted on purpose, only comes when it was
                // queued by hand or by a yes.
                g.Count(x => x.Chapter.ChapterFileId != null || (x.Chapter.Wanted && x.Chapter.FileRemovedAt == null) ||
                             db.DownloadQueue.Any(q => q.ActiveChapterId == x.Chapter.Id)),
                g.Count(x => x.Chapter.ChapterFileId == null &&
                             db.DownloadQueue.Any(q => q.ActiveChapterId == x.Chapter.Id)),
                inRange
                    .Where(x => x.RequestId == g.Key && x.Chapter.ChapterFileId != null)
                    .OrderBy(x => x.Chapter.Number == null)
                    .ThenBy(x => (double?)x.Chapter.Number)
                    .ThenBy(x => x.Chapter.Volume)
                    .ThenBy(x => x.Chapter.Id)
                    .Select(x => (int?)x.Chapter.Id)
                    .FirstOrDefault()))
            .ToDictionaryAsync(x => x.RequestId, ct);
    }

    /// <summary>The page works without the catalogue, so one that cannot be read costs only these facts.</summary>
    private async Task<IReadOnlyDictionary<long, CatalogueFacts>> FactsAsync(
        IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        try
        {
            return catalogue is null ? new Dictionary<long, CatalogueFacts>() : await catalogue.GetFactsAsync(ids, ct);
        }
        catch (SqliteException ex)
        {
            logger.LogWarning(ex, "Could not read the local catalogue for the request list");
            return new Dictionary<long, CatalogueFacts>();
        }
    }

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>A range whose ends are both blank is "everything", not a zero-width window.</summary>
    private static (decimal?, decimal?) NormalizeRange(decimal? start, decimal? end) =>
        (start is null or < 0 ? null : start, end is null or < 0 ? null : end);
}
