using Maki.Core.ComicInfo;

namespace Maki.Api.Services;

public record RescanResult(int NewFiles, int Relinked, int Removed, int Unrecognized, bool RootUnavailable = false);

public class CbzLinkService(MakiDbContext db, SourceRegistry sources, KavitaScanService kavitaScans,
    StatsEventService stats, ReaderArchiveCache archives, SourceAvailability sourceAvailability,
    ChapterFileQualityService quality, IAppSettings settings, ILogger<CbzLinkService> logger,
    ChapterFromFilesService? fromFiles = null) {
    public async Task<(int Linked, int Unrecognized)> LinkFilesAsync(
        Series series, string seriesDir, IEnumerable<string> files, string sourceName, Func<int, int, Task>? progress = null,
        bool updateComicInfo = true, string? releaseName = null, bool replaceExisting = true, CancellationToken ct = default,
        IReadOnlySet<int>? displaceableFileIds = null, string? language = null, bool queueConversion = false) {
        using var markerMemo = RememberMarkers();
        var chapters = (await db.Chapters.Where(c => c.SeriesId == series.Id).ToListAsync(ct))
            .Where(c => language is null || string.Equals(ChapterFileLanguage.Of(c), language, OrdinalIgnoreCase))
            .ToList();
        var byNumber = ByNumber(chapters);
        var volumeFileIds = await VolumeFileIdsAsync(series.Id, ct);
        var linked = 0;
        var unrecognized = 0;

        var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(seriesDir));
        var ordered = files.OrderBy(f => f).ToList();
        var (existing, created) = await AddMissingRowsAsync(series, seriesDir, ordered, sourceName, releaseName, queueConversion, ct);
        var index = 0;
        var unlinkedVolumeFiles = new List<(ParsedReleaseFile Parsed, ChapterFile Record, string Path)>();
        var volumeFiles = new List<(int FileId, string AbsolutePath, ParsedReleaseFile Parsed)>();
        List<ChapterFromFilesService.FileOnDisk> processed = [];
        var userTags = updateComicInfo ? await TagService.LabelsForSeriesAsync(db, series.Id, ct) : [];
        var chapterTitleFormat = updateComicInfo
            ? NamingService.ValidChapterTitleFormat(await settings.GetAsync(LibraryChapterTitleFormat, ct))
            : null;
        foreach (var file in ordered) {
            if (progress != null) await progress(++index, ordered.Count);
            var parsed = ReleaseNameParser.ParseFileName(file);
            var relativePath = Path.Combine(folderName, Path.GetRelativePath(seriesDir, file));
            var chapterFile = existing[LibraryPaths.ComparisonKey(relativePath)];

            chapterFile.RelativePath = relativePath;
            var size = new FileInfo(file).Length;
            if (chapterFile.Size != size) {
                chapterFile.MeasuredAtUtc = null;
                chapterFile.ResetConversion();
                chapterFile.ForgetUpscaleCheck();
            }
            chapterFile.Size = size;
            chapterFile.ReleaseName ??= releaseName;
            processed.Add(new(chapterFile.Id, file, parsed));
            if (parsed.IsVolume) volumeFileIds.Add(chapterFile.Id);
            List<Chapter> matched = [];
            if (!parsed.IsRecognized) unrecognized++;
            else {
                matched = LinkChapters(chapters, byNumber, parsed, chapterFile.Id, file, volumeFileIds, replaceExisting, displaceableFileIds);
                if (matched.Count == 0 && parsed.IsVolume) {

                    matched = LinkVolumeByContents(chapters, byNumber, parsed, file, chapterFile.Id, volumeFileIds, replaceExisting, displaceableFileIds);
                }
                if (parsed.IsVolume) volumeFiles.Add((chapterFile.Id, file, parsed));
                if (matched.Count > 0) linked++;
                else if (parsed.IsVolume) unlinkedVolumeFiles.Add((parsed, chapterFile, file));
            }

            if (updateComicInfo && !HardLinks.IsShared(file))
                StandardizeComicInfo(file, series, parsed, matched.Count == 1 ? matched[0] : null, chapterFile,
                    userTags, chapterTitleFormat: chapterTitleFormat);
        }

        if (unlinkedVolumeFiles.Count > 0 && await TryBackfillChapterVolumesAsync(series, chapters, ct))
            linked += unlinkedVolumeFiles.Count(
                x => LinkChapters(chapters, byNumber, x.Parsed, x.Record.Id, x.Path, volumeFileIds, replaceExisting, displaceableFileIds).Count > 0);

        linked += FillVolumeContents(chapters, byNumber, volumeFiles, volumeFileIds, replaceExisting, displaceableFileIds);
        linked += await LinkLoneFileAsync(series, chapters, ct);
        await EstimateCompletedVolumeLinksAsync(series, chapters, Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(seriesDir))!, ct);

        if (fromFiles is not null && language is null && displaceableFileIds is null) {
            await fromFiles.RetireVolumeEntriesAsync(series, chapters, ct);
            linked += await fromFiles.BuildAsync(series, chapters, processed, ct, Markers);
        }

        if (created > 0 && sourceName.StartsWith("torrent:", Ordinal)) {

            await stats.StageAsync(StatsEventType.ChapterDownloaded, series.Id, series.Title, created, ct: ct);
        }
        await db.SaveChangesAsync(ct);
        if (ordered.Count > 0) kavitaScans.QueueScan(seriesDir, series.Id);
        return (linked, unrecognized);
    }

    public async Task<int> RegisterFilesAsync(Series series, string seriesDir, IEnumerable<string> files, string sourceName, CancellationToken ct = default) {
        var ordered = files.OrderBy(f => f).ToList();
        await AddMissingRowsAsync(series, seriesDir, ordered, sourceName, null, false, ct);
        return ordered.Count;
    }

    async Task<(Dictionary<string, ChapterFile> Existing, int Created)> AddMissingRowsAsync(
        Series series, string seriesDir, IReadOnlyList<string> ordered, string sourceName, string? releaseName,
        bool queueConversion, CancellationToken ct) {
        DateTime? queuedAt = queueConversion && ordered.Count > 0 &&
                             (await PageConversionOptions.ReadAsync(db, ct)).Active is not null
            ? UtcNow
            : null;

        var existing = (await db.ChapterFiles.Where(f => f.SeriesId == series.Id).ToListAsync(ct))
            .GroupBy(f => LibraryPaths.ComparisonKey(f.RelativePath), OrdIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(f => f.Id).First(), OrdIgnoreCase);
        var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(seriesDir));
        var created = 0;
        foreach (var file in ordered) {
            var relativePath = Path.Combine(folderName, Path.GetRelativePath(seriesDir, file));
            var key = LibraryPaths.ComparisonKey(relativePath);
            if (existing.ContainsKey(key)) continue;
            var adopted = new ChapterFile {
                SeriesId = series.Id, RelativePath = relativePath, Size = new FileInfo(file).Length, SourceName = sourceName,
                ReleaseName = releaseName, DateAdded = UtcNow, ConversionQueuedAtUtc = queuedAt};
            var (kind, group) = quality.ResolveProvenance(adopted, null);
            ChapterFileQualityService.StampTierOnly(adopted, kind, group);
            db.ChapterFiles.Add(adopted);
            existing[key] = adopted;
            created++;
        }

        if (created > 0) {
            await db.SaveChangesAsync(ct);
            if (queuedAt is not null) PageConversionWorker.Signal();
            CreditScanWorker.Signal();
            Watermarks.WatermarkScanWorker.Signal();
        }
        return (existing, created);
    }

    public async Task<RescanResult> RescanSeriesAsync(Series series, CancellationToken ct = default) {
        _ = series.RootFolder ?? throw new InvalidOperationException("Series has no root folder loaded");
        using var seriesLock = await SeriesLocks.SeriesAsync(series.Id, ct);

        var placed = await db.Series.AsNoTracking().Where(s => s.Id == series.Id && s.RootFolder != null)
            .Select(s => new { s.RootFolderId, s.FolderName, s.RootFolder!.Path })
            .FirstOrDefaultAsync(ct);
        if (placed is null) return new RescanResult(0, 0, 0, 0, RootUnavailable: true);
        if (series.RootFolderId != placed.RootFolderId || series.FolderName != placed.FolderName) {
            series.RootFolderId = placed.RootFolderId;
            series.FolderName = placed.FolderName;
        }
        var rootPath = placed.Path;
        using var markerMemo = RememberMarkers();

        var folders = await SeriesFolders.ForAsync(db, series, ct);
        if (!Directory.Exists(rootPath)) {
            logger.LogWarning("Skipping rescan of '{Title}': root folder {Root} is not reachable", series.Title, rootPath);
            return new RescanResult(0, 0, 0, 0, RootUnavailable: true);
        }
        var chapters = await db.Chapters.Where(c => c.SeriesId == series.Id).ToListAsync(ct);
        var dbFiles = await db.ChapterFiles.Where(f => f.SeriesId == series.Id).ToListAsync(ct);
        var volumeFileIds = dbFiles.Where(f => ReleaseNameParser.ParseFileName(f.RelativePath).IsVolume).Select(f => f.Id).ToHashSet();

        var rootListable = Directory.EnumerateFileSystemEntries(rootPath).Any();
        var onDisk = new List<(string SeriesDir, string AbsolutePath, string RelativePath)>();
        var readableFolders = new HashSet<string>(LibraryPaths.FolderComparer);
        foreach (var folder in folders) {

            if (LibraryPaths.ResolveNoLinks(rootPath, folder) is not { } seriesDir) continue;
            if (!Directory.Exists(seriesDir)) {
                if (rootListable) readableFolders.Add(folder);
                continue;
            }
            onDisk.AddRange(LibraryPaths.EnumerateFilesNoLinks(seriesDir).Where(ComicFile.IsComic)
                .Select(f => (seriesDir, f, Path.Combine(folder, Path.GetRelativePath(seriesDir, f)))));
            readableFolders.Add(folder);
        }

        var knownByKey = dbFiles.GroupBy(f => LibraryPaths.ComparisonKey(f.RelativePath), OrdIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), OrdIgnoreCase);
        foreach (var file in onDisk.Where(f => ComicFile.IsCbz(f.AbsolutePath))) {
            ct.ThrowIfCancellationRequested();
            var known = knownByKey.GetValueOrDefault(LibraryPaths.ComparisonKey(file.RelativePath));
            if (known is not null && ProvenZip(known, file.AbsolutePath)) continue;
            if (RepackMislabelled(file.AbsolutePath, ct) && known is not null) {
                known.Size = new FileInfo(file.AbsolutePath).Length;
                known.MeasuredAtUtc = null;
                known.ResetConversion();
                known.ForgetUpscaleCheck();
                archives.Invalidate(known.Id);
            }
        }
        var diskRelPaths = onDisk.Select(f => LibraryPaths.ComparisonKey(f.RelativePath)).ToHashSet(OrdIgnoreCase);

        bool Gone(ChapterFile f) {
            if (LibraryPaths.TopFolder(f.RelativePath) is { } top
                    ? !readableFolders.Contains(top) || diskRelPaths.Contains(LibraryPaths.ComparisonKey(f.RelativePath))
                    : !rootListable)
                return false;

            return LibraryPaths.ResolveForDelete(rootPath, f.RelativePath) is not { } path ||
                   !(File.Exists(path) || LibraryPaths.IsLink(path));
        }
        var removed = 0;
        foreach (var dbFile in dbFiles.Where(Gone).ToList()) {
            foreach (var chapter in chapters.Where(c => c.ChapterFileId == dbFile.Id)) chapter.ChapterFileId = null;

            archives.Invalidate(dbFile.Id);
            db.ChapterFiles.Remove(dbFile);
            dbFiles.Remove(dbFile);
            removed++;
        }
        var byNumber = ByNumber(chapters);
        ReleaseUnmarkedChapters(chapters, dbFiles, rootPath);

        var linkedFileIds = chapters.Where(c => c.ChapterFileId != null && !Chapter.IsVolumeEntry(c)).Select(c => c.ChapterFileId!.Value)
            .ToHashSet();
        var unlinkedFiles = dbFiles.Where(f => !linkedFileIds.Contains(f.Id))
            .Select(f => (File: f, Parsed: ReleaseNameParser.ParseFileName(f.RelativePath))).ToList();
        if (unlinkedFiles.Any(x => x.Parsed.IsVolume)) await TryBackfillChapterVolumesAsync(series, chapters, ct);
        var relinked = 0;
        foreach (var (dbFile, parsed) in unlinkedFiles) {
            if (!parsed.IsRecognized) continue;
            var absolutePath = LibraryPaths.ResolveNoLinks(rootPath, LibraryPaths.ComparisonKey(dbFile.RelativePath));

            var matched = LinkChapters(chapters, byNumber, parsed, dbFile.Id, absolutePath, volumeFileIds, replaceExisting: !parsed.IsChapter);
            if (matched.Count == 0 && parsed.IsVolume)
                if (absolutePath is not null)
                    matched = LinkVolumeByContents(chapters, byNumber, parsed, absolutePath, dbFile.Id, volumeFileIds);
            if (matched.Count > 0) relinked++;
        }

        var volumeFilesOnDisk = dbFiles
            .Select(
            f => (f.Id, AbsolutePath: LibraryPaths.ResolveNoLinks(rootPath, LibraryPaths.ComparisonKey(f.RelativePath)), Parsed: ReleaseNameParser.ParseFileName(f.RelativePath)))
            .Where(f => f.AbsolutePath is not null).Select(f => (f.Id, f.AbsolutePath!, f.Parsed)).ToList();
        relinked += FillVolumeContents(chapters, byNumber, volumeFilesOnDisk, volumeFileIds, replaceExisting: true);
        if (fromFiles is not null) {
            await fromFiles.RetireVolumeEntriesAsync(series, chapters, ct);
            var present = volumeFilesOnDisk.Where(f => File.Exists(f.Item2))
                .Select(f => new ChapterFromFilesService.FileOnDisk(f.Id, f.Item2, f.Parsed)).ToList();
            relinked += await fromFiles.BuildAsync(series, chapters, present, ct, Markers);
        }
        await db.SaveChangesAsync(ct);

        var knownRelPaths = dbFiles.Select(f => LibraryPaths.ComparisonKey(f.RelativePath)).ToHashSet(OrdIgnoreCase);
        var newFiles = onDisk.Where(f => !knownRelPaths.Contains(LibraryPaths.ComparisonKey(f.RelativePath))).ToList();
        var linkedNew = 0;
        var unrecognized = 0;
        var writeComicInfo = newFiles.Count > 0 && await settings.GetAsync(LibraryWriteComicInfo, ct) != "false";
        foreach (var group in newFiles.GroupBy(f => f.SeriesDir)) {
            var (linked, skipped) = await LinkFilesAsync(series, group.Key, group.Select(f => f.AbsolutePath), "rescan", updateComicInfo: writeComicInfo, ct: ct);
            linkedNew += linked;
            unrecognized += skipped;
        }
        if (newFiles.Count == 0) {

            await EstimateCompletedVolumeLinksAsync(series, chapters, rootPath, ct);
            await db.SaveChangesAsync(ct);
        }
        return new RescanResult(linkedNew, relinked, removed, unrecognized);
    }

    public async Task<(int Updated, int Total, int SkippedHardlinks)> UpdateComicInfoAsync(Series series, bool replaceTitles = false, CancellationToken ct = default) {
        _ = series.RootFolder ?? throw new InvalidOperationException("Series has no root folder loaded");
        using var seriesLock = await SeriesLocks.SeriesAsync(series.Id, ct);

        var placed = await db.Series.AsNoTracking().Where(s => s.Id == series.Id && s.RootFolder != null)
            .Select(s => new { s.RootFolderId, s.FolderName, s.RootFolder!.Path })
            .FirstOrDefaultAsync(ct);
        if (placed is null) return (0, 0, 0);
        var rootPath = placed.Path;
        var folderName = placed.FolderName;
        var files = await db.ChapterFiles.Where(f => f.SeriesId == series.Id).ToListAsync(ct);
        var chapters = await db.Chapters.Where(c => c.SeriesId == series.Id && c.ChapterFileId != null).ToListAsync(ct);
        var userTags = await TagService.LabelsForSeriesAsync(db, series.Id, ct);
        var chapterTitleFormat = NamingService.ValidChapterTitleFormat(await settings.GetAsync(LibraryChapterTitleFormat, ct));
        var urls = (await db.ChapterSourceLinks.Where(l => l.Chapter!.SeriesId == series.Id)
                .Select(l => new { l.ChapterId, l.SourceMapping!.SourceName, Url = l.Url ?? l.SourceMapping.Url })
                .ToListAsync(ct))
            .GroupBy(l => (l.ChapterId, l.SourceName)).ToDictionary(g => g.Key, g => (string?)g.First().Url);
        var updated = 0;
        var skippedHardlinks = 0;
        try {
            foreach (var chapterFile in files) {
                ct.ThrowIfCancellationRequested();

                var path = LibraryPaths.ResolveNoLinks(rootPath, chapterFile.RelativePath);
                if (path is null || !File.Exists(path)) continue;
                if (HardLinks.IsShared(path)) {
                    skippedHardlinks++;
                    continue;
                }
                var parsed = ReleaseNameParser.ParseFileName(chapterFile.RelativePath);
                var linked = chapters.Where(c => c.ChapterFileId == chapterFile.Id).ToList();
                if (StandardizeComicInfo(path, series, parsed, linked.Count == 1 ? linked[0] : null, chapterFile,
                    userTags, urls, chapterTitleFormat, replaceTitles))
                    updated++;
            }
        } finally {

            if (updated > 0) await db.SaveChangesAsync(CancellationToken.None);
        }
        if (updated > 0) kavitaScans.QueueScan(Path.Combine(rootPath, folderName), series.Id);
        return (updated, files.Count, skippedHardlinks);
    }

    async Task<bool> TryBackfillChapterVolumesAsync(Series series, List<Chapter> chapters, CancellationToken ct) {
        if (series.ArchivedAt is not null || !chapters.Any(c => c.Volume == null && c.Number != null && c.EditedAt == null))
            return false;
        var disabledSources = await sourceAvailability.DisabledAsync(ct);
        var mappings = await db.SourceMappings.Where(m => m.SeriesId == series.Id && m.Enabled && !disabledSources.Contains(m.SourceName))
            .OrderBy(m => m.Priority).ToListAsync(ct);
        foreach (var mapping in mappings) {
            if (sources.Find(mapping.SourceName) is not IChapterVolumeSource volumeSource) continue;
            try {
                var needed = chapters.Where(c => c.Volume == null && c.Number != null).Select(c => c.Number!.Value).ToHashSet();
                var volumeByNumber = await volumeSource.GetChapterVolumesAsync(mapping.SourceSeriesId, needed, ct);
                var filled = 0;
                foreach (var chapter in chapters.Where(c => c.Volume == null && c.Number != null && c.EditedAt == null))
                    if (volumeByNumber.TryGetValue(chapter.Number!.Value, out var volume)) {
                        chapter.Volume = volume;
                        filled++;
                    }
                if (filled > 0) {
                    logger.LogInformation(
                        "Backfilled volume info for {Count} chapters of '{Title}' from {Source}",
                        filled, series.Title, mapping.SourceName);
                    return true;
                }
            } catch (Exception ex) {
                logger.LogWarning(ex, "Volume backfill from {Source} failed for '{Title}'", mapping.SourceName, series.Title);
            }
        }
        return false;
    }

    async Task<int> LinkLoneFileAsync(Series series, List<Chapter> chapters, CancellationToken ct) {
        if (chapters is not [{ ChapterFileId: null } chapter]) return 0;
        var files = await db.ChapterFiles.Where(f => f.SeriesId == series.Id).Take(2).ToListAsync(ct);
        if (files is not [{ } file] || ReleaseNameParser.ParseFileName(file.RelativePath).IsRecognized) return 0;
        chapter.ChapterFileId = file.Id;
        logger.LogInformation(
            "Linked the only chapter of '{Title}' to its only file {File}, which has no number in its name",
            series.Title, file.RelativePath);
        return 1;
    }

    async Task EstimateCompletedVolumeLinksAsync(Series series, List<Chapter> chapters, string rootPath, CancellationToken ct) {
        if (series.Status is not (SeriesStatus.Completed or SeriesStatus.Cancelled) || series.TotalVolumes is not > 0 || series.TotalChapters is not > 0 ||
            !chapters.Any(c => c.ChapterFileId == null && c.Number != null))
            return;
        var volumeFiles = (await db.ChapterFiles.Where(f => f.SeriesId == series.Id).ToListAsync(ct))
            .Select(f => (File: f, Parsed: ReleaseNameParser.ParseFileName(f.RelativePath)))
            .Where(x => x.Parsed.IsVolume)
            .Select(x => (x.File, Start: x.Parsed.Volume!.Value, End: x.Parsed.VolumeEnd ?? x.Parsed.Volume!.Value))
            .ToList();
        var covered = volumeFiles.SelectMany(x => Enumerable.Range(x.Start, x.End - x.Start + 1)).ToHashSet();
        if (Enumerable.Range(1, series.TotalVolumes.Value).Any(v => !covered.Contains(v))) return;
        Dictionary<int, bool> marked = [];
        bool HasMarkers(ChapterFile file) {
            if (!marked.TryGetValue(file.Id, out var has)) {
                has = LibraryPaths.ResolveNoLinks(rootPath, file.RelativePath) is { } path && Markers(path).Count > 0;
                marked[file.Id] = has;
            }
            return has;
        }
        var chaptersPerVolume = (decimal)series.TotalChapters.Value / series.TotalVolumes.Value;
        foreach (var chapter in chapters.Where(c => c.ChapterFileId == null && c.Number is > 0)) {
            var volume = chapter.Volume
                ?? Clamp((int)Ceiling(chapter.Number!.Value / chaptersPerVolume), 1, series.TotalVolumes.Value);
            if (volumeFiles.FirstOrDefault(x => volume >= x.Start && volume <= x.End).File is { } file && !HasMarkers(file))
                chapter.ChapterFileId = file.Id;
        }
    }

    static bool ProvenZip(ChapterFile known, string absolutePath) {
        if (known is not { MeasuredAtUtc: { } measuredAt, PageCount: > 0 }) return false;
        try {
            var info = new FileInfo(absolutePath);
            return info.Length == known.Size && info.LastWriteTimeUtc <= DateTime.SpecifyKind(measuredAt, DateTimeKind.Utc);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    static ILookup<decimal, Chapter> ByNumber(List<Chapter> chapters) =>
        chapters.Where(c => c.Number is not null).ToLookup(c => c.Number!.Value);
    Dictionary<string, IReadOnlyList<decimal>>? _markers;
    IReadOnlyList<decimal> Markers(string cbzPath) {
        if (_markers is null || ComicFile.IsPdf(cbzPath)) return VolumeChapterScanner.ScanCbz(cbzPath);
        var key = Path.GetFullPath(cbzPath);
        if (_markers.TryGetValue(key, out var remembered)) return remembered;
        IReadOnlyList<decimal> markers;
        try {
            using var archive = System.IO.Compression.ZipFile.OpenRead(cbzPath);
            markers = VolumeChapterScanner.ChaptersInNames(CbzReader.PageNames(archive));
        } catch {

            return [];
        }
        _markers[key] = markers;
        return markers;
    }

    MarkerMemo RememberMarkers() {
        if (_markers is not null) return new MarkerMemo(null);
        _markers = new Dictionary<string, IReadOnlyList<decimal>>(Ord);
        return new MarkerMemo(this);
    }

    readonly struct MarkerMemo(CbzLinkService? owner) : IDisposable {
        public void Dispose() {
            if (owner is not null) owner._markers = null;
        }
    }

    bool RepackMislabelled(string path, CancellationToken ct) {
        try {
            if (ComicSourceConverter.RepackMislabelled(path, ct)) {
                logger.LogInformation("Rebuilt {File} as a CBZ; it held a 7z, RAR or tar archive", path);
                return true;
            }
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.LogWarning(ex, "Could not rebuild {File} as a CBZ", path);
        }
        return false;
    }

    bool StandardizeComicInfo(
        string file, Series series, ParsedReleaseFile parsed, Chapter? chapter, ChapterFile chapterFile,
        IReadOnlyList<string> userTags, IReadOnlyDictionary<(int, string), string?>? urls = null,
        string? chapterTitleFormat = null, bool replaceChapterTitle = false) {
        try {
            var source = sources.Find(chapterFile.SourceName);
            var url = source is not null && chapter is not null
                ? urls?.GetValueOrDefault((chapter.Id, chapterFile.SourceName))
                : null;
            var provenance = new ComicInfoProvenance(source?.DisplayName, Blank(url) ? null : url, chapterFile.Tier);
            if (ComicInfoUpdater.UpdateFile(file, series, parsed, chapter, chapterFile.Group, userTags, provenance,
                chapterTitleFormat, replaceChapterTitle, chapterFile.ReleaseName)) {
                chapterFile.Size = new FileInfo(file).Length;

                archives.Invalidate(chapterFile.Id);
                logger.LogInformation("Standardized ComicInfo.xml in {File}", chapterFile.RelativePath);
                return true;
            }
        } catch (Exception ex) { logger.LogWarning(ex, "Could not update ComicInfo.xml in {File}", chapterFile.RelativePath); }
        return false;
    }

    async Task<HashSet<int>> VolumeFileIdsAsync(int seriesId, CancellationToken ct) =>
        (await db.ChapterFiles.Where(f => f.SeriesId == seriesId).Select(f => new { f.Id, f.RelativePath }).ToListAsync(ct))
        .Where(f => ReleaseNameParser.ParseFileName(f.RelativePath).IsVolume).Select(f => f.Id).ToHashSet();
    static bool VolumeMayTake(Chapter chapter, HashSet<int> volumeFileIds, bool replaceExisting, IReadOnlySet<int>? displaceable = null) =>
        chapter.ChapterFileId is not { } fileId ||
        (replaceExisting && (displaceable?.Contains(fileId) ?? !volumeFileIds.Contains(fileId)));
    List<Chapter> LinkVolumeByContents(
        List<Chapter> chapters, ILookup<decimal, Chapter> byNumber, ParsedReleaseFile parsed, string cbzPath, int chapterFileId,
        HashSet<int> volumeFileIds, bool replaceExisting = true, IReadOnlySet<int>? displaceable = null) {
        var numbers = Markers(cbzPath);
        if (numbers.Count == 0) return [];
        var languages = ChapterFileLanguage.ForVolume(ChapterFileLanguage.FromName(cbzPath, ChapterFileLanguage.SeriesLanguages(chapters)));
        List<Chapter> targets = [];
        foreach (var number in numbers) {
            var numbered = byNumber[number];
            var match = numbered.FirstOrDefault(c => c.ChapterFileId == null && ChapterFileLanguage.Allows(languages, c))
                        ?? numbered.FirstOrDefault(c => ChapterFileLanguage.Allows(languages, c) && VolumeMayTake(c, volumeFileIds, replaceExisting, displaceable));
            if (match != null && !targets.Contains(match)) targets.Add(match);
        }
        foreach (var chapter in targets) {
            chapter.ChapterFileId = chapterFileId;
            AdoptParsedVolume(chapter, parsed);
        }
        if (targets.Count > 0)
            logger.LogInformation(
                "Linked {Count} chapters to volume file {File} from its embedded page names",
                targets.Count, Path.GetFileName(cbzPath));
        return targets;
    }

    void ReleaseUnmarkedChapters(List<Chapter> chapters, List<ChapterFile> files, string rootPath) {

        var byFile = chapters.Where(c => c.ChapterFileId != null && c.Number is not null && !Chapter.IsVolumeEntry(c))
            .ToLookup(c => c.ChapterFileId!.Value);
        foreach (var file in files) {
            if (file.SourceName == "Manual") continue;

            var held = byFile[file.Id].ToList();
            if ((held.Count < 2 && !ReleaseNameParser.ParseFileName(file.RelativePath).IsVolume) || held.Count == 0 || LibraryPaths.ResolveNoLinks(rootPath, file.RelativePath) is not { } path ||
                !File.Exists(path))
                continue;
            var markers = Markers(path).ToHashSet();
            if (!VolumeChapterScanner.ListsContents(markers, held.Select(c => c.Number))) continue;
            var released = held.Where(c => !markers.Contains(c.Number!.Value)).ToList();
            foreach (var chapter in released) chapter.ChapterFileId = null;
            if (released.Count > 0)
                logger.LogInformation(
                    "Unlinked {Count} chapter(s) from volume file {File}: its page names do not include them",
                    released.Count, Path.GetFileName(path));
        }
    }

    int FillVolumeContents(
        List<Chapter> chapters, ILookup<decimal, Chapter> byNumber,
        IEnumerable<(int FileId, string AbsolutePath, ParsedReleaseFile Parsed)> files,
        HashSet<int> volumeFileIds, bool replaceExisting, IReadOnlySet<int>? displaceable = null) {
        var linked = 0;
        foreach (var (fileId, path, parsed) in files) {
            if (!parsed.IsVolume || !File.Exists(path)) continue;
            var filled = 0;
            var languages = ChapterFileLanguage.ForVolume(ChapterFileLanguage.FromName(path, ChapterFileLanguage.SeriesLanguages(chapters)));
            foreach (var number in Markers(path)) {
                var numbered = byNumber[number];
                var chapter = numbered.FirstOrDefault(c => c.ChapterFileId == null && ChapterFileLanguage.Allows(languages, c))
                              ?? numbered.FirstOrDefault(
                    c => c.ChapterFileId != fileId && ChapterFileLanguage.Allows(languages, c) && VolumeMayTake(c, volumeFileIds, replaceExisting, displaceable));
                if (chapter != null) {
                    chapter.ChapterFileId = fileId;
                    AdoptParsedVolume(chapter, parsed);
                    filled++;
                }
            }
            if (filled > 0) {
                linked += filled;
                logger.LogInformation(
                    "Linked {Count} previously-missing chapter(s) to volume file {File} from its embedded page names",
                    filled, Path.GetFileName(path));
            }
        }
        return linked;
    }

    List<Chapter> LinkChapters(
        List<Chapter> chapters, ILookup<decimal, Chapter> byNumber, ParsedReleaseFile parsed, int chapterFileId, string? filePath,
        HashSet<int> volumeFileIds, bool replaceExisting = true, IReadOnlySet<int>? displaceable = null) {
        List<Chapter> targets = [];
        var languages = filePath is null
            ? null
            : ChapterFileLanguage.FromName(filePath, ChapterFileLanguage.SeriesLanguages(chapters));
        if (parsed.IsChapter) {

            bool Fits(Chapter c) => ChapterFileLanguage.Allows(languages, c);
            var numbered = byNumber[parsed.Number!.Value];
            var match = numbered.FirstOrDefault(c => Fits(c) && c.ChapterFileId == null)
                        ?? (replaceExisting
                            ? numbered.FirstOrDefault(
                c => Fits(c) && c.ChapterFileId is { } fileId && (displaceable?.Contains(fileId) ?? !volumeFileIds.Contains(fileId)))
                            : null);
            if (match != null) targets.Add(match);
        } else if (parsed.IsVolume) {
            var end = parsed.VolumeEnd ?? parsed.Volume;
            var inRange = chapters
                .Where(c => c.Volume >= parsed.Volume && c.Volume <= end
                            && ChapterFileLanguage.Allows(ChapterFileLanguage.ForVolume(languages), c))
                .ToList();
            if (inRange.Count == 0) return [];
            HashSet<decimal> markers = filePath is null ? [] : [.. Markers(filePath)];
            var listsContents = VolumeChapterScanner.ListsContents(markers, inRange.Select(c => c.Number));
            targets = inRange
                .Where(c => c.ChapterFileId != chapterFileId && VolumeMayTake(c, volumeFileIds, replaceExisting, displaceable))
                .Where(c => (c.Number is { } number && markers.Contains(number)) ||
                            (c.ChapterFileId is null ? !listsContents : markers.Count == 0))
                .ToList();
        }
        foreach (var chapter in targets) {
            chapter.ChapterFileId = chapterFileId;
            AdoptParsedVolume(chapter, parsed);
        }
        return targets;
    }

    static void AdoptParsedVolume(Chapter chapter, ParsedReleaseFile parsed) {
        if (parsed.VolumeEnd is null && parsed.Volume is int volume && chapter.EditedAt is null) chapter.Volume ??= volume;
    }
}
