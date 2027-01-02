using Maki.Api.Dtos;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Reading;
using Maki.Core.Security;
using Maki.Data;
using Maki.Sources.Custom;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Controllers;

/// <summary>
/// Aggregates the Details-tab queries of the series page into one response, along with lightweight
/// chapter summary counters so opening a series does not need to transfer its full chapter list.
/// </summary>
[ApiController]
[Route("api/v1/series")]
public class SeriesPageController(
    IServiceScopeFactory scopeFactory,
    ICurrentUser currentUser,
    IRequestLocale requestLocale) : ControllerBase
{
    public sealed record NextChapterInfoDto(
        int Id,
        decimal? Number,
        string? NumberRaw,
        int? Volume,
        string? Title,
        bool IsOneShot,
        string? FileVolume);

    public sealed record ChapterSummaryDto(
        int MissingWanted,
        int TotalMissingWanted,
        int WantedCount,
        int OffNumberingCount,
        decimal? LastChapterNumber,
        decimal? HighestReadChapter,
        int FileMissingCount,
        IReadOnlyList<int> DelistedWithFileIds,
        NextChapterInfoDto? NextChapter);

    [HttpGet("{id:int}/page")]
    public async Task<IActionResult> GetPage(
        int id,
        [FromServices] MakiDbContext db,
        [FromServices] IMemoryCache cache,
        CancellationToken ct)
    {
        var locale = requestLocale.Locale;
        var sp = HttpContext.RequestServices;
        var seriesCtrl = ScopedBundleRunner.CreateInline<SeriesController>(HttpContext);
        var outlookService = sp.GetService<ReleaseOutlookService>();

        // Memoize ForKnownSeriesWithReleasesAsync so a Completed series checking CompleteHintLeftOut
        // or Ending shares the exact ReleaseOutlookDto with the page bundle's outlook field.
        ReleaseOutlookDto? cachedOutlook = null;
        var outlookLoaded = false;
        async Task<ReleaseOutlookDto?> GetOutlookAsync(Series knownSeries)
        {
            if (!outlookLoaded)
            {
                outlookLoaded = true;
                cachedOutlook = outlookService is not null
                    ? await outlookService.ForKnownSeriesWithReleasesAsync(knownSeries, ct)
                    : null;
            }

            return cachedOutlook;
        }

        var (entity, series, readerPrefs, rereadStartedAt) = await seriesCtrl.GetWithEntityAsync(
            id,
            sp.GetRequiredService<ReadFileCleanupService>(),
            ct,
            outlookService,
            GetOutlookAsync);
        if (entity is null || series is null || readerPrefs is null)
        {
            return NotFound();
        }

        var canManageSources = currentUser.Has(MakiPermission.ManageSources);
        var isAdmin = currentUser.Has(MakiPermission.Admin);
        var hasAnime = !string.IsNullOrEmpty(series.AnimeStart) || !string.IsNullOrEmpty(series.AnimeEnd);
        var scopeKey = SeriesPageSharedCache.ScopeKey(db.Scope);
        var userId = currentUser.UserId;

        // Run three balanced concurrent lanes:
        // 1) MangaBaka + vector caches (separate DB),
        // 2) Global/shared lookup tables (sources, profiles, ratings, tags, queuePause, shortlist),
        // 3) Series-specific maki.db reads on the active request scope.
        var providerDetailTask = series.MangaBakaId is int mbId
            ? ScopedBundleRunner.RunAsync<RecommendationController>(
                scopeFactory, HttpContext, currentUser, locale, (c, _) => c.Detail(mbId, ct), ct)
            : Task.FromResult<object?>(null);
        var storyTask = ScopedBundleRunner.RunAsync<SeriesStoryController>(
            scopeFactory, HttpContext, currentUser, locale, (c, _) => c.Get(id, ct), ct);
        var similarTask = series.MangaBakaId is not null
            ? ScopedBundleRunner.RunAsync<SeriesController>(
                scopeFactory, HttpContext, currentUser, locale,
                (c, s) => c.Similar(id, s.GetRequiredService<HiddenContentService>(), ct), ct)
            : Task.FromResult<object?>(Array.Empty<object>());
        var afterTask = series is { MangaBakaId: not null, Ending: { State: SeriesEndingDto.Finished } ending }
            ? ScopedBundleRunner.RunAsync<SeriesRereadController>(
                scopeFactory, HttpContext, currentUser, locale,
                (c, s) => c.After(id, s.GetRequiredService<SeriesAfterService>(), ct, ending.Last?.FinishedAt), ct)
            : Task.FromResult<object?>(null);

        var sharedTask = ScopedBundleRunner.RunServiceAsync(
            scopeFactory, currentUser, locale,
            async s =>
            {
                var ctx = new DefaultHttpContext
                {
                    RequestServices = s,
                    User = HttpContext.User,
                    RequestAborted = ct,
                };
                var diskHold = s.GetService<DownloadDiskHold>();
                var queuePause = await SeriesPageSharedCache.GetQueuePauseAsync(
                    cache, scopeKey, diskHold?.Current,
                    async () => ScopedBundleRunner.UnwrapResult(
                        await ScopedBundleRunner.CreateInline<QueueController>(ctx).GetPause(ct)));
                var sources = await SeriesPageSharedCache.GetSourcesAsync(
                    cache, isAdmin, scopeKey,
                    () => ScopedBundleRunner.RunInlineAsync<SearchController>(
                        ctx,
                        (c, sp2) => c.ListSources(
                            sp2.GetRequiredService<MakiDbContext>(),
                            sp2.GetRequiredService<CustomRepositoryStore>(),
                            ct)));
                var upgradeProfiles = await SeriesPageSharedCache.GetUpgradeProfilesAsync(
                    cache, scopeKey,
                    () => ScopedBundleRunner.RunInlineAsync<UpgradeProfilesController>(ctx, (c, _) => c.List(ct)));
                var ratings = await SeriesPageSharedCache.GetRatingsAsync(
                    cache, userId,
                    async () => ScopedBundleRunner.UnwrapResult(
                        await ScopedBundleRunner.CreateInline<SettingsController>(ctx).GetRatings(ct)));
                var sourcePriority = isAdmin
                    ? await SeriesPageSharedCache.GetSourcePriorityAsync(
                        cache,
                        async () => ScopedBundleRunner.UnwrapResult(
                            await ScopedBundleRunner.CreateInline<SettingsController>(ctx).GetSourcePriority(ct)))
                    : null;
                var tags = await SeriesPageSharedCache.GetTagsAsync(
                    cache, scopeKey,
                    () => ScopedBundleRunner.RunInlineAsync<TagsController>(ctx, (c, _) => c.List(ct)));
                var shortlistIds = await ScopedBundleRunner.RunInlineAsync<ShortlistController>(ctx, (c, _) => c.Ids(ct));
                return (queuePause, sources, upgradeProfiles, ratings, sourcePriority, tags, shortlistIds);
            });

        var mappingsTask = canManageSources
            ? ScopedBundleRunner.RunServiceAsync(
                scopeFactory, currentUser, locale,
                async s =>
                {
                    var ctx = new DefaultHttpContext
                    {
                        RequestServices = s,
                        User = HttpContext.User,
                        RequestAborted = ct,
                    };
                    var mCtrl = ScopedBundleRunner.CreateInline<SourceMappingController>(ctx);
                    var sourceMappings = ScopedBundleRunner.UnwrapResult(await mCtrl.List(id, ct));
                    var nearMisses = ScopedBundleRunner.UnwrapResult(await mCtrl.NearMisses(id, ct));
                    var sourceQuality = ScopedBundleRunner.UnwrapResult(await mCtrl.Quality(
                        id,
                        s.GetRequiredService<UpgradeEvaluationService>(),
                        s.GetRequiredService<ChapterFoldChecks>(),
                        ct));
                    return (sourceMappings, nearMisses, sourceQuality);
                })
            : Task.FromResult<(object? sourceMappings, object? nearMisses, object? sourceQuality)>((null, null, null));

        // Resolve chapter summary, continue point, and linked file ids in one shared scan of
        // Chapters, ChapterProgress, and DownloadQueue instead of querying each table twice.
        var (chapterSummary, continueAt, linkedFileIds) = await BuildChapterSummaryAndContinueAsync(
            db, id, entity.MonitorNewItems == NewChapterMonitorMode.None, rereadStartedAt, ct);

        // In the bundle so the hero's Last pages segment draws with the page instead of a round trip later.
        var readerService = sp.GetRequiredService<ReaderService>();
        var trailService = sp.GetRequiredService<ReadingTrailService>();
        object? lastPages = await trailService.LastPagesAsync(
            id,
            9,
            async (chapterId, token) => (await readerService.PageSliceAsync(chapterId, token))?.PageCount,
            readerPrefs.Prefs,
            ct);

        var readingStats = await sp.GetRequiredService<SeriesReadingStatsService>()
            .ForAsync(currentUser.UserId, id, entity.Type, DateTime.UtcNow, ct);
        object? filesSummary = await SeriesFilesSummary.ForKnownSeriesAsync(
            db, cache, entity, entity.RootFolder?.Path, linkedFileIds, ct);
        var scrobble = ScopedBundleRunner.UnwrapResult(await seriesCtrl.ScrobbleForAsync(entity, ct));
        var conversionHistory = isAdmin
            ? (object?)await sp.GetRequiredService<PageConversionUndoService>()
                .HistoryAsync(id, ct, knownHasRoot: entity.RootFolder is not null)
            : null;
        var queue = await ScopedBundleRunner.RunInlineAsync<QueueController>(HttpContext, (c, _) => c.List(1, 200, id, ct));
        object? outlook = outlookService is not null
            ? await GetOutlookAsync(entity)
            : await ScopedBundleRunner.RunInlineAsync<ReleaseOutlookController>(HttpContext, (c, _) => c.ForSeries(id, ct));
        object? scanStatus = sp.GetRequiredService<UpgradeScanTracker>().Status(id);
        var animeResume = hasAnime
            ? await ScopedBundleRunner.RunInlineAsync<AnimeResumeController>(HttpContext, (c, _) => c.Get(id, ct))
            : null;

        await Task.WhenAll(providerDetailTask, storyTask, similarTask, afterTask, sharedTask, mappingsTask);
        var shared = sharedTask.Result;
        var mappings = mappingsTask.Result;

        return Ok(new
        {
            series,
            continueAt,
            lastPages,
            readingStats,
            filesSummary,
            queue,
            queuePause = shared.queuePause,
            sources = shared.sources,
            upgradeProfiles = shared.upgradeProfiles,
            ratings = shared.ratings,
            tags = shared.tags,
            scrobble,
            outlook,
            scanStatus,
            shortlistIds = shared.shortlistIds,
            sourceMappings = mappings.sourceMappings,
            nearMisses = mappings.nearMisses,
            sourceQuality = mappings.sourceQuality,
            sourcePriority = shared.sourcePriority,
            conversionHistory,
            animeResume,
            providerDetail = providerDetailTask.Result,
            similar = similarTask.Result,
            chapterSummary,
            story = storyTask.Result,
            after = afterTask.Result,
        });
    }

    [HttpGet("{id:int}/chapter-summary")]
    public async Task<IActionResult> GetChapterSummary(
        int id,
        [FromServices] MakiDbContext db,
        CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking()
            .Where(s => s.Id == id)
            .Select(s => new { s.MonitorNewItems })
            .FirstOrDefaultAsync(ct);
        if (series is null)
        {
            return NotFound();
        }

        var rereadStartedAt = await RereadPass.StartAsync(db, id, ct);
        var (summary, _, _) = await BuildChapterSummaryAndContinueAsync(
            db, id, series.MonitorNewItems == NewChapterMonitorMode.None, rereadStartedAt, ct);
        return Ok(summary);
    }

    private static async Task<(ChapterSummaryDto Summary, ContinuePointDto? ContinueAt, HashSet<int> LinkedFileIds)>
        BuildChapterSummaryAndContinueAsync(
            MakiDbContext db, int seriesId, bool unmonitored, DateTime? rereadPass, CancellationToken ct)
    {
        // Combine DirectReleaseService.CoveredChaptersAsync and active scraper/chapter queue ids
        // into one DownloadQueue query for this series.
        var activeQueue = await db.DownloadQueue
            .AsNoTracking()
            .Where(q => q.SeriesId == seriesId
                && q.Status != QueueStatus.Completed
                && q.Status != QueueStatus.Failed
                && q.Status != QueueStatus.Cancelled
                && (q.ChapterId != null || (q.Protocol == AcquisitionProtocol.Direct && q.ReleaseInfoJson != null)))
            .Select(q => new { q.ChapterId, q.Protocol, q.ReleaseInfoJson })
            .ToListAsync(ct);

        var queuedChapterIds = new HashSet<int>();
        foreach (var q in activeQueue)
        {
            if (q.ChapterId is int cid)
            {
                queuedChapterIds.Add(cid);
            }

            if (q.Protocol == AcquisitionProtocol.Direct && q.ReleaseInfoJson is not null)
            {
                foreach (var coveredId in DirectReleaseService.RequestedIn(q.ReleaseInfoJson))
                {
                    queuedChapterIds.Add(coveredId);
                }
            }
        }

        // Single Chapters scan feeding counters, linked file ids, and ContinueReadingService fallback.
        var rows = await db.Chapters
            .AsNoTracking()
            .Where(c => c.SeriesId == seriesId)
            .Select(c => new
            {
                c.Id,
                c.Number,
                c.Volume,
                c.IsOneShot,
                c.Wanted,
                c.Language,
                c.ChapterFileId,
                HasRemovedFile = c.FileRemovedAt != null,
                IsDelisted = c.DelistedAt != null,
            })
            .ToListAsync(ct);

        // Single ChapterProgress scan for this series covering completed ids, watched ids, and the
        // newest resumable in-progress row (matching ReaderController.Continue's exact rules).
        var progressRows = await db.ChapterProgress
            .AsNoTracking()
            .OwnedByScopeUser(db)
            .Where(p => p.SeriesId == seriesId && (p.Completed || (p.UnreadAt == null && p.PageIndex > 0)))
            .Select(p => new { p.ChapterId, p.Completed, p.Watched, p.UnreadAt, p.PageIndex, p.PageCount, p.UpdatedAt, p.CompletedAt })
            .ToListAsync(ct);

        var allCompletedIds = new HashSet<int>();
        var passCompletedIds = new HashSet<int>();
        var passWatchedIds = new HashSet<int>();
        var linkedFileIds = new HashSet<int>();
        var onDiskChapterIds = new HashSet<int>();
        var continueRows = new List<ContinueReadingService.Row>(rows.Count);
        foreach (var c in rows)
        {
            var hasFile = c.ChapterFileId is not null;
            if (c.ChapterFileId is int fid)
            {
                linkedFileIds.Add(fid);
                onDiskChapterIds.Add(c.Id);
            }

            continueRows.Add(new ContinueReadingService.Row(
                c.Id, seriesId, c.Number, c.Volume, c.IsOneShot, hasFile, c.Wanted, c.Language));
        }

        int? inProgressChapterId = null;
        var inProgressPage = 0;
        var inProgressPageCount = 0;
        DateTime inProgressAt = default;
        foreach (var p in progressRows)
        {
            if (p.Completed)
            {
                allCompletedIds.Add(p.ChapterId);
                if (RereadPass.Counts(p.CompletedAt, rereadPass))
                {
                    passCompletedIds.Add(p.ChapterId);
                    if (p.Watched)
                    {
                        passWatchedIds.Add(p.ChapterId);
                    }
                }
            }

            var isResumable = p.UnreadAt == null && p.PageIndex > 0 &&
                (!p.Completed || (rereadPass != null && p.CompletedAt <= rereadPass && p.UpdatedAt > rereadPass &&
                                  p.PageIndex < p.PageCount - 1));
            if (isResumable && onDiskChapterIds.Contains(p.ChapterId) &&
                (inProgressChapterId is null || p.UpdatedAt > inProgressAt))
            {
                inProgressChapterId = p.ChapterId;
                inProgressPage = p.PageIndex;
                inProgressPageCount = p.PageCount;
                inProgressAt = p.UpdatedAt;
            }
        }

        int? targetChapterId = inProgressChapterId
            ?? ContinueReadingService.NextChapterIdForKnown(continueRows, passCompletedIds, passWatchedIds, unmonitored);

        ContinuePointDto? continueAt = null;
        NextChapterInfoDto? nextChapter = null;
        if (targetChapterId is int nid)
        {
            var nc = await db.Chapters
                .AsNoTracking()
                .Where(c => c.Id == nid && c.SeriesId == seriesId)
                .Select(c => new
                {
                    c.Id,
                    c.Number,
                    c.NumberRaw,
                    c.Volume,
                    c.Title,
                    c.IsOneShot,
                    FilePath = c.ChapterFile != null ? c.ChapterFile.RelativePath : null,
                })
                .FirstOrDefaultAsync(ct);
            if (nc is not null)
            {
                var label = ChapterLabel.For(nc.Number, nc.Volume, nc.Title, nc.IsOneShot);
                continueAt = inProgressChapterId is not null
                    ? new ContinuePointDto(nc.Id, inProgressPage, label, inProgressPageCount)
                    : new ContinuePointDto(nc.Id, 0, label);
                nextChapter = new NextChapterInfoDto(
                    nc.Id,
                    nc.Number,
                    nc.NumberRaw,
                    nc.Volume,
                    nc.Title,
                    nc.IsOneShot,
                    ChapterController.VolumeFileLabel(nc.FilePath));
            }
        }

        var missingFiles = linkedFileIds.Count > 0
            ? await HealthInventory.MissingChapterFilesAsync(db, seriesId, ct)
            : [];

        int missingWanted = 0;
        int totalMissingWanted = 0;
        int wantedCount = 0;
        int offNumberingCount = 0;
        int fileMissingCount = 0;
        decimal? lastChapterNumber = null;
        decimal? highestReadChapter = null;
        var delistedWithFileIds = new List<int>();

        foreach (var c in rows)
        {
            var hasFile = c.ChapterFileId is not null;
            if (c.Wanted)
            {
                wantedCount++;
                if (!hasFile && !c.HasRemovedFile)
                {
                    totalMissingWanted++;
                    if (!queuedChapterIds.Contains(c.Id))
                    {
                        missingWanted++;
                    }
                }
            }

            if (c.ChapterFileId is int fid && missingFiles.Contains(fid))
            {
                fileMissingCount++;
            }

            if (c.IsDelisted && hasFile)
            {
                delistedWithFileIds.Add(c.Id);
            }

            if (c.Number is decimal num)
            {
                if (num != decimal.Truncate(num))
                {
                    offNumberingCount++;
                }

                if (lastChapterNumber is null || num > lastChapterNumber.Value)
                {
                    lastChapterNumber = num;
                }

                if (allCompletedIds.Contains(c.Id) && (highestReadChapter is null || num > highestReadChapter.Value))
                {
                    highestReadChapter = num;
                }
            }
            else
            {
                offNumberingCount++;
            }
        }

        var summary = new ChapterSummaryDto(
            missingWanted,
            totalMissingWanted,
            wantedCount,
            offNumberingCount,
            lastChapterNumber,
            highestReadChapter,
            fileMissingCount,
            delistedWithFileIds,
            nextChapter);

        return (summary, continueAt, linkedFileIds);
    }
}
