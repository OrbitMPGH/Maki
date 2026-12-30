using Maki.Api.Auth;
using Maki.Api.Configuration;
using Maki.Api.Dtos;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Api.Services.Upscaling;
using Maki.Api.Services.Watermarks;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using Maki.Core.Progress;
using Maki.Core.Quality;
using Maki.Core.Reading;
using Maki.Core.Security;
using Maki.Core.Io;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace Maki.Api.Controllers;

/// <summary>
/// <paramref name="Seconds"/> is a delta of active reading time since the client's last report,
/// not a total: the reader knows whether its tab is on screen and its user awake, and the server
/// does not. Absent or zero simply records no time. <paramref name="Final"/> marks the write that
/// ends a sitting (tab hidden, reader closed, chapter changed), which flushes the chapter's banked
/// time instead of waiting for a report that is not coming.
/// <para>
/// <paramref name="ClientTime"/> (UTC) is when the write was made, sent by a write replayed from the
/// offline queue. <paramref name="OpId"/> identifies the write so a replay of one that already landed
/// changes nothing. Both are optional; see <see cref="ReaderService.SaveProgressAsync"/>.
/// </para>
/// <para>
/// <paramref name="PageOffset"/> is how far down the page the continuous strip is (0 to 1), so a tall
/// slice resumes mid-page. Absent means the top of the page.
/// </para>
/// <para>
/// <paramref name="Marks"/> is the manifest's own, naming the chapter starts the page number counts from.
/// Absent (an older client) is taken to mean the present ones.
/// </para>
/// </summary>
public record SaveProgressRequest(
    int PageIndex, bool? Completed, int? Seconds, bool? Final, DateTime? ClientTime = null, string? OpId = null,
    double? PageOffset = null, string? Marks = null);

/// <summary>A null spec clears the series override, falling back to whatever the series resolves to.</summary>
public record SeriesReaderPrefsRequest(ReaderPrefsSpec? Prefs);

/// <summary>A null id un-pins the series, handing it back to type-based auto-selection.</summary>
public record SeriesReadingProfileRequest(int? ProfileId);

public record SeriesPageWidthRequest(int? Width);

/// <summary>
/// Bulk read-state change over a set of chapters. <paramref name="State"/> is one of
/// <c>read</c>, <c>watched</c> or <c>unread</c>.
/// <para>
/// <c>watched</c> ticks chapters off without reading them — see
/// <see cref="ReaderService.MarkWatchedAsync"/> for what that does and does not record.
/// </para>
/// </summary>
public record SetChaptersStateRequest(int[] ChapterIds, string State);

/// <summary>The <c>before</c> of a bulk read-state change, sent back to undo it.</summary>
public record RestoreChaptersStateRequest(ReadMark[] Marks);

/// <summary>
/// Pages of a chapter to upscale on the server, current page first, plus the first pages of the
/// next chapter once the window runs past the last page. <c>WholeChapter</c> lifts the cap to
/// <see cref="UpscaleQueue.MaxChapterPages"/> so the rest of the chapter can queue behind the window,
/// and queues every page of <c>NextChapterId</c> after it.
/// <c>NotWanted</c> names pages of this chapter the reader shows plain (Enhance on Auto), dropped from
/// whatever an earlier request queued. <c>Session</c> names the reader tab, so two tabs on one account
/// keep separate queues. <c>Window</c> is how many leading <c>Pages</c> are the reading window (the rest
/// is the whole chapter's backlog), and <c>Visible</c> false marks a request from a hidden tab, which
/// does not make that tab active; absent means visible. <c>JpegXl</c> is whether the tab's browser decodes
/// JPEG XL: false lets pages nobody else wants be encoded as WebP straight away; absent (an older client)
/// counts as true. See <see cref="ReaderController.Enhance"/>.
/// </summary>
public record EnhancePagesRequest(
    string? Model,
    int[]? Pages,
    int? NextChapterId = null,
    int[]? NextPages = null,
    bool WholeChapter = false,
    int[]? NotWanted = null,
    string? Session = null,
    int? Window = null,
    bool? Visible = null,
    bool? JpegXl = null);

/// <summary>Chapters a device holds offline copies of. See <see cref="ReaderController.ChapterVersions"/>.</summary>
public record ChapterVersionsRequest(int[]? Ids);

/// <summary>
/// Serves pages out of the library's CBZ files and records what has been read.
/// <para>
/// Page and thumbnail requests carry no credential in the URL. An <c>&lt;img&gt;</c> tag cannot send a
/// header, but it is same-origin, so the browser attaches the session cookie itself. These used to
/// append the instance API key as a query parameter — which put a credential into browser history and
/// into the access log of every proxy the image request passed through, for the endpoint that serves
/// the content itself rather than a thumbnail.
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/reader")]
public class ReaderController(
    ILocalizer localizer,
    MakiDbContext db,
    ReaderService reader,
    ReaderThumbnailCache thumbnails,
    ContinueReadingService continueReading,
    ReadingProfileService profiles,
    KavitaReadImportService readImport,
    AchievementEvaluationQueue achievementQueue,
    AppPaths paths,
    ICurrentUser currentUser,
    KavitaUserResolver kavitaUser,
    IAppSettings appSettings,
    WatermarkPages? watermarks = null) : ControllerBase
{
    /// <summary>
    /// Loads (creating on demand) this user's state row for a series, or null when the series is not
    /// theirs to see. The existence check goes through the Series query filter, so a series in a root
    /// folder they hold no grant for is indistinguishable from one that does not exist.
    /// </summary>
    private async Task<UserSeriesState?> StateForAsync(int seriesId, CancellationToken ct)
    {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct))
        {
            return null;
        }

        var state = await db.UserSeriesStates.FirstOrDefaultAsync(s => s.SeriesId == seriesId, ct);
        if (state is null)
        {
            state = new UserSeriesState { SeriesId = seriesId };
            db.UserSeriesStates.Add(state);
        }

        return state;
    }

    /// <summary>
    /// Sets or clears this user's ad-hoc reader override for a series. Setting one un-pins any
    /// reading profile: two live answers would leave the picker naming a profile whose settings are
    /// not the ones on screen.
    /// </summary>
    [HttpPut("series/{seriesId:int}/prefs")]
    public async Task<IActionResult> SetSeriesPrefs(
        int seriesId, [FromBody] SeriesReaderPrefsRequest request, CancellationToken ct)
    {
        var state = await StateForAsync(seriesId, ct);
        if (state is null)
        {
            return NotFound();
        }

        state.ReaderPrefsJson = request.Prefs is null ? null : ReaderPrefsSpec.Serialize(request.Prefs.KeepingPick(state.ReaderPrefsJson));
        if (state.ReaderPrefsJson is not null)
        {
            state.ReadingProfileId = null;
        }

        state.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok(await profiles.ResolveAsync(seriesId, ct));
    }

    /// <summary>
    /// Pins a reading profile to a series, or clears the pin so the series' type picks one again.
    /// <para>
    /// Either way this drops the ad-hoc override, which is what makes the reader's picker a single
    /// control: "Auto" has to mean *nothing series-specific*, and clearing only the pin would leave
    /// a series that still ignored its type because of an override the picker was no longer showing.
    /// Going the other way is not symmetric — <see cref="SetSeriesPrefs"/> with a null spec clears
    /// only the override, falling back to the pin.
    /// </para>
    /// </summary>
    [HttpPut("series/{seriesId:int}/profile")]
    public async Task<IActionResult> SetSeriesProfile(
        int seriesId, [FromBody] SeriesReadingProfileRequest request, CancellationToken ct)
    {
        var state = await StateForAsync(seriesId, ct);
        if (state is null)
        {
            return NotFound();
        }

        // Through the profile query filter: another user's profile id resolves to nothing here
        // rather than being pinned to a series it could never be read from.
        if (request.ProfileId is int id && !await db.ReadingProfiles.AnyAsync(p => p.Id == id, ct))
        {
            return this.NotFoundMessage(localizer, "error.reader.profileNotFound");
        }

        state.ReadingProfileId = request.ProfileId;
        state.ReaderPrefsJson = null;
        state.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok(await profiles.ResolveAsync(seriesId, ct));
    }

    /// <summary>
    /// Sets the page width (source pixels) the reader sizes this series' chapters against, or clears
    /// it with null. Not part of the prefs: it belongs to the series whichever profile it follows.
    /// </summary>
    [HttpPut("series/{seriesId:int}/page-width")]
    public async Task<IActionResult> SetSeriesPageWidth(
        int seriesId, [FromBody] SeriesPageWidthRequest request, CancellationToken ct)
    {
        if (request.Width is < MinPageWidth or > MaxPageWidth)
        {
            return this.Fail(localizer, "error.reader.invalidPageWidth", new { min = MinPageWidth, max = MaxPageWidth });
        }

        var state = await StateForAsync(seriesId, ct);
        if (state is null)
        {
            return NotFound();
        }

        state.ReaderPageWidth = request.Width;
        state.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    private const int MinPageWidth = 16;
    private const int MaxPageWidth = 20000;

    /// <summary>
    /// The 404 for a chapter that cannot be opened. One the caller may see also says which chapter it
    /// is and where to go next; for any other id the answer is the same as for one that does not exist.
    /// </summary>
    private async Task<IActionResult> UnreadableAsync(int id, CancellationToken ct)
    {
        const string key = "error.reader.chapterNotReadable";
        var row = await db.Chapters.AsNoTracking()
            .Where(c => c.Id == id)
            .Select(c => new { Chapter = c, c.Series!.Title, c.Series.CoverPath, c.Series.LastMetadataRefresh })
            .FirstOrDefaultAsync(ct);
        if (row is null)
        {
            return this.NotFoundMessage(localizer, key);
        }

        var (_, next) = await reader.NeighboursAsync(row.Chapter, ct);
        var nextChapter = next is int nextId
            ? await db.Chapters.AsNoTracking().FirstOrDefaultAsync(c => c.Id == nextId, ct)
            : null;
        return NotFound(new
        {
            code = key,
            error = localizer.Get(key, null),
            seriesId = row.Chapter.SeriesId,
            seriesTitle = row.Title,
            seriesCoverUrl = SeriesDto.CoverUrlFor(row.Chapter.SeriesId, row.CoverPath, row.LastMetadataRefresh),
            label = ChapterLabel.For(row.Chapter),
            hasFile = row.Chapter.ChapterFileId != null,
            nextChapterId = nextChapter?.Id,
            nextChapterLabel = nextChapter is null ? null : ChapterLabel.For(nextChapter),
        });
    }

    [HttpGet("chapter/{id:int}")]
    public async Task<IActionResult> Manifest(
        int id,
        [FromServices] EnhanceAvailability enhanceAvailability,
        [FromServices] CreditStore creditStore,
        [FromServices] ReadingTimeEstimateService estimates,
        CancellationToken ct,
        [FromServices] ReaderPageSizes? pageSizes = null)
    {
        var slice = await reader.SliceAsync(id, ct);
        if (slice is null)
        {
            return await UnreadableAsync(id, ct);
        }

        // Every page's box is held before its image arrives, so the strip does not reflow as pages
        // decode. Read off the archive while the queries below run.
        var sizesRead = pageSizes?.ForSliceAsync(slice, ct);
        var (previous, next) = await reader.NeighboursAsync(slice.Chapter, ct);
        var saved = await reader.ProgressAsync(id, ct);
        var userState = await db.UserSeriesStates.AsNoTracking()
            .OwnedByScopeUser(db)
            .Where(s => s.SeriesId == slice.Series.Id)
            .Select(s => new { s.ReaderPrefsJson, s.ReadingProfileId, s.ReaderPageWidth, s.RereadStartedAt })
            .FirstOrDefaultAsync(ct);
        var resolved = await profiles.ResolveForAsync(
            slice.Series.Type, userState?.ReaderPrefsJson, userState?.ReadingProfileId, ct);

        // How far through the series this chapter sits, for the reader's own read meter. Same pair
        // of numbers the series page draws, so the two can never disagree: downloaded chapters (plus
        // read ones whose file was cleared) as the denominator (not every known chapter — an undownloaded one isn't something you can
        // read next), and ReadCounts for the numerator. Both are counted at manifest time and go
        // stale within the chapter, which is exactly right: they only move when a chapter is
        // finished, and finishing one refetches this.
        var ending = await EndingAsync(slice.Chapter, next, ct);

        // Whether finishing this chapter finishes the series, so the end screen can ask for the final
        // rating without waiting for the write that sets the flag. Only a completed series can end.
        // Finished is sticky, so a series whose status left Completed would still say so; only a completed one can end here.
        var seriesFinished = slice.Series.Status == SeriesStatus.Completed &&
            await RatingCheckpointService.FinishedAsync(db, currentUser.UserId, slice.Series.Id, ct);
        var finishesSeries = false;
        if (slice.Series.Status == SeriesStatus.Completed && slice.Chapter.Number is not null)
        {
            finishesSeries = (await SeriesFinishRule.EndAsync(db, slice.Series.Id, ct))
                .ClosedBy(slice.Series.Status, slice.Chapter);
        }

        // The same median the series page's time to finish uses, so the two never disagree about
        // pace. The total is that page's too: what the series is meant to hold, or what is wanted.
        var pace = await estimates.PaceAsync(
            slice.Series.Id, ReadingTimeEstimateService.ModeFor(slice.Series.Type, resolved), ct);
        var paceTotal = Math.Max(slice.Series.TotalChapters ?? 0,
            ending.SeriesLength > 0 ? ending.SeriesLength : ending.ChapterCount);

        var enhanceServer = await enhanceAvailability.GetAsync(ct);
        var tier = slice.FileTier;
        // Drawn with the first paint, so the toolbar badge and the page markers need no second request.
        var notePages = await db.ChapterNotes.AsNoTracking()
            .Where(n => n.ChapterId == id && n.ParentId == null && n.DeletedAt == null)
            .Select(n => n.PageIndex)
            .ToListAsync(ct);
        // A stored answer rides along, so the first paint is already trimmed and nothing waits for it.
        var pageWidth = userState?.ReaderPageWidth;
        var credits = resolved.Prefs.HideCredits && ReaderCreditsCache.Applies(slice)
            ? await creditStore.GetAsync(slice, ct)
            : null;
        var sizes = sizesRead is null ? null : await sizesRead;
        var previousNumber = previous is int previousId
            ? await db.Chapters.AsNoTracking().Where(c => c.Id == previousId).Select(c => c.Number).FirstOrDefaultAsync(ct)
            : null;

        return Ok(new
        {
            chapterId = slice.Chapter.Id,
            seriesId = slice.Series.Id,
            seriesTitle = slice.Series.Title,
            label = ChapterLabel.For(slice.Chapter),
            number = slice.Chapter.Number,
            title = ChapterTitles.Meaningful(slice.Chapter, filePath: slice.ArchivePath),
            pageCount = slice.PageCount,
            seriesChapterCount = ending.ChapterCount,
            seriesReadCount = ending.ReadCount,
            seriesWantedCount = ending.WantedCount,
            finishesSeries,
            seriesFinished,
            readingPace = pace is null
                ? null
                : new { chapterSeconds = (int)Math.Round(pace.MedianSeconds), style = pace.Style, totalChapters = paceTotal },
            resumePage = ReaderService.ResumePageFor(saved, slice.PageCount, userState?.RereadStartedAt),
            resumeOffset = ReaderService.ResumeOffsetFor(saved, slice.PageCount, userState?.RereadStartedAt),
            completed = saved?.Completed ?? false,
            previousChapterId = previous,
            previousChapterNumber = previousNumber,
            nextChapterId = next,
            nextChapterLabel = ending.NextLabel,
            nextChapterNumber = ending.NextNumber,
            passedOverOnDisk = ending.PassedOverOnDisk,
            seriesCoverUrl = SeriesDto.CoverUrlFor(slice.Series.Id, slice.Series.CoverPath, slice.Series.LastMetadataRefresh),
            prefs = resolved.Prefs,
            prefsSource = resolved.Source.ToString(),
            profileId = resolved.ProfileId,
            pinnedProfileId = resolved.PinnedProfileId,
            autoProfileId = resolved.AutoProfileId,
            pageWidth,
            pageSizes = sizes,
            pageVersion = PageVersion(slice.ChapterFileId, slice.ArchiveVersion + slice.MarksTag, slice.ArchiveSize),
            marks = slice.MarksTag,
            credits = credits is null
                ? null
                : new { headPages = credits.HeadPages, headOffset = credits.HeadOffset, tailPages = credits.TailPages, tailOffset = credits.TailOffset },
            tier = QualitySnapshot.TierName(tier),
            enhanceServer,
            noteCount = notePages.Count,
            notedPages = notePages.OfType<int>().Where(p => p < slice.PageCount).Distinct().Order().ToList()
        });
    }

    /// <summary>
    /// What the end screen shows that changes while it is open: the next chapter, the counts, and
    /// where the final rating stands. The manifest is not refetched for it, because a refetch moves
    /// the reader's position and remounts pages.
    /// </summary>
    [HttpGet("chapter/{id:int}/ending")]
    public async Task<IActionResult> Ending(
        int id, CancellationToken ct, [FromServices] ReleaseOutlookService? outlooks = null)
    {
        var row = await db.Chapters.AsNoTracking()
            .Where(c => c.Id == id)
            .Select(c => new { Chapter = c, Completed = c.Series!.Status == SeriesStatus.Completed })
            .FirstOrDefaultAsync(ct);
        var chapter = row?.Chapter;
        if (chapter is null)
        {
            return this.NotFoundMessage(localizer, "error.reader.chapterNotReadable");
        }

        var (_, next) = await reader.NeighboursAsync(chapter, ct);
        var ending = await EndingAsync(chapter, next, ct);
        var state = await db.UserSeriesStates
            .Where(s => s.SeriesId == chapter.SeriesId)
            .Select(s => new { s.Rating, s.ProvisionalRating, s.RateHintDismissedAt })
            .FirstOrDefaultAsync(ct);
        return Ok(new
        {
            nextChapterId = next,
            nextChapterLabel = ending.NextLabel,
            nextChapterNumber = ending.NextNumber,
            passedOverOnDisk = ending.PassedOverOnDisk,
            seriesChapterCount = ending.ChapterCount,
            seriesReadCount = ending.ReadCount,
            seriesWantedCount = ending.WantedCount,
            completed = (await reader.ProgressAsync(id, ct))?.Completed ?? false,
            finished = row!.Completed && await RatingCheckpointService.FinishedAsync(db, currentUser.UserId, chapter.SeriesId, ct),
            rating = state?.Rating,
            provisionalRating = state?.ProvisionalRating,
            rateHintDismissed = state?.RateHintDismissedAt != null,
            leftOutToComplete = next is null && row.Completed
                ? await SeriesCompletion.AskAsync(
                    db, currentUser.UserId, await db.Series.AsNoTracking().FirstAsync(s => s.Id == chapter.SeriesId, ct),
                    async () => outlooks is not null &&
                                ReleaseOutlookService.ExpectsMore(await outlooks.ForSeriesAsync(chapter.SeriesId, ct)),
                    await LibraryListRows.UnmonitorSpecialsAsync(appSettings, ct), ct, chapter)
                : null,
        });
    }

    private sealed record EndingState(
        int ChapterCount, int ReadCount, int WantedCount, int SeriesLength, string? NextLabel, decimal? NextNumber,
        IReadOnlyList<int> PassedOverOnDisk);

    private async Task<EndingState> EndingAsync(Chapter current, int? next, CancellationToken ct)
    {
        var seriesId = current.SeriesId;
        // Out of the chapters on disk, which is what ChapterCount counts: this screen's unread figure is
        // what is left to read here, so a chapter read without a file stays out of it.
        var readCount = await ReadCounts.Read(db).CountAsync(p => p.SeriesId == seriesId &&
            db.Chapters.Any(c => c.Id == p.ChapterId && (c.ChapterFileId != null || c.FileRemovedAt != null)), ct);

        // SeriesLength is how long the series actually is, which the downloaded count can't say: the
        // series page's denominator. WantedCount leaves out the same switched-off chapters ChapterCount
        // does, so the gap between the two is only chapters still to download.
        var counts = await db.Chapters
            .Where(c => c.SeriesId == seriesId)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Downloaded = g.Count(c => c.ChapterFileId != null || c.FileRemovedAt != null),
                Wanted = g.Count(c => c.Wanted || c.ChapterFileId != null || c.FileRemovedAt != null),
            })
            .FirstOrDefaultAsync(ct);
        // As the series page's Read total: downloaded chapters switched off and not read are left out.
        var unwantedHad = await LibraryListRows.UnwantedHad(
            db.Chapters.Where(c => c.SeriesId == seriesId), ReadCounts.Read(db)).CountAsync(ct);

        // Named on the end-of-chapter screen, and its number is how that screen tells a straight
        // continuation from a jump over chapters that were never downloaded.
        var nextChapter = next is int nextId
            ? await db.Chapters.AsNoTracking()
                .Where(c => c.Id == nextId)
                .Select(c => new { c.Number, c.Volume, c.Title, c.IsOneShot })
                .FirstOrDefaultAsync(ct)
            : null;
        // Chapters the reading order leaves out because they are switched off, or because this volume's file
        // held them too, are still here, so the jump over them is not one over missing chapters.
        List<int> passedOver = [];
        if (current.Number is { } from && nextChapter?.Number is { } to && to - from > 1)
        {
            var off = await db.Chapters.AsNoTracking()
                .Where(c => c.SeriesId == seriesId && c.Language == current.Language &&
                            c.ChapterFileId != null && (!c.Wanted || c.ChapterFileId == current.ChapterFileId) &&
                            c.Number != null)
                .Select(c => c.Number!.Value)
                .ToListAsync(ct);
            // x.1 stands for x as its first part; an extra such as x.5 does not.
            passedOver = [.. off.Where(n => n > from && n < to && n - decimal.Floor(n) <= 0.1m)
                .Select(n => (int)decimal.Floor(n)).Distinct().Order()];
        }

        return new EndingState(
            Math.Max(0, (counts?.Downloaded ?? 0) - unwantedHad),
            readCount,
            Math.Max(0, (counts?.Wanted ?? 0) - unwantedHad),
            counts?.Wanted ?? 0,
            nextChapter is null
                ? null
                : ChapterLabel.For(nextChapter.Number, nextChapter.Volume, nextChapter.Title, nextChapter.IsOneShot),
            nextChapter?.Number,
            passedOver);
    }

    [HttpGet("chapter/{id:int}/page/{page:int}")]
    public async Task<IActionResult> Page(int id, int page, CancellationToken ct)
    {
        var slice = await reader.PageSliceAsync(id, ct);
        return slice is null ? NotFound() : await ServePageAsync(slice, page, ct);
    }

    /// <summary>A page by its position in a whole file, for finding where its chapters start.</summary>
    [HttpGet("file/{id:int}/page/{page:int}")]
    [Authorize(Policy = Policies.EditMetadata)]
    public async Task<IActionResult> FilePage(int id, int page, [FromServices] ChapterMarksService files, CancellationToken ct) =>
        await files.WholeFileAsync(id, ct) is { } slice ? await ServePageAsync(slice, page, ct) : NotFound();

    private async Task<IActionResult> ServePageAsync(ReaderService.PageSlice slice, int page, CancellationToken ct)
    {
        if (page < 0 || page >= slice.PageCount)
        {
            return NotFound();
        }

        var entry = slice.Pages[slice.StartPage + page];
        var jpegXl = JpegXlPages.IsJpegXl(entry);
        var (contentType, representation) = JpegXlPages.Representation(entry, jpegXl && JpegXlPages.Accepts(Request));
        if (jpegXl)
        {
            Response.Headers.Vary = "Accept";
        }

        var avif = AvifPages.IsAvif(entry) ? AvifPages.SupportOf(Request) : AvifSupport.Full;
        representation += AvifPages.ETagSuffix(avif);

        var absIndex = slice.StartPage + page;
        // Read once, so the version, the ETag and what is served agree if a scan lands mid-request.
        var marks = watermarks?.Current(slice.ChapterFileId, slice.ArchiveSize);
        var version = $"{slice.ChapterFileId}-{slice.ArchiveVersion}{slice.MarksTag}{marks?.Suffix}";
        var cleaned = !ComicFile.IsPdf(slice.ArchivePath) && marks?.Pages.ContainsKey(absIndex) == true;
        var order = ReaderPageOrder.Tag(slice.Pages);
        var asStored = new EntityTagHeaderValue($"\"{slice.ChapterFileId}-{slice.ArchiveVersion}{order}-{absIndex}{representation}\"");
        var etag = cleaned
            ? new EntityTagHeaderValue($"\"{slice.ChapterFileId}-{slice.ArchiveVersion}{order}-{absIndex}{marks!.Suffix}\"")
            : asStored;
        if (Request.GetTypedHeaders().IfNoneMatch?.Any(t => t.Compare(etag, useStrongComparison: false)) == true)
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        if (ComicFile.IsPdf(slice.ArchivePath))
        {
            var cached = await ReaderPageCache.GetOrRenderFullPageAsync(paths, slice, slice.StartPage + page, entry, ct);
            if (cached is null)
            {
                return NotFound();
            }

            SetPageCacheControl(version);
            return PhysicalFile(cached, CbzReader.ContentType(entry), lastModified: null, entityTag: etag, enableRangeProcessing: false);
        }

        var stream = await reader.OpenPageAsync(slice, entry, ct);
        if (stream is null)
        {
            return NotFound();
        }

        SetPageCacheControl(version);
        if (cleaned)
        {
            byte[] original;
            await using (stream)
            {
                original = await PooledStreams.ReadAllBytesAsync(stream, "reader-page", ct);
            }

            if (await watermarks!.CleanAsync(marks!, slice.ChapterFileId, absIndex, original, ct) is { } clean)
            {
                return File(clean.Bytes, clean.ContentType, lastModified: null, entityTag: etag);
            }

            // Not cleaned after all, so this is not the page the ETag names; never let it be kept.
            Response.Headers.CacheControl = "no-store";
            etag = asStored;
            stream = new MemoryStream(original);
        }

        if (jpegXl && contentType != JpegXlPages.MediaType)
        {
            var transcoded = await JpegXlPages.TranscodeAsync(stream, ct);
            if (transcoded.Stored is { } stored)
            {
                // The page did not convert, so this is not the WebP the ETag names; never let it be kept.
                Response.Headers.CacheControl = "no-store";
                return File(stored, transcoded.ContentType);
            }

            return File(transcoded.Bytes!, transcoded.ContentType, lastModified: null, entityTag: etag);
        }

        if (avif != AvifSupport.Full)
        {
            var served = await AvifPages.ServeAsync(stream, avif, ct);
            if (!served.MatchesETag)
            {
                // The page did not convert, so this is not the page the ETag names; never let it be kept.
                Response.Headers.CacheControl = "no-store";
                return served.Stream is not null
                    ? File(served.Stream, served.ContentType)
                    : File(served.Bytes!, served.ContentType);
            }

            return served.Stream is not null
                ? File(served.Stream, served.ContentType, lastModified: null, entityTag: etag)
                : File(served.Bytes!, served.ContentType, lastModified: null, entityTag: etag);
        }

        return File(stream, contentType, lastModified: null, entityTag: etag);
    }

    private static long SizeOf(string archiveVersion) =>
        long.TryParse(archiveVersion.AsSpan(0, Math.Max(0, archiveVersion.IndexOf('-'))), out var size) ? size : -1;

    /// <summary>
    /// A page URL's version: the file and its version, and while its pages are served with their
    /// watermarks taken out, which scan that is (<see cref="WatermarkPages.Suffix"/>). The archive version
    /// passed in carries the slice's <c>MarksTag</c>, since a marked file's chapters start elsewhere.
    /// </summary>
    private string PageVersion(int chapterFileId, string archiveVersion, long archiveSize) =>
        $"{chapterFileId}-{archiveVersion}{watermarks?.Suffix(chapterFileId, archiveSize)}";

    /// <summary>
    /// Page URLs are the same before and after a re-download, so a year-long immutable response is
    /// only safe when the URL carries the manifest's <c>pageVersion</c> and it still matches the
    /// file on disk. Anything else revalidates against the ETag.
    /// </summary>
    private void SetPageCacheControl(ReaderService.PageSlice slice) =>
        SetPageCacheControl(PageVersion(slice.ChapterFileId, slice.ArchiveVersion + slice.MarksTag, slice.ArchiveSize));

    private void SetPageCacheControl(string version) =>
        Response.Headers.CacheControl = Request.Query["v"] == version
            ? "private, max-age=31536000, immutable"
            : "private, no-cache";

    /// <summary>
    /// Asks for server upscales of a window of pages. Pages already cached answer <c>ready</c>; a page
    /// that just failed or was skipped answers that instead of queueing again. The rest become this
    /// reader's pending work, replacing what they had pending for another chapter or model. Each one
    /// is pushed as <c>pageEnhanced</c> when the worker starts it (<c>working</c>) and when it finishes.
    /// Pages of the next chapter queue after them in whatever room is left under the cap, so the next
    /// chapter opens on pages already upscaled: the ones named, or with <c>WholeChapter</c> all of them.
    /// None are queued when the next chapter's file tier is one the series' settings skip. They are not
    /// answered here; that chapter's own request picks them up.
    /// </summary>
    [HttpPost("chapter/{id:int}/enhance")]
    public async Task<IActionResult> Enhance(
        int id,
        [FromBody] EnhancePagesRequest request,
        [FromServices] UpscaleModelStore store,
        [FromServices] UpscaleQueue queue,
        [FromServices] UpscaleCache cache,
        CancellationToken ct)
    {
        var (refusal, model) = await EnhanceAvailability.CheckAsync(appSettings, store, request.Model, ct);
        if (refusal is not null)
        {
            return this.Conflict(localizer, refusal);
        }

        var slice = await reader.PageSliceAsync(id, ct);
        if (slice is null)
        {
            return NotFound();
        }

        var cap = request.WholeChapter ? UpscaleQueue.MaxChapterPages : UpscaleQueue.MaxPendingPerUser;
        var pages = (request.Pages ?? []).Distinct().Take(cap).ToList();
        var marks = watermarks?.Suffix(slice.ChapterFileId, slice.ArchiveSize);
        var states = new string[pages.Count];
        var wanted = new List<(int Index, UpscaleRequestItem Item)>();
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            if (page < 0 || page >= slice.PageCount)
            {
                states[i] = "skipped";
                continue;
            }

            var key = UpscaleWorkKey.Of(slice, page, model.Value, marks);
            if (cache.TryGet(key) is not null)
            {
                states[i] = "ready";
                continue;
            }

            switch (queue.RecentOutcome(key))
            {
                case UpscaleOutcome.Failed:
                    states[i] = "failed";
                    continue;
                case UpscaleOutcome.Skipped:
                    states[i] = "skipped";
                    continue;
            }

            wanted.Add((i, new UpscaleRequestItem(key, new UpscaleTarget(id, page), slice)));
        }

        var items = wanted.Select(w => w.Item).ToList();
        var room = cap - items.Count;
        if (request.NextChapterId is { } nextId && nextId != id && room > 0
            && (request.NextPages is { Length: > 0 } || request.WholeChapter)
            && await reader.PageSliceAsync(nextId, ct) is { } next
            && !await SkipsEnhanceAsync(nextId, ct))
        {
            // Two chapters served from one whole archive share keys; the page asked for as this chapter's keeps its waiter.
            var asked = items.Select(item => item.Key).ToHashSet();
            var nextMarks = watermarks?.Suffix(next.ChapterFileId, next.ArchiveSize);
            items.AddRange((request.NextPages ?? [])
                .Concat(request.WholeChapter ? Enumerable.Range(0, next.PageCount) : [])
                .Distinct()
                .Where(page => page >= 0 && page < next.PageCount)
                .Select(page => new UpscaleRequestItem(
                    UpscaleWorkKey.Of(next, page, model.Value, nextMarks),
                    new UpscaleTarget(nextId, page), next))
                .Where(item => !asked.Contains(item.Key) && cache.TryGet(item.Key) is null && queue.RecentOutcome(item.Key) is null)
                .Take(room));
        }

        var plain = (request.NotWanted ?? [])
            .Where(page => page >= 0 && page < slice.PageCount && !pages.Contains(page))
            .Select(page => UpscaleWorkKey.Of(slice, page, model.Value, marks))
            .ToHashSet();
        int? window = request.WholeChapter && request.Window is { } shown ? wanted.Count(w => w.Index < shown) : null;
        var queued = queue.Replace(
            currentUser.UserId, id, model.Value, items, cap, plain, EnhanceSession(request.Session), window, request.Visible ?? true,
            request.JpegXl);
        for (var i = 0; i < wanted.Count; i++)
        {
            states[wanted[i].Index] = queued[i] == UpscaleJobState.Working ? "working" : "queued";
        }

        return Ok(new { pages = pages.Select((page, i) => new { page, state = states[i] }).ToList() });
    }

    /// <summary>Drops this reader's pending upscales and stops a running one nobody else waits on. Sent as they leave the reader.</summary>
    [HttpDelete("enhance")]
    public IActionResult CancelEnhance([FromServices] UpscaleQueue queue, [FromQuery] string? session = null)
    {
        queue.Cancel(currentUser.UserId, EnhanceSession(session));
        return NoContent();
    }

    private static string? EnhanceSession(string? session) => session is { Length: > 0 and <= 64 } ? session : null;

    /// <summary>Whether the reader's settings for the chapter's series turn Enhance off for its file tier.</summary>
    private async Task<bool> SkipsEnhanceAsync(int chapterId, CancellationToken ct)
    {
        var row = await db.Chapters.AsNoTracking()
            .Where(c => c.Id == chapterId)
            .Select(c => new { c.SeriesId, Tier = c.ChapterFile == null ? QualityTier.Unknown : c.ChapterFile.Tier })
            .FirstOrDefaultAsync(ct);
        if (row is null)
        {
            return true;
        }

        var prefs = (await profiles.ResolveAsync(row.SeriesId, ct)).Prefs;
        return (prefs.EnhanceSkipTiers ?? ReaderPrefsSpec.DefaultEnhanceSkipTiers).Contains(QualitySnapshot.TierName(row.Tier));
    }

    /// <summary>
    /// A server upscale from the cache. 404 until it is there; this never queues one. A page cached as
    /// JPEG XL is sent as it is only when <paramref name="jxl"/> is "1" (the reader decoded a test
    /// image); otherwise it is converted to WebP on the way out, since Edge and older browsers cannot
    /// decode it. HEAD answers without converting.
    /// </summary>
    [HttpGet("chapter/{id:int}/page/{page:int}/enhanced")]
    [HttpHead("chapter/{id:int}/page/{page:int}/enhanced")]
    public async Task<IActionResult> EnhancedPage(
        int id,
        int page,
        [FromQuery] string? model,
        [FromQuery] string? jxl,
        [FromServices] UpscaleModelStore store,
        [FromServices] UpscaleCache cache,
        [FromServices] ILogger<ReaderController> logger,
        CancellationToken ct)
    {
        var (refusal, modelId) = await EnhanceAvailability.CheckAsync(appSettings, store, model, ct);
        if (refusal is not null)
        {
            return this.Conflict(localizer, refusal);
        }

        var slice = await reader.PageSliceAsync(id, ct);
        if (slice is null || page < 0 || page >= slice.PageCount)
        {
            return NotFound();
        }

        // The cached file is found by the watermark state read here, and the ETag names the same one.
        var key = UpscaleWorkKey.Of(slice, page, modelId.Value, watermarks?.Suffix(slice.ChapterFileId, slice.ArchiveSize));
        var cached = cache.TryGet(key);
        if (cached is null)
        {
            return NotFound();
        }

        reader.EnhancedPageServed(slice);
        var convert = UpscaleCache.IsJpegXl(cached) && jxl != "1";
        var representation = UpscaleCache.IsJpegXl(cached) ? convert ? "-webp" : "-jxl" : "";
        var etag = new EntityTagHeaderValue(
            $"\"{key.ChapterFileId}-{key.ArchiveVersion}-{key.AbsIndex}-{key.Model}-{UpscaleCache.Generation}{key.Marks}{representation}\"");
        SetPageCacheControl($"{slice.ChapterFileId}-{slice.ArchiveVersion}{slice.MarksTag}{key.Marks}");
        // A pipeline change raises the generation; a URL without the current one must not be kept for a year.
        if (Request.Query["g"] != UpscaleCache.Generation)
        {
            Response.Headers.CacheControl = "private, no-cache";
        }
        if (Request.GetTypedHeaders().IfNoneMatch?.Any(t => t.Compare(etag, useStrongComparison: false)) == true)
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        if (convert)
        {
            // The hub-down poller only asks whether the page is there; a conversion would be thrown away.
            if (HttpMethods.IsHead(Request.Method))
            {
                Response.Headers.ETag = etag.ToString();
                Response.ContentType = "image/webp";
                return Ok();
            }

            NativeByteBuffer raw;
            try
            {
                raw = await NativeByteBuffer.ReadFileAsync(cached, ct);
            }
            catch (IOException)
            {
                // Evicted since TryGet: the reader's next request queues it again.
                return NotFound();
            }

            UpscaledImage converted;
            using (raw)
            {
                try
                {
                    // A conversion peaks at about 7 bytes a pixel (49 MB for a 7.5 MP page), twice what the
                    // gate's pixel budget assumes.
                    var (width, height) = JpegXl.ReadSize(raw.Span);
                    converted = await ImageWorkGate.RunAsync(
                        () => Task.FromResult(ImageCodec.TranscodeUpscaledJpegXl(raw.Span)), 2 * ImageWorkGate.Weigh(width, height), ct);
                }
                catch (JpegXlException ex)
                {
                    // Dropped, or the reader would read the 404 as an eviction, ask again, find the same file
                    // cached and loop. Without it the page is made again.
                    logger.LogInformation(ex, "Dropped the unreadable upscaled page {Path}", cached);
                    cache.Discard(cached);
                    return NotFound();
                }
                catch (NetVips.VipsException ex)
                {
                    logger.LogInformation(ex, "Converting the upscaled page {Path} to WebP failed", cached);
                    return StatusCode(StatusCodes.Status500InternalServerError);
                }
            }

            PageCache.DropAfterScan(cached);
            return File(converted.Bytes, converted.Extension == "webp" ? "image/webp" : "image/jpeg",
                lastModified: null, entityTag: etag);
        }

        // The browser keeps the page as immutable, so the server rarely reads it again; without this its
        // pages stay in the container's page cache up to the upscale cache cap.
        Response.OnCompleted(() =>
        {
            PageCache.DropAfterScan(cached);
            return Task.CompletedTask;
        });
        return PhysicalFile(cached, UpscaleCache.ContentType(cached), lastModified: null, entityTag: etag, enableRangeProcessing: false);
    }

    [HttpGet("chapter/{id:int}/thumb/{page:int}")]
    public async Task<IActionResult> Thumbnail(int id, int page, CancellationToken ct)
    {
        var slice = await reader.PageSliceAsync(id, ct);
        if (slice is null || page < 0 || page >= slice.PageCount)
        {
            return NotFound();
        }

        var webp = MediaCoverController.AcceptsWebp(Request);
        var etag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue(
            $"\"t-{slice.ChapterFileId}-{slice.ArchiveVersion}{ReaderPageOrder.Tag(slice.Pages)}-{slice.StartPage + page}{(webp ? "-w" : "")}\"");
        Response.Headers.Append(Microsoft.Net.Http.Headers.HeaderNames.Vary, Microsoft.Net.Http.Headers.HeaderNames.Accept);
        if (Request.GetTypedHeaders().IfNoneMatch.Any(t => t.Equals(etag)))
        {
            SetPageCacheControl(slice);
            Response.GetTypedHeaders().ETag = etag;
            return StatusCode(StatusCodes.Status304NotModified);
        }

        var cached = await thumbnails.GetOrRenderAsync(slice, page, ct, webp);
        if (cached is null)
        {
            return NotFound();
        }

        SetPageCacheControl(slice);
        return PhysicalFile(cached, webp ? "image/webp" : "image/jpeg", lastModified: null, entityTag: etag);
    }

    /// <summary>
    /// Where the chapter's recap of the previous chapter ends, for the reader's "Skip recap". Both
    /// fields are null when there is no previous chapter on disk or no recap was found. The search
    /// decodes about 35 pages the first time, so the reader asks ahead while the previous chapter ends.
    /// </summary>
    [HttpGet("chapter/{id:int}/recap")]
    public async Task<IActionResult> Recap(int id, [FromServices] ReaderRecapCache recaps, CancellationToken ct)
    {
        var slice = await reader.SliceAsync(id, ct);
        if (slice is null)
        {
            return this.NotFoundMessage(localizer, "error.reader.chapterNotReadable");
        }

        var (previousId, _) = await reader.NeighboursAsync(slice.Chapter, ct);
        var previous = previousId is int before ? await reader.SliceAsync(before, ct) : null;
        var end = previous is null ? null : await recaps.FindAsync(slice, previous, ct);
        return Ok(new { page = end?.Page, offset = end?.Offset });
    }

    /// <summary>
    /// The credit, recruitment and notice pages the reader leaves out of the chapter: whole pages at
    /// its start and end, and how far down the first page it shows a banner fused into that page ends.
    /// All zero when nothing repeats at the chapter's edges. The first search decodes the edges of up
    /// to seven chapters, so the reader asks ahead while the previous chapter ends. The manifest's
    /// <c>pageVersion</c> comes back too: the answer belongs to that file, and a replaced file needs its own.
    /// </summary>
    [HttpGet("chapter/{id:int}/credits")]
    public async Task<IActionResult> Credits(int id, [FromServices] ReaderCreditsCache credits,
        [FromServices] CreditStore store, CancellationToken ct)
    {
        var slice = await reader.SliceAsync(id, ct);
        if (slice is null)
        {
            return this.NotFoundMessage(localizer, "error.reader.chapterNotReadable");
        }

        var found = CreditPages.None;
        if (ReaderCreditsCache.Applies(slice))
        {
            found = await store.GetAsync(slice, ct) ?? await SearchCreditsAsync(slice, credits, ct);
        }

        return Ok(new
        {
            headPages = found.HeadPages, headOffset = found.HeadOffset, tailPages = found.TailPages, tailOffset = found.TailOffset,
            pageVersion = PageVersion(slice.ChapterFileId, slice.ArchiveVersion + slice.MarksTag, slice.ArchiveSize),
        });
    }

    private async Task<CreditPages> SearchCreditsAsync(ReaderService.ChapterSlice slice, ReaderCreditsCache credits, CancellationToken ct)
    {
        var (before, after) = await reader.NearbySlicesAsync(
            slice.Chapter, CreditDetector.References, ReaderCreditsCache.Usable, ct);
        return await credits.FindAsync(slice, [.. before, .. after], ct);
    }

    /// <summary>
    /// Starts the credit page search for a chapter the reader is likely to open next (the series
    /// page's and Home's Continue), when the admin turned the background credit scan on, the series'
    /// resolved settings hide credit pages, no answer is stored yet and no other warm-up is running, and
    /// returns at once (202 when one started). The reader's own <see cref="Credits"/> request then finds
    /// the answer ready or joins the run. The settings are resolved here because the client only
    /// learns them from the manifest.
    /// </summary>
    [HttpPost("chapter/{id:int}/credits/warm")]
    public async Task<IActionResult> WarmCredits(int id, [FromServices] ReaderCreditsCache credits,
        [FromServices] CreditStore store, [FromServices] CreditScanWorker scan, CancellationToken ct)
    {
        if (!scan.Enabled)
        {
            return NoContent();
        }

        var slice = await reader.SliceAsync(id, ct);
        if (slice is null || !ReaderCreditsCache.Applies(slice) || !(await profiles.ResolveAsync(slice.Series.Id, ct)).Prefs.HideCredits)
        {
            return NoContent();
        }

        if (await store.GetAsync(slice, ct) is not null)
        {
            return NoContent();
        }

        var (before, after) = await reader.NearbySlicesAsync(
            slice.Chapter, CreditDetector.References, ReaderCreditsCache.Usable, ct);
        return credits.Warm(slice, [.. before, .. after]) ? Accepted() : NoContent();
    }

    [HttpPut("chapter/{id:int}/progress")]
    public async Task<IActionResult> SaveProgress(int id, [FromBody] SaveProgressRequest request,
        CancellationToken ct)
    {
        var slice = await reader.SliceAsync(id, ct);
        if (slice is null)
        {
            return NotFound();
        }

        // Read on other chapter starts than the file has now, so the page, and finishing it, may be another chapter's.
        if (request.Marks is { } marks && marks != slice.MarksTag)
        {
            return this.Fail(localizer, "error.reader.startsMoved");
        }

        // A completing write from a reader holding a stale manifest is clamped by the service rather than
        // refused, so the completion is not lost; only a plain position past the end is rejected.
        if (request.Completed != true && !ReaderService.IsPageInRange(request.PageIndex, slice.PageCount))
        {
            return this.Fail(localizer, "error.reader.pageOutOfRange");
        }

        if (!ReaderService.IsValidOpId(request.OpId))
        {
            return this.Fail(localizer, "error.reader.invalidOpId");
        }

        var finished = await reader.SaveProgressAsync(
            slice, request.PageIndex, request.Completed,
            new ReaderService.TimeReport(request.Seconds ?? 0, request.Final ?? false), ct,
            request.ClientTime, request.OpId, request.PageOffset);

        // After the save, so the evaluation sees the finished chapter. Whatever it unlocks reaches
        // the reader through the inbox push rather than this response.
        if (finished && db.Scope.UserId is var userId and not 0)
        {
            achievementQueue.Enqueue(userId);
        }

        return Ok(new
        {
            chapterId = id,
            pageIndex = ReaderService.ClampPage(request.PageIndex, slice.PageCount),
            completed = finished || request.Completed == true,
        });
    }

    [HttpPost("chapter/{id:int}/read")]
    public async Task<IActionResult> MarkRead(int id, CancellationToken ct)
    {
        // The same silent tick as the chapter table's select mode: no event, no reading time.
        if (await reader.MarkReadAsync([id], ct) == 0)
        {
            return NotFound();
        }

        return Ok(new { chapterId = id, completed = true });
    }

    [HttpPost("chapter/{id:int}/unread")]
    public async Task<IActionResult> MarkUnread(int id, CancellationToken ct)
    {
        await reader.ClearProgressAsync(id, ct);
        return Ok(new { chapterId = id, completed = false });
    }

    /// <summary>Largest set one call will act on. Bounds the <c>read</c> pass, which still opens
    /// the archive of any chapter whose page count was never measured.</summary>
    internal const int MaxBulkChapters = 2000;

    /// <summary>
    /// Bulk read-state change, for the chapter table's select mode and for ticking a whole anime
    /// season off at once.
    /// <para>
    /// The ids are narrowed against <c>db.Chapters</c> first rather than trusted: that query rides
    /// the series-derived global filter, so an id outside the caller's root folders silently drops
    /// out instead of letting a hand-written body reach another user's library.
    /// </para>
    /// </summary>
    [HttpPost("chapters/state")]
    public async Task<IActionResult> SetChaptersState(SetChaptersStateRequest req, CancellationToken ct)
    {
        var ids = (req.ChapterIds ?? []).Distinct().ToArray();
        if (ids.Length > MaxBulkChapters)
        {
            return this.Fail(localizer, "error.reader.tooManyChapters", new { max = MaxBulkChapters });
        }

        var state = (req.State ?? string.Empty).ToLowerInvariant();
        if (state is not ("read" or "watched" or "unread"))
        {
            return this.Fail(localizer, "error.reader.invalidState");
        }

        var visible = await db.Chapters
            .Where(c => ids.Contains(c.Id))
            .Select(c => c.Id)
            .ToListAsync(ct);
        var before = new List<ReadMark>();
        var updated = visible.Count;
        if (visible.Count > 0)
        {
            switch (state)
            {
                case "watched":
                    updated = await reader.MarkWatchedAsync(visible, ct, before);
                    break;
                case "unread":
                    await reader.ClearProgressAsync(visible, ct, before);
                    break;
                default:
                    updated = await reader.MarkReadAsync(visible, ct, before);
                    break;
            }
        }

        return Ok(new { updated, before });
    }

    /// <summary>
    /// Undoes a bulk read-state change with the <c>before</c> it answered with. A chapter outside the
    /// caller's root folders drops out, and one read since keeps what it has now.
    /// </summary>
    [HttpPost("chapters/restore")]
    public async Task<IActionResult> RestoreChaptersState(RestoreChaptersStateRequest req, CancellationToken ct)
    {
        var marks = (req.Marks ?? []).DistinctBy(m => m.ChapterId).ToArray();
        if (marks.Length > MaxBulkChapters)
        {
            return this.Fail(localizer, "error.reader.tooManyChapters", new { max = MaxBulkChapters });
        }

        return Ok(new { restored = await reader.RestoreMarksAsync(marks, ct) });
    }

    public record SetSeriesStateRequest(string State);

    /// <summary>
    /// Marks every chapter of a series read or unread, for the Library's bulk action. Read is the
    /// chapter table's silent tick, so only chapters with a file are marked.
    /// </summary>
    [HttpPost("series/{seriesId:int}/state")]
    public async Task<IActionResult> SetSeriesState(int seriesId, SetSeriesStateRequest req, CancellationToken ct)
    {
        var state = (req.State ?? string.Empty).ToLowerInvariant();
        if (state is not ("read" or "unread"))
        {
            return this.Fail(localizer, "error.reader.invalidState");
        }

        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct))
        {
            return NotFound();
        }

        var ids = await db.Chapters.Where(c => c.SeriesId == seriesId).Select(c => c.Id).ToListAsync(ct);
        if (state == "unread")
        {
            await reader.ClearProgressAsync(ids, ct);
            return Ok(new { updated = ids.Count });
        }

        return Ok(new { updated = await reader.MarkReadAsync(ids, ct) });
    }

    /// <summary>Largest set one <see cref="ChapterVersions"/> call answers.</summary>
    internal const int MaxVersionChapters = 500;

    /// <summary>
    /// The manifest's <c>pageVersion</c> for each requested chapter the caller can still read, so a
    /// device can check the chapters it saved offline in one call. A chapter that does not exist,
    /// has no file record, or is outside the caller's root folders is left out, and the device
    /// drops it. A chapter whose file cannot be read right now (an unmounted root) comes back with
    /// a null <c>pageVersion</c>, so a storage outage never wipes the device's copies.
    /// </summary>
    [HttpPost("chapters/versions")]
    public async Task<IActionResult> ChapterVersions(ChapterVersionsRequest req, CancellationToken ct)
    {
        var ids = (req.Ids ?? []).Distinct().ToArray();
        if (ids.Length > MaxVersionChapters)
        {
            return this.Fail(localizer, "error.reader.tooManyChapters", new { max = MaxVersionChapters });
        }

        var versions = await reader.ArchiveVersionsAsync(ids, ct);
        return Ok(versions.Select(v => new
        {
            id = v.ChapterId,
            pageVersion = v.ArchiveVersion is null ? null : PageVersion(v.ChapterFileId, v.ArchiveVersion + v.MarksTag, SizeOf(v.ArchiveVersion)),
        }));
    }

    /// <summary>
    /// Whether the built-in reader has ever been used, and whether Kavita is connected. The UI ORs
    /// the two to decide whether to show read progress at all: the Kavita check alone used to be
    /// that gate and would hide a reader-only user's progress. Kavita's state is answered here
    /// rather than read off <c>GET settings/kavita</c>, which is admin-only and 403'd every page
    /// load for everyone else.
    /// </summary>
    [HttpGet("used")]
    public async Task<IActionResult> Used(CancellationToken ct) =>
        Ok(new
        {
            used = await db.ChapterProgress.AnyAsync(ct),
            kavita = !string.IsNullOrWhiteSpace(await appSettings.GetAsync(SettingKeys.KavitaUrl, ct)) &&
                     !string.IsNullOrWhiteSpace(await appSettings.GetAsync(SettingKeys.KavitaApiKey, ct))
        });

    /// <summary>
    /// Imports read status from Kavita. Runs in the background — a large library is one Kavita
    /// call per series — so this returns immediately and the UI polls <c>GET import/kavita</c>.
    /// </summary>
    [HttpPost("import/kavita")]
    public async Task<IActionResult> StartKavitaImport(CancellationToken ct)
    {
        if (!await MayUseKavitaImportAsync(ct))
        {
            return this.Forbidden(localizer, "error.reader.kavitaImportForbidden");
        }

        return readImport.Start()
            ? Accepted(new { started = true })
            : this.Conflict(localizer, "error.reader.importAlreadyRunning");
    }

    [HttpGet("import/kavita")]
    public async Task<IActionResult> KavitaImportStatus(CancellationToken ct)
    {
        if (!await MayUseKavitaImportAsync(ct))
        {
            return this.Forbidden(localizer, "error.reader.kavitaImportForbidden");
        }

        // The raw text comes from outside Maki and can carry the Kavita URL, so only an admin sees
        // it. It is already logged by the import service.
        var state = readImport.State;
        string? error = state.ErrorKey is { } key
            ? localizer.Get(key)
            : state.RawError is null
                ? null
                : currentUser.Has(MakiPermission.Admin)
                    ? state.RawError
                    : localizer.Get("error.reader.kavitaImportFailed");
        return Ok(new
        {
            running = state.Running,
            finishedAt = state.FinishedAt,
            result = state.Result,
            error,
        });
    }

    /// <summary>The import writes the Kavita-bound user's progress, so only that user or an admin may run it.</summary>
    private async Task<bool> MayUseKavitaImportAsync(CancellationToken ct) =>
        currentUser.Has(MakiPermission.Admin) || await kavitaUser.ResolveAsync(ct) == currentUser.UserId;

    /// <summary>
    /// A bookmark past the end, left when an upgrade put a shorter copy in place, stands on the last page. The row
    /// keeps its page, since undoing the upgrade brings the longer copy back.
    /// </summary>
    [HttpGet("chapter/{id:int}/bookmarks")]
    public async Task<IActionResult> Bookmarks(int id, CancellationToken ct)
    {
        var bookmarks = await db.ReaderBookmarks
            .Where(b => b.ChapterId == id)
            .OrderBy(b => b.PageIndex)
            .Select(b => new { b.Id, b.ChapterId, b.PageIndex, b.CreatedAt })
            .ToListAsync(ct);
        var last = await LastPageAsync(id, ct);
        return Ok(bookmarks
            .Select(b => b with { PageIndex = Math.Min(b.PageIndex, last) })
            .DistinctBy(b => b.PageIndex));
    }

    /// <summary>The chapter's last page, which in a volume file is not the file's. No limit where the file cannot be read.</summary>
    private async Task<int> LastPageAsync(int chapterId, CancellationToken ct) =>
        await reader.PageSliceAsync(chapterId, ct) is { PageCount: > 0 } slice ? slice.PageCount - 1 : int.MaxValue;

    /// <summary>
    /// Adds or removes a bookmark on a page. Idempotent per (chapter, page), so a double-tap of
    /// the toolbar button toggles rather than stacking duplicates.
    /// </summary>
    [HttpPut("chapter/{id:int}/bookmark/{page:int}")]
    public async Task<IActionResult> ToggleBookmark(int id, int page, CancellationToken ct)
    {
        var chapter = await db.Chapters.AsNoTracking().Select(c => new { c.Id, c.SeriesId }).FirstOrDefaultAsync(c => c.Id == id, ct);
        if (chapter is null)
        {
            return NotFound();
        }

        var last = await LastPageAsync(id, ct);
        var existing = await db.ReaderBookmarks
            .Where(b => b.ChapterId == id && (b.PageIndex == page || (page == last && b.PageIndex > last)))
            .ToListAsync(ct);
        if (existing.Count > 0)
        {
            db.ReaderBookmarks.RemoveRange(existing);
            await db.SaveChangesAsync(ct);
            return Ok(new { chapterId = id, page, bookmarked = false });
        }

        var slice = await reader.SliceAsync(id, ct);
        if (slice is null)
        {
            return this.NotFoundMessage(localizer, "error.reader.chapterNotReadable");
        }

        if (!ReaderService.IsPageInRange(page, slice.PageCount))
        {
            return this.Fail(localizer, "error.reader.pageOutOfRange");
        }

        db.ReaderBookmarks.Add(new ReaderBookmark
        {
            SeriesId = chapter.SeriesId,
            ChapterId = id,
            PageIndex = page,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(ct);
        return Ok(new { chapterId = id, page, bookmarked = true });
    }

    /// <summary>
    /// Per-chapter read state for a series, for the chapter table. These rows are the whole story:
    /// read state is never inferred from <c>ReadingState.MaxChapter</c>, which is forward-only and
    /// therefore reports chapters read that never were.
    /// <para>
    /// <c>External</c> rides along so the table can distinguish a chapter read here from one Kavita
    /// reported, and <c>UnreadAt</c> so a tombstone (explicitly marked unread, kept to stop the
    /// Kavita tick re-marking it) reads as unread rather than as an unfinished chapter.
    /// <c>Watched</c> is completed-but-not-read, and the table labels it as such: it is still read
    /// for the purpose of every count, but it was ticked off rather than opened.
    /// </para>
    /// </summary>
    [HttpGet("series/{seriesId:int}/progress")]
    public async Task<IActionResult> SeriesProgress(int seriesId, CancellationToken ct)
    {
        var rows = await db.ChapterProgress
            .Where(p => p.SeriesId == seriesId)
            .Select(p => new
            {
                p.ChapterId, p.PageIndex, p.PageCount, p.Completed, p.External, p.Watched,
                p.UnreadAt, p.UpdatedAt
            })
            .ToListAsync(ct);
        return Ok(rows);
    }

    /// <summary>
    /// Where to resume: the most recently touched unfinished chapter, else the first
    /// downloaded chapter that has not been read.
    /// </summary>
    [HttpGet("series/{seriesId:int}/continue")]
    public async Task<IActionResult> Continue(int seriesId, CancellationToken ct)
    {
        // Tombstones excluded: a chapter the user just marked unread is the most recently touched
        // incomplete row, and resuming into it would hijack "Continue reading". It is still unread,
        // so the ordered fallback below picks it up in its proper place.
        // While the series is read again, a chapter finished before that and left partway since counts too.
        var pass = await RereadPass.StartAsync(db, seriesId, ct);
        var inProgress = await db.ChapterProgress
            .AsNoTracking()
            .Where(p => p.SeriesId == seriesId && p.UnreadAt == null && p.PageIndex > 0 &&
                        (!p.Completed || (pass != null && p.CompletedAt <= pass && p.UpdatedAt > pass &&
                                          p.PageIndex < p.PageCount - 1)) &&
                        db.Chapters.Any(c => c.Id == p.ChapterId && c.ChapterFileId != null))
            .OrderByDescending(p => p.UpdatedAt)
            .FirstOrDefaultAsync(ct);
        if (inProgress is not null)
        {
            var chapter = await db.Chapters
                .AsNoTracking()
                .Where(c => c.Id == inProgress.ChapterId)
                .Select(c => new { c.Number, c.Volume, c.Title, c.IsOneShot })
                .FirstAsync(ct);
            return Ok(new ContinuePointDto(
                inProgress.ChapterId, inProgress.PageIndex,
                ChapterLabel.For(chapter.Number, chapter.Volume, chapter.Title, chapter.IsOneShot), inProgress.PageCount));
        }

        var next = await continueReading.NextForAsync(seriesId, ct, followPass: true);

        return next is null
            ? this.NotFoundMessage(localizer, "error.reader.nothingToRead")
            : Ok(new ContinuePointDto(next.ChapterId, 0, next.Label));
    }

    /// <summary>
    /// The chapter a typed number names, for the search window: <c>number</c> is "54" or "12.5", <c>volume</c> only
    /// counts in a series that starts over in every volume, and <c>upTo</c> adds the unread chapters up to it.
    /// 204 when the series has no such chapter.
    /// </summary>
    [HttpGet("series/{seriesId:int}/chapter")]
    public async Task<IActionResult> ChapterByNumber(
        int seriesId, [FromQuery] decimal number, [FromQuery] int? volume, [FromQuery] bool upTo, CancellationToken ct) =>
        await continueReading.ByNumberAsync(seriesId, number, volume, upTo, ct) is { } chapter ? Ok(chapter) : NoContent();

    /// <summary>
    /// The last pages read in a series, newest first, for the series page's and Home's Last pages
    /// strip. 204 when nothing in it has been read or none of it is on disk any more. Reads no pages:
    /// the strip fetches each one from <c>chapter/{id}/thumb/{page}</c>, or, for a series read as a
    /// strip, the full slices from <c>chapter/{id}/page/{page}</c>.
    /// </summary>
    [HttpGet("series/{seriesId:int}/last-pages")]
    public async Task<IActionResult> LastPages(
        int seriesId, [FromServices] ReadingTrailService trail, [FromQuery] int count = 9, CancellationToken ct = default)
    {
        var result = await trail.LastPagesAsync(
            seriesId,
            count,
            async (chapterId, token) => (await reader.PageSliceAsync(chapterId, token))?.PageCount,
            (await profiles.ResolveAsync(seriesId, ct)).Prefs,
            ct);
        return result is null ? NoContent() : Ok(result);
    }

    /// <summary>The chapters you can read in a series, read or on disk, for Home's reading map.</summary>
    [HttpGet("series/{seriesId:int}/reading-map")]
    public async Task<IActionResult> ReadingMap(int seriesId, [FromServices] ReadingTrailService trail, CancellationToken ct)
    {
        var result = await trail.ReadingMapAsync(seriesId, ct);
        return result is null ? NotFound() : Ok(result);
    }
}

/// <param name="PageCount">0 for a chapter that hasn't been opened.</param>
public sealed record ContinuePointDto(int ChapterId, int Page, string? Label = null, int PageCount = 0);
