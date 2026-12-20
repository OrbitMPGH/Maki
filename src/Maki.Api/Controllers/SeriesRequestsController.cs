namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/requests")]
public class SeriesRequestsController(
    ILocalizer localizer, IUserLocaleResolver locales, MakiDbContext db, SeriesCreationService seriesCreation,
    DownloadQueueService downloadQueue, DownloadBatchNotifier downloadBatches, InboxService inbox,
    NotificationService notifications, SeriesRequestSubmitter submitter, ICurrentUser currentUser,
    ILogger<SeriesRequestsController> logger, IAppSettings? appSettings = null) : MakiControllerBase(localizer) {
    bool IsAdmin => currentUser.Has(MakiPermission.Admin);
    [HttpGet]
    public async Task<IActionResult> List(string status = "all", CancellationToken ct = default) {

        var query = IsAdmin ? db.SeriesRequests.IgnoreQueryFilters() : db.SeriesRequests;
        query = status.ToLowerInvariant() switch {
            "pending" => query.Where(r => r.Status == SeriesRequestStatus.Pending || r.Status == SeriesRequestStatus.Processing),
            "resolved" => query.Where(r => r.Status != SeriesRequestStatus.Pending && r.Status != SeriesRequestStatus.Processing),
            _ => query,
        };
        var rows = await query.AsNoTracking()

            .OrderBy(r => r.Status == SeriesRequestStatus.Pending || r.Status == SeriesRequestStatus.Processing ? 0 : 1)
            .ThenByDescending(r => r.Created)
            .Take(500)
            .ToListAsync(ct);
        return Ok(await ToDtosAsync(rows, ct));
    }

    [AdminOnly, HttpGet("pendingcount")]
    public async Task<IActionResult> PendingCount(CancellationToken ct) {
        var count = await db.SeriesRequests.IgnoreQueryFilters().CountAsync(r => r.Status == SeriesRequestStatus.Pending, ct);
        return Ok(new { count });
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateSeriesRequestBody body, CancellationToken ct) {
        if (!Enum.TryParse<SeriesRequestKind>(body.Kind, true, out var kind) || !Enum.IsDefined(kind))
            return Fail("error.requests.unknownKind");
        var (start, end) = NormalizeRange(body.ChapterStart, body.ChapterEnd);
        if (start is not null && end is not null && end < start)
            return Fail("error.requests.chapterRangeInvalid");
        if (Trimmed(body.Note) is { Length: > SeriesRequest.NoteMaxLength })
            return Fail("error.requests.noteTooLong", new { max = SeriesRequest.NoteMaxLength });
        var request = new SeriesRequest {
            UserId = currentUser.UserId, Kind = kind, Status = SeriesRequestStatus.Pending, ChapterStart = start,
            ChapterEnd = end, Note = Trimmed(body.Note), Created = UtcNow};
        if (kind == SeriesRequestKind.NewSeries) {
            if (Blank(body.MetadataProviderId)) return Fail("error.requests.seriesRequired");
            if (await submitter.FillNewSeriesAsync(request, body.MetadataProviderId, ct, currentUser.MaxContentRating) is { } failed) {
                if (failed.Error == SeriesRequestSubmitError.SeriesAlreadyExists) {
                    const string key = "error.requests.seriesAlreadyExists";

                    int? visibleId = failed.ExistingSeriesId is int existingId && await db.Series.AnyAsync(s => s.Id == existingId, ct)
                        ? existingId
                        : null;
                    return Conflict(new { code = key, error = Localizer.Get(key), seriesId = visibleId });
                }
                if (failed.Error == SeriesRequestSubmitError.ContentRatingTooHigh)
                    return ForbiddenMsg("error.requests.contentRating");
                return Fail("error.requests.metadataNotFound");
            }
        } else {
            if (body.SeriesId is not int seriesId) return Fail("error.requests.seriesIdRequired");

            var series = await db.Series.Where(s => s.Id == seriesId).Select(s => new { s.Id, s.Title, s.Year }).FirstOrDefaultAsync(ct);
            if (series is null) return NotFound();
            request.SeriesId = series.Id;
            request.Title = series.Title;
            request.Year = series.Year;
        }
        var submitted = await submitter.SubmitAsync(request, currentUser.UserName, ct);
        if (submitted.Error == SeriesRequestSubmitError.AlreadyPending)
            return ConflictMsg("error.requests.alreadyPending");
        var dto = (await ToDtosAsync([request], ct))[0];
        return CreatedAtAction(nameof(List), new { id = request.Id }, dto);
    }

    [AdminOnly, HttpPut("{id:int}")]
    public async Task<IActionResult> Edit(int id, EditSeriesRequestBody body, CancellationToken ct) {
        var request = await db.SeriesRequests.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (request is null) return NotFound();
        if (request.Status != SeriesRequestStatus.Pending) {

            return await ResolveClaimConflictAsync(id, ct);
        }
        var (start, end) = NormalizeRange(body.ChapterStart, body.ChapterEnd);
        if (start is not null && end is not null && end < start)
            return Fail("error.requests.chapterRangeInvalid");
        if (start == request.ChapterStart && end == request.ChapterEnd) {

            return Ok((await ToDtosAsync([request], ct))[0]);
        }

        var editedAt = UtcNow;
        int affected;
        try {
            affected = await db.SeriesRequests.IgnoreQueryFilters().Where(r => r.Id == id && r.Status == SeriesRequestStatus.Pending)
                .ExecuteUpdateAsync(
        setters => setters.SetProperty(r => r.OriginalChapterStart, r => r.EditedAt == null ? r.ChapterStart : r.OriginalChapterStart).SetProperty(r => r.OriginalChapterEnd, r => r.EditedAt == null ? r.ChapterEnd : r.OriginalChapterEnd).SetProperty(r => r.ChapterStart, start).SetProperty(r => r.ChapterEnd, end).SetProperty(r => r.EditedAt, editedAt).SetProperty(r => r.EditedByUserId, currentUser.UserId),
        ct);
        } catch (Exception e) when (DbErrors.IsUniqueViolation(e)) {

            return ConflictMsg("error.requests.alreadyPending");
        }
        if (affected != 1) return await ResolveClaimConflictAsync(id, ct);
        var edited = await db.SeriesRequests.IgnoreQueryFilters().AsNoTracking().FirstAsync(r => r.Id == id, ct);
        logger.LogInformation("{User} edited request {Id} to chapters {Start}–{End}", currentUser.UserName, id, start, end);
        inbox.Raise(
            InboxEventType.RequestEdited,
            new InboxMessage(
            Key: "inbox.request.edited",
            Params: InboxMessage.Args(new { title = edited.Title, range = RangeKey(start, end), start = ChapterLabel(start), end = ChapterLabel(end) }),
            Url: "/requests"),
            InboxAudience.User(edited.UserId));
        return Ok((await ToDtosAsync([edited], ct))[0]);
    }

    [AdminOnly, HttpPost("{id:int}/approve")]
    public async Task<IActionResult> Approve(int id, ApproveSeriesRequestBody body, CancellationToken ct) {
        var request = await db.SeriesRequests.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (request is null) return NotFound();
        var claimedAt = UtcNow;
        var staleBefore = claimedAt.AddMinutes(-30);
        var claimed = await db.SeriesRequests.IgnoreQueryFilters()
            .Where(r => r.Id == id && (r.Status == SeriesRequestStatus.Pending ||
                r.Status == SeriesRequestStatus.Processing && r.ApprovalClaimedAtUtc < staleBefore))
            .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.Status, SeriesRequestStatus.Processing)
                .SetProperty(r => r.ApprovalClaimedAtUtc, claimedAt), ct);
        if (claimed != 1) {

            return await ResolveClaimConflictAsync(id, ct);
        }

        await db.Entry(request).ReloadAsync(ct);
        int queued;
        try {
            if (request.Kind == SeriesRequestKind.NewSeries && request.SeriesId is null) {

                var result = await seriesCreation.CreateAsync(
                    request.MetadataProviderId!, body.RootFolderId, monitored: true, body.MonitorNewItems, ct,
                    attributedUserId: request.UserId, addedFrom: "request", originatingRequest: request,
                    clientMutationId: SeriesCreationResult.MutationIdFor(request),
                    usableRootFolderIds: currentUser.AllRootFolders || currentUser.Has(MakiPermission.Admin) ? null : currentUser.RootFolderIds);
                if (result.Series is null) {

                    if (result.Error is SeriesCreationError.ArchivedInLibrary && result.ExistingSeriesId is int archivedId
                        && await db.Series.AnyAsync(s => s.Id == archivedId, ct)) {
                        await ReleaseClaimAsync(request);
                        return this.ArchivedExists(Localizer, archivedId);
                    }
                    if (result.Error is not (SeriesCreationError.AlreadyInLibrary or SeriesCreationError.ArchivedInLibrary)) {
                        await ReleaseClaimAsync(request);
                        return result.Error switch {
                            SeriesCreationError.RootFolderNotFound => Fail(body.RootFolderId is null ? "error.requests.rootFolderRequired" : "error.requests.rootFolderNotFound"),
                            SeriesCreationError.MetadataNotFound => Fail("error.requests.metadataNotFound"),

                            SeriesCreationError.OperationResultGone =>
                                ConflictMsg("error.requests.approvedSeriesDeleted"),
                            SeriesCreationError.MutationIdReused => ConflictMsg("error.requests.approvedElsewhere"),
                            _ => Fail("error.requests.metadataNotFound"),
                        };
                    }

                    if (result.ExistingSeriesId is int existingSeriesId) {
                        request.SeriesId = existingSeriesId;
                        request.Title = result.ExistingSeriesTitle ?? request.Title;
                    }
                    return await ResolveAsAlreadyPresentAsync(request, ct);
                }
                request.SeriesId = result.Series.Id;

                request.Title = result.Series.Title;
                if (result.Warnings.Count > 0)
                    logger.LogWarning(
                        "Approving request {Id} added {Title} with warnings: {Warnings}",
                        request.Id, result.Series.Title, string.Join(" ", result.Warnings));
            }
            if (request.SeriesId is not int seriesId) {

                await ReleaseClaimAsync(request);
                return ConflictMsg("error.requests.seriesGone");
            }

            if (await db.Series.IgnoreQueryFilters().AnyAsync(s => s.Id == seriesId && s.ArchivedAt != null, ct)) {
                await ReleaseClaimAsync(request);

                return await db.Series.AnyAsync(s => s.Id == seriesId, ct)
                    ? this.ArchivedExists(Localizer, seriesId)
                    : ConflictMsg("error.series.alreadyExists");
            }
            queued = await QueueRangeAsync(seriesId, request.Title, request.ChapterStart, request.ChapterEnd, request.UserId, ct);
            request.Status = SeriesRequestStatus.Approved;
            request.ApprovalClaimedAtUtc = null;
            request.QueuedCount = queued;
            request.ResolvedAt = UtcNow;
            request.ResolvedByUserId = currentUser.UserId;
            request.ResolutionNote = Trimmed(body.Note);
            await db.SaveChangesAsync(ct);
        } catch (Exception ex) {

            logger.LogWarning(ex, "Releasing the approval claim on request {Id} after a failure", request.Id);
            await ReleaseClaimAsync(request);
            throw;
        }
        await NotifyResolvedAsync(request, approved: true, queued, ct);
        return Ok((await ToDtosAsync([request], ct))[0]);
    }

    async Task<IActionResult> ResolveClaimConflictAsync(int id, CancellationToken ct) {
        var status = await db.SeriesRequests.IgnoreQueryFilters().AsNoTracking().Where(r => r.Id == id).Select(r => (SeriesRequestStatus?)r.Status)
            .FirstOrDefaultAsync(ct);
        return status is null or SeriesRequestStatus.Pending or SeriesRequestStatus.Processing
            ? ConflictMsg("error.requests.approvalInProgress")
            : ConflictMsg("error.requests.alreadyResolved");
    }

    async Task ReleaseClaimAsync(SeriesRequest request) {
        try {
            await db.SeriesRequests.IgnoreQueryFilters()
                .Where(r => r.Id == request.Id && r.Status == SeriesRequestStatus.Processing)
                .ExecuteUpdateAsync(
        setters => setters.SetProperty(r => r.Status, SeriesRequestStatus.Pending).SetProperty(r => r.ApprovalClaimedAtUtc, (DateTime?)null).SetProperty(r => r.SeriesId, request.SeriesId).SetProperty(r => r.Title, request.Title),
        CancellationToken.None);
        } catch (Exception ex) when (DbErrors.IsUniqueViolation(ex)) {
            logger.LogWarning(ex,
                "Request {Id} could not be released to Pending, a duplicate is already pending; rejecting it instead",
                request.Id);
            await ResolveAsDuplicateAsync(request);
        } catch (Exception ex) { logger.LogError(ex, "Could not release the approval claim on request {Id}", request.Id); }
    }

    async Task ResolveAsDuplicateAsync(SeriesRequest request) {
        try {
            var note = Localizer.GetFor(await locales.ResolveAsync(request.UserId, CancellationToken.None), "error.requests.alreadyPending");
            await db.SeriesRequests.IgnoreQueryFilters()
                .Where(r => r.Id == request.Id && r.Status == SeriesRequestStatus.Processing)
                .ExecuteUpdateAsync(
        setters => setters.SetProperty(r => r.Status, SeriesRequestStatus.Rejected).SetProperty(r => r.ApprovalClaimedAtUtc, (DateTime?)null).SetProperty(r => r.ResolvedAt, UtcNow).SetProperty(r => r.ResolutionNote, note),
        CancellationToken.None);
        } catch (Exception ex) {
            logger.LogError(ex, "Could not resolve request {Id} as a duplicate after a failed release", request.Id);
        }
    }

    [AdminOnly, HttpPost("{id:int}/reject")]
    public async Task<IActionResult> Reject(int id, RejectSeriesRequestBody body, CancellationToken ct) {
        var exists = await db.SeriesRequests.IgnoreQueryFilters().AsNoTracking().AnyAsync(r => r.Id == id, ct);
        if (!exists) return NotFound();

        var resolvedAt = UtcNow;
        var note = Trimmed(body.Note);
        var affected = await db.SeriesRequests.IgnoreQueryFilters().Where(r => r.Id == id && r.Status == SeriesRequestStatus.Pending)
            .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.Status, SeriesRequestStatus.Rejected).SetProperty(r => r.ResolvedAt, resolvedAt)
                .SetProperty(r => r.ResolvedByUserId, currentUser.UserId)
                .SetProperty(r => r.ResolutionNote, note), ct);
        if (affected != 1) return await ResolveClaimConflictAsync(id, ct);
        var request = await db.SeriesRequests.IgnoreQueryFilters().AsNoTracking().FirstAsync(r => r.Id == id, ct);
        await NotifyResolvedAsync(request, approved: false, queued: 0, ct);
        return Ok((await ToDtosAsync([request], ct))[0]);
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct) {
        var request = IsAdmin
            ? await db.SeriesRequests.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.Id == id, ct)
            : await db.SeriesRequests.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (request is null) return NotFound();
        if (request.Status == SeriesRequestStatus.Processing)
            return ConflictMsg("error.requests.approvalInProgress");
        if (!IsAdmin && request.Status != SeriesRequestStatus.Pending)
            return ConflictMsg("error.requests.alreadyResolved");
        db.SeriesRequests.Remove(request);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    async Task<int> QueueRangeAsync(int seriesId, string title, decimal? start, decimal? end, int requesterId, CancellationToken ct) {
        var candidates = await db.Chapters.IgnoreQueryFilters().Where(c => c.SeriesId == seriesId && c.ChapterFileId == null)
            .Select(c => new { c.Id, c.Number })
            .ToListAsync(ct);
        var wanted = candidates.Where(c => InRange(c.Number, start, end)).Select(c => c.Id).ToList();
        List<int> queuedItemIds = [];
        foreach (var chapterId in wanted)
            try {
                if (await downloadQueue.EnqueueChapterAsync(chapterId, ct, DownloadOrigin.RequestApproval, requesterId) is { } item)
                    queuedItemIds.Add(item.Id);
            } catch (InvalidOperationException ex) {

                logger.LogWarning(ex, "Stopped queueing request chapters for series {SeriesId}", seriesId);
                break;
            }
        await downloadBatches.QueuedAsync(seriesId, title, queuedItemIds, DownloadOrigin.RequestApproval);
        return queuedItemIds.Count;
    }

    static bool InRange(decimal? number, decimal? start, decimal? end) {
        if (start is null && end is null) return true;

        if (number is not decimal n) return false;
        return (start is null || n >= start) && (end is null || n <= end);
    }

    async Task<IActionResult> ResolveAsAlreadyPresentAsync(SeriesRequest request, CancellationToken ct) {
        request.Status = SeriesRequestStatus.Approved;
        request.ApprovalClaimedAtUtc = null;
        request.QueuedCount = 0;
        request.ResolvedAt = UtcNow;
        request.ResolvedByUserId = currentUser.UserId;

        request.ResolutionNote = Localizer.GetFor(await locales.ResolveAsync(request.UserId, ct), "error.requests.alreadyInLibrary");
        await db.SaveChangesAsync(ct);
        await NotifyResolvedAsync(request, approved: true, queued: 0, ct);
        return Ok((await ToDtosAsync([request], ct))[0]);
    }

    async Task NotifyResolvedAsync(SeriesRequest request, bool approved, int queued, CancellationToken ct) {

        var key = approved
            ? queued > 0 ? "inbox.request.approvedQueued" : "inbox.request.approvedInLibrary"
            : "inbox.request.declined";
        inbox.Raise(
        approved ? InboxEventType.RequestApproved : InboxEventType.RequestRejected,
        new InboxMessage(
            Key: key,
            Params: InboxMessage.Args(new { title = request.Title, queued, note = request.ResolutionNote is { Length: > 0 } n ? n : null, }),
            Level: approved ? NotificationLevel.Info : NotificationLevel.Warning, SeriesId: approved ? request.SeriesId : null,
            Url: approved && request.SeriesId is { } sid ? $"/series/{sid}" : "/requests"),
        InboxAudience.User(request.UserId));

        try {
            var requester = await db.Users.Where(u => u.Id == request.UserId).Select(u => u.DisplayName ?? u.UserName).FirstOrDefaultAsync(ct);
            var locale = await locales.DefaultAsync(ct);
            notifications.Dispatch(
        NotificationEventType.RequestResolved,
        new NotificationMessage(NotificationEventType.RequestResolved, Title: Localizer.GetFor(locale, "notify.request.resolved.title"), Body: Localizer.GetFor(
                locale, "notify.request.resolved.body",
                new { outcome = approved ? "approved" : "rejected", user = requester ?? "", series = request.Title }), Level: approved ? NotificationLevel.Info : NotificationLevel.Warning, SeriesTitle: request.Title, SeriesId: request.SeriesId, Url: request.SeriesId is { } seriesId ? $"/series/{seriesId}" : "/requests"));
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.LogWarning(ex, "Could not send the resolved notification for request {Id}", request.Id);
        }
    }

    static string RangeKey(decimal? start, decimal? end) => (start, end) switch {
        (null, null) => "inbox.request.range.all",
        (not null, null) => "inbox.request.range.from",
        (null, not null) => "inbox.request.range.upTo",
        _ => "inbox.request.range.between",
    };
    static string ChapterLabel(decimal? number) =>
        number?.ToString("0.###", Inv) ?? "";
    async Task<List<SeriesRequestDto>> ToDtosAsync(IReadOnlyList<SeriesRequest> rows, CancellationToken ct) {
        var ids = rows.SelectMany(r => new int?[] { r.UserId, r.ResolvedByUserId, r.EditedByUserId }).OfType<int>().Distinct()
            .ToList();
        var loginNamesVisible = await UserNameVisibility.LoginNamesVisibleAsync(appSettings, ct);
        var names = (await db.Users.Where(u => ids.Contains(u.Id)).Select(u => new { u.Id, u.DisplayName, u.UserName }).ToListAsync(ct))
            .ToDictionary(u => u.Id, u => UserNameVisibility.For(currentUser, u.Id, u.DisplayName, u.UserName, loginNamesVisible));
        return [.. rows.Select(
        r => SeriesRequestDto.FromEntity(
            r, names.GetValueOrDefault(r.UserId) ?? Localizer.Get("error.requests.unknownUser"),
            r.ResolvedByUserId is int by ? names.GetValueOrDefault(by) : null,
            r.EditedByUserId is int editor ? names.GetValueOrDefault(editor) : null))];
    }

    static string? Trimmed(string? value) => Blank(value) ? null : value.Trim();
    static (decimal?, decimal?) NormalizeRange(decimal? start, decimal? end) =>
        (start is null or < 0 ? null : start, end is null or < 0 ? null : end);
}
