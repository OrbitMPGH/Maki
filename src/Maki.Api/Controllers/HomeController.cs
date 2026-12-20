namespace Maki.Api.Controllers;

public record HomeReadingItem(
    int SeriesId, string SeriesTitle, string? CoverUrl, int ChapterId, string ChapterLabel, int Page, int PageCount,
    DateTime LastReadAt, int UnreadChapters, string? CoverAccent, string? ContentRating = null);

public record HomeReadingResponse(IReadOnlyList<HomeReadingItem> ContinueReading);

public record HomeRecentSeriesItem(
    int SeriesId, string SeriesTitle, string? CoverUrl, DateTime AddedAt, int NewChapterCount, string? NewestChapterLabel,
    int? ReadChapterId, string? CoverAccent = null);

[ApiController, Route("api/v1/home")]
public class HomeController(MakiDbContext db, ContinueReadingService continueReading, CoverAccentCache accents)
    : ControllerBase {
    private const int RecentFileScan = 1500;
    private const int MinRecentChunk = 10;
    private const int RecentProgressScan = 2000;
    public const int MaxRailItems = 100;
    [HttpGet("reading")]
    public async Task<IActionResult> Reading([FromQuery] int limit = MaxRailItems, CancellationToken ct = default) {
        limit = Math.Clamp(limit, 1, MaxRailItems);
        // One bounded, index-ordered pass over the newest progress rows, grouped in memory. The list
        // is "most recently read first", so the newest RecentProgressScan rows contain every series
        // it could show; see the constant for why this is not a GROUP BY. Watched ticks are not
        // reading, so they neither put a series on the list nor bring back a hidden one.
        var recent = await db.ChapterProgress.AsNoTracking().OwnedByScopeUser(db).Where(p => !p.Watched)
            .OrderByDescending(p => p.UpdatedAt)
            .Take(RecentProgressScan)
            .Select(p => new { p.SeriesId, p.ChapterId, p.Completed, p.UnreadAt, p.PageIndex, p.PageCount, p.UpdatedAt })
            .ToListAsync(ct);
        // On hold, Dropped and hidden-from-home rows in one pass over UserSeriesStates.
        var stateRows = await db.UserSeriesStates.AsNoTracking().OwnedByScopeUser(db)
            .Where(s => s.Status == ReadingStatus.OnHold || s.Status == ReadingStatus.Dropped || s.HiddenFromHomeAt != null)
            .Select(s => new { s.SeriesId, s.Status, s.HiddenFromHomeAt })
            .ToListAsync(ct);
        var shelved = stateRows.Where(s => s.Status == ReadingStatus.OnHold || s.Status == ReadingStatus.Dropped)
            .Select(s => s.SeriesId)
            .ToHashSet();
        if (shelved.Count > 0) recent = recent.Where(p => !shelved.Contains(p.SeriesId)).ToList();
        // A removed series stays off the list until any of its progress rows moves past the
        // removal. The scan is newest-first, so its first row per series is that series' latest.
        var hiddenAt = stateRows.Where(s => s.HiddenFromHomeAt != null).ToDictionary(s => s.SeriesId, s => s.HiddenFromHomeAt!.Value);
        if (hiddenAt.Count > 0) {
            var lastTouched = recent.GroupBy(p => p.SeriesId).ToDictionary(g => g.Key, g => g.First().UpdatedAt);
            recent = recent.Where(p => !hiddenAt.TryGetValue(p.SeriesId, out var at) || lastTouched[p.SeriesId] > at).ToList();
        }
        // Tombstones excluded: a chapter the user just marked unread is the most recently touched
        // incomplete row, and resuming into it would hijack the list. It is still unread, so the
        // next-chapter resolver below offers it in its proper place.
        //
        // A part-read chapter whose file is gone (deleted or removed on purpose) has nothing to
        // resume into, so its series moves on to the next chapter that is actually there.
        var partReadIds = recent.Where(p => !p.Completed && p.UnreadAt == null && p.PageIndex > 0).Select(p => p.ChapterId).Distinct()
            .ToList();
        var onDiskChapters = partReadIds.Count == 0
            ? []
            : await db.Chapters.AsNoTracking().Where(c => partReadIds.Contains(c.Id) && c.ChapterFileId != null)
                .Select(c => new { c.Id, c.Number, c.Volume, c.Title, c.IsOneShot })
                .ToListAsync(ct);
        var onDisk = onDiskChapters.Select(c => c.Id).ToHashSet();
        var resumeLabels = onDiskChapters.ToDictionary(c => c.Id, c => ChapterLabel.For(c.Number, c.Volume, c.Title, c.IsOneShot));
        var resumable = recent.Where(p => !p.Completed && p.UnreadAt == null && p.PageIndex > 0 && onDisk.Contains(p.ChapterId))
            .GroupBy(p => p.ChapterId)
            .ToDictionary(g => g.Key, g => g.First());
        // Each series' newest reading row. Over-fetched: a candidate is dropped below when every
        // downloaded chapter in it is already read, and a user who finishes series outright would
        // otherwise get a short list. Bounded all the same, since each survivor costs a chapter
        // lookup in NextForAsync below.
        var candidates = recent.Where(p => p.Completed || (p.UnreadAt == null && p.PageIndex > 0)).GroupBy(p => p.SeriesId)
            .Select(g => g.First())
            .OrderByDescending(p => p.UpdatedAt)
            .Take(limit * 8)
            .ToList();
        if (candidates.Count == 0) return Ok(new HomeReadingResponse([]));
        var seriesIds = candidates.Select(c => c.SeriesId).ToList();
        var titles = await db.Series.AsNoTracking().Active().Where(s => seriesIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Title, s.CoverPath, s.LastMetadataRefresh, s.ContentRating })
            .ToDictionaryAsync(s => s.Id, ct);
        // Resolved a chunk at a time, in the same newest-first order, so the chapter lists of the
        // later candidates are only read when the list is still short of `limit`.
        var items = new List<HomeReadingItem>();
        foreach (var chunk in candidates.Chunk(Math.Min(candidates.Count, limit + 24))) {
            var next = await continueReading.NextForAsync(chunk.Select(c => c.SeriesId).ToList(), ct);
            foreach (var latest in chunk) {
                if (!titles.TryGetValue(latest.SeriesId, out var series)) continue;
                var upNext = next.GetValueOrDefault(latest.SeriesId);
                int chapterId;
                string label;
                if (!latest.Completed && resumable.ContainsKey(latest.ChapterId)) {
                    chapterId = latest.ChapterId;
                    label = resumeLabels.GetValueOrDefault(chapterId, "Ch.?");
                } else if (upNext is not null) {
                    chapterId = upNext.ChapterId;
                    label = upNext.Label;
                } else continue; // nothing left to read in this series
                var started = resumable.GetValueOrDefault(chapterId);
                items.Add(
        new HomeReadingItem(
                    series.Id, series.Title, SeriesDto.CoverUrlFor(series.Id, series.CoverPath, series.LastMetadataRefresh),
                    chapterId, label, started?.PageIndex ?? 0, started?.PageCount ?? 0, latest.UpdatedAt,
                    upNext?.UnreadChapters ?? 0, accents.AccentFor(series.Id), series.ContentRating));
                if (items.Count == limit) break;
            }
            if (items.Count == limit) break;
        }
        return Ok(new HomeReadingResponse(items));
    }

    [HttpPost("reading/{seriesId:int}/hide")]
    public Task<IActionResult> HideFromReading(int seriesId, CancellationToken ct) =>
        SetHiddenFromHomeAsync(seriesId, DateTime.UtcNow, ct);
    [HttpDelete("reading/{seriesId:int}/hide")]
    public Task<IActionResult> UnhideFromReading(int seriesId, CancellationToken ct) =>
        SetHiddenFromHomeAsync(seriesId, null, ct);
    private async Task<IActionResult> SetHiddenFromHomeAsync(int seriesId, DateTime? at, CancellationToken ct) {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct)) return NotFound();
        try { await WriteHiddenFromHomeAsync(seriesId, at, ct); } catch (DbUpdateException e) when (DbErrors.IsUniqueViolation(e)) {
            // A double click inserts twice for a series with no state row yet; the loser updates
            // the row the winner created.
            db.ChangeTracker.Clear();
            await WriteHiddenFromHomeAsync(seriesId, at, ct);
        }
        return NoContent();
    }

    private async Task WriteHiddenFromHomeAsync(int seriesId, DateTime? at, CancellationToken ct) {
        var state = await db.UserSeriesStates.FirstOrDefaultAsync(s => s.SeriesId == seriesId, ct);
        if (state is null) {
            if (at is null) return;
            state = new UserSeriesState { SeriesId = seriesId };
            db.UserSeriesStates.Add(state);
        }
        state.HiddenFromHomeAt = at;
        state.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    [HttpGet("recently-added")]
    public async Task<IActionResult> RecentlyAdded([FromQuery] int limit = MaxRailItems, CancellationToken ct = default) {
        limit = Math.Clamp(limit, 1, MaxRailItems);
        // Archived series are left out before the take, or a burst of their files would crowd the rail.
        var recentFiles = await db.ChapterFiles.AsNoTracking().Where(ChapterFile.IsNewContent)
            .Where(f => db.Series.Active().Any(s => s.Id == f.SeriesId))
            .OrderByDescending(f => f.DateAdded)
            .Take(RecentFileScan)
            .Select(f => new { f.Id, f.SeriesId, f.DateAdded })
            .ToListAsync(ct);
        var candidates = recentFiles.GroupBy(f => f.SeriesId)
            .Select(
        g => new { SeriesId = g.Key, AddedAt = g.Max(f => f.DateAdded), Batch = NewChapterBatch.Latest(g.Select(f => new NewChapterBatch.File(f.Id, f.DateAdded)))})
            .OrderByDescending(g => g.AddedAt)
            .ToList();
        if (candidates.Count == 0) return Ok(new List<HomeRecentSeriesItem>());
        var seriesIds = candidates.Select(g => g.SeriesId).ToList();
        var titles = await db.Series.AsNoTracking().Where(s => seriesIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Title, s.CoverPath, s.LastMetadataRefresh })
            .ToDictionaryAsync(s => s.Id, ct);
        // Resolved a chunk at a time, like Reading: series with nothing new left to read drop out,
        // so later candidates are only looked at while the rail is still short. The first chunk is
        // the rail itself, since most candidates have something unread; each later one covers twice
        // the cards still missing.
        var items = new List<HomeRecentSeriesItem>();
        var start = 0;
        var chunkSize = limit;
        while (start < candidates.Count && items.Count < limit) {
            var chunk = candidates.GetRange(start, Math.Min(chunkSize, candidates.Count - start));
            start += chunk.Count;
            var next = await continueReading.NextForAsync(chunk.Select(c => c.SeriesId).ToList(), ct);
            var batchFileIds = chunk.SelectMany(c => c.Batch).ToList();
            var batchChapters = await db.Chapters.AsNoTracking()
                .Where(c => c.ChapterFileId != null && batchFileIds.Contains(c.ChapterFileId!.Value))
                .Select(c => new { c.Id, FileId = c.ChapterFileId!.Value, c.Number, c.Volume, c.Title, c.IsOneShot })
                .ToListAsync(ct);
            var chaptersByFile = batchChapters.ToLookup(c => c.FileId, c => new NewChapterBatch.Chapter(c.Id, c.Number, c.Volume));
            var chapterById = batchChapters.ToDictionary(c => c.Id);
            foreach (var candidate in chunk) {
                if (!titles.TryGetValue(candidate.SeriesId, out var series)
                    || !next.TryGetValue(candidate.SeriesId, out var upNext))
                    continue;
                var unread = NewChapterBatch.UnreadChapters(candidate.Batch, id => chaptersByFile[id], upNext.UnreadChapterIds);
                if (unread.Count == 0) continue;
                var newest = chapterById[unread.OrderBy(c => c.Number is null ? 1 : 0).ThenByDescending(c => c.Number).First().Id];
                items.Add(
        new HomeRecentSeriesItem(
                    series.Id, series.Title, SeriesDto.CoverUrlFor(series.Id, series.CoverPath, series.LastMetadataRefresh),
                    candidate.AddedAt, unread.Count,
                    ChapterLabel.For(newest.Number, newest.Volume, newest.Title, newest.IsOneShot), upNext.ChapterId,
                    accents.AccentFor(series.Id)));
                if (items.Count == limit) break;
            }
            chunkSize = Math.Max(2 * (limit - items.Count), MinRecentChunk);
        }
        return Ok(items);
    }

    [HttpGet("from-anime")]
    public async Task<IActionResult> FromAnime(
        [FromServices] AnimeResumeService animeResume, [FromQuery] int limit = AnimeResumeService.RailLimit,
        CancellationToken ct = default) => Ok(await animeResume.RailAsync(ct, Math.Clamp(limit, 1, AnimeResumeService.MaxRailLimit)));
    public record FromAnimeDismissRequest(decimal? CoveredTo);
    [HttpPost("from-anime/{mangaBakaId:int}/dismiss")]
    public async Task<IActionResult> DismissFromAnime(
        int mangaBakaId, [FromBody] FromAnimeDismissRequest request, [FromServices] AnimeResumeService animeResume,
        CancellationToken ct) {
        if (mangaBakaId <= 0 || request.CoveredTo is <= 0) return BadRequest();
        await animeResume.DismissFromRailAsync(mangaBakaId, request.CoveredTo, ct);
        return NoContent();
    }

    [HttpDelete("from-anime/{mangaBakaId:int}/dismiss")]
    public async Task<IActionResult> RestoreFromAnime(int mangaBakaId, [FromServices] AnimeResumeService animeResume, CancellationToken ct) {
        await animeResume.RestoreToRailAsync(mangaBakaId, ct);
        return NoContent();
    }

    internal static readonly TimeSpan SlowSectionBudget = TimeSpan.FromMilliseconds(150);
    [HttpGet("bundle")]
    public async Task<IActionResult> Bundle(
        [FromServices] IServiceScopeFactory scopeFactory, [FromServices] ICurrentUser currentUser,
        [FromServices] IRequestLocale requestLocale, [FromServices] IUserSettings userSettings,
        [FromServices] MangaBakaLocalStore mangaBakaStore, [FromServices] IHostApplicationLifetime hostLifetime,
        CancellationToken ct) {
        var locale = requestLocale.Locale;
        var layoutJson = await userSettings.GetAsync(SettingKeys.UiHomeSections, ct);
        var layout = HomeLayoutSpec.Parse(layoutJson);
        if (!layout.Enabled)
            return Ok(
        new { reading = (object?)null, recentlyAdded = (object?)null, fromAnime = (object?)null, popular = (object?)null, recommended = (object?)null, heatmap = (object?)null, following = (object?)null, followingFeed = (object?)null, shortlistIds = (object?)null});
        var hasLibrary = await db.Series.Active().AnyAsync(ct);
        if (!hasLibrary)
            return Ok(
        new { reading = (object?)null, recentlyAdded = (object?)null, fromAnime = (object?)null, popular = (object?)null, recommended = (object?)null, heatmap = (object?)null, following = (object?)null, followingFeed = (object?)null, shortlistIds = (object?)null});
        var dumpPresentTask = mangaBakaStore.IsAvailableAsync(ct);
        var followingJson = await userSettings.GetAsync(SettingKeys.DiscoverFollowing, ct);
        var sections = layout.Sections ?? [];
        bool On(string key) => sections.FirstOrDefault(s => s.Key == key)?.Enabled ?? false;
        var continueSection = sections.FirstOrDefault(s => s.Key == HomeSections.ContinueReading);
        var continueOn = continueSection?.Enabled ?? false;
        var glanceOn = continueOn && (continueSection?.Options?.TryGetValue(HomeHeroOptions.Glance, out var g) == true
            ? g
            : HomeHeroOptions.ContinueDefaults[HomeHeroOptions.Glance]);
        var dumpPresent = await dumpPresentTask;
        var followingSpec = dumpPresent && On(HomeSections.Following) ? FollowedCreatorsSpec.Parse(followingJson) : null;
        // Cold catalogue/recommendation lanes use ApplicationStopping rather than request cancellation
        // so returning early on the soft deadline leaves them warming the shared caches for the
        // client's immediate follow-up requests to coalesce onto.
        var bgCt = hostLifetime.ApplicationStopping;
        var recentTask = On(HomeSections.RecentlyAdded)
            ? ScopedBundleRunner.RunAsync<HomeController>(scopeFactory, HttpContext, currentUser, locale, (c, _) => c.RecentlyAdded(MaxRailItems, ct), ct)
            : Task.FromResult<object?>(null);
        var fromAnimeTask = On(HomeSections.FromAnime)
            ? ScopedBundleRunner.RunAsync<HomeController>(
                scopeFactory, HttpContext, currentUser, locale,
                (c, s) => c.FromAnime(s.GetRequiredService<AnimeResumeService>(), AnimeResumeService.RailLimit, ct), ct)
            : Task.FromResult<object?>(null);
        var popularTask = dumpPresent && On(HomeSections.Popular)
            ? ScopedBundleRunner.RunAsync<RecommendationController>(scopeFactory, HttpContext, currentUser, locale, (c, _) => c.Discover(false, "popular", bgCt), bgCt)
            : Task.FromResult<object?>(null);
        var recommendedTask = dumpPresent && On(HomeSections.Recommended)
            ? ScopedBundleRunner.RunAsync<RecommendationController>(scopeFactory, HttpContext, currentUser, locale, (c, _) => c.Get(new RecommendationRequest(), bgCt), bgCt)
            : Task.FromResult<object?>(null);
        var followingFeedTask = dumpPresent && followingSpec is { IsEmpty: false }
            ? ScopedBundleRunner.RunAsync<RecommendationController>(
        scopeFactory, HttpContext, currentUser, locale,
        (c, _) => c.DiscoverFeed(new DiscoverFeedRequest(
            Feed: "Popular", Filters: new RecommendationFilters(Credits: followingSpec.Creators), Limit: 20,
            Sort: BrowseSort.Newest, ExcludeInteracted: true, ReleasedWithinMonths: 12), bgCt),
        bgCt)
            : Task.FromResult<object?>(null);
        var reading = continueOn ? ScopedBundleRunner.UnwrapResult(await Reading(MaxRailItems, ct)) : null;
        // The lead card's Last pages, so its pill draws with the card instead of a round trip later.
        var lead = (reading as HomeReadingResponse)?.ContinueReading.FirstOrDefault();
        var leadLastPages = lead is null
            ? null
            : new {
        lead.SeriesId,
        Pages = await ScopedBundleRunner.RunInlineAsync<ReaderController>(HttpContext, (c, s) => c.LastPages(lead.SeriesId, s.GetRequiredService<ReadingTrailService>(), ct: ct))};
        var heatmap = glanceOn
            ? await ScopedBundleRunner.RunInlineAsync<ProgressController>(HttpContext, (c, _) => c.Heatmap(null, 42, ct))
            : null;
        var shortlistIds = dumpPresent && (On(HomeSections.Popular) || On(HomeSections.Recommended) || On(HomeSections.Following) || On(HomeSections.FromAnime))
            ? await ScopedBundleRunner.RunInlineAsync<ShortlistController>(HttpContext, (c, _) => c.Ids(ct))
            : null;
        var recentlyAdded = await ScopedBundleRunner.OrNullAsync(recentTask, HttpContext, "recentlyAdded", ct);
        var fromAnime = await ScopedBundleRunner.OrNullAsync(fromAnimeTask, HttpContext, "fromAnime", ct);
        Task<object?>[] slowTasks = [popularTask, recommendedTask, followingFeedTask];
        var pendingSlow = slowTasks.Where(t => !t.IsCompleted).ToArray();
        if (pendingSlow.Length > 0) {
            var allSlow = Task.WhenAll(pendingSlow);
            await Task.WhenAny(allSlow, Task.Delay(SlowSectionBudget, ct));
            ct.ThrowIfCancellationRequested();
            ScopedBundleRunner.ObserveFaults(allSlow);
        }
        static object? CompletedOrNull(Task<object?> task) {
            if (task.IsCompletedSuccessfully) return task.Result;
            ScopedBundleRunner.ObserveFaults(task);
            return null;
        }
        return Ok(
        new { reading, leadLastPages, recentlyAdded, fromAnime, popular = CompletedOrNull(popularTask), recommended = CompletedOrNull(recommendedTask), heatmap, following = followingSpec, followingFeed = CompletedOrNull(followingFeedTask), shortlistIds});
    }
}
