using System.Buffers;
using Maki.Api.Jobs;
using Maki.Api.Services.Upscaling;
using Maki.Core.Entities;
using Maki.Core.Io;
using Maki.Core.Paths;
using Maki.Core.Quality;
using Maki.Data;
using Maki.Sources.Common;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Measures every <c>ChapterFile</c> that has never been measured, then runs the upscale check on
/// measured files that have not had it, within <see cref="UpscaleCheckBudget"/> per run so new files are
/// never held up behind a whole library. Read only, so the reader cache stays valid.
/// <para>
/// Background work: each file waits while an artifact build, a headless browser or upscaling is
/// active, and is dropped from the page cache once read unless a reader opened it recently.
/// </para>
/// </summary>
public class ChapterFileMeasureService(
    MakiDbContext db, ChapterFileQualityService quality, ILogger<ChapterFileMeasureService> logger,
    ArtifactBuildGate? buildGate = null, HeadlessBrowserLauncher? browsers = null,
    UpscaleQueue? upscaleQueue = null, ReaderArchiveCache? archives = null)
{
    public const int BatchSize = 50;
    public const int SampleSize = 12;

    private static readonly SemaphoreSlim Gate = new(1);

    /// <summary>
    /// Process-wide, so the collect two minutes after a run outlives the scoped service. The upscale
    /// detector's pools are replaced only then, so closely spaced runs during a bulk download keep
    /// their buffers.
    /// </summary>
    private static readonly DeferredCollect Collect = new(ReleaseMemory);

    internal static void ReleaseMemory()
    {
        UpscaleDetector.ResetPools();
        NativeHeap.CollectAndTrim();
    }

    internal TimeSpan DelayBetweenFiles { get; set; } = TimeSpan.FromMilliseconds(100);

    internal TimeSpan QuietPoll { get; set; } = TimeSpan.FromSeconds(2);

    internal Action<string> DropCache { get; init; } = PageCache.DropAfterScan;

    internal Func<int> ResolveBrowserIdleMinutes { get; set; } = static () =>
        BrowserIdleShutdownJob.Resolve(Environment.GetEnvironmentVariable(BrowserIdleShutdownJob.IdleMinutesVariable));

    /// <summary>How long one run spends on upscale checks; the job's next run carries on from there.</summary>
    internal TimeSpan UpscaleCheckBudget { get; set; } = TimeSpan.FromMinutes(10);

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
        var headerBuffer = ArrayPool<byte>.Shared.Rent(ChapterFileMeasurer.HeaderBytes);
        Collect.Busy();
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

                    await WaitForQuietAsync(ct);
                    var (tier, group) = quality.ResolveProvenance(file, chapterByFile.GetValueOrDefault(file.Id));
                    try
                    {
                        quality.Stamp(file, path, tier, group, SampleSize, ct, headerBuffer);
                    }
                    finally
                    {
                        DropScanned(path);
                    }

                    // Matches nothing if a download re-pointed or measured the row, or page conversion
                    // swapped its bytes, since it was read.
                    await db.ChapterFiles.IgnoreQueryFilters()
                        .Where(f => f.Id == file.Id && f.RelativePath == file.RelativePath && f.MeasuredAtUtc == null &&
                                    f.Size == file.Size && f.OriginalImageFormat == file.OriginalImageFormat)
                        .ExecuteUpdateAsync(set => set
                            .SetProperty(f => f.Tier, file.Tier)
                            .SetProperty(f => f.Group, file.Group)
                            .SetProperty(f => f.PageCount, file.PageCount)
                            .SetProperty(f => f.MedianWidth, file.MedianWidth)
                            .SetProperty(f => f.MedianHeight, file.MedianHeight)
                            .SetProperty(f => f.ImageFormat, file.ImageFormat)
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
                            CancellationToken.None);
                        await db.SaveChangesAsync(CancellationToken.None);
                        db.ChangeTracker.Clear();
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
            ArrayPool<byte>.Shared.Return(headerBuffer);
            if (measured > 0 || checkedFiles > 0)
            {
                Collect.Worked();
            }

            Collect.Idle();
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
    /// Measured files that have not had the upscale check get it, until <see cref="UpscaleCheckBudget"/>
    /// runs out. A verdict reaches the file's own source samples (<see cref="OwnSamplesAsync"/>), and an
    /// upscaled one drops the score-based upgrade rejections recorded against the file's old width.
    /// </summary>
    private async Task<int> CheckUpscaleAsync(CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var done = 0;
        var lastId = 0;
        while (clock.Elapsed < UpscaleCheckBudget)
        {
            var batch = await db.ChapterFiles.IgnoreQueryFilters().AsNoTracking()
                .Where(f => f.MeasuredAtUtc != null && f.UpscaleCheckedAtUtc == null && f.Id > lastId &&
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

            foreach (var file in batch)
            {
                ct.ThrowIfCancellationRequested();
                if (clock.Elapsed >= UpscaleCheckBudget)
                {
                    break;
                }

                // Page conversion may have swapped the bytes since the batch was read; the check must
                // never read Maki's own re-encode as the copy that was acquired.
                if (!await UnchangedAsync(file, ct))
                {
                    continue;
                }

                var path = roots.TryGetValue(file.SeriesId, out var root)
                    ? LibraryPaths.Resolve(root, file.RelativePath)
                    : null;
                if (path is null)
                {
                    continue;
                }

                var reads = file.OriginalImageFormat is null && UpscaleDetector.Judges(file.MedianWidth);
                if (reads)
                {
                    // Waiting is not checking: the budget bounds the reads, not the time other work holds them off.
                    clock.Stop();
                    await WaitForQuietAsync(ct);
                    clock.Start();
                }

                bool stamped;
                try
                {
                    stamped = await quality.StampUpscaleAsync(file, path, ct);
                }
                finally
                {
                    if (reads)
                    {
                        DropScanned(path);
                    }
                }

                if (!stamped)
                {
                    continue;
                }

                if (await SaveUpscaleAsync(file))
                {
                    done++;
                }

                if (DelayBetweenFiles > TimeSpan.Zero)
                {
                    await Task.Delay(DelayBetweenFiles, ct);
                }
            }
        }

        return done;
    }

    private bool BrowserBlocking => browsers is { Running: > 0 } && ResolveBrowserIdleMinutes() > 0;

    /// <summary>
    /// Waits while an artifact build, a headless browser or upscaling is active, as page conversion
    /// does, so the measure pass never stacks its reads and decodes on top of them.
    /// </summary>
    internal async Task WaitForQuietAsync(CancellationToken ct)
    {
        while (buildGate is { IsIdle: false } || BrowserBlocking ||
               upscaleQueue is { HasForegroundWork: true } or { HasBackground: true } or { IsWorking: true })
        {
            if (buildGate is { IsIdle: false })
            {
                await buildGate.WaitUntilIdleAsync(ct);
            }
            else
            {
                await Task.Delay(QuietPoll, ct);
            }
        }
    }

    /// <summary>The file's pages leave the page cache unless a reader opened it recently.</summary>
    private void DropScanned(string path)
    {
        if (archives?.ReadWithin(path, PageConversionService.ReadingQuiet) != true)
        {
            DropCache(path);
        }
    }

    private Task<bool> UnchangedAsync(ChapterFile file, CancellationToken ct) =>
        db.ChapterFiles.IgnoreQueryFilters().AnyAsync(f =>
            f.Id == file.Id && f.RelativePath == file.RelativePath && f.MeasuredAtUtc == file.MeasuredAtUtc &&
            f.Size == file.Size && f.OriginalImageFormat == file.OriginalImageFormat && f.UpscaleCheckedAtUtc == null, ct);

    /// <summary>The file's stamp, its samples and the dropped rejections, in one transaction.</summary>
    private async Task<bool> SaveUpscaleAsync(ChapterFile file)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);

        // Matches nothing if a download, an upgrade or page conversion put new bytes under the row.
        var updated = await db.ChapterFiles.IgnoreQueryFilters()
            .Where(f => f.Id == file.Id && f.RelativePath == file.RelativePath &&
                        f.MeasuredAtUtc == file.MeasuredAtUtc && f.Size == file.Size &&
                        f.OriginalImageFormat == file.OriginalImageFormat && f.UpscaleCheckedAtUtc == null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(f => f.UpscaleFactor, file.UpscaleFactor)
                .SetProperty(f => f.UpscaleCheckedAtUtc, file.UpscaleCheckedAtUtc), CancellationToken.None);
        if (updated == 0)
        {
            return false;
        }

        var chapterIds = await db.Chapters.IgnoreQueryFilters()
            .Where(c => c.ChapterFileId == file.Id)
            .Select(c => c.Id)
            .ToListAsync(CancellationToken.None);
        if (file.UpscaleFactor is { } factor)
        {
            var samples = await OwnSamplesAsync(file, chapterIds);
            if (samples.Count > 0)
            {
                await db.SourceQualitySamples.IgnoreQueryFilters()
                    .Where(s => samples.Contains(s.Id))
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.UpscaleFactor, factor), CancellationToken.None);
            }
        }

        if (file.UpscaleFactor is > UpscaleDetector.Native && chapterIds.Count > 0)
        {
            await db.UpgradeAttempts.IgnoreQueryFilters()
                .Where(a => chapterIds.Contains(a.ChapterId) &&
                            (a.Reason == UpgradeReasons.ScoreNotHigher || a.Reason == UpgradeReasons.EstimateNotHigher))
                .ExecuteDeleteAsync(CancellationToken.None);
        }

        await transaction.CommitAsync(CancellationToken.None);
        return true;
    }

    /// <summary>
    /// The samples this file itself produced: from a mapping of the file's own source (compared
    /// case-insensitively, as the measure pass does), for one of its chapters, recorded from the file
    /// on disk or its download rather than a probe, and with the file's own page count, size and
    /// dimensions. Another upload of the same source at the same width is left alone.
    /// </summary>
    private async Task<List<int>> OwnSamplesAsync(ChapterFile file, List<int> chapterIds)
    {
        if (chapterIds.Count == 0 || file.PageCount is not { } pages || file.MedianWidth is not { } width ||
            file.MedianHeight is not { } height)
        {
            return [];
        }

        var size = file.QualitySize;
        var candidates = await db.SourceQualitySamples.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.UpscaleFactor == null && chapterIds.Contains(s.ChapterId) &&
                        s.Origin != SourceQualityOrigin.Probe && s.PageCount == pages && s.MedianWidth == width &&
                        s.MedianHeight == height && s.SizeBytes == size)
            .Join(db.SourceMappings.IgnoreQueryFilters(), s => s.SourceMappingId, m => m.Id,
                (s, m) => new { s.Id, m.SourceName })
            .ToListAsync(CancellationToken.None);
        return [.. candidates
            .Where(c => string.Equals(c.SourceName, file.SourceName, StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Id)];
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

        var pending = 0;
        foreach (var root in byRoot)
        {
            if (await RootAvailability.IsOnlineAsync(root.Path, holdsFiles: true, ct))
            {
                pending += root.Count;
            }
        }

        return pending;
    }
}
