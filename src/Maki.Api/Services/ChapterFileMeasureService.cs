using Maki.Core.Entities;
using Maki.Core.Paths;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Measures every <c>ChapterFile</c> that has never been measured, then runs the upscale check on files
/// measured before it existed. Read only, so the reader cache stays valid.
/// </summary>
public class ChapterFileMeasureService(
    MakiDbContext db, ChapterFileQualityService quality, ILogger<ChapterFileMeasureService> logger)
{
    public const int BatchSize = 50;
    public const int SampleSize = 12;

    private static readonly SemaphoreSlim Gate = new(1);

    internal TimeSpan DelayBetweenFiles { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <returns>false when a pass is already running, so this call did nothing.</returns>
    public async Task<bool> RunAsync(CancellationToken ct)
    {
        if (!await Gate.WaitAsync(0, ct))
        {
            return false;
        }

        var measured = 0;
        var skipped = 0;
        var checkedFiles = 0;
        try
        {
            // A cursor, since a file missing from disk stays unmeasured and would head every batch.
            var lastId = 0;
            while (true)
            {
                // A series still owed its import link is skipped: the link stage rewrites its ComicInfo,
                // which on Windows cannot replace an archive open here. Its link triggers a pass.
                var batch = await db.ChapterFiles.IgnoreQueryFilters().AsNoTracking()
                    .Where(f => f.MeasuredAtUtc == null && f.Id > lastId &&
                                !db.Series.IgnoreQueryFilters().Any(s =>
                                    s.Id == f.SeriesId && s.PendingImportLink != PendingImportLink.None))
                    .OrderBy(f => f.Id)
                    .Take(BatchSize)
                    .ToListAsync(ct);
                if (batch.Count == 0)
                {
                    break;
                }

                lastId = batch[^1].Id;

                var seriesIds = batch.Select(f => f.SeriesId).Distinct().ToList();
                var roots = await db.Series.IgnoreQueryFilters()
                    .Where(s => seriesIds.Contains(s.Id) && s.RootFolder != null)
                    .Select(s => new { s.Id, s.RootFolder!.Path })
                    .ToDictionaryAsync(s => s.Id, s => s.Path, ct);

                var fileIds = batch.Select(f => f.Id).ToList();
                var chapterByFile = (await db.Chapters.IgnoreQueryFilters().AsNoTracking()
                        .Where(c => c.ChapterFileId != null && fileIds.Contains(c.ChapterFileId.Value))
                        .Include(c => c.SourceLinks).ThenInclude(l => l.SourceMapping)
                        .ToListAsync(ct))
                    .GroupBy(c => c.ChapterFileId!.Value)
                    .ToDictionary(g => g.Key, g => g.OrderBy(c => c.Id).First());

                foreach (var file in batch)
                {
                    ct.ThrowIfCancellationRequested();

                    var path = roots.TryGetValue(file.SeriesId, out var root)
                        ? LibraryPaths.Resolve(root, file.RelativePath)
                        : null;
                    if (path is null)
                    {
                        skipped++;
                        continue;
                    }

                    var (kind, group) = quality.ResolveProvenance(file, chapterByFile.GetValueOrDefault(file.Id));
                    quality.Stamp(file, path, kind, group, SampleSize, ct);

                    // Matches nothing if a download re-pointed or measured the row since it was read.
                    await db.ChapterFiles.IgnoreQueryFilters()
                        .Where(f => f.Id == file.Id && f.RelativePath == file.RelativePath && f.MeasuredAtUtc == null)
                        .ExecuteUpdateAsync(set => set
                            .SetProperty(f => f.Tier, file.Tier)
                            .SetProperty(f => f.Group, file.Group)
                            .SetProperty(f => f.PageCount, file.PageCount)
                            .SetProperty(f => f.MedianWidth, file.MedianWidth)
                            .SetProperty(f => f.MedianHeight, file.MedianHeight)
                            .SetProperty(f => f.ImageFormat, file.ImageFormat)
                            .SetProperty(f => f.UpscaleFactor, file.UpscaleFactor)
                            .SetProperty(f => f.MeasuredAtUtc, file.MeasuredAtUtc), CancellationToken.None);

                    if (file.MeasuredAtUtc is null)
                    {
                        skipped++;
                        continue;
                    }

                    measured++;
                    if (chapterByFile.GetValueOrDefault(file.Id) is { } chapter &&
                        chapter.SourceLinks.Select(l => l.SourceMapping).FirstOrDefault(m =>
                            string.Equals(m?.SourceName, file.SourceName, StringComparison.OrdinalIgnoreCase)) is { } mapping)
                    {
                        await SourceQualitySamples.RecordAsync(db, mapping, chapter.Id, SourceQualityOrigin.Library,
                            file.PageCount, file.MedianWidth, file.MedianHeight, file.QualitySize, file.QualityImageFormat, file.DateAdded,
                            CancellationToken.None, file.UpscaleFactor);
                        await db.SaveChangesAsync(CancellationToken.None);
                    }

                    if (DelayBetweenFiles > TimeSpan.Zero)
                    {
                        await Task.Delay(DelayBetweenFiles, ct);
                    }
                }
            }

            checkedFiles = await CheckUpscaleAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.LogInformation("Chapter file measurement cancelled after {Measured} file(s)", measured);
            return true;
        }
        finally
        {
            Gate.Release();
        }

        if (measured > 0 || skipped > 0)
        {
            logger.LogInformation(
                "Measured {Measured} chapter file(s); {Skipped} not readable were left for a later pass",
                measured, skipped);
        }

        if (checkedFiles > 0)
        {
            logger.LogInformation("Checked {Count} chapter file(s) for upscaled pages", checkedFiles);
        }

        return true;
    }

    /// <summary>
    /// Files measured before the upscale check existed get it once. Their source samples for the same
    /// chapter and source take the answer too, so the source's estimate learns it without a new download.
    /// </summary>
    private async Task<int> CheckUpscaleAsync(CancellationToken ct)
    {
        var done = 0;
        var lastId = 0;
        while (true)
        {
            var batch = await db.ChapterFiles.IgnoreQueryFilters().AsNoTracking()
                .Where(f => f.MeasuredAtUtc != null && f.UpscaleFactor == null && f.Id > lastId &&
                            !db.Series.IgnoreQueryFilters().Any(s =>
                                s.Id == f.SeriesId && s.PendingImportLink != PendingImportLink.None))
                .OrderBy(f => f.Id)
                .Take(BatchSize)
                .ToListAsync(ct);
            if (batch.Count == 0)
            {
                return done;
            }

            lastId = batch[^1].Id;
            var seriesIds = batch.Select(f => f.SeriesId).Distinct().ToList();
            var roots = await db.Series.IgnoreQueryFilters()
                .Where(s => seriesIds.Contains(s.Id) && s.RootFolder != null)
                .Select(s => new { s.Id, s.RootFolder!.Path })
                .ToDictionaryAsync(s => s.Id, s => s.Path, ct);

            foreach (var file in batch)
            {
                ct.ThrowIfCancellationRequested();
                var path = roots.TryGetValue(file.SeriesId, out var root)
                    ? LibraryPaths.Resolve(root, file.RelativePath)
                    : null;
                if (path is null || !quality.StampUpscale(file, path, ct))
                {
                    continue;
                }

                // Matches nothing if a download put new bytes under the row since it was read.
                var updated = await db.ChapterFiles.IgnoreQueryFilters()
                    .Where(f => f.Id == file.Id && f.RelativePath == file.RelativePath &&
                                f.MeasuredAtUtc == file.MeasuredAtUtc && f.UpscaleFactor == null)
                    .ExecuteUpdateAsync(set => set.SetProperty(f => f.UpscaleFactor, file.UpscaleFactor),
                        CancellationToken.None);
                if (updated == 0)
                {
                    continue;
                }

                done++;
                var sourceName = file.SourceName;
                await db.SourceQualitySamples.IgnoreQueryFilters()
                    .Where(s => s.UpscaleFactor == null && s.SeriesId == file.SeriesId &&
                                s.MedianWidth == file.MedianWidth &&
                                db.Chapters.IgnoreQueryFilters().Any(c => c.Id == s.ChapterId && c.ChapterFileId == file.Id) &&
                                db.SourceMappings.IgnoreQueryFilters().Any(m => m.Id == s.SourceMappingId && m.SourceName == sourceName))
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.UpscaleFactor, file.UpscaleFactor),
                        CancellationToken.None);

                if (DelayBetweenFiles > TimeSpan.Zero)
                {
                    await Task.Delay(DelayBetweenFiles, ct);
                }
            }
        }
    }

    /// <summary>Unmeasured rows under a root folder that is present; an unmounted share counts nothing.</summary>
    public static async Task<int> CountPendingAsync(MakiDbContext db, CancellationToken ct)
    {
        var byRoot = await db.ChapterFiles.IgnoreQueryFilters()
            .Where(f => f.MeasuredAtUtc == null)
            .Join(db.Series.IgnoreQueryFilters().Where(s => s.RootFolder != null),
                f => f.SeriesId, s => s.Id, (f, s) => s.RootFolder!.Path)
            .GroupBy(path => path)
            .Select(g => new { Path = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        return byRoot.Where(r => Directory.Exists(r.Path)).Sum(r => r.Count);
    }
}
