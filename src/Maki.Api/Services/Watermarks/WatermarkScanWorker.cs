using Maki.Api.Configuration;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Images.Watermarks;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services.Watermarks;

/// <summary>
/// Learns each series' aggregator stamps and finds them on every page, ahead of time, so pages are cleaned
/// as they are served (<see cref="WatermarkPages"/>). Off unless an admin turns it on
/// (<see cref="SettingKeys.WatermarkRemoval"/>).
/// <para>
/// Per series: when it has no stamp yet, a sample of its newest files is searched for one
/// (<see cref="WatermarkLearner"/>); a series without one is tried again once it has a few more files.
/// Then every file without a current answer is searched, page by page, only in the narrow column a stamp
/// sits in. It runs one page at a time and waits while anyone is served pages or the upscaler works.
/// </para>
/// </summary>
public sealed class WatermarkScanWorker(
    IServiceScopeFactory scopes, IAppSettings settings, WatermarkPages pages, ReaderArchiveCache archives, AppPaths paths,
    ILogger<WatermarkScanWorker> logger, Upscaling.UpscaleCache? upscaleCache = null,
    Upscaling.UpscaleQueue? upscaleQueue = null) : BackgroundService
{
    /// <summary>Bump when learning or detection changes what they find; every series is searched again.</summary>
    public const int Version = 1;

    /// <summary>Files a series' newest are sampled from when its stamps are learned.</summary>
    internal const int SampleFiles = 8;

    /// <summary>Pages read from each sampled file.</summary>
    internal const int SamplePages = 24;

    /// <summary>A stamp more opaque than this hides what is under it; there is nothing to recover.</summary>
    internal const float MaxOpacity = 0.85f;

    /// <summary>New files a series without a stamp needs before it is searched again.</summary>
    internal const int RetryFiles = 3;

    internal static readonly TimeSpan ReadingQuiet = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan IdleFallback = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RetryAge = TimeSpan.FromDays(60);
    private static readonly TimeSpan Backoff = TimeSpan.FromHours(1);
    private static readonly SemaphoreSlim Wake = new(0, 1);

    private readonly Lock _sync = new();
    private readonly Dictionary<int, DateTime> _backoff = [];
    private volatile bool _enabled;

    internal TimeSpan QuietPoll { get; set; } = TimeSpan.FromSeconds(2);

    public bool Enabled => _enabled;

    /// <summary>Wakes the worker for new work, such as a file just placed.</summary>
    public static void Signal()
    {
        try
        {
            Wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    /// <summary>Applies the admin's switch; the caller stores it. Upscaled pages of marked files are made again.</summary>
    public async Task SetEnabledAsync(bool enabled, CancellationToken ct)
    {
        var was = _enabled;
        _enabled = enabled;
        pages.SetEnabled(enabled);
        if (was != enabled && upscaleCache is not null)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var marked = await db.WatermarkScans.IgnoreQueryFilters()
                .Where(r => r.Hits != "")
                .Select(r => r.ChapterFileId)
                .ToListAsync(ct);
            await upscaleCache.RemoveFilesAsync(marked, ct);
        }

        if (enabled)
        {
            Signal();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _enabled = await settings.GetAsync(SettingKeys.WatermarkRemoval, stoppingToken) == "true";
            await Task.Delay(StartDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_enabled && await NextSeriesAsync(stoppingToken) is { } seriesId)
                {
                    await ScanSeriesAsync(seriesId, stoppingToken);
                    continue;
                }

                await Wake.WaitAsync(IdleFallback, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Watermark scan failed");
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
        }
    }

    /// <summary>Chapter files with no current answer.</summary>
    internal static IQueryable<ChapterFile> Dirty(MakiDbContext db) =>
        db.ChapterFiles.IgnoreQueryFilters()
            .Where(f => db.Series.IgnoreQueryFilters().Any(s => s.Id == f.SeriesId && s.ArchivedAt == null))
            .Where(f => !db.WatermarkScans.IgnoreQueryFilters()
                .Any(r => r.ChapterFileId == f.Id && r.FileSize == f.Size && r.Version == Version));

    /// <summary>The series with the newest file that has no current answer, skipping ones a download is still filling.</summary>
    internal async Task<int?> NextSeriesAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        List<int> held;
        lock (_sync)
        {
            foreach (var (id, until) in _backoff.ToList())
            {
                if (until < now)
                {
                    _backoff.Remove(id);
                }
            }

            held = [.. _backoff.Keys];
        }

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        return await Dirty(db)
            .Where(f => !held.Contains(f.SeriesId))
            .Where(f => f.ConversionQueuedAtUtc == null)
            .Where(f => !db.DownloadQueue.Any(q => q.SeriesId == f.SeriesId && q.ActiveChapterId != null && q.Status != QueueStatus.Waiting))
            .OrderByDescending(f => f.DateAdded)
            .Select(f => (int?)f.SeriesId)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>One pass over a series. A series the pass could not settle is left out of the pick for an hour.</summary>
    internal async Task ScanSeriesAsync(int seriesId, CancellationToken ct)
    {
        try
        {
            await PassAsync(seriesId, ct);
            return;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Watermark scan of series {SeriesId} failed; trying it again in an hour", seriesId);
        }

        lock (_sync)
        {
            _backoff[seriesId] = DateTime.UtcNow + Backoff;
        }
    }

    private sealed record FileSlice(int FileId, long Size, DateTime Added, ReaderService.ChapterSlice Slice);

    private async Task PassAsync(int seriesId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var reader = scope.ServiceProvider.GetRequiredService<ReaderService>();
        var rows = await db.Chapters.IgnoreQueryFilters()
            .Where(c => c.SeriesId == seriesId && c.ChapterFileId != null)
            .Select(c => new { c.Id, FileId = c.ChapterFileId!.Value, c.ChapterFile!.Size, c.ChapterFile.DateAdded })
            .ToListAsync(ct);
        var firsts = rows.GroupBy(r => r.FileId).Select(g => g.OrderBy(r => r.Id).First()).ToList();
        var slices = await reader.SlicesAsync(firsts.Select(r => r.Id).ToList(), ct);
        var files = firsts
            .Where(r => slices.ContainsKey(r.Id))
            .Select(r => new FileSlice(r.FileId, r.Size, r.DateAdded, slices[r.Id]))
            .OrderByDescending(f => f.Added)
            .ToList();

        // Files that cannot be read get an empty answer, or they would keep the series due.
        foreach (var missing in firsts.Where(r => !slices.ContainsKey(r.Id)))
        {
            await SaveAsync(db, seriesId, missing.FileId, missing.Size, [], ct);
        }

        var stamps = await db.WatermarkStamps.IgnoreQueryFilters()
            .Where(s => s.SeriesId == seriesId && s.Version == Version)
            .ToListAsync(ct);
        var learning = await db.WatermarkLearnings.IgnoreQueryFilters().FirstOrDefaultAsync(l => l.SeriesId == seriesId, ct);
        if (stamps.Count == 0 && files.Count > 0 && ShouldLearn(learning, files.Count, DateTime.UtcNow))
        {
            stamps = await LearnAsync(db, seriesId, files, ct);
            if (learning is null)
            {
                learning = new WatermarkLearning { SeriesId = seriesId };
                db.WatermarkLearnings.Add(learning);
            }

            learning.TriedAtUtc = DateTime.UtcNow;
            learning.Files = files.Count;
            learning.Version = Version;
            await db.SaveChangesAsync(ct);
            if (stamps.Count > 0)
            {
                // Every file is searched again for the new stamps.
                await db.WatermarkScans.IgnoreQueryFilters().Where(r => r.SeriesId == seriesId).ExecuteDeleteAsync(ct);
                pages.ForgetTemplates();
            }
        }

        var finders = stamps
            .Select(s => (Stamp: s, Template: WatermarkTemplate.Deserialize(s.Template)))
            .Where(s => s.Template is not null)
            .Select(s => (s.Stamp.Id, s.Template!, Finder: new WatermarkFinder(s.Template!)))
            .ToList();
        var current = await db.WatermarkScans.AsNoTracking().IgnoreQueryFilters()
            .Where(r => r.SeriesId == seriesId && r.Version == Version)
            .ToDictionaryAsync(r => r.ChapterFileId, ct);
        foreach (var file in files)
        {
            if (current.TryGetValue(file.FileId, out var row) && row.FileSize == file.Size)
            {
                continue;
            }

            var hits = finders.Count == 0 || ComicFile.IsPdf(file.Slice.ArchivePath)
                ? []
                : await FindAsync(file.Slice, finders, ct);
            await SaveAsync(db, seriesId, file.FileId, file.Size, hits, ct);
        }
    }

    internal static bool ShouldLearn(WatermarkLearning? learning, int files, DateTime now) =>
        learning is null || learning.Version != Version || files >= learning.Files + RetryFiles || now - learning.TriedAtUtc > RetryAge;

    private async Task SaveAsync(MakiDbContext db, int seriesId, int fileId, long size, List<(int Page, WatermarkPages.Hit Hit)> hits, CancellationToken ct)
    {
        var row = await db.WatermarkScans.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.ChapterFileId == fileId, ct);
        var hadHits = row is { Hits.Length: > 0 };
        if (row is null)
        {
            row = new WatermarkScan { ChapterFileId = fileId };
            db.WatermarkScans.Add(row);
        }

        row.SeriesId = seriesId;
        row.FileSize = size;
        row.Version = Version;
        row.Hits = WatermarkPages.Format(hits);
        row.ScannedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        pages.Update(row);
        if ((hadHits || hits.Count > 0) && _enabled && upscaleCache is not null)
        {
            await upscaleCache.RemoveFilesAsync([fileId], ct);
        }
    }

    /// <summary>
    /// Learns the stamps of a series from a sample of its newest files. Only translucent ones are kept:
    /// under an opaque badge there is nothing to recover.
    /// </summary>
    private async Task<List<WatermarkStamp>> LearnAsync(MakiDbContext db, int seriesId, List<FileSlice> files, CancellationToken ct)
    {
        var sample = new List<(int Chapter, byte[] Bytes)>();
        foreach (var file in files.Where(f => !ComicFile.IsPdf(f.Slice.ArchivePath)).Take(SampleFiles))
        {
            var count = file.Slice.Pages.Count;
            var step = Math.Max(1, count / SamplePages);
            for (var i = 0; i < count && sample.Count(s => s.Chapter == file.FileId) < SamplePages; i += step)
            {
                await QuietAsync(ct);
                if (await ReadAsync(file.Slice, i, ct) is { } bytes)
                {
                    sample.Add((file.FileId, bytes));
                }
            }
        }

        IEnumerable<WatermarkPage> Decoded()
        {
            foreach (var (chapter, bytes) in sample)
            {
                if (Decode(bytes) is { } r)
                {
                    yield return new WatermarkPage(chapter, r.Pixels, r.Width, r.Height);
                }
            }
        }

        var learned = new List<WatermarkStamp>();
        var seeds = await Task.Run(() => WatermarkLearner.Discover(Decoded()), ct);
        foreach (var seed in seeds.Take(2))
        {
            var fit = await Task.Run(() => WatermarkLearner.Fit(Decoded(), seed), ct);
            if (fit.Template is not { } t)
            {
                logger.LogInformation(
                    "Watermark in series {SeriesId} at x {X} not learned: {Reason}", seriesId, seed.MarkX, fit.Reason);
                continue;
            }

            if (t.MaxOpacity > MaxOpacity)
            {
                logger.LogInformation("Watermark in series {SeriesId} at x {X} is opaque; left in place", seriesId, seed.MarkX);
                continue;
            }

            var stamp = new WatermarkStamp
            {
                SeriesId = seriesId,
                PageWidth = t.PageWidth,
                Template = t.Serialize(),
                Pages = seed.Pages,
                LearnedAtUtc = DateTime.UtcNow,
                Version = Version,
            };
            db.WatermarkStamps.Add(stamp);
            learned.Add(stamp);
            logger.LogInformation(
                "Learned a watermark in series {SeriesId}: {Width}x{Height} at x {X} on pages {PageWidth} wide, seen alone on {Pages} pages",
                seriesId, t.Mark.Width, t.Mark.Height, t.Left + t.Mark.X, t.PageWidth, seed.Pages);
        }

        if (learned.Count > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        return learned;
    }

    private async Task<List<(int Page, WatermarkPages.Hit Hit)>> FindAsync(
        ReaderService.ChapterSlice slice, List<(int Id, WatermarkTemplate Template, WatermarkFinder Finder)> finders, CancellationToken ct)
    {
        var widths = finders.Select(f => f.Template.PageWidth).ToHashSet();
        var hits = new List<(int Page, WatermarkPages.Hit Hit)>();
        for (var i = 0; i < slice.Pages.Count; i++)
        {
            await QuietAsync(ct);
            if (await ReadAsync(slice, i, ct) is not { } bytes
                || ImageCodec.TryShape(bytes) is not { } shape
                || !widths.Contains(shape.Width))
            {
                continue;
            }

            var found = await ImageWorkGate.RunAsync(() => Task.FromResult(Find(bytes, finders)), ImageWorkGate.Weigh(bytes), ct);
            hits.AddRange(found.Select(h => (i, h)));
        }

        return hits;
    }

    private static List<WatermarkPages.Hit> Find(byte[] bytes, List<(int Id, WatermarkTemplate Template, WatermarkFinder Finder)> finders)
    {
        var hits = new List<WatermarkPages.Hit>();
        if (Decode(bytes) is not { } r)
        {
            return hits;
        }

        foreach (var (id, t, finder) in finders)
        {
            foreach (var h in finder.Find(r.Pixels, r.Width, r.Height))
            {
                hits.Add(new WatermarkPages.Hit(id, h.X - t.Mark.X, h.Y - t.Mark.Y));
            }
        }

        return hits;
    }

    private static Raster? Decode(byte[] bytes)
    {
        try
        {
            if (ImageCodec.DetectFormat(bytes) is null or ImageFormat.Jxl)
            {
                return null;
            }

            var r = Raster.Decode(bytes, 3);
            return r.Width < 300 || r.Height < 64 ? null : r;
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
        {
            return null;
        }
    }

    private async Task<byte[]?> ReadAsync(ReaderService.ChapterSlice slice, int index, CancellationToken ct)
    {
        var pageSlice = new ReaderService.PageSlice(
            slice.Chapter.Id, slice.ChapterFileId, slice.ArchivePath, slice.ArchiveSize, slice.Pages, slice.StartPage,
            slice.PageCount, slice.ArchiveStamp);
        try
        {
            return await ReaderPageCache.ReadPageBytesAsync(paths, archives, pageSlice, index, ct);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Waits while a reader is being served pages or the upscaler works, so decodes never stack on them.</summary>
    private async Task QuietAsync(CancellationToken ct)
    {
        while (archives.SinceLastServed < ReadingQuiet
               || upscaleQueue is { HasForegroundWork: true } or { IsWorking: true })
        {
            await Task.Delay(QuietPoll, ct);
        }
    }
}
