namespace Maki.Api.Services;

public class ChapterSyncService(MakiDbContext db, SourceRegistry sourceRegistry, DownloadQueueService queue,
    SourceAvailability sourceAvailability, SourceChapterListCache chapterLists, IAppSettings appSettings,
    ILogger<ChapterSyncService> logger, AnimeResumePendingService? animeResumePending = null,
    PendingReadImportService? pendingReadImports = null, CbzLinkService? cbzLinks = null,
    ChapterListingSchedule? listingSchedule = null, InboxService? inbox = null) {
    public Task<List<int>> SyncSeriesAsync(int seriesId, CancellationToken ct = default) =>
        SyncSeriesAsync(seriesId, mappingIds: null, ChapterListingDepth.Full, ct);
    public Task<List<int>> SyncSeriesAsync(int seriesId, ChapterListingDepth depth, CancellationToken ct = default) =>
        SyncSeriesAsync(seriesId, mappingIds: null, depth, ct);
    public Task<List<int>> SyncMappingsAsync(int seriesId, IReadOnlyCollection<int> mappingIds, CancellationToken ct = default) =>
        SyncSeriesAsync(seriesId, mappingIds.ToHashSet(), ChapterListingDepth.Full, ct);
    async Task<List<int>> SyncSeriesAsync(int seriesId, HashSet<int>? mappingIds, ChapterListingDepth depth, CancellationToken ct) {

        List<int> newChapterIds;
        bool rescanVolumeEntries;
        int delistedWithFiles;
        int rootFolderId;
        using (await SeriesLocks.SeriesAsync(seriesId, ct))
            (newChapterIds, rescanVolumeEntries, delistedWithFiles, rootFolderId) =
                await SyncUnderLockAsync(seriesId, mappingIds, depth, ct);
        if (delistedWithFiles > 0 && inbox is not null)
            inbox.Raise(InboxEventType.ChapterDelisted, new InboxMessage(
                Key: "inbox.chapters.delisted", Params: InboxMessage.Args(new { count = delistedWithFiles }),
                Level: NotificationLevel.Warning, SeriesId: seriesId, Url: $"/series/{seriesId}"),
                InboxAudience.SeriesTrackers(seriesId, rootFolderId));

        if (rescanVolumeEntries) {
            var withRoot = await db.Series.Include(s => s.RootFolder).FirstAsync(s => s.Id == seriesId, ct);
            await cbzLinks!.RescanSeriesAsync(withRoot, ct);
        }
        return newChapterIds;
    }

    async Task<(List<int> NewChapterIds, bool RescanVolumeEntries, int DelistedWithFiles, int RootFolderId)> SyncUnderLockAsync(int seriesId, HashSet<int>? mappingIds, ChapterListingDepth depth, CancellationToken ct) {
        var series = await db.Series.Include(s => s.SourceMappings).FirstOrDefaultAsync(s => s.Id == seriesId, ct)
            ?? throw new InvalidOperationException($"Series {seriesId} not found");

        var existing = await db.Chapters.Where(c => c.SeriesId == seriesId).Include(c => c.SourceLinks).ToListAsync(ct);
        var reads = new ReadRows(db, seriesId);
        await MergeDuplicatesAsync(existing, reads, ct);
        var folds = await db.ChapterFolds.Where(f => f.SeriesId == seriesId).ToListAsync(ct);

        var skipSpecials = await appSettings.GetAsync(MonitoringUnmonitorSpecials, ct) == "true";
        var skipChapterZero = await appSettings.GetAsync(MonitoringSkipChapterZero, ct) == "true";
        List<Chapter> newChapters = [];
        var numbersBySource = new Dictionary<string, IReadOnlyCollection<decimal?>>();
        var anyPartialListing = false;
        var promotedBesideExisting = false;

        series.MangaDexUuid ??= series.SourceMappings.FirstOrDefault(m => m.SourceName == "mangadex")?.SourceSeriesId;

        var disabledSources = await sourceAvailability.DisabledAsync(ct);
        var enabledMappings = series.SourceMappings
            .Where(m => m.Enabled && !disabledSources.Contains(m.SourceName, OrdIgnoreCase))
            .ToList();
        var liveMappings = enabledMappings.Where(m => mappingIds is null || mappingIds.Contains(m.Id)).ToList();
        var listedBefore = ListedByDelistingMappings(existing, enabledMappings);
        HashSet<int> withheld = [];
        var groups = liveMappings.Any(m => sourceRegistry.Find(m.SourceName) is IScanlationGroupSource)
            ? await ScanlationGroupSettings.ForSeriesAsync(appSettings, series, ct)
            : ScanlationGroupPreference.None;
        var queueRepoints = new List<(int MappingId, Dictionary<string, string> NewIdByOld)>();
        var index = new ChapterMatchIndex(existing);
        using var prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var stopPrefetch = new CancelOnDispose(prefetchCts);
        var prefetched = PrefetchListings(liveMappings, depth, prefetchCts.Token);
        foreach (var mapping in liveMappings) {
            var source = sourceRegistry.Find(mapping.SourceName);
            if (source is null) {
                logger.LogWarning("Mapping {Id} references unknown source {Source}", mapping.Id, mapping.SourceName);
                continue;
            }

            if (queue.CooldownRemaining(mapping.SourceName) is var cooling && cooling > TimeSpan.Zero) {
                mapping.LastError =
                    $"Rate limited, downloads paused until {DateTime.Now.Add(cooling).ToString("HH:mm:ss", CultureInfo.InvariantCulture)}";
                continue;
            }
            (string Id, string Url)? movedFrom = null;
            Dictionary<int, string>? fileGroups = null;
            List<Chapter> addedHere = [];
            try {

                var firstSnapshot = mapping.ChapterSnapshotAt is null && mapping.ChapterLinks.Count == 0;

                var firstSinceRestore = series.RestoredAt is { } restoredAt &&
                                        (mapping.ChapterSnapshotAt is null || mapping.ChapterSnapshotAt < restoredAt);

                var early = prefetched.TryGetValue(mapping.Id, out var p) && ReferenceEquals(p.Source, source) ? p.Listing : null;
                (var listing, movedFrom) = await ListFollowingMoveAsync(source, mapping, series, depth, firstSnapshot || firstSinceRestore, groups, early, ct);
                var idsBeforeMove = movedFrom is null
                    ? null
                    : mapping.ChapterLinks.Where(l => l.ChapterId != 0).ToDictionary(l => l.ChapterId, l => l.SourceChapterId);
                var listedChapters = listing.Chapters.Select(ChapterIdentity.Labelled).ToList();
                var sourceChapters = listedChapters;
                if (sourceChapters.Count == 0 && mapping.ChapterLinks.Count > 0) {

                    throw new InvalidOperationException("The source listed no chapters, so the previous chapter list was kept");
                }
                if (source is INextReleaseSource announcing)
                    mapping.AnnouncedNextReleaseAt = announcing.AnnouncedNextRelease(mapping.SourceSeriesId);
                var listedUpTo = mapping.ChapterLinks.Max(l => l.Chapter?.Number);
                if (listing.Complete && source is IPublisherNumberingSource publisher
                    && publisher.TryGetPublisherNumbers(mapping.SourceSeriesId, out var publisherNumbers))
                    mapping.PublisherNumbers = PublisherNumbering.Format(publisherNumbers);

                var folded = ChapterFoldListing.Rewrite(listedChapters, [.. folds.Where(f => f.SourceMappingId == mapping.Id)], listing.Complete);
                foreach (var gone in folded.Broken) {
                    logger.LogInformation(
                        "Unfolded chapter {Floor} of {Source} in series {SeriesId}: the source no longer lists the same parts",
                        gone.Floor, mapping.SourceName, seriesId);
                    db.ChapterFolds.Remove(gone);
                    folds.Remove(gone);
                }
                sourceChapters = [.. folded.Chapters];
                if (listing.Complete) {
                    chapterLists.Store(source, mapping.SourceSeriesId, mapping.LanguageFilter, listing.Uploads ?? listedChapters);
                    numbersBySource[mapping.SourceName] = sourceChapters.Select(sc => sc.Number).ToList();
                } else {

                    anyPartialListing = true;
                    numbersBySource[mapping.SourceName] = mapping.ChapterLinks.Select(l => l.Chapter?.Number).Concat(sourceChapters.Select(sc => sc.Number)).ToList();
                }
                foreach (var blocked in listing.Withheld ?? [])
                    if (index.FirstMatch(ChapterIdentity.Labelled(blocked), existing, persistedOnly: true) is { } kept)
                        withheld.Add(kept.Id);
                Dictionary<Chapter, SourceChapter> snapshotLinks = [];
                var claims = EditedClaims(existing, sourceChapters, mapping.Id);

                var held = existing.Where(c => c.EditedAt is not null && c.SourceLinks.Any(l => l.SourceMappingId == mapping.Id))
                    .ToHashSet();
                foreach (var sc in sourceChapters) {
                    var claim = claims.GetValueOrDefault(sc);
                    var match = claim ?? index.FirstMatch(sc, existing, skip: held) ?? UntitledOneShot(index.Unnumbered, sc, mapping);
                    if (claim is null && PromotableOneShot(index.Unnumbered, sc) is { } unnumbered &&
                        (match is null || await reads.CanMergeAsync(match, unnumbered, ct))) {

                        unnumbered.Number = sc.Number;
                        unnumbered.NumberRaw = sc.NumberRaw;
                        unnumbered.IsOneShot = false;
                        unnumbered.Title = ChapterTitles.CleanSourceTitle(sc.Number, sc.Title);
                        index.Numbered(unnumbered);
                        promotedBesideExisting |= match is not null;
                        match ??= unnumbered;
                    }
                    if (match is not null) {

                        if (match.EditedAt is null) {
                            match.Volume ??= sc.Volume;
                            var incomingTitle = ChapterTitles.CleanSourceTitle(sc.Number, sc.Title);
                            if (ChapterTitles.IsJunk(match.Number, match.IsOneShot, match.Title)) match.Title = incomingTitle;
                            else match.Title ??= incomingTitle;
                        }
                        if (!Eq(match.Language, sc.Language)) {

                            match.Language = SourceLanguages.Canonical(sc.Language);
                        }
                        match.ReleaseDate ??= sc.ReleaseDate;
                    } else {
                        match = new Chapter {
                            SeriesId = seriesId, Number = sc.Number, NumberRaw = sc.NumberRaw, Volume = sc.Volume,
                            Title = ChapterTitles.CleanSourceTitle(sc.Number, sc.Title), IsOneShot = sc.Number is null,
                            Language = sc.Language, ReleaseDate = sc.ReleaseDate,
                            Wanted = Chapter.WantedUnder(series.MonitorNewItems, sc.Number, skipSpecials, skipChapterZero)};
                        db.Chapters.Add(match);
                        existing.Add(match);
                        index.Add(match);
                        newChapters.Add(match);
                        addedHere.Add(match);
                    }

                    snapshotLinks.TryAdd(match, sc);
                }

                fileGroups = ReplaceSnapshot(
                    mapping, snapshotLinks, ChapterFileQualityService.SiteGroup(source),
                    firstSnapshot || firstSinceRestore ? null : listedUpTo ?? decimal.MinValue,
                    removeUnlisted: listing.Complete, folded.Parts);
                if (idsBeforeMove is not null) {
                    Dictionary<string, string> newIdByOld = [];
                    foreach (var link in mapping.ChapterLinks)
                        if (idsBeforeMove.TryGetValue(link.ChapterId, out var before) && before.Length > 0 && before != link.SourceChapterId)
                            newIdByOld.TryAdd(before, link.SourceChapterId);
                    queueRepoints.Add((mapping.Id, newIdByOld));
                }
                mapping.LastRefresh = UtcNow;
                mapping.ChapterSnapshotAt = mapping.LastRefresh;
                mapping.LastError = null;
            } catch (Exception ex) when (RateLimitDetector.IsRateLimit(ex, out var retryAfter)) {
                UndoMove(mapping, movedFrom, addedHere, existing, newChapters, index);

                var until = queue.EnterRateLimitCooldown(mapping.SourceName, retryAfter);
                logger.LogWarning(
                    "Rate limited by {Source} during chapter sync of series {SeriesId}; " + "pausing its downloads until {Until:o}",
                    mapping.SourceName, seriesId, until);

                mapping.LastError =
                    $"Rate limited, downloads paused until {until.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)}";
            } catch (Exception ex) {
                UndoMove(mapping, movedFrom, addedHere, existing, newChapters, index);
                logger.LogWarning(ex, "Chapter sync failed for {Source} mapping of series {SeriesId}", mapping.SourceName, seriesId);
                mapping.LastError = ex.Message;
            }
            if (fileGroups is not null)
                try { await BackfillFileGroupsAsync(mapping.SourceName, fileGroups, ct); } catch (Exception ex) when (ex is not OperationCanceledException) {
                    logger.LogWarning(ex, "Could not fill in file groups from {Source} for series {SeriesId}", mapping.SourceName, seriesId);
                }
        }
        if (promotedBesideExisting) await MergeDuplicatesAsync(existing, reads, ct);
        await DropUnlistedLockedAsync(seriesId, existing, reads, ct);
        var delistedWithFiles = MarkDelisted(existing, enabledMappings, listedBefore, withheld);

        if (mappingIds is null) {
            var value = NumberingClashDetector.Format(NumberingClashDetector.Detect(numbersBySource));
            var allFetched = numbersBySource.Count == liveMappings.Count && !anyPartialListing;
            if (value is not null || allFetched) {
                if (value != series.NumberingClash)
                    logger.LogInformation("Numbering clash on series {SeriesId}: {Value}", seriesId, value ?? "cleared");
                series.NumberingClash = value;
            }
        }
        await db.SaveChangesAsync(ct);
        foreach (var (mappingId, newIdByOld) in queueRepoints)
            await RepointQueuedAsync(mappingId, newIdByOld, ct);

        if (mappingIds is null) await ScheduleNextCheckAsync(series, liveMappings, ct);
        if (newChapters.Count > 0 && animeResumePending is not null) await animeResumePending.ApplyAsync(seriesId, ct);
        if (newChapters.Count > 0 && pendingReadImports is not null) await pendingReadImports.ApplyAsync(seriesId, ct);
        return (newChapters.Select(c => c.Id).ToList(),
            newChapters.Count > 0 && cbzLinks is not null && existing.Any(Chapter.IsVolumeEntry),
            delistedWithFiles, series.RootFolderId);
    }

    HashSet<int> ListedByDelistingMappings(List<Chapter> existing, List<SourceMapping> enabledMappings) {
        var delisting = enabledMappings.Where(m => !(m.ChapterSnapshotAt is null && m.ChapterLinks.Count > 0))
            .Where(m => sourceRegistry.Find(m.SourceName) is not { } source ||
                        !source.Capabilities.HasFlag(SourceCapabilities.FreeWindowListing))
            .Select(m => m.Id).ToHashSet();
        return WithoutDetectChanges(
        () => existing.Where(c => c.Id != 0 && c.SourceLinks.Any(l => !IsDeleted(l) && delisting.Contains(l.SourceMappingId))).Select(c => c.Id).ToHashSet());
    }

    bool IsDeleted(ChapterSourceLink link) => db.Entry(link).State == EntityState.Deleted;
    T WithoutDetectChanges<T>(Func<T> read) {
        var tracker = db.ChangeTracker;
        var was = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        try { return read(); } finally { tracker.AutoDetectChangesEnabled = was; }
    }

    int MarkDelisted(List<Chapter> existing, List<SourceMapping> enabledMappings, HashSet<int> listedBefore, HashSet<int> withheld) {
        var now = UtcNow;
        var withFiles = 0;
        var enabledIds = enabledMappings.Select(m => m.Id).ToHashSet();
        var enabledRefs = enabledMappings.ToHashSet(ReferenceEqualityComparer.Instance);
        var live = WithoutDetectChanges(
        () => existing.Where(c => c.Id != 0).Where(c => c.SourceLinks.Any(l => !IsDeleted(l) && ((l.SourceMapping is not null && enabledRefs.Contains(l.SourceMapping)) || enabledIds.Contains(l.SourceMappingId)))).ToHashSet(ReferenceEqualityComparer.Instance));
        foreach (var chapter in existing.Where(c => c.Id != 0)) {
            var linked = live.Contains(chapter);
            if (linked) chapter.DelistedAt = null;
            else if (chapter.DelistedAt is null && listedBefore.Contains(chapter.Id) && !withheld.Contains(chapter.Id)) {
                chapter.DelistedAt = now;
                if (chapter.ChapterFileId is not null) withFiles++;
            }
        }
        if (withFiles > 0)
            logger.LogInformation("{Count} downloaded chapter(s) of series {SeriesId} are no longer listed by any source",
                withFiles, existing[0].SeriesId);
        return withFiles;
    }

    async Task<(ChapterListing Listing, (string Id, string Url)? MovedFrom)> ListFollowingMoveAsync(
        ISource source, SourceMapping mapping, Series series, ChapterListingDepth depth, bool freshSnapshot,
        ScanlationGroupPreference groups, Task<IReadOnlyList<SourceChapter>>? prefetched, CancellationToken ct) {
        try { return (await ListAsync(source, mapping, depth, freshSnapshot, groups, ct, prefetched), null); } catch (HttpRequestException notFound) when (notFound.StatusCode == HttpStatusCode.NotFound && source is IMovedSeriesSource moving &&
                                                   NumberedLinks(mapping).Count > 0) {
            var moved = await FindMovedAsync(moving, mapping, series, ct);
            if (moved is null) throw;
            var movedFrom = (mapping.SourceSeriesId, mapping.Url);
            mapping.SourceSeriesId = moved.SourceSeriesId;
            mapping.Url = moved.Url;
            ChapterListing listing;
            try { listing = await ListAsync(source, mapping, ChapterListingDepth.Full, freshSnapshot, groups, ct); } catch (Exception ex) when (ct.IsCancellationRequested || RateLimitDetector.IsRateLimit(ex, out _)) {
                (mapping.SourceSeriesId, mapping.Url) = movedFrom;
                throw;
            } catch (Exception ex) {
                (mapping.SourceSeriesId, mapping.Url) = movedFrom;
                logger.LogWarning(ex, "{Source} pointed {Old} at {New}, which did not list; keeping {Old}",
                    mapping.SourceName, movedFrom.SourceSeriesId, moved.SourceSeriesId, movedFrom.SourceSeriesId);
                throw new HttpRequestException(notFound.Message, notFound, HttpStatusCode.NotFound);
            }
            if (!CoversLinkedChapters(mapping, listing.Chapters)) {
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

    void UndoMove(SourceMapping mapping, (string Id, string Url)? movedFrom, List<Chapter> added,
        List<Chapter> existing, List<Chapter> newChapters, ChapterMatchIndex index) {
        if (movedFrom is not { } from) return;
        (mapping.SourceSeriesId, mapping.Url) = from;
        foreach (var chapter in added) {
            db.Entry(chapter).State = EntityState.Detached;
            existing.Remove(chapter);
            index.Remove(chapter);
            newChapters.Remove(chapter);
        }
    }

    internal const double MovedCoverage = 0.8;
    static HashSet<(decimal Number, string Language)> NumberedLinks(SourceMapping mapping) =>
        mapping.ChapterLinks.Where(l => l.Chapter is { Number: not null })
            .Select(l => (l.Chapter!.Number!.Value, l.Chapter.Language.ToLowerInvariant())).ToHashSet();
    internal static bool CoversLinkedChapters(SourceMapping mapping, IReadOnlyList<SourceChapter> listed) {
        var linked = NumberedLinks(mapping);
        var now = listed.Where(c => c.Number is not null)
            .Select(c => (c.Number!.Value, SourceLanguages.Canonical(c.Language).ToLowerInvariant())).ToHashSet();
        return linked.Count > 0 && linked.Count(now.Contains) >= MovedCoverage * linked.Count;
    }

    async Task<SourceSeriesResult?> FindMovedAsync(IMovedSeriesSource moving, SourceMapping mapping, Series series, CancellationToken ct) {
        try {
            var moved = await moving.FindMovedSeriesAsync(mapping.SourceSeriesId, SourceMatchService.ExternalIdsOf(series), ct);
            return moved is null || Eq(moved.SourceSeriesId, mapping.SourceSeriesId)
                ? null
                : moved;
        } catch (Exception ex) when (!ct.IsCancellationRequested && !RateLimitDetector.IsRateLimit(ex, out _)) {
            logger.LogWarning(ex, "Looking for where {Source} moved {Id} failed", mapping.SourceName, mapping.SourceSeriesId);
            return null;
        }
    }

    async Task RepointQueuedAsync(int mappingId, IReadOnlyDictionary<string, string> newIdByOld, CancellationToken ct) {
        foreach (var (oldId, newId) in newIdByOld)
            await db.DownloadQueue
                .Where(q => q.SourceMappingId == mappingId && q.SourceChapterId == oldId && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled)
                .ExecuteUpdateAsync(u => u.SetProperty(q => q.SourceChapterId, newId), ct);
    }

    async Task<ChapterListing> ListAsync(
        ISource source, SourceMapping mapping, ChapterListingDepth depth, bool freshSnapshot, ScanlationGroupPreference groups,
        CancellationToken ct, Task<IReadOnlyList<SourceChapter>>? prefetched = null) {
        if (source is IScanlationGroupSource multi) {
            var uploads = await multi.ListUploadsAsync(mapping.SourceSeriesId, mapping.LanguageFilter, ct);

            var kept = (await ScanlationGroupSettings.KeptAsync(db, mapping, null, ct)).Ids;
            return new ChapterListing(ScanlationGroupChoice.Pick(uploads, groups, kept), Complete: true,
                ScanlationGroupChoice.Withheld(uploads, groups), uploads);
        }
        if (source is INewestFirstChapterSource newest && listingSchedule is not null &&
            depth == ChapterListingDepth.NewestFirst && !freshSnapshot && mapping.ChapterLinks.Count > 0 &&
            !listingSchedule.FullDue(mapping.Id)) {
            var newestPages = await newest.ListNewChaptersAsync(mapping.SourceSeriesId, mapping.LanguageFilter, KnownChaptersOf(mapping), ct);
            if (newestPages is { Complete: true, Chapters.Count: > 0 }) listingSchedule.Walked(mapping.Id);
            return newestPages;
        }
        var chapters = await (prefetched ?? source.ListChaptersAsync(mapping.SourceSeriesId, mapping.LanguageFilter, ct));
        if (source is INewestFirstChapterSource && chapters.Count > 0) listingSchedule?.Walked(mapping.Id);
        return new ChapterListing(chapters, Complete: true);
    }

    Dictionary<int, (ISource Source, Task<IReadOnlyList<SourceChapter>> Listing)> PrefetchListings(List<SourceMapping> liveMappings, ChapterListingDepth depth, CancellationToken ct) {
        var started = new Dictionary<int, (ISource, Task<IReadOnlyList<SourceChapter>>)>();
        if (liveMappings.Count < 2) return started;
        foreach (var mapping in liveMappings) {
            var source = sourceRegistry.Find(mapping.SourceName);

            if (source is null or IScanlationGroupSource || queue.CooldownRemaining(mapping.SourceName) > TimeSpan.Zero ||
                source.Capabilities.HasFlag(SourceCapabilities.NeedsBrowser) ||
                (source is INewestFirstChapterSource && depth == ChapterListingDepth.NewestFirst))
                continue;
            var listing = ListUncachedAsync(source, mapping.SourceSeriesId, mapping.LanguageFilter, ct);

            _ = listing.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            started[mapping.Id] = (source, listing);
        }
        return started;
    }

    readonly struct CancelOnDispose(CancellationTokenSource cts) : IDisposable {
        public void Dispose() => cts.Cancel();
    }

    static async Task<IReadOnlyList<SourceChapter>> ListUncachedAsync(ISource source, string sourceSeriesId, string? languageFilter, CancellationToken ct) =>
        await source.ListChaptersAsync(sourceSeriesId, languageFilter, ct);
    internal static KnownChapters KnownChaptersOf(SourceMapping mapping) =>
        new(mapping.ChapterLinks.Where(l => l.SourceChapterId.Length > 0).Select(l => l.SourceChapterId),
            mapping.ChapterLinks.Where(l => l.Chapter is not null)
                .Select(l => (l.Chapter!.Number, l.Volume, l.Chapter.Language)));
    async Task ScheduleNextCheckAsync(Series series, List<SourceMapping> liveMappings, CancellationToken ct) {
        var now = UtcNow;
        var sightings = (await ReleaseSightings.ForSeriesAsync(db, sourceRegistry, [series.Id], ct)).GetValueOrDefault(series.Id) ?? [];
        var announced = liveMappings.Select(m => m.AnnouncedNextReleaseAt)
            .Where(at => at is { } a && a > now - RefreshSchedule.AnnouncedWatch)
            .Min();
        var adaptive = await appSettings.GetAsync(MonitoringAdaptiveRefresh, ct) != "false";
        var plan = RefreshSchedule.Plan(now, ReleaseHistory.LastNewChapter(sightings, now), series.Status, announced, adaptive);
        series.LastCheckAt = now;
        series.NextCheckAt = now + plan.Interval;
        await db.SaveChangesAsync(ct);
    }

    internal const int MaxArrivalsPerSync = 20;
    Dictionary<int, string> ReplaceSnapshot(
        SourceMapping mapping, IReadOnlyDictionary<Chapter, SourceChapter> snapshot, string? groupFallback,
        decimal? arrivalsAbove, bool removeUnlisted = true, IReadOnlyDictionary<string, string>? foldedParts = null) {
        List<ChapterSourceLink> arrivals = [];
        Dictionary<int, string> fileGroups = [];
        var current = mapping.ChapterLinks.ToDictionary(l => l.ChapterId);
        var retainedChapterIds = snapshot.Keys.Where(c => c.Id != 0).Select(c => c.Id).ToHashSet();
        foreach (var stale in mapping.ChapterLinks
                     .Where(l => removeUnlisted && l.ChapterId != 0 && !retainedChapterIds.Contains(l.ChapterId))
                     .ToList()) {
            db.ChapterSourceLinks.Remove(stale);
            mapping.ChapterLinks.Remove(stale);
        }
        foreach (var (chapter, sourceChapter) in snapshot) {
            if (chapter.Id == 0 || !current.TryGetValue(chapter.Id, out var link)) {
                link = new ChapterSourceLink { Chapter = chapter, SourceMapping = mapping };
                db.ChapterSourceLinks.Add(link);
                if (arrivalsAbove is { } above && (chapter.Id == 0 || chapter.Number > above)) arrivals.Add(link);
            }
            var sameUpload = link.SourceChapterId == sourceChapter.SourceChapterId;
            link.SourceChapterId = sourceChapter.SourceChapterId;
            link.NumberRaw = sourceChapter.NumberRaw;
            link.Volume = sourceChapter.Volume;
            link.Title = sourceChapter.Title;
            link.ReleaseDate = sourceChapter.ReleaseDate;
            link.Group = sourceChapter.Group ?? groupFallback;
            link.Url = sourceChapter.Url;

            link.PageCount = sourceChapter.PageCount ?? (sameUpload ? link.PageCount : null);
            link.PageHashes = sameUpload ? link.PageHashes : null;
            link.StripHashes = sameUpload ? link.StripHashes : null;
            link.Parts = foldedParts?.GetValueOrDefault(sourceChapter.SourceChapterId);
            if (chapter.ChapterFileId is { } fileId && link.Group is { } group) fileGroups.TryAdd(fileId, group);
        }
        if (arrivals.Count <= MaxArrivalsPerSync) {
            var seenAt = UtcNow;
            foreach (var link in arrivals) link.FirstSeenAt = seenAt;
        }
        return fileGroups;
    }

    async Task BackfillFileGroupsAsync(string sourceName, Dictionary<int, string> fileGroups, CancellationToken ct) {
        if (fileGroups.Count == 0) return;
        var ids = fileGroups.Keys.ToList();
        var files = await db.ChapterFiles.Where(f => ids.Contains(f.Id) && f.SourceName == sourceName && f.Group == null).ToListAsync(ct);
        foreach (var file in files.Where(f => f.Group is null)) file.Group = fileGroups[file.Id];
    }

    internal static Chapter? PromotableOneShot(IReadOnlyList<Chapter> unnumbered, SourceChapter sc) =>
        sc.Number is null || Blank(sc.NumberRaw)
            ? null
            : unnumbered.FirstOrDefault(
        c => c.Number is null && c.IsOneShot && c.EditedAt is null && SourceLanguages.Same(c.Language, sc.Language) && string.Equals(c.Title?.Trim(), sc.NumberRaw.Trim(), OrdinalIgnoreCase));
    static Chapter? UntitledOneShot(IReadOnlyList<Chapter> unnumbered, SourceChapter sc, SourceMapping mapping) {
        if (sc.Number is not null || sc.Title is null ||
            !string.Equals(sc.Title, sc.NumberRaw?.Trim(), OrdinalIgnoreCase))
            return null;
        var untitled = unnumbered
            .Where(c => c.Number is null && c.IsOneShot && c.Title is null && SourceLanguages.Same(c.Language, sc.Language))
            .ToList();
        string? LinkedId(Chapter c) => c.SourceLinks.FirstOrDefault(l => l.SourceMappingId == mapping.Id)?.SourceChapterId;
        return untitled.FirstOrDefault(c => LinkedId(c) == sc.SourceChapterId)
               ?? untitled.FirstOrDefault(c => LinkedId(c) is null);
    }

    internal static Dictionary<SourceChapter, Chapter> EditedClaims(IEnumerable<Chapter> existing, IReadOnlyList<SourceChapter> listed, int mappingId) {
        var claims = new Dictionary<SourceChapter, Chapter>(ReferenceEqualityComparer.Instance);
        var rows = existing.ToList();
        var edited = rows.Where(c => c.EditedAt is not null)
            .Select(c => (Chapter: c, Link: c.SourceLinks.FirstOrDefault(l => l.SourceMappingId == mappingId)))
            .Where(x => x.Link is not null).Select(x => (x.Chapter, Link: x.Link!)).ToList();
        if (edited.Count == 0) return claims;
        var linkedIds = TakenIds(rows, mappingId);
        bool Open(SourceChapter sc, Chapter chapter) =>
            !claims.ContainsKey(sc) && SourceLanguages.Same(chapter.Language, sc.Language);
        foreach (var (chapter, link) in edited.Where(x => x.Link.SourceChapterId.Length > 0))
            if (listed.FirstOrDefault(sc => Open(sc, chapter) && sc.SourceChapterId == link.SourceChapterId) is { } hit)
                claims[hit] = chapter;
        foreach (var (chapter, link) in edited.Where(x => !claims.ContainsValue(x.Chapter)))
            if (listed.FirstOrDefault(sc => Open(sc, chapter) && !linkedIds.Contains(sc.SourceChapterId) && ListedAs(link, sc)) is { } hit)
                claims[hit] = chapter;
        foreach (var sc in listed.Where(sc => !claims.ContainsKey(sc) && !linkedIds.Contains(sc.SourceChapterId))) {
            var twin = claims.FirstOrDefault(c => c.Key.Number == sc.Number && c.Key.Volume == sc.Volume && SourceLanguages.Same(c.Key.Language, sc.Language));
            if (twin.Value is not null) claims[sc] = twin.Value;
        }
        return claims;
    }

    internal static HashSet<string> TakenIds(IEnumerable<Chapter> rows, int mappingId) =>
        rows.SelectMany(c => c.SourceLinks).Where(l => l.SourceMappingId == mappingId && l.SourceChapterId.Length > 0).Select(l => l.SourceChapterId)
            .ToHashSet(Ord);
    internal static bool ListedAs(ChapterSourceLink link, SourceChapter sc) =>
        link.Volume == sc.Volume &&
        (!Blank(link.NumberRaw)
            ? string.Equals(link.NumberRaw.Trim(), sc.NumberRaw?.Trim(), OrdinalIgnoreCase)
            : sc.Number is null && !Blank(link.Title) &&
              string.Equals(link.Title.Trim(), sc.Title?.Trim(), OrdinalIgnoreCase));
    public async Task<string?> HealDuplicatesUnderLockAsync(int seriesId, IReadOnlyCollection<int> editedIds, CancellationToken ct) {
        var existing = await db.Chapters.Where(c => c.SeriesId == seriesId).Include(c => c.SourceLinks).ToListAsync(ct);
        await MergeDuplicatesAsync(existing, new ReadRows(db, seriesId), ct);
        await db.SaveChangesAsync(ct);
        var left = existing.FirstOrDefault(
        c => editedIds.Contains(c.Id) && c.Number is not null && existing.Any(o => !ReferenceEquals(o, c) && o.Number == c.Number && SourceLanguages.Same(o.Language, c.Language) && (o.Volume is null || c.Volume is null || o.Volume == c.Volume)));
        return left is null ? null : ChapterLabel.For(left);
    }

    async Task MergeDuplicatesAsync(List<Chapter> existing, ReadRows reads, CancellationToken ct) {
        var groups = existing.Where(c => c.Number is not null)
            .GroupBy(c => (c.Number, Language: SourceLanguages.Canonical(c.Language))).Where(g => g.Count() > 1)
            .ToList();
        if (groups.Count == 0) return;

        var ids = groups.SelectMany(g => g).Where(c => c.Id != 0).Select(c => (int?)c.Id).ToList();
        var downloading = (await db.DownloadQueue.IgnoreQueryFilters().Where(q => ids.Contains(q.ActiveChapterId))
                .Select(q => q.ActiveChapterId!.Value)
                .ToListAsync(ct))
            .ToHashSet();
        foreach (var group in groups) {

            if (group.Select(c => c.Volume).OfType<int>().Distinct().Count() > 1) continue;

            if (group.Any(c => c.EditedAt is not null) && SharesMapping(group)) continue;

            var keeper = group.OrderByDescending(c => c.ChapterFileId != null).ThenByDescending(c => c.Id != 0)
                .ThenByDescending(c => c.Volume != null).ThenBy(c => c.Id).First();
            var merged = 0;
            foreach (var dup in group.Where(c => !ReferenceEquals(c, keeper))) {
                if (downloading.Contains(dup.Id)) {
                    logger.LogInformation(
                        "Kept duplicate row {DupId} of chapter {Number} in series {SeriesId} until its download settles",
                        dup.Id, keeper.Number, keeper.SeriesId);
                    continue;
                }

                if (!await reads.CanMergeAsync(keeper, dup, ct)) {
                    logger.LogWarning(
                        "Kept duplicate row {DupId} ({DupLanguage}) of chapter {Number} in series {SeriesId}: its file or progress cannot move to row {KeeperId} ({KeeperLanguage})",
                        dup.Id, dup.Language, keeper.Number, keeper.SeriesId, keeper.Id, keeper.Language);
                    continue;
                }
                if (dup.EditedAt is not null && keeper.EditedAt is null) {

                    keeper.NumberRaw = dup.NumberRaw;
                    keeper.Volume = dup.Volume;
                    keeper.Title = dup.Title;
                    keeper.EditedAt = dup.EditedAt;
                } else if (keeper.EditedAt is null) {
                    keeper.Volume ??= dup.Volume;
                    var dupTitle = ChapterTitles.Meaningful(dup);
                    if (ChapterTitles.IsJunk(keeper.Number, keeper.IsOneShot, keeper.Title)) keeper.Title = dupTitle;
                    else keeper.Title ??= dupTitle;
                }
                keeper.ReleaseDate ??= dup.ReleaseDate;
                keeper.ChapterFileId ??= dup.ChapterFileId;
                if (keeper.FileRemovedAt is null) {
                    keeper.FileRemovedAt = dup.FileRemovedAt;
                    keeper.FileAutoRemoved = dup.FileAutoRemoved;
                }
                keeper.DelistedAt ??= dup.DelistedAt;
                keeper.Wanted |= dup.Wanted;
                await reads.MoveAsync(dup, keeper, ct);
                foreach (var link in dup.SourceLinks.ToList()) {
                    var existingLink = keeper.SourceLinks.FirstOrDefault(l => l.SourceMappingId == link.SourceMappingId);
                    if (existingLink is null) {
                        var replacement = new ChapterSourceLink {
                            Chapter = keeper, SourceMappingId = link.SourceMappingId, SourceMapping = link.SourceMapping,
                            SourceChapterId = link.SourceChapterId, NumberRaw = link.NumberRaw, Volume = link.Volume,
                            Title = link.Title, ReleaseDate = link.ReleaseDate, Group = link.Group, Url = link.Url,
                            PageCount = link.PageCount, PageHashes = link.PageHashes, StripHashes = link.StripHashes,
                            Parts = link.Parts, FirstSeenAt = link.FirstSeenAt};
                        db.ChapterSourceLinks.Add(replacement);
                    }
                    db.ChapterSourceLinks.Remove(link);
                }
                existing.Remove(dup);
                db.Chapters.Remove(dup);
                merged++;
            }
            if (merged > 0) {
                keeper.Language = SourceLanguages.Canonical(keeper.Language);
                logger.LogInformation("Merged {Count} duplicate row(s) of chapter {Number} in series {SeriesId}",
                    merged, keeper.Number, keeper.SeriesId);
            }
        }
    }

    bool SharesMapping(IEnumerable<Chapter> rows) =>
        rows.SelectMany(c => c.SourceLinks.Where(l => db.Entry(l).State != EntityState.Deleted).Select(l => l.SourceMappingId).Distinct())
            .GroupBy(id => id).Any(g => g.Count() > 1);
    async Task DropUnlistedLockedAsync(int seriesId, List<Chapter> existing, ReadRows reads, CancellationToken ct) {
        var candidates = WithoutDetectChanges(
        () => existing.Where(c => c.Id != 0 && c.ChapterFileId is null && c.FileRemovedAt is null && ChapterAccessReader.Of(c.NumberRaw) != ChapterAccess.Free && c.SourceLinks.All(IsDeleted)).ToList());
        if (candidates.Count == 0) return;
        var ids = candidates.Select(c => (int?)c.Id).ToList();
        var downloading = await db.DownloadQueue.IgnoreQueryFilters().Where(q => ids.Contains(q.ActiveChapterId)).Select(q => q.ActiveChapterId!.Value).ToListAsync(ct);
        var dropped = 0;
        foreach (var chapter in candidates.Where(c => !downloading.Contains(c.Id))) {
            if (await reads.HasReadsAsync(chapter, ct)) continue;
            existing.Remove(chapter);
            db.Chapters.Remove(chapter);
            dropped++;
        }
        if (dropped > 0)
            logger.LogInformation("Removed {Count} locked or preview chapter(s) no source lists from series {SeriesId}", dropped, seriesId);
    }

    internal class ChapterMatchIndex {
        readonly Dictionary<Chapter, int> _order = new(ReferenceEqualityComparer.Instance);
        readonly Dictionary<decimal, List<Chapter>> _byNumber = [];
        readonly List<Chapter> _unnumbered = [];
        int _next;
        public ChapterMatchIndex(IEnumerable<Chapter> chapters) {
            foreach (var chapter in chapters) Add(chapter);
        }
        public IReadOnlyList<Chapter> Unnumbered => _unnumbered;
        public void Add(Chapter chapter) {
            _order[chapter] = _next++;
            Place(chapter);
        }
        public void Remove(Chapter chapter) {
            if (!_order.Remove(chapter)) return;
            if (chapter.Number is { } number && _byNumber.TryGetValue(number, out var rows)) rows.Remove(chapter);
            else _unnumbered.Remove(chapter);
        }
        public void Numbered(Chapter chapter) {
            if (_unnumbered.Remove(chapter)) Place(chapter);
        }
        public Chapter? FirstMatch(SourceChapter listed, List<Chapter> existing, bool persistedOnly = false, IReadOnlySet<Chapter>? skip = null) {
            listed = ChapterIdentity.Labelled(listed);
            if (listed.Number is not { } number)
                return existing.FirstOrDefault(c => (!persistedOnly || c.Id != 0) && skip?.Contains(c) != true && ChapterIdentity.Matches(c, listed));
            if (!_byNumber.TryGetValue(number, out var rows)) return null;
            Chapter? first = null;
            var firstOrder = int.MaxValue;
            foreach (var chapter in rows)
                if ((!persistedOnly || chapter.Id != 0) && skip?.Contains(chapter) != true && _order[chapter] < firstOrder &&
                    ChapterIdentity.Matches(chapter, listed)) {
                    first = chapter;
                    firstOrder = _order[chapter];
                }
            return first;
        }
        void Place(Chapter chapter) {
            if (chapter.Number is { } number) {
                if (!_byNumber.TryGetValue(number, out var rows)) _byNumber[number] = rows = [];
                rows.Add(chapter);
            } else _unnumbered.Add(chapter);
        }
    }

    class ReadRows(MakiDbContext db, int seriesId) {
        List<ChapterProgress>? _progress;
        List<ReaderBookmark>? _bookmarks;
        List<ChapterNote>? _notes;
        public async Task<bool> CanMergeAsync(Chapter a, Chapter b, CancellationToken ct) {
            if (a.ChapterFileId is { } fileA && b.ChapterFileId is { } fileB && fileA != fileB) return false;
            if (a.Id == 0 || b.Id == 0) return true;
            var progress = await ProgressAsync(ct);
            var readersOfA = progress.Where(p => p.ChapterId == a.Id).Select(p => p.UserId).ToHashSet();
            return !progress.Any(p => p.ChapterId == b.Id && readersOfA.Contains(p.UserId));
        }
        public async Task<bool> HasReadsAsync(Chapter chapter, CancellationToken ct) =>
            (await ProgressAsync(ct)).Any(p => p.ChapterId == chapter.Id) ||
            (await BookmarksAsync(ct)).Any(b => b.ChapterId == chapter.Id) ||
            (await NotesAsync(ct)).Any(n => n.ChapterId == chapter.Id);
        public async Task MoveAsync(Chapter from, Chapter to, CancellationToken ct) {
            if (from.Id == 0 || to.Id == 0) return;
            foreach (var row in (await ProgressAsync(ct)).Where(p => p.ChapterId == from.Id)) row.ChapterId = to.Id;
            var bookmarks = await BookmarksAsync(ct);
            foreach (var mark in bookmarks.Where(b => b.ChapterId == from.Id).ToList()) {

                if (!bookmarks.Any(b => b.ChapterId == to.Id && b.UserId == mark.UserId && b.PageIndex == mark.PageIndex))
                    mark.ChapterId = to.Id;
            }
            foreach (var note in (await NotesAsync(ct)).Where(n => n.ChapterId == from.Id)) note.ChapterId = to.Id;
        }
        async Task<List<ReaderBookmark>> BookmarksAsync(CancellationToken ct) =>
            _bookmarks ??= await db.ReaderBookmarks.IgnoreQueryFilters().Where(b => b.SeriesId == seriesId).ToListAsync(ct);
        async Task<List<ChapterNote>> NotesAsync(CancellationToken ct) =>
            _notes ??= await db.ChapterNotes.IgnoreQueryFilters().Where(n => n.SeriesId == seriesId).ToListAsync(ct);
        async Task<List<ChapterProgress>> ProgressAsync(CancellationToken ct) =>
            _progress ??= await db.ChapterProgress.IgnoreQueryFilters().Where(p => p.SeriesId == seriesId).ToListAsync(ct);
    }
}

public enum ChapterListingDepth { Full, NewestFirst }
public sealed class ChapterListingSchedule(TimeProvider time) {
    public static readonly TimeSpan FullEvery = Days(1);
    readonly ConcurrentDictionary<int, DateTimeOffset> _fullAt = new();
    public bool FullDue(int mappingId) {
        var now = time.GetUtcNow();
        return !_fullAt.TryGetValue(mappingId, out var at) || at > now || now - at >= FullEvery;
    }

    public void Walked(int mappingId) => _fullAt[mappingId] = time.GetUtcNow();
}
