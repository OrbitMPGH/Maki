using Microsoft.Net.Http.Headers;

namespace Maki.Api.Controllers;

public record SaveProgressRequest(
    int PageIndex, bool? Completed, int? Seconds, bool? Final, DateTime? ClientTime = null, string? OpId = null,
    double? PageOffset = null);

public record SeriesReaderPrefsRequest(ReaderPrefsSpec? Prefs);
public record SeriesReadingProfileRequest(int? ProfileId);
public record SeriesPageWidthRequest(int? Width);
public record SetChaptersStateRequest(int[] ChapterIds, string State);

public record EnhancePagesRequest(
    string? Model, int[]? Pages, int? NextChapterId = null, int[]? NextPages = null, bool WholeChapter = false,
    int[]? NotWanted = null, string? Session = null, int? Window = null, bool? Visible = null, bool? JpegXl = null);

public record ChapterVersionsRequest(int[]? Ids);

[ApiController, Route("api/v1/reader")]
public class ReaderController(
    ILocalizer localizer, MakiDbContext db, ReaderService reader, ReaderThumbnailCache thumbnails,
    ContinueReadingService continueReading, ReadingProfileService profiles, KavitaReadImportService readImport,
    AchievementEvaluationQueue achievementQueue, AppPaths paths, ICurrentUser currentUser, KavitaUserResolver kavitaUser,
    IAppSettings appSettings, WatermarkPages? watermarks = null) : ControllerBase {
    private async Task<UserSeriesState?> StateForAsync(int seriesId, CancellationToken ct) {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct)) return null;
        var state = await db.UserSeriesStates.FirstOrDefaultAsync(s => s.SeriesId == seriesId, ct);
        if (state is null) {
            state = new UserSeriesState { SeriesId = seriesId };
            db.UserSeriesStates.Add(state);
        }
        return state;
    }

    [HttpPut("series/{seriesId:int}/prefs")]
    public async Task<IActionResult> SetSeriesPrefs(int seriesId, [FromBody] SeriesReaderPrefsRequest request, CancellationToken ct) {
        var state = await StateForAsync(seriesId, ct);
        if (state is null) return NotFound();
        state.ReaderPrefsJson = request.Prefs is null ? null : ReaderPrefsSpec.Serialize(request.Prefs.KeepingPick(state.ReaderPrefsJson));
        if (state.ReaderPrefsJson is not null) state.ReadingProfileId = null;
        state.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok(await profiles.ResolveAsync(seriesId, ct));
    }

    [HttpPut("series/{seriesId:int}/profile")]
    public async Task<IActionResult> SetSeriesProfile(int seriesId, [FromBody] SeriesReadingProfileRequest request, CancellationToken ct) {
        var state = await StateForAsync(seriesId, ct);
        if (state is null) return NotFound();
        // Through the profile query filter: another user's profile id resolves to nothing here
        // rather than being pinned to a series it could never be read from.
        if (request.ProfileId is int id && !await db.ReadingProfiles.AnyAsync(p => p.Id == id, ct))
            return this.NotFoundMessage(localizer, "error.reader.profileNotFound");
        state.ReadingProfileId = request.ProfileId;
        state.ReaderPrefsJson = null;
        state.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok(await profiles.ResolveAsync(seriesId, ct));
    }

    [HttpPut("series/{seriesId:int}/page-width")]
    public async Task<IActionResult> SetSeriesPageWidth(int seriesId, [FromBody] SeriesPageWidthRequest request, CancellationToken ct) {
        if (request.Width is < MinPageWidth or > MaxPageWidth)
            return this.Fail(localizer, "error.reader.invalidPageWidth", new { min = MinPageWidth, max = MaxPageWidth });
        var state = await StateForAsync(seriesId, ct);
        if (state is null) return NotFound();
        state.ReaderPageWidth = request.Width;
        state.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    private const int MinPageWidth = 16;
    private const int MaxPageWidth = 20000;
    [HttpGet("chapter/{id:int}")]
    public async Task<IActionResult> Manifest(
        int id, [FromServices] EnhanceAvailability enhanceAvailability, [FromServices] CreditStore creditStore,
        [FromServices] ReadingTimeEstimateService estimates, CancellationToken ct,
        [FromServices] ReaderPageSizes? pageSizes = null) {
        var slice = await reader.SliceAsync(id, ct);
        if (slice is null) return this.NotFoundMessage(localizer, "error.reader.chapterNotReadable");
        // Every page's box is held before its image arrives, so the strip does not reflow as pages
        // decode. Read off the archive while the queries below run.
        var sizesRead = pageSizes?.ForSliceAsync(slice, ct);
        var (previous, next) = await reader.NeighboursAsync(slice.Chapter, ct);
        var saved = await reader.ProgressAsync(id, ct);
        var userState = await db.UserSeriesStates.AsNoTracking().OwnedByScopeUser(db).Where(s => s.SeriesId == slice.Series.Id)
            .Select(s => new { s.ReaderPrefsJson, s.ReadingProfileId, s.ReaderPageWidth })
            .FirstOrDefaultAsync(ct);
        var resolved = await profiles.ResolveForAsync(slice.Series.Type, userState?.ReaderPrefsJson, userState?.ReadingProfileId, ct);
        // How far through the series this chapter sits, for the reader's own read meter. Same pair
        // of numbers the series page draws, so the two can never disagree: downloaded chapters (plus
        // read ones whose file was cleared) as the denominator (not every known chapter — an undownloaded one isn't something you can
        // read next), and ReadCounts for the numerator. Both are counted at manifest time and go
        // stale within the chapter, which is exactly right: they only move when a chapter is
        // finished, and finishing one refetches this.
        var ending = await EndingAsync(slice.Series.Id, next, ct);
        // Whether finishing this chapter finishes the series, so the end screen can ask for the final
        // rating without waiting for the write that sets the flag. Only a completed series can end.
        // Finished is sticky, so a series whose status left Completed would still say so; only a completed one can end here.
        var seriesFinished = slice.Series.Status == SeriesStatus.Completed &&
            await RatingCheckpointService.FinishedAsync(db, currentUser.UserId, slice.Series.Id, ct);
        var finishesSeries = false;
        if (slice.Series.Status == SeriesStatus.Completed && slice.Chapter.Number is { } thisNumber) {
            var highest = await SeriesFinishRule.HighestNumberAsync(db, slice.Series.Id, ct);
            finishesSeries = SeriesFinishRule.Closes(slice.Series.Status, (double)thisNumber, highest);
        }
        // The same median the series page's time to finish uses, so the two never disagree about
        // pace. The total is that page's too: what the series is meant to hold, or what is wanted.
        var pace = await estimates.PaceAsync(slice.Series.Id, ReadingTimeEstimateService.ModeFor(slice.Series.Type, resolved), ct);
        var paceTotal = Math.Max(slice.Series.TotalChapters ?? 0, ending.WantedCount > 0 ? ending.WantedCount : ending.ChapterCount);
        var enhanceServer = await enhanceAvailability.GetAsync(ct);
        var tier = slice.FileTier;
        // Drawn with the first paint, so the toolbar badge and the page markers need no second request.
        var notePages = await db.ChapterNotes.AsNoTracking().Where(n => n.ChapterId == id && n.ParentId == null && n.DeletedAt == null)
            .Select(n => n.PageIndex)
            .ToListAsync(ct);
        // A stored answer rides along, so the first paint is already trimmed and nothing waits for it.
        var pageWidth = userState?.ReaderPageWidth;
        var credits = resolved.Prefs.HideCredits && ReaderCreditsCache.Applies(slice) ? await creditStore.GetAsync(slice, ct) : null;
        var sizes = sizesRead is null ? null : await sizesRead;
        return Ok(
        new { chapterId = slice.Chapter.Id, seriesId = slice.Series.Id, seriesTitle = slice.Series.Title, label = ChapterLabel.For(slice.Chapter), number = slice.Chapter.Number, pageCount = slice.PageCount, seriesChapterCount = ending.ChapterCount, seriesReadCount = ending.ReadCount, seriesWantedCount = ending.WantedCount, finishesSeries, seriesFinished, readingPace = pace is null ? null : new { chapterSeconds = (int)Math.Round(pace.MedianSeconds), style = pace.Style, totalChapters = paceTotal }, resumePage = ReaderService.ResumePageFor(saved, slice.PageCount), resumeOffset = ReaderService.ResumeOffsetFor(saved, slice.PageCount), completed = saved?.Completed ?? false, previousChapterId = previous, nextChapterId = next, nextChapterLabel = ending.NextLabel, nextChapterNumber = ending.NextNumber, seriesCoverUrl = SeriesDto.CoverUrlFor(slice.Series.Id, slice.Series.CoverPath, slice.Series.LastMetadataRefresh), prefs = resolved.Prefs, prefsSource = resolved.Source.ToString(), profileId = resolved.ProfileId, pinnedProfileId = resolved.PinnedProfileId, autoProfileId = resolved.AutoProfileId, pageWidth, pageSizes = sizes, pageVersion = PageVersion(slice.ChapterFileId, slice.ArchiveVersion, slice.ArchiveSize), credits = credits is null ? null : new { headPages = credits.HeadPages, headOffset = credits.HeadOffset, tailPages = credits.TailPages, tailOffset = credits.TailOffset }, tier = QualitySnapshot.TierName(tier), enhanceServer, noteCount = notePages.Count, notedPages = notePages.OfType<int>().Where(p => p < slice.PageCount).Distinct().Order().ToList()});
    }

    [HttpGet("chapter/{id:int}/ending")]
    public async Task<IActionResult> Ending(int id, CancellationToken ct, [FromServices] ReleaseOutlookService? outlooks = null) {
        var row = await db.Chapters.AsNoTracking().Where(c => c.Id == id)
            .Select(c => new { Chapter = c, Completed = c.Series!.Status == SeriesStatus.Completed })
            .FirstOrDefaultAsync(ct);
        var chapter = row?.Chapter;
        if (chapter is null) return this.NotFoundMessage(localizer, "error.reader.chapterNotReadable");
        var (_, next) = await reader.NeighboursAsync(chapter, ct);
        var ending = await EndingAsync(chapter.SeriesId, next, ct);
        var state = await db.UserSeriesStates.Where(s => s.SeriesId == chapter.SeriesId)
            .Select(s => new { s.Rating, s.ProvisionalRating, s.RateHintDismissedAt })
            .FirstOrDefaultAsync(ct);
        return Ok(
        new { nextChapterId = next, nextChapterLabel = ending.NextLabel, nextChapterNumber = ending.NextNumber, seriesChapterCount = ending.ChapterCount, seriesReadCount = ending.ReadCount, seriesWantedCount = ending.WantedCount, completed = (await reader.ProgressAsync(id, ct))?.Completed ?? false, finished = row!.Completed && await RatingCheckpointService.FinishedAsync(db, currentUser.UserId, chapter.SeriesId, ct), rating = state?.Rating, provisionalRating = state?.ProvisionalRating, rateHintDismissed = state?.RateHintDismissedAt != null, leftOutToComplete = next is null && row.Completed ? await SeriesCompletion.AskAsync(
            db, currentUser.UserId, await db.Series.AsNoTracking().FirstAsync(s => s.Id == chapter.SeriesId, ct),
            async () => outlooks is not null && ReleaseOutlookService.ExpectsMore(await outlooks.ForSeriesAsync(chapter.SeriesId, ct)),
            await LibraryListRows.UnmonitorSpecialsAsync(appSettings, ct), ct, chapter) : null});
    }

    private sealed record EndingState(int ChapterCount, int ReadCount, int WantedCount, string? NextLabel, decimal? NextNumber);
    private async Task<EndingState> EndingAsync(int seriesId, int? next, CancellationToken ct) {
        // Out of the chapters on disk, which is what ChapterCount counts: this screen's unread figure is
        // what is left to read here, so a chapter read without a file stays out of it.
        var readCount = await ReadCounts.Read(db).CountAsync(p => p.SeriesId == seriesId &&
            db.Chapters.Any(c => c.Id == p.ChapterId && (c.ChapterFileId != null || c.FileRemovedAt != null)), ct);
        // WantedCount is how long the series actually is, which the downloaded count can't say.
        // Same rule the series page's denominator uses.
        var counts = await db.Chapters.Where(c => c.SeriesId == seriesId).GroupBy(_ => 1)
            .Select(
        g => new { Downloaded = g.Count(c => c.ChapterFileId != null || c.FileRemovedAt != null), Wanted = g.Count(c => c.Wanted || c.ChapterFileId != null || c.FileRemovedAt != null)})
            .FirstOrDefaultAsync(ct);
        // As the series page's Read total: downloaded chapters switched off and not read are left out.
        var unwantedHad = await LibraryListRows.UnwantedHad(db.Chapters.Where(c => c.SeriesId == seriesId), ReadCounts.Read(db)).CountAsync(ct);
        // Named on the end-of-chapter screen, and its number is how that screen tells a straight
        // continuation from a jump over chapters that were never downloaded.
        var nextChapter = next is int nextId
            ? await db.Chapters.AsNoTracking().Where(c => c.Id == nextId)
                .Select(c => new { c.Number, c.Volume, c.Title, c.IsOneShot })
                .FirstOrDefaultAsync(ct)
            : null;
        return new EndingState(
            Math.Max(0, (counts?.Downloaded ?? 0) - unwantedHad), readCount, counts?.Wanted ?? 0,
            nextChapter is null ? null : ChapterLabel.For(nextChapter.Number, nextChapter.Volume, nextChapter.Title, nextChapter.IsOneShot),
            nextChapter?.Number);
    }

    [HttpGet("chapter/{id:int}/page/{page:int}")]
    public async Task<IActionResult> Page(int id, int page, CancellationToken ct) {
        var slice = await reader.PageSliceAsync(id, ct);
        if (slice is null || page < 0 || page >= slice.PageCount) return NotFound();
        var entry = slice.Pages[slice.StartPage + page];
        var jpegXl = JpegXlPages.IsJpegXl(entry);
        var (contentType, representation) = JpegXlPages.Representation(entry, jpegXl && JpegXlPages.Accepts(Request));
        if (jpegXl) Response.Headers.Vary = "Accept";
        var avif = AvifPages.IsAvif(entry) ? AvifPages.SupportOf(Request) : AvifSupport.Full;
        representation += AvifPages.ETagSuffix(avif);
        var absIndex = slice.StartPage + page;
        // Read once, so the version, the ETag and what is served agree if a scan lands mid-request.
        var marks = watermarks?.Current(slice.ChapterFileId, slice.ArchiveSize);
        var version = $"{slice.ChapterFileId}-{slice.ArchiveVersion}{marks?.Suffix}";
        var cleaned = !jpegXl && !ComicFile.IsPdf(slice.ArchivePath) && marks?.Pages.ContainsKey(absIndex) == true;
        var etag = new EntityTagHeaderValue(
            cleaned ? $"\"{slice.ChapterFileId}-{slice.ArchiveVersion}-{absIndex}{marks!.Suffix}\"" : $"\"{slice.ChapterFileId}-{slice.ArchiveVersion}-{absIndex}{representation}\"");
        if (Request.GetTypedHeaders().IfNoneMatch?.Any(t => t.Compare(etag, useStrongComparison: false)) == true)
            return StatusCode(StatusCodes.Status304NotModified);
        if (ComicFile.IsPdf(slice.ArchivePath)) {
            var cached = await ReaderPageCache.GetOrRenderFullPageAsync(paths, slice, slice.StartPage + page, entry, ct);
            if (cached is null) return NotFound();
            SetPageCacheControl(version);
            return PhysicalFile(cached, CbzReader.ContentType(entry), lastModified: null, entityTag: etag, enableRangeProcessing: false);
        }
        var stream = await reader.OpenPageAsync(slice, entry, ct);
        if (stream is null) return NotFound();
        SetPageCacheControl(version);
        if (cleaned) {
            byte[] original;
            await using (stream) original = await PooledStreams.ReadAllBytesAsync(stream, "reader-page", ct);
            if (await watermarks!.CleanAsync(marks!, slice.ChapterFileId, absIndex, original, ct) is { } clean)
                return File(clean.Bytes, clean.ContentType, lastModified: null, entityTag: etag);
            // Not cleaned after all, so this is not the page the ETag names; never let it be kept.
            Response.Headers.CacheControl = "no-store";
            return File(original, CbzReader.ContentType(entry));
        }
        if (jpegXl && contentType != JpegXlPages.MediaType) {
            var transcoded = await JpegXlPages.TranscodeAsync(stream, ct);
            if (transcoded.Stored is { } stored) {
                // The page did not convert, so this is not the WebP the ETag names; never let it be kept.
                Response.Headers.CacheControl = "no-store";
                return File(stored, transcoded.ContentType);
            }
            return File(transcoded.Bytes!, transcoded.ContentType, lastModified: null, entityTag: etag);
        }
        if (avif != AvifSupport.Full) {
            var served = await AvifPages.ServeAsync(stream, avif, ct);
            if (!served.MatchesETag) {
                // The page did not convert, so this is not the page the ETag names; never let it be kept.
                Response.Headers.CacheControl = "no-store";
                return served.Stream is not null ? File(served.Stream, served.ContentType) : File(served.Bytes!, served.ContentType);
            }
            return served.Stream is not null
                ? File(served.Stream, served.ContentType, lastModified: null, entityTag: etag)
                : File(served.Bytes!, served.ContentType, lastModified: null, entityTag: etag);
        }
        return File(stream, contentType, lastModified: null, entityTag: etag);
    }

    private static long SizeOf(string archiveVersion) =>
        long.TryParse(archiveVersion.AsSpan(0, Math.Max(0, archiveVersion.IndexOf('-'))), out var size) ? size : -1;
    private string PageVersion(int chapterFileId, string archiveVersion, long archiveSize) =>
        $"{chapterFileId}-{archiveVersion}{watermarks?.Suffix(chapterFileId, archiveSize)}";
    private void SetPageCacheControl(ReaderService.PageSlice slice) =>
        SetPageCacheControl(PageVersion(slice.ChapterFileId, slice.ArchiveVersion, slice.ArchiveSize));
    private void SetPageCacheControl(string version) =>
        Response.Headers.CacheControl = Request.Query["v"] == version ? "private, max-age=31536000, immutable" : "private, no-cache";
    [HttpPost("chapter/{id:int}/enhance")]
    public async Task<IActionResult> Enhance(
        int id, [FromBody] EnhancePagesRequest request, [FromServices] UpscaleModelStore store, [FromServices] UpscaleQueue queue,
        [FromServices] UpscaleCache cache, CancellationToken ct) {
        var (refusal, model) = await EnhanceAvailability.CheckAsync(appSettings, store, request.Model, ct);
        if (refusal is not null) return this.Conflict(localizer, refusal);
        var slice = await reader.PageSliceAsync(id, ct);
        if (slice is null) return NotFound();
        var cap = request.WholeChapter ? UpscaleQueue.MaxChapterPages : UpscaleQueue.MaxPendingPerUser;
        var pages = (request.Pages ?? []).Distinct().Take(cap).ToList();
        var marks = watermarks?.Suffix(slice.ChapterFileId, slice.ArchiveSize);
        var states = new string[pages.Count];
        var wanted = new List<(int Index, UpscaleRequestItem Item)>();
        for (var i = 0; i < pages.Count; i++) {
            var page = pages[i];
            if (page < 0 || page >= slice.PageCount) {
                states[i] = "skipped";
                continue;
            }
            var key = UpscaleWorkKey.Of(slice, page, model.Value, marks);
            if (cache.TryGet(key) is not null) {
                states[i] = "ready";
                continue;
            }
            switch (queue.RecentOutcome(key)) {
                case UpscaleOutcome.Failed: states[i] = "failed"; continue;
                case UpscaleOutcome.Skipped: states[i] = "skipped"; continue;
            }
            wanted.Add((i, new UpscaleRequestItem(key, new UpscaleTarget(id, page), slice)));
        }
        var items = wanted.Select(w => w.Item).ToList();
        var room = cap - items.Count;
        if (request.NextChapterId is { } nextId && nextId != id && room > 0
            && (request.NextPages is { Length: > 0 } || request.WholeChapter)
            && await reader.PageSliceAsync(nextId, ct) is { } next
            && !await SkipsEnhanceAsync(nextId, ct)) {
            // Two chapters served from one whole archive share keys; the page asked for as this chapter's keeps its waiter.
            var asked = items.Select(item => item.Key).ToHashSet();
            var nextMarks = watermarks?.Suffix(next.ChapterFileId, next.ArchiveSize);
            items.AddRange(
        (request.NextPages ?? []).Concat(request.WholeChapter ? Enumerable.Range(0, next.PageCount) : []).Distinct().Where(page => page >= 0 && page < next.PageCount).Select(page => new UpscaleRequestItem(UpscaleWorkKey.Of(next, page, model.Value, nextMarks), new UpscaleTarget(nextId, page), next)).Where(item => !asked.Contains(item.Key) && cache.TryGet(item.Key) is null && queue.RecentOutcome(item.Key) is null).Take(room));
        }
        var plain = (request.NotWanted ?? []).Where(page => page >= 0 && page < slice.PageCount && !pages.Contains(page))
            .Select(page => UpscaleWorkKey.Of(slice, page, model.Value, marks))
            .ToHashSet();
        int? window = request.WholeChapter && request.Window is { } shown ? wanted.Count(w => w.Index < shown) : null;
        var queued = queue.Replace(
            currentUser.UserId, id, model.Value, items, cap, plain, EnhanceSession(request.Session), window, request.Visible ?? true,
            request.JpegXl);
        for (var i = 0; i < wanted.Count; i++)
            states[wanted[i].Index] = queued[i] == UpscaleJobState.Working ? "working" : "queued";
        return Ok(new { pages = pages.Select((page, i) => new { page, state = states[i] }).ToList() });
    }

    [HttpDelete("enhance")]
    public IActionResult CancelEnhance([FromServices] UpscaleQueue queue, [FromQuery] string? session = null) {
        queue.Cancel(currentUser.UserId, EnhanceSession(session));
        return NoContent();
    }

    private static string? EnhanceSession(string? session) => session is { Length: > 0 and <= 64 } ? session : null;
    private async Task<bool> SkipsEnhanceAsync(int chapterId, CancellationToken ct) {
        var row = await db.Chapters.AsNoTracking().Where(c => c.Id == chapterId)
            .Select(c => new { c.SeriesId, Tier = c.ChapterFile == null ? QualityTier.Unknown : c.ChapterFile.Tier })
            .FirstOrDefaultAsync(ct);
        if (row is null) return true;
        var prefs = (await profiles.ResolveAsync(row.SeriesId, ct)).Prefs;
        return (prefs.EnhanceSkipTiers ?? ReaderPrefsSpec.DefaultEnhanceSkipTiers).Contains(QualitySnapshot.TierName(row.Tier));
    }

    [HttpGet("chapter/{id:int}/page/{page:int}/enhanced"), HttpHead("chapter/{id:int}/page/{page:int}/enhanced")]
    public async Task<IActionResult> EnhancedPage(
        int id, int page, [FromQuery] string? model, [FromQuery] string? jxl, [FromServices] UpscaleModelStore store,
        [FromServices] UpscaleCache cache, [FromServices] ILogger<ReaderController> logger, CancellationToken ct) {
        var (refusal, modelId) = await EnhanceAvailability.CheckAsync(appSettings, store, model, ct);
        if (refusal is not null) return this.Conflict(localizer, refusal);
        var slice = await reader.PageSliceAsync(id, ct);
        if (slice is null || page < 0 || page >= slice.PageCount) return NotFound();
        // The cached file is found by the watermark state read here, and the ETag names the same one.
        var key = UpscaleWorkKey.Of(slice, page, modelId.Value, watermarks?.Suffix(slice.ChapterFileId, slice.ArchiveSize));
        var cached = cache.TryGet(key);
        if (cached is null) return NotFound();
        var convert = UpscaleCache.IsJpegXl(cached) && jxl != "1";
        var representation = UpscaleCache.IsJpegXl(cached) ? convert ? "-webp" : "-jxl" : "";
        var etag = new EntityTagHeaderValue(
            $"\"{key.ChapterFileId}-{key.ArchiveVersion}-{key.AbsIndex}-{key.Model}-{UpscaleCache.Generation}{key.Marks}{representation}\"");
        SetPageCacheControl($"{slice.ChapterFileId}-{slice.ArchiveVersion}{key.Marks}");
        // A pipeline change raises the generation; a URL without the current one must not be kept for a year.
        if (Request.Query["g"] != UpscaleCache.Generation) Response.Headers.CacheControl = "private, no-cache";
        if (Request.GetTypedHeaders().IfNoneMatch?.Any(t => t.Compare(etag, useStrongComparison: false)) == true)
            return StatusCode(StatusCodes.Status304NotModified);
        if (convert) {
            // The hub-down poller only asks whether the page is there; a conversion would be thrown away.
            if (HttpMethods.IsHead(Request.Method)) {
                Response.Headers.ETag = etag.ToString();
                Response.ContentType = "image/webp";
                return Ok();
            }
            NativeByteBuffer raw;
            try { raw = await NativeByteBuffer.ReadFileAsync(cached, ct); } catch (IOException) {
                // Evicted since TryGet: the reader's next request queues it again.
                return NotFound();
            }
            UpscaledImage converted;
            using (raw)
                try {
                    // A conversion peaks at about 7 bytes a pixel (49 MB for a 7.5 MP page), twice what the
                    // gate's pixel budget assumes.
                    var (width, height) = JpegXl.ReadSize(raw.Span);
                    converted = await ImageWorkGate.RunAsync(
                        () => Task.FromResult(ImageCodec.TranscodeUpscaledJpegXl(raw.Span)), 2 * ImageWorkGate.Weigh(width, height), ct);
                } catch (JpegXlException ex) {
                    // Dropped, or the reader would read the 404 as an eviction, ask again, find the same file
                    // cached and loop. Without it the page is made again.
                    logger.LogInformation(ex, "Dropped the unreadable upscaled page {Path}", cached);
                    cache.Discard(cached);
                    return NotFound();
                } catch (NetVips.VipsException ex) {
                    logger.LogInformation(ex, "Converting the upscaled page {Path} to WebP failed", cached);
                    return StatusCode(StatusCodes.Status500InternalServerError);
                }
            PageCache.DropAfterScan(cached);
            return File(converted.Bytes, converted.Extension == "webp" ? "image/webp" : "image/jpeg",
                lastModified: null, entityTag: etag);
        }
        // The browser keeps the page as immutable, so the server rarely reads it again; without this its
        // pages stay in the container's page cache up to the upscale cache cap.
        Response.OnCompleted(() => {
            PageCache.DropAfterScan(cached);
            return Task.CompletedTask;
        });
        return PhysicalFile(cached, UpscaleCache.ContentType(cached), lastModified: null, entityTag: etag, enableRangeProcessing: false);
    }

    [HttpGet("chapter/{id:int}/thumb/{page:int}")]
    public async Task<IActionResult> Thumbnail(int id, int page, CancellationToken ct) {
        var slice = await reader.PageSliceAsync(id, ct);
        if (slice is null || page < 0 || page >= slice.PageCount) return NotFound();
        var webp = MediaCoverController.AcceptsWebp(Request);
        var etag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"t-{slice.ChapterFileId}-{slice.ArchiveVersion}-{slice.StartPage + page}{(webp ? "-w" : "")}\"");
        Response.Headers.Append(Microsoft.Net.Http.Headers.HeaderNames.Vary, Microsoft.Net.Http.Headers.HeaderNames.Accept);
        if (Request.GetTypedHeaders().IfNoneMatch.Any(t => t.Equals(etag))) {
            SetPageCacheControl(slice);
            Response.GetTypedHeaders().ETag = etag;
            return StatusCode(StatusCodes.Status304NotModified);
        }
        var cached = await thumbnails.GetOrRenderAsync(slice, page, ct, webp);
        if (cached is null) return NotFound();
        SetPageCacheControl(slice);
        return PhysicalFile(cached, webp ? "image/webp" : "image/jpeg", lastModified: null, entityTag: etag);
    }

    [HttpGet("chapter/{id:int}/recap")]
    public async Task<IActionResult> Recap(int id, [FromServices] ReaderRecapCache recaps, CancellationToken ct) {
        var slice = await reader.SliceAsync(id, ct);
        if (slice is null) return this.NotFoundMessage(localizer, "error.reader.chapterNotReadable");
        var (previousId, _) = await reader.NeighboursAsync(slice.Chapter, ct);
        var previous = previousId is int before ? await reader.SliceAsync(before, ct) : null;
        var end = previous is null ? null : await recaps.FindAsync(slice, previous, ct);
        return Ok(new { page = end?.Page, offset = end?.Offset });
    }

    [HttpGet("chapter/{id:int}/credits")]
    public async Task<IActionResult> Credits(int id, [FromServices] ReaderCreditsCache credits, [FromServices] CreditStore store, CancellationToken ct) {
        var slice = await reader.SliceAsync(id, ct);
        if (slice is null) return this.NotFoundMessage(localizer, "error.reader.chapterNotReadable");
        var found = CreditPages.None;
        if (ReaderCreditsCache.Applies(slice))
            found = await store.GetAsync(slice, ct) ?? await SearchCreditsAsync(slice, credits, ct);
        return Ok(
        new { headPages = found.HeadPages, headOffset = found.HeadOffset, tailPages = found.TailPages, tailOffset = found.TailOffset, pageVersion = PageVersion(slice.ChapterFileId, slice.ArchiveVersion, slice.ArchiveSize)});
    }

    private async Task<CreditPages> SearchCreditsAsync(ReaderService.ChapterSlice slice, ReaderCreditsCache credits, CancellationToken ct) {
        var (before, after) = await reader.NearbySlicesAsync(slice.Chapter, CreditDetector.References, ReaderCreditsCache.Usable, ct);
        return await credits.FindAsync(slice, [.. before, .. after], ct);
    }

    [HttpPost("chapter/{id:int}/credits/warm")]
    public async Task<IActionResult> WarmCredits(int id, [FromServices] ReaderCreditsCache credits,
        [FromServices] CreditStore store, [FromServices] CreditScanWorker scan, CancellationToken ct) {
        if (!scan.Enabled) return NoContent();
        var slice = await reader.SliceAsync(id, ct);
        if (slice is null || !ReaderCreditsCache.Applies(slice) || !(await profiles.ResolveAsync(slice.Series.Id, ct)).Prefs.HideCredits)
            return NoContent();
        if (await store.GetAsync(slice, ct) is not null) return NoContent();
        var (before, after) = await reader.NearbySlicesAsync(slice.Chapter, CreditDetector.References, ReaderCreditsCache.Usable, ct);
        return credits.Warm(slice, [.. before, .. after]) ? Accepted() : NoContent();
    }

    [HttpPut("chapter/{id:int}/progress")]
    public async Task<IActionResult> SaveProgress(int id, [FromBody] SaveProgressRequest request, CancellationToken ct) {
        var slice = await reader.SliceAsync(id, ct);
        if (slice is null) return NotFound();
        // A completing write from a reader holding a stale manifest is clamped by the service rather than
        // refused, so the completion is not lost; only a plain position past the end is rejected.
        if (request.Completed != true && !ReaderService.IsPageInRange(request.PageIndex, slice.PageCount))
            return this.Fail(localizer, "error.reader.pageOutOfRange");
        if (!ReaderService.IsValidOpId(request.OpId)) return this.Fail(localizer, "error.reader.invalidOpId");
        var finished = await reader.SaveProgressAsync(
            slice, request.PageIndex, request.Completed,
            new ReaderService.TimeReport(request.Seconds ?? 0, request.Final ?? false), ct,
            request.ClientTime, request.OpId, request.PageOffset);
        // After the save, so the evaluation sees the finished chapter. Whatever it unlocks reaches
        // the reader through the inbox push rather than this response.
        if (finished && db.Scope.UserId is var userId and not 0) achievementQueue.Enqueue(userId);
        return Ok(
        new { chapterId = id, pageIndex = ReaderService.ClampPage(request.PageIndex, slice.PageCount), completed = finished || request.Completed == true});
    }

    [HttpPost("chapter/{id:int}/read")]
    public async Task<IActionResult> MarkRead(int id, CancellationToken ct) {
        // The same silent tick as the chapter table's select mode: no event, no reading time.
        if (await reader.MarkReadAsync([id], ct) == 0) return NotFound();
        return Ok(new { chapterId = id, completed = true });
    }

    [HttpPost("chapter/{id:int}/unread")]
    public async Task<IActionResult> MarkUnread(int id, CancellationToken ct) {
        await reader.ClearProgressAsync(id, ct);
        return Ok(new { chapterId = id, completed = false });
    }

    internal const int MaxBulkChapters = 2000;
    [HttpPost("chapters/state")]
    public async Task<IActionResult> SetChaptersState(SetChaptersStateRequest req, CancellationToken ct) {
        var ids = (req.ChapterIds ?? []).Distinct().ToArray();
        if (ids.Length > MaxBulkChapters)
            return this.Fail(localizer, "error.reader.tooManyChapters", new { max = MaxBulkChapters });
        var state = (req.State ?? string.Empty).ToLowerInvariant();
        if (state is not ("read" or "watched" or "unread")) return this.Fail(localizer, "error.reader.invalidState");
        var visible = await db.Chapters.Where(c => ids.Contains(c.Id)).Select(c => c.Id).ToListAsync(ct);
        if (visible.Count == 0) return Ok(new { updated = 0 });
        if (state == "watched") return Ok(new { updated = await reader.MarkWatchedAsync(visible, ct) });
        if (state == "unread") {
            await reader.ClearProgressAsync(visible, ct);
            return Ok(new { updated = visible.Count });
        }
        return Ok(new { updated = await reader.MarkReadAsync(visible, ct) });
    }

    public record SetSeriesStateRequest(string State);
    [HttpPost("series/{seriesId:int}/state")]
    public async Task<IActionResult> SetSeriesState(int seriesId, SetSeriesStateRequest req, CancellationToken ct) {
        var state = (req.State ?? string.Empty).ToLowerInvariant();
        if (state is not ("read" or "unread")) return this.Fail(localizer, "error.reader.invalidState");
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct)) return NotFound();
        var ids = await db.Chapters.Where(c => c.SeriesId == seriesId).Select(c => c.Id).ToListAsync(ct);
        if (state == "unread") {
            await reader.ClearProgressAsync(ids, ct);
            return Ok(new { updated = ids.Count });
        }
        return Ok(new { updated = await reader.MarkReadAsync(ids, ct) });
    }

    internal const int MaxVersionChapters = 500;
    [HttpPost("chapters/versions")]
    public async Task<IActionResult> ChapterVersions(ChapterVersionsRequest req, CancellationToken ct) {
        var ids = (req.Ids ?? []).Distinct().ToArray();
        if (ids.Length > MaxVersionChapters)
            return this.Fail(localizer, "error.reader.tooManyChapters", new { max = MaxVersionChapters });
        var versions = await reader.ArchiveVersionsAsync(ids, ct);
        return Ok(versions.Select(
        v => new { id = v.ChapterId, pageVersion = v.ArchiveVersion is null ? null : PageVersion(v.ChapterFileId, v.ArchiveVersion, SizeOf(v.ArchiveVersion))}));
    }

    [HttpGet("used")]
    public async Task<IActionResult> Used(CancellationToken ct) =>
        Ok(
        new { used = await db.ChapterProgress.AnyAsync(ct), kavita = !string.IsNullOrWhiteSpace(await appSettings.GetAsync(SettingKeys.KavitaUrl, ct)) && !string.IsNullOrWhiteSpace(await appSettings.GetAsync(SettingKeys.KavitaApiKey, ct))});
    [HttpPost("import/kavita")]
    public async Task<IActionResult> StartKavitaImport(CancellationToken ct) {
        if (!await MayUseKavitaImportAsync(ct)) return this.Forbidden(localizer, "error.reader.kavitaImportForbidden");
        return readImport.Start()
            ? Accepted(new { started = true })
            : this.Conflict(localizer, "error.reader.importAlreadyRunning");
    }

    [HttpGet("import/kavita")]
    public async Task<IActionResult> KavitaImportStatus(CancellationToken ct) {
        if (!await MayUseKavitaImportAsync(ct)) return this.Forbidden(localizer, "error.reader.kavitaImportForbidden");
        // The raw text comes from outside Maki and can carry the Kavita URL, so only an admin sees
        // it. It is already logged by the import service.
        var state = readImport.State;
        string? error = state.ErrorKey is { } key
            ? localizer.Get(key)
            : state.RawError is null
                ? null
                : currentUser.Has(MakiPermission.Admin) ? state.RawError : localizer.Get("error.reader.kavitaImportFailed");
        return Ok(new { running = state.Running, finishedAt = state.FinishedAt, result = state.Result, error, });
    }

    private async Task<bool> MayUseKavitaImportAsync(CancellationToken ct) =>
        currentUser.Has(MakiPermission.Admin) || await kavitaUser.ResolveAsync(ct) == currentUser.UserId;
    [HttpGet("chapter/{id:int}/bookmarks")]
    public async Task<IActionResult> Bookmarks(int id, CancellationToken ct) =>
        Ok(
        await db.ReaderBookmarks.Where(b => b.ChapterId == id).OrderBy(b => b.PageIndex).Select(b => new { b.Id, b.ChapterId, b.PageIndex, b.CreatedAt }).ToListAsync(ct));
    [HttpPut("chapter/{id:int}/bookmark/{page:int}")]
    public async Task<IActionResult> ToggleBookmark(int id, int page, CancellationToken ct) {
        var chapter = await db.Chapters.AsNoTracking().Select(c => new { c.Id, c.SeriesId }).FirstOrDefaultAsync(c => c.Id == id, ct);
        if (chapter is null) return NotFound();
        var existing = await db.ReaderBookmarks.FirstOrDefaultAsync(b => b.ChapterId == id && b.PageIndex == page, ct);
        if (existing is not null) {
            db.ReaderBookmarks.Remove(existing);
            await db.SaveChangesAsync(ct);
            return Ok(new { chapterId = id, page, bookmarked = false });
        }
        var slice = await reader.SliceAsync(id, ct);
        if (slice is null) return this.NotFoundMessage(localizer, "error.reader.chapterNotReadable");
        if (!ReaderService.IsPageInRange(page, slice.PageCount)) return this.Fail(localizer, "error.reader.pageOutOfRange");
        db.ReaderBookmarks.Add(new ReaderBookmark { SeriesId = chapter.SeriesId, ChapterId = id, PageIndex = page, CreatedAt = DateTime.UtcNow, });
        await db.SaveChangesAsync(ct);
        return Ok(new { chapterId = id, page, bookmarked = true });
    }

    [HttpGet("series/{seriesId:int}/progress")]
    public async Task<IActionResult> SeriesProgress(int seriesId, CancellationToken ct) {
        var rows = await db.ChapterProgress.Where(p => p.SeriesId == seriesId)
            .Select(p => new { p.ChapterId, p.PageIndex, p.PageCount, p.Completed, p.External, p.Watched, p.UnreadAt, p.UpdatedAt })
            .ToListAsync(ct);
        return Ok(rows);
    }

    [HttpGet("series/{seriesId:int}/continue")]
    public async Task<IActionResult> Continue(int seriesId, CancellationToken ct) {
        // Tombstones excluded: a chapter the user just marked unread is the most recently touched
        // incomplete row, and resuming into it would hijack "Continue reading". It is still unread,
        // so the ordered fallback below picks it up in its proper place.
        var inProgress = await db.ChapterProgress.AsNoTracking()
            .Where(p => p.SeriesId == seriesId && !p.Completed && p.UnreadAt == null && p.PageIndex > 0 &&
                        db.Chapters.Any(c => c.Id == p.ChapterId && c.ChapterFileId != null))
            .OrderByDescending(p => p.UpdatedAt)
            .FirstOrDefaultAsync(ct);
        if (inProgress is not null) return Ok(new ContinuePointDto(inProgress.ChapterId, inProgress.PageIndex));
        var next = await continueReading.NextForAsync(seriesId, ct);
        return next is null
            ? this.NotFoundMessage(localizer, "error.reader.nothingToRead")
            : Ok(new ContinuePointDto(next.ChapterId, 0));
    }

    [HttpGet("series/{seriesId:int}/last-pages")]
    public async Task<IActionResult> LastPages(int seriesId, [FromServices] ReadingTrailService trail, [FromQuery] int count = 9, CancellationToken ct = default) {
        var result = await trail.LastPagesAsync(
            seriesId, count, async (chapterId, token) => (await reader.PageSliceAsync(chapterId, token))?.PageCount,
            (await profiles.ResolveAsync(seriesId, ct)).Prefs, ct);
        return result is null ? NoContent() : Ok(result);
    }

    [HttpGet("series/{seriesId:int}/reading-map")]
    public async Task<IActionResult> ReadingMap(int seriesId, [FromServices] ReadingTrailService trail, CancellationToken ct) {
        var result = await trail.ReadingMapAsync(seriesId, ct);
        return result is null ? NotFound() : Ok(result);
    }
}

public sealed record ContinuePointDto(int ChapterId, int Page);
