using System.Text.Json;
using Maki.Api.Dtos;
using Maki.Api.Hubs;
using Maki.Api.Jobs;
using Maki.Api.Localization;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Notifications;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace Maki.Api.Services;

/// <summary>
/// The unattended import of a finished release, torrent or direct: plan, park it for the user or place it, name
/// the files and tell people. <see cref="CompletedDownloadJob"/> and <see cref="DirectReleaseProcessor"/> share it.
/// </summary>
/// <param name="db">The caller's context, which tracks the queue rows handed in.</param>
public sealed class ReleaseImportCoordinator(
    MakiDbContext db,
    IServiceScopeFactory scopes,
    EventBroadcaster events,
    ISchedulerFactory schedulerFactory,
    NotificationService notifications,
    InboxService inbox,
    IMessageCatalog localizer,
    IUserLocaleResolver locales,
    ILogger logger,
    TorrentPollState? pollState = null)
{
    /// <summary>
    /// Imports the download unattended, or parks it. False when the row is gone: its series was
    /// deleted mid-import and the row cascaded away with it.
    /// </summary>
    public async Task<bool> TryImportAsync(DownloadQueueItem item, string? contentPath, CancellationToken ct)
    {
        try
        {
            await ImportAsync(item, contentPath, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // One unimportable download must not take the torrent poll with it. That poll writes everything it
            // changed (progress, claimed hashes, the other items' statuses) in a single save at its end, so letting
            // this escape would discard it all and then do it again every fifteen seconds, for as long as the
            // offending torrent sits in the queue.
            logger.LogError(ex, "Could not import '{Title}'", item.Title);
            item.Status = QueueStatus.Failed;
            item.SetRawError(ex.Message);
        }

        return db.Entry(item).State != EntityState.Detached;
    }

    private async Task ImportAsync(
        DownloadQueueItem item, string? contentPath, CancellationToken ct)
    {
        TorrentImportService.BeginAutomaticImport(item.Id);
        try
        {
            await ImportRegisteredAsync(item, contentPath, ct);
        }
        finally
        {
            TorrentImportService.EndAutomaticImport(item.Id);
        }
    }

    /// <summary>
    /// Plans and imports in a scope of its own. The importer, the linker and the rename save their own context,
    /// and on the caller's context they would flush its other rows' changes unconditionally, over a cancel the
    /// user made meanwhile; here those changes wait for the caller's own save. The row itself is the caller's
    /// copy: a failure or a park before the claim is the caller's to save, and from the claim on the import writes
    /// the row itself (<see cref="SettleClaimedAsync"/>) before it lets go of it.
    /// </summary>
    private async Task ImportRegisteredAsync(DownloadQueueItem item, string? contentPath, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var importDb = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var importer = scope.ServiceProvider.GetRequiredService<TorrentImportService>();
        var series = await importDb.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == item.SeriesId, ct);
        if (series is null)
        {
            // Deleted since the poll read it: the row went with it.
            db.Entry(item).State = EntityState.Detached;
            return;
        }

        // Asked before the plan, which reads the names in every archive of the release: a torrent comes back here on
        // each poll until the share does.
        if (series.RootFolder is { } root)
        {
            if (!await RootFolders.IsOnlineAsync(importDb, root, ct))
            {
                item.SetError(ChapterDownloadProcessor.RootFolderUnavailableKey);
                return;
            }

            if (item.ErrorKey == ChapterDownloadProcessor.RootFolderUnavailableKey)
            {
                item.ClearError();
            }
        }

        var plan = await importer.PlanAsync(item, series, contentPath, ct);
        if (plan.ErrorKey is not null)
        {
            item.Status = QueueStatus.Failed;
            item.SetError(plan.ErrorKey, plan.ErrorArgs);
            return;
        }

        var decision = await importer.DecideUnattendedAsync(item, series, contentPath!, plan, ct);
        if (decision.Guard is { } failure)
        {
            logger.LogInformation("Upgrade release '{Title}' held back for review: {File} is {Reason}",
                item.Title, failure.File, failure.Reason);
            return;
        }

        var skipFiles = decision.SkipFiles;
        if (decision.Park)
        {
            item.Status = QueueStatus.AwaitingImport;
            item.ClearError();
            item.PagesDone = item.PagesTotal;
            logger.LogInformation(
                "Release '{Title}' is waiting for an import decision: it covers {Files} file(s) " +
                "'{Series}' already has and brings {New} new chapter(s)",
                item.Title, plan.ReplacedFileCount, series.Title, plan.NewChapterCount);
            return;
        }

        if (await importer.CheckDirectContentsAsync(item, series, plan, ct) is { } unexpected)
        {
            if (TorrentImportService.ReleaseInfoOf(item)?.RequestedChapterIds is { Count: > 0 })
            {
                // Nobody chose this file, so nobody is asked about it: its chapters download on their own.
                item.Status = QueueStatus.Failed;
                item.SetError(DownloadFailureReason.VolumeContentsDiffer);
                logger.LogInformation("Not importing '{Title}' in place of its chapters: {Reason}", item.Title, unexpected);
                return;
            }

            item.Status = QueueStatus.AwaitingImport;
            item.PagesDone = item.PagesTotal;
            item.SetError(unexpected);
            logger.LogInformation("Release '{Title}' is waiting for an import decision: {Reason}", item.Title, unexpected);
            return;
        }

        var statusBefore = item.Status;
        if (!await ClaimAsync(item, ct))
        {
            return;
        }

        // The plan just built, handed over rather than left to be rebuilt: PlanAsync reads the page
        // names out of every volume archive in the download, and the answer cannot have changed
        // between the conflict check above and this line.
        TorrentImportOutcome outcome;
        try
        {
            outcome = await importer.ImportAsync(
                item, series, contentPath,
                TorrentImportService.ReleaseInfoOf(item)?.RequestedChapterIds is null ? TorrentImportMode.Replace : TorrentImportMode.SkipExisting,
                ct, plan, skipFiles);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not import release '{Title}'", item.Title);
            item.Status = QueueStatus.Failed;
            item.SetRawError(ex.Message);
            await SettleClaimedAsync(item);
            return;
        }

        if (outcome.ErrorKey == TorrentImportService.NoLongerImportingKey)
        {
            // Settled by something else while this waited on the series lock; that outcome stands.
            db.Entry(item).State = EntityState.Detached;
            return;
        }

        if (outcome.ErrorKey is TorrentImportService.SeriesChangedKey or ChapterDownloadProcessor.RootFolderUnavailableKey)
        {
            // Deleted: the row went with the series and the write finds nothing. Moved: the next poll loads the
            // series afresh. The root folder gone: the next poll asks again.
            item.Status = statusBefore;
            if (outcome.ErrorKey == ChapterDownloadProcessor.RootFolderUnavailableKey)
            {
                item.SetError(outcome.ErrorKey);
            }

            await SettleClaimedAsync(item);
            return;
        }

        if (outcome.ErrorKey == TorrentImportService.SeriesArchivedKey)
        {
            // The archive already cancelled this row. Cancelled is not announced and blames no release.
            item.Status = QueueStatus.Cancelled;
            return;
        }

        if (!outcome.Applied)
        {
            item.Status = QueueStatus.Failed;
            if (outcome.ErrorKey is not null) item.SetError(outcome.ErrorKey, outcome.ErrorArgs, outcome.Error);
            else item.SetRawError(outcome.Error);
            await SettleClaimedAsync(item);
            return;
        }

        item.Status = QueueStatus.Completed;
        item.CompletedAt = DateTime.UtcNow;
        item.PagesDone = item.PagesTotal;
        await importer.TryMarkForClientRemovalAsync(item, outcome, settledByUser: false);

        if (!await SettleClaimedAsync(item))
        {
            return;
        }

        if (item.ClientRemovalPendingAt is not null)
        {
            pollState?.RemovalMarked();
        }

        await BroadcastAsync(item);

        // Torrent files keep their release name until now: the rename's in-flight check reads the row.
        await ApplyNamingAsync(item, outcome.ImportedPaths, outcome.Imported > 0, ct);

        if (outcome.Imported > 0 || outcome.Linked > 0 || outcome.Deleted > 0)
        {
            await events.ChapterImported(series.Id, 0, series.RootFolderId);
        }
    }

    /// <summary>
    /// Writes a claimed row's outcome over the Importing this import set, and marks the tracked copy saved.
    /// Written now, while the import still holds the row: once it lets go, Remove, Clear and the orphan release
    /// read a row still Importing as one a restart lost, so a tick that fails before its save, or a crash, would
    /// park it for the user. Never cancelled, since the files may already be in the library. A row that no
    /// longer reads Importing (an archive cancelled it, or it went with its series) keeps that and is let go.
    /// </summary>
    private async Task<bool> SettleClaimedAsync(DownloadQueueItem item)
    {
        var ct = CancellationToken.None;
        var written = await db.DownloadQueue
            .Where(q => q.Id == item.Id && q.Status == QueueStatus.Importing)
            .ExecuteUpdateAsync(s => s
                .SetProperty(q => q.Status, item.Status)
                .SetProperty(q => q.CompletedAt, item.CompletedAt)
                .SetProperty(q => q.PagesTotal, item.PagesTotal)
                .SetProperty(q => q.PagesDone, item.PagesDone)
                .SetProperty(q => q.ErrorKey, item.ErrorKey)
                .SetProperty(q => q.ErrorParamsJson, item.ErrorParamsJson)
                .SetProperty(q => q.ErrorMessage, item.ErrorMessage)
                // Chapters may have joined a direct row while it downloaded (VolumeSubstitution), and only a torrent's changes here.
                .SetProperty(q => q.ReleaseInfoJson, q => q.Protocol == AcquisitionProtocol.Direct ? q.ReleaseInfoJson : item.ReleaseInfoJson)
                .SetProperty(q => q.UpgradeInfoJson, item.UpgradeInfoJson)
                .SetProperty(q => q.LastProgressAt, item.LastProgressAt)
                .SetProperty(q => q.LastPeerSeenAt, item.LastPeerSeenAt)
                .SetProperty(q => q.ClientRemovalPendingAt, item.ClientRemovalPendingAt)
                .SetProperty(q => q.ClientRemovalMode, item.ClientRemovalMode)
                .SetProperty(q => q.ClientRemovalDeleteData, item.ClientRemovalDeleteData)
                .SetProperty(q => q.ClientRemovalClient, item.ClientRemovalClient), ct);
        if (written == 0)
        {
            logger.LogInformation("Release '{Title}' was imported or attempted, but its queue item was changed meanwhile; leaving it as it is",
                item.Title);
            db.Entry(item).State = EntityState.Detached;
            return false;
        }

        var entry = db.Entry(item);
        entry.OriginalValues.SetValues(entry.CurrentValues);
        entry.State = EntityState.Unchanged;
        return true;
    }

    /// <summary>
    /// Takes the row for this import, conditional on the status the poll read: a remove or cancel that
    /// landed since wins, and the row is let go. Once it reads Importing the remove endpoints refuse it.
    /// </summary>
    private async Task<bool> ClaimAsync(DownloadQueueItem item, CancellationToken ct)
    {
        var read = db.Entry(item).Property(q => q.Status).OriginalValue;
        var claimed = await TorrentImportService.UnderImportGateAsync(() => db.DownloadQueue
            .Where(q => q.Id == item.Id && q.Status == read)
            .ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.Importing), ct), ct);
        if (claimed == 0)
        {
            logger.LogInformation("Not importing release '{Title}': its queue item was removed or changed meanwhile", item.Title);
            db.Entry(item).State = EntityState.Detached;
            return false;
        }

        // The tracked copy has to agree with the row, or putting the old status back would read as no change.
        db.Entry(item).Property(q => q.Status).OriginalValue = QueueStatus.Importing;
        item.Status = QueueStatus.Importing;
        return true;
    }

    private async Task ApplyNamingAsync(DownloadQueueItem item, IReadOnlyList<string> paths, bool imported, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var importDb = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            if (await importDb.Series.FirstOrDefaultAsync(s => s.Id == item.SeriesId, ct) is { } series)
            {
                await scope.ServiceProvider.GetRequiredService<TorrentImportService>().ApplyNamingAsync(series, paths, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not apply the naming format after importing release '{Title}'", item.Title);
        }

        if (imported)
        {
            await ChapterFileMeasureJob.TriggerAsync(schedulerFactory, logger);
        }
    }

    /// <summary>
    /// Tells people about a release row that stopped, the way the scraper pipeline does for a failed
    /// chapter: a chat or webhook message in the instance language (never for an upgrade, which
    /// leaves the library as it was) and, for an automatic grab, an inbox row. A parked import needs
    /// somebody to decide, so it also reaches the inbox for a grab the user started themselves.
    /// </summary>
    public async Task AnnounceAsync(DownloadQueueItem item, bool parked, CancellationToken ct)
    {
        var locale = await locales.DefaultAsync(ct);
        var series = item.Series?.Title ?? localizer.GetFor(locale, "inbox.unknownSeries");
        var isUpgrade = item.Origin == DownloadOrigin.Upgrade || item.UpgradeInfoJson is not null;
        var release = item.Title ?? string.Empty;

        if (parked)
        {
            if (!isUpgrade)
            {
                notifications.Dispatch(NotificationEventType.DownloadFailed, new NotificationMessage(
                    NotificationEventType.DownloadFailed,
                    Title: localizer.GetFor(locale, "notify.import.awaiting.title"),
                    Body: localizer.GetFor(locale, "notify.import.awaiting.body", new { series, release }),
                    Level: NotificationLevel.Warning,
                    SeriesTitle: item.Series?.Title,
                    SeriesId: item.SeriesId));
            }

            inbox.RaiseForSeries(InboxEventType.DownloadFailed, new InboxMessage(
                Key: "inbox.import.awaiting",
                Params: InboxMessage.Args(new { release }),
                Level: NotificationLevel.Warning,
                SeriesId: item.SeriesId,
                Url: "/activity"), item.SeriesId);
            return;
        }

        var args = new Dictionary<string, object?>();
        if (!string.IsNullOrEmpty(item.ErrorParamsJson))
        {
            try
            {
                foreach (var (name, value) in JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(item.ErrorParamsJson) ?? [])
                {
                    args[name] = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
                }
            }
            catch (JsonException)
            {
                // A reason with no values still reads better than none.
            }
        }

        var reason = item.ErrorKey is { } key
            ? localizer.GetFor(locale, key, args) + (item.ErrorMessage is { Length: > 0 } detail ? $": {detail}" : "")
            : item.ErrorMessage ?? localizer.GetFor(locale, "error.download.unexpected");

        if (!isUpgrade)
        {
            notifications.Dispatch(NotificationEventType.DownloadFailed, new NotificationMessage(
                NotificationEventType.DownloadFailed,
                Title: localizer.GetFor(locale, "notify.download.failed.title"),
                Body: localizer.GetFor(locale, "notify.download.failed.body", new
                {
                    series,
                    hasChapter = "no",
                    chapter = string.Empty,
                    reason,
                }),
                Level: NotificationLevel.Error,
                SeriesTitle: item.Series?.Title,
                SeriesId: item.SeriesId));
        }

        if (item.IsAutomatic)
        {
            args["hasChapter"] = "no";
            args["chapter"] = null;
            args["error"] = item.ErrorKey ?? item.ErrorMessage;
            inbox.RaiseForSeries(InboxEventType.DownloadFailed, new InboxMessage(
                Key: "inbox.download.failed",
                Params: args,
                Level: NotificationLevel.Error,
                SeriesId: item.SeriesId,
                Url: $"/series/{item.SeriesId}"), item.SeriesId);
        }
    }

    public async Task BroadcastAsync(DownloadQueueItem item)
    {
        var row = QueueItemDto.FromEntity(item, chapter: null, item.Series!, QueueItemDto.SourceNameOf(item));
        if (item.Protocol == AcquisitionProtocol.Direct)
        {
            try
            {
                // Chapters join and leave the row while its worker holds an older copy (VolumeSubstitution).
                var json = await db.DownloadQueue.AsNoTracking().Where(q => q.Id == item.Id)
                    .Select(q => q.ReleaseInfoJson).FirstOrDefaultAsync(CancellationToken.None);
                row = row with { CoveredChapterIds = QueueItemDto.CoveredBy(item.Protocol, json) };
            }
            catch (Exception ex)
            {
                // The files of a finished import are in the library by now. An older list is no reason to fail it.
                logger.LogWarning(ex, "Could not read which chapters '{Title}' covers", item.Title);
            }
        }

        await events.QueueUpdated(row);
    }
}
