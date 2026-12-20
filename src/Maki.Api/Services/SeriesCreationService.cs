namespace Maki.Api.Services;

public enum SeriesCreationError { RootFolderNotFound, MetadataNotFound, AlreadyInLibrary, ArchivedInLibrary, OperationResultGone, MutationIdReused }
public record SeriesCreationResult(Series? Series, SeriesCreationError? Error, List<string> Warnings,
    bool Replayed = false, int? ExistingSeriesId = null, string? ExistingSeriesTitle = null) {
    public static SeriesCreationResult Failed(SeriesCreationError error) => new(null, error, []);
    public static SeriesCreationResult AlreadyInLibrary(int seriesId, string title) =>
        new(null, SeriesCreationError.AlreadyInLibrary, [], ExistingSeriesId: seriesId, ExistingSeriesTitle: title);
    public static SeriesCreationResult ArchivedInLibrary(int seriesId, string title) =>
        new(null, SeriesCreationError.ArchivedInLibrary, [], ExistingSeriesId: seriesId, ExistingSeriesTitle: title);
    public static Guid MutationIdFor(SeriesRequest request) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"series-request:{request.Id}")).AsSpan(0, 16));
}

public class SeriesCreationService(MakiDbContext db, IEnumerable<IMetadataProvider> metadataProviders,
    CoverService coverService, SourceMatchService sourceMatchService, ChapterSyncService chapterSyncService,
    SourceMatchQueue sourceMatchQueue, StatsEventService stats, SeriesIdentityService identity,
    IAppSettings appSettings, NamingService naming, NotificationService notifications, IUserLocaleResolver locales,
    IMessageCatalog catalog, ILocalizer localizer, ILogger<SeriesCreationService> logger,
    AutoTagRuleService? autoTags = null, RootFolderRoutingService? routing = null) {
    public async Task<SeriesCreationResult> CreateAsync(
        string metadataProviderId, int? rootFolderId, bool monitored, string? monitorNewItems, CancellationToken ct,
        bool deferSourceMatching = false, SourceMatchLane matchLane = SourceMatchLane.Interactive, string? incognito = null,
        int? attributedUserId = null, string? addedFrom = null, Guid? clientMutationId = null,
        SeriesRequest? originatingRequest = null, int? upgradeProfileId = null,
        IReadOnlyCollection<int>? usableRootFolderIds = null) {

        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{metadataProviderId}|{rootFolderId}|{monitored}|{monitorNewItems}|{incognito}|{addedFrom}" + (upgradeProfileId is { } profileId ? $"|{profileId}" : ""))));

        async Task<SeriesCreationResult?> ReplayAsync() {
            if (clientMutationId is not { } priorId || attributedUserId is not > 0) return null;
            var prior = await db.RecommendationMutationReceipts.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.UserId == attributedUserId && x.ClientMutationId == priorId, ct);
            if (prior is null) return null;
            if (prior.Operation != "add" || prior.PayloadHash != payloadHash)
                return SeriesCreationResult.Failed(SeriesCreationError.MutationIdReused);
            if (int.TryParse(prior.ResultJson, out var priorSeriesId)) {

                var priorSeries = await db.Series.FirstOrDefaultAsync(x => x.Id == priorSeriesId, ct);
                if (priorSeries is { ArchivedAt: not null })
                    return SeriesCreationResult.ArchivedInLibrary(priorSeries.Id, priorSeries.Title);
                if (priorSeries is not null) return new SeriesCreationResult(priorSeries, null, [], Replayed: true);
            }
            return SeriesCreationResult.Failed(SeriesCreationError.OperationResultGone);
        }
        if (await ReplayAsync() is { } replay) return replay;
        RootFolder? rootFolder = null;
        if (rootFolderId is int chosenFolderId) {
            rootFolder = await db.RootFolders.FindAsync([chosenFolderId], ct);
            if (rootFolder is null) return SeriesCreationResult.Failed(SeriesCreationError.RootFolderNotFound);
        }
        var provider = metadataProviders.First();
        var metadata = await provider.GetAsync(metadataProviderId, ct);
        if (metadata is null) return SeriesCreationResult.Failed(SeriesCreationError.MetadataNotFound);

        using var providerLock = metadata.MangaBakaId is int lockId ? await SeriesLocks.ProviderIdAsync(lockId, ct) : null;
        if (providerLock is not null && await ReplayAsync() is { } lockedReplay) return lockedReplay;
        if (metadata.MangaBakaId is int existingId) {

            var existing = await db.Series.IgnoreQueryFilters().Where(s => s.MangaBakaId == existingId)
                .Select(s => new { s.Id, s.Title, Archived = s.ArchivedAt != null })
                .FirstOrDefaultAsync(ct);
            if (existing is not null)
                return existing.Archived
                    ? SeriesCreationResult.ArchivedInLibrary(existing.Id, existing.Title)
                    : SeriesCreationResult.AlreadyInLibrary(existing.Id, existing.Title);
        }
        var series = SeriesMetadataMapper.NewFromMetadata(metadata);

        series.MonitorNewItems = !monitored
            ? NewChapterMonitorMode.None
            : Enum.TryParse<NewChapterMonitorMode>(monitorNewItems, true, out var mode) && Enum.IsDefined(mode)
                ? await DefaultedMonitorMode(mode, ct)
                : await MonitorDefaults.ForNewSeriesAsync(appSettings, ct);

        series.Incognito = Enum.TryParse<IncognitoMode>(incognito, true, out var explicitMode) && Enum.IsDefined(explicitMode)
            ? explicitMode
            : await IncognitoRatingRules.ResolveAsync(appSettings, series.ContentRating, ct);
        rootFolder ??= await RoutedRootFolderAsync(series, addedFrom, attributedUserId, usableRootFolderIds, ct);
        if (rootFolder is null) return SeriesCreationResult.Failed(SeriesCreationError.RootFolderNotFound);
        series.RootFolderId = rootFolder.Id;
        series.UpgradeProfileId = upgradeProfileId;

        using var folderNameLock = await SeriesLocks.FolderNamesAsync(ct);
        var otherFolders = await SeriesFoldersInRootAsync(db, rootFolder.Id, null, ct);
        series.FolderName = FreeFolderName(
            await naming.BuildSeriesFolderNameAsync(series, ct), series.MangaBakaId,
            name => !otherFolders.Contains(name) && !HoldsComics(rootFolder.Path, name));
        series.SourceMatchPending = deferSourceMatching;
        await using var creationTransaction = clientMutationId is not null && attributedUserId is > 0 ? await db.Database.BeginTransactionAsync(ct) : null;
        int? bumpSignalFor = null;
        db.Series.Add(series);
        if (originatingRequest is not null) {
            originatingRequest.Series = series;
            originatingRequest.Title = series.Title;
        }
        if (attributedUserId is > 0 && series.Incognito != IncognitoMode.Full && series.MangaBakaId is not null) {
            var now = UtcNow;
            db.UserSeriesStates.Add(
        new UserSeriesState {
                UserId = attributedUserId.Value, Series = series, AddedToLibraryAtUtc = now,
                AddedFrom = addedFrom is "recommendation" or "request" or ImportListService.AddedFrom or MihonImportService.AddedFrom ? addedFrom : "library",
                UpdatedAt = now});
            bumpSignalFor = attributedUserId.Value;
        }

        if (attributedUserId is > 0 && series.MangaBakaId is int shortlisted) {
            var entry = await db.ShortlistEntries.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.UserId == attributedUserId && x.MangaBakaId == shortlisted, ct);
            if (entry is not null) db.ShortlistEntries.Remove(entry);
        }
        await db.SaveChangesAsync(ct);

        if (bumpSignalFor is { } provenanceOwner)
            await RecommendationFeedbackService.BumpAsync( db, provenanceOwner, feedback: false, signal: true, ct);
        if (creationTransaction is not null && clientMutationId is { } mutationId) {
            db.RecommendationMutationReceipts.Add(
        new RecommendationMutationReceipt {
                UserId = attributedUserId!.Value, ClientMutationId = mutationId, Operation = "add",
                ProviderId = series.MangaBakaId ?? 0, PayloadHash = payloadHash, ResultJson = series.Id.ToString(),
                ExpiresAtUtc = UtcNow.AddDays(90)});
            await db.SaveChangesAsync(ct);
            await creationTransaction.CommitAsync(ct);
        }
        folderNameLock.Dispose();
        providerLock?.Dispose();

        if (autoTags is not null)
            await autoTags.ApplyOnAddAsync(series, AutoTagAddedVia.FromAddedFrom(addedFrom), attributedUserId, ct);
        await NotifyAddedAsync(series, originatingRequest, ct);

        List<string> warnings = [];
        try {

            await identity.AdoptOrphansAsync(series, ct);
            await stats.RecordAsync(StatsEventType.SeriesAdded, series.Id, series.Title, ct: ct);
        } catch (Exception ex) {
            logger.LogWarning(ex, "Post-creation history setup failed for {Title}", series.Title);
            warnings.Add(localizer.Get("error.seriesCreation.historyFailed"));
        }
        var seriesFolder = Path.Combine(rootFolder.Path, series.FolderName);
        try { Directory.CreateDirectory(seriesFolder); } catch (Exception ex) {
            logger.LogWarning(ex, "Could not create series folder for {Title}", series.Title);
            warnings.Add(localizer.Get("error.seriesCreation.folderFailed"));
        }
        if (metadata.CoverUrl != null)
            try {
                var coverPath = await coverService.DownloadCoverAsync(series.Id, metadata.CoverUrl, ct);
                if (coverPath != null) {
                    series.CoverPath = coverPath;
                    await db.SaveChangesAsync(ct);
                    await coverService.WriteLibraryCoverAsync(series.Id, seriesFolder, ct);
                }
            } catch (Exception ex) {
                logger.LogWarning(ex, "Cover setup failed for {Title}", series.Title);
                warnings.Add(localizer.Get("error.seriesCreation.coverFailed"));
            }

        if (deferSourceMatching)
            try { sourceMatchQueue.Enqueue(series.Id, matchLane); } catch (Exception ex) {
                logger.LogWarning(ex, "Could not schedule source matching for {Title}", series.Title);
                warnings.Add(localizer.Get("error.seriesCreation.sourceMatchScheduleFailed"));
            } else
            try {
                var mapped = await sourceMatchService.AutoMatchAsync(series, ct);
                if (mapped.Count > 0) await chapterSyncService.SyncSeriesAsync(series.Id, ct);
                else
                    await SourceMatchWorkerHostedService.NotifyManualMatchNeededAsync(notifications, locales, catalog, series, logger, ct);
            } catch (Exception ex) {
                logger.LogWarning(ex, "Auto source matching failed for {Title}", series.Title);
                warnings.Add(localizer.Get("error.seriesCreation.sourceMatchFailed"));
            }
        return new SeriesCreationResult(series, null, warnings);
    }

    async Task<RootFolder?> RoutedRootFolderAsync(Series series, string? addedFrom, int? addedBy, IReadOnlyCollection<int>? usable, CancellationToken ct) {
        int? folderId = routing is not null
            ? (await routing.RouteAsync(RootFolderRoutingService.SubjectFor(series, addedFrom, addedBy), usable, ct))?.RootFolderId
            : (await db.RootFolders.AsNoTracking().OrderBy(f => f.Id).Select(f => f.Id).ToListAsync(ct))
                .Where(id => usable is null || usable.Contains(id)).Select(id => (int?)id).FirstOrDefault();
        return folderId is int id ? await db.RootFolders.FindAsync([id], ct) : null;
    }

    internal static async Task<HashSet<string>> SeriesFoldersInRootAsync(MakiDbContext db, int rootFolderId, int? exceptSeriesId, CancellationToken ct) =>
        (await db.Series.Where(s => s.RootFolderId == rootFolderId && s.Id != exceptSeriesId).Select(s => s.FolderName)
            .ToListAsync(ct))
        .ToHashSet(LibraryPaths.FolderComparer);
    internal static string FreeFolderName(string wanted, int? mangaBakaId, Func<string, bool> isFree) {
        if (isFree(wanted)) return wanted;
        if (mangaBakaId is { } id && isFree($"{wanted} [mb-{id}]")) return $"{wanted} [mb-{id}]";
        for (var n = 2; n < 100; n++)
            if (isFree($"{wanted} ({n})")) return $"{wanted} ({n})";
        return $"{wanted} ({Guid.NewGuid().ToString("N")[..8]})";
    }

    internal static bool HoldsComics(string rootPath, string folderName) {
        try {
            return LibraryPaths.ResolveNoLinks(rootPath, folderName) is not { } dir
                ? Directory.Exists(Path.Combine(rootPath, folderName))
                : Directory.Exists(dir) && LibraryPaths.EnumerateFilesNoLinks(dir).Any(ComicFile.IsComic);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    async Task NotifyAddedAsync(Series series, SeriesRequest? request, CancellationToken ct) {
        try {
            var requester = request is null
                ? null
                : await db.Users.Where(u => u.Id == request.UserId).Select(u => u.DisplayName ?? u.UserName).FirstOrDefaultAsync(ct);
            var locale = await locales.DefaultAsync(ct);
            notifications.Dispatch(
        NotificationEventType.SeriesAdded,
        new NotificationMessage(
                NotificationEventType.SeriesAdded, Title: catalog.GetFor(locale, "notify.series.added.title"),
                Body: catalog.GetFor(locale, "notify.series.added.body", new { series = series.Title, hasRequester = requester is null ? "no" : "yes", user = requester ?? "" }),
                SeriesTitle: series.Title, SeriesId: series.Id, Url: $"/series/{series.Id}"));
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.LogWarning(ex, "Could not send the series added notification for {Title}", series.Title);
        }
    }

    async Task<NewChapterMonitorMode> DefaultedMonitorMode(NewChapterMonitorMode requested, CancellationToken ct) =>
        requested == NewChapterMonitorMode.All &&
        await appSettings.GetAsync(MonitoringUnmonitorSpecials, ct) == "true"
            ? NewChapterMonitorMode.MainOnly
            : requested;
}

public static class MonitorDefaults {
    public static readonly NewChapterMonitorMode[] Choosable =
        [NewChapterMonitorMode.All, NewChapterMonitorMode.MainOnly, NewChapterMonitorMode.Smart];
    public static NewChapterMonitorMode Parse(string? stored) =>
        Enum.TryParse<NewChapterMonitorMode>(stored, true, out var mode) && Choosable.Contains(mode)
            ? mode
            : NewChapterMonitorMode.All;
    public static async Task<NewChapterMonitorMode> ForNewSeriesAsync(IAppSettings settings, CancellationToken ct) {
        var mode = Parse(await settings.GetAsync(MonitoringDefaultMode, ct));
        return mode == NewChapterMonitorMode.All &&
               await settings.GetAsync(MonitoringUnmonitorSpecials, ct) == "true"
            ? NewChapterMonitorMode.MainOnly
            : mode;
    }
}
