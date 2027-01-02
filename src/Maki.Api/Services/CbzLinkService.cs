using Maki.Core.ComicInfo;
using Maki.Api.Configuration;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Import;
using Maki.Core.Io;
using Maki.Core.Parsing;
using Maki.Core.Paths;
using Maki.Core.Reading;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public record RescanResult(int NewFiles, int Relinked, int Removed, int Unrecognized, bool RootUnavailable = false);

/// <summary>
/// Shared logic for adopting CBZ files that Maki didn't download page-by-page
/// (library imports, completed torrents): create ChapterFile records, link
/// chapters by parsed number (or by volume range when volume data exists), and
/// standardize the ComicInfo.xml inside each adopted file so Kavita groups it
/// with Maki's own downloads.
/// </summary>
public class CbzLinkService(
    MakiDbContext db, SourceRegistry sources, KavitaScanService kavitaScans,
    StatsEventService stats, ReaderArchiveCache archives, SourceAvailability sourceAvailability,
    ChapterFileQualityService quality, IAppSettings settings, ILogger<CbzLinkService> logger,
    ChapterFromFilesService? fromFiles = null, RewritingSeries? rewriting = null, IHostApplicationLifetime? lifetime = null,
    AppPaths? paths = null)
{
    /// <param name="files">Absolute paths of CBZ files, already inside the series folder.</param>
    /// <param name="seriesDir">Absolute path of the series folder (for relative paths).</param>
    /// <param name="progress">Invoked before each file with (1-based index, total file count).</param>
    /// <param name="updateComicInfo">When false, adopted files keep their ComicInfo.xml untouched.</param>
    /// <param name="replaceExisting">
    /// Whether a chapter that already has a file may be re-pointed at one of these. False links
    /// only chapters nothing backs yet, so an adopted archive can never quietly orphan the file a
    /// chapter is being read from today.
    /// </param>
    /// <param name="displaceableFileIds">
    /// The only existing files these may take chapters off, volume files included. Without it a
    /// volume may displace single-chapter files but never another volume; a torrent upgrade passes the
    /// files its verdict said it replaces.
    /// </param>
    /// <param name="language">
    /// When set, only chapters of this language are linked, by chapter and by volume alike; a torrent
    /// upgrade passes the language its verdict judged.
    /// </param>
    /// <param name="buildChapters">
    /// Build rows for what these files hold and no source lists, even when <paramref name="language"/> or
    /// <paramref name="displaceableFileIds"/> narrows the linking. They get that language.
    /// </param>
    /// <param name="queueConversion">
    /// The files are a torrent's: rows created for them join page conversion's queue while conversion is
    /// on. A library import or rescan adopts the user's own files, which wait for a pass, so an import undo
    /// still finds the originals in place.
    /// </param>
    /// <param name="leaveRemoved">
    /// Pass over chapters whose file was removed on purpose, for files nobody chose with those chapters in mind.
    /// </param>
    /// <param name="afterLinks">
    /// Runs once the links are saved and before any archive is rewritten, for what a stop during the rewrites
    /// must not lose.
    /// </param>
    public async Task<(int Linked, int Unrecognized)> LinkFilesAsync(
        Series series, string seriesDir, IEnumerable<string> files, string sourceName,
        Func<int, int, Task>? progress = null, bool updateComicInfo = true, string? releaseName = null,
        bool replaceExisting = true, CancellationToken ct = default, IReadOnlySet<int>? displaceableFileIds = null,
        string? language = null, bool queueConversion = false, bool buildChapters = false,
        bool leaveRemoved = false, Func<Task>? afterLinks = null)
    {
        using var held = updateComicInfo ? rewriting?.Hold(series.Id) : null;
        using var markerMemo = RememberMarkers();
        var chapters = (await db.Chapters.Where(c => c.SeriesId == series.Id).ToListAsync(ct))
            .Where(c => language is null || SourceLanguages.Same(ChapterFileLanguage.Of(c), language))
            .Where(c => !leaveRemoved || !Chapter.IsRemoved(c))
            .ToList();
        var volumeFileIds = await VolumeFileIdsAsync(series.Id, ct);
        var linked = 0;
        var unrecognized = 0;

        // The folder the files are actually in. Not always Series.FolderName: a keep-new-standard
        // import links the original folder while FolderName already names the standard one.
        var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(seriesDir));
        var ordered = files.OrderBy(f => f).ToList();
        var byNumber = ByNumber(chapters, ordered.Select(f => ReleaseNameParser.ParseFileName(f)));
        var (existing, created) = await AddMissingRowsAsync(series, seriesDir, ordered, sourceName, releaseName,
            queueConversion, ct);
        var index = 0;
        var unlinkedVolumeFiles = new List<(ParsedReleaseFile Parsed, ChapterFile Record, string Path)>();
        var volumeFiles = new List<(int FileId, string AbsolutePath, ParsedReleaseFile Parsed)>();
        var processed = new List<ChapterFromFilesService.FileOnDisk>();
        var rewrites = new List<(string Path, ParsedReleaseFile Parsed, Chapter? Chapter, ChapterFile Record)>();
        var userTags = updateComicInfo ? await TagService.LabelsForSeriesAsync(db, series.Id, ct) : [];
        var chapterTitleFormat = updateComicInfo
            ? NamingService.ValidChapterTitleFormat(await settings.GetAsync(SettingKeys.LibraryChapterTitleFormat, ct))
            : null;

        foreach (var file in ordered)
        {
            // A rewrite takes far longer than a link, so where there are rewrites they are what is counted.
            if (progress != null && !updateComicInfo)
            {
                await progress(++index, ordered.Count);
            }

            var parsed = ReleaseNameParser.ParseFileName(file);
            var relativePath = Path.Combine(folderName, Path.GetRelativePath(seriesDir, file));

            var chapterFile = existing[LibraryPaths.ComparisonKey(relativePath)];
            // The spelling on disk wins: a row written under the other separator, or with
            // different casing, is repaired here rather than duplicated.
            chapterFile.RelativePath = relativePath;
            var size = new FileInfo(file).Length;
            if (chapterFile.Size != size)
            {
                chapterFile.MeasuredAtUtc = null;
                chapterFile.ResetConversion();
                chapterFile.ForgetUpscaleCheck();
                chapterFile.ChapterMarks = null;
            }

            chapterFile.Size = size;
            chapterFile.ReleaseName ??= releaseName;
            processed.Add(new(chapterFile.Id, file, parsed));

            if (parsed.IsVolume)
            {
                volumeFileIds.Add(chapterFile.Id);
            }

            List<Chapter> matched = [];
            if (!parsed.IsRecognized)
            {
                unrecognized++;
            }
            else
            {
                matched = LinkChapters(chapters, byNumber, parsed, chapterFile.Id, file, volumeFileIds, replaceExisting,
                    displaceableFileIds);
                if (matched.Count == 0 && parsed.IsVolume)
                {
                    // No volume metadata to range-match against — read the chapters the
                    // compilation actually contains from its page file names.
                    matched = LinkVolumeByContents(chapters, byNumber, parsed, file, chapterFile.Id, volumeFileIds,
                        replaceExisting, displaceableFileIds);
                }

                if (parsed.IsVolume)
                {
                    volumeFiles.Add((chapterFile.Id, file, parsed));
                }

                if (matched.Count > 0)
                {
                    linked++;
                }
                else if (parsed.IsVolume)
                {
                    unlinkedVolumeFiles.Add((parsed, chapterFile, file));
                }
            }

            rewrites.Add((file, parsed, matched.Count == 1 ? matched[0] : null, chapterFile));
        }

        // Volume CBZs that matched nothing usually mean the chapter rows carry no
        // volume info (scrape sources don't have it). Pull the chapter→volume map
        // from a volume-capable source and retry those files with exact ranges.
        if (unlinkedVolumeFiles.Count > 0 && await TryBackfillChapterVolumesAsync(series, chapters, ct))
        {
            linked += unlinkedVolumeFiles.Count(
                x => LinkChapters(chapters, byNumber, x.Parsed, x.Record.Id, x.Path, volumeFileIds, replaceExisting,
                    displaceableFileIds).Count > 0);
        }

        // A volume file that range-matched some chapters can still contain others the
        // provider assigned to a different volume (compilation vs provider boundaries
        // disagree). Link any still-missing chapter its page markers prove it contains.
        linked += FillVolumeContents(chapters, byNumber, volumeFiles, volumeFileIds, replaceExisting, displaceableFileIds);

        linked += await LinkLoneFileAsync(series, chapters, ct);
        await EstimateCompletedVolumeLinksAsync(series, chapters, Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(seriesDir))!, ct);
        // An upgrade links against part of the chapter list, so it builds nothing from what it left over.
        if (fromFiles is not null && (buildChapters || (language is null && displaceableFileIds is null)))
        {
            await fromFiles.RetireVolumeEntriesAsync(series, chapters, ct);
            linked += await fromFiles.BuildAsync(series, chapters, processed, ct, Markers, language);
        }

        // Only a grabbed release is a download. Adopting files that were already on disk (rescan,
        // library import) is linking, and counting it would credit a whole back catalogue as downloaded.
        if (created > 0 && (sourceName.StartsWith("torrent:", StringComparison.Ordinal) ||
                            sourceName.StartsWith(DirectRelease.Protocol + ":", StringComparison.Ordinal)))
        {
            // One event per adoption batch; value = ChapterFile rows created, so a file that
            // already had a row is never counted as downloaded again.
            await stats.StageAsync(StatsEventType.ChapterDownloaded, series.Id, series.Title, created, ct: ct);
        }

        await db.SaveChangesAsync(ct);
        if (afterLinks != null)
        {
            await afterLinks();
        }

        // Last, as it takes minutes on a slow disk: Maki closed during it left files no chapter pointed at,
        // which read as missing until somebody rescanned the series. A dropped request doesn't stop it: the
        // files have rows by now, so no later pass would write the rest.
        var stopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
        foreach (var (path, parsed, chapter, record) in updateComicInfo ? rewrites : [])
        {
            stopping.ThrowIfCancellationRequested();
            if (progress != null)
            {
                await progress(++index, ordered.Count);
            }

            // The rewrite swaps a new archive over the name, which would turn a hardlinked file (a
            // seeding torrent, an import's zip) into a second full copy.
            if (!HardLinks.IsShared(path) &&
                StandardizeComicInfo(path, series, parsed, chapter, record, userTags, chapterTitleFormat: chapterTitleFormat))
            {
                // Its new size, or Health reads the file as changed when Maki is closed before the last one.
                await db.SaveChangesAsync(CancellationToken.None);
            }
        }

        if (ordered.Count > 0)
        {
            kavitaScans.QueueScan(seriesDir, series.Id);
        }

        return (linked, unrecognized);
    }

    /// <summary>
    /// Records <paramref name="files"/> as the series' files without linking any of them. A library
    /// import does this before its series has chapters to link against: the rows are what claim the
    /// folder, keep a failed import's series, and quiet the health sweep while the source match
    /// runs. <see cref="SourceMatchWorkerHostedService"/> links them with <see cref="LinkFilesAsync"/>
    /// afterwards, which reuses these rows. Returns how many files were registered.
    /// </summary>
    public async Task<int> RegisterFilesAsync(
        Series series, string seriesDir, IEnumerable<string> files, string sourceName, CancellationToken ct = default)
    {
        var ordered = files.OrderBy(f => f).ToList();
        await AddMissingRowsAsync(series, seriesDir, ordered, sourceName, null, false, ct);
        return ordered.Count;
    }

    private async Task<(Dictionary<string, ChapterFile> Existing, int Created)> AddMissingRowsAsync(
        Series series, string seriesDir, IReadOnlyList<string> ordered, string sourceName, string? releaseName,
        bool queueConversion, CancellationToken ct)
    {
        DateTime? queuedAt = queueConversion && ordered.Count > 0 &&
                             (await PageConversionOptions.ReadAsync(db, ct)).Active is not null
            ? DateTime.UtcNow
            : null;

        // Every row the series already has, keyed the way two paths count as one file. A torrent
        // whose import is re-run (a poll cut off before the queue row was saved, a parked item the
        // user settles after the job already placed its files) hands over paths that are already
        // in the folder and already have a row; inserting again gave one file two rows.
        var existing = (await db.ChapterFiles.Where(f => f.SeriesId == series.Id).ToListAsync(ct))
            .GroupBy(f => LibraryPaths.ComparisonKey(f.RelativePath), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(f => f.Id).First(), StringComparer.OrdinalIgnoreCase);

        var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(seriesDir));
        var created = 0;
        foreach (var file in ordered)
        {
            var relativePath = Path.Combine(folderName, Path.GetRelativePath(seriesDir, file));
            var key = LibraryPaths.ComparisonKey(relativePath);
            if (existing.ContainsKey(key))
            {
                continue;
            }

            var adopted = new ChapterFile
            {
                SeriesId = series.Id,
                RelativePath = relativePath,
                Size = new FileInfo(file).Length,
                SourceName = sourceName,
                ReleaseName = releaseName,
                DateAdded = DateTime.UtcNow,
                ConversionQueuedAtUtc = queuedAt
            };
            var (tier, group) = quality.ResolveProvenance(adopted, null);
            ChapterFileQualityService.StampTierOnly(adopted, tier, group);
            db.ChapterFiles.Add(adopted);
            existing[key] = adopted;
            created++;
        }

        // New rows go in together so one save assigns every id the linking pass needs.
        if (created > 0)
        {
            await db.SaveChangesAsync(ct);
            if (queuedAt is not null)
            {
                PageConversionWorker.Signal();
            }

            CreditScanWorker.Signal();

            Watermarks.WatermarkScanWorker.Signal();
        }

        return (existing, created);
    }

    private static readonly TimeSpan LeftoverAge = TimeSpan.FromDays(7);

    /// <summary>
    /// Deletes the half-written archives a killed Maki left beside the files it was building
    /// (<see cref="FileNameSanitizer.PartialPath"/>, <see cref="UpgradeTrash.ReplaceFile(string, string)"/>).
    /// </summary>
    private void DeleteLeftovers(IEnumerable<string> files)
    {
        foreach (var file in files.Where(f => f.EndsWith(".cbz.partial", StringComparison.OrdinalIgnoreCase) ||
                                              f.EndsWith(".maki-replace", StringComparison.Ordinal)))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow - LeftoverAge)
                {
                    File.Delete(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not delete {File}", file);
            }
        }
    }

    /// <summary>
    /// Reconciles a series' ChapterFile records with the folder on disk:
    /// removes records for deleted files, adopts files that appeared outside
    /// Maki, and retries linking files that matched no chapter earlier
    /// (e.g. volume CBZs adopted before chapters had volume metadata).
    /// </summary>
    public async Task<RescanResult> RescanSeriesAsync(Series series, CancellationToken ct = default)
    {
        _ = series.RootFolder ?? throw new InvalidOperationException("Series has no root folder loaded");
        using var seriesLock = await SeriesLocks.SeriesAsync(series.Id, ct);

        // First, since it can move the series back: files a cut-off move or rename left elsewhere read as deleted here.
        // While one waits for its share, no row is let go of.
        var settled = paths is null || await MoveJournal.RecoverSeriesAsync(db, paths, series.Id, logger, ct);

        // The caller read the series before the lock, so a move that held it first has changed the
        // root or folder since. Listing the old place would read every file as deleted.
        var placed = await db.Series.AsNoTracking()
            .Where(s => s.Id == series.Id && s.RootFolder != null)
            .Select(s => new { s.RootFolderId, s.FolderName, s.RootFolder!.Path })
            .FirstOrDefaultAsync(ct);
        if (placed is null)
        {
            return new RescanResult(0, 0, 0, 0, RootUnavailable: true);
        }

        if (series.RootFolderId != placed.RootFolderId || series.FolderName != placed.FolderName)
        {
            series.RootFolderId = placed.RootFolderId;
            series.FolderName = placed.FolderName;
        }

        var rootPath = placed.Path;
        using var markerMemo = RememberMarkers();

        // An unmounted share looks exactly like every file having been deleted, so a missing root
        // changes nothing, and step 1 below keeps the rows of any folder it could not list.
        var folders = await SeriesFolders.ForAsync(db, series, ct);
        if (!await RootAvailability.IsOnlineAsync(rootPath, holdsFiles: false, ct))
        {
            logger.LogWarning("Skipping rescan of '{Title}': root folder {Root} is not reachable",
                series.Title, rootPath);
            return new RescanResult(0, 0, 0, 0, RootUnavailable: true);
        }

        var chapters = await db.Chapters.Where(c => c.SeriesId == series.Id).ToListAsync(ct);
        var dbFiles = await db.ChapterFiles.Where(f => f.SeriesId == series.Id).ToListAsync(ct);
        var volumeFileIds = dbFiles
            .Where(f => ReleaseNameParser.ParseFileName(f.RelativePath).IsVolume)
            .Select(f => f.Id)
            .ToHashSet();

        // An empty root is usually an unmounted share's mount point, so a folder missing from it
        // says nothing. Under a root that lists anything, a missing folder was deleted or renamed.
        var rootListable = await RootAvailability.IsOnlineAsync(rootPath, holdsFiles: true, ct);
        // Folders that could not be listed: what they hold is unknown, so none of it counts as deleted.
        var unlisted = new List<string>();
        var onDisk = new List<(string SeriesDir, string AbsolutePath, string RelativePath)>();
        var readableFolders = new HashSet<string>(LibraryPaths.FolderComparer);
        foreach (var folder in folders)
        {
            // A symlink or junction anywhere below the root would have adoption read, and the
            // ComicInfo rewrite modify, archives outside the library.
            if (LibraryPaths.ResolveNoLinks(rootPath, folder) is not { } seriesDir)
            {
                continue;
            }

            if (!Directory.Exists(seriesDir))
            {
                if (rootListable)
                {
                    readableFolders.Add(folder);
                }

                continue;
            }

            try
            {
                var found = LibraryPaths.EnumerateFilesNoLinks(
                        seriesDir, child => !LibraryPaths.IsSystemFolder(child), (child, ex) =>
                        {
                            logger.LogWarning(ex, "Rescan of '{Title}' could not read {Folder}", series.Title, child);
                            unlisted.Add(child + Path.DirectorySeparatorChar);
                        })
                    .ToList();
                DeleteLeftovers(found);
                onDisk.AddRange(found
                    .Where(ComicFile.IsComic)
                    .Select(f => (seriesDir, f, Path.Combine(folder, Path.GetRelativePath(seriesDir, f)))));
                readableFolders.Add(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Rescan of '{Title}' could not read {Folder}", series.Title, seriesDir);
            }
        }

        // A 7z or RAR under a ".cbz" name links fine and then reads as having no pages. A known file measured
        // with pages at the size it still has was opened as a zip then, so it is not sniffed again.
        var knownByKey = dbFiles
            .GroupBy(f => LibraryPaths.ComparisonKey(f.RelativePath), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var file in onDisk.Where(f => ComicFile.IsCbz(f.AbsolutePath)))
        {
            ct.ThrowIfCancellationRequested();
            var known = knownByKey.GetValueOrDefault(LibraryPaths.ComparisonKey(file.RelativePath));
            if (known is not null && ProvenZip(known, file.AbsolutePath))
            {
                continue;
            }

            if (RepackMislabelled(file.AbsolutePath, ct) && known is not null)
            {
                known.Size = new FileInfo(file.AbsolutePath).Length;
                known.MeasuredAtUtc = null;
                known.ResetConversion();
                known.ForgetUpscaleCheck();
                archives.Invalidate(known.Id);
            }
        }

        // A known file replaced outside Maki: what was measured and recorded about it was the old one's.
        foreach (var file in onDisk)
        {
            if (knownByKey.GetValueOrDefault(LibraryPaths.ComparisonKey(file.RelativePath)) is { } known &&
                SizeOf(file.AbsolutePath) is { } size && size != known.Size)
            {
                var now = DateTime.UtcNow;
                if (known.ReplacedAtUtc == known.DateAdded)
                {
                    // The two being equal is what says a re-download is no new content.
                    known.DateAdded = now;
                }

                known.ReplacedAtUtc = now;
                known.SourceChapterId = null;
                known.Size = size;
                known.ChapterMarks = null;
                known.PageCount = null;
                known.MeasuredAtUtc = null;
                known.ResetConversion();
                known.ForgetUpscaleCheck();
                archives.Invalidate(known.Id);
            }
        }

        var diskRelPaths = onDisk
            .Select(f => LibraryPaths.ComparisonKey(f.RelativePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 1. Files deleted from disk: drop the record, free the chapters. Only rows whose folder
        // was actually listed: a folder that is not there says nothing about the files in it, and a
        // file directly in the root says nothing under a root that lists empty.
        bool Gone(ChapterFile f)
        {
            if (LibraryPaths.TopFolder(f.RelativePath) is { } top
                    ? !readableFolders.Contains(top) || diskRelPaths.Contains(LibraryPaths.ComparisonKey(f.RelativePath))
                    : !rootListable)
            {
                return false;
            }

            // The listing above never returns a linked file, but one that is there was not deleted. A
            // linked folder on the way still counts as gone, as it always has.
            return LibraryPaths.ResolveForDelete(rootPath, f.RelativePath) is not { } path ||
                   !(File.Exists(path) || LibraryPaths.IsLink(path) ||
                     unlisted.Any(dir => path.StartsWith(dir, LibraryPaths.PathComparison)));
        }

        var removed = 0;
        foreach (var dbFile in dbFiles.Where(f => settled && Gone(f)).ToList())
        {
            foreach (var chapter in chapters.Where(c => c.ChapterFileId == dbFile.Id))
            {
                chapter.ChapterFileId = null;
            }

            // Drop the reader's cached page list with the record. SQLite reuses rowids after a
            // delete, so a later adopt can land on this same id with a completely different
            // archive behind it — and the cache's size guard would not notice.
            archives.Invalidate(dbFile.Id);

            db.ChapterFiles.Remove(dbFile);
            dbFiles.Remove(dbFile);
            removed++;
        }

        var parsedNames = dbFiles.Select(f => ReleaseNameParser.ParseFileName(f.RelativePath)).ToList();
        var byNumber = ByNumber(chapters, parsedNames);
        ReleaseUnmarkedChapters(chapters, dbFiles, rootPath);

        // 2. Known files no chapter points at: retry matching with current chapter data. A file only a
        // volume entry holds is retried too, so chapters a source lists since can take it over.
        var linkedFileIds = chapters
            .Where(c => c.ChapterFileId != null && !Chapter.IsVolumeEntry(c))
            .Select(c => c.ChapterFileId!.Value)
            .ToHashSet();
        var unlinkedFiles = dbFiles
            .Where(f => !linkedFileIds.Contains(f.Id))
            .Select(f => (File: f, Parsed: ReleaseNameParser.ParseFileName(f.RelativePath)))
            .ToList();
        if (unlinkedFiles.Any(x => x.Parsed.IsVolume))
        {
            await TryBackfillChapterVolumesAsync(series, chapters, ct);
        }

        // One whose file was removed on purpose is not missing, though a volume that was here all along holds it.
        var kept = chapters.Where(c => !Chapter.IsRemoved(c)).ToList();
        var keptByNumber = ByNumber(kept, parsedNames);
        var relinked = 0;
        foreach (var (dbFile, parsed) in unlinkedFiles)
        {
            if (!parsed.IsRecognized)
            {
                continue;
            }

            var absolutePath = LibraryPaths.ResolveNoLinks(rootPath, LibraryPaths.ComparisonKey(dbFile.RelativePath));
            // A spare single-chapter file only fills a chapter nothing backs. Taking one off another
            // single file would hand it back on the next rescan, the two swapping ownership forever;
            // deliberate replacement is relink and import's job.
            var matched = LinkChapters(parsed.IsVolume ? kept : chapters, parsed.IsVolume ? keptByNumber : byNumber,
                parsed, dbFile.Id, absolutePath, volumeFileIds, replaceExisting: !parsed.IsChapter);
            if (matched.Count == 0 && parsed.IsVolume)
            {
                if (absolutePath is not null)
                {
                    matched = LinkVolumeByContents(kept, keptByNumber, parsed, absolutePath, dbFile.Id, volumeFileIds);
                }
            }

            if (matched.Count > 0)
            {
                relinked++;
            }
        }

        // Re-link chapters a volume file on disk demonstrably contains (per its embedded
        // page markers) but that stayed missing or sit on a single-chapter file: chapters that
        // appeared after the file was first linked, or that fell outside the provider's volume
        // range for this file. Runs on already-linked volume files too, which the unlinked-file
        // retry above skips.
        var volumeFilesOnDisk = dbFiles
            .Select(f => (
                f.Id,
                AbsolutePath: LibraryPaths.ResolveNoLinks(rootPath, LibraryPaths.ComparisonKey(f.RelativePath)),
                Parsed: ReleaseNameParser.ParseFileName(f.RelativePath)))
            .Where(f => f.AbsolutePath is not null)
            .Select(f => (f.Id, f.AbsolutePath!, f.Parsed))
            .ToList();
        relinked += FillVolumeContents(kept, keptByNumber, volumeFilesOnDisk, volumeFileIds, replaceExisting: true);

        if (fromFiles is not null)
        {
            await fromFiles.RetireVolumeEntriesAsync(series, chapters, ct);
            var present = volumeFilesOnDisk
                .Where(f => File.Exists(f.Item2))
                .Select(f => new ChapterFromFilesService.FileOnDisk(f.Id, f.Item2, f.Parsed))
                .ToList();
            relinked += await fromFiles.BuildAsync(series, chapters, present, ct, Markers);
        }

        await db.SaveChangesAsync(ct);

        // 3. Files on disk we have no record of yet.
        var knownRelPaths = dbFiles
            .Select(f => LibraryPaths.ComparisonKey(f.RelativePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newFiles = onDisk.Where(f => !knownRelPaths.Contains(LibraryPaths.ComparisonKey(f.RelativePath))).ToList();
        var linkedNew = 0;
        var unrecognized = 0;
        var writeComicInfo = newFiles.Count > 0 &&
                             await settings.GetAsync(SettingKeys.LibraryWriteComicInfo, ct) != "false";
        foreach (var group in newFiles.GroupBy(f => f.SeriesDir))
        {
            var (linked, skipped) = await LinkFilesAsync(
                series, group.Key, group.Select(f => f.AbsolutePath), "rescan",
                updateComicInfo: writeComicInfo, ct: ct);
            linkedNew += linked;
            unrecognized += skipped;
        }

        if (newFiles.Count == 0)
        {
            // LinkFilesAsync runs the estimator itself; cover the no-new-files path too.
            await EstimateCompletedVolumeLinksAsync(series, chapters, rootPath, ct);
            await db.SaveChangesAsync(ct);
        }

        return new RescanResult(linkedNew, relinked, removed, unrecognized);
    }

    /// <summary>
    /// Re-standardizes the ComicInfo.xml inside every CBZ the series owns:
    /// files Maki downloaded itself are already standard and come back as
    /// no-ops. Skips hardlinked archives so seeding torrents and shared imports
    /// are never broken. Used by the bulk "update ComicInfo" action.
    /// </summary>
    public async Task<(int Updated, int Total, int SkippedHardlinks)> UpdateComicInfoAsync(
        Series series, bool replaceTitles = false, CancellationToken ct = default)
    {
        _ = series.RootFolder ?? throw new InvalidOperationException("Series has no root folder loaded");
        using var seriesLock = await SeriesLocks.SeriesAsync(series.Id, ct);

        // Re-read placement under the lock: a move or delete that held the lock first may have
        // changed the series' root folder or folder name since the caller loaded it.
        var placed = await db.Series.AsNoTracking()
            .Where(s => s.Id == series.Id && s.RootFolder != null)
            .Select(s => new { s.RootFolderId, s.FolderName, s.RootFolder!.Path })
            .FirstOrDefaultAsync(ct);
        if (placed is null)
        {
            return (0, 0, 0);
        }

        var rootPath = placed.Path;
        var folderName = placed.FolderName;

        var files = await db.ChapterFiles.Where(f => f.SeriesId == series.Id).ToListAsync(ct);
        var chapters = await db.Chapters
            .Where(c => c.SeriesId == series.Id && c.ChapterFileId != null)
            .ToListAsync(ct);
        var userTags = await TagService.LabelsForSeriesAsync(db, series.Id, ct);
        var chapterTitleFormat = NamingService.ValidChapterTitleFormat(
            await settings.GetAsync(SettingKeys.LibraryChapterTitleFormat, ct));
        var urls = (await db.ChapterSourceLinks
                .Where(l => l.Chapter!.SeriesId == series.Id)
                .Select(l => new { l.ChapterId, l.SourceMapping!.SourceName, Url = l.Url ?? l.SourceMapping.Url })
                .ToListAsync(ct))
            .GroupBy(l => (l.ChapterId, l.SourceName))
            .ToDictionary(g => g.Key, g => (string?)g.First().Url);

        var updated = 0;
        var skippedHardlinks = 0;
        try
        {
            foreach (var chapterFile in files)
            {
                ct.ThrowIfCancellationRequested();
                // Resolve, not Combine: this opens and rewrites the archive in place, so a stored path
                // escaping the root, lexically or through a link, would turn an EditMetadata grant into
                // arbitrary file modification.
                var path = LibraryPaths.ResolveNoLinks(rootPath, chapterFile.RelativePath);
                if (path is null || !File.Exists(path))
                {
                    continue;
                }

                if (HardLinks.IsShared(path))
                {
                    skippedHardlinks++;
                    continue;
                }

                var parsed = ReleaseNameParser.ParseFileName(chapterFile.RelativePath);
                var linked = chapters.Where(c => c.ChapterFileId == chapterFile.Id).ToList();
                if (StandardizeComicInfo(path, series, parsed, linked.Count == 1 ? linked[0] : null, chapterFile,
                    userTags, urls, chapterTitleFormat, replaceTitles))
                {
                    updated++;
                }
            }
        }
        finally
        {
            // Each rewrite changed an archive's size on disk. Saved whatever stopped the loop, or the rows
            // rewritten before a cancelled request kept their old size and Health read each as changed.
            if (updated > 0)
            {
                await db.SaveChangesAsync(CancellationToken.None);
            }
        }

        if (updated > 0)
        {
            kavitaScans.QueueScan(Path.Combine(rootPath, folderName), series.Id);
        }

        return (updated, files.Count, skippedHardlinks);
    }

    /// <summary>
    /// Fills Chapter.Volume from a volume-capable source (MangaDex, whose feed still
    /// lists delisted chapters of licensed titles with their volume assignment) for
    /// chapter rows that have none — scrape sources don't carry volume info. Returns
    /// true when at least one chapter gained a volume. Existing volumes are kept. An archived series
    /// talks to no source, so a rescan of one (series page, or after a chapter edit) relinks files only.
    /// </summary>
    private async Task<bool> TryBackfillChapterVolumesAsync(Series series, List<Chapter> chapters, CancellationToken ct)
    {
        if (series.ArchivedAt is not null ||
            !chapters.Any(c => c.Volume == null && c.Number != null && c.EditedAt == null))
        {
            return false;
        }

        var disabledSources = await sourceAvailability.DisabledAsync(ct);
        var mappings = await db.SourceMappings
            .Where(m => m.SeriesId == series.Id && m.Enabled && !disabledSources.Contains(m.SourceName))
            .OrderBy(m => m.Priority)
            .ToListAsync(ct);
        foreach (var mapping in mappings)
        {
            if (sources.Find(mapping.SourceName) is not IChapterVolumeSource volumeSource)
            {
                continue;
            }

            try
            {
                var needed = chapters.Where(c => c.Volume == null && c.Number != null).Select(c => c.Number!.Value).ToHashSet();
                var volumeByNumber = await volumeSource.GetChapterVolumesAsync(mapping.SourceSeriesId, needed, ct);
                var filled = 0;
                foreach (var chapter in chapters.Where(c => c.Volume == null && c.Number != null && c.EditedAt == null))
                {
                    if (volumeByNumber.TryGetValue(chapter.Number!.Value, out var volume))
                    {
                        chapter.Volume = volume;
                        filled++;
                    }
                }

                if (filled > 0)
                {
                    logger.LogInformation(
                        "Backfilled volume info for {Count} chapters of '{Title}' from {Source}",
                        filled, series.Title, mapping.SourceName);
                    return true;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Volume backfill from {Source} failed for '{Title}'",
                    mapping.SourceName, series.Title);
            }
        }

        return false;
    }

    /// <summary>
    /// A series with one chapter and one file is an unambiguous pairing however the file is named,
    /// and a single-volume work or a one-shot usually has no number in its name to match on at all.
    /// Deliberately limited to a file whose name parses to nothing: a name that does carry a number
    /// disagrees with the chapter rather than saying nothing about it, and a series whose chapter
    /// list has not finished syncing would otherwise adopt the wrong file. Returns 1 when it links.
    /// </summary>
    private async Task<int> LinkLoneFileAsync(Series series, List<Chapter> chapters, CancellationToken ct)
    {
        if (chapters is not [{ ChapterFileId: null } chapter])
        {
            return 0;
        }

        var files = await db.ChapterFiles.Where(f => f.SeriesId == series.Id).Take(2).ToListAsync(ct);
        if (files is not [{ } file] || ReleaseNameParser.ParseFileName(file.RelativePath).IsRecognized)
        {
            return 0;
        }

        chapter.ChapterFileId = file.Id;
        logger.LogInformation(
            "Linked the only chapter of '{Title}' to its only file {File}, which has no number in its name",
            series.Title, file.RelativePath);
        return 1;
    }

    /// <summary>
    /// Fallback for series where no source maps chapters to volumes: if the series
    /// is finished (completed or cancelled) and the volume CBZs on disk cover every
    /// volume the metadata provider knows about, every chapter is provably present.
    /// Unlinked chapters are assigned to files by proportional position (chapters ÷
    /// volumes) — approximate per file, but the completeness itself is certain.
    /// Ongoing series are excluded because their chapter count runs ahead of the volumes, and a
    /// volume with page markers is skipped: its markers already said which chapters it holds.
    /// </summary>
    private async Task EstimateCompletedVolumeLinksAsync(
        Series series, List<Chapter> chapters, string rootPath, CancellationToken ct)
    {
        if (series.Status is not (SeriesStatus.Completed or SeriesStatus.Cancelled) ||
            series.TotalVolumes is not > 0 || series.TotalChapters is not > 0 ||
            !chapters.Any(c => c.ChapterFileId == null && c.Number != null))
        {
            return;
        }

        var volumeFiles = (await db.ChapterFiles.Where(f => f.SeriesId == series.Id).ToListAsync(ct))
            .Select(f => (File: f, Parsed: ReleaseNameParser.ParseFileName(f.RelativePath)))
            // A name that gives its chapters ("c001-003 (v01)") may hold only part of the volume.
            .Where(x => x.Parsed.IsVolume && x.Parsed.Chapters is null)
            .Select(x => (x.File, Start: x.Parsed.Volume!.Value, End: x.Parsed.VolumeEnd ?? x.Parsed.Volume!.Value))
            .ToList();

        var covered = volumeFiles.SelectMany(x => Enumerable.Range(x.Start, x.End - x.Start + 1)).ToHashSet();
        if (Enumerable.Range(1, series.TotalVolumes.Value).Any(v => !covered.Contains(v)))
        {
            return;
        }

        var marked = new Dictionary<int, bool>();
        bool HasMarkers(ChapterFile file)
        {
            if (!marked.TryGetValue(file.Id, out var has))
            {
                has = LibraryPaths.ResolveNoLinks(rootPath, file.RelativePath) is { } path &&
                      Markers(path).Count > 0;
                marked[file.Id] = has;
            }

            return has;
        }

        var chaptersPerVolume = (decimal)series.TotalChapters.Value / series.TotalVolumes.Value;
        foreach (var chapter in chapters.Where(c => c.ChapterFileId == null && c.Number is > 0 && !Chapter.IsRemoved(c)))
        {
            var volume = chapter.Volume
                ?? Math.Clamp((int)Math.Ceiling(chapter.Number!.Value / chaptersPerVolume), 1, series.TotalVolumes.Value);
            if (volumeFiles.FirstOrDefault(x => volume >= x.Start && volume <= x.End).File is { } file && !HasMarkers(file))
            {
                chapter.ChapterFileId = file.Id;
            }
        }
    }

    private static long? SizeOf(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a known file was measured with pages at the size it has now, and not written since: the
    /// measurement opened it as a zip (<see cref="Maki.Core.Quality.ChapterFileMeasurer.MeasureArchive"/> reads
    /// anything <c>ZipFile</c> refuses as zero pages), so it is not a mislabelled 7z, RAR or tar, and the repack
    /// check need not open it again. A file written after its measurement is sniffed, whatever its size.
    /// </summary>
    private static bool ProvenZip(ChapterFile known, string absolutePath)
    {
        if (known is not { MeasuredAtUtc: { } measuredAt, PageCount: > 0 })
        {
            return false;
        }

        try
        {
            var info = new FileInfo(absolutePath);
            return info.Length == known.Size && info.LastWriteTimeUtc <= DateTime.SpecifyKind(measuredAt, DateTimeKind.Utc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Chapters by number, in list order. Built once a pass, while no chapter joins or leaves the list.</summary>
    /// <param name="files">The names of the files being placed, which can be all that says the numbering restarts.</param>
    private static NumberedChapters ByNumber(List<Chapter> chapters, IEnumerable<ParsedReleaseFile> files) =>
        new(chapters.Where(c => c.Number is not null).ToLookup(c => c.Number!.Value),
            VolumeNumbering.Restarts(chapters.Select(c => (c.Number, c.Volume))
                .Concat(files.Select(f => (f.Number ?? f.Chapters?.First, f.Volume)))));

    private sealed record NumberedChapters(ILookup<decimal, Chapter> Chapters, bool Restarts)
    {
        /// <summary>
        /// The chapters a file means by <paramref name="number"/>: every one with it, or only those of the file's
        /// own volumes when each volume starts at chapter 1 again.
        /// </summary>
        public IEnumerable<Chapter> For(decimal number, ParsedReleaseFile file) =>
            !Restarts || file.Volume is not { } from
                ? Chapters[number]
                : Chapters[number].Where(c => c.Volume is not { } v || (v >= from && v <= (file.VolumeEnd ?? from)));
    }

    private Dictionary<string, IReadOnlyList<decimal>>? _markers;

    /// <summary>
    /// <see cref="VolumeChapterScanner.ScanCbz"/>, read once per file while a link pass remembers them
    /// (<see cref="RememberMarkers"/>): a rescan asks for one volume's markers up to five times, each a fresh
    /// open of the archive's directory, often over a share. Page names do not change inside a pass; the
    /// ComicInfo rewrite keeps them. Only a read that succeeded is remembered, so a file the share failed to
    /// serve once is asked again, as it was before the memo.
    /// </summary>
    private IReadOnlyList<decimal> Markers(string cbzPath)
    {
        if (_markers is null || ComicFile.IsPdf(cbzPath))
        {
            return VolumeChapterScanner.ScanCbz(cbzPath);
        }

        var key = Path.GetFullPath(cbzPath);
        if (_markers.TryGetValue(key, out var remembered))
        {
            return remembered;
        }

        IReadOnlyList<decimal> markers;
        try
        {
            using var archive = LegacyText.OpenZip(cbzPath);
            markers = VolumeChapterScanner.ChaptersInNames(CbzReader.PageNames(archive));
        }
        catch
        {
            // What ScanCbz answers for an archive it cannot read, left out of the memo.
            return [];
        }

        _markers[key] = markers;
        return markers;
    }

    /// <summary>Remembers markers until disposed; a pass nested in another keeps the outer one's.</summary>
    private MarkerMemo RememberMarkers()
    {
        if (_markers is not null)
        {
            return new MarkerMemo(null);
        }

        _markers = new Dictionary<string, IReadOnlyList<decimal>>(StringComparer.Ordinal);
        return new MarkerMemo(this);
    }

    private readonly struct MarkerMemo(CbzLinkService? owner) : IDisposable
    {
        public void Dispose()
        {
            if (owner is not null)
            {
                owner._markers = null;
            }
        }
    }

    private bool RepackMislabelled(string path, CancellationToken ct)
    {
        try
        {
            if (ComicSourceConverter.RepackMislabelled(path, ct))
            {
                logger.LogInformation("Rebuilt {File} as a CBZ; it held a 7z, RAR or tar archive", path);
                return true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not rebuild {File} as a CBZ", path);
        }

        return false;
    }

    /// <summary>
    /// Rewrites the file's embedded ComicInfo.xml to Maki's standard so Kavita
    /// groups it with downloaded chapters. Failures are logged, never fatal — the
    /// file stays linked either way.
    /// </summary>
    /// <param name="urls">Each linked chapter's page per source name, for Notes; null leaves the URL out.</param>
    private bool StandardizeComicInfo(
        string file, Series series, ParsedReleaseFile parsed, Chapter? chapter, ChapterFile chapterFile,
        IReadOnlyList<string> userTags, IReadOnlyDictionary<(int, string), string?>? urls = null,
        string? chapterTitleFormat = null, bool replaceChapterTitle = false)
    {
        try
        {
            var source = sources.Find(chapterFile.SourceName);
            var url = source is not null && chapter is not null
                ? urls?.GetValueOrDefault((chapter.Id, chapterFile.SourceName))
                : null;
            var provenance = new ComicInfoProvenance(source?.DisplayName, string.IsNullOrWhiteSpace(url) ? null : url,
                chapterFile.Tier);
            if (ComicInfoUpdater.UpdateFile(file, series, parsed, chapter, chapterFile.Group, userTags, provenance,
                chapterTitleFormat, replaceChapterTitle, chapterFile.ReleaseName))
            {
                chapterFile.Size = new FileInfo(file).Length; // rewrite changed the archive size
                // Belt and braces: the new size already invalidates the cache entry, but a
                // rewrite that happened to preserve the byte count would not.
                archives.Invalidate(chapterFile.Id);
                logger.LogInformation("Standardized ComicInfo.xml in {File}", chapterFile.RelativePath);
                return true;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not update ComicInfo.xml in {File}", chapterFile.RelativePath);
        }

        return false;
    }

    /// <summary>
    /// Ids of the series' volume/compilation files. Volumes outrank single-chapter files: a volume
    /// may take a chapter off a single file, a single file never takes one off a volume. The set
    /// is what lets the linkers tell the two apart from a bare <c>ChapterFileId</c>.
    /// </summary>
    private async Task<HashSet<int>> VolumeFileIdsAsync(int seriesId, CancellationToken ct) =>
        (await db.ChapterFiles.Where(f => f.SeriesId == seriesId).Select(f => new { f.Id, f.RelativePath }).ToListAsync(ct))
        .Where(f => ReleaseNameParser.ParseFileName(f.RelativePath).IsVolume)
        .Select(f => f.Id)
        .ToHashSet();

    /// <summary>
    /// Whether a volume file may take this chapter: it is free or sits on a single-chapter file. With a
    /// displaceable set, only the files in it may lose a chapter, volume or not.
    /// </summary>
    private static bool VolumeMayTake(
        Chapter chapter, HashSet<int> volumeFileIds, bool replaceExisting, IReadOnlySet<int>? displaceable = null) =>
        chapter.ChapterFileId is not { } fileId ||
        (replaceExisting && (displaceable?.Contains(fileId) ?? !volumeFileIds.Contains(fileId)));

    /// <summary>
    /// Links a volume/compilation CBZ to the chapters it actually contains by reading the
    /// chapter markers embedded in its page file names — the ground truth when the chapter
    /// rows carry no volume info to range-match against (scrape sources) or the compilation's
    /// boundaries disagree with the metadata provider's. Returns the chapters that were linked.
    /// </summary>
    private List<Chapter> LinkVolumeByContents(
        List<Chapter> chapters, NumberedChapters byNumber, ParsedReleaseFile parsed, string cbzPath, int chapterFileId,
        HashSet<int> volumeFileIds, bool replaceExisting = true, IReadOnlySet<int>? displaceable = null)
    {
        var numbers = parsed.Contents(Markers(cbzPath), chapters.Select(c => c.Number));
        if (numbers.Count == 0)
        {
            return [];
        }

        var languages = ChapterFileLanguage.ForVolume(
            ChapterFileLanguage.FromName(cbzPath, ChapterFileLanguage.SeriesLanguages(chapters)));
        List<Chapter> targets = [];
        foreach (var number in numbers)
        {
            var numbered = byNumber.For(number, parsed);
            var match = numbered.FirstOrDefault(c => c.ChapterFileId == null && ChapterFileLanguage.Allows(languages, c))
                        ?? numbered.FirstOrDefault(c => ChapterFileLanguage.Allows(languages, c)
                                                        && VolumeMayTake(c, volumeFileIds, replaceExisting, displaceable));
            if (match != null && !targets.Contains(match))
            {
                targets.Add(match);
            }
        }

        foreach (var chapter in targets)
        {
            chapter.ChapterFileId = chapterFileId;
            AdoptParsedVolume(chapter, parsed);
        }

        if (targets.Count > 0)
        {
            logger.LogInformation(
                "Linked {Count} chapters to volume file {File} from its embedded page names",
                targets.Count, Path.GetFileName(cbzPath));
        }

        return targets;
    }

    /// <summary>
    /// Unlinks chapters a volume file's page markers do not name. Older builds linked every chapter
    /// in the provider's range, so a source's splits and specials (2.1, 2.2) sat on a volume that
    /// only holds 1 to 5 and opened as the whole archive. A file linked by hand is left alone, and so
    /// is a volume whose markers name none of its chapters (no markers, or a per-volume numbering).
    /// </summary>
    private void ReleaseUnmarkedChapters(List<Chapter> chapters, List<ChapterFile> files, string rootPath)
    {
        // Each file only ever releases its own chapters, so grouping once up front reads the same.
        var byFile = chapters
            .Where(c => c.ChapterFileId != null && c.Number is not null && !Chapter.IsVolumeEntry(c))
            .ToLookup(c => c.ChapterFileId!.Value);
        foreach (var file in files)
        {
            if (file.SourceName == "Manual")
            {
                continue;
            }

            // Not only files named as volumes: a rename of such a span could name it "Ch.2.1-5".
            var held = byFile[file.Id].ToList();
            if ((held.Count < 2 && !ReleaseNameParser.ParseFileName(file.RelativePath).IsVolume) ||
                held.Count == 0 || LibraryPaths.ResolveNoLinks(rootPath, file.RelativePath) is not { } path ||
                !File.Exists(path))
            {
                continue;
            }

            var markers = Markers(path).ToHashSet();
            if (!VolumeChapterScanner.ListsContents(markers, held.Select(c => c.Number)))
            {
                continue;
            }

            // A chapter somebody marked a start for is in there, whatever the page names call it.
            var marked = ChapterMarks.Parse(file.ChapterMarks)?.Starts.Select(s => s.Chapter).ToHashSet() ?? [];
            var released = held.Where(c => !markers.Contains(c.Number!.Value) && !marked.Contains(c.Number!.Value)).ToList();
            foreach (var chapter in released)
            {
                chapter.ChapterFileId = null;
            }

            if (released.Count > 0)
            {
                logger.LogInformation(
                    "Unlinked {Count} chapter(s) from volume file {File}: its page names do not include them",
                    released.Count, Path.GetFileName(path));
            }
        }
    }

    /// <summary>
    /// For each volume/compilation CBZ, links any chapter the file demonstrably contains
    /// (per the chapter markers in its page file names) that is still unlinked. Unlike the
    /// initial adopt path this runs even when the file already links other chapters, so a
    /// file whose provider volume-range covered only part of its contents still gets the
    /// rest — and a rescan picks up chapters that appeared after the file was first linked.
    /// Takes unlinked chapters and, when <paramref name="replaceExisting"/> allows, chapters on
    /// single-chapter files; never one already on another volume. A chapter file named for a range
    /// ("c001-010") is filled the same way, but takes nothing from another file. Returns the number of
    /// chapters newly linked.
    /// </summary>
    private int FillVolumeContents(
        List<Chapter> chapters, NumberedChapters byNumber,
        IEnumerable<(int FileId, string AbsolutePath, ParsedReleaseFile Parsed)> files,
        HashSet<int> volumeFileIds, bool replaceExisting, IReadOnlySet<int>? displaceable = null)
    {
        var linked = 0;
        foreach (var (fileId, path, parsed) in files)
        {
            if ((!parsed.IsVolume && parsed.Chapters is null) || !File.Exists(path))
            {
                continue;
            }

            var filled = 0;
            var languages = ChapterFileLanguage.FromName(path, ChapterFileLanguage.SeriesLanguages(chapters));
            if (parsed.IsVolume)
            {
                languages = ChapterFileLanguage.ForVolume(languages);
            }

            foreach (var number in parsed.Contents(Markers(path), chapters.Select(c => c.Number)))
            {
                var numbered = byNumber.For(number, parsed);
                var chapter = numbered.FirstOrDefault(c => c.ChapterFileId == null && ChapterFileLanguage.Allows(languages, c))
                              ?? numbered.FirstOrDefault(c =>
                                  c.ChapterFileId != fileId && ChapterFileLanguage.Allows(languages, c) &&
                                  VolumeMayTake(c, volumeFileIds, replaceExisting && parsed.IsVolume, displaceable));
                if (chapter != null)
                {
                    chapter.ChapterFileId = fileId;
                    AdoptParsedVolume(chapter, parsed);
                    filled++;
                }
            }

            if (filled > 0)
            {
                linked += filled;
                logger.LogInformation(
                    "Linked {Count} previously-missing chapter(s) to volume file {File} from its embedded page names",
                    filled, Path.GetFileName(path));
            }
        }

        return linked;
    }

    /// <summary>Points matching chapters at the file; returns the chapters that were linked.</summary>
    /// <param name="filePath">
    /// The file on disk; a single file's name also says its language. A volume whose page names
    /// carry chapter markers links only the chapters the markers name. The provider's range alone
    /// would hand it every split and special a source lists for that volume (2.1, 2.2), which the
    /// reader can only open as the whole archive, and would orphan files it does not replace.
    /// </param>
    /// <param name="replaceExisting">
    /// False leaves a chapter that already has a file alone, so this file links only what nothing
    /// backs yet.
    /// </param>
    private List<Chapter> LinkChapters(
        List<Chapter> chapters, NumberedChapters byNumber, ParsedReleaseFile parsed, int chapterFileId, string? filePath,
        HashSet<int> volumeFileIds, bool replaceExisting = true, IReadOnlySet<int>? displaceable = null)
    {
        List<Chapter> targets = [];
        var languages = filePath is null
            ? null
            : ChapterFileLanguage.FromName(filePath, ChapterFileLanguage.SeriesLanguages(chapters));
        if (parsed.IsChapter)
        {
            // A single file replaces another single file, never a volume.
            bool Fits(Chapter c) => ChapterFileLanguage.Allows(languages, c);
            IReadOnlyList<decimal> numbers = parsed.Chapters is null
                ? [parsed.Number!.Value]
                : parsed.Contents(filePath is null ? [] : Markers(filePath), chapters.Select(c => c.Number));
            foreach (var number in numbers)
            {
                var numbered = byNumber.For(number, parsed);
                var match = numbered.FirstOrDefault(c => Fits(c) && c.ChapterFileId == null)
                            ?? (replaceExisting
                                ? numbered.FirstOrDefault(c =>
                                    Fits(c) && c.ChapterFileId is { } fileId &&
                                    (displaceable?.Contains(fileId) ?? !volumeFileIds.Contains(fileId)))
                                : null);
                if (match != null)
                {
                    targets.Add(match);
                }
            }
        }
        else if (parsed.IsVolume)
        {
            var end = parsed.VolumeEnd ?? parsed.Volume;
            var inRange = chapters
                .Where(c => c.Volume >= parsed.Volume && c.Volume <= end
                            && ChapterFileLanguage.Allows(ChapterFileLanguage.ForVolume(languages), c))
                .ToList();
            if (inRange.Count == 0)
            {
                return [];
            }

            HashSet<decimal> markers = [.. parsed.Contents(filePath is null ? [] : Markers(filePath), chapters.Select(c => c.Number))];
            var listsContents = VolumeChapterScanner.ListsContents(markers, inRange.Select(c => c.Number));
            targets = inRange
                .Where(c => c.ChapterFileId != chapterFileId && VolumeMayTake(c, volumeFileIds, replaceExisting, displaceable))
                .Where(c => (c.Number is { } number && markers.Contains(number)) ||
                            (c.ChapterFileId is null ? !listsContents || IsEntryOf(c, parsed) : markers.Count == 0))
                .ToList();
        }

        foreach (var chapter in targets)
        {
            chapter.ChapterFileId = chapterFileId;
            AdoptParsedVolume(chapter, parsed);
        }

        return targets;
    }

    /// <summary>
    /// Whether the row stands for this very volume. It takes the file with the chapters in it, which retires it
    /// (<see cref="ChapterFromFilesService.RetireVolumeEntriesAsync"/>); left alone it would still read as missing.
    /// </summary>
    internal static bool IsEntryOf(Chapter chapter, ParsedReleaseFile parsed) =>
        Chapter.IsVolumeEntry(chapter) && !Chapter.IsRemoved(chapter) && chapter.Volume == parsed.Volume &&
        (parsed.VolumeEnd is null || parsed.VolumeEnd == parsed.Volume);

    /// <summary>
    /// Copies the volume the file name carries onto a chapter that has none, so the naming tokens
    /// and the volume column can see it for a series no source maps to volumes. A chapter that
    /// already has one keeps it: the provider's assignment outranks a scene release's. A
    /// multi-volume compilation is skipped, since it says nothing about which of its volumes any
    /// one chapter belongs to, and so is a chapter whose volume the user set (or cleared) by hand.
    /// </summary>
    private static void AdoptParsedVolume(Chapter chapter, ParsedReleaseFile parsed)
    {
        if (parsed.VolumeEnd is null && parsed.Volume is int volume && chapter.EditedAt is null)
        {
            chapter.Volume ??= volume;
        }
    }
}
