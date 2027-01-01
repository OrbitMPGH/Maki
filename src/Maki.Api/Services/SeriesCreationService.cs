using Maki.Api.Localization;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Metadata;
using Maki.Core.Naming;
using Maki.Core.Notifications;
using Maki.Core.Paths;
using Maki.Core.Reading;
using Maki.Core.Tags;
using Maki.Data;
using Maki.Data.Identity;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Why adding a series failed, when it failed before the row was written. Once the row exists the
/// remaining steps degrade into <see cref="SeriesCreationResult.Warnings"/> instead — a series with
/// no folder on disk looks fine until a download lands, so it has to be said out loud, but it is not
/// worth throwing away a committed row over.
/// </summary>
public enum SeriesCreationError
{
    RootFolderNotFound,
    MetadataNotFound,
    AlreadyInLibrary,

    /// <summary>The series exists but is archived: restoring it is the way back, adding it again is not.</summary>
    ArchivedInLibrary,

    /// <summary>
    /// This mutation id belongs to an add that committed and whose series has since been removed.
    /// <para>
    /// Distinct from <see cref="AlreadyInLibrary"/> because it is not: replaying the id cannot hand
    /// back a row that no longer exists, and answering "already in library" sends the caller looking
    /// for a series nobody can find. Creating a fresh one instead is also wrong — the id is the only
    /// thing standing between a retried request and a second copy, and honouring it once the first
    /// result is gone means honouring it for a delete that raced the retry too. Adding the title
    /// again is a new decision, so it takes a new id.
    /// </para>
    /// </summary>
    OperationResultGone,

    /// <summary>This mutation id was already used for a different add.</summary>
    MutationIdReused,
}

/// <summary>What a repeated add answers again. Receipts written before it held the shortlist entry are the bare series id.</summary>
internal sealed record AddReceipt(int SeriesId, ShortlistEntryDto? ShortlistEntry)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string ToJson() => ShortlistEntry is null ? SeriesId.ToString(CultureInfo.InvariantCulture) : JsonSerializer.Serialize(this, Json);

    public static AddReceipt? Parse(string json)
    {
        if (int.TryParse(json, CultureInfo.InvariantCulture, out var id))
        {
            return new AddReceipt(id, null);
        }

        try
        {
            return JsonSerializer.Deserialize<AddReceipt>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public record SeriesCreationResult(Series? Series, SeriesCreationError? Error, List<string> Warnings,
    bool Replayed = false, int? ExistingSeriesId = null, string? ExistingSeriesTitle = null,
    ShortlistEntryDto? ShortlistEntry = null)
{
    public static SeriesCreationResult Failed(SeriesCreationError error) => new(null, error, []);

    /// <summary>
    /// The series already exists. Carries its id and title so a caller resolving a request against
    /// it (see <c>SeriesRequestsController.Approve</c>) can still link the request to the series
    /// instead of leaving it a dead end.
    /// </summary>
    public static SeriesCreationResult AlreadyInLibrary(int seriesId, string title) =>
        new(null, SeriesCreationError.AlreadyInLibrary, [], ExistingSeriesId: seriesId, ExistingSeriesTitle: title);

    public static SeriesCreationResult ArchivedInLibrary(int seriesId, string title) =>
        new(null, SeriesCreationError.ArchivedInLibrary, [], ExistingSeriesId: seriesId, ExistingSeriesTitle: title);

    /// <summary>
    /// The mutation id an approved request's add operates under.
    /// <para>
    /// Derived from the request rather than supplied by the approving client, because there is no
    /// client-side operation to derive one from: approval is one admin action and its retry is
    /// another admin pressing the same button. A stable id gives that path the same receipt and the
    /// same creation transaction an ordinary add gets, so a crash between committing the series and
    /// resolving the request cannot end with two series or two credited adds.
    /// </para>
    /// </summary>
    public static Guid MutationIdFor(SeriesRequest request) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"series-request:{request.Id}")).AsSpan(0, 16));
}

/// <summary>
/// Creates a library series from a metadata provider id: the row, its folder, its cover, its source
/// mappings and the first chapter sync.
/// <para>
/// Extracted from <c>SeriesController.Add</c> because approving a
/// <see cref="SeriesRequestKind.NewSeries"/> request has to do exactly the same thing. Two copies
/// would drift, and the half that drifted would be the one nobody with an admin account exercises.
/// </para>
/// </summary>
public class SeriesCreationService(
    MakiDbContext db,
    IEnumerable<IMetadataProvider> metadataProviders,
    CoverService coverService,
    SourceMatchService sourceMatchService,
    ChapterSyncService chapterSyncService,
    SourceMatchQueue sourceMatchQueue,
    StatsEventService stats,
    SeriesIdentityService identity,
    IAppSettings appSettings,
    NamingService naming,
    NotificationService notifications,
    IUserLocaleResolver locales,
    IMessageCatalog catalog,
    ILocalizer localizer,
    ILogger<SeriesCreationService> logger,
    AutoTagRuleService? autoTags = null,
    RootFolderRoutingService? routing = null)
{
    /// <param name="deferSourceMatching">
    /// Hand auto-matching to <see cref="SourceMatchWorkerHostedService"/> instead of awaiting it.
    /// Searching every source plus the first chapter sync is tens of seconds, which is the whole
    /// cost of the Add button, so the interactive path defers and the series page renders the wait.
    /// Callers that need the chapter list to exist by the time this returns — approving a series
    /// request queues a chapter range straight afterwards — must leave it false.
    /// </param>
    /// <param name="matchLane">
    /// Which lane a deferred match waits in. Bulk callers (import lists) take the background lane
    /// so a series somebody adds by hand meanwhile is matched first.
    /// </param>
    /// <param name="incognito">
    /// An explicit <see cref="IncognitoMode"/> name from the caller, which always wins. Null means
    /// "decide from the content rating" — see <see cref="IncognitoRatingRules"/>, which is also what
    /// an API client that never heard of the field gets.
    /// </param>
    /// <param name="rootFolderId">
    /// The folder the caller chose, or null to let the root folder rules pick one from among
    /// <paramref name="usableRootFolderIds"/> (null meaning every folder).
    /// </param>
    public async Task<SeriesCreationResult> CreateAsync(
        string metadataProviderId,
        int? rootFolderId,
        bool monitored,
        string? monitorNewItems,
        CancellationToken ct,
        bool deferSourceMatching = false,
        SourceMatchLane matchLane = SourceMatchLane.Interactive,
        string? incognito = null,
        int? attributedUserId = null,
        string? addedFrom = null,
        Guid? clientMutationId = null,
        SeriesRequest? originatingRequest = null,
        int? upgradeProfileId = null,
        IReadOnlyCollection<int>? usableRootFolderIds = null)
    {
        // The profile joins the hash only when set, so a receipt written before the field existed still matches its retry.
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{metadataProviderId}|{rootFolderId}|{monitored}|{monitorNewItems}|{incognito}|{addedFrom}" +
            (upgradeProfileId is { } profileId ? $"|{profileId}" : ""))));
        // Checked again once the provider lock is held: a retry racing the first attempt finds no
        // receipt yet, waits on the lock, and by then the receipt is committed.
        async Task<SeriesCreationResult?> ReplayAsync()
        {
            if (clientMutationId is not { } priorId || attributedUserId is not > 0)
            {
                return null;
            }

            var prior = await db.RecommendationMutationReceipts.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.UserId == attributedUserId && x.ClientMutationId == priorId, ct);
            if (prior is null)
            {
                return null;
            }

            if (prior.Operation != "add" || prior.PayloadHash != payloadHash)
                return SeriesCreationResult.Failed(SeriesCreationError.MutationIdReused);
            if (AddReceipt.Parse(prior.ResultJson) is { SeriesId: var priorSeriesId } receipt)
            {
                // Scoped, not IgnoreQueryFilters. The receipt proves this caller made the add; it
                // does not prove they can still reach where it landed, and replaying a series
                // out of a root folder their access was since revoked would hand it back anyway.
                var priorSeries = await db.Series.FirstOrDefaultAsync(x => x.Id == priorSeriesId, ct);
                if (priorSeries is { ArchivedAt: not null })
                    return SeriesCreationResult.ArchivedInLibrary(priorSeries.Id, priorSeries.Title);
                if (priorSeries is not null) return new SeriesCreationResult(priorSeries, null, [], Replayed: true, ShortlistEntry: receipt.ShortlistEntry);
            }
            return SeriesCreationResult.Failed(SeriesCreationError.OperationResultGone);
        }

        if (await ReplayAsync() is { } replay)
        {
            return replay;
        }

        RootFolder? rootFolder = null;
        if (rootFolderId is int chosenFolderId)
        {
            rootFolder = await db.RootFolders.FindAsync([chosenFolderId], ct);
            if (rootFolder is null)
            {
                return SeriesCreationResult.Failed(SeriesCreationError.RootFolderNotFound);
            }
        }

        var provider = metadataProviders.First();
        var metadata = await provider.GetAsync(metadataProviderId, ct);
        if (metadata is null)
        {
            return SeriesCreationResult.Failed(SeriesCreationError.MetadataNotFound);
        }

        // Held from the check below through the insert: an import or an import list can be adding
        // the same work at this moment, and MangaBakaId has no unique index to stop the second copy.
        using var providerLock = metadata.MangaBakaId is int lockId
            ? await SeriesLocks.ProviderIdAsync(lockId, ct)
            : null;
        if (providerLock is not null && await ReplayAsync() is { } lockedReplay)
        {
            return lockedReplay;
        }

        if (metadata.MangaBakaId is int existingId)
        {
            // Unfiltered: a copy in a root folder the caller was not granted is still a copy.
            var existing = await db.Series
                .IgnoreQueryFilters()
                .Where(s => s.MangaBakaId == existingId)
                .Select(s => new { s.Id, s.Title, Archived = s.ArchivedAt != null })
                .FirstOrDefaultAsync(ct);
            if (existing is not null)
            {
                return existing.Archived
                    ? SeriesCreationResult.ArchivedInLibrary(existing.Id, existing.Title)
                    : SeriesCreationResult.AlreadyInLibrary(existing.Id, existing.Title);
            }
        }

        var series = SeriesMetadataMapper.NewFromMetadata(metadata);
        // Monitoring is only the mode now, so an unmonitored add is simply mode None —
        // there's no separate flag left for it to contradict.
        series.MonitorNewItems = !monitored
            ? NewChapterMonitorMode.None
            : Enum.TryParse<NewChapterMonitorMode>(monitorNewItems, true, out var mode) && Enum.IsDefined(mode)
                ? await DefaultedMonitorMode(mode, ct)
                : await MonitorDefaults.ForNewSeriesAsync(appSettings, ct);
        // An explicit choice from the add form wins, including an explicit "Off" over a rule that
        // would have hidden it. Only an absent value consults the per-rating rules.
        series.Incognito = Enum.TryParse<IncognitoMode>(incognito, true, out var explicitMode) && Enum.IsDefined(explicitMode)
            ? explicitMode
            : await IncognitoRatingRules.ResolveAsync(appSettings, series.ContentRating, ct);
        rootFolder ??= await RoutedRootFolderAsync(series, addedFrom, attributedUserId, usableRootFolderIds, ct);
        if (rootFolder is null)
        {
            return SeriesCreationResult.Failed(SeriesCreationError.RootFolderNotFound);
        }

        series.RootFolderId = rootFolder.Id;
        series.UpgradeProfileId = upgradeProfileId;
        // Two series in one folder rescan each other's files and delete them with their own, and a
        // folder that already holds comics belongs to whatever put them there. Held through the insert
        // so a parallel add or import of another work cannot pick the same free name.
        using var folderNameLock = await SeriesLocks.FolderNamesAsync(ct);
        var otherFolders = await SeriesFoldersInRootAsync(db, rootFolder.Id, null, ct);
        series.FolderName = FreeFolderName(
            await naming.BuildSeriesFolderNameAsync(series, ct), series.MangaBakaId,
            name => !otherFolders.Contains(name) && !HoldsComics(rootFolder.Path, name));
        series.SourceMatchPending = deferSourceMatching;

        await using var creationTransaction = clientMutationId is not null && attributedUserId is > 0
            ? await db.Database.BeginTransactionAsync(ct) : null;
        int? bumpSignalFor = null;
        db.Series.Add(series);
        if (originatingRequest is not null)
        {
            originatingRequest.Series = series;
            originatingRequest.Title = series.Title;
        }
        if (attributedUserId is > 0 && series.Incognito != IncognitoMode.Full && series.MangaBakaId is not null)
        {
            var now = DateTime.UtcNow;
            db.UserSeriesStates.Add(new UserSeriesState
            {
                UserId = attributedUserId.Value, Series = series,
                AddedToLibraryAtUtc = now,
                AddedFrom = addedFrom is "recommendation" or "request" or ImportListService.AddedFrom or MihonImportService.AddedFrom ? addedFrom : "library",
                UpdatedAt = now
            });
            bumpSignalFor = attributedUserId.Value;
        }
        // Outside the incognito guard, unfiltered (approval runs under the admin's scope) and tracked,
        // so a failed insert keeps the entry. A direct read: this holds the provider lock already.
        ShortlistEntryDto? shortlistEntry = null;
        if (attributedUserId is > 0 && series.MangaBakaId is int shortlisted)
        {
            var entry = await db.ShortlistEntries.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.UserId == attributedUserId && x.MangaBakaId == shortlisted, ct);
            if (entry is not null)
            {
                db.ShortlistEntries.Remove(entry);
                shortlistEntry = ShortlistEntryDto.From(entry);
            }
        }
        await db.SaveChangesAsync(ct);
        // After the save, so the provenance row the revision announces is already there. Inside the
        // creation transaction when there is one, so a retry cannot see one without the other.
        if (bumpSignalFor is { } provenanceOwner)
        {
            await RecommendationFeedbackService.BumpAsync(
                db, provenanceOwner, feedback: false, signal: true, ct);
        }
        if (creationTransaction is not null && clientMutationId is { } mutationId)
        {
            db.RecommendationMutationReceipts.Add(new RecommendationMutationReceipt
            {
                UserId = attributedUserId!.Value, ClientMutationId = mutationId, Operation = "add",
                ProviderId = series.MangaBakaId ?? 0, PayloadHash = payloadHash,
                ResultJson = new AddReceipt(series.Id, shortlistEntry).ToJson(), ExpiresAtUtc = DateTime.UtcNow.AddDays(90)
            });
            await db.SaveChangesAsync(ct);
            await creationTransaction.CommitAsync(ct);
        }

        folderNameLock.Dispose();
        providerLock?.Dispose();
        SeriesPageSharedCache.InvalidateUpgradeProfiles();

        // Before the announcement, so a tag-scoped notification connection hears about a series a
        // rule tagged.
        if (autoTags is not null)
        {
            await autoTags.ApplyOnAddAsync(series, AutoTagAddedVia.FromAddedFrom(addedFrom), attributedUserId, ct);
        }

        await NotifyAddedAsync(series, originatingRequest, ct);

        // The series row is already committed, so these steps can't fail the request — but they
        // can't be swallowed either. Collect what went wrong and hand it back with the result.
        var warnings = new List<string>();

        try
        {
            // Before the add event, so a series removed and put back reads as one continuous history.
            await identity.AdoptOrphansAsync(series, ct);
            await stats.RecordAsync(StatsEventType.SeriesAdded, series.Id, series.Title, ct: ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Post-creation history setup failed for {Title}", series.Title);
            warnings.Add(localizer.Get("error.seriesCreation.historyFailed"));
        }

        var seriesFolder = Path.Combine(rootFolder.Path, series.FolderName);
        try
        {
            if (!await RootFolders.IsOnlineAsync(db, rootFolder, ct))
            {
                throw new IOException($"{rootFolder.Path} is not available");
            }

            Directory.CreateDirectory(seriesFolder);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not create series folder for {Title}", series.Title);
            warnings.Add(localizer.Get("error.seriesCreation.folderFailed"));
        }

        if (metadata.CoverUrl != null)
        {
            try
            {
                var coverPath = await coverService.DownloadCoverAsync(series.Id, metadata.CoverUrl, ct);
                if (coverPath != null)
                {
                    series.CoverPath = coverPath;
                    await db.SaveChangesAsync(ct);
                    await coverService.WriteLibraryCoverAsync(series.Id, seriesFolder, ct);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Cover setup failed for {Title}", series.Title);
                warnings.Add(localizer.Get("error.seriesCreation.coverFailed"));
            }
        }

        // Link site sources by title match, then pull the initial chapter list. Enqueued rather
        // than awaited when the caller can live without the chapter list being there on return:
        // the flag is already committed on the row above, so the worker picks it up even if it
        // only starts running after a restart.
        if (deferSourceMatching)
        {
            try { sourceMatchQueue.Enqueue(series.Id, matchLane); }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not schedule source matching for {Title}", series.Title);
                warnings.Add(localizer.Get("error.seriesCreation.sourceMatchScheduleFailed"));
            }
        }
        else
        {
            try
            {
                var mapped = await sourceMatchService.AutoMatchAsync(series, ct);
                if (mapped.Count > 0)
                {
                    await chapterSyncService.SyncSeriesAsync(series.Id, ct);
                }
                else
                {
                    await SourceMatchWorkerHostedService.NotifyManualMatchNeededAsync(
                        notifications, locales, catalog, series, logger, ct);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Auto source matching failed for {Title}", series.Title);
                warnings.Add(localizer.Get("error.seriesCreation.sourceMatchFailed"));
            }
        }

        return new SeriesCreationResult(series, null, warnings, ShortlistEntry: shortlistEntry);
    }

    /// <summary>The folder the root folder rules pick, else the first usable one; null when none is usable.</summary>
    private async Task<RootFolder?> RoutedRootFolderAsync(
        Series series, string? addedFrom, int? addedBy, IReadOnlyCollection<int>? usable, CancellationToken ct)
    {
        int? folderId = routing is not null
            ? (await routing.RouteAsync(RootFolderRoutingService.SubjectFor(series, addedFrom, addedBy), usable, ct))?.RootFolderId
            : (await db.RootFolders.AsNoTracking().OrderBy(f => f.Id).Select(f => f.Id).ToListAsync(ct))
                .Where(id => usable is null || usable.Contains(id))
                .Select(id => (int?)id)
                .FirstOrDefault();
        return folderId is int id ? await db.RootFolders.FindAsync([id], ct) : null;
    }

    /// <summary>
    /// The <see cref="Series.FolderName"/> of every series in the root but one, ignoring case on every
    /// host: a case-insensitive share mounted under Docker treats two spellings as one folder.
    /// </summary>
    internal static async Task<HashSet<string>> SeriesFoldersInRootAsync(
        MakiDbContext db, int rootFolderId, int? exceptSeriesId, CancellationToken ct) =>
        (await db.Series
            .Where(s => s.RootFolderId == rootFolderId && s.Id != exceptSeriesId)
            .Select(s => s.FolderName)
            .ToListAsync(ct))
        .ToHashSet(LibraryPaths.FolderComparer);

    /// <summary>
    /// <paramref name="wanted"/> when it is free, otherwise the first free one of <c>wanted [mb-id]</c>,
    /// <c>wanted (2)</c>, <c>wanted (3)</c> and so on.
    /// </summary>
    internal static string FreeFolderName(string wanted, int? mangaBakaId, Func<string, bool> isFree)
    {
        if (isFree(wanted))
        {
            return wanted;
        }

        if (mangaBakaId is { } id && isFree($"{wanted} [mb-{id}]"))
        {
            return $"{wanted} [mb-{id}]";
        }

        for (var n = 2; n < 100; n++)
        {
            if (isFree($"{wanted} ({n})"))
            {
                return $"{wanted} ({n})";
            }
        }

        return $"{wanted} ({Guid.NewGuid().ToString("N")[..8]})";
    }

    /// <summary>
    /// True when the folder exists and has a comic anywhere below it. A folder that cannot be read
    /// counts as holding one: the answer decides whether a new series may call it its own.
    /// </summary>
    internal static bool HoldsComics(string rootPath, string folderName)
    {
        try
        {
            return LibraryPaths.ResolveNoLinks(rootPath, folderName) is not { } dir
                ? Directory.Exists(Path.Combine(rootPath, folderName))
                : Directory.Exists(dir) && LibraryPaths.EnumerateFilesNoLinks(dir).Any(ComicFile.IsComic);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private async Task NotifyAddedAsync(Series series, SeriesRequest? request, CancellationToken ct)
    {
        try
        {
            var requester = request is null
                ? null
                : await db.Users.Where(u => u.Id == request.UserId)
                    .Select(u => u.DisplayName ?? u.UserName).FirstOrDefaultAsync(ct);
            var locale = await locales.DefaultAsync(ct);
            notifications.Dispatch(NotificationEventType.SeriesAdded, new NotificationMessage(
                NotificationEventType.SeriesAdded,
                Title: catalog.GetFor(locale, "notify.series.added.title"),
                Body: catalog.GetFor(locale, "notify.series.added.body", new
                {
                    series = series.Title,
                    hasRequester = requester is null ? "no" : "yes",
                    user = requester ?? string.Empty,
                }),
                SeriesTitle: series.Title,
                SeriesId: series.Id,
                Url: $"/series/{series.Id}"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not send the series added notification for {Title}", series.Title);
        }
    }

    private async Task<NewChapterMonitorMode> DefaultedMonitorMode(NewChapterMonitorMode requested, CancellationToken ct) =>
        requested == NewChapterMonitorMode.All &&
        await appSettings.GetAsync(SettingKeys.MonitoringUnmonitorSpecials, ct) == "true"
            ? NewChapterMonitorMode.MainOnly
            : requested;
}
