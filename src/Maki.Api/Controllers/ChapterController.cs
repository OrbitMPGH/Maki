using System.Data;
using Microsoft.AspNetCore.Authorization;
using Maki.Api.Auth;
using Maki.Api.Dtos;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Parsing;
using Maki.Core.Paths;
using Maki.Core.Quality;
using Maki.Core.Reading;
using Maki.Core.Sources;
using Maki.Core.Security;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Controllers;

public record LinkChaptersRequest(int[] ChapterIds, string RelativePath);

public record SetChaptersWantedRequest(int[] ChapterIds, bool Wanted);
public record ClearDelistedRequest(int[] ChapterIds);

public record DownloadChaptersRequest(int[] ChapterIds);

public record DownloadChapterFromRequest(int SourceMappingId);

public record RedownloadRequest(int SeriesId, string SourceName);

/// <summary>A chapter no source lists. No number and no volume is a one-shot, which needs a title.</summary>
public record AddChapterRequest(int SeriesId, decimal? Number, int? Volume, string? Title, string? RelativePath);

public record EditChapterRequest(decimal? Number, int? Volume, string? Title);

/// <summary>Moves every chapter's number by <c>Shift</c>, and sets their volume when <c>SetVolume</c> (null clears it).</summary>
public record RenumberChaptersRequest(int[] ChapterIds, decimal? Shift, bool SetVolume, int? Volume);

[ApiController]
[Route("api/v1/chapter")]
public class ChapterController(
    ILocalizer localizer,
    MakiDbContext db,
    DownloadQueueService queue,
    ReaderArchiveCache archives,
    SourceRegistry sourceRegistry,
    SourceAvailability sourceAvailability,
    SourceChapterListCache chapterLists,
    DownloadBatchNotifier downloadBatches,
    ICurrentUser currentUser,
    ILogger<ChapterController> logger) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] int seriesId, [FromServices] UpgradeEvaluationService upgrades,
        [FromServices] IAppSettings settings, CancellationToken ct)
    {
        var rows = await db.Chapters
            .Where(c => c.SeriesId == seriesId)
            .Select(c => new
            {
                c.Id,
                c.SeriesId,
                c.Number,
                c.NumberRaw,
                c.Volume,
                c.Title,
                c.IsOneShot,
                c.Language,
                c.ReleaseDate,
                c.Wanted,
                HasFile = c.ChapterFileId != null,
                FileRemovedAt = c.ChapterFileId == null ? c.FileRemovedAt : null,
                FileAutoRemoved = c.ChapterFileId == null && c.FileRemovedAt != null && c.FileAutoRemoved,
                c.DelistedAt,
                c.EditedAt,
                FilePath = c.ChapterFile != null ? c.ChapterFile.RelativePath : null,
                // Where the file came from: a registered source's name, the literal "import" for a
                // file the user brought in from disk, "torrent:{indexer}" for a grabbed torrent, or
                // "direct:{source}" for a volume release a source hosts.
                // Only the first kind is ever replaced by a source-switch re-download.
                FileSourceName = c.ChapterFile != null ? c.ChapterFile.SourceName : null,
                FileReleaseName = c.ChapterFile != null ? c.ChapterFile.ReleaseName : null,
                // Only the quality columns; a new instance in a projection is never tracked.
                File = c.ChapterFile == null ? null : new ChapterFile
                {
                    Id = c.ChapterFile.Id,
                    RelativePath = c.ChapterFile.RelativePath,
                    Size = c.ChapterFile.Size,
                    SourceName = c.ChapterFile.SourceName,
                    ReleaseName = c.ChapterFile.ReleaseName,
                    Tier = c.ChapterFile.Tier,
                    Group = c.ChapterFile.Group,
                    PageCount = c.ChapterFile.PageCount,
                    MedianWidth = c.ChapterFile.MedianWidth,
                    MedianHeight = c.ChapterFile.MedianHeight,
                    UpscaleFactor = c.ChapterFile.UpscaleFactor,
                    ImageFormat = c.ChapterFile.ImageFormat,
                    OriginalImageFormat = c.ChapterFile.OriginalImageFormat,
                    ConversionSavedBytes = c.ChapterFile.ConversionSavedBytes,
                    ConversionCheckedAtUtc = c.ChapterFile.ConversionCheckedAtUtc,
                    CheckedWith = c.ChapterFile.CheckedWith,
                    SplitPageCount = c.ChapterFile.SplitPageCount,
                    MeasuredAtUtc = c.ChapterFile.MeasuredAtUtc,
                    Trusted = c.ChapterFile.Trusted
                }
            })
            .ToListAsync(ct);
        var evaluator = await upgrades.ForSeriesAsync(seriesId, ct);

        // When each file is due to be cleaned up, so the table can say so ahead of time.
        var deleteDue = rows.Count > 0 ? await ReadFileCleanupService.PendingAsync(db, settings, seriesId, ct) : [];
        var missingFiles = rows.Any(r => r.File != null) ? await HealthInventory.MissingChapterFilesAsync(db, seriesId, ct) : [];

        // When a chapter's backing file is a volume/compilation CBZ, surface that
        // volume so the UI can show "Vol.x Ch.y" even for scrape-source chapters that
        // carry no volume metadata (parsing can't run inside the EF query, so it's
        // done here in memory over the materialized rows). Deduplicated by file+language
        // because multiple chapters in a volume archive share one backing file.
        Dictionary<(int FileId, string Language), (string? VolumeLabel, ChapterFileQualityDto Quality)>? fileMeta = null;
        (string? VolumeLabel, ChapterFileQualityDto Quality) MetaFor(ChapterFile file, string language)
        {
            fileMeta ??= new Dictionary<(int, string), (string?, ChapterFileQualityDto)>();
            var key = (file.Id, language);
            if (!fileMeta.TryGetValue(key, out var meta))
            {
                meta = (VolumeFileLabel(file.RelativePath), evaluator?.Quality(file, language) ?? ChapterFileQualityDto.From(file));
                fileMeta[key] = meta;
            }
            return meta;
        }

        var byVolume = VolumeNumbering.Restarts(rows.Select(c => (c.Number, c.Volume, c.Language)));
        var chapters = ChapterOrder.Sort(rows, c => c.Number, c => c.Volume, c => c.IsOneShot, c => c.Id, byVolume).Select(c =>
        {
            var meta = c.File is null ? null : ((string? VolumeLabel, ChapterFileQualityDto Quality)?)MetaFor(c.File, c.Language);
            return new ChapterRowDto(
                c.Id,
                c.SeriesId,
                c.Number,
                c.NumberRaw,
                c.Volume,
                c.Title,
                c.IsOneShot,
                c.Language,
                c.ReleaseDate,
                c.Wanted,
                c.HasFile,
                c.FileRemovedAt,
                c.FileAutoRemoved,
                c.DelistedAt,
                c.EditedAt,
                c.File != null && missingFiles.Contains(c.File.Id),
                deleteDue.TryGetValue(c.Id, out var dueAt) ? dueAt : null,
                c.FilePath,
                c.FileSourceName,
                c.FileReleaseName,
                meta?.VolumeLabel,
                meta?.Quality);
        });

        return Ok(chapters);
    }

    private sealed record ChapterRowDto(
        int Id,
        int SeriesId,
        decimal? Number,
        string? NumberRaw,
        int? Volume,
        string? Title,
        bool IsOneShot,
        string? Language,
        DateTime? ReleaseDate,
        bool Wanted,
        bool HasFile,
        DateTime? FileRemovedAt,
        bool FileAutoRemoved,
        DateTime? DelistedAt,
        DateTime? EditedAt,
        bool FileMissing,
        DateTime? FileDeleteDueAt,
        string? FilePath,
        string? FileSourceName,
        string? FileReleaseName,
        string? FileVolume,
        ChapterFileQualityDto? FileQuality);

    /// <summary>The volume label ("3", "1-2") of a backing file when it is a volume compilation, else null.</summary>
    public static string? VolumeFileLabel(string? relativePath)
    {
        if (relativePath is null)
        {
            return null;
        }

        var parsed = ReleaseNameParser.ParseFileName(relativePath);
        if (!parsed.IsVolume)
        {
            return null;
        }

        return parsed.VolumeEnd is { } end && end != parsed.Volume
            ? $"{parsed.Volume}-{end}"
            : parsed.Volume!.Value.ToString();
    }

    /// <summary>
    /// Sets whether the user wants this chapter. Nothing in the download pipeline writes this flag,
    /// so a choice made here survives Smart top-ups and series monitor-mode changes. Turning it on for
    /// a chapter whose file was removed clears the removal, so the chapter reads as missing again.
    /// </summary>
    [Authorize(Policy = Policies.EditMetadata)]
    [HttpPut("{id:int}/wanted")]
    public async Task<IActionResult> SetWanted(int id, [FromQuery] bool wanted, CancellationToken ct)
    {
        var chapter = await db.Chapters.FindAsync([id], ct);
        if (chapter is null)
        {
            return NotFound();
        }

        if (wanted && !chapter.Wanted && chapter.ChapterFileId == null)
        {
            chapter.FileRemovedAt = null;
        }

        chapter.Wanted = wanted;
        await db.SaveChangesAsync(ct);
        return Ok(new { chapter.Id, chapter.Wanted });
    }

    /// <summary>Sets the wanted flag on a batch of chapters, for the Chapters table's select mode.</summary>
    [Authorize(Policy = Policies.EditMetadata)]
    [HttpPut("wanted")]
    public async Task<IActionResult> SetWantedBulk(
        [FromBody] SetChaptersWantedRequest request,
        CancellationToken ct)
    {
        if (request.ChapterIds.Length == 0)
        {
            return this.Fail(localizer, "error.chapter.noChaptersSelected");
        }

        var updated = await db.Chapters
            .Where(c => request.ChapterIds.Contains(c.Id))
            .ExecuteUpdateAsync(u => u
                .SetProperty(c => c.FileRemovedAt, c => request.Wanted && !c.Wanted && c.ChapterFileId == null
                    ? null
                    : c.FileRemovedAt)
                .SetProperty(c => c.Wanted, request.Wanted), ct);
        return Ok(new { updated });
    }

    /// <summary>
    /// Keeps chapters a sync flagged as delisted: the user checked them and the file is fine. A cleared
    /// chapter with no source link is never flagged again, since only losing a link stamps it.
    /// </summary>
    [Authorize(Policy = Policies.EditMetadata)]
    [HttpPost("delisted/clear")]
    public async Task<IActionResult> ClearDelisted([FromBody] ClearDelistedRequest request, CancellationToken ct)
    {
        if (request.ChapterIds.Length == 0)
        {
            return this.Fail(localizer, "error.chapter.noChaptersSelected");
        }

        var cleared = await db.Chapters
            .Where(c => request.ChapterIds.Contains(c.Id) && c.DelistedAt != null)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.DelistedAt, (DateTime?)null), ct);
        return Ok(new { cleared });
    }

    /// <summary>
    /// Queues a specific set of chapters, for the Chapters table's select mode. One request rather
    /// than a call per chapter so a 200-row selection is a single batch notification instead of 200.
    /// <para>
    /// Deliberately ignores <see cref="Chapter.Wanted"/>: picking rows by hand is a more explicit
    /// statement of intent than the switch is, and the per-row download button already works this way.
    /// </para>
    /// </summary>
    [Authorize(Policy = Policies.DownloadChapters)]
    [HttpPost("download")]
    public async Task<IActionResult> DownloadBulk(
        [FromBody] DownloadChaptersRequest request,
        CancellationToken ct)
    {
        if (request.ChapterIds.Length == 0)
        {
            return this.Fail(localizer, "error.chapter.noChaptersSelected");
        }

        var chapters = await db.Chapters
            .Where(c => request.ChapterIds.Contains(c.Id) && c.ChapterFileId == null)
            .Select(c => new { c.Id, c.SeriesId, c.Number, SeriesTitle = c.Series!.Title, Archived = c.Series.ArchivedAt != null })
            .ToListAsync(ct);

        // A mixed selection queues what it can; one made only of archived series would answer "0 queued".
        if (chapters.Count > 0 && chapters.All(c => c.Archived))
        {
            return this.Conflict(localizer, "error.series.archived");
        }

        // A selection can span series, and one unmapped series must not throw away the rest; the
        // bulk enqueue skips that series and reports why.
        var ordered = chapters.OrderBy(c => c.Number ?? decimal.MaxValue).ThenBy(c => c.Id).ToList();
        var result = await queue.EnqueueChaptersAsync(
            ordered.Select(c => c.Id).ToList(), DownloadOrigin.Manual, currentUser.UserId, ct, answerFirst: true);

        var titles = ordered.GroupBy(c => c.SeriesId).ToDictionary(g => g.Key, g => g.First().SeriesTitle);
        foreach (var batch in result.Queued.GroupBy(item => item.SeriesId))
        {
            await downloadBatches.QueuedAsync(batch.Key, titles[batch.Key], batch.Select(item => item.Id).ToList());
        }

        return Ok(new { queued = result.Queued.Count, error = result.Error is null ? null : localizer.Get(result.Error) });
    }

    /// <summary>
    /// Bulk-links chapters to a specific file in the series folder — for compilation CBZs
    /// or oddly-named files the automatic linker (<see cref="CbzLinkService"/>) couldn't
    /// match. Creates the backing <see cref="ChapterFile"/> record if the file was never
    /// imported (e.g. an "unrecognized" file surfaced by <c>GET /series/{id}/files</c>).
    /// </summary>
    [Authorize(Policy = Policies.EditMetadata)]
    [HttpPut("link")]
    public async Task<IActionResult> Link([FromBody] LinkChaptersRequest request, CancellationToken ct)
    {
        if (request.ChapterIds.Length == 0)
        {
            return this.Fail(localizer, "error.chapter.noChaptersSelected");
        }

        var chapters = await db.Chapters.Where(c => request.ChapterIds.Contains(c.Id)).ToListAsync(ct);
        if (chapters.Count != request.ChapterIds.Length)
        {
            return NotFound();
        }

        var seriesId = chapters[0].SeriesId;
        if (chapters.Any(c => c.SeriesId != seriesId))
        {
            return this.Fail(localizer, "error.chapter.differentSeries");
        }

        // Held so a rescan cannot insert the same file's row between the lookup below and the save.
        using var seriesLock = await SeriesLocks.SeriesAsync(seriesId, ct);

        var (file, failure) = await LinkableFileAsync(seriesId, request.RelativePath, ct);
        if (file is null)
        {
            return failure!;
        }

        foreach (var chapter in chapters)
        {
            chapter.ChapterFileId = file.Id;
        }

        await db.SaveChangesAsync(ct);
        archives.InvalidateSeriesPageSlices(seriesId);
        return Ok(new { fileId = file.Id, linked = chapters.Count });
    }

    /// <summary>
    /// The <see cref="ChapterFile"/> for a file in the series' folder, created when the file was never
    /// registered (an "unrecognized" file from <c>GET /series/{id}/files</c>). The caller holds the
    /// series lock, so a rescan cannot insert the same file's row between the lookup and the save.
    /// </summary>
    private async Task<(ChapterFile? File, IActionResult? Failure)> LinkableFileAsync(
        int seriesId, string requestedPath, CancellationToken ct)
    {
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series?.RootFolder is null)
        {
            return (null, this.Fail(localizer, "error.chapter.noRootFolder"));
        }

        // This is the one place a request-supplied path becomes a stored ChapterFile.RelativePath,
        // and every consumer of that column (delete, ComicInfo rewrite, the reader) joins it back
        // onto the root folder. A bare Path.Combine accepts "..\.." and discards the root outright
        // for an absolute argument, so an EditMetadata holder could point a row at maki.db and a
        // DeleteSeries holder could then delete it. Resolve is the containment check; reject rather
        // than sanitize, so nothing escaping ever reaches the database. ResolveNoLinks also refuses a
        // symlink or junction inside the series folder, which would lead out lexically unseen.
        var absPath = LibraryPaths.ResolveNoLinks(series.RootFolder.Path, requestedPath);
        if (absPath is null)
        {
            return (null, this.Fail(localizer, "error.chapter.pathOutsideRoot"));
        }

        // "./X/a.cbz" and "../Root/X/a.cbz" resolve inside the root but store a "." or ".." top
        // folder, which SeriesFolders would then hand to rescan and relink as this series' folder.
        var relativePath = Path.GetRelativePath(series.RootFolder.Path, absPath);
        if (Path.IsPathRooted(relativePath) || relativePath == ".." ||
            relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            LibraryPaths.TopFolder(relativePath) is "" or "." or "..")
        {
            return (null, this.Fail(localizer, "error.chapter.pathOutsideRoot"));
        }

        // Same exclusion SeriesFolders.ForAsync uses: a folder another series already owns never
        // becomes this one's, manual link or not. Skipped when the top folder is this series' own
        // folder: legacy data can have another series sharing that same FolderName, and linking
        // into your own folder must not be refused over that.
        if (LibraryPaths.TopFolder(relativePath) is { } topFolder &&
            !LibraryPaths.FolderComparer.Equals(topFolder, series.FolderName))
        {
            var otherFolders = (await db.Series
                    .Where(s => s.RootFolderId == series.RootFolderId && s.Id != series.Id)
                    .Select(s => s.FolderName)
                    .ToListAsync(ct))
                .ToHashSet(LibraryPaths.FolderComparer);
            if (otherFolders.Contains(topFolder))
            {
                return (null, this.Fail(localizer, "error.chapter.pathInOtherSeries"));
            }
        }

        if (!System.IO.File.Exists(absPath))
        {
            return (null, this.Fail(localizer, "error.chapter.fileNotFound"));
        }

        var file = await db.ChapterFiles
            .FirstOrDefaultAsync(f => f.SeriesId == seriesId && f.RelativePath == relativePath, ct);
        if (file is null)
        {
            file = new ChapterFile
            {
                SeriesId = seriesId,
                RelativePath = relativePath,
                Size = new FileInfo(absPath).Length,
                SourceName = "Manual",
                DateAdded = DateTime.UtcNow
            };
            ChapterFileQualityService.StampTierOnly(file, null, null);
            db.ChapterFiles.Add(file);
            await db.SaveChangesAsync(ct);
        }

        return (file, null);
    }

    /// <summary>Clears the file link on the given chapters, leaving them missing/unlinked.</summary>
    [Authorize(Policy = Policies.EditMetadata)]
    [HttpPut("unlink")]
    public async Task<IActionResult> Unlink([FromBody] int[] chapterIds, CancellationToken ct)
    {
        var chapters = await db.Chapters.Where(c => chapterIds.Contains(c.Id)).ToListAsync(ct);
        var locks = new List<IDisposable>();
        try
        {
            foreach (var seriesId in chapters.Select(c => c.SeriesId).Distinct().Order())
            {
                locks.Add(await SeriesLocks.SeriesAsync(seriesId, ct));
            }

            foreach (var chapter in chapters)
            {
                chapter.ChapterFileId = null;
            }

            await db.SaveChangesAsync(ct);
            foreach (var seriesId in chapters.Select(c => c.SeriesId).Distinct())
            {
                archives.InvalidateSeriesPageSlices(seriesId);
            }
        }
        finally
        {
            locks.ForEach(l => l.Dispose());
        }

        return Ok(new { unlinked = chapters.Count });
    }

    /// <summary>
    /// Adds a chapter by hand, for a file no source lists or whose name carries no number. Optionally
    /// links a file in the series folder to it. Sync matches it by number and language like any other
    /// row, so a source that lists it later adds its link to this row.
    /// </summary>
    [Authorize(Policy = Policies.EditMetadata)]
    [HttpPost]
    public async Task<IActionResult> Add(
        [FromBody] AddChapterRequest request, [FromServices] IAppSettings settings, CancellationToken ct)
    {
        var title = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim();
        if (ChapterEditFailure(request.Number, request.Volume, title) is { } invalid)
        {
            return this.Fail(localizer, invalid);
        }

        var series = await db.Series.FirstOrDefaultAsync(s => s.Id == request.SeriesId, ct);
        if (series is null)
        {
            return NotFound();
        }

        Chapter chapter;
        using (await SeriesLocks.SeriesAsync(series.Id, ct))
        {
            var chapters = await db.Chapters.Where(c => c.SeriesId == series.Id).ToListAsync(ct);
            var language = ChapterFileLanguage.SeriesLanguages(chapters).Order(StringComparer.Ordinal).FirstOrDefault()
                           ?? Maki.Core.Naming.FileNameBuilder.DefaultLanguage;
            chapter = new Chapter
            {
                SeriesId = series.Id,
                Number = request.Number,
                NumberRaw = NumberRawOf(request.Number),
                Volume = request.Volume,
                Title = title,
                IsOneShot = IsOneShotFor(request.Number, request.Volume, title),
                Language = language
            };
            if (chapters.FirstOrDefault(c => SameIdentity(c, chapter)) is { } taken)
            {
                return this.Conflict(localizer, "error.chapter.numberTaken", new { label = ChapterLabel.For(taken) });
            }

            ChapterFile? file = null;
            if (!string.IsNullOrWhiteSpace(request.RelativePath))
            {
                (file, var failure) = await LinkableFileAsync(series.Id, request.RelativePath, ct);
                if (file is null)
                {
                    return failure!;
                }
            }

            var skipSpecials = await settings.GetAsync(SettingKeys.MonitoringUnmonitorSpecials, ct) == "true";
            chapter.Wanted = !Chapter.IsVolumeEntry(chapter) &&
                             Chapter.WantedUnder(series.MonitorNewItems, chapter.Number, skipSpecials);
            chapter.ChapterFileId = file?.Id;
            db.Chapters.Add(chapter);
            await db.SaveChangesAsync(ct);
            if (file is not null)
            {
                archives.InvalidateSeriesPageSlices(series.Id);
            }
        }

        return Ok(new { id = chapter.Id });
    }

    /// <summary>
    /// Sets one chapter's number, volume and title by hand. Sync leaves them alone from then on and
    /// keeps matching the sources that listed it under its old number through their links.
    /// </summary>
    [Authorize(Policy = Policies.EditMetadata)]
    [HttpPut("{id:int}")]
    public async Task<IActionResult> Edit(
        int id, [FromBody] EditChapterRequest request, [FromServices] ChapterSyncService sync,
        [FromServices] CbzLinkService links, CancellationToken ct)
    {
        var title = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim();
        if (ChapterEditFailure(request.Number, request.Volume, title) is { } invalid)
        {
            return this.Fail(localizer, invalid);
        }

        var seriesId = await db.Chapters.Where(c => c.Id == id).Select(c => (int?)c.SeriesId).FirstOrDefaultAsync(ct);
        if (seriesId is null)
        {
            return NotFound();
        }

        return await RenumberAsync(seriesId.Value, [id], _ => (request.Number, request.Volume, title), sync, links, ct);
    }

    /// <summary>
    /// Shifts several chapters' numbers at once and optionally sets their volume: a source that starts
    /// again at chapter 1 each volume is put right by selecting a volume's chapters and adding the count
    /// before it.
    /// </summary>
    [Authorize(Policy = Policies.EditMetadata)]
    [HttpPut("renumber")]
    public async Task<IActionResult> Renumber(
        [FromBody] RenumberChaptersRequest request, [FromServices] ChapterSyncService sync,
        [FromServices] CbzLinkService links, CancellationToken ct)
    {
        if (request.ChapterIds.Length == 0)
        {
            return this.Fail(localizer, "error.chapter.noChaptersSelected");
        }

        if (request.Shift is null or 0 && !request.SetVolume)
        {
            return this.Fail(localizer, "error.chapter.nothingToChange");
        }

        if (request.SetVolume && request.Volume is < 0)
        {
            return this.Fail(localizer, "error.chapter.volumeInvalid");
        }

        var seriesIds = await db.Chapters.Where(c => request.ChapterIds.Contains(c.Id))
            .Select(c => c.SeriesId).Distinct().ToListAsync(ct);
        if (seriesIds.Count > 1)
        {
            return this.Fail(localizer, "error.chapter.differentSeries");
        }

        if (seriesIds.Count == 0)
        {
            return NotFound();
        }

        return await RenumberAsync(seriesIds[0], request.ChapterIds, c => (
                c.Number is { } n && request.Shift is { } shift ? n + shift : c.Number,
                request.SetVolume ? request.Volume : c.Volume,
                c.Title),
            sync, links, ct);
    }

    private async Task<IActionResult> RenumberAsync(
        int seriesId, IReadOnlyCollection<int> ids, Func<Chapter, (decimal? Number, int? Volume, string? Title)> target,
        ChapterSyncService sync, CbzLinkService links, CancellationToken ct)
    {
        var changedCount = 0;
        using (await SeriesLocks.SeriesAsync(seriesId, ct))
        {
            var chapters = await db.Chapters.Where(c => c.SeriesId == seriesId)
                .Include(c => c.SourceLinks)
                .ToListAsync(ct);
            var wanted = ids.ToHashSet();
            var selected = chapters.Where(c => wanted.Contains(c.Id)).ToList();
            if (selected.Count != wanted.Count)
            {
                return NotFound();
            }

            // Only rows whose number, volume or title actually change become the user's: a shift that
            // passes over an unnumbered row leaves it to sync as before.
            var edited = new List<Chapter>();
            var moved = new List<(int FileId, decimal From, decimal To)>();
            var now = DateTime.UtcNow;
            foreach (var chapter in selected)
            {
                var (number, volume, title) = target(chapter);
                if (number is < 0)
                {
                    return this.Fail(localizer, "error.chapter.numberInvalid");
                }

                if (number is null && volume is null && title is null)
                {
                    return this.Fail(localizer, "error.chapter.oneShotNeedsTitle");
                }

                if (number == chapter.Number && volume == chapter.Volume && title == chapter.Title)
                {
                    continue;
                }

                // An unchanged number keeps the source's own label (and any locked marker in it).
                chapter.NumberRaw = number == chapter.Number ? chapter.NumberRaw : NumberRawOf(number);
                if (chapter.ChapterFileId is { } fileId && chapter.Number is { } old && number is { } renumbered && old != renumbered)
                {
                    moved.Add((fileId, old, renumbered));
                }

                chapter.Number = number;
                chapter.Volume = volume;
                chapter.Title = title;
                chapter.IsOneShot = IsOneShotFor(number, volume, title);
                chapter.EditedAt = now;
                edited.Add(chapter);
            }

            foreach (var chapter in edited)
            {
                // Rows this edit cannot merge with: two the user numbered (this edit or an earlier one),
                // one file each, a listing of the same source each (two chapters of that source), or an
                // unnumbered one-shot or volume entry, which only numbered rows merge into.
                var clash = chapters.FirstOrDefault(other =>
                    !ReferenceEquals(other, chapter) && SameIdentity(other, chapter) &&
                    (other.EditedAt is not null || chapter.Number is null ||
                     (other.ChapterFileId is not null && chapter.ChapterFileId is not null &&
                      other.ChapterFileId != chapter.ChapterFileId) ||
                     other.SourceLinks.Any(l => chapter.SourceLinks.Any(m => m.SourceMappingId == l.SourceMappingId))));
                if (clash is not null)
                {
                    return this.Conflict(localizer, "error.chapter.numberTaken", new { label = ChapterLabel.For(chapter) });
                }
            }

            if (edited.Count == 0)
            {
                return Ok(new { edited = 0 });
            }

            await ChapterMarksService.RenumberAsync(db, moved, ct);

            // The edit and the merge it causes land together or not at all, and the write lock keeps a
            // download from being queued for a row the merge then deletes.
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await db.SaveChangesAsync(ct);
            if (await sync.HealDuplicatesUnderLockAsync(seriesId, [.. edited.Select(c => c.Id)], ct) is { } unmerged)
            {
                await transaction.RollbackAsync(ct);
                return this.Conflict(localizer, "error.chapter.cannotMerge", new { label = unmerged });
            }

            await transaction.CommitAsync(ct);
            changedCount = edited.Count;
            ChapterFoldPreviewService.Invalidate();
        }

        // Files named for the new numbers or volumes can be linked now.
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series?.RootFolder is not null)
        {
            try
            {
                await links.RescanSeriesAsync(series, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Rescan after renumbering chapters of '{Title}' failed", series.Title);
            }
        }

        archives.InvalidateSeriesPageSlices(seriesId);
        return Ok(new { edited = changedCount });
    }

    /// <summary>The catalogue key of what is wrong with a hand-entered chapter, or null.</summary>
    private static string? ChapterEditFailure(decimal? number, int? volume, string? title) =>
        number is < 0 ? "error.chapter.numberInvalid"
        : volume is < 0 ? "error.chapter.volumeInvalid"
        : number is null && volume is null && title is null ? "error.chapter.oneShotNeedsTitle"
        : null;

    /// <summary>
    /// A chapter with no number is a one-shot unless it is a bare volume (no title), which makes it a
    /// volume entry (<see cref="Chapter.IsVolumeEntry"/>). A titled extra inside a volume stays a one-shot.
    /// </summary>
    private static bool IsOneShotFor(decimal? number, int? volume, string? title) =>
        number is null && (volume is null || title is not null);

    private static string? NumberRawOf(decimal? number) =>
        number?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Whether two rows would be one chapter to sync: number and language with volume as a wildcard,
    /// a one-shot's title, or a volume entry's volume.
    /// </summary>
    private static bool SameIdentity(Chapter a, Chapter b)
    {
        if (!SourceLanguages.Same(a.Language, b.Language))
        {
            return false;
        }

        if (a.Number is not null || b.Number is not null)
        {
            return a.Number == b.Number && (a.Volume is null || b.Volume is null || a.Volume == b.Volume);
        }

        if (Chapter.IsVolumeEntry(a) || Chapter.IsVolumeEntry(b))
        {
            return Chapter.IsVolumeEntry(a) && Chapter.IsVolumeEntry(b) && a.Volume == b.Volume;
        }

        return string.Equals(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// "Remove chapters": permanently removes chapter rows, not just their file, for cases like a
    /// broken auto-match that pulled in the wrong show: chapter data is otherwise
    /// additive-only, so bad rows would sit in the library forever. Also moves the
    /// backing CBZ to the recycle bin when this batch drops the last chapter referencing it
    /// (a volume CBZ can back several chapters).
    /// </summary>
    [Authorize(Policy = Policies.DeleteSeries)]
    [HttpDelete]
    public async Task<IActionResult> Delete(
        [FromBody] int[] chapterIds, [FromServices] ChapterFileDeletion deletion,
        [FromServices] ReadingProgressService progress, CancellationToken ct,
        [FromQuery] bool permanent = false)
    {
        if (chapterIds.Length == 0)
        {
            return this.Fail(localizer, "error.chapter.noChaptersSelected");
        }

        var seriesIds = await db.Chapters
            .Where(c => chapterIds.Contains(c.Id))
            .Select(c => c.SeriesId)
            .Distinct()
            .ToListAsync(ct);
        if (seriesIds.Count == 0)
        {
            return Ok(new { deleted = 0 });
        }

        // The root folder below comes from this one series, so a mixed batch would delete series B's
        // file using series A's root path. Same check Link makes, for the same reason.
        if (seriesIds.Count > 1)
        {
            return this.Fail(localizer, "error.chapter.differentSeries");
        }

        var seriesId = seriesIds[0];

        // Rows and files are read and removed under the lock a rescan or import holds, so neither
        // can link a chapter to a file this deletes, or save over a row it removed.
        using var seriesLock = await SeriesLocks.SeriesAsync(seriesId, ct);
        var chapters = await db.Chapters
            .Where(c => chapterIds.Contains(c.Id) && c.SeriesId == seriesId)
            .ToListAsync(ct);
        if (chapters.Count == 0)
        {
            return Ok(new { deleted = 0 });
        }

        var deletingIds = chapters.Select(c => c.Id).ToList();

        // A worker holding one of these would package into the folder after the row is gone.
        if (await SeriesLocks.InFlight(db.DownloadQueue)
                .AnyAsync(q => q.ChapterId != null && deletingIds.Contains(q.ChapterId.Value), ct))
        {
            return this.Conflict(localizer, "error.chapter.activeDownloadDelete");
        }

        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);

        var fileIds = chapters
            .Where(c => c.ChapterFileId != null)
            .Select(c => c.ChapterFileId!.Value)
            .ToHashSet();
        var fileIdList = fileIds.ToList();
        var stillReferenced = (await db.Chapters
                .Where(c => c.ChapterFileId != null && fileIdList.Contains(c.ChapterFileId.Value) &&
                            !deletingIds.Contains(c.Id))
                .Select(c => c.ChapterFileId!.Value)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();
        var batchFiles = await db.ChapterFiles.Where(f => fileIdList.Contains(f.Id)).ToListAsync(ct);

        // A manual link (see Link above) can point a second row, in this series or another, at the
        // same physical file, and nested root folders can name it twice, so ChapterFileId alone
        // can't tell if the file is still claimed elsewhere. A row removed in this batch doesn't count
        // as a claim, or two rows pointing at one file that are both removed would each see the other
        // as still holding it and the file would never be deleted. A row kept because another chapter
        // still uses it does count.
        var resolved = batchFiles.ToDictionary(f => f.Id, f => series?.RootFolder is null
            ? null
            : LibraryPaths.ResolveForDelete(series.RootFolder.Path, f.RelativePath));
        var claimedPaths = await deletion.ClaimedAsync(
            resolved.Values.OfType<string>().ToList(),
            fileIds.Where(id => !stillReferenced.Contains(id)).ToHashSet(),
            ct);

        // Collected here instead of binned in place: the bin entries are saved with the row removal,
        // and only a successful save unlocks touching the filesystem.
        var toBin = new List<(ChapterFile File, string AbsPath, List<Chapter> Chapters)>();
        // Before any row is removed: EF nulls the chapters' file ids as soon as their file is.
        var onFile = chapters.Where(c => c.ChapterFileId != null).ToLookup(c => c.ChapterFileId!.Value);
        foreach (var file in batchFiles)
        {
            if (stillReferenced.Contains(file.Id))
            {
                continue;
            }

            // Never move a bare Combine: a row written before the check in Link, or by any future
            // path that skips it, would move whatever it points at outside the library.
            var absPath = resolved[file.Id];
            if (absPath is null || !claimedPaths.Contains(absPath))
            {
                if (series?.RootFolder is not null && absPath is null)
                {
                    logger.LogWarning("Refusing to delete {File}: resolves outside {Root} or through a linked folder",
                        file.RelativePath, series.RootFolder.Path);
                }

                if (absPath is not null && (System.IO.File.Exists(absPath) || new FileInfo(absPath).LinkTarget is not null))
                {
                    toBin.Add((file, absPath, onFile[file.Id].ToList()));
                }
            }

            archives.Invalidate(file.Id);
            db.ChapterFiles.Remove(file);
        }

        if (!permanent && toBin.Count > 0 &&
            deletion.Bin.Refusal(series!.RootFolder!.Path, toBin.Select(f => f.AbsPath)) is { } refusal)
        {
            return this.BinRefused(localizer, refusal);
        }

        var entries = (permanent ? [] : toBin)
            .Select(f => deletion.Bin.Record(series!, series!.RootFolder!.Path, f.File.RelativePath, f.AbsPath, f.File,
                f.Chapters, RecycleReason.RemoveChapter))
            .ToList();
        var finished = await progress.FinishedAmongAsync(deletingIds, ct);
        db.Chapters.RemoveRange(chapters);
        await db.SaveChangesAsync(ct);
        archives.InvalidateSeriesPageSlices(seriesId);
        await progress.WithdrawMarksAsync(seriesId, finished, CancellationToken.None);

        // Rows are already committed, so a file that will not move stays where it is, an orphan for
        // Health's "unlinked" detection to pick up, and its entry goes. Runs without the request's
        // own cancellation token for that reason.
        var stuck = new List<RecycleBinEntry>();
        foreach (var entry in entries)
        {
            if (!await deletion.Bin.MoveInAsync(entry, CancellationToken.None))
            {
                stuck.Add(entry);
            }
        }

        await deletion.Bin.ForgetAsync(stuck);
        if (permanent)
        {
            foreach (var (_, absPath, _) in toBin)
            {
                deletion.DeleteFromDisk(absPath);
            }
        }

        return Ok(new { deleted = chapters.Count });
    }

    /// <summary>
    /// "Delete file": moves the files behind these chapters to the recycle bin and keeps the chapters, with everyone's
    /// reads, marked removed so nothing downloads them again. A volume file backs several chapters,
    /// so every chapter on it loses it, not only the ones named; the dialog says so before sending.
    /// </summary>
    [Authorize(Policy = Policies.DeleteSeries)]
    [HttpPost("deletefiles")]
    public async Task<IActionResult> DeleteFiles(
        [FromBody] int[] chapterIds, [FromServices] ChapterFileDeletion deletion, CancellationToken ct,
        [FromQuery] bool permanent = false)
    {
        if (chapterIds.Length == 0)
        {
            return this.Fail(localizer, "error.chapter.noChaptersSelected");
        }

        var seriesIds = await db.Chapters
            .Where(c => chapterIds.Contains(c.Id))
            .Select(c => c.SeriesId)
            .Distinct()
            .ToListAsync(ct);
        if (seriesIds.Count == 0)
        {
            return Ok(new ChapterFileDeletion.Result(0, 0, 0, 0));
        }

        if (seriesIds.Count > 1)
        {
            return this.Fail(localizer, "error.chapter.differentSeries");
        }

        var seriesId = seriesIds[0];
        using var seriesLock = await SeriesLocks.SeriesAsync(seriesId, ct);
        var fileIds = await db.Chapters
            .Where(c => chapterIds.Contains(c.Id) && c.SeriesId == seriesId && c.ChapterFileId != null)
            .Select(c => c.ChapterFileId!.Value)
            .Distinct()
            .ToListAsync(ct);
        if (fileIds.Count == 0)
        {
            return Ok(new ChapterFileDeletion.Result(0, 0, 0, 0));
        }

        // Every chapter on these files, not just the named ones: a worker packaging any of them would
        // write into a file this is about to delete.
        if (await SeriesLocks.InFlight(db.DownloadQueue)
                .AnyAsync(q => q.ChapterId != null &&
                               db.Chapters.Any(c => c.Id == q.ChapterId && c.ChapterFileId != null &&
                                                    fileIds.Contains(c.ChapterFileId.Value)), ct))
        {
            return this.Conflict(localizer, "error.chapter.activeDownloadDelete");
        }

        var series = await db.Series.Include(s => s.RootFolder).FirstAsync(s => s.Id == seriesId, ct);
        if (series.RootFolder is null)
        {
            return this.Fail(localizer, "error.series.noRootFolder");
        }

        var files = await db.ChapterFiles.Where(f => fileIds.Contains(f.Id)).ToListAsync(ct);
        if (permanent)
        {
            return Ok(await deletion.DeleteAsync(series, files, ct));
        }

        var paths = files.Select(f => LibraryPaths.ResolveForDelete(series.RootFolder.Path, f.RelativePath)).OfType<string>();
        if (deletion.Bin.Refusal(series.RootFolder.Path, paths) is { } refusal)
        {
            return this.BinRefused(localizer, refusal);
        }

        return Ok(await deletion.DeleteAsync(series, files, ct, RecycleReason.DeleteFile));
    }

    [Authorize(Policy = Policies.DownloadChapters)]
    [HttpPost("{id:int}/search")]
    public async Task<IActionResult> Search(int id, CancellationToken ct)
    {
        // The queue answers null for an archived series too, which would read as "already queued".
        if (await db.Chapters.AnyAsync(c => c.Id == id && c.Series!.ArchivedAt != null, ct))
        {
            return this.Conflict(localizer, "error.series.archived");
        }

        try
        {
            var item = await queue.EnqueueChapterAsync(id, ct, DownloadOrigin.Manual, currentUser.UserId);
            return item is null
                ? this.Conflict(localizer, "error.chapter.alreadyQueued")
                : Ok(new { queueItemId = item.Id });
        }
        catch (EnqueueRefusedException ex)
        {
            return this.Fail(localizer, ex.Key);
        }
        catch (ChapterUnavailableException ex)
        {
            return this.Fail(localizer, ex.Key);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Could not queue chapter {ChapterId}", id);
            return this.Fail(localizer, "error.chapter.enqueueFailed");
        }
    }

    /// <summary>
    /// Queues this chapter pinned to one specific source mapping — the user picked a particular
    /// source's copy, e.g. from the compare view, rather than letting priority order decide.
    /// <see cref="DownloadQueueService.EnqueueChapterAsync"/> carries the pin through to resolution
    /// and, if the chapter is already queued but not yet actively fetching, overrides that row's
    /// pin in place instead of being dropped like a duplicate plain enqueue. A chapter that already has
    /// a file is replaced through the upgrade gate, so the old copy lands in the trash.
    /// </summary>
    [Authorize(Policy = Policies.DownloadChapters)]
    [HttpPost("{id:int}/download-from")]
    public async Task<IActionResult> DownloadFrom(
        int id, [FromBody] DownloadChapterFromRequest request, [FromServices] UpgradeEvaluationService upgrades,
        CancellationToken ct)
    {
        var chapter = await db.Chapters.FindAsync([id], ct);
        if (chapter is null)
        {
            return NotFound();
        }

        if (await db.Series.AnyAsync(s => s.Id == chapter.SeriesId && s.ArchivedAt != null, ct))
        {
            return this.Conflict(localizer, "error.series.archived");
        }

        var mapping = await db.SourceMappings.FindAsync([request.SourceMappingId], ct);
        if (mapping is null)
        {
            return this.Fail(localizer, "error.chapter.mappingNotFound");
        }

        if (mapping.SeriesId != chapter.SeriesId)
        {
            return this.Fail(localizer, "error.chapter.mappingWrongSeries");
        }

        if (!mapping.Enabled)
        {
            return this.Fail(localizer, "error.chapter.mappingDisabled");
        }

        if (!await sourceAvailability.IsEnabledAsync(mapping.SourceName, ct))
        {
            return this.Fail(localizer, "error.sourceMapping.sourceDisabled", new { name = mapping.SourceName });
        }

        try
        {
            var replaceInfo = await ReplaceInfoAsync(id, mapping,
                await upgrades.ForSeriesAsync(chapter.SeriesId, ct), ct);
            var item = await queue.EnqueueChapterAsync(
                id, ct, DownloadOrigin.Manual, currentUser.UserId, request.SourceMappingId, replaceInfo);
            if (item is null)
            {
                return this.Conflict(localizer, "error.chapter.alreadyQueued");
            }

            // Already fetching or downloading from wherever it resolved to, and not redirected.
            return item.PreferredMappingId == request.SourceMappingId
                ? Ok(new { queueItemId = item.Id })
                : this.Conflict(localizer, "error.chapter.alreadyDownloading");
        }
        catch (EnqueueRefusedException ex)
        {
            return this.Fail(localizer, ex.Key);
        }
        catch (ChapterUnavailableException ex)
        {
            return this.Fail(localizer, ex.Key);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Could not queue chapter {ChapterId}", id);
            return this.Fail(localizer, "error.chapter.enqueueFailed");
        }
    }

    /// <summary>
    /// Re-downloads this series' chapters that came from some source other than
    /// <c>SourceName</c> — the follow-up to ranking sources in the comparison view, where the
    /// winner is usually not the one the existing files came from.
    /// <para>
    /// Only files that came from a <i>scrape source</i> are candidates. <c>ChapterFile.SourceName</c>
    /// also carries the sentinel "import" for files the user brought in from disk and
    /// "torrent:{indexer}" for grabbed releases; replacing either because someone expressed a
    /// preference between two scrape sources would be destructive in a way nothing here asked for.
    /// Testing the name against the source registry covers both without hardcoding either.
    /// </para>
    /// <para>
    /// That source is tried first, ahead of the chapter's own order (which quality mode or a web release can
    /// lead with another one), but not pinned: a chapter it turns out not to serve is better fetched from the
    /// next source than not at all. What this does
    /// avoid is queueing chapters the preferred source doesn't list at all, which would re-fetch them
    /// from the very source they already came from.
    /// </para>
    /// <para>
    /// Each chapter goes through the upgrade gate as a forced replacement, so its old copy lands in
    /// the trash and can be reverted from Activity.
    /// </para>
    /// </summary>
    [Authorize(Policy = Policies.DownloadChapters)]
    [HttpPost("redownload")]
    public async Task<IActionResult> Redownload(
        [FromBody] RedownloadRequest request, [FromServices] UpgradeEvaluationService upgrades, CancellationToken ct)
    {
        // Before the source listing below, which is a live request to the site.
        if (await db.Series.AnyAsync(s => s.Id == request.SeriesId && s.ArchivedAt != null, ct))
        {
            return this.Conflict(localizer, "error.series.archived");
        }

        var mapping = await db.SourceMappings
            .FirstOrDefaultAsync(m => m.SeriesId == request.SeriesId && m.SourceName == request.SourceName, ct);
        if (mapping is null || sourceRegistry.Find(request.SourceName) is not { } source)
        {
            return NotFound();
        }

        if (!mapping.Enabled)
        {
            return this.Fail(localizer, "error.chapter.mappingDisabled");
        }

        if (!await sourceAvailability.IsEnabledAsync(source.Name, ct))
        {
            return this.Fail(localizer, "error.sourceMapping.sourceDisabled", new { name = source.Name });
        }

        var candidates = (await db.Chapters
                .Where(c => c.SeriesId == request.SeriesId &&
                            c.ChapterFile != null &&
                            c.ChapterFile.SourceName != request.SourceName)
                .Select(c => new { c.Id, c.Number, From = c.ChapterFile!.SourceName })
                .ToListAsync(ct))
            // Registry lookup can't run in SQL, and the candidate set is one series' chapters.
            .Where(c => sourceRegistry.Find(c.From) is not null)
            .ToList();

        if (candidates.Count == 0)
        {
            return Ok(new { queued = 0, unavailable = 0 });
        }

        // One listing for the whole batch, not one per chapter: it is per series anyway, and this
        // shares the same single-flighted cache the download path resolves against.
        var listed = (await chapterLists.GetAsync(source, mapping.SourceSeriesId, mapping.LanguageFilter, ct))
            .Where(c => c.Number is not null)
            .Select(c => c.Number!.Value)
            .ToHashSet();

        var evaluator = await upgrades.ForSeriesAsync(request.SeriesId, ct);
        var queued = 0;
        var unavailable = 0;
        var queuedItemIds = new List<int>();
        foreach (var chapter in candidates)
        {
            if (chapter.Number is null || !listed.Contains(chapter.Number.Value))
            {
                unavailable++;
                continue;
            }

            try
            {
                var replaceInfo = await ReplaceInfoAsync(chapter.Id, mapping, evaluator, ct);
                if (await queue.EnqueueChapterAsync(chapter.Id, ct, DownloadOrigin.Manual, currentUser.UserId,
                        replaceInfo: replaceInfo, priority: QueuePriorities.For(DownloadOrigin.Manual, candidates.Count > 1),
                        firstMappingId: mapping.Id) is { } item)
                {
                    queued++;
                    queuedItemIds.Add(item.Id);
                }
            }
            catch (InvalidOperationException ex)
            {
                logger.LogWarning(ex, "Could not queue chapter {ChapterId} for re-download", chapter.Id);
            }
        }

        // One summary for the run instead of a "chapter downloaded" message for each file that does
        // not go through the upgrade gate (shared or PDF files).
        var seriesTitle = await db.Series.Where(s => s.Id == request.SeriesId).Select(s => s.Title).FirstOrDefaultAsync(ct);
        await downloadBatches.QueuedAsync(request.SeriesId, seriesTitle ?? string.Empty, queuedItemIds, DownloadOrigin.Manual);

        return Ok(new { queued, unavailable });
    }

    /// <summary>
    /// What a re-download needs to replace the chapter's file through the upgrade gate instead of
    /// overwriting it. Null for a chapter without a file, for one whose file also backs other
    /// chapters (a volume), and for a file the packaged zip cannot stand in for (a PDF): those still
    /// download to their own path.
    /// </summary>
    private async Task<UpgradeInfo?> ReplaceInfoAsync(
        int chapterId, SourceMapping mapping, UpgradeEvaluator? evaluator, CancellationToken ct)
    {
        var row = await db.Chapters.AsNoTracking()
            .Where(c => c.Id == chapterId && c.ChapterFileId != null)
            .Select(c => new
            {
                c.Language,
                File = c.ChapterFile!,
                Shared = db.Chapters.Count(o => o.ChapterFileId == c.ChapterFileId) > 1,
                SourceChapterId = c.SourceLinks.Where(l => l.SourceMappingId == mapping.Id)
                    .Select(l => l.SourceChapterId).FirstOrDefault()
            })
            .FirstOrDefaultAsync(ct);
        if (row is null || row.Shared || !UpgradeTrash.IsReplaceable(row.File.RelativePath))
        {
            return null;
        }

        var tier = sourceRegistry.Find(mapping.SourceName)?.TierOf(row.SourceChapterId) ?? QualityTier.Unknown;
        return new UpgradeInfo
        {
            ChapterFileId = row.File.Id,
            Force = true,
            IgnoreGuards = currentUser.Permissions.Grants(MakiPermission.ManageDownloadQueue),
            ProfileId = evaluator?.Profile.Id ?? 0,
            ProfileVersion = evaluator?.Profile.Version ?? 0,
            Before = UpgradeEvaluator.Snapshot(row.File, evaluator?.Evaluate(row.File, row.Language)?.Score.Score ?? 0),
            Predicted = new QualitySnapshot { Tier = QualitySnapshot.TierName(tier), SourceName = mapping.SourceName }
        };
    }
}
