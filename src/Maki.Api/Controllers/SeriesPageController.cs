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

        var seriesObj = ScopedBundleRunner.UnwrapResult(await seriesCtrl.Get(
            id,
            sp.GetRequiredService<ReadFileCleanupService>(),
            ct,
            sp.GetService<ReleaseOutlookService>()));
        if (seriesObj is not SeriesDto series)
        {
            return NotFound();
        }

        var canManageSources = currentUser.Has(MakiPermission.ManageSources);
        var isAdmin = currentUser.Has(MakiPermission.Admin);
        var hasAnime = !string.IsNullOrEmpty(series.AnimeStart) || !string.IsNullOrEmpty(series.AnimeEnd);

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
                var qCtrl = ScopedBundleRunner.CreateInline<QueueController>(ctx);
                var queuePause = ScopedBundleRunner.UnwrapResult(await qCtrl.GetPause(ct));
                var sources = await ScopedBundleRunner.RunInlineAsync<SearchController>(
                    ctx,
                    (c, sp2) => c.ListSources(
                        sp2.GetRequiredService<MakiDbContext>(),
                        sp2.GetRequiredService<CustomRepositoryStore>(),
                        ct));
                var upgradeProfiles = await ScopedBundleRunner.RunInlineAsync<UpgradeProfilesController>(ctx, (c, _) => c.List(ct));
                var sCtrl = ScopedBundleRunner.CreateInline<SettingsController>(ctx);
                var ratings = ScopedBundleRunner.UnwrapResult(await sCtrl.GetRatings(ct));
                var sourcePriority = isAdmin
                    ? ScopedBundleRunner.UnwrapResult(await sCtrl.GetSourcePriority(ct))
                    : null;
                var tags = await ScopedBundleRunner.RunInlineAsync<TagsController>(ctx, (c, _) => c.List(ct));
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

        var continueAt = await ScopedBundleRunner.RunInlineAsync<ReaderController>(HttpContext, (c, _) => c.Continue(id, ct));
        int? nextChapterId = continueAt is ContinuePointDto point ? point.ChapterId : null;
        // In the bundle so the hero's Last pages segment draws with the page instead of a round trip later.
        var lastPages = await ScopedBundleRunner.RunInlineAsync<ReaderController>(
            HttpContext, (c, s) => c.LastPages(id, s.GetRequiredService<ReadingTrailService>(), ct: ct));

        var chapterSummary = await BuildChapterSummaryAsync(db, id, nextChapterId, ct);
        var readingStats = ScopedBundleRunner.UnwrapResult(await seriesCtrl.ReadingStats(
            id, sp.GetRequiredService<SeriesReadingStatsService>(), ct));
        var filesSummary = ScopedBundleRunner.UnwrapResult(await seriesCtrl.FilesSummary(
            id, cache, ct));
        var scrobble = ScopedBundleRunner.UnwrapResult(await seriesCtrl.Scrobble(id, ct));
        var conversionHistory = isAdmin
            ? ScopedBundleRunner.UnwrapResult(await seriesCtrl.PageConversionHistory(
                id, sp.GetRequiredService<PageConversionUndoService>(), ct))
            : null;
        var queue = await ScopedBundleRunner.RunInlineAsync<QueueController>(HttpContext, (c, _) => c.List(1, 200, id, ct));
        var outlook = await ScopedBundleRunner.RunInlineAsync<ReleaseOutlookController>(HttpContext, (c, _) => c.ForSeries(id, ct));
        var scanStatus = await ScopedBundleRunner.RunInlineAsync<UpgradesController>(
            HttpContext, (c, s) => c.ScanStatus(id, s.GetRequiredService<UpgradeScanTracker>(), ct));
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
        if (!await db.Series.AsNoTracking().AnyAsync(s => s.Id == id, ct))
        {
            return NotFound();
        }

        var continueAt = await ScopedBundleRunner.RunInlineAsync<ReaderController>(HttpContext, (c, _) => c.Continue(id, ct));
        int? nextChapterId = continueAt is ContinuePointDto point ? point.ChapterId : null;
        return Ok(await BuildChapterSummaryAsync(db, id, nextChapterId, ct));
    }

    private static async Task<ChapterSummaryDto> BuildChapterSummaryAsync(
        MakiDbContext db, int seriesId, int? nextChapterId, CancellationToken ct)
    {
        // Read before the rows, as in QueueController.SeriesChapters.
        var coveredChapterIds = await DirectReleaseService.CoveredChaptersAsync(db, [seriesId], ct);
        var queuedChapterIds = (await db.DownloadQueue
                .AsNoTracking()
                .Where(q => q.SeriesId == seriesId && q.ChapterId != null
                    && q.Status != QueueStatus.Completed
                    && q.Status != QueueStatus.Failed
                    && q.Status != QueueStatus.Cancelled)
                .Select(q => q.ChapterId!.Value)
                .ToListAsync(ct))
            .ToHashSet();
        queuedChapterIds.UnionWith(coveredChapterIds);

        // Project only the minimal columns needed for counters; nextChapter is fetched by PK below.
        var rows = await db.Chapters
            .AsNoTracking()
            .Where(c => c.SeriesId == seriesId)
            .Select(c => new
            {
                c.Id,
                c.Number,
                c.Wanted,
                c.ChapterFileId,
                HasRemovedFile = c.FileRemovedAt != null,
                IsDelisted = c.DelistedAt != null,
            })
            .ToListAsync(ct);

        NextChapterInfoDto? nextChapter = null;
        if (nextChapterId is int nid)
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

        var missingFiles = rows.Any(c => c.ChapterFileId != null)
            ? await HealthInventory.MissingChapterFilesAsync(db, seriesId, ct)
            : [];

        var completedIds = (await db.ChapterProgress
                .AsNoTracking()
                .OwnedByScopeUser(db)
                .Where(p => p.SeriesId == seriesId && p.Completed)
                .Select(p => p.ChapterId)
                .ToListAsync(ct))
            .ToHashSet();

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

                if (completedIds.Contains(c.Id) && (highestReadChapter is null || num > highestReadChapter.Value))
                {
                    highestReadChapter = num;
                }
            }
            else
            {
                offNumberingCount++;
            }
        }

        return new ChapterSummaryDto(
            missingWanted,
            totalMissingWanted,
            wantedCount,
            offNumberingCount,
            lastChapterNumber,
            highestReadChapter,
            fileMissingCount,
            delistedWithFileIds,
            nextChapter);
    }
}
