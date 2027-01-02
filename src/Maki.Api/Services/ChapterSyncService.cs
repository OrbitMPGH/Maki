using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Http;
using Maki.Core.Inbox;
using Maki.Core.Notifications;
using Maki.Core.Parsing;
using Maki.Core.Paths;
using Maki.Core.Quality;
using Maki.Core.Reading;
using Maki.Core.Releases;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Services;

/// <summary>
/// Refreshes a series' chapter list from its source mappings and diffs it
/// against what is already known. New chapters are inserted; existing ones
/// are matched by (Number, Language) — or title for one-shots. Volume is a
/// wildcard: sources disagree on whether chapters carry volume info, so a
/// null volume on either side still matches, and volume-aware sources
/// backfill the volume onto chapters first seen without one. A chapter the user renumbered
/// (<see cref="Chapter.EditedAt"/>) is matched through its link first (<see cref="EditedClaims"/>)
/// and keeps the number, volume and title the user gave it.
/// </summary>
public partial class ChapterSyncService(
    MakiDbContext db,
    SourceRegistry sourceRegistry,
    DownloadQueueService queue,
    SourceAvailability sourceAvailability,
    SourceChapterListCache chapterLists,
    IAppSettings appSettings,
    ILogger<ChapterSyncService> logger,
    AnimeResumePendingService? animeResumePending = null,
    PendingReadImportService? pendingReadImports = null,
    CbzLinkService? cbzLinks = null,
    ChapterListingSchedule? listingSchedule = null,
    InboxService? inbox = null)
{
    /// <returns>Ids of newly discovered chapters.</returns>
    public Task<List<int>> SyncSeriesAsync(int seriesId, CancellationToken ct = default) =>
        SyncSeriesAsync(seriesId, mappingIds: null, ChapterListingDepth.Full, ct);

    /// <summary>
    /// A full sync that may list a newest-first source only up to its first page of known chapters
    /// (<see cref="ChapterListingDepth.NewestFirst"/>). Such a listing is merged, never replaces.
    /// </summary>
    public Task<List<int>> SyncSeriesAsync(int seriesId, ChapterListingDepth depth, CancellationToken ct = default) =>
        SyncSeriesAsync(seriesId, mappingIds: null, depth, ct);

    /// <summary>
    /// Refreshes only the selected mappings. Used to populate missing cleanup snapshots without
    /// re-requesting every source that already has one.
    /// </summary>
    public Task<List<int>> SyncMappingsAsync(
        int seriesId, IReadOnlyCollection<int> mappingIds, CancellationToken ct = default) =>
        SyncSeriesAsync(seriesId, mappingIds.ToHashSet(), ChapterListingDepth.Full, ct);

    private async Task<List<int>> SyncSeriesAsync(
        int seriesId, HashSet<int>? mappingIds, ChapterListingDepth depth, CancellationToken ct)
    {
        // Two syncs of one series would both see a new chapter as missing and both insert it.
        List<int> newChapterIds;
        bool rescanVolumeEntries;
        int delistedWithFiles;
        int rootFolderId;
        using (await SeriesLocks.SeriesAsync(seriesId, ct))
        {
            (newChapterIds, rescanVolumeEntries, delistedWithFiles, rootFolderId) =
                await SyncUnderLockAsync(seriesId, mappingIds, depth, ct);
        }

        if (delistedWithFiles > 0 && inbox is not null)
        {
            inbox.Raise(InboxEventType.ChapterDelisted, new InboxMessage(
                    Key: "inbox.chapters.delisted",
                    Params: InboxMessage.Args(new { count = delistedWithFiles }),
                    Level: NotificationLevel.Warning,
                    SeriesId: seriesId,
                    Url: $"/series/{seriesId}"),
                InboxAudience.SeriesTrackers(seriesId, rootFolderId));
        }

        // A volume entry's file belongs to the chapters a source has just listed for that volume.
        // Handed over here rather than at the next rescan, or the monitored refresh queues them for
        // download while their file is on disk. The rescan takes the series lock itself.
        if (rescanVolumeEntries)
        {
            var withRoot = await db.Series.Include(s => s.RootFolder).FirstAsync(s => s.Id == seriesId, ct);
            await cbzLinks!.RescanSeriesAsync(withRoot, ct);
        }

        return newChapterIds;
    }

    private async Task<(List<int> NewChapterIds, bool RescanVolumeEntries, int DelistedWithFiles, int RootFolderId)> SyncUnderLockAsync(
        int seriesId, HashSet<int>? mappingIds, ChapterListingDepth depth, CancellationToken ct)
    {
        var series = await db.Series
            .Include(s => s.SourceMappings)
            .FirstOrDefaultAsync(s => s.Id == seriesId, ct)
            ?? throw new InvalidOperationException($"Series {seriesId} not found");

        // Loading every chapter's links also fills each mapping's ChapterLinks through fix-up, so the
        // series read does not repeat them.
        var existing = await db.Chapters
            .Where(c => c.SeriesId == seriesId)
            .Include(c => c.SourceLinks)
            .ToListAsync(ct);
        var reads = new ReadRows(db, seriesId);
        await MergeDuplicatesAsync(existing, reads, ct);
        var folds = await db.ChapterFolds.Where(f => f.SeriesId == seriesId).ToListAsync(ct);
        // Read once per sync, not once per discovered chapter: this is the only thing that decides
        // whether a newly listed special is wanted, and a Smart series can't say so via its mode.
        var skipSpecials = await appSettings.GetAsync(SettingKeys.MonitoringUnmonitorSpecials, ct) == "true";
        var skipChapterZero = await appSettings.GetAsync(SettingKeys.MonitoringSkipChapterZero, ct) == "true";
        var strayLimit = await StrayChapterLimitAsync(appSettings, ct);
        var newChapters = new List<Chapter>();
        var numbersBySource = new Dictionary<string, IReadOnlyCollection<decimal?>>();
        var anyPartialListing = false;
        var promotedBesideExisting = false;

        // MangaBaka has no MangaDex ids, so the uuid can only come from a linked
        // source mapping; it feeds the series web links. On a series with no MangaBaka id it also
        // becomes the stats key (SeriesIdentity.For), so a MangaDex mapping that arrives after the
        // first read moves the history with it in the save below.
        var identityBefore = SeriesIdentity.For(series);
        series.MangaDexUuid ??= series.SourceMappings
            .FirstOrDefault(m => m.SourceName == "mangadex")?.SourceSeriesId;

        // A globally switched-off source counts as disabled here without its per-series
        // mappings being touched, so re-enabling it brings back the user's own layout.
        var disabledSources = await sourceAvailability.DisabledAsync(ct);
        var enabledMappings = series.SourceMappings
            .Where(m => m.Enabled && !disabledSources.Contains(m.SourceName, StringComparer.OrdinalIgnoreCase))
            .ToList();
        var liveMappings = enabledMappings
            .Where(m => mappingIds is null || mappingIds.Contains(m.Id))
            .ToList();
        var listedBefore = ListedByDelistingMappings(existing, enabledMappings);
        var withheld = new HashSet<int>();
        var retired = new HashSet<int>();
        var strays = new HashSet<int>();
        var notices = new HashSet<int>();
        var groups = liveMappings.Any(m => sourceRegistry.Find(m.SourceName) is IScanlationGroupSource)
            ? await ScanlationGroupSettings.ForSeriesAsync(appSettings, series, ct)
            : ScanlationGroupPreference.None;

        var queueRepoints = new List<(int MappingId, Dictionary<string, string> NewIdByOld)>();
        var replacedUploads = new List<(int ChapterId, int MappingId)>();
        var index = new ChapterMatchIndex(existing);
        using var prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var stopPrefetch = new CancelOnDispose(prefetchCts);
        var prefetched = PrefetchListings(liveMappings, depth, prefetchCts.Token);
        // Before the first source is matched, since another one may list the seasons too and take the row.
        // The mappings in here have said what they can about which season their files are.
        var answered = new HashSet<int>();
        foreach (var mapping in liveMappings.Where(m => prefetched.ContainsKey(m.Id)))
        {
            try
            {
                var early = await prefetched[mapping.Id].Listing;
                await PlaceFilesBySeasonAsync(series, existing, [.. early.Chapters.Select(ChapterIdentity.Labelled)], mapping, ct);
                if (early is { Complete: true, Chapters.Count: > 0 })
                {
                    answered.Add(mapping.Id);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "{Source} could not be listed ahead", mapping.SourceName);
            }
        }

        // A source that has to wait for another one's files goes behind it, with the listing it already gave.
        var order = new List<SourceMapping>(liveMappings);
        var postponed = new Dictionary<int, (ISource Source, ChapterListing Listing)>();
        var lastActive = enabledMappings.Max(m => m.LastRefresh);
        for (var turn = 0; turn < order.Count; turn++)
        {
            var mapping = order[turn];
            var source = sourceRegistry.Find(mapping.SourceName);
            if (source is null)
            {
                logger.LogWarning("Mapping {Id} references unknown source {Source}", mapping.Id, mapping.SourceName);
                continue;
            }

            // A source that answered 429 is left alone until its cooldown ends, like every other caller does:
            // asking again is what gets an address banned. Its links stay as they were, as after a failure.
            if (queue.CooldownRemaining(mapping.SourceName) is var cooling && cooling > TimeSpan.Zero)
            {
                mapping.LastError =
                    $"Rate limited, downloads paused until {DateTime.Now.Add(cooling).ToString("HH:mm:ss", CultureInfo.InvariantCulture)}";
                continue;
            }

            (string Id, string Url)? movedFrom = null;
            Dictionary<int, FileUpload>? fileGroups = null;
            var addedHere = new List<Chapter>();
            try
            {
                // Read before the snapshot changes: what the mapping listed until now decides which
                // of its new links are releases and which are a catalogue arriving all at once.
                var firstSnapshot = mapping.ChapterSnapshotAt is null && mapping.ChapterLinks.Count == 0;
                // What a mapping lists for the first time since a restore was released while the series
                // was archived. Decided per mapping, so one failing source keeps it for its own next sync.
                var firstSinceRestore = series.RestoredAt is { } restoredAt &&
                                        (mapping.ChapterSnapshotAt is null || mapping.ChapterSnapshotAt < restoredAt);

                // Uncached on purpose: a refresh has to see the site as it is now. Seeding the
                // shared cache with the result is what keeps the enqueues that a monitored refresh
                // fires immediately afterwards from resolving against an older listing, which would
                // report the chapter this pass just discovered as "not listed".
                // A registry reload since the prefetch (a custom source edited) lists afresh with the new one.
                var early = prefetched.TryGetValue(mapping.Id, out var p) && ReferenceEquals(p.Source, source) ? p.Listing : null;
                ChapterListing listing;
                if (postponed.TryGetValue(mapping.Id, out var given) && ReferenceEquals(given.Source, source))
                {
                    listing = given.Listing;
                }
                else
                {
                    (listing, movedFrom) = await ListFollowingMoveAsync(
                        source, mapping, series, depth, firstSnapshot || firstSinceRestore, groups, early, ct);
                }

                var idsBeforeMove = movedFrom is null
                    ? null
                    : mapping.ChapterLinks.Where(l => l.ChapterId != 0)
                        .ToDictionary(l => l.ChapterId, l => l.SourceChapterId);
                var listedChapters = listing.Chapters
                    .Select(ChapterIdentity.Labelled)
                    .ToList();
                var sourceChapters = listedChapters;
                // A folder holding only volume archives lists no chapters and is still a real answer.
                var releasesOnly = listing.Releases is { Complete: true, Files.Count: > 0 };
                if (sourceChapters.Count == 0 && mapping.ChapterLinks.Count > 0 && !releasesOnly && listing.Notices is not { Count: > 0 })
                {
                    // A challenge page or a changed layout parses to nothing. Replacing the snapshot
                    // with that would drop every link and cache the empty listing, so downloads then
                    // fail as "not listed". Plain English like the rest of LastError.
                    throw new InvalidOperationException(
                        "The source listed no chapters, so the previous chapter list was kept");
                }

                if (source is INextReleaseSource announcing)
                {
                    mapping.AnnouncedNextReleaseAt = announcing.AnnouncedNextRelease(mapping.SourceSeriesId);
                }

                var listedUpTo = mapping.ChapterLinks.Max(l => l.Chapter?.Number);

                if (listing.Complete && source is IPublisherNumberingSource publisher
                    && publisher.TryGetPublisherNumbers(mapping.SourceSeriesId, out var publisherNumbers))
                {
                    mapping.PublisherNumbers = PublisherNumbering.Format(publisherNumbers);
                }

                // Folded parts list as the chapter they make up. The cache keeps the listing as the site
                // has it; the resolver reads a folded chapter's parts from its link.
                var folded = ChapterFoldListing.Rewrite(
                    listedChapters, [.. folds.Where(f => f.SourceMappingId == mapping.Id)], listing.Complete,
                    source.ReplacesUploadsInPlace);
                foreach (var gone in folded.Broken)
                {
                    logger.LogInformation(
                        "Unfolded chapter {Floor} of {Source} in series {SeriesId}: the source no longer lists the same parts",
                        gone.Floor, mapping.SourceName, seriesId);
                    db.ChapterFolds.Remove(gone);
                    folds.Remove(gone);
                }

                sourceChapters = [.. folded.Chapters];
                await PlaceFilesBySeasonAsync(series, existing, sourceChapters, mapping, ct);
                if (listing.Complete)
                {
                    answered.Add(mapping.Id);
                }

                // A file whose own source has not said yet which season it is would become this source's first.
                var upcoming = postponed.ContainsKey(mapping.Id) || movedFrom is not null ? [] : order.Skip(turn + 1).ToHashSet();
                var waiting = await AwaitingSeasonAsync(
                    existing, sourceChapters, mapping, enabledMappings, answered, upcoming, lastActive, ct);
                if (waiting.Values.Any(from => upcoming.Any(m => string.Equals(m.SourceName, from, StringComparison.OrdinalIgnoreCase))))
                {
                    postponed[mapping.Id] = (source, listing);
                    order.Add(mapping);
                    continue;
                }

                var claims = EditedClaims(existing, sourceChapters, mapping.Id);

                // A free window shows only the newest few of a long series, so its jump is not a made-up number.
                var strayNumbers = source.Capabilities.HasFlag(SourceCapabilities.FreeWindowListing)
                    ? []
                    : StrayChapters.Find(
                        sourceChapters.Select(sc => sc.Number).Concat(existing.Select(c => c.Number)),
                        series.TotalChapters, strayLimit);
                // Nor is one in a listing that holds nothing else: a site showing only its latest chapters, or its
                // own numbering. A made-up number sits beside the real ones.
                if (sourceChapters.All(sc => sc.Number is not { } n || strayNumbers.Contains(n)))
                {
                    strayNumbers.Clear();
                }

                // A chapter the user numbered by hand is where they want it.
                strayNumbers.ExceptWith(existing.Where(c => c.EditedAt is not null).Select(c => c.Number).OfType<decimal>());
                if (strayNumbers.Count > 0)
                {
                    var left = sourceChapters
                        .Where(sc => sc.Number is { } n && strayNumbers.Contains(n) && !claims.ContainsKey(sc))
                        .ToHashSet<SourceChapter>(ReferenceEqualityComparer.Instance);
                    foreach (var sc in left)
                    {
                        logger.LogInformation(
                            "Left out chapter {Number} from {Source} in series {SeriesId}: too far past its {Total} chapters",
                            sc.Number, mapping.SourceName, seriesId, series.TotalChapters);
                        if (index.FirstMatch(sc, existing, persistedOnly: true) is { } stored)
                        {
                            withheld.Add(stored.Id);
                            strays.Add(stored.Id);
                        }
                    }

                    sourceChapters = sourceChapters.Where(sc => !left.Contains(sc)).ToList();
                }

                if (listing.Complete)
                {
                    chapterLists.Store(source, mapping.SourceSeriesId, mapping.LanguageFilter, listing.Uploads ?? listedChapters);
                    numbersBySource[mapping.SourceName] = sourceChapters.Select(sc => sc.Number).ToList();
                }
                else
                {
                    // Only the newest pages: the cache would serve it as the whole list, and the clash
                    // check reads what the mapping links plus what this listing added.
                    anyPartialListing = true;
                    numbersBySource[mapping.SourceName] = mapping.ChapterLinks.Select(l => l.Chapter?.Number)
                        .Concat(sourceChapters.Select(sc => sc.Number))
                        .ToList();
                }
                foreach (var blocked in listing.Withheld ?? [])
                {
                    if (index.FirstMatch(ChapterIdentity.Labelled(blocked), existing, persistedOnly: true) is { } kept)
                    {
                        withheld.Add(kept.Id);
                    }
                }

                if (listing.Notices is { Count: > 0 } posted)
                {
                    logger.LogInformation("Left out {Count} notice(s) from {Source} in series {SeriesId}: {Titles}",
                        posted.Count, mapping.SourceName, seriesId, string.Join("; ", posted.Select(n => n.Title)));
                    var noticeIds = posted.Select(n => n.SourceChapterId).ToHashSet(StringComparer.Ordinal);
                    var stored = mapping.ChapterLinks.Where(l => l.ChapterId != 0 && noticeIds.Contains(l.SourceChapterId))
                        .Select(l => l.ChapterId).ToList();
                    withheld.UnionWith(stored);
                    notices.UnionWith(stored);
                }

                // That source could not be asked. Nothing is added for the number either, or the file would have no
                // row to go to. Chapters that have their volume already are kept up as always.
                if (waiting.Count > 0)
                {
                    logger.LogInformation(
                        "Left {Count} chapter(s) from {Source} in series {SeriesId} for the next refresh: the source of their files has to say which season those are",
                        waiting.Count, mapping.SourceName, seriesId);
                    withheld.UnionWith(waiting.Keys.Select(c => c.Id));
                    bool IsFor(Chapter c, SourceChapter sc) => c.Number == sc.Number && SourceLanguages.Same(c.Language, sc.Language);
                    sourceChapters = [.. sourceChapters.Where(sc => claims.ContainsKey(sc) || sc.Number is null ||
                        !waiting.Keys.Any(c => IsFor(c, sc)) ||
                        (sc.Volume is not null && existing.Any(c => c.Volume == sc.Volume && IsFor(c, sc))))];
                }

                var releases = listing.Releases is null
                    ? null
                    : await db.SourceReleases.Where(r => r.SourceMappingId == mapping.Id).ToListAsync(ct);
                var snapshotLinks = new Dictionary<Chapter, SourceChapter>();
                var listedIds = sourceChapters.Select(sc => sc.SourceChapterId).ToHashSet(StringComparer.Ordinal);
                // A renumbered row this mapping links is found only through its link, never by its new
                // number: a partial listing that leaves its entry out, or a new upload under that number,
                // must not take it over.
                var held = existing
                    .Where(c => c.EditedAt is not null && c.SourceLinks.Any(l => l.SourceMappingId == mapping.Id))
                    .Concat(waiting.Keys)
                    .ToHashSet();

                foreach (var sc in sourceChapters)
                {
                    var claim = claims.GetValueOrDefault(sc);
                    var match = claim
                                ?? (sc.Number is null ? UnnumberedMatch(index.Unnumbered, sc, mapping, listedIds, snapshotLinks, held) : null)
                                ?? (sc.Number is null ? null : index.FirstMatch(sc, existing, skip: held))
                                ?? MovedVolume(sc, mapping, snapshotLinks)
                                ?? UntitledOneShot(index.Unnumbered, sc, mapping);
                    if (claim is null && (PromotableOneShot(index.Unnumbered, sc, mapping, listedIds) ?? OwnOneShot(index.Unnumbered, sc, mapping)) is { } unnumbered &&
                        (match is null || await reads.CanMergeAsync(match, unnumbered, ct)))
                    {
                        // Stored as a one-shot titled by its label back when the parser could not
                        // read that label ("Episode 12"). Numbering it in place keeps its file and
                        // stops a second row being created, and downloaded, beside it. When another
                        // source already has that number, the two rows are merged below, unless
                        // both hold a file or both hold one reader's progress.
                        unnumbered.Number = sc.Number;
                        unnumbered.NumberRaw = sc.NumberRaw;
                        unnumbered.IsOneShot = false;
                        unnumbered.Title = ChapterTitles.CleanSourceTitle(sc.Number, sc.Title);
                        index.Numbered(unnumbered);
                        promotedBesideExisting |= match is not null;
                        match ??= unnumbered;
                    }

                    if (match is not null)
                    {
                        // Enrich rather than duplicate: a volume-aware source fills in
                        // what a volume-less source couldn't provide.
                        if (match.EditedAt is null)
                        {
                            match.Volume ??= sc.Volume;
                            var incomingTitle = ChapterTitles.CleanSourceTitle(sc.Number, sc.Title);
                            if (ChapterTitles.IsJunk(match.Number, match.IsOneShot, match.Title) ||
                                IsDecoded(match.Title, incomingTitle))
                            {
                                match.Title = incomingTitle;
                            }
                            else
                            {
                                match.Title ??= incomingTitle;
                            }
                        }

                        if (!string.Equals(match.Language, sc.Language, StringComparison.Ordinal))
                        {
                            // Same language under an older spelling: neighbour and repair queries
                            // compare the stored string, so rows move to the canonical one as they sync.
                            match.Language = SourceLanguages.Canonical(sc.Language);
                        }

                        match.ReleaseDate ??= sc.ReleaseDate;
                    }
                    else
                    {
                        match = new Chapter
                        {
                            SeriesId = seriesId,
                            Number = sc.Number,
                            NumberRaw = sc.NumberRaw,
                            Volume = sc.Volume,
                            Title = ChapterTitles.CleanSourceTitle(sc.Number, sc.Title),
                            IsOneShot = sc.Number is null,
                            Language = sc.Language,
                            ReleaseDate = sc.ReleaseDate,
                            Wanted = Chapter.WantedUnder(series.MonitorNewItems, sc.Number, skipSpecials, skipChapterZero)
                        };
                        db.Chapters.Add(match);
                        existing.Add(match);
                        index.Add(match);
                        newChapters.Add(match);
                        addedHere.Add(match);
                    }

                    // Some sites publish several releases for the same number and language. The
                    // chapter table deliberately merges those, and its snapshot needs only one
                    // representative entry from this mapping too.
                    snapshotLinks.TryAdd(match, sc);
                }

                if (listing.Releases is { Complete: true })
                {
                    // Volumes were listed as chapters before they became releases. The archive is still
                    // there, so losing the link is not a delisting.
                    foreach (var link in mapping.ChapterLinks)
                    {
                        if (link.Chapter is { Id: not 0 } entry && Chapter.IsVolumeEntry(entry) &&
                            !snapshotLinks.ContainsKey(entry))
                        {
                            withheld.Add(entry.Id);
                            retired.Add(entry.Id);
                        }
                    }
                }

                // Nothing after this may throw: the catch below puts a moved mapping's old id back, and
                // links already rewritten to the new id's uploads would then be saved under it.
                fileGroups = ReplaceSnapshot(
                    mapping, snapshotLinks, ChapterFileQualityService.SiteGroup(source),
                    firstSnapshot || firstSinceRestore ? null : listedUpTo ?? decimal.MinValue,
                    removeUnlisted: listing.Complete, folded.Parts,
                    source.ReplacesUploadsInPlace ? replacedUploads : null, waiting.Keys.Select(c => c.Id).ToHashSet());
                if (listing.Releases is { } listed)
                {
                    SourceReleaseCatalogue.Reconcile(db, mapping, releases!, listed, DateTime.UtcNow);
                }

                if (idsBeforeMove is not null)
                {
                    var newIdByOld = new Dictionary<string, string>();
                    foreach (var link in mapping.ChapterLinks)
                    {
                        if (idsBeforeMove.TryGetValue(link.ChapterId, out var before) &&
                            before.Length > 0 && before != link.SourceChapterId)
                        {
                            newIdByOld.TryAdd(before, link.SourceChapterId);
                        }
                    }

                    queueRepoints.Add((mapping.Id, newIdByOld));
                }

                mapping.LastRefresh = DateTime.UtcNow;
                mapping.ChapterSnapshotAt = mapping.LastRefresh;
                // Any successful listing settles a discovered mapping's owed first one.
                mapping.ListingRetryAt = null;
                mapping.LastError = null;
            }
            catch (Exception ex) when (RateLimitDetector.IsRateLimit(ex, out var retryAfter))
            {
                UndoMove(mapping, movedFrom, addedHere, existing, newChapters, index);
                // The source is throttling us, and it doesn't care which subsystem is asking — so
                // back that source's download queue cooldown off too rather than letting it walk
                // into the same 429s seconds later. The sync itself still just records the error
                // and moves on.
                var until = queue.EnterRateLimitCooldown(mapping.SourceName, retryAfter);
                logger.LogWarning(
                    "Rate limited by {Source} during chapter sync of series {SeriesId}; " +
                    "pausing its downloads until {Until:o}",
                    mapping.SourceName, seriesId, until);
                // Not yet keyed, like the rest of LastError; see the property's doc comment. Just
                // the wording (no em dash) and an explicit culture for the time, consistent with
                // every other formatted time/number in the app.
                mapping.LastError =
                    $"Rate limited, downloads paused until {until.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)}";
            }
            catch (Exception ex)
            {
                UndoMove(mapping, movedFrom, addedHere, existing, newChapters, index);
                logger.LogWarning(ex, "Chapter sync failed for {Source} mapping of series {SeriesId}",
                    mapping.SourceName, seriesId);
                mapping.LastError = ex.Message;
            }

            if (fileGroups is not null)
            {
                try
                {
                    await BackfillFileGroupsAsync(mapping.SourceName, fileGroups, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Could not fill in file groups from {Source} for series {SeriesId}",
                        mapping.SourceName, seriesId);
                }
            }
        }

        if (promotedBesideExisting)
        {
            await MergeDuplicatesAsync(existing, reads, ct);
        }

        await DropUnlistedLockedAsync(seriesId, existing, reads, ct);
        await DropRetiredVolumesAsync(seriesId, existing, retired, reads, ct);
        await DropLeftOutAsync(seriesId, existing, strays, "numbered too far past the end", reads, ct);
        await DropLeftOutAsync(seriesId, existing, notices, "that are only notices", reads, ct);
        var delistedWithFiles = MarkDelisted(existing, enabledMappings, listedBefore, withheld);

        // Flag (or clear) cross-source numbering clashes. A clash is always
        // recorded; clearing requires every enabled mapping to have fetched this
        // run, so one temporarily failing source doesn't wipe a real flag.
        // A targeted snapshot fill sees only part of the source layout, so it cannot safely create
        // or clear a cross-source numbering verdict.
        if (mappingIds is null)
        {
            var value = NumberingClashDetector.Format(NumberingClashDetector.Detect(numbersBySource));
            var allFetched = numbersBySource.Count == liveMappings.Count && !anyPartialListing;
            if (value is not null || allFetched)
            {
                if (value != series.NumberingClash)
                {
                    logger.LogInformation("Numbering clash on series {SeriesId}: {Value}", seriesId, value ?? "cleared");
                }

                series.NumberingClash = value;
            }
        }

        if (SeriesIdentity.For(series) != identityBefore)
        {
            // The re-key is immediate SQL, so it shares a transaction with the save that moves the key.
            await using var transaction = db.Database.CurrentTransaction is null
                ? await db.Database.BeginTransactionAsync(ct)
                : null;
            await db.SaveChangesAsync(ct);
            await new SeriesIdentityService(db, NullLogger<SeriesIdentityService>.Instance)
                .RekeyAsync(series, identityBefore, ct);
            if (transaction is not null)
            {
                await transaction.CommitAsync(ct);
            }
        }
        else
        {
            await db.SaveChangesAsync(ct);
        }

        ChapterFoldPreviewService.Invalidate();
        ReleaseOutlookService.Invalidate();

        foreach (var (mappingId, newIdByOld) in queueRepoints)
        {
            await RepointQueuedAsync(mappingId, newIdByOld, ct);
        }

        // What was measured on the old bytes and what the upgrade scan decided about them. A copy the user
        // reverted stays out, and an enqueued one is settled by its download.
        foreach (var replaced in replacedUploads.GroupBy(r => r.MappingId, r => r.ChapterId))
        {
            var chapterIds = replaced.ToList();
            await db.SourceQualitySamples
                .Where(s => s.SourceMappingId == replaced.Key && chapterIds.Contains(s.ChapterId))
                .ExecuteDeleteAsync(ct);
            await db.UpgradeAttempts
                .Where(a => a.SourceMappingId == replaced.Key && chapterIds.Contains(a.ChapterId) &&
                            a.Reason != UpgradeReasons.RevertedByUser && a.Reason != UpgradeReasons.Enqueued)
                .ExecuteDeleteAsync(ct);
        }

        // Only a full sync reschedules. A partial one saw a few mappings, and the job would
        // otherwise treat the whole series as checked.
        if (mappingIds is null)
        {
            await ScheduleNextCheckAsync(series, liveMappings, ct);
        }

        if (newChapters.Count > 0 && animeResumePending is not null)
        {
            await animeResumePending.ApplyAsync(seriesId, ct);
        }

        if (newChapters.Count > 0 && pendingReadImports is not null)
        {
            await pendingReadImports.ApplyAsync(seriesId, ct);
        }

        return (newChapters.Select(c => c.Id).ToList(),
            newChapters.Count > 0 && cbzLinks is not null && existing.Any(Chapter.IsVolumeEntry),
            delistedWithFiles, series.RootFolderId);
    }

    /// <summary>
    /// Chapters a live mapping links whose losing the link would mean something. Links from a source
    /// that only lists a free window, or from a mapping whose language filter just changed (snapshot
    /// voided while its links still describe the old filter), are expected to go.
    /// </summary>
    private HashSet<int> ListedByDelistingMappings(List<Chapter> existing, List<SourceMapping> enabledMappings)
    {
        var delisting = enabledMappings
            .Where(m => !(m.ChapterSnapshotAt is null && m.ChapterLinks.Count > 0))
            .Where(m => sourceRegistry.Find(m.SourceName) is not { } source ||
                        !source.Capabilities.HasFlag(SourceCapabilities.FreeWindowListing))
            .Select(m => m.Id)
            .ToHashSet();
        return WithoutDetectChanges(() => existing
            .Where(c => c.Id != 0 && c.SourceLinks.Any(l =>
                !IsDeleted(l) && delisting.Contains(l.SourceMappingId)))
            .Select(c => c.Id)
            .ToHashSet());
    }

    /// <summary>
    /// Whether this sync removed the link. Read with change detection off (<see cref="WithoutDetectChanges"/>):
    /// every removal here goes through <c>Remove</c>, which sets the state itself, and letting
    /// <c>Entry</c> run its per-entity detection allocated tens of KB per link, hundreds of MB per
    /// sync of a long series.
    /// </summary>
    private bool IsDeleted(ChapterSourceLink link) => db.Entry(link).State == EntityState.Deleted;

    private T WithoutDetectChanges<T>(Func<T> read)
    {
        var tracker = db.ChangeTracker;
        var was = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            return read();
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = was;
        }
    }

    /// <summary>
    /// Stamps <see cref="Chapter.DelistedAt"/> on chapters that lost their last live link in this sync
    /// and clears it on any chapter a live mapping links. Decided once after every mapping has synced,
    /// so a chapter one source dropped and another picked up in the same pass is never stamped.
    /// </summary>
    /// <returns>How many chapters it newly stamped that have a file.</returns>
    /// <param name="withheld">Chapters a source still lists, but only through blocked scanlation groups.</param>
    private int MarkDelisted(
        List<Chapter> existing, List<SourceMapping> enabledMappings, HashSet<int> listedBefore, HashSet<int> withheld)
    {
        var now = DateTime.UtcNow;
        var withFiles = 0;
        var enabledIds = enabledMappings.Select(m => m.Id).ToHashSet();
        var enabledRefs = enabledMappings.ToHashSet(ReferenceEqualityComparer.Instance);
        var live = WithoutDetectChanges(() => existing
            .Where(c => c.Id != 0)
            .Where(c => c.SourceLinks.Any(l =>
                !IsDeleted(l) &&
                ((l.SourceMapping is not null && enabledRefs.Contains(l.SourceMapping)) || enabledIds.Contains(l.SourceMappingId))))
            .ToHashSet(ReferenceEqualityComparer.Instance));
        foreach (var chapter in existing.Where(c => c.Id != 0))
        {
            var linked = live.Contains(chapter);
            if (linked)
            {
                chapter.DelistedAt = null;
            }
            else if (chapter.DelistedAt is null && listedBefore.Contains(chapter.Id) && !withheld.Contains(chapter.Id))
            {
                chapter.DelistedAt = now;
                if (chapter.ChapterFileId is not null)
                {
                    withFiles++;
                }
            }
        }

        if (withFiles > 0)
        {
            logger.LogInformation("{Count} downloaded chapter(s) of series {SeriesId} are no longer listed by any source",
                withFiles, existing[0].SeriesId);
        }

        return withFiles;
    }

    /// <summary>
    /// <see cref="ListAsync"/>, following a series the source moved to a new id
    /// (<see cref="IMovedSeriesSource"/>) once: on a 404 the source is asked where it went, the
    /// mapping takes the new id and the whole list is walked. Links match by number and language, so
    /// chapters, files and reads stay; the walk rewrites each link's source id. Only a mapping that
    /// already links numbered chapters is followed, and the new id is kept only when its list covers
    /// them (<see cref="CoversLinkedChapters"/>), so another work under the same name is refused. When
    /// the new id is refused the original 404 stands. <c>MovedFrom</c> is the old id and URL, for
    /// the caller to put back when the rest of the sync fails.
    /// </summary>
    private async Task<(ChapterListing Listing, (string Id, string Url)? MovedFrom)> ListFollowingMoveAsync(
        ISource source, SourceMapping mapping, Series series, ChapterListingDepth depth, bool freshSnapshot,
        ScanlationGroupPreference groups, Task<ChapterListing>? prefetched, CancellationToken ct)
    {
        try
        {
            return (await ListAsync(source, mapping, depth, freshSnapshot, groups, ct, prefetched), null);
        }
        catch (HttpRequestException notFound) when (notFound.StatusCode == HttpStatusCode.NotFound &&
                                                   source is IMovedSeriesSource moving &&
                                                   NumberedLinks(mapping).Count > 0)
        {
            var moved = await FindMovedAsync(moving, mapping, series, ct);
            if (moved is null)
            {
                throw;
            }

            var movedFrom = (mapping.SourceSeriesId, mapping.Url);
            mapping.SourceSeriesId = moved.SourceSeriesId;
            mapping.Url = moved.Url;
            ChapterListing listing;
            try
            {
                listing = await ListAsync(source, mapping, ChapterListingDepth.Full, freshSnapshot, groups, ct);
            }
            catch (Exception ex) when (ct.IsCancellationRequested || RateLimitDetector.IsRateLimit(ex, out _))
            {
                (mapping.SourceSeriesId, mapping.Url) = movedFrom;
                throw;
            }
            catch (Exception ex)
            {
                (mapping.SourceSeriesId, mapping.Url) = movedFrom;
                logger.LogWarning(ex, "{Source} pointed {Old} at {New}, which did not list; keeping {Old}",
                    mapping.SourceName, movedFrom.SourceSeriesId, moved.SourceSeriesId, movedFrom.SourceSeriesId);
                throw new HttpRequestException(notFound.Message, notFound, HttpStatusCode.NotFound);
            }

            if (!CoversLinkedChapters(mapping, listing.Chapters))
            {
                (mapping.SourceSeriesId, mapping.Url) = movedFrom;
                logger.LogWarning(
                    "{Source} pointed {Old} at {New}, which lists {Count} chapters that do not cover the linked ones; keeping {Old}",
                    mapping.SourceName, movedFrom.SourceSeriesId, moved.SourceSeriesId, listing.Chapters.Count,
                    movedFrom.SourceSeriesId);
                throw new HttpRequestException(notFound.Message, notFound, HttpStatusCode.NotFound);
            }

            logger.LogInformation("{Source} series {Old} moved to {New} (series {SeriesId}); the mapping follows it",
                mapping.SourceName, movedFrom.SourceSeriesId, moved.SourceSeriesId, series.Id);
            return (listing, movedFrom);
        }
    }

    /// <summary>
    /// A move is kept only with the sync that made it, or links would point at the old id's uploads.
    /// Chapters the new id's listing added go with it, since the old id never listed them.
    /// </summary>
    private void UndoMove(SourceMapping mapping, (string Id, string Url)? movedFrom, List<Chapter> added,
        List<Chapter> existing, List<Chapter> newChapters, ChapterMatchIndex index)
    {
        if (movedFrom is not { } from)
        {
            return;
        }

        (mapping.SourceSeriesId, mapping.Url) = from;
        foreach (var chapter in added)
        {
            db.Entry(chapter).State = EntityState.Detached;
            existing.Remove(chapter);
            index.Remove(chapter);
            newChapters.Remove(chapter);
        }
    }

    internal const double MovedCoverage = 0.8;

    private static HashSet<(decimal Number, string Language)> NumberedLinks(SourceMapping mapping) =>
        mapping.ChapterLinks
            .Where(l => l.Chapter is { Number: not null })
            .Select(l => (l.Chapter!.Number!.Value, l.Chapter.Language.ToLowerInvariant()))
            .ToHashSet();

    /// <summary>
    /// Whether <paramref name="listed"/> holds at least <see cref="MovedCoverage"/> of the numbered
    /// chapters the mapping links, by number and language.
    /// </summary>
    internal static bool CoversLinkedChapters(SourceMapping mapping, IReadOnlyList<SourceChapter> listed)
    {
        var linked = NumberedLinks(mapping);
        var now = listed
            .Where(c => c.Number is not null)
            .Select(c => (c.Number!.Value, SourceLanguages.Canonical(c.Language).ToLowerInvariant()))
            .ToHashSet();
        return linked.Count > 0 && linked.Count(now.Contains) >= MovedCoverage * linked.Count;
    }

    private async Task<SourceSeriesResult?> FindMovedAsync(
        IMovedSeriesSource moving, SourceMapping mapping, Series series, CancellationToken ct)
    {
        try
        {
            var moved = await moving.FindMovedSeriesAsync(
                mapping.SourceSeriesId, SourceMatchService.ExternalIdsOf(series), ct);
            return moved is null || string.Equals(moved.SourceSeriesId, mapping.SourceSeriesId, StringComparison.Ordinal)
                ? null
                : moved;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && !RateLimitDetector.IsRateLimit(ex, out _))
        {
            logger.LogWarning(ex, "Looking for where {Source} moved {Id} failed", mapping.SourceName, mapping.SourceSeriesId);
            return null;
        }
    }

    /// <summary>
    /// Points queued rows that still carry a moved mapping's old chapter ids at the new ones. A row
    /// keeps the id it was resolved with, and the old id answers 404, so without this a retry on the
    /// same mapping fails again.
    /// </summary>
    private async Task RepointQueuedAsync(int mappingId, IReadOnlyDictionary<string, string> newIdByOld, CancellationToken ct)
    {
        foreach (var (oldId, newId) in newIdByOld)
        {
            await db.DownloadQueue
                .Where(q => q.SourceMappingId == mappingId && q.SourceChapterId == oldId &&
                            q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled)
                .ExecuteUpdateAsync(u => u.SetProperty(q => q.SourceChapterId, newId), ct);
        }
    }

    /// <summary>
    /// The mapping's listing: only the newest pages when the caller allows it, the source pages
    /// newest first, the mapping already has a snapshot and its whole list was walked within
    /// <see cref="ChapterListingSchedule.FullEvery"/>; the whole list otherwise.
    /// </summary>
    /// <param name="prefetched">The plain listing <see cref="PrefetchListings"/> already asked for.</param>
    private async Task<ChapterListing> ListAsync(
        ISource source, SourceMapping mapping, ChapterListingDepth depth, bool freshSnapshot,
        ScanlationGroupPreference groups, CancellationToken ct,
        Task<ChapterListing>? prefetched = null)
    {
        if (source is IScanlationGroupSource multi)
        {
            var uploads = await multi.ListUploadsAsync(mapping.SourceSeriesId, mapping.LanguageFilter, ct);
            // Read as the resolver reads it, so both keep the same uploads.
            var kept = (await ScanlationGroupSettings.KeptAsync(db, mapping, null, ct)).Ids;
            return new ChapterListing(ScanlationGroupChoice.Pick(uploads, groups, kept), Complete: true,
                ScanlationGroupChoice.Withheld(uploads, groups), uploads);
        }

        if (source is INewestFirstChapterSource newest && listingSchedule is not null &&
            depth == ChapterListingDepth.NewestFirst && !freshSnapshot && mapping.ChapterLinks.Count > 0 &&
            !listingSchedule.FullDue(mapping.Id))
        {
            var newestPages = await newest.ListNewChaptersAsync(mapping.SourceSeriesId, mapping.LanguageFilter,
                KnownChaptersOf(mapping), ct);
            if (newestPages is { Complete: true, Chapters.Count: > 0 })
            {
                listingSchedule.Walked(mapping.Id);
            }

            return newestPages;
        }

        var listing = await (prefetched ?? ListUncachedAsync(source, mapping.SourceSeriesId, mapping.LanguageFilter, ct));
        if (source is INewestFirstChapterSource && listing.Chapters.Count > 0)
        {
            listingSchedule?.Walked(mapping.Id);
        }

        return listing;
    }

    /// <summary>
    /// Starts the plain listing of every live mapping at once, so a series on three sites waits for
    /// the slowest of them rather than for all three in turn. Each source is a different site behind
    /// its own rate limiter, and a series maps a source at most once. Left to the loop: a multi-group
    /// source (its pick reads kept uploads from this context), a newest-first listing (it stops at
    /// links an earlier mapping in the loop may still change), and anything after a move, which lists
    /// again under the new id. Nothing here touches the context.
    /// </summary>
    private Dictionary<int, (ISource Source, Task<ChapterListing> Listing)> PrefetchListings(
        List<SourceMapping> liveMappings, ChapterListingDepth depth, CancellationToken ct)
    {
        var started = new Dictionary<int, (ISource, Task<ChapterListing>)>();
        if (liveMappings.Count < 2)
        {
            return started;
        }

        foreach (var mapping in liveMappings)
        {
            var source = sourceRegistry.Find(mapping.SourceName);
            // A browser source waits for the loop: two Chromium contexts at once cost more memory
            // than the overlap saves.
            if (source is null or IScanlationGroupSource ||
                queue.CooldownRemaining(mapping.SourceName) > TimeSpan.Zero ||
                source.Capabilities.HasFlag(SourceCapabilities.NeedsBrowser) ||
                (source is INewestFirstChapterSource && depth == ChapterListingDepth.NewestFirst))
            {
                continue;
            }

            var listing = ListUncachedAsync(source, mapping.SourceSeriesId, mapping.LanguageFilter, ct);
            // Observed here as well as where the loop awaits it, so a loop cut short by cancellation
            // never leaves a failed listing unobserved.
            _ = listing.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            started[mapping.Id] = (source, listing);
        }

        return started;
    }

    /// <summary>Cancels prefetched listings the sync loop left behind when it ends early.</summary>
    private readonly struct CancelOnDispose(CancellationTokenSource cts) : IDisposable
    {
        public void Dispose() => cts.Cancel();
    }

    // Async so a source that throws before its first await faults the task instead of the prefetch.
    private static async Task<ChapterListing> ListUncachedAsync(
        ISource source, string sourceSeriesId, string? languageFilter, CancellationToken ct) =>
        source is IArchiveReleaseSource archives
            ? await archives.ListWithReleasesAsync(sourceSeriesId, languageFilter, ct)
            : source is INoticeSource posting
            ? await posting.ListWithNoticesAsync(sourceSeriesId, languageFilter, ct)
            : new ChapterListing(await source.ListChaptersAsync(sourceSeriesId, languageFilter, ct), Complete: true);

    internal static KnownChapters KnownChaptersOf(SourceMapping mapping) =>
        new(mapping.ChapterLinks.Where(l => l.SourceChapterId.Length > 0).Select(l => l.SourceChapterId),
            mapping.ChapterLinks.Where(l => l.Chapter is not null)
                .Select(l => (l.Chapter!.Number, l.Volume, l.Chapter.Language)));

    /// <summary>
    /// Sets when <c>RefreshMonitoredSeriesJob</c> next picks this series up. Runs after every full
    /// sync, failed mappings included: the plan comes from the newest chapter, so a source that
    /// keeps failing does not pull the series back onto the fastest tier.
    /// </summary>
    private async Task ScheduleNextCheckAsync(Series series, List<SourceMapping> liveMappings, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var sightings = (await ReleaseSightings.ForSeriesAsync(db, sourceRegistry, [series.Id], ct))
            .GetValueOrDefault(series.Id) ?? [];
        var announced = liveMappings
            .Select(m => m.AnnouncedNextReleaseAt)
            .Where(at => at is { } a && a > now - RefreshSchedule.AnnouncedWatch)
            .Min();
        var adaptive = await appSettings.GetAsync(SettingKeys.MonitoringAdaptiveRefresh, ct) != "false";
        var plan = RefreshSchedule.Plan(now, ReleaseHistory.LastNewChapter(sightings, now), series.Status, announced, adaptive);

        series.LastCheckAt = now;
        series.NextCheckAt = now + plan.Interval;
        await db.SaveChangesAsync(ct);
        ReleaseOutlookService.Invalidate();
    }

    /// <summary>
    /// More arrivals than this in one listing is a source adding its back catalogue, not releasing,
    /// so none of them is stamped.
    /// </summary>
    internal const int MaxArrivalsPerSync = 20;

    /// <param name="arrivalsAbove">
    /// Null on the mapping's first snapshot, when nothing it lists is an arrival. Otherwise a new
    /// link is stamped <see cref="ChapterSourceLink.FirstSeenAt"/> when its chapter is new to the
    /// series or numbered above everything the mapping listed before; an older chapter a source
    /// adds later is not a release.
    /// </param>
    /// <returns>The group each linked chapter's file should carry, by ChapterFile id.</returns>
    /// <param name="removeUnlisted">
    /// False for a listing that stopped at the newest pages: it adds and updates links and removes
    /// none, since the chapters it did not reach are still on the site.
    /// </param>
    /// <param name="replacedUploads">
    /// Set for a source that <see cref="ISource.ReplacesUploadsInPlace"/>: collects the links that name
    /// another upload now, by a new id or by a new upload time under the old one.
    /// </param>
    /// <param name="undecided">Chapters that wait for another source to say which season they are. Their links stay as they were.</param>
    private Dictionary<int, FileUpload> ReplaceSnapshot(
        SourceMapping mapping,
        IReadOnlyDictionary<Chapter, SourceChapter> snapshot,
        string? groupFallback,
        decimal? arrivalsAbove,
        bool removeUnlisted = true,
        IReadOnlyDictionary<string, string>? foldedParts = null,
        List<(int ChapterId, int MappingId)>? replacedUploads = null,
        IReadOnlySet<int>? undecided = null)
    {
        var arrivals = new List<ChapterSourceLink>();
        var fileGroups = new Dictionary<int, FileUpload>();
        var current = mapping.ChapterLinks.ToDictionary(l => l.ChapterId);
        var retainedChapterIds = snapshot.Keys.Where(c => c.Id != 0).Select(c => c.Id).ToHashSet();

        foreach (var stale in mapping.ChapterLinks
                     .Where(l => removeUnlisted && l.ChapterId != 0 && !retainedChapterIds.Contains(l.ChapterId) &&
                                 undecided?.Contains(l.ChapterId) != true)
                     .ToList())
        {
            db.ChapterSourceLinks.Remove(stale);
            mapping.ChapterLinks.Remove(stale);
        }

        foreach (var (chapter, sourceChapter) in snapshot)
        {
            if (chapter.Id == 0 || !current.TryGetValue(chapter.Id, out var link))
            {
                link = new ChapterSourceLink { Chapter = chapter, SourceMapping = mapping };
                db.ChapterSourceLinks.Add(link);
                if (arrivalsAbove is { } above && (chapter.Id == 0 || chapter.Number > above))
                {
                    arrivals.Add(link);
                }
            }

            var sameUpload = link.SourceChapterId == sourceChapter.SourceChapterId;
            var otherUpload = !sameUpload && !string.IsNullOrEmpty(link.SourceChapterId);
            if (replacedUploads is not null)
            {
                sameUpload = sameUpload && (link.ReleaseDate is not { } uploaded ||
                                            sourceChapter.ReleaseDate is not { } reuploaded || uploaded == reuploaded);
                if (!sameUpload && current.ContainsKey(chapter.Id))
                {
                    replacedUploads.Add((chapter.Id, mapping.Id));
                }
            }

            link.SourceChapterId = sourceChapter.SourceChapterId;
            link.NumberRaw = sourceChapter.NumberRaw;
            link.Volume = sourceChapter.Volume;
            link.Title = sourceChapter.Title;
            link.ReleaseDate = sourceChapter.ReleaseDate;
            link.Group = sourceChapter.Group ?? groupFallback;
            link.Url = sourceChapter.Url;
            // A count ChapterPageCountService fetched stays while the source lists the same upload.
            link.PageCount = sourceChapter.PageCount ?? (sameUpload ? link.PageCount : null);
            link.PageHashes = sameUpload ? link.PageHashes : null;
            link.StripHashes = sameUpload ? link.StripHashes : null;
            link.Parts = foldedParts?.GetValueOrDefault(sourceChapter.SourceChapterId);
            if (chapter.ChapterFileId is { } fileId && link.Group is { } group)
            {
                fileGroups.TryAdd(fileId, new FileUpload(group, link.SourceChapterId, otherUpload));
            }
        }

        if (arrivals.Count <= MaxArrivalsPerSync)
        {
            var seenAt = DateTime.UtcNow;
            foreach (var link in arrivals)
            {
                link.FirstSeenAt = seenAt;
            }
        }

        return fileGroups;
    }

    /// <summary>
    /// A file downloaded before its link recorded a group has none of its own. Fills it in from
    /// the link, for files that came from this same source only, and not from another upload than
    /// the one the link names now.
    /// </summary>
    private async Task BackfillFileGroupsAsync(
        string sourceName, Dictionary<int, FileUpload> fileGroups, CancellationToken ct)
    {
        if (fileGroups.Count == 0)
        {
            return;
        }

        var ids = fileGroups.Keys.ToList();
        var files = await db.ChapterFiles
            .Where(f => ids.Contains(f.Id) && f.SourceName == sourceName && f.Group == null)
            .ToListAsync(ct);
        foreach (var file in files)
        {
            var upload = fileGroups[file.Id];
            if (file.SourceChapterId is { } from ? from == upload.SourceChapterId : !upload.Replaced)
            {
                file.Group = upload.Group;
            }
        }
    }

    /// <summary>What a chapter's link names after a sync. <c>Replaced</c>: it named another upload before.</summary>
    private sealed record FileUpload(string Group, string SourceChapterId, bool Replaced);

    /// <summary>
    /// The one-shot this same upload made under the title it still has, for a source whose titles hold more
    /// than the label ("第6章 - The Crossing"), which <see cref="PromotableOneShot"/> compares.
    /// </summary>
    private static Chapter? OwnOneShot(IReadOnlyList<Chapter> unnumbered, SourceChapter sc, SourceMapping mapping) =>
        sc.Number is null || sc.SourceChapterId.Length == 0 || string.IsNullOrWhiteSpace(sc.Title)
            ? null
            : unnumbered.FirstOrDefault(c =>
                c.Number is null && c.IsOneShot && c.EditedAt is null &&
                SourceLanguages.Same(c.Language, sc.Language) &&
                string.Equals(c.Title?.Trim(), sc.Title.Trim(), StringComparison.OrdinalIgnoreCase) &&
                c.SourceLinks.Any(l => l.SourceMappingId == mapping.Id && l.SourceChapterId == sc.SourceChapterId));

    /// <summary>The stored title is the listed one with its HTML entities still in it.</summary>
    private static bool IsDecoded(string? stored, string? listed) =>
        stored is not null && listed is not null && stored != listed && WebUtility.HtmlDecode(stored).Trim() == listed;

    /// <summary>
    /// A one-shot stored under this listing's label as its title, now that the label parses to a
    /// number. Promoting it keeps its file and reads rather than adding a second row beside it. Several
    /// listings can share a label ("(1r0n)", then "(1r0n) (2)"), so the row this upload made comes first
    /// and one that another listed chapter of this mapping made is never taken.
    /// </summary>
    /// <param name="unnumbered">The series' chapters with no number, in sync order.</param>
    private static Chapter? PromotableOneShot(
        IReadOnlyList<Chapter> unnumbered, SourceChapter sc, SourceMapping mapping, IReadOnlySet<string> listedIds)
    {
        if (sc.Number is null || string.IsNullOrWhiteSpace(sc.NumberRaw))
        {
            return null;
        }

        var label = sc.NumberRaw.Trim();
        string? LinkedId(Chapter c) => c.SourceLinks.FirstOrDefault(l => l.SourceMappingId == mapping.Id)?.SourceChapterId;
        bool Titled(Chapter c, string? title) =>
            c.Number is null &&
            c.IsOneShot &&
            c.EditedAt is null &&
            SourceLanguages.Same(c.Language, sc.Language) &&
            string.Equals(title, label, StringComparison.OrdinalIgnoreCase);

        return unnumbered.FirstOrDefault(c =>
                   sc.SourceChapterId.Length > 0 && LinkedId(c) == sc.SourceChapterId &&
                   (Titled(c, c.Title?.Trim()) || Titled(c, RepeatSuffix().Replace(c.Title?.Trim() ?? "", ""))))
               ?? unnumbered.FirstOrDefault(c =>
                   Titled(c, c.Title?.Trim()) &&
                   (LinkedId(c) is not { Length: > 0 } id || id == sc.SourceChapterId || !listedIds.Contains(id)));
    }

    /// <summary>
    /// A one-shot stored before untitled chapters took their label as a title. Adopting it keeps its
    /// file rather than downloading the same chapter again under the label. One already linked to a
    /// different listing of this mapping belongs to that listing, not this one.
    /// </summary>
    private static Chapter? UntitledOneShot(IReadOnlyList<Chapter> unnumbered, SourceChapter sc, SourceMapping mapping)
    {
        if (sc.Number is not null || sc.Title is null ||
            !string.Equals(sc.Title, sc.NumberRaw?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var untitled = unnumbered
            .Where(c => c.Number is null && c.IsOneShot && c.Title is null && SourceLanguages.Same(c.Language, sc.Language))
            .ToList();
        string? LinkedId(Chapter c) =>
            c.SourceLinks.FirstOrDefault(l => l.SourceMappingId == mapping.Id)?.SourceChapterId;

        return untitled.FirstOrDefault(c => LinkedId(c) == sc.SourceChapterId)
               ?? untitled.FirstOrDefault(c => LinkedId(c) is null);
    }

    /// <summary>
    /// The row of an unnumbered listing: the one its own upload made, else the first with its title that no
    /// other listed chapter of this mapping has. The title alone would give every "Bonus" of a series one row.
    /// </summary>
    private static Chapter? UnnumberedMatch(
        IReadOnlyList<Chapter> unnumbered, SourceChapter sc, SourceMapping mapping, IReadOnlySet<string> listedIds,
        Dictionary<Chapter, SourceChapter> taken, IReadOnlySet<Chapter> held)
    {
        sc = ChapterIdentity.Labelled(sc);
        string? LinkedId(Chapter c) => c.SourceLinks.FirstOrDefault(l => l.SourceMappingId == mapping.Id)?.SourceChapterId;
        // Decoded, for rows stored before their source decoded its titles.
        static string Base(string? title) => RepeatSuffix().Replace(WebUtility.HtmlDecode(title)?.Trim() ?? "", "");

        var open = unnumbered
            .Where(c => !taken.ContainsKey(c) && !held.Contains(c) && c.IsOneShot && SourceLanguages.Same(c.Language, sc.Language))
            .ToList();
        return open.FirstOrDefault(c => sc.SourceChapterId.Length > 0 && LinkedId(c) == sc.SourceChapterId &&
                                        string.Equals(Base(c.Title), Base(sc.Title), StringComparison.OrdinalIgnoreCase))
               ?? open.FirstOrDefault(c => ChapterIdentity.Matches(c, sc) &&
                                           (LinkedId(c) is not { Length: > 0 } id || id == sc.SourceChapterId || !listedIds.Contains(id)));
    }

    /// <summary>What <see cref="SourceChapterList"/> adds to a title listed more than once.</summary>
    [GeneratedRegex(@" \(\d+\)$")]
    private static partial Regex RepeatSuffix();

    /// <summary>
    /// The chapter this same upload was listed as before the source corrected its volume, moved to the new
    /// volume. Without it the chapter is added, and downloaded, a second time. The volume stays when another
    /// source lists the chapter too, or the two would move it back and forth.
    /// </summary>
    private static Chapter? MovedVolume(SourceChapter sc, SourceMapping mapping, Dictionary<Chapter, SourceChapter> taken)
    {
        if (sc.Number is null || sc.Volume is null || sc.SourceChapterId.Length == 0)
        {
            return null;
        }

        var chapter = mapping.ChapterLinks.FirstOrDefault(l => l.SourceChapterId == sc.SourceChapterId)?.Chapter;
        if (chapter is null || chapter.EditedAt is not null || chapter.Number != sc.Number || taken.ContainsKey(chapter) ||
            !SourceLanguages.Same(chapter.Language, sc.Language))
        {
            return null;
        }

        if (chapter.SourceLinks.All(l => l.SourceMappingId == mapping.Id))
        {
            chapter.Volume = sc.Volume;
        }

        return chapter;
    }

    /// <summary>
    /// Gives a chapter stored without a volume the season its file was downloaded from, now that the source's
    /// seasons are told apart. By number alone it would become season 1's, with another season's pages in it.
    /// The file names its upload. One downloaded before files did is the newest season out at the time, if the
    /// link shows that this source's newest was the one taken. Neither says anything about a file that was
    /// replaced outside Maki. Reads and notes stay with the file.
    /// </summary>
    private async Task PlaceFilesBySeasonAsync(
        Series series, List<Chapter> existing, IReadOnlyList<SourceChapter> listed, SourceMapping mapping, CancellationToken ct)
    {
        var seasons = listed
            .Where(c => c.Number is not null && c.Volume is not null)
            .GroupBy(c => (c.Number!.Value, SourceLanguages.Canonical(c.Language)))
            .Where(g => g.Select(c => c.Volume).Distinct().Count() > 1)
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.Volume).ToList());
        if (seasons.Count == 0)
        {
            return;
        }

        var rows = existing
            .Where(c => c is { Number: not null, Volume: null, EditedAt: null, ChapterFileId: not null })
            .Select(c => (Chapter: c, Uploads: seasons.GetValueOrDefault((c.Number!.Value, SourceLanguages.Canonical(c.Language)))))
            .Where(x => x.Uploads is not null)
            .ToList();
        if (rows.Count == 0)
        {
            return;
        }

        var fileIds = rows.Select(x => x.Chapter.ChapterFileId!.Value).ToList();
        var files = await db.ChapterFiles.AsNoTracking()
            .Where(f => fileIds.Contains(f.Id) && f.SourceName != null)
            .Select(f => new { f.Id, f.SourceName, f.SourceChapterId, f.DateAdded, f.ReplacedAtUtc, f.RelativePath, f.Size })
            .ToDictionaryAsync(f => f.Id, ct);
        var root = await db.RootFolders.Where(r => r.Id == series.RootFolderId).Select(r => r.Path).FirstOrDefaultAsync(ct);
        var datesKnown = sourceRegistry.Find(mapping.SourceName)?.ReleaseDatesAreReliable == true;
        foreach (var (chapter, uploads) in rows)
        {
            if (!files.TryGetValue(chapter.ChapterFileId!.Value, out var file) ||
                !string.Equals(file.SourceName, mapping.SourceName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            SourceChapter? from;
            if (!string.IsNullOrEmpty(file.SourceChapterId))
            {
                from = uploads!.FirstOrDefault(u => u.SourceChapterId == file.SourceChapterId);
            }
            else
            {
                var linked = chapter.SourceLinks.FirstOrDefault(l => l.SourceMappingId == mapping.Id)?.SourceChapterId;
                // A date without a time may be any hour of that day, so the file is not known to be from after it.
                from = !datesKnown || file.ReplacedAtUtc is not null || uploads![^1].SourceChapterId != linked ||
                       uploads.Any(u => u.ReleaseDate is not { } at ||
                                        (at.TimeOfDay == TimeSpan.Zero && at.Date == file.DateAdded.Date))
                    ? null
                    : uploads.LastOrDefault(u => u.ReleaseDate <= file.DateAdded);
            }

            if (from is not null && !ReplacedOnDisk(root, file.RelativePath, file.Size) && !existing.Any(c => !ReferenceEquals(c, chapter) && c.Number == chapter.Number &&
                                                       c.Volume == from.Volume && SourceLanguages.Same(c.Language, chapter.Language)))
            {
                chapter.Volume = from.Volume;
            }
        }
    }

    /// <summary>Whether another file took this one's place and no rescan has seen it yet.</summary>
    private static bool ReplacedOnDisk(string? root, string relativePath, long size)
    {
        if (root is null || LibraryPaths.Resolve(root, relativePath) is not { } path)
        {
            return false;
        }

        try
        {
            var file = new FileInfo(path);
            return file.Exists && file.Length != size;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// How much longer than the series' other sources one may have failed and still be waited for to say which
    /// season its files are. Not counted from today: Maki itself may have been off.
    /// </summary>
    private static readonly TimeSpan SeasonWait = TimeSpan.FromDays(30);

    /// <summary>
    /// The chapters with a file but no volume that <paramref name="listed"/> would give one, where their number can be
    /// several seasons, while the source the file came from, which each is returned with, has not been listed in
    /// this sync: it comes later, failed, is cooling down, or was not asked. Several seasons are what the listing
    /// has, or what the file's source called its newest upload ("S3 - Chapter 1") when it listed them under one number.
    /// </summary>
    private async Task<Dictionary<Chapter, string>> AwaitingSeasonAsync(
        List<Chapter> existing, IReadOnlyList<SourceChapter> listed, SourceMapping mapping,
        List<SourceMapping> enabledMappings, HashSet<int> answered, HashSet<SourceMapping> upcoming,
        DateTime? lastActive, CancellationToken ct)
    {
        var since = lastActive - SeasonWait;
        var awaited = enabledMappings
            .Where(m => m.Id != mapping.Id && !answered.Contains(m.Id) && (m.LastRefresh > since || upcoming.Contains(m)) &&
                        !string.Equals(m.SourceName, mapping.SourceName, StringComparison.OrdinalIgnoreCase) &&
                        sourceRegistry.Find(m.SourceName) is not null)
            .ToList();
        if (awaited.Count == 0)
        {
            return [];
        }

        var withVolume = listed.Where(c => c.Number is not null && c.Volume is not null)
            .Select(c => (c.Number!.Value, SourceLanguages.Canonical(c.Language)))
            .ToHashSet();
        var several = listed.Select(c => (c.Number, c.Volume, c.Language))
            .Concat(existing.Select(c => (c.Number, c.Volume, c.Language)))
            .Where(c => c.Number is not null && c.Volume is not null)
            .GroupBy(c => (c.Number!.Value, SourceLanguages.Canonical(c.Language)))
            .Where(g => g.Select(c => c.Volume).Distinct().Count() > 1)
            .Select(g => g.Key)
            .ToHashSet();
        var awaitedIds = awaited.Select(m => m.Id).ToHashSet();
        var rows = existing
            .Where(c => c is { Id: not 0, Number: not null, Volume: null, EditedAt: null, ChapterFileId: not null })
            .Select(c => (Chapter: c, Key: (c.Number!.Value, SourceLanguages.Canonical(c.Language))))
            .Where(x => several.Contains(x.Key) ||
                        (withVolume.Contains(x.Key) && x.Chapter.SourceLinks.Any(l => awaitedIds.Contains(l.SourceMappingId) &&
                            !string.IsNullOrWhiteSpace(l.NumberRaw) && ChapterNumberParser.Parse(l.NumberRaw).Volume is not null)))
            .Select(x => x.Chapter)
            .ToList();
        if (rows.Count == 0)
        {
            return [];
        }

        var fileIds = rows.Select(c => c.ChapterFileId!.Value).ToList();
        var sources = await db.ChapterFiles.AsNoTracking()
            .Where(f => fileIds.Contains(f.Id) && f.SourceName != null)
            .ToDictionaryAsync(f => f.Id, f => f.SourceName, ct);
        var names = awaited.Select(m => m.SourceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return rows.Where(c => sources.TryGetValue(c.ChapterFileId!.Value, out var from) && names.Contains(from))
            .ToDictionary(c => c, c => sources[c.ChapterFileId!.Value]);
    }

    /// <summary>
    /// Which listed chapters each renumbered chapter stands for on this mapping: the one its link
    /// names by upload id, else the one listed under the number and volume the link recorded, plus any
    /// second upload listed under the same number and volume as a claimed one. A source that numbers a
    /// series its own way (restarting at 1 each volume) keeps landing on the row the user renumbered
    /// instead of on a row with the source's number. An upload id another row's link names is that
    /// row's, so the number fallback never takes it.
    /// </summary>
    internal static Dictionary<SourceChapter, Chapter> EditedClaims(
        IEnumerable<Chapter> existing, IReadOnlyList<SourceChapter> listed, int mappingId)
    {
        var claims = new Dictionary<SourceChapter, Chapter>(ReferenceEqualityComparer.Instance);
        var rows = existing.ToList();
        var edited = rows
            .Where(c => c.EditedAt is not null)
            .Select(c => (Chapter: c, Link: c.SourceLinks.FirstOrDefault(l => l.SourceMappingId == mappingId)))
            .Where(x => x.Link is not null)
            .Select(x => (x.Chapter, Link: x.Link!))
            .ToList();
        if (edited.Count == 0)
        {
            return claims;
        }

        var linkedIds = TakenIds(rows, mappingId);
        bool Open(SourceChapter sc, Chapter chapter) =>
            !claims.ContainsKey(sc) && SourceLanguages.Same(chapter.Language, sc.Language);

        foreach (var (chapter, link) in edited.Where(x => x.Link.SourceChapterId.Length > 0))
        {
            if (listed.FirstOrDefault(sc => Open(sc, chapter) && sc.SourceChapterId == link.SourceChapterId) is { } hit)
            {
                claims[hit] = chapter;
            }
        }

        foreach (var (chapter, link) in edited.Where(x => !claims.ContainsValue(x.Chapter)))
        {
            if (listed.FirstOrDefault(sc => Open(sc, chapter) && !linkedIds.Contains(sc.SourceChapterId) &&
                                            ListedAs(link, sc)) is { } hit)
            {
                claims[hit] = chapter;
            }
        }

        foreach (var sc in listed.Where(sc => !claims.ContainsKey(sc) && !linkedIds.Contains(sc.SourceChapterId)))
        {
            var twin = claims.FirstOrDefault(c =>
                c.Key.Number == sc.Number && c.Key.Volume == sc.Volume &&
                SourceLanguages.Same(c.Key.Language, sc.Language));
            if (twin.Value is not null)
            {
                claims[sc] = twin.Value;
            }
        }

        return claims;
    }

    /// <summary>The upload ids the links of <paramref name="mappingId"/> name.</summary>
    internal static HashSet<string> TakenIds(IEnumerable<Chapter> rows, int mappingId) =>
        rows.SelectMany(c => c.SourceLinks)
            .Where(l => l.SourceMappingId == mappingId && l.SourceChapterId.Length > 0)
            .Select(l => l.SourceChapterId)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Whether <paramref name="sc"/> carries the number and volume <paramref name="link"/> recorded, or,
    /// for an unnumbered entry the link recorded with no label, its title and volume.
    /// </summary>
    internal static bool ListedAs(ChapterSourceLink link, SourceChapter sc) =>
        link.Volume == sc.Volume &&
        (!string.IsNullOrWhiteSpace(link.NumberRaw)
            ? string.Equals(link.NumberRaw.Trim(), sc.NumberRaw?.Trim(), StringComparison.OrdinalIgnoreCase)
            : sc.Number is null && !string.IsNullOrWhiteSpace(link.Title) &&
              string.Equals(link.Title.Trim(), sc.Title?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Merges rows sharing a number and language, for a caller already holding the series lock
    /// (a renumber that lands a chapter on another row's number). Saves. Returns the label of an
    /// <paramref name="editedIds"/> row still sharing its number with another row (both read by one
    /// reader, or the other row downloading), or null when every such row merged.
    /// </summary>
    public async Task<string?> HealDuplicatesUnderLockAsync(
        int seriesId, IReadOnlyCollection<int> editedIds, CancellationToken ct)
    {
        var existing = await db.Chapters
            .Where(c => c.SeriesId == seriesId)
            .Include(c => c.SourceLinks)
            .ToListAsync(ct);
        await MergeDuplicatesAsync(existing, new ReadRows(db, seriesId), ct);
        await db.SaveChangesAsync(ct);

        var left = existing.FirstOrDefault(c =>
            editedIds.Contains(c.Id) && c.Number is not null &&
            existing.Any(o => !ReferenceEquals(o, c) && o.Number == c.Number &&
                              SourceLanguages.Same(o.Language, c.Language) &&
                              (o.Volume is null || c.Volume is null || o.Volume == c.Volume)));
        return left is null ? null : Maki.Core.Reading.ChapterLabel.For(left);
    }

    /// <summary>
    /// Heals duplicates created before volume became a wildcard in matching:
    /// the same chapter synced once with a volume ("Vol.4 Ch.27") and once
    /// without ("Ch.27"). Keeps the richest copy and deletes the rest.
    /// </summary>
    private async Task MergeDuplicatesAsync(List<Chapter> existing, ReadRows reads, CancellationToken ct)
    {
        var groups = existing
            .Where(c => c.Number is not null)
            .GroupBy(c => (c.Number, Language: SourceLanguages.Canonical(c.Language)))
            .Where(g => g.Count() > 1)
            .ToList();
        if (groups.Count == 0)
        {
            return;
        }

        // Deleting a row cascades to its queue rows, so a worker downloading it would lose the row under it.
        var ids = groups.SelectMany(g => g).Where(c => c.Id != 0).Select(c => (int?)c.Id).ToList();
        var downloading = (await db.DownloadQueue.IgnoreQueryFilters()
                .Where(q => ids.Contains(q.ActiveChapterId))
                .Select(q => q.ActiveChapterId!.Value)
                .ToListAsync(ct))
            .ToHashSet();

        foreach (var group in groups)
        {
            // Two different explicit volumes means per-volume numbering, not a duplicate.
            if (group.Select(c => c.Volume).OfType<int>().Distinct().Count() > 1)
            {
                continue;
            }

            // A renumbered row beside a row one of the same mapping's listings landed on: two chapters of
            // that source sharing a number until the user renumbers the other one too.
            if (group.Any(c => c.EditedAt is not null) && SharesMapping(group))
            {
                continue;
            }

            // Persisted rows before new ones: progress can only move onto a row that has an id.
            var keeper = group
                .OrderByDescending(c => c.ChapterFileId != null)
                .ThenByDescending(c => c.Id != 0)
                .ThenByDescending(c => c.Volume != null)
                .ThenBy(c => c.Id)
                .First();

            var merged = 0;
            foreach (var dup in group.Where(c => !ReferenceEquals(c, keeper)))
            {
                if (downloading.Contains(dup.Id))
                {
                    logger.LogInformation(
                        "Kept duplicate row {DupId} of chapter {Number} in series {SeriesId} until its download settles",
                        dup.Id, keeper.Number, keeper.SeriesId);
                    continue;
                }

                // The keeper holds one file and one progress row per reader, so a duplicate with a
                // second file or a second read of its own stays rather than losing it.
                if (!await reads.CanMergeAsync(keeper, dup, ct))
                {
                    logger.LogWarning(
                        "Kept duplicate row {DupId} ({DupLanguage}) of chapter {Number} in series {SeriesId}: its file or progress cannot move to row {KeeperId} ({KeeperLanguage})",
                        dup.Id, dup.Language, keeper.Number, keeper.SeriesId, keeper.Id, keeper.Language);
                    continue;
                }

                if (dup.EditedAt is not null && keeper.EditedAt is null)
                {
                    // The row the user numbered lost the keeper pick (the other holds the file): what
                    // they set goes with it, cleared values included, rather than the other row's.
                    keeper.NumberRaw = dup.NumberRaw;
                    keeper.Volume = dup.Volume;
                    keeper.Title = dup.Title;
                    keeper.EditedAt = dup.EditedAt;
                }
                else if (keeper.EditedAt is null)
                {
                    keeper.Volume ??= dup.Volume;
                    var dupTitle = ChapterTitles.Meaningful(dup);
                    if (ChapterTitles.IsJunk(keeper.Number, keeper.IsOneShot, keeper.Title))
                    {
                        keeper.Title = dupTitle;
                    }
                    else
                    {
                        keeper.Title ??= dupTitle;
                    }
                }

                keeper.ReleaseDate ??= dup.ReleaseDate;
                keeper.ChapterFileId ??= dup.ChapterFileId;
                if (keeper.FileRemovedAt is null)
                {
                    keeper.FileRemovedAt = dup.FileRemovedAt;
                    keeper.FileAutoRemoved = dup.FileAutoRemoved;
                }

                keeper.DelistedAt ??= dup.DelistedAt;

                keeper.Wanted |= dup.Wanted;
                await reads.MoveAsync(dup, keeper, ct);

                foreach (var link in dup.SourceLinks.ToList())
                {
                    var existingLink = keeper.SourceLinks
                        .FirstOrDefault(l => l.SourceMappingId == link.SourceMappingId);
                    if (existingLink is null)
                    {
                        var replacement = new ChapterSourceLink
                        {
                            Chapter = keeper,
                            SourceMappingId = link.SourceMappingId,
                            SourceMapping = link.SourceMapping,
                            SourceChapterId = link.SourceChapterId,
                            NumberRaw = link.NumberRaw,
                            Volume = link.Volume,
                            Title = link.Title,
                            ReleaseDate = link.ReleaseDate,
                            Group = link.Group,
                            Url = link.Url,
                            PageCount = link.PageCount,
                            PageHashes = link.PageHashes,
                            StripHashes = link.StripHashes,
                            Parts = link.Parts,
                            FirstSeenAt = link.FirstSeenAt
                        };
                        db.ChapterSourceLinks.Add(replacement);
                    }

                    db.ChapterSourceLinks.Remove(link);
                }

                existing.Remove(dup);
                db.Chapters.Remove(dup);
                merged++;
            }

            if (merged > 0)
            {
                keeper.Language = SourceLanguages.Canonical(keeper.Language);
                logger.LogInformation("Merged {Count} duplicate row(s) of chapter {Number} in series {SeriesId}",
                    merged, keeper.Number, keeper.SeriesId);
            }
        }
    }

    private bool SharesMapping(IEnumerable<Chapter> rows) =>
        rows.SelectMany(c => c.SourceLinks
                .Where(l => db.Entry(l).State != EntityState.Deleted)
                .Select(l => l.SourceMappingId)
                .Distinct())
            .GroupBy(id => id)
            .Any(g => g.Count() > 1);

    /// <summary>
    /// Locked and preview rows synced before sources stopped listing them (Suwayomi's 🔒, 💴 and
    /// "(Preview)" labels). Once no source links one, it can never be fetched and only inflates the
    /// series' chapter count. A row with a file, a removed file, a reader, a note or a live download stays.
    /// </summary>
    private async Task DropUnlistedLockedAsync(int seriesId, List<Chapter> existing, ReadRows reads, CancellationToken ct)
    {
        var candidates = WithoutDetectChanges(() => existing
            .Where(c => c.Id != 0 && c.ChapterFileId is null && c.FileRemovedAt is null &&
                        ChapterAccessReader.Of(c.NumberRaw) != ChapterAccess.Free &&
                        c.SourceLinks.All(IsDeleted))
            .ToList());
        var dropped = await DropUntouchedAsync(existing, candidates, reads, ct);
        if (dropped > 0)
        {
            logger.LogInformation("Removed {Count} locked or preview chapter(s) no source lists from series {SeriesId}",
                dropped, seriesId);
        }
    }

    /// <summary>
    /// Volume entries a source listed before its archives became releases (<see cref="SourceRelease"/>). One
    /// nobody asked for, edited, downloaded or read only stands in for the archive, so it goes.
    /// </summary>
    private async Task DropRetiredVolumesAsync(
        int seriesId, List<Chapter> existing, HashSet<int> retired, ReadRows reads, CancellationToken ct)
    {
        if (retired.Count == 0)
        {
            return;
        }

        var candidates = WithoutDetectChanges(() => existing
            .Where(c => retired.Contains(c.Id) && !c.Wanted && c.EditedAt is null &&
                        c.ChapterFileId is null && c.FileRemovedAt is null && c.SourceLinks.All(IsDeleted))
            .ToList());
        var dropped = await DropUntouchedAsync(existing, candidates, reads, ct);
        if (dropped > 0)
        {
            logger.LogInformation("Removed {Count} volume placeholder(s) from series {SeriesId}; the archives are releases now",
                dropped, seriesId);
        }
    }

    /// <summary>
    /// Rows synced before the stray limit left their numbers out (<see cref="StrayChapters"/>), or before their
    /// source told notices from chapters (<see cref="INoticeSource"/>). One with a
    /// file, a removed file, a reader or a live download stays, and so does one another source links.
    /// </summary>
    private async Task DropLeftOutAsync(
        int seriesId, List<Chapter> existing, HashSet<int> leftOut, string why, ReadRows reads, CancellationToken ct)
    {
        if (leftOut.Count == 0)
        {
            return;
        }

        var candidates = WithoutDetectChanges(() => existing
            .Where(c => leftOut.Contains(c.Id) && c.EditedAt is null &&
                        c.ChapterFileId is null && c.FileRemovedAt is null && c.SourceLinks.All(IsDeleted))
            .ToList());
        var dropped = await DropUntouchedAsync(existing, candidates, reads, ct);
        if (dropped > 0)
        {
            logger.LogInformation("Removed {Count} chapter(s) {Why} from series {SeriesId}", dropped, why, seriesId);
        }
    }

    /// <summary><see cref="SettingKeys.MonitoringStrayChapterLimit"/>; 0 means every listed chapter is kept.</summary>
    internal static async Task<int> StrayChapterLimitAsync(IAppSettings settings, CancellationToken ct) =>
        int.TryParse(await settings.GetAsync(SettingKeys.MonitoringStrayChapterLimit, ct),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit) && limit >= 0
            ? limit
            : StrayChapters.DefaultLimit;

    /// <summary>Removes the candidates that have no live download and nothing a reader left on them.</summary>
    private async Task<int> DropUntouchedAsync(
        List<Chapter> existing, List<Chapter> candidates, ReadRows reads, CancellationToken ct)
    {
        if (candidates.Count == 0)
        {
            return 0;
        }

        var ids = candidates.Select(c => (int?)c.Id).ToList();
        var downloading = await db.DownloadQueue.IgnoreQueryFilters()
            .Where(q => ids.Contains(q.ActiveChapterId))
            .Select(q => q.ActiveChapterId!.Value)
            .ToListAsync(ct);

        var dropped = 0;
        foreach (var chapter in candidates.Where(c => !downloading.Contains(c.Id)))
        {
            if (await reads.HasReadsAsync(chapter, ct))
            {
                continue;
            }

            existing.Remove(chapter);
            db.Chapters.Remove(chapter);
            dropped++;
        }

        return dropped;
    }

    /// <summary>
    /// The sync's chapters by number. A numbered listing can only match a row with the same number,
    /// so each one compares against that number's few rows instead of every chapter of the series,
    /// which made a long series' sync quadratic. Answers what a first-match scan over
    /// <c>existing</c> answered: the earliest matching row in that list's order, kept as a sequence
    /// number because a promoted one-shot joins its number's rows out of order. The sync keeps it
    /// in step with <c>existing</c> through <see cref="Add"/>, <see cref="Remove"/> and
    /// <see cref="Numbered"/>; between merges nothing else changes a number.
    /// </summary>
    internal sealed class ChapterMatchIndex
    {
        private readonly Dictionary<Chapter, int> _order = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<decimal, List<Chapter>> _byNumber = [];
        private readonly List<Chapter> _unnumbered = [];
        private int _next;

        public ChapterMatchIndex(IEnumerable<Chapter> chapters)
        {
            foreach (var chapter in chapters)
            {
                Add(chapter);
            }
        }

        /// <summary>The chapters with no number, in sync order.</summary>
        public IReadOnlyList<Chapter> Unnumbered => _unnumbered;

        public void Add(Chapter chapter)
        {
            _order[chapter] = _next++;
            Place(chapter);
        }

        public void Remove(Chapter chapter)
        {
            if (!_order.Remove(chapter))
            {
                return;
            }

            if (chapter.Number is { } number && _byNumber.TryGetValue(number, out var rows))
            {
                rows.Remove(chapter);
            }
            else
            {
                _unnumbered.Remove(chapter);
            }
        }

        /// <summary>A one-shot the sync just gave a number.</summary>
        public void Numbered(Chapter chapter)
        {
            if (_unnumbered.Remove(chapter))
            {
                Place(chapter);
            }
        }

        /// <summary>
        /// The first chapter <see cref="ChapterIdentity.Matches"/> pairs with <paramref name="listed"/>.
        /// An unnumbered listing matches by title, so it scans <paramref name="existing"/> as before.
        /// </summary>
        /// <param name="skip">Rows only their own link may match, such as the renumbered ones a mapping links.</param>
        public Chapter? FirstMatch(SourceChapter listed, List<Chapter> existing, bool persistedOnly = false,
            IReadOnlySet<Chapter>? skip = null)
        {
            listed = ChapterIdentity.Labelled(listed);
            if (listed.Number is not { } number)
            {
                return existing.FirstOrDefault(c =>
                    (!persistedOnly || c.Id != 0) && skip?.Contains(c) != true && ChapterIdentity.Matches(c, listed));
            }

            if (!_byNumber.TryGetValue(number, out var rows))
            {
                return null;
            }

            Chapter? first = null;
            var firstOrder = int.MaxValue;
            foreach (var chapter in rows)
            {
                if ((!persistedOnly || chapter.Id != 0) && skip?.Contains(chapter) != true && _order[chapter] < firstOrder &&
                    ChapterIdentity.Matches(chapter, listed))
                {
                    first = chapter;
                    firstOrder = _order[chapter];
                }
            }

            return first;
        }

        private void Place(Chapter chapter)
        {
            if (chapter.Number is { } number)
            {
                if (!_byNumber.TryGetValue(number, out var rows))
                {
                    _byNumber[number] = rows = [];
                }

                rows.Add(chapter);
            }
            else
            {
                _unnumbered.Add(chapter);
            }
        }
    }

    /// <summary>
    /// Every reader's progress, bookmarks and notes on the series, loaded only once a merge needs them.
    /// Unfiltered, since a sync started from one user's request must not drop another user's reads.
    /// </summary>
    private sealed class ReadRows(MakiDbContext db, int seriesId)
    {
        private List<ChapterProgress>? _progress;
        private List<ReaderBookmark>? _bookmarks;
        private List<ChapterNote>? _notes;

        /// <summary>Whether one row can absorb the other without dropping a file or a reader's progress.</summary>
        public async Task<bool> CanMergeAsync(Chapter a, Chapter b, CancellationToken ct)
        {
            if (a.ChapterFileId is { } fileA && b.ChapterFileId is { } fileB && fileA != fileB)
            {
                return false;
            }

            if (a.Id == 0 || b.Id == 0)
            {
                return true;
            }

            var progress = await ProgressAsync(ct);
            var readersOfA = progress.Where(p => p.ChapterId == a.Id).Select(p => p.UserId).ToHashSet();
            return !progress.Any(p => p.ChapterId == b.Id && readersOfA.Contains(p.UserId));
        }

        public async Task<bool> HasReadsAsync(Chapter chapter, CancellationToken ct) =>
            (await ProgressAsync(ct)).Any(p => p.ChapterId == chapter.Id) ||
            (await BookmarksAsync(ct)).Any(b => b.ChapterId == chapter.Id) ||
            (await NotesAsync(ct)).Any(n => n.ChapterId == chapter.Id);

        public async Task MoveAsync(Chapter from, Chapter to, CancellationToken ct)
        {
            if (from.Id == 0 || to.Id == 0)
            {
                return;
            }

            foreach (var row in (await ProgressAsync(ct)).Where(p => p.ChapterId == from.Id))
            {
                row.ChapterId = to.Id;
            }

            var bookmarks = await BookmarksAsync(ct);
            foreach (var mark in bookmarks.Where(b => b.ChapterId == from.Id).ToList())
            {
                // The same page bookmarked on both rows: the keeper's copy already covers it.
                if (!bookmarks.Any(b => b.ChapterId == to.Id && b.UserId == mark.UserId && b.PageIndex == mark.PageIndex))
                {
                    mark.ChapterId = to.Id;
                }
            }

            foreach (var note in (await NotesAsync(ct)).Where(n => n.ChapterId == from.Id))
            {
                note.ChapterId = to.Id;
            }
        }

        private async Task<List<ReaderBookmark>> BookmarksAsync(CancellationToken ct) =>
            _bookmarks ??= await db.ReaderBookmarks.IgnoreQueryFilters()
                .Where(b => b.SeriesId == seriesId)
                .ToListAsync(ct);

        private async Task<List<ChapterNote>> NotesAsync(CancellationToken ct) =>
            _notes ??= await db.ChapterNotes.IgnoreQueryFilters()
                .Where(n => n.SeriesId == seriesId)
                .ToListAsync(ct);

        private async Task<List<ChapterProgress>> ProgressAsync(CancellationToken ct) =>
            _progress ??= await db.ChapterProgress.IgnoreQueryFilters()
                .Where(p => p.SeriesId == seriesId)
                .ToListAsync(ct);
    }
}
