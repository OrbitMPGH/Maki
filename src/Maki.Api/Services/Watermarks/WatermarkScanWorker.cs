using Maki.Api.Configuration;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Images.Watermarks;
using Maki.Core.Io;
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
/// sits in. It runs one page at a time and waits while anyone is served pages or heavier work runs.
/// </para>
/// </summary>
public sealed class WatermarkScanWorker(
    IServiceScopeFactory scopes, IAppSettings settings, WatermarkPages pages, ReaderArchiveCache archives,
    ILogger<WatermarkScanWorker> logger, Upscaling.UpscaleCache? upscaleCache = null,
    Upscaling.UpscaleQueue? upscaleQueue = null, Jobs.ArtifactBuildGate? buildGate = null,
    Maki.Sources.Common.HeadlessBrowserLauncher? browsers = null, PageConversionWorker? conversion = null,
    CreditScanWorker? creditScan = null) : BackgroundService
{
    /// <summary>Bump when learning or detection changes what they find; every series is searched again.</summary>
    public const int Version = 2;

    /// <summary>Files a series' newest are sampled from when its stamps are learned.</summary>
    internal const int SampleFiles = 8;

    /// <summary>Pages read from each sampled file.</summary>
    internal const int SamplePages = 24;

    /// <summary>A stamp more opaque than this hides what is under it; there is nothing to recover.</summary>
    internal const float MaxOpacity = 0.85f;

    /// <summary>Most encoded bytes a learning sample reads: webtoon strips are large.</summary>
    internal const long MaxSampleBytes = 192L * 1024 * 1024;

    /// <summary>New files a series without a stamp needs before it is searched again.</summary>
    internal const int RetryFiles = 3;

    internal static readonly TimeSpan ReadingQuiet = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan IdleFallback = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RetryAge = TimeSpan.FromDays(60);
    private static readonly TimeSpan Backoff = TimeSpan.FromHours(1);
    private static readonly SemaphoreSlim Wake = new(0, 1);
    private static int _signals;
    private readonly SemaphoreSlim _switch = new(1, 1);
    private readonly SemaphoreSlim _counting = new(1, 1);

    private readonly Lock _sync = new();
    private readonly Dictionary<int, DateTime> _backoff = [];
    private volatile bool _enabled;
    private Snapshot _current = new(null, ScanPhase.Searching, 0, 0, false, false);
    private (DateTime At, int Generation, int Searched, int Total)? _progress;
    private int _generation;

    public enum ScanPhase
    {
        Learning,
        Searching
    }

    /// <summary>
    /// What the scan is doing now: the series in hand, whether it is learning that series' stamps or
    /// searching its files (<c>File</c> of <c>Files</c>, both 0 while it opens them), and whether it is
    /// waiting for readers or heavier work to go quiet. The last series stays until the next one is
    /// picked, so nothing blinks between them. <c>Idle</c>: nothing can be picked now; files left are
    /// in a series tried again later.
    /// </summary>
    public sealed record Snapshot(string? Series, ScanPhase Phase, int File, int Files, bool Holding, bool Idle);

    public Snapshot Current
    {
        get
        {
            lock (_sync)
            {
                return _current;
            }
        }
    }

    private void SetCurrent(Func<Snapshot, Snapshot> change)
    {
        lock (_sync)
        {
            _current = change(_current);
        }
    }

    /// <summary>
    /// Chapter files the scan covers and how many of them have a current answer, counted at most every
    /// 20 seconds and once at a time. A finished series or a new file makes the next read count again,
    /// and a count that started before either is not kept.
    /// </summary>
    public async Task<(int Searched, int Total)> ProgressAsync(CancellationToken ct)
    {
        if (Cached() is { } hit)
        {
            return hit;
        }

        await _counting.WaitAsync(ct);
        try
        {
            if (Cached() is { } counted)
            {
                return counted;
            }

            int generation;
            lock (_sync)
            {
                generation = Generation;
            }

            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var total = await InScope(db).CountAsync(ct);
            var left = await Dirty(db).CountAsync(ct);
            var searched = Math.Max(0, total - left);
            lock (_sync)
            {
                if (Generation == generation)
                {
                    _progress = (DateTime.UtcNow, generation, searched, total);
                }
            }

            return (searched, total);
        }
        finally
        {
            _counting.Release();
        }
    }

    private int Generation => _generation + Volatile.Read(ref _signals);

    private (int, int)? Cached()
    {
        lock (_sync)
        {
            return _progress is { } cached && cached.Generation == Generation && DateTime.UtcNow - cached.At < TimeSpan.FromSeconds(20)
                ? (cached.Searched, cached.Total)
                : null;
        }
    }

    private void ForgetProgress()
    {
        lock (_sync)
        {
            _generation++;
            _progress = null;
        }
    }

    internal TimeSpan QuietPoll { get; set; } = TimeSpan.FromSeconds(2);

    internal Action<string> DropCache { get; init; } = PageCache.DropAfterScan;

    public bool Enabled => _enabled;

    /// <summary>Wakes the worker for new work, such as a file just placed.</summary>
    public static void Signal()
    {
        Interlocked.Increment(ref _signals);
        try
        {
            Wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    /// <summary>
    /// Stores and applies the admin's switch, one save at a time so the stored and applied values agree.
    /// Upscaled pages of marked files are made again; once the switch is stored that runs to the end
    /// whatever happens to the request.
    /// </summary>
    public async Task SetEnabledAsync(bool enabled, CancellationToken ct)
    {
        await _switch.WaitAsync(ct);
        try
        {
            await settings.SetAsync(SettingKeys.WatermarkRemoval, enabled ? "true" : "false", ct);
            var was = pages.Enabled;
            _enabled = enabled;
            pages.SetEnabled(enabled);
            if (was != enabled && upscaleCache is not null)
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
                var marked = await db.WatermarkScans.IgnoreQueryFilters()
                    .Where(r => r.Hits != "")
                    .Select(r => r.ChapterFileId)
                    .ToListAsync(CancellationToken.None);
                await upscaleCache.RemoveFilesAsync(marked, CancellationToken.None);
            }
        }
        finally
        {
            _switch.Release();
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

        using var collect = new DeferredCollect();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                collect.Busy();
                if (_enabled && await NextSeriesAsync(stoppingToken) is { } seriesId)
                {
                    collect.Worked();
                    await ScanSeriesAsync(seriesId, stoppingToken);
                    continue;
                }

                SetCurrent(_ => new Snapshot(null, ScanPhase.Searching, 0, 0, false, true));
                collect.Idle();
                await Wake.WaitAsync(IdleFallback, stoppingToken);
                SetCurrent(c => c with { Idle = false });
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

    /// <summary>Chapter files a chapter of their series reads from: what the scan covers.</summary>
    internal static IQueryable<ChapterFile> InScope(MakiDbContext db) =>
        db.ChapterFiles.IgnoreQueryFilters()
            .Where(f => db.Series.IgnoreQueryFilters().Any(s => s.Id == f.SeriesId && s.ArchivedAt == null))
            .Where(f => db.Chapters.IgnoreQueryFilters().Any(c => c.ChapterFileId == f.Id && c.SeriesId == f.SeriesId));

    /// <summary>Chapter files a chapter of their series reads from, with no current answer.</summary>
    internal static IQueryable<ChapterFile> Dirty(MakiDbContext db) =>
        InScope(db)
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

    /// <summary>One pass over a series. A series the pass could not settle is left out of the pick for an hour, so nothing spins.</summary>
    internal async Task ScanSeriesAsync(int seriesId, CancellationToken ct)
    {
        try
        {
            try
            {
                await PassAsync(seriesId, ct);
            }
            finally
            {
                SetCurrent(c => c with { Holding = false });
                ForgetProgress();
            }

            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            if (!await Dirty(db).AnyAsync(f => f.SeriesId == seriesId && f.ConversionQueuedAtUtc == null, ct))
            {
                return;
            }

            logger.LogDebug("Watermark scan left files of series {SeriesId} unsettled; trying it again in an hour", seriesId);
        }
        catch (ScanStoppedException)
        {
            SetCurrent(_ => new Snapshot(null, ScanPhase.Searching, 0, 0, false, false));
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
        var title = await db.Series.IgnoreQueryFilters().Where(s => s.Id == seriesId).Select(s => s.Title).FirstOrDefaultAsync(ct);
        SetCurrent(_ => new Snapshot(title, ScanPhase.Searching, 0, 0, false, false));
        var rows = await db.Chapters.IgnoreQueryFilters()
            .Where(c => c.SeriesId == seriesId && c.ChapterFileId != null)
            .Where(c => c.ChapterFile!.ConversionQueuedAtUtc == null)
            .Select(c => new { c.Id, FileId = c.ChapterFileId!.Value, c.ChapterFile!.Size, c.ChapterFile.DateAdded })
            .ToListAsync(ct);
        var firsts = rows.GroupBy(r => r.FileId).Select(g => g.OrderBy(r => r.Id).First()).ToList();
        var slices = await reader.SlicesAsync(firsts.Select(r => r.Id).ToList(), ct);
        var files = firsts
            .Where(r => slices.ContainsKey(r.Id))
            .Select(r => new FileSlice(r.FileId, r.Size, r.DateAdded, slices[r.Id]))
            .OrderByDescending(f => f.Added)
            .ToList();
        var unreadable = firsts.Where(r => !slices.ContainsKey(r.Id)).Select(r => (r.FileId, r.Size)).ToList();

        var stamps = await db.WatermarkStamps.IgnoreQueryFilters()
            .Where(s => s.SeriesId == seriesId && s.Version == Version)
            .ToListAsync(ct);
        var learning = await db.WatermarkLearnings.IgnoreQueryFilters().FirstOrDefaultAsync(l => l.SeriesId == seriesId, ct);
        var touched = new HashSet<string>();
        try
        {
            await LearnAndSearchAsync(db, seriesId, files, unreadable, stamps, learning, touched, ct);
        }
        finally
        {
            foreach (var path in touched)
            {
                DropScanned(path);
            }
        }
    }

    private async Task LearnAndSearchAsync(
        MakiDbContext db, int seriesId, List<FileSlice> files, List<(int FileId, long Size)> unreadable, List<WatermarkStamp> stamps, WatermarkLearning? learning,
        HashSet<string> touched, CancellationToken ct)
    {
        if (stamps.Count == 0 && files.Count > 0 && ShouldLearn(learning, files.Count, DateTime.UtcNow))
        {
            SetCurrent(c => c with { Phase = ScanPhase.Learning });
            stamps = await LearnAsync(db, seriesId, files, touched, ct);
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
                // Every file is searched again for the new stamps, and serves none of its old hits meanwhile.
                var scanned = db.WatermarkScans.IgnoreQueryFilters().Where(r => r.SeriesId == seriesId);
                var forgotten = await scanned.Select(r => r.ChapterFileId).ToListAsync(ct);
                await scanned.ExecuteDeleteAsync(ct);
                pages.Forget(forgotten);
                pages.ForgetTemplates();
            }
        }

        // Files that cannot be read get an empty answer, or they would keep the series due. Saved after
        // learning, whose reset would otherwise delete these too.
        foreach (var missing in unreadable)
        {
            await SaveAsync(db, seriesId, missing.FileId, missing.Size, [], ct);
        }

        var finders = stamps
            .Select(s => (Stamp: s, Template: WatermarkTemplate.Deserialize(s.Template)))
            .Where(s => s.Template is not null)
            .Select(s => (s.Stamp.Id, s.Template!, Finder: new WatermarkFinder(s.Template!)))
            .ToList();
        var current = await db.WatermarkScans.AsNoTracking().IgnoreQueryFilters()
            .Where(r => r.SeriesId == seriesId && r.Version == Version)
            .ToDictionaryAsync(r => r.ChapterFileId, ct);
        var due = files.Where(f => !(current.TryGetValue(f.FileId, out var row) && row.FileSize == f.Size)).ToList();
        bool Searched(FileSlice f) => finders.Count > 0 && !ComicFile.IsPdf(f.Slice.ArchivePath);

        // A file learning read that the search will not read again leaves the page cache now.
        var searchedNext = due.Where(Searched).Select(f => f.Slice.ArchivePath).ToHashSet();
        foreach (var path in touched.Where(p => !searchedNext.Contains(p)).ToList())
        {
            DropScanned(path);
            touched.Remove(path);
        }

        SetCurrent(c => c with { Phase = ScanPhase.Searching, File = 0, Files = due.Count });
        for (var n = 0; n < due.Count; n++)
        {
            var file = due[n];
            var at = n + 1;
            SetCurrent(c => c with { Phase = ScanPhase.Searching, File = at, Files = due.Count });

            List<(int Page, WatermarkPages.Hit Hit)> hits = [];
            if (Searched(file))
            {
                touched.Add(file.Slice.ArchivePath);
                hits = await FindAsync(file.Slice, finders, ct);
                DropScanned(file.Slice.ArchivePath);
                touched.Remove(file.Slice.ArchivePath);
            }

            await SaveAsync(db, seriesId, file.FileId, file.Size, hits, ct);
        }
    }

    /// <summary>Drops a scanned archive from the page cache unless a reader had a page of it lately.</summary>
    private void DropScanned(string path)
    {
        if (!archives.ReadWithin(path, PageConversionService.ReadingQuiet))
        {
            DropCache(path);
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
    private async Task<List<WatermarkStamp>> LearnAsync(
        MakiDbContext db, int seriesId, List<FileSlice> files, HashSet<string> touched, CancellationToken ct)
    {
        // The sample is a list of pages, not their bytes: each pass reads and decodes one page at a time.
        // Enumerated on a pool thread inside the learner, so the reads, the quiet checks and the image gate are waited on there.
        var sample = new List<(FileSlice File, int Page, int Width, int Height)>();
        var scratch = new WatermarkLearner.Scratch();

        // Nothing per page is kept across the next read: it may wait out heavier work, so discovery's
        // scratch arrays are let go first, and each page's bytes and native band buffer are dropped once scanned.
        IEnumerable<WatermarkBandedPage> Sampled()
        {
            long held = 0;
            foreach (var file in files.Where(f => !ComicFile.IsPdf(f.Slice.ArchivePath)).Take(SampleFiles))
            {
                touched.Add(file.Slice.ArchivePath);
                var count = file.Slice.Pages.Count;
                var step = Math.Max(1, count / SamplePages);
                var taken = 0;
                for (var i = 0; i < count && taken < SamplePages && held < MaxSampleBytes; i += step)
                {
                    var bytes = Read(file, i, scratch.Release);
                    if (bytes is null)
                    {
                        continue;
                    }

                    taken++;
                    held += bytes.Length;
                    if (Raster.TryNonJxlShape(bytes) is not { Width: >= 300, Height: >= 64 } shape)
                    {
                        bytes = null;
                        continue;
                    }

                    var pageBytes = bytes;
                    bytes = null;
                    var decoded = false;
                    WatermarkBandedPage? yielded = new(file.FileId, shape.Width, shape.Height, (bandHeight, overlap, onBand) =>
                    {
                        decoded = DecodeBands(pageBytes, shape.Width, shape.Height, bandHeight, overlap, onBand, ct);
                        return decoded;
                    });
                    yield return yielded;
                    yielded = null;
                    pageBytes = null!;
                    if (decoded)
                    {
                        sample.Add((file, i, shape.Width, shape.Height));
                    }
                }
            }
        }

        // The fit only looks at pages of its seed group's width, decoding only the union of columns
        // those seeds read into native memory so same-width seeds share one decode per sample page.
        IEnumerable<WatermarkColumnPage> Again(int pageWidth, int colLeft, int colRight)
        {
            foreach (var (file, i, width, height) in sample.Where(s => s.Width == pageWidth))
            {
                var bytes = Read(file, i, null);
                if (bytes is null)
                {
                    continue;
                }

                (NativeRaster Columns, int X, int Width, int Height)? strip;
                using (ImageWorkGate.HoldAsync(ImageWorkGate.Weigh(width, height), ct).GetAwaiter().GetResult())
                {
                    strip = DecodeColumns(bytes, colLeft, colRight, skipFormatCheck: true);
                }

                bytes = null;
                if (strip is { } s)
                {
                    yield return new WatermarkColumnPage(s.Width, s.Height, s.X, s.Columns.Width, s.Columns);
                }
            }
        }

        byte[]? Read(FileSlice file, int index, Action? beforeWait)
        {
            QuietAsync(ct, beforeWait).GetAwaiter().GetResult();
            try
            {
                return ReadAsync(file.Slice, index, ct).GetAwaiter().GetResult();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        var learned = new List<WatermarkStamp>();
        var seeds = await Task.Run(() => WatermarkLearner.Discover(Sampled(), scratch), ct);
        scratch.Release();
        var topSeeds = seeds.Take(2).ToList();
        var seedGroups = new List<(List<WatermarkSeed> Seeds, int ColLeft, int ColRight)>();
        foreach (var seed in topSeeds)
        {
            var (left, right) = WatermarkLearner.FitColumns(seed);
            var merged = false;
            for (var g = 0; g < seedGroups.Count; g++)
            {
                var grp = seedGroups[g];
                if (grp.Seeds[0].PageWidth != seed.PageWidth)
                {
                    continue;
                }

                // Only combine same-width seeds whose column strips overlap or nearly touch so a tall
                // strip never widens its decoded column buffer to span opposite sides of the page.
                var unionLeft = Math.Min(grp.ColLeft, left);
                var unionRight = Math.Max(grp.ColRight, right);
                var maxSingle = Math.Max(grp.ColRight - grp.ColLeft, right - left);
                if (unionRight - unionLeft <= maxSingle + 64)
                {
                    grp.Seeds.Add(seed);
                    seedGroups[g] = (grp.Seeds, unionLeft, unionRight);
                    merged = true;
                    break;
                }
            }

            if (!merged)
            {
                seedGroups.Add(([seed], left, right));
            }
        }

        foreach (var (group, colLeft, colRight) in seedGroups)
        {
            var pageWidth = group[0].PageWidth;
            var fits = await Task.Run(() => WatermarkLearner.Fit(Again(pageWidth, colLeft, colRight), group), ct);
            for (var idx = 0; idx < group.Count; idx++)
            {
                var seed = group[idx];
                var fit = fits[idx];
                if (fit.Template is not { } t)
                {
                    logger.LogInformation(
                        "Watermark in series {SeriesId} at x {X} not learned: {Reason} (seen alone on {Pages} pages, found on {Found}, {Flat} over a flat background)",
                        seriesId, seed.MarkX, fit.Reason, seed.Pages, fit.Found, fit.Flat);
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
        var pageCount = slice.Pages.Count;
        if (pageCount == 0)
        {
            return [];
        }

        var perPage = new List<WatermarkPages.Hit>?[pageCount];
        var parallelism = Math.Clamp(ImageWorkGate.Parallelism, 1, 2);
        if (parallelism == 1 || pageCount == 1)
        {
            for (var i = 0; i < pageCount; i++)
            {
                await QuietAsync(ct);
                if (await ReadAsync(slice, i, ct) is not { } bytes
                    || Raster.TryNonJxlShape(bytes) is not { Bands: 1 or 3, Width: >= 300, Height: >= 64 } shape
                    || !widths.Contains(shape.Width))
                {
                    continue;
                }

                perPage[i] = await ImageWorkGate.RunAsync(
                    () => Task.FromResult(FindCore(bytes, shape.Width, finders, skipFormatCheck: true)),
                    ImageWorkGate.Weigh(shape.Width, shape.Height), ct);
            }
        }
        else
        {
            await Parallel.ForAsync(0, pageCount, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct },
                async (i, token) =>
                {
                    await QuietAsync(token);
                    if (await ReadAsync(slice, i, token) is not { } bytes
                        || Raster.TryNonJxlShape(bytes) is not { Bands: 1 or 3, Width: >= 300, Height: >= 64 } shape
                        || !widths.Contains(shape.Width))
                    {
                        return;
                    }

                    perPage[i] = await ImageWorkGate.RunAsync(
                        () => Task.FromResult(FindCore(bytes, shape.Width, finders, skipFormatCheck: true)),
                        ImageWorkGate.Weigh(shape.Width, shape.Height), token);
                });
        }

        var hits = new List<(int Page, WatermarkPages.Hit Hit)>();
        for (var i = 0; i < pageCount; i++)
        {
            if (perPage[i] is { Count: > 0 } pageHits)
            {
                foreach (var h in pageHits)
                {
                    hits.Add((i, h));
                }
            }
        }

        return hits;
    }

    /// <summary>
    /// The stamps on one page. Only the columns this width's finders read are decoded into memory, so a
    /// tall strip costs its stamp column, not the whole page; the hits are the same as on the whole page.
    /// </summary>
    internal static List<WatermarkPages.Hit> Find(
        byte[] bytes, int width, List<(int Id, WatermarkTemplate Template, WatermarkFinder Finder)> finders) =>
        FindCore(bytes, width, finders, skipFormatCheck: false);

    private static List<WatermarkPages.Hit> FindCore(
        byte[] bytes, int width, List<(int Id, WatermarkTemplate Template, WatermarkFinder Finder)> finders, bool skipFormatCheck)
    {
        var hits = new List<WatermarkPages.Hit>();
        var fitting = finders.Where(f => f.Template.PageWidth == width).ToList();
        if (fitting.Count == 0
            || DecodeColumns(bytes, fitting.Min(f => f.Finder.ColumnsRead.Left), fitting.Max(f => f.Finder.ColumnsRead.Right), skipFormatCheck) is not { } page)
        {
            return hits;
        }

        var (r, x, w, h) = page;
        using (r)
        {
            foreach (var (id, t, finder) in fitting)
            {
                foreach (var hit in finder.Find(r.Span, w, h, x, r.Width))
                {
                    hits.Add(new WatermarkPages.Hit(id, hit.X - t.Mark.X, hit.Y - t.Mark.Y));
                }
            }
        }

        return hits;
    }

    /// <summary>Columns of a page in native memory, with the whole page's size, or null when unreadable or too small.</summary>
    private static (NativeRaster Columns, int X, int Width, int Height)? DecodeColumns(byte[] bytes, int left, int right, bool skipFormatCheck = false)
    {
        try
        {
            if (!skipFormatCheck && !Raster.IsSupportedRasterFormat(bytes))
            {
                return null;
            }

            var (columns, x, width, height) = Raster.DecodeColumnsNative(bytes, left, right);
            if (columns is null || width < 300 || height < 64)
            {
                columns?.Dispose();
                return null;
            }

            return (columns, x, width, height);
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
        {
            return null;
        }
    }

    internal static bool DecodeBands(
        byte[] bytes, int width, int height, int bandHeight, int overlap, Raster.BandAction onBand, CancellationToken ct)
    {
        var weight = ImageWorkGate.Weigh(width, height);
        Exception? callbackError = null;
        void GuardedOnBand(ReadOnlySpan<byte> rgb, int w, int h, int top, int rows)
        {
            try
            {
                onBand(rgb, w, h, top, rows);
            }
            catch (Exception ex)
            {
                callbackError = ex;
                throw;
            }
        }

        try
        {
            return Raster.DecodeBandsNative(
                bytes, bandHeight, overlap, GuardedOnBand, out _, out _, minWidth: 300, minHeight: 64,
                acquireGate: () => ImageWorkGate.HoldAsync(weight, ct).GetAwaiter().GetResult());
        }
        catch (Exception e) when (callbackError is null && e is not OperationCanceledException and not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>
    /// A page's bytes, null for a corrupt entry. Read unmarked, or every file the scan touches would hold
    /// its page conversion for the reading quiet.
    /// </summary>
    private async Task<byte[]?> ReadAsync(ReaderService.ChapterSlice slice, int index, CancellationToken ct)
    {
        try
        {
            await using var source = await archives.OpenPageUnmarkedAsync(slice.ArchivePath, slice.Pages[index], ct);
            return source is null ? null : await PooledStreams.ReadAllBytesAsync(source, "watermark-page", ct);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    internal Func<int> ResolveBrowserIdleMinutes { get; set; } = static () =>
        Jobs.BrowserIdleShutdownJob.Resolve(Environment.GetEnvironmentVariable(Jobs.BrowserIdleShutdownJob.IdleMinutesVariable));

    /// <summary>
    /// Whether to hold: a reader was served a page lately, or heavier work runs (an artifact build, a
    /// headless browser, page conversion, upscaling or the credit scan), the same signals the credit
    /// scan waits for, so decodes never stack on them.
    /// </summary>
    private bool Busy =>
        archives.SinceLastServed < ReadingQuiet || buildGate is { IsIdle: false } ||
        (browsers is { Running: > 0 } && ResolveBrowserIdleMinutes() > 0) || conversion?.Working is not null ||
        upscaleQueue is { HasForegroundWork: true } or { HasBackground: true } or { IsWorking: true } ||
        creditScan?.Current.Working is not null;

    /// <summary>
    /// Waits while <see cref="Busy"/>, polling so that turning the switch off ends the pass here even
    /// during a long build. <paramref name="beforeWait"/> runs before it waits.
    /// </summary>
    private async Task QuietAsync(CancellationToken ct, Action? beforeWait = null)
    {
        while (true)
        {
            if (!_enabled)
            {
                throw new ScanStoppedException();
            }

            if (!Busy)
            {
                SetCurrent(c => c.Holding ? c with { Holding = false } : c);
                return;
            }

            beforeWait?.Invoke();
            beforeWait = null;
            SetCurrent(c => c.Holding ? c : c with { Holding = true });
            await Task.Delay(QuietPoll, ct);
        }
    }

    private sealed class ScanStoppedException : Exception;
}
