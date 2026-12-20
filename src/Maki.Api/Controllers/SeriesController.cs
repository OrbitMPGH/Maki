namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/series")]
public class SeriesController(
    ILocalizer localizer, MakiDbContext db, CoverService coverService, ChapterSyncService chapterSyncService,
    CbzLinkService cbzLinkService, FileRelinkPlanner relinkPlanner, SeriesCreationService seriesCreation,
    SeriesRenameService seriesRename, SeriesMetadataRefreshService metadataRefresh, DownloadQueueService downloadQueue,
    DownloadBatchNotifier downloadBatches, IAppSettings appSettings, KavitaScanService kavitaScans, ScrobbleService scrobbler,
    StatsEventService stats, MangaBakaLocalStore mangaBakaStore, SimilarSeriesService similarSeries,
    RecommendationFeedbackService recommendationFeedback, ReadingProfileService readingProfiles,
    ReadingTimeEstimateService readingTimeEstimates, SourceAvailability sourceAvailability, ICurrentUser currentUser,
    IUserSettings userSettings, NotificationService notifications, IUserLocaleResolver locales, ILogger<SeriesController> logger,
    CoverAccentCache? coverAccents = null, ReaderArchiveCache? archives = null) : MakiControllerBase(localizer) {
    string? _titleLanguage;
    bool _titleLanguageRead;
    async Task<string?> TitleLanguageAsync(CancellationToken ct) {
        if (!_titleLanguageRead) {
            _titleLanguage = await userSettings.GetAsync(UiTitleLanguage, ct);
            _titleLanguageRead = true;
        }
        return _titleLanguage;
    }

    const int RailSize = 20;
    [Authorize(EditMetadata), HttpPost("{id:int}/refreshmetadata")]
    public async Task<IActionResult> RefreshMetadata(int id, CancellationToken ct) {
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        if (await metadataRefresh.LookupAsync(series, ct) is not { } metadata)
            return Fail("error.series.metadataRefreshFailed");
        var (mangaBakaId, key) = (series.MangaBakaId, SeriesIdentity.For(series));
        await metadataRefresh.ApplyAsync(series, metadata, includeCover: true, SeriesMetadataField.None, ct,
            reloadSeries: () => SeriesMetadataLocks.ReloadAsync(db, series, ct));
        if (db.Entry(series).State == EntityState.Detached) return NotFound();
        await using (var transaction = await db.Database.BeginTransactionAsync(ct)) {
            await SeriesIdentityService.SettleRefreshAsync(db, series, mangaBakaId, key, ct);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        await metadataRefresh.PublishChangesAsync(ct);
        if (series.RootFolder is { } rootFolder)
            kavitaScans.QueuePush(Path.Combine(rootFolder.Path, series.FolderName), series.Id);
        var refreshed = await UserStateForAsync(id, ct);
        return Ok(
        SeriesDto.FromEntity(series, rating: refreshed.Rating, notificationMode: refreshed.NotificationMode, titleLanguage: await TitleLanguageAsync(ct)) with {
            ProvisionalRating = refreshed.ProvisionalRating, RatingBreakdown = refreshed.RatingBreakdown,
            ProvisionalAtChapter = refreshed.ProvisionalAtChapter, Finished = refreshed.Finished,
            ReadingStatus = refreshed.Status.ToString(), ReadingStatusAuto = refreshed.StatusAuto});
    }

    public record UpdateComicInfoRequest(bool ReplaceTitles = false);
    [Authorize(EditMetadata), HttpPost("{id:int}/updatecomicinfo")]
    public async Task<IActionResult> UpdateComicInfo(
        int id, [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] UpdateComicInfoRequest? request,
        CancellationToken ct) {
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        if (series.RootFolder is null) return Fail("error.series.noRootFolder");
        var (updated, total, skippedHardlinks) = await cbzLinkService.UpdateComicInfoAsync(series, request?.ReplaceTitles ?? false, ct);
        return Ok(new { updated, total, skippedHardlinks });
    }

    async Task<VolumeHoldDto?> VolumeHoldAsync(int id, CancellationToken ct) {
        if (HttpContext?.RequestServices.GetService<VolumeFirstGate>() is not { } gate) return null;
        var hold = await gate.CheckAsync(id, ct);
        return hold.Active
            ? new VolumeHoldDto(hold.Reason.ToString().ToLowerInvariant(), hold.Through, hold.ProposalId, hold.Until)
            : null;
    }

    [Authorize(DownloadChapters), HttpPost("{id:int}/searchmissing")]
    public Task<IActionResult> SearchMissing(int id, CancellationToken ct) => QueueNextWantedAsync(id, int.MaxValue, ct);
    public record DownloadNextRequest(int Count);
    [Authorize(DownloadChapters), HttpPost("{id:int}/download/next")]
    public Task<IActionResult> DownloadNext(int id, DownloadNextRequest request, CancellationToken ct) =>
        request.Count < 1
            ? Task.FromResult<IActionResult>(Fail("error.series.invalidDownloadCount"))
            : QueueNextWantedAsync(id, request.Count, ct);
    async Task<IActionResult> QueueNextWantedAsync(int id, int count, CancellationToken ct) {
        var series = await db.Series.Where(s => s.Id == id).Select(s => new { s.Title, s.ArchivedAt }).FirstOrDefaultAsync(ct);
        if (series is null) return NotFound();
        if (series.ArchivedAt is not null) return ConflictMsg("error.series.archived");
        var title = series.Title;
        var chapters = await db.Chapters.Where(c => c.SeriesId == id).ToListAsync(ct);
        return await QueueChaptersAsync(id, title, Chapter.NextWanted(chapters, count), ct);
    }

    async Task<IActionResult> QueueChaptersAsync(int seriesId, string title, IReadOnlyList<int> chapterIds, CancellationToken ct) {
        var result = await downloadQueue.EnqueueChaptersAsync(chapterIds, DownloadOrigin.Manual, currentUser.UserId, ct);
        var queuedItemIds = result.Queued.Select(item => item.Id).ToList();
        await downloadBatches.QueuedAsync(seriesId, title, queuedItemIds);
        return result.Error is not null
            ? BadRequest(new { error = Localizer.Get(result.Error), queued = queuedItemIds.Count })
            : Ok(new { queued = queuedItemIds.Count });
    }

    [Authorize(EditMetadata), HttpPost("{id:int}/refresh")]
    public async Task<IActionResult> Refresh(int id, CancellationToken ct) {
        var series = await db.Series.Where(s => s.Id == id).Select(s => new { s.ArchivedAt }).FirstOrDefaultAsync(ct);
        if (series is null) return NotFound();
        if (series.ArchivedAt is not null) return ConflictMsg("error.series.archived");
        var newChapters = await chapterSyncService.SyncSeriesAsync(id, ct);
        return Ok(new { newChapters = newChapters.Count });
    }

    [Authorize(EditMetadata), HttpPost("{id:int}/rescan")]
    public async Task<IActionResult> Rescan(int id, CancellationToken ct) {
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        if (series.RootFolder is null) return Fail("error.series.noRootFolder");

        if (series.ArchivedAt is null)
            try { await chapterSyncService.SyncSeriesAsync(id, ct); } catch (Exception ex) {

                logger.LogWarning(ex, "Chapter sync failed during rescan of series {Id}", id);
            }
        var result = await cbzLinkService.RescanSeriesAsync(series, ct);
        return result.RootUnavailable ? Fail("error.series.rootUnavailable") : Ok(result);
    }

    [Authorize(EditMetadata), HttpPost("{id:int}/relink/plan")]
    public async Task<IActionResult> RelinkPlan(int id, RelinkPlanRequest request, CancellationToken ct) {
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        if (series.RootFolder is null) return Fail("error.series.noRootFolder");
        return Ok(await relinkPlanner.PlanAsync(series, request.Options, ct));
    }

    [Authorize(EditMetadata), HttpPost("{id:int}/relink")]
    public async Task<IActionResult> Relink(int id, RelinkRequest request, CancellationToken ct) {
        if (request.DeleteSuperseded && !currentUser.Has(MakiPermission.DeleteSeries)) return Forbid();

        using var seriesLock = await SeriesLocks.SeriesAsync(id, ct);
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        if (series.RootFolder is null) return Fail("error.series.noRootFolder");
        if (await HasActiveDownloadAsync(id, ct)) return ConflictMsg("error.series.activeDownloadRelink");
        return Ok(await relinkPlanner.ApplyAsync(series, request.Options, request.DeleteSuperseded, request.ConfirmedSuperseded ?? [], ct));
    }

    Task<bool> HasActiveDownloadAsync(int seriesId, CancellationToken ct) =>
        db.DownloadQueue.AnyAsync(q => q.SeriesId == seriesId && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed &&
            q.Status != QueueStatus.Cancelled && q.Status != QueueStatus.Waiting, ct);
    public record RelinkPlanRequest(string[]? ExcludedPaths, int[]? PinnedChapterIds) {
        public RelinkOptions Options => new(ExcludedPaths ?? [], PinnedChapterIds ?? []);
    }

    public record RelinkRequest(string[]? ExcludedPaths, int[]? PinnedChapterIds, bool DeleteSuperseded, string[]? ConfirmedSuperseded = null)
        : RelinkPlanRequest(ExcludedPaths, PinnedChapterIds);
    [HttpGet("lookup")]
    public async Task<IActionResult> Lookup(CancellationToken ct) {
        var titleLanguage = await TitleLanguageAsync(ct);
        var rows = await db.Series.AsNoTracking().OrderBy(s => s.Id)
            .Select(s => new { s.Id, s.MangaBakaId, s.CoverPath, s.LastMetadataRefresh, s.ArchivedAt, s.Title, s.OriginalTitle, s.AltTitles })
            .ToListAsync(ct);
        return Ok(rows.Select(
        s => new SeriesLookupDto(
            s.Id, s.MangaBakaId, SeriesDto.CoverUrlFor(s.Id, s.CoverPath, s.LastMetadataRefresh), s.ArchivedAt != null,
            SeriesDto.DisplayTitleFor(s.Title, s.OriginalTitle, s.AltTitles, titleLanguage))));
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) => Ok(await ListRowsAsync(null, ct));
    [HttpGet("summary")]
    public async Task<IActionResult> Summary([FromQuery] int[] ids, CancellationToken ct) =>
        Ok(ids.Length == 0 ? [] : await ListRowsAsync([.. ids.Distinct()], ct));
    async Task<List<SeriesDto>> ListRowsAsync(int[]? ids, CancellationToken ct) =>
        await LibraryListRows.BuildAsync(db, sourceAvailability, mangaBakaStore, appSettings, await TitleLanguageAsync(ct), logger, ids, ct, coverAccents);
    async Task<(double? Rating, SeriesNotificationMode NotificationMode, double? ProvisionalRating,
        double? ProvisionalAtChapter, bool Finished, ReadingStatus Status, bool StatusAuto,
        IReadOnlyDictionary<string, int>? RatingBreakdown)> UserStateForAsync(int seriesId, CancellationToken ct) {
        var state = await db.UserSeriesStates.Where(x => x.SeriesId == seriesId)
            .Select(
        x => new { x.Rating, x.NotificationMode, x.ProvisionalRating, x.ProvisionalAtChapter, x.Status, x.StatusAuto, x.RatingBreakdownJson})
            .FirstOrDefaultAsync(ct);
        var finished = await db.ReadingStates.AnyAsync(r => r.SeriesId == seriesId && r.Finished, ct);
        return (state?.Rating, state?.NotificationMode ?? SeriesNotificationMode.Default,
            state?.ProvisionalRating, state?.ProvisionalAtChapter, finished,
            state?.Status ?? ReadingStatus.PlanToRead, state?.StatusAuto ?? false,
            RatingBreakdown.Parse(state?.RatingBreakdownJson));
    }

    [HttpGet("{id:int}/files")]
    public async Task<IActionResult> Files(int id, [FromServices] UpgradeEvaluationService upgrades, [FromServices] IMemoryCache cache, CancellationToken ct) {
        var series = await db.Series.AsNoTracking().Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        if (series.RootFolder is null) return Fail("error.series.noRootFolder");
        var records = await db.ChapterFiles.AsNoTracking().Where(f => f.SeriesId == id).ToListAsync(ct);
        var chapters = await db.Chapters.Where(c => c.SeriesId == id && c.ChapterFileId != null)
            .Select(c => new { c.ChapterFileId, c.Number, c.Language })
            .ToListAsync(ct);
        var evaluator = await upgrades.ForSeriesAsync(id, ct);
        var languageByFile = chapters.GroupBy(c => c.ChapterFileId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.Number is null).ThenBy(c => c.Number).First().Language);

        var linkedFileIds = chapters.Select(c => c.ChapterFileId!.Value).ToHashSet();

        var chaptersByFile = chapters.GroupBy(c => c.ChapterFileId!.Value)
            .ToDictionary(
        g => g.Key,
        g => g.Where(c => c.Number != null).OrderBy(c => c.Number).Select(c => c.Number!.Value.ToString("0.###", Inv)).ToList());

        var diskByRelPath = new Dictionary<string, (string RelPath, string AbsPath)>(OrdIgnoreCase);
        var folders = await SeriesFolders.ForAsync(db, series, ct);
        foreach (var folder in folders) {
            var seriesDir = Path.Combine(series.RootFolder.Path, folder);
            if (!Directory.Exists(seriesDir)) continue;
            foreach (var f in Directory.GetFiles(seriesDir, "*", SearchOption.AllDirectories).Where(ComicFile.IsComic).OrderBy(f => f, Ord)) {
                var relPath = Path.Combine(folder, Path.GetRelativePath(seriesDir, f));
                diskByRelPath.TryAdd(LibraryPaths.ComparisonKey(relPath), (relPath, f));
            }
        }
        SeriesFilesSummary.Remember(cache, id, series.RootFolder.Path, folders,
            records.Select(r => new SeriesFilesSummary.FileRecord(r.Id, r.RelativePath)), diskByRelPath.Keys);
        List<SeriesFileDto> files = [];
        var seenRelPaths = new HashSet<string>(OrdIgnoreCase);

        foreach (var record in records) {
            var key = LibraryPaths.ComparisonKey(record.RelativePath);
            seenRelPaths.Add(key);
            var present = diskByRelPath.TryGetValue(key, out var disk);
            var absPath = disk.AbsPath;
            var parsed = ReleaseNameParser.ParseFileName(record.RelativePath);
            var mapped = chaptersByFile.GetValueOrDefault(record.Id, []);
            var status = !present ? "missing"
                : linkedFileIds.Contains(record.Id) ? "linked" : parsed.IsRecognized ? "unlinked" : "unrecognized";
            files.Add(
        new SeriesFileDto(
                record.RelativePath, Path.GetFileName(record.RelativePath), present ? new FileInfo(absPath!).Length : record.Size,
                record.SourceName, present, status, ParsedLabel(parsed), parsed.IsVolume, mapped,
                parsed.Number ?? (decimal?)parsed.Volume,
                evaluator?.Quality(record, languageByFile.GetValueOrDefault(record.Id)) ?? ChapterFileQualityDto.From(record)));
        }

        foreach (var (key, (relPath, absPath)) in diskByRelPath) {
            if (seenRelPaths.Contains(key)) continue;
            var parsed = ReleaseNameParser.ParseFileName(relPath);
            files.Add(
        new SeriesFileDto(
                relPath, Path.GetFileName(relPath), new FileInfo(absPath).Length, null, true,
                parsed.IsRecognized ? "unlinked" : "unrecognized", ParsedLabel(parsed), parsed.IsVolume, [],
                parsed.Number ?? (decimal?)parsed.Volume, null));
        }
        return Ok(files.OrderBy(f => f.SortKey is null).ThenBy(f => f.SortKey)
            .ThenBy(f => f.RelativePath, OrdIgnoreCase));
    }

    [HttpGet("{id:int}/files/summary")]
    public async Task<IActionResult> FilesSummary(int id, [FromServices] IMemoryCache cache, CancellationToken ct) {
        if (!await db.Series.AnyAsync(s => s.Id == id, ct)) return NotFound();
        var summary = await SeriesFilesSummary.ForAsync(db, cache, id, ct);
        return summary is null ? Fail("error.series.noRootFolder") : Ok(summary);
    }

    [Authorize(DeleteSeries), HttpDelete("{id:int}/files")]
    public async Task<IActionResult> DeleteFiles(
        int id, [FromBody] string[] relativePaths, [FromServices] ChapterFileDeletion deletion, CancellationToken ct,
        bool permanent = false) {
        if (relativePaths.Length == 0) return Fail("error.series.noFilesSelected");
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        if (series.RootFolder is null) return Fail("error.series.noRootFolder");

        using var seriesLock = await SeriesLocks.SeriesAsync(id, ct);
        var files = await db.ChapterFiles.Where(f => f.SeriesId == id && relativePaths.Contains(f.RelativePath)).ToListAsync(ct);
        var everything = relativePaths
            .Select(p => LibraryPaths.ResolveForDelete(series.RootFolder.Path, LibraryPaths.ComparisonKey(p)))
            .OfType<string>();
        if (!permanent && deletion.Bin.Refusal(series.RootFolder.Path, everything) is { } refusal)
            return BinRefusedMsg(refusal);

        var (strayDeleted, strayFailed) = await DeleteStrayFilesAsync(
            series, relativePaths.Except(files.Select(f => f.RelativePath), Ord).ToList(),
            deletion, permanent, ct);

        var result = await deletion.DeleteAsync(series, files, ct, permanent ? null : RecycleReason.DeleteFile);
        return Ok(new { deleted = strayDeleted + result.Deleted + result.Kept, failed = strayFailed + result.Failed });
    }

    async Task<(int Deleted, int Failed)> DeleteStrayFilesAsync(Series series, List<string> relativePaths, ChapterFileDeletion deletion, bool permanent, CancellationToken ct) {
        if (relativePaths.Count == 0) return (0, 0);
        var rootPath = series.RootFolder!.Path;
        var folders = await SeriesFolders.ForAsync(db, series, ct);

        var recorded = await deletion.ClaimedAsync(
        relativePaths.Select(p => LibraryPaths.ResolveForDelete(rootPath, LibraryPaths.ComparisonKey(p))).OfType<string>().ToList(),
        new HashSet<int>(), ct);
        var failed = 0;
        var permanentDeleted = 0;
        List<RecycleBinEntry> entries = [];
        foreach (var path in relativePaths) {
            var key = LibraryPaths.ComparisonKey(path);
            var absolute = LibraryPaths.ResolveForDelete(rootPath, key);
            if (absolute is null || recorded.Contains(absolute) || !ComicFile.IsComic(absolute) ||
                LibraryPaths.TopFolder(key) is not { } top || !folders.Contains(top, LibraryPaths.FolderComparer) ||
                !System.IO.File.Exists(absolute)) {
                logger.LogWarning("Refusing to delete {File}: not an unrecorded comic in the folders of series {SeriesId}", path, series.Id);
                failed++;
                continue;
            }
            if (!permanent) entries.Add(deletion.Bin.Record(series, rootPath, key, absolute, null, [], RecycleReason.DeleteFile));
            else if (deletion.DeleteFromDisk(absolute)) permanentDeleted++;
            else failed++;
        }
        if (entries.Count == 0) return (permanentDeleted, failed);
        await db.SaveChangesAsync(ct);
        var deleted = 0;
        List<RecycleBinEntry> stuck = [];
        foreach (var entry in entries)
            if (await deletion.Bin.MoveInAsync(entry, CancellationToken.None)) deleted++;
            else {
                failed++;
                stuck.Add(entry);
            }
        await deletion.Bin.ForgetAsync(stuck);
        return (deleted, failed);
    }

    static string? ParsedLabel(ParsedReleaseFile parsed) {
        if (parsed.IsChapter) return $"Ch.{parsed.Number!.Value.ToString("0.###", CultureInfo.InvariantCulture)}";
        if (parsed.IsVolume)
            return parsed.VolumeEnd is { } end && end != parsed.Volume ? $"Vol.{parsed.Volume}-{end}" : $"Vol.{parsed.Volume}";
        return null;
    }

    [HttpGet("{id:int}/scrobble")]
    public async Task<IActionResult> Scrobble(int id, CancellationToken ct) {
        var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        var keys = new[] { series.Title, series.FolderName }.Select(n => ScrobbleMatching.NormalizeTitle(n ?? ""))
            .Where(k => k.Length > 0)
            .ToHashSet();
        bool Matches(string title) => keys.Contains(ScrobbleMatching.NormalizeTitle(title));

        var stateTitles = await db.ScrobbleSyncStates.AsNoTracking().Select(s => new { s.KavitaSeriesId, s.Title }).ToListAsync(ct);
        var unmatchedTitles = await db.ScrobbleUnmatched.AsNoTracking().Select(u => new { u.KavitaSeriesId, u.Title }).ToListAsync(ct);
        var mappingTitles = await db.ScrobbleMappings.AsNoTracking().Select(m => new { m.KavitaSeriesId, m.Title }).ToListAsync(ct);
        var kavitaIds = stateTitles.Where(s => Matches(s.Title)).Select(s => s.KavitaSeriesId)
            .Concat(unmatchedTitles.Where(u => Matches(u.Title)).Select(u => u.KavitaSeriesId))
            .Concat(mappingTitles.Where(m => m.Title.Length > 0 && Matches(m.Title)).Select(m => m.KavitaSeriesId))
            .ToHashSet();
        var kavitaIdList = kavitaIds.ToList();
        var states = kavitaIdList.Count > 0
            ? await db.ScrobbleSyncStates.AsNoTracking().Where(s => kavitaIdList.Contains(s.KavitaSeriesId)).ToListAsync(ct)
            : [];
        var unmatched = kavitaIdList.Count > 0
            ? await db.ScrobbleUnmatched.AsNoTracking().Where(u => kavitaIdList.Contains(u.KavitaSeriesId)).ToListAsync(ct)
            : [];
        var allMappings = kavitaIdList.Count > 0
            ? await db.ScrobbleMappings.AsNoTracking().Where(m => kavitaIdList.Contains(m.KavitaSeriesId)).ToListAsync(ct)
            : [];
        var nativeStates = await db.SeriesScrobbleStates.AsNoTracking().Where(s => s.SeriesId == id).ToListAsync(ct);
        var kavitaConfigured =
            !Blank(await appSettings.GetAsync(KavitaUrl, ct)) &&
            !Blank(await appSettings.GetAsync(KavitaApiKey, ct));
        var hasCrossIds = series.MalId != null || series.AniListId != null || series.MangaBakaId != null || series.KitsuId != null || !Empty(series.MangaUpdatesId);

        if (!kavitaConfigured && kavitaIds.Count == 0 && nativeStates.Count == 0 && !hasCrossIds)
            return Ok(new SeriesScrobbleDto(false, false, null, []));
        var mappings = allMappings.Where(m => kavitaIds.Contains(m.KavitaSeriesId)).ToList();
        List<SeriesScrobbleServiceDto> serviceDtos = [];
        var anyConnected = false;
        foreach (var tracker in scrobbler.Trackers) {
            var connected = await tracker.ConfiguredAsync(ct) && await tracker.AuthenticatedAsync(currentUser.UserId, ct);
            anyConnected |= connected;
            var mapping = mappings.FirstOrDefault(m => m.Service == tracker.Name);
            var kavitaState = states.FirstOrDefault(s => s.Service == tracker.Name && kavitaIds.Contains(s.KavitaSeriesId));
            var nativeState = nativeStates.FirstOrDefault(s => s.Service == tracker.Name);
            var review = unmatched.FirstOrDefault(u => u.Service == tracker.Name && kavitaIds.Contains(u.KavitaSeriesId));
            if (!connected && mapping is null && kavitaState is null && nativeState is null && review is null) continue;
            var useNative = nativeState is not null && (kavitaState is null || nativeState.SyncedAt > kavitaState.SyncedAt);
            var chapter = useNative ? nativeState!.Chapter : kavitaState?.Chapter ?? 0;
            var volume = useNative ? nativeState!.Volume : kavitaState?.Volume ?? 0;
            var status = useNative ? nativeState!.Status : kavitaState?.Status;
            var syncedAt = useNative ? nativeState!.SyncedAt : kavitaState?.SyncedAt;
            var error = useNative ? nativeState!.Error : kavitaState?.Error;
            var nativeId = mapping is null ? NativeRemoteId(series, tracker.Name) : null;
            var remoteId = mapping is { RemoteId.Length: > 0 } ? mapping.RemoteId : nativeId;
            var method = mapping?.Method ?? (nativeId is null ? null : "library");
            var candidates = review is null
                ? []
                : JsonSerializer.Deserialize<List<ScrobbleService.CandidateDto>>(review.CandidatesJson) ?? [];
            serviceDtos.Add(
        new SeriesScrobbleServiceDto(
                tracker.Name, tracker.Label, connected, remoteId, method, remoteId is null ? null : tracker.EntryUrl(remoteId),
                chapter, volume, status, syncedAt, ScrobbleService.RenderError(error, tracker.Label, Localizer), review?.Reason,
                candidates));
        }
        return Ok(new SeriesScrobbleDto(
            anyConnected, kavitaIds.Count > 0 || nativeStates.Count > 0, kavitaIds.Count > 0 ? kavitaIds.Min() : null, serviceDtos));
    }

    static string? NativeRemoteId(Series series, string service) => service switch {
        "mal" => series.MalId?.ToString(Inv),
        "anilist" => series.AniListId?.ToString(Inv),
        "mangabaka" => series.MangaBakaId?.ToString(Inv),
        "kitsu" => series.KitsuId?.ToString(Inv),
        "mangaupdates" => Empty(series.MangaUpdatesId) ? null : series.MangaUpdatesId,
        _ => null,
    };
    [HttpGet("{id:int}/related")]
    public async Task<IActionResult> Related(int id, [FromServices] HiddenContentService hidden, CancellationToken ct) {
        var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        if (series.MangaBakaId is not int mangaBakaId || !await mangaBakaStore.IsAvailableAsync(ct))
            return Ok(Array.Empty<object>());
        var libraryIds = await db.Series.Where(s => s.MangaBakaId != null).Select(s => (long)s.MangaBakaId!.Value).ToListAsync(ct);
        var related = await mangaBakaStore.GetRelatedAsync([mangaBakaId], new HashSet<long>(libraryIds), ContentRating.Allowed(currentUser.MaxContentRating), ct);
        var suppressed = await recommendationFeedback.SuppressedAsync(currentUser.UserId, ct);
        return Ok(
            HiddenContentService.Without(related.Where(r => !long.TryParse(r.ProviderId, out var providerId) || !suppressed.Contains(providerId)).ToList(), await hidden.PredicateAsync(related, ct)).Select(r => r.SlimForWire()).ToList());
    }

    [HttpGet("{id:int}/reading-stats")]
    public async Task<IActionResult> ReadingStats(int id, [FromServices] SeriesReadingStatsService readingStats, CancellationToken ct) {
        var series = await db.Series.AsNoTracking().Where(s => s.Id == id).Select(s => new { s.Type }).FirstOrDefaultAsync(ct);
        if (series is null) return NotFound();
        var stats = await readingStats.ForAsync(currentUser.UserId, id, series.Type, UtcNow, ct);
        return stats is null ? NoContent() : Ok(stats);
    }

    [HttpGet("{id:int}/similar")]
    public async Task<IActionResult> Similar(int id, [FromServices] HiddenContentService hidden, CancellationToken ct) {
        var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        if (series.MangaBakaId is not int mangaBakaId || !await mangaBakaStore.IsAvailableAsync(ct))
            return Ok(Array.Empty<object>());
        var pool = await similarSeries.GetAsync(mangaBakaId, ContentRating.Allowed(currentUser.MaxContentRating), ct);
        if (pool.Count == 0) return Ok(Array.Empty<object>());

        var owned = await db.Series.Where(s => s.MangaBakaId != null).Select(s => (long)s.MangaBakaId!.Value).ToListAsync(ct);
        var ownedSet = new HashSet<long>(owned);
        var suppressed = await recommendationFeedback.SuppressedAsync(currentUser.UserId, ct);
        var visible = HiddenContentService.Without(pool, await hidden.PredicateAsync(pool, ct));
        return Ok(
            visible.Where(r => !long.TryParse(r.ProviderId, out var providerId) || !ownedSet.Contains(providerId) && !suppressed.Contains(providerId)).Take(RailSize).Select(r => r.SlimForWire()).ToList());
    }

    [HttpGet("{id:int}")]
    public async Task<IActionResult> Get(
        int id, [FromServices] ReadFileCleanupService readFileCleanup, CancellationToken ct,
        [FromServices] ReleaseOutlookService? outlooks = null) {
        var series = await db.Series.AsNoTracking().Include(s => s.UserTags).Include(s => s.RootFolder)
            .FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        var tallies = await LibraryListRows.ChapterTalliesAsync(db.Chapters.Where(c => c.SeriesId == id), ReadCounts.Read(db), ct);
        tallies.TryGetValue(id, out var counts);
        var (total, withFile, known) = (counts?.Wanted ?? 0, counts?.WithFile ?? 0, counts?.Known ?? 0);
        var active = await db.DownloadQueue
            .Where(q => q.SeriesId == id && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled &&
                        q.Status != QueueStatus.Waiting)
            .Select(q => q.Status)
            .ToListAsync(ct);
        var queued = active.Count(status => status is QueueStatus.Queued or QueueStatus.RateLimited);

        var readRows = await ReadCounts.Read(db).CountAsync(p => p.SeriesId == id, ct);
        int? readCount = readRows > 0 ? readRows : null;
        var unmonitorSpecials = await LibraryListRows.UnmonitorSpecialsAsync(appSettings, ct);
        var progress = LibraryListRows.ProgressTotals(counts, readCount);
        var userState = await db.UserSeriesStates.Where(x => x.SeriesId == id)
            .Select(
        x => new { x.Rating, x.ProvisionalRating, x.ProvisionalAtChapter, x.NotificationMode, x.ReaderPrefsJson, x.ReadingProfileId, x.PendingRatingCheckpoint, x.Status, x.StatusAuto, x.RatingBreakdownJson})
            .FirstOrDefaultAsync(ct);
        var finished = await db.ReadingStates.AnyAsync(r => r.SeriesId == id && r.Finished, ct);
        var readerPrefs = await readingProfiles.ResolveForAsync(series.Type, userState?.ReaderPrefsJson, userState?.ReadingProfileId, ct);
        var estimateMode = ReadingTimeEstimateService.ModeFor(series.Type, readerPrefs);

        var estimateTotal = Max(series.TotalChapters ?? 0, total > 0 ? total : known);
        var estimate = await readingTimeEstimates.EstimateAsync(id, estimateTotal, readRows, estimateMode, ct);
        var pendingProposalId = await db.TorrentProposals.Where(p => p.SeriesId == id && p.Status == TorrentProposalStatus.Pending)
            .OrderByDescending(p => p.CreatedAtUtc)
            .Select(p => (int?)p.Id)
            .FirstOrDefaultAsync(ct);
        var upscaling = await UpscaleOptions.LoadAsync(appSettings, ct);
        var dto = SeriesDto.FromEntity(
            series, total, withFile, known, queued, active.Count - queued, readCount,
            rating: userState?.Rating, isAdmin: currentUser.Has(MakiPermission.Admin),
            notificationMode: userState?.NotificationMode ?? SeriesNotificationMode.Default,
            titleLanguage: await TitleLanguageAsync(ct)) with {
            RemovedChapterCount = counts?.Removed ?? 0,
            ProgressTotal = progress.Total,
            ProgressHave = progress.Have,
            ProgressReadable = progress.Readable,
            ProgressRead = progress.Read,
            ListedSpecials = progress.ListedSpecials,
            ProgressSkipped = progress.Skipped,
            ProvisionalRating = userState?.ProvisionalRating,
            ProvisionalAtChapter = userState?.ProvisionalAtChapter,
            RatingBreakdown = RatingBreakdown.Parse(userState?.RatingBreakdownJson),
            Finished = finished,
            ReadingStatus = (userState?.Status ?? ReadingStatus.PlanToRead).ToString(),
            ReadingStatusAuto = userState?.StatusAuto ?? false,
            PrepareAhead = upscaling is { Enabled: true, PrepareAhead.Enabled: true }
                ? new SeriesPrepareAheadDto(series.PrepareChapters, upscaling.PrepareAhead.Chapters, upscaling.PrepareAhead.Days)
                : null,
            RatingCheckpoint = userState?.Rating is null && !finished
                ? RatingCheckpointService.WireName(userState?.PendingRatingCheckpoint ?? default)
                : null,
            ReadFileCleanupActive = ReadFileCleanupService.AppliesTo(series.ReadFileCleanup, await readFileCleanup.OptionsAsync(ct)),
            PendingProposalId = pendingProposalId,
            VolumeHold = await VolumeHoldAsync(id, ct),
            ArchiveHintEligible = currentUser.Has(MakiPermission.ArchiveSeries) &&
                                  await SeriesArchiveService.FinishedHintAsync(db, series, ct),
            RateHintEligible = await RateHintAsync(db, id, ct),
            CompleteHintLeftOut = series.Status == SeriesStatus.Completed
                ? await SeriesCompletion.AskAsync(db, currentUser.UserId, series,
                    async () => outlooks is not null && ReleaseOutlookService.ExpectsMore(await outlooks.ForSeriesAsync(id, ct)),
                    unmonitorSpecials, ct)
                : null,
            ReadTimeEstimate = estimate is null
                ? null
                : new ReadingTimeEstimateDto(estimate.Seconds, estimate.RemainingChapters, estimate.Style, estimate.SampleChapters, estimate.SeriesSpecific)
        };
        return Ok(dto);
    }

    [Authorize(AddSeries), HttpPost]
    public async Task<IActionResult> Add(AddSeriesRequest request, CancellationToken ct) {
        if (request.AddedFrom is not null and not ("library" or "recommendation"))
            return Fail("error.series.unsupportedAddOrigin");

        if (request.ClientMutationId is not { } clientMutationId || clientMutationId == Guid.Empty)
            return Fail("error.series.mutationIdRequired");
        if (request.UpgradeProfileId is { } profileId && !await db.UpgradeProfiles.AnyAsync(p => p.Id == profileId, ct))
            return Fail("error.upgrades.profileNotFound");

        var everyFolder = currentUser.AllRootFolders || currentUser.Has(MakiPermission.Admin);
        if (!everyFolder && request.RootFolderId is int chosen && !currentUser.RootFolderIds.Contains(chosen))
            return Fail("error.series.rootFolderNotFound");

        var result = await seriesCreation.CreateAsync(
            request.MetadataProviderId, request.RootFolderId, request.Monitored, request.MonitorNewItems, ct,
            deferSourceMatching: true, incognito: request.Incognito, attributedUserId: currentUser.UserId,
            addedFrom: request.AddedFrom, clientMutationId: clientMutationId, upgradeProfileId: request.UpgradeProfileId,
            usableRootFolderIds: everyFolder ? null : currentUser.RootFolderIds.ToList());
        if (result.Series is null) {

            if (result.Error is SeriesCreationError.ArchivedInLibrary && result.ExistingSeriesId is int archivedId
                && await db.Series.AnyAsync(s => s.Id == archivedId, ct))
                return this.ArchivedExists(Localizer, archivedId);
            return result.Error switch {
                SeriesCreationError.RootFolderNotFound => Fail("error.series.rootFolderNotFound"),
                SeriesCreationError.MetadataNotFound => Fail("error.series.metadataNotFound"),
                SeriesCreationError.MutationIdReused => ConflictMsg("error.series.mutationIdReused"),

                SeriesCreationError.OperationResultGone => GoneMsg("error.series.addResultGone"),
                _ => ConflictMsg("error.series.alreadyExists"),
            };
        }
        var response = SeriesDto.FromEntity(result.Series, titleLanguage: await TitleLanguageAsync(ct)) with {
                  Warnings = result.Warnings.Count > 0 ? result.Warnings : null,
                  Operation = new SeriesOperationDto(
        clientMutationId,
        result.Warnings.Count > 0 ? "committed-with-warnings" : result.Series.SourceMatchPending ? "setup-pending" : "committed",
        result.Series.Id,
        await db.RecommendationProfileStates.Where(x => x.UserId == currentUser.UserId).Select(x => x.SignalRevision).FirstOrDefaultAsync(ct))
              };
        return result.Replayed && result.Series.SourceMatchPending
            ? AcceptedAtAction(nameof(Get), new { id = result.Series.Id }, response)
            : CreatedAtAction(nameof(Get), new { id = result.Series.Id }, response);
    }

    [Authorize(DeleteSeries), HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(
        int id, bool deleteFiles, [FromServices] ChapterFileDeletion deletion, CancellationToken ct,
        bool permanent = false) {
        var bin = deletion.Bin;
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        using var seriesLock = await SeriesLocks.SeriesAsync(id, ct);

        if (await SeriesLocks.InFlight(db.DownloadQueue).AnyAsync(q => q.SeriesId == id, ct))
            return ConflictMsg("error.series.activeDownloadDelete");

        var diskPlan = series.RootFolder is null ? null : await PlanSeriesDiskDeleteAsync(series, deleteFiles, ct);

        List<RecycleBinEntry> binned = [];
        List<string> doomed = [];
        if (diskPlan is not null && deleteFiles) {
            var targets = await SeriesBinTargetsAsync(series, diskPlan, deletion, ct);
            if (permanent) {
                doomed = targets.Select(t => t.Absolute).ToList();
                targets = [];
            } else if (bin.Refusal(series.RootFolder!.Path, targets.Select(t => t.Absolute)) is { } refusal)
                return BinRefusedMsg(refusal);
            var chapters = (await db.Chapters.Where(c => c.SeriesId == id && c.ChapterFileId != null).ToListAsync(ct))
                .ToLookup(c => c.ChapterFileId!.Value);
            binned = targets
                .Select(t => bin.Record(series, series.RootFolder!.Path, t.Relative, t.Absolute, t.File,
                    t.File is null ? [] : chapters[t.File.Id], RecycleReason.SeriesDelete))
                .ToList();
        }
        var payload = await SeriesRemovalRecord.PayloadAsync(series, mangaBakaStore, logger, ct);
        var title = series.Title;
        var seriesKey = SeriesIdentity.For(series);

        var tagIds = await db.SeriesTags.Where(st => st.SeriesId == id).Select(st => st.TagId).ToListAsync(ct);
        var fileIds = await db.ChapterFiles.Where(f => f.SeriesId == id).Select(f => f.Id).ToListAsync(ct);
        await SeriesRemovalRecord.BumpRecommendationOwnersAsync(db, id, ct);
        db.Series.Remove(series);
        await db.SaveChangesAsync(ct);
        foreach (var fileId in fileIds) archives?.Invalidate(fileId);
        archives?.InvalidateSeriesPageSlices(id);
        if (diskPlan is not null) await DeleteSeriesFromDiskAsync(diskPlan, binned, doomed, deletion, id);

        if (series.MangaBakaId is int removedMangaBakaId) await ImportListService.MarkRemovedAsync(db, removedMangaBakaId, ct);
        coverService.DeleteCover(id);
        await stats.RecordAsync(
            StatsEventType.SeriesRemoved, null, title, payloadJson: payload, seriesKey: seriesKey,
            hiddenAfterRemoval: series.Incognito == IncognitoMode.Full, ct: ct);

        var locale = await locales.DefaultAsync(ct);
        notifications.Dispatch(
        NotificationEventType.SeriesRemoved,
        new NotificationMessage(
            NotificationEventType.SeriesRemoved, Title: Localizer.GetFor(locale, "notify.series.removed.title"),
            Body: Localizer.GetFor(locale, "notify.series.removed.body", new { series = title, filesDeleted = deleteFiles ? "yes" : "no", }),
            SeriesTitle: title, SeriesTagIds: tagIds));
        return NoContent();
    }

    public record ArchiveSeriesRequest(bool RemoveFiles = false, bool Permanent = false);
    public record BulkArchiveSeriesRequest(List<int>? SeriesIds, bool RemoveFiles = false, bool Permanent = false);
    public record RemoveArchivedFilesRequest(bool Permanent = false);
    public record RestoreSeriesRequest(bool RedownloadRemoved = false);
    [Authorize(ArchiveSeries), HttpGet("{id:int}/archive-preview")]
    public async Task<IActionResult> ArchivePreview(int id, CancellationToken ct) {
        var series = await db.Series.AsNoTracking().Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        return Ok(
            new ArchivePreviewDto(
            FreeableBytes: await SeriesArchiveService.FreeableBytesAsync(db, series, ct),
            OtherActiveReaders: await SeriesArchiveService.OtherActiveReadersAsync(db, id, currentUser.UserId, UtcNow, ct),
            RedownloadableChapters: await SeriesArchiveService.RedownloadableChaptersAsync(db, id, ct)));
    }

    public sealed record ArchivePreviewDto(long FreeableBytes, int OtherActiveReaders, int RedownloadableChapters);
    [Authorize(ArchiveSeries), HttpPost("{id:int}/archive")]
    public async Task<IActionResult> Archive(int id, ArchiveSeriesRequest request, [FromServices] SeriesArchiveService archive, CancellationToken ct) {
        if (request.RemoveFiles && !currentUser.Permissions.Grants(MakiPermission.DeleteSeries)) return Forbid();
        var result = await archive.ArchiveAsync(id, request.RemoveFiles, request.Permanent, ct);
        return ArchiveResponse(result, () => Ok(new { deleted = result.FilesDeleted, failed = result.FilesFailed }));
    }

    [Authorize(ArchiveSeries), HttpPost("archive/bulk")]
    public async Task<IActionResult> ArchiveBulk(BulkArchiveSeriesRequest request, [FromServices] SeriesArchiveService archive, CancellationToken ct) {
        if (request.RemoveFiles && !currentUser.Permissions.Grants(MakiPermission.DeleteSeries)) return Forbid();
        var results = await archive.ArchiveManyAsync(request.SeriesIds ?? [], request.RemoveFiles, request.Permanent, ct);
        return Ok(new {
        results = results.Select(r => new { seriesId = r.SeriesId, ok = r.Result.Succeeded, notFound = r.Result.Status == SeriesArchiveStatus.NotFound, code = r.Result.ErrorKey, error = r.Result.ErrorKey is { } key ? Localizer.Get(key, null) : null, permanentDeleteAvailable = r.Result.Status == SeriesArchiveStatus.BinRefused, deleted = r.Result.FilesDeleted, failed = r.Result.FilesFailed})});
    }

    [Authorize(DeleteSeries), HttpPost("{id:int}/archive/removefiles")]
    public async Task<IActionResult> RemoveArchivedFiles(int id, RemoveArchivedFilesRequest request, [FromServices] SeriesArchiveService archive, CancellationToken ct) {
        var result = await archive.RemoveFilesAsync(id, request.Permanent, ct);
        return ArchiveResponse(result, () => Ok(new { deleted = result.FilesDeleted, failed = result.FilesFailed }));
    }

    [Authorize(ArchiveSeries), HttpPost("{id:int}/restore")]
    public async Task<IActionResult> Restore(int id, RestoreSeriesRequest request, [FromServices] SeriesArchiveService archive, CancellationToken ct) {
        if (request.RedownloadRemoved && !currentUser.Permissions.Grants(MakiPermission.DownloadChapters)) return Forbid();
        var result = await archive.RestoreAsync(id, request.RedownloadRemoved, ct);
        return ArchiveResponse(result, () => Ok(new { queued = result.Queued, queueError = result.QueueError is { } key ? Localizer.Get(key, null) : null }));
    }

    IActionResult ArchiveResponse(SeriesArchiveResult result, Func<IActionResult> ok) => result.Status switch {
        SeriesArchiveStatus.Ok => ok(),
        SeriesArchiveStatus.NotFound => NotFound(),
        SeriesArchiveStatus.Conflict => ConflictMsg(result.ErrorKey!),
        SeriesArchiveStatus.BinRefused => BinRefusedMsg(result.ErrorKey!),
        _ => Fail(result.ErrorKey!),
    };
    record SeriesDiskPlan(string? Folder, bool RemoveFolderWhole, List<string> Files, List<string> PruneIfEmpty, string? Trash, string? MakiCover);
    async Task<SeriesDiskPlan> PlanSeriesDiskDeleteAsync(Series series, bool deleteFiles, CancellationToken ct) {
        var rootPath = series.RootFolder!.Path;
        var folder = LibraryPaths.ResolveNoLinks(rootPath, series.FolderName);
        if (folder is null && LibraryPaths.Resolve(rootPath, series.FolderName) is { } linked && Directory.Exists(linked))
            logger.LogWarning("Leaving {Folder} on disk: it is or sits under a symbolic link or junction", linked);

        var shared = await SeriesFolders.SharedAsync(db, series, ct);
        if (shared)
            logger.LogWarning("Folder {Folder} is shared with another series; deleting only the files series {SeriesId} tracks",
                series.FolderName, series.Id);

        var extraFolders = (await SeriesFolders.ForAsync(db, series, ct)).Skip(1).ToList();
        var partialFolders = shared ? extraFolders.Append(series.FolderName).ToList() : extraFolders;
        List<string> files = [];
        if (deleteFiles) {
            var paths = await db.ChapterFiles.Where(f => f.SeriesId == series.Id).Select(f => f.RelativePath).ToListAsync(ct);
            files.AddRange(
                paths.Where(p => LibraryPaths.TopFolder(p) is { } top && partialFolders.Contains(top, LibraryPaths.FolderComparer)).Select(p => LibraryPaths.ResolveForDelete(rootPath, LibraryPaths.ComparisonKey(p))).OfType<string>());
        }
        var removeWhole = deleteFiles && !shared && folder is not null;
        var prune = extraFolders.Select(extra => LibraryPaths.ResolveNoLinks(rootPath, extra)).OfType<string>().ToList();
        if (!removeWhole && folder is not null) prune.Add(folder);

        var trash = UpgradeTrash.SeriesFolder(rootPath, series.Id);
        if (!deleteFiles) prune.Add(trash);

        var cover = folder is null ? null : Path.Combine(folder, "cover.jpg");
        var makiCover = removeWhole && cover is not null && coverService.IsMakiLibraryCover(series.Id, cover) ? cover : null;
        return new SeriesDiskPlan(folder, removeWhole, files, prune, deleteFiles ? trash : null, makiCover);
    }

    static bool IsMakiCover(SeriesDiskPlan plan, string path) =>
        plan.MakiCover is { } cover && LibraryPaths.FolderComparer.Equals(path, cover);
    static bool Present(string path) => System.IO.File.Exists(path) || new FileInfo(path).LinkTarget is not null;
    async Task<List<(string Absolute, string Relative, ChapterFile? File)>> SeriesBinTargetsAsync(Series series, SeriesDiskPlan plan, ChapterFileDeletion deletion, CancellationToken ct) {
        var rootPath = series.RootFolder!.Path;
        var rows = await db.ChapterFiles.Where(f => f.SeriesId == series.Id).OrderBy(f => f.Id).ToListAsync(ct);
        var tracked = new Dictionary<string, ChapterFile>(LibraryPaths.FolderComparer);
        foreach (var file in rows)
            if (LibraryPaths.ResolveForDelete(rootPath, LibraryPaths.ComparisonKey(file.RelativePath)) is { } absolute)
                tracked.TryAdd(absolute, file);
        var paths = new List<string>(plan.Files);
        if (plan is { RemoveFolderWhole: true, Folder: { } folder } && Directory.Exists(folder)) {
            var prefix = folder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            paths.AddRange(tracked.Keys.Where(p => p.StartsWith(prefix, OrdinalIgnoreCase)));
            paths.AddRange(LibraryPaths.EnumerateFilesNoLinks(folder).Where(p => !IsMakiCover(plan, p)));
        }
        var candidates = paths.Distinct(LibraryPaths.FolderComparer).Where(Present).ToList();
        var claimed = await deletion.ClaimedAsync(candidates, rows.Select(f => f.Id).ToHashSet(), ct);
        foreach (var kept in candidates.Where(claimed.Contains))
            logger.LogInformation("Leaving {File} on disk: another series' record still points at it", kept);
        return candidates.Where(p => !claimed.Contains(p))
            .Select(
            p => tracked.TryGetValue(p, out var file) ? (p, file.RelativePath, (ChapterFile?)file) : (p, Path.GetRelativePath(rootPath, p), null))
            .ToList();
    }

    async Task DeleteSeriesFromDiskAsync(SeriesDiskPlan plan, List<RecycleBinEntry> binned, List<string> doomed, ChapterFileDeletion deletion, int seriesId) {
        var bin = deletion.Bin;
        void Attempt(string path, Action delete) {
            try { delete(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                logger.LogWarning(ex, "Could not delete {Path} for removed series {SeriesId}", path, seriesId);
            }
        }
        List<RecycleBinEntry> stuck = [];
        foreach (var entry in binned)
            if (!await bin.MoveInAsync(entry, CancellationToken.None)) stuck.Add(entry);
        await bin.ForgetAsync(stuck);
        foreach (var file in doomed) deletion.DeleteFromDisk(file);
        if (plan is { RemoveFolderWhole: true, Folder: { } folder } && Directory.Exists(folder))
            Attempt(folder, () => PruneSeriesFolder(plan, folder, seriesId));
        foreach (var dir in plan.PruneIfEmpty) Attempt(dir, () => SeriesFolders.RemoveIfEmpty(dir));
        if (plan.Trash is { } trash && Directory.Exists(trash)) Attempt(trash, () => Directory.Delete(trash, recursive: true));
    }

    void PruneSeriesFolder(SeriesDiskPlan plan, string folder, int seriesId) {
        if (SeriesFolders.PruneTree(folder, plan.MakiCover) is var left and > 0)
            logger.LogWarning("Kept {Folder} for removed series {SeriesId}: {Count} entries are still in it", folder, seriesId, left);
    }

    public record MoveSeriesRequest(int RootFolderId, bool MoveFiles = true);
    [Authorize(EditMetadata), HttpPost("{id:int}/move")]
    public async Task<IActionResult> Move(int id, MoveSeriesRequest request, CancellationToken ct) {
        var result = await new SeriesMoveService(db, currentUser, kavitaScans, logger, archives)
            .MoveAsync(id, request.RootFolderId, request.MoveFiles, ct);
        switch (result.Failure) {
            case SeriesMoveFailure.NotFound: return NotFound();
            case SeriesMoveFailure.BadRequest: return Fail(result.ErrorKey!, result.Args);
            case SeriesMoveFailure.Conflict: return ConflictMsg(result.ErrorKey!, result.Args);
            case SeriesMoveFailure.ServerError: return ServerErrorMsg(result.ErrorKey!, result.Args);
        }
        var series = result.Series!;
        var moved = await UserStateForAsync(series.Id, ct);
        return Ok(
        SeriesDto.FromEntity(series, rating: moved.Rating, notificationMode: moved.NotificationMode, titleLanguage: await TitleLanguageAsync(ct)) with {
            ProvisionalRating = moved.ProvisionalRating, RatingBreakdown = moved.RatingBreakdown,
            ProvisionalAtChapter = moved.ProvisionalAtChapter, Finished = moved.Finished, ReadingStatus = moved.Status.ToString(),
            ReadingStatusAuto = moved.StatusAuto,
            Warnings = [Localizer.Get("error.series.folderMoved", new { from = result.FromPath, to = result.ToPath })]});
    }

    public record RenameSeriesRequest(List<int> SeriesIds);
    [Authorize(EditMetadata), HttpGet("{id:int}/rename/preview")]
    public async Task<IActionResult> RenamePreview(int id, CancellationToken ct) {
        var plan = await seriesRename.PlanAsync(id, ct);
        return plan is null ? NotFound() : Ok(plan);
    }

    [Authorize(EditMetadata), HttpPost("{id:int}/rename")]
    public async Task<IActionResult> Rename(
        int id,
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] RenameConfirmRequest? request,
        CancellationToken ct) {
        var result = await seriesRename.RenameAsync(id, request?.Fingerprint, ct);
        if (result.Error is null) return Ok(result);
        return result.Plan is null
            ? NotFound(new { error = result.Error })
            : Conflict(new { code = result.ErrorCode, error = result.Error, warnings = result.Warnings });
    }

    public record RenameConfirmRequest(string? Fingerprint);
    [Authorize(EditMetadata), HttpPost("rename")]
    public async Task<IActionResult> RenameMany(RenameSeriesRequest request, CancellationToken ct) =>
        Ok(await seriesRename.RenameManyAsync(request.SeriesIds ?? [], ct));
    public record BulkSeriesRequest(List<int>? SeriesIds);
    public record BulkMoveSeriesRequest(List<int>? SeriesIds, int RootFolderId, bool MoveFiles = true);
    public record BulkMonitorModeRequest(List<int>? SeriesIds, string Mode);
    [Authorize(EditMetadata), HttpPost("refresh/bulk")]
    public Task<IActionResult> RefreshBulk(BulkSeriesRequest request,
        [FromServices] SeriesBulkOperations operations, [FromServices] DataScope scope,
        [FromServices] IRequestLocale locale, CancellationToken ct) =>
        QueueBulkAsync(SeriesBulkAction.Refresh, request.SeriesIds, operations, scope, locale, ct);
    [Authorize(EditMetadata), HttpPost("rescan/bulk")]
    public Task<IActionResult> RescanBulk(BulkSeriesRequest request,
        [FromServices] SeriesBulkOperations operations, [FromServices] DataScope scope,
        [FromServices] IRequestLocale locale, CancellationToken ct) =>
        QueueBulkAsync(SeriesBulkAction.Rescan, request.SeriesIds, operations, scope, locale, ct);
    [Authorize(EditMetadata), HttpPost("refreshmetadata/bulk")]
    public Task<IActionResult> RefreshMetadataBulk(BulkSeriesRequest request,
        [FromServices] SeriesBulkOperations operations, [FromServices] DataScope scope,
        [FromServices] IRequestLocale locale, CancellationToken ct) =>
        QueueBulkAsync(SeriesBulkAction.RefreshMetadata, request.SeriesIds, operations, scope, locale, ct);
    [Authorize(DownloadChapters), HttpPost("searchmissing/bulk")]
    public Task<IActionResult> SearchMissingBulk(BulkSeriesRequest request,
        [FromServices] SeriesBulkOperations operations, [FromServices] DataScope scope,
        [FromServices] IRequestLocale locale, CancellationToken ct) =>
        QueueBulkAsync(SeriesBulkAction.SearchMissing, request.SeriesIds, operations, scope, locale, ct);
    [Authorize(EditMetadata), HttpPost("rename/bulk")]
    public Task<IActionResult> RenameBulk(BulkSeriesRequest request,
        [FromServices] SeriesBulkOperations operations, [FromServices] DataScope scope,
        [FromServices] IRequestLocale locale, CancellationToken ct) =>
        QueueBulkAsync(SeriesBulkAction.Rename, request.SeriesIds, operations, scope, locale, ct);
    [Authorize(EditMetadata), HttpPost("move/bulk")]
    public async Task<IActionResult> MoveBulk(BulkMoveSeriesRequest request,
        [FromServices] SeriesBulkOperations operations, [FromServices] DataScope scope,
        [FromServices] IRequestLocale locale, CancellationToken ct) {
        if (!await db.RootFolders.AnyAsync(f => f.Id == request.RootFolderId, ct)
            || (!currentUser.AllRootFolders && !currentUser.RootFolderIds.Contains(request.RootFolderId)))
            return Fail("error.series.rootFolderNotFound");
        return await QueueBulkAsync(SeriesBulkAction.Move, request.SeriesIds, operations, scope, locale, ct, request.RootFolderId, request.MoveFiles);
    }

    [HttpGet("bulk/{operationId:guid}")]
    public IActionResult BulkStatus(Guid operationId, [FromServices] SeriesBulkOperations operations) =>
        operations.Get(operationId, currentUser.UserId) is { } operation ? Ok(operation.Snapshot()) : NotFound();
    [HttpPost("bulk/{operationId:guid}/cancel")]
    public IActionResult CancelBulk(Guid operationId, [FromServices] SeriesBulkOperations operations) =>
        operations.TryCancel(operationId, currentUser.UserId) ? NoContent() : NotFound();
    [Authorize(EditMetadata), HttpPost("monitormode/bulk")]
    public async Task<IActionResult> SetMonitorModeBulk(BulkMonitorModeRequest request, CancellationToken ct) {
        if (!Enum.TryParse<NewChapterMonitorMode>(request.Mode, true, out var mode) || !Enum.IsDefined(mode))
            return Fail("error.series.unknownMonitorMode", new { mode = request.Mode });
        var wanted = (request.SeriesIds ?? []).Distinct().ToList();
        if (wanted.Count > SeriesBulkOperations.MaxSeries) return BadRequest();
        var visible = await VisibleSeriesAsync(wanted, ct);
        var ids = visible.ToList();
        var updated = ids.Count == 0
            ? 0
            : await db.Series.Where(s => ids.Contains(s.Id))
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.MonitorNewItems, mode), ct);
        return Ok(new { updated, skipped = wanted.Where(id => !visible.Contains(id)).ToList() });
    }

    async Task<IActionResult> QueueBulkAsync(SeriesBulkAction action, List<int>? ids,
        SeriesBulkOperations operations, DataScope scope, IRequestLocale locale, CancellationToken ct,
        int? rootFolderId = null, bool moveFiles = false) {
        var wanted = (ids ?? []).Distinct().ToList();
        if (wanted.Count > SeriesBulkOperations.MaxSeries) return BadRequest();
        var visible = await VisibleSeriesAsync(wanted, ct);
        var queued = wanted.Where(visible.Contains).ToList();
        var skipped = wanted.Where(id => !visible.Contains(id)).ToList();
        if (queued.Count == 0) return Ok(new { operationId = (Guid?)null, total = 0, skipped });
        var operation = operations.Enqueue(action, queued, SeriesBulkCaller.From(currentUser, scope, locale.Locale), rootFolderId, moveFiles);
        return Accepted(new { operationId = (Guid?)operation.Id, total = queued.Count, skipped });
    }

    async Task<HashSet<int>> VisibleSeriesAsync(List<int> ids, CancellationToken ct) =>
        ids.Count == 0
            ? []
            : (await db.Series.Where(s => ids.Contains(s.Id)).Select(s => s.Id).ToListAsync(ct)).ToHashSet();
    public record MonitorModeRequest(string Mode);
    public record SetRatingRequest(double? Rating);
    public record SetRatingBreakdownRequest(Dictionary<string, JsonElement>? Scores);
    [Authorize(EditMetadata), HttpPost("{id:int}/monitormode")]
    public async Task<IActionResult> SetMonitorMode(int id, MonitorModeRequest request, CancellationToken ct) {
        if (!Enum.TryParse<NewChapterMonitorMode>(request.Mode, true, out var mode) || !Enum.IsDefined(mode))
            return Fail("error.series.unknownMonitorMode", new { mode = request.Mode });
        var series = await db.Series.FindAsync([id], ct);
        if (series is null) return NotFound();
        series.MonitorNewItems = mode;
        await db.SaveChangesAsync(ct);
        return Ok(new { mode = mode.ToString() });
    }

    public record UpgradeProfileRequest(int? UpgradeProfileId);
    [Authorize(EditMetadata), HttpPost("{id:int}/upgradeprofile")]
    public async Task<IActionResult> SetUpgradeProfile(int id, UpgradeProfileRequest request, CancellationToken ct) {
        var series = await db.Series.FindAsync([id], ct);
        if (series is null) return NotFound();
        if (request.UpgradeProfileId is { } profileId && !await db.UpgradeProfiles.AnyAsync(p => p.Id == profileId, ct))
            return Fail("error.upgrades.profileNotFound");
        series.UpgradeProfileId = request.UpgradeProfileId;
        await db.SaveChangesAsync(ct);
        return Ok(new { upgradeProfileId = series.UpgradeProfileId });
    }

    public record ReadFileCleanupRequest(string Mode);

    [Authorize(DeleteSeries), HttpPost("{id:int}/readcleanup")]
    public async Task<IActionResult> SetReadFileCleanup(int id, ReadFileCleanupRequest request, CancellationToken ct) {
        if (!Enum.TryParse<ReadFileCleanup>(request.Mode, true, out var mode) || !Enum.IsDefined(mode))
            return Fail("error.series.invalidReadCleanup");
        var series = await db.Series.FindAsync([id], ct);
        if (series is null) return NotFound();
        series.ReadFileCleanup = mode;
        await db.SaveChangesAsync(ct);
        return Ok(new { readFileCleanup = mode.ToString() });
    }

    public record PageConversionRequest(string Mode);
    [AdminOnly, HttpPost("{id:int}/pageconversion")]
    public async Task<IActionResult> SetPageConversion(int id, PageConversionRequest request, [FromServices] PageConversionPlanService plans, CancellationToken ct) {
        if (!Enum.TryParse<PageConversionOverride>(request.Mode, true, out var mode) || !Enum.IsDefined(mode) ||
            int.TryParse(request.Mode, out _))
            return Fail("error.series.invalidPageConversion");
        var series = await db.Series.FindAsync([id], ct);
        if (series is null) return NotFound();
        if (series.PageConversion != mode) {
            series.PageConversion = mode;
            await db.SaveChangesAsync(ct);
            await plans.RecheckAsync(await PageConversionOptions.LoadPlanAsync(db, ct), id, ct);
        }
        return Ok(new { pageConversion = mode.ToString() });
    }

    [AdminOnly, HttpGet("{id:int}/pageconversion/history")]
    public async Task<IActionResult> PageConversionHistory(int id, [FromServices] PageConversionUndoService undo, CancellationToken ct) =>
        await undo.HistoryAsync(id, ct) is { } history ? Ok(history) : NotFound();
    public record PageConversionUndoRequest(bool SetNever, bool ConvertAgain);
    [AdminOnly, HttpPost("{id:int}/pageconversion/undo")]
    public async Task<IActionResult> UndoPageConversion(int id, PageConversionUndoRequest request,
        [FromServices] PageConversionUndoService undo, CancellationToken ct) {
        if (request.SetNever && request.ConvertAgain) return Fail("error.pageConversion.undoConflict");
        return await undo.UndoAsync(id, request.SetNever, request.ConvertAgain, ct) is { } result ? Ok(result) : NotFound();
    }

    public record BulkUpgradeProfileRequest(List<int>? SeriesIds, int? UpgradeProfileId);
    [Authorize(EditMetadata), HttpPost("upgradeprofile/bulk")]
    public async Task<IActionResult> SetUpgradeProfileBulk(BulkUpgradeProfileRequest request, CancellationToken ct) {
        if (request.UpgradeProfileId is { } profileId && !await db.UpgradeProfiles.AnyAsync(p => p.Id == profileId, ct))
            return Fail("error.upgrades.profileNotFound");

        var wanted = (request.SeriesIds ?? []).Distinct().ToList();
        var updated = await db.Series.Where(s => wanted.Contains(s.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.UpgradeProfileId, request.UpgradeProfileId), ct);
        return Ok(new { updated });
    }

    public record IncognitoRequest(string Mode);
    [Authorize(EditMetadata), HttpPost("{id:int}/incognito")]
    public async Task<IActionResult> SetIncognito(int id, IncognitoRequest request, CancellationToken ct) {
        if (!Enum.TryParse<IncognitoMode>(request.Mode, true, out var mode) || !Enum.IsDefined(mode))
            return Fail("error.series.unknownIncognitoMode", new { mode = request.Mode });
        var series = await db.Series.FindAsync([id], ct);
        if (series is null) return NotFound();
        var activityVisibilityChanged = (series.Incognito == IncognitoMode.Full) != (mode == IncognitoMode.Full);
        series.Incognito = mode;
        await db.SaveChangesAsync(ct);
        if (activityVisibilityChanged) StatsEventService.InvalidateVisibility();
        return Ok(new { incognito = mode.ToString() });
    }

    [HttpPut("{id:int}/rating")]
    public Task<IActionResult> SetRating(int id, SetRatingRequest request, CancellationToken ct) =>
        SetRatingCoreAsync(id, request, null, ct);
    async Task<IActionResult> SetRatingCoreAsync(int id, SetRatingRequest request, RatingSnapshotOrigin? origin, CancellationToken ct) {
        if (request.Rating is { } r && !RatingScale.InRange(r)) return Fail("error.series.invalidRating");
        request = request with { Rating = request.Rating is { } given ? RatingScale.Round(given) : null };
        var series = await db.Series.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        var prompted = false;
        var state = await UpsertUserStateAsync(id, s => {
            s.Rating = request.Rating;
            if (request.Rating is not null) {
                prompted = s.PendingRatingCheckpoint != RatingCheckpoints.None;
                ClearProvisional(s);
                RatingCheckpointService.Answered(s);
            }
        }, ct);
        if (request.Rating is { } rated)
            await RatingSnapshotService.RecordAsync(db, currentUser.UserId, id, rated, final: true,
                await RatingCheckpointService.HighestReadChapterAsync(db, id, ct),
                origin ?? (prompted ? RatingSnapshotOrigin.Checkpoint : RatingSnapshotOrigin.Manual), ct);
        await RecommendationFeedbackService.BumpAsync(db, currentUser.UserId, feedback: false, signal: true, ct);

        scrobbler.QueueRatingPush(currentUser.UserId, series, request.Rating ?? 0);
        return Ok(new { rating = state.Rating, provisionalRating = state.ProvisionalRating });
    }

    [HttpPut("{id:int}/rating/provisional")]
    public async Task<IActionResult> SetProvisionalRating(int id, SetRatingRequest request, CancellationToken ct) {
        if (request.Rating is { } r && !RatingScale.InRange(r)) return Fail("error.series.invalidRating");
        request = request with { Rating = request.Rating is { } given ? RatingScale.Round(given) : null };
        var series = await db.Series.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        if (request.Rating is not null && await RatingCheckpointService.FinishedAsync(db, currentUser.UserId, id, ct))
            return Fail("error.series.provisionalOnFinished");
        var atChapter = request.Rating is null ? null : await RatingCheckpointService.HighestReadChapterAsync(db, id, ct);
        var prompted = false;
        var state = await UpsertUserStateAsync(id, s => {
            if (s.Rating is not null) return;
            prompted = s.PendingRatingCheckpoint != RatingCheckpoints.None;
            s.ProvisionalRating = request.Rating;
            s.ProvisionalRatedAt = request.Rating is null ? null : UtcNow;
            s.ProvisionalAtChapter = atChapter;
            if (request.Rating is not null) RatingCheckpointService.Answered(s);
        }, ct);
        var ask = Array.Empty<object>();
        if (state.Rating is null && request.Rating is { } soFar)
            await RatingSnapshotService.RecordAsync(db, currentUser.UserId, id, soFar, final: false, atChapter,
                prompted ? RatingSnapshotOrigin.Checkpoint : RatingSnapshotOrigin.Manual, ct);
        if (state.Rating is null) {
            await RecommendationFeedbackService.BumpAsync(db, currentUser.UserId, feedback: false, signal: true, ct);

            scrobbler.QueueRatingPush(currentUser.UserId, series, request.Rating ?? 0, soFar: true);
            if (request.Rating is not null && currentUser.Has(MakiPermission.UseTrackers))
                ask = [.. (await scrobbler.SoFarAskAsync(db, currentUser.UserId, ct))
                    .Select(t => new { service = t.Service, label = t.Label })];
        }
        return Ok(
        new { rating = state.Rating, provisionalRating = state.ProvisionalRating, provisionalAtChapter = state.ProvisionalAtChapter, soFarSyncAsk = ask});
    }

    [HttpPost("{id:int}/rating/finalize")]
    public async Task<IActionResult> FinalizeRating(int id, CancellationToken ct) {
        var provisional = await db.UserSeriesStates.Where(s => s.SeriesId == id).Select(s => s.ProvisionalRating).FirstOrDefaultAsync(ct);
        return provisional is { } rating
            ? await SetRatingCoreAsync(id, new SetRatingRequest(rating), RatingSnapshotOrigin.Finish, ct)
            : Fail("error.series.noProvisionalRating");
    }

    [HttpPut("{id:int}/rating/breakdown")]
    public async Task<IActionResult> SetRatingBreakdown(int id, SetRatingBreakdownRequest request, CancellationToken ct) {
        if (RatingBreakdown.Validate(request.Scores) is not { } scores)
            return Fail("error.series.invalidRatingBreakdown");
        if (!await db.Series.AnyAsync(s => s.Id == id, ct)) return NotFound();
        var state = await UpsertUserStateAsync(id, s => s.RatingBreakdownJson = RatingBreakdown.Serialize(scores), ct);
        return Ok(new { ratingBreakdown = RatingBreakdown.Parse(state.RatingBreakdownJson) });
    }

    [HttpGet("{id:int}/rating-history")]
    public async Task<IActionResult> RatingHistory(int id, CancellationToken ct) =>
        Ok(
        await db.RatingSnapshots.Where(s => s.SeriesId == id).OrderBy(s => s.CreatedAt).ThenBy(s => s.Id).Select(s => new { rating = s.Rating, final = s.Final, atChapter = s.AtChapter, origin = s.Origin.ToString(), createdAt = s.CreatedAt }).ToListAsync(ct));
    [HttpGet("{id:int}/rating-checkpoint")]
    public async Task<IActionResult> RatingCheckpoint(int id, CancellationToken ct) {
        var state = await db.UserSeriesStates.Where(s => s.SeriesId == id)
            .Select(s => new { s.PendingRatingCheckpoint, s.ProvisionalRating, s.Rating })
            .FirstOrDefaultAsync(ct);
        var waiting = state is { Rating: null, PendingRatingCheckpoint: not RatingCheckpoints.None } &&
            !await RatingCheckpointService.FinishedAsync(db, currentUser.UserId, id, ct);
        return Ok(
        new { checkpoint = waiting ? RatingCheckpointService.WireName(state!.PendingRatingCheckpoint) : null, provisionalRating = state?.ProvisionalRating});
    }

    [HttpPost("{id:int}/rating-checkpoint/dismiss")]
    public async Task<IActionResult> DismissRatingCheckpoint(int id, CancellationToken ct) {
        if (!await db.Series.AnyAsync(s => s.Id == id, ct)) return NotFound();
        await UpsertUserStateAsync(id, RatingCheckpointService.Dismissed, ct);
        return NoContent();
    }

    static void ClearProvisional(UserSeriesState state) {
        state.ProvisionalRating = null;
        state.ProvisionalRatedAt = null;
        state.ProvisionalAtChapter = null;
    }

    [HttpPost("{id:int}/archive-hint/dismiss")]
    public async Task<IActionResult> DismissArchiveHint(int id, CancellationToken ct) {
        if (!await db.Series.AnyAsync(s => s.Id == id, ct)) return NotFound();
        await UpsertUserStateAsync(id, s => s.ArchiveHintDismissedAt = UtcNow, ct);
        return NoContent();
    }

    [HttpPost("{id:int}/complete-hint/dismiss")]
    public async Task<IActionResult> DismissCompleteHint(int id, CancellationToken ct) {
        if (!await db.Series.AnyAsync(s => s.Id == id, ct)) return NotFound();
        await UpsertUserStateAsync(id, s => s.CompleteHintDismissedAt = UtcNow, ct);
        return NoContent();
    }

    internal static async Task<bool> RateHintAsync(MakiDbContext db, int seriesId, CancellationToken ct) =>
        !await db.UserSeriesStates.AnyAsync(s => s.SeriesId == seriesId && (s.Rating != null || s.RateHintDismissedAt != null), ct) &&
        await db.ReadingStates.AnyAsync(r => r.SeriesId == seriesId && r.Finished, ct);
    [HttpPost("{id:int}/rate-hint/dismiss")]
    public async Task<IActionResult> DismissRateHint(int id, CancellationToken ct) {
        if (!await db.Series.AnyAsync(s => s.Id == id, ct)) return NotFound();
        await UpsertUserStateAsync(id, s => s.RateHintDismissedAt = UtcNow, ct);
        return NoContent();
    }

    async Task<UserSeriesState> UpsertUserStateAsync(int seriesId, Action<UserSeriesState> apply, CancellationToken ct) {
        for (var attempt = 0; ; attempt++) {
            var state = await db.UserSeriesStates.FirstOrDefaultAsync(s => s.SeriesId == seriesId, ct);
            var inserting = state is null;
            if (state is null) {
                state = new UserSeriesState { SeriesId = seriesId };
                db.UserSeriesStates.Add(state);
            }
            apply(state);
            state.UpdatedAt = UtcNow;
            try {
                await db.SaveChangesAsync(ct);
                return state;
            } catch (DbUpdateException) when (inserting && attempt == 0) { db.Entry(state).State = EntityState.Detached; }
        }
    }

    public record SetPrepareAheadRequest(int? Chapters);
    [Authorize(EditMetadata), HttpPost("{id:int}/prepare-ahead")]
    public async Task<IActionResult> SetPrepareAhead(int id, SetPrepareAheadRequest request, [FromServices] UpscalePrepareService prepare, CancellationToken ct) {
        if (request.Chapters is < 0 or > PrepareOptions.MaxSeriesChapters)
            return Fail("error.series.invalidPrepareChapters", new { max = PrepareOptions.MaxSeriesChapters });
        var series = await db.Series.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        series.PrepareChapters = request.Chapters;
        await db.SaveChangesAsync(ct);
        prepare.Nudge();
        return Ok(new { prepareChapters = request.Chapters });
    }

    public record SetSeriesNotificationsRequest(string Mode);
    public record BulkSeriesNotificationsRequest(List<int>? SeriesIds, string Mode);

    [HttpPost("{id:int}/notifications")]
    public async Task<IActionResult> SetNotificationMode(int id, SetSeriesNotificationsRequest request, CancellationToken ct) {
        if (!Enum.TryParse<SeriesNotificationMode>(request.Mode, true, out var mode) || !Enum.IsDefined(mode))
            return Fail("error.series.unknownNotificationMode", new { mode = request.Mode });
        if (!await db.Series.AnyAsync(s => s.Id == id, ct)) return NotFound();
        await UpsertUserStateAsync(id, s => s.NotificationMode = mode, ct);
        return Ok(new { notificationMode = mode.ToString() });
    }

    [HttpPost("notifications/bulk")]
    public async Task<IActionResult> SetNotificationModeBulk(BulkSeriesNotificationsRequest request, CancellationToken ct) {
        if (!Enum.TryParse<SeriesNotificationMode>(request.Mode, true, out var mode) || !Enum.IsDefined(mode))
            return Fail("error.series.unknownNotificationMode", new { mode = request.Mode });
        var wanted = (request.SeriesIds ?? []).Distinct().ToList();
        if (wanted.Count == 0) return Ok(new { updated = 0 });

        var visible = await db.Series.Where(s => wanted.Contains(s.Id)).Select(s => s.Id).ToListAsync(ct);
        if (visible.Count == 0) return Ok(new { updated = 0 });
        var existing = await db.UserSeriesStates.Where(s => visible.Contains(s.SeriesId)).ToListAsync(ct);
        var now = UtcNow;
        foreach (var state in existing) {
            state.NotificationMode = mode;
            state.UpdatedAt = now;
        }

        db.UserSeriesStates.AddRange(visible.Except(existing.Select(s => s.SeriesId))
            .Select(seriesId => new UserSeriesState { SeriesId = seriesId, NotificationMode = mode, UpdatedAt = now, }));
        await db.SaveChangesAsync(ct);
        return Ok(new { updated = visible.Count });
    }

    public record SetReadingStatusRequest(string Status);
    public record BulkReadingStatusRequest(List<int>? SeriesIds, string Status);

    [HttpPut("{id:int}/reading-status")]
    public async Task<IActionResult> SetReadingStatus(
        int id, SetReadingStatusRequest request, [FromServices] ReadingStatusService readingStatuses,
        CancellationToken ct) {
        if (!TryParseReadingStatus(request.Status, out var status))
            return Fail("error.series.unknownReadingStatus", new { status = request.Status });
        var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        var changed = await readingStatuses.SetAsync(currentUser.UserId, [id], status, auto: false, ct);
        if (changed.Count > 0) scrobbler.QueueStatusPush(currentUser.UserId, [series], status);
        return Ok(new { readingStatus = status.ToString() });
    }

    [HttpPost("reading-status/bulk")]
    public async Task<IActionResult> SetReadingStatusBulk(BulkReadingStatusRequest request, [FromServices] ReadingStatusService readingStatuses, CancellationToken ct) {
        if (!TryParseReadingStatus(request.Status, out var status))
            return Fail("error.series.unknownReadingStatus", new { status = request.Status });
        var wanted = (request.SeriesIds ?? []).Distinct().ToList();
        if (wanted.Count == 0) return Ok(new { updated = 0 });

        var visible = await db.Series.AsNoTracking().Where(s => wanted.Contains(s.Id)).ToListAsync(ct);
        var changed = (await readingStatuses.SetAsync(currentUser.UserId, [.. visible.Select(s => s.Id)], status, auto: false, ct)).ToHashSet();
        if (changed.Count > 0)
            scrobbler.QueueStatusPush(currentUser.UserId, [.. visible.Where(s => changed.Contains(s.Id))], status);
        return Ok(new { updated = visible.Count });
    }

    static bool TryParseReadingStatus(string? value, out ReadingStatus status) =>
        Enum.TryParse(value, true, out status) && Enum.IsDefined(status) && !int.TryParse(value, out _);
    [Authorize(ManageTags), HttpPut("{id:int}/tags")]
    public async Task<IActionResult> SetTags(int id, SetSeriesTagsRequest request, CancellationToken ct) {
        var series = await db.Series.Include(s => s.UserTags).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        var wanted = request.TagIds.Distinct().ToList();
        var tags = await db.Tags.Where(t => wanted.Contains(t.Id)).ToListAsync(ct);
        if (tags.Count != wanted.Count) return Fail("error.series.unknownTagIds");
        series.UserTags.Clear();
        series.UserTags.AddRange(tags);
        await db.SaveChangesAsync(ct);
        return Ok(new { tagIds = series.UserTags.Select(t => t.Id).ToList() });
    }
}
