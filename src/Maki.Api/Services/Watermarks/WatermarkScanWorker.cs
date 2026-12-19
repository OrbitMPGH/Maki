using Maki.Core.Images;
using Maki.Core.Images.Watermarks;
using Maki.Core.Reading;

namespace Maki.Api.Services.Watermarks;

// Learns each series' translucent aggregator stamps and locates them per page ahead of time for WatermarkPages.
public sealed class WatermarkScanWorker(
    IServiceScopeFactory scopes, IAppSettings settings, WatermarkPages pages, ReaderArchiveCache archives,
    ILogger<WatermarkScanWorker> logger, Upscaling.UpscaleCache? upscaleCache = null,
    Upscaling.UpscaleQueue? upscaleQueue = null, Jobs.ArtifactBuildGate? buildGate = null,
    Maki.Sources.Common.HeadlessBrowserLauncher? browsers = null, PageConversionWorker? conversion = null,
    CreditScanWorker? creditScan = null) : BackgroundService
{
    public const int Version = 2;
    internal const int SampleFiles = 8, SamplePages = 24, RetryFiles = 3;
    internal const float MaxOpacity = 0.85f;
    internal const long MaxSampleBytes = 192L * 1024 * 1024;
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

    public enum ScanPhase { Learning, Searching }

    public sealed record Snapshot(string? Series, ScanPhase Phase, int File, int Files, bool Holding, bool Idle);

    public Snapshot Current { get { lock (_sync) return _current; } }
    public bool Enabled => _enabled;
    internal TimeSpan QuietPoll { get; set; } = TimeSpan.FromSeconds(2);
    internal Action<string> DropCache { get; init; } = PageCache.DropAfterScan;
    internal Func<int> ResolveBrowserIdleMinutes { get; set; } = static () =>
        BrowserIdleShutdownJob.Resolve(Environment.GetEnvironmentVariable(BrowserIdleShutdownJob.IdleMinutesVariable));

    private int Generation => _generation + Volatile.Read(ref _signals);

    private void SetCurrent(Func<Snapshot, Snapshot> change) { lock (_sync) _current = change(_current); }

    public async Task<(int Searched, int Total)> ProgressAsync(CancellationToken ct)
    {
        if (Cached() is { } hit) return hit;

        await _counting.WaitAsync(ct);
        try
        {
            if (Cached() is { } counted) return counted;

            int generation;
            lock (_sync) generation = Generation;

            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var total = await InScope(db).CountAsync(ct);
            var searched = Math.Max(0, total - await Dirty(db).CountAsync(ct));
            lock (_sync)
                if (Generation == generation) _progress = (DateTime.UtcNow, generation, searched, total);

            return (searched, total);
        }
        finally { _counting.Release(); }
    }

    private (int, int)? Cached()
    {
        lock (_sync)
            return _progress is { } c && c.Generation == Generation && DateTime.UtcNow - c.At < TimeSpan.FromSeconds(20)
                ? (c.Searched, c.Total) : null;
    }

    private void ForgetProgress() { lock (_sync) { _generation++; _progress = null; } }

    public static void Signal()
    {
        Interlocked.Increment(ref _signals);
        try { Wake.Release(); } catch (SemaphoreFullException) { }
    }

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
                    .Where(r => r.Hits != "").Select(r => r.ChapterFileId).ToListAsync(CancellationToken.None);
                await upscaleCache.RemoveFilesAsync(marked, CancellationToken.None);
            }
        }
        finally { _switch.Release(); }

        if (enabled) Signal();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _enabled = await settings.GetAsync(SettingKeys.WatermarkRemoval, stoppingToken) == "true";
            await Task.Delay(StartDelay, stoppingToken);
        }
        catch (OperationCanceledException) { return; }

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
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                logger.LogError(e, "Watermark scan failed");
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
        }
    }

    internal static IQueryable<ChapterFile> InScope(MakiDbContext db) =>
        db.ChapterFiles.IgnoreQueryFilters()
            .Where(f => db.Series.IgnoreQueryFilters().Any(s => s.Id == f.SeriesId && s.ArchivedAt == null))
            .Where(f => db.Chapters.IgnoreQueryFilters().Any(c => c.ChapterFileId == f.Id && c.SeriesId == f.SeriesId));

    internal static IQueryable<ChapterFile> Dirty(MakiDbContext db) =>
        InScope(db).Where(f => !db.WatermarkScans.IgnoreQueryFilters()
            .Any(r => r.ChapterFileId == f.Id && r.FileSize == f.Size && r.Version == Version));

    internal async Task<int?> NextSeriesAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        List<int> held;
        lock (_sync)
        {
            foreach (var (id, until) in _backoff.ToList())
                if (until < now) _backoff.Remove(id);
            held = [.. _backoff.Keys];
        }

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        return await Dirty(db)
            .Where(f => !held.Contains(f.SeriesId) && f.ConversionQueuedAtUtc == null)
            .Where(f => !db.DownloadQueue.Any(q => q.SeriesId == f.SeriesId && q.ActiveChapterId != null && q.Status != QueueStatus.Waiting))
            .OrderByDescending(f => f.DateAdded)
            .Select(f => (int?)f.SeriesId)
            .FirstOrDefaultAsync(ct);
    }

    internal async Task ScanSeriesAsync(int seriesId, CancellationToken ct)
    {
        try
        {
            try { await PassAsync(seriesId, ct); }
            finally { SetCurrent(c => c with { Holding = false }); ForgetProgress(); }

            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            if (!await Dirty(db).AnyAsync(f => f.SeriesId == seriesId && f.ConversionQueuedAtUtc == null, ct)) return;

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

        lock (_sync) _backoff[seriesId] = DateTime.UtcNow + Backoff;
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
            .Where(c => c.SeriesId == seriesId && c.ChapterFileId != null && c.ChapterFile!.ConversionQueuedAtUtc == null)
            .Select(c => new { c.Id, FileId = c.ChapterFileId!.Value, c.ChapterFile!.Size, c.ChapterFile.DateAdded })
            .ToListAsync(ct);
        var firsts = rows.GroupBy(r => r.FileId).Select(g => g.OrderBy(r => r.Id).First()).ToList();
        var slices = await reader.SlicesAsync(firsts.Select(r => r.Id).ToList(), ct);
        var files = firsts.Where(r => slices.ContainsKey(r.Id))
            .Select(r => new FileSlice(r.FileId, r.Size, r.DateAdded, slices[r.Id]))
            .OrderByDescending(f => f.Added).ToList();
        var unreadable = firsts.Where(r => !slices.ContainsKey(r.Id)).Select(r => (r.FileId, r.Size)).ToList();

        var stamps = await db.WatermarkStamps.IgnoreQueryFilters()
            .Where(s => s.SeriesId == seriesId && s.Version == Version).ToListAsync(ct);
        var learning = await db.WatermarkLearnings.IgnoreQueryFilters().FirstOrDefaultAsync(l => l.SeriesId == seriesId, ct);
        var touched = new HashSet<string>();
        try { await LearnAndSearchAsync(db, seriesId, files, unreadable, stamps, learning, touched, ct); }
        finally { foreach (var path in touched) DropScanned(path); }
    }

    private async Task LearnAndSearchAsync(
        MakiDbContext db, int seriesId, List<FileSlice> files, List<(int FileId, long Size)> unreadable,
        List<WatermarkStamp> stamps, WatermarkLearning? learning, HashSet<string> touched, CancellationToken ct)
    {
        if (stamps.Count == 0 && files.Count > 0 && ShouldLearn(learning, files.Count, DateTime.UtcNow))
        {
            SetCurrent(c => c with { Phase = ScanPhase.Learning });
            stamps = await LearnAsync(db, seriesId, files, touched, ct);
            if (learning is null) db.WatermarkLearnings.Add(learning = new WatermarkLearning { SeriesId = seriesId });
            (learning.TriedAtUtc, learning.Files, learning.Version) = (DateTime.UtcNow, files.Count, Version);
            await db.SaveChangesAsync(ct);
            if (stamps.Count > 0)
            {
                var scanned = db.WatermarkScans.IgnoreQueryFilters().Where(r => r.SeriesId == seriesId);
                var forgotten = await scanned.Select(r => r.ChapterFileId).ToListAsync(ct);
                await scanned.ExecuteDeleteAsync(ct);
                pages.Forget(forgotten);
                pages.ForgetTemplates();
            }
        }

        // Save unreadable files after learning so learning's reset does not wipe them.
        foreach (var (fileId, size) in unreadable) await SaveAsync(db, seriesId, fileId, size, [], ct);

        var finders = stamps
            .Select(s => (Stamp: s, Template: WatermarkTemplate.Deserialize(s.Template)))
            .Where(s => s.Template is not null)
            .Select(s => (s.Stamp.Id, s.Template!, Finder: new WatermarkFinder(s.Template!))).ToList();
        var current = await db.WatermarkScans.AsNoTracking().IgnoreQueryFilters()
            .Where(r => r.SeriesId == seriesId && r.Version == Version)
            .ToDictionaryAsync(r => r.ChapterFileId, ct);
        var due = files.Where(f => !(current.TryGetValue(f.FileId, out var row) && row.FileSize == f.Size)).ToList();
        bool Searched(FileSlice f) => finders.Count > 0 && !ComicFile.IsPdf(f.Slice.ArchivePath);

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

    private void DropScanned(string path)
    {
        if (!archives.ReadWithin(path, PageConversionService.ReadingQuiet)) DropCache(path);
    }

    internal static bool ShouldLearn(WatermarkLearning? learning, int files, DateTime now) =>
        learning is null || learning.Version != Version || files >= learning.Files + RetryFiles || now - learning.TriedAtUtc > RetryAge;

    private async Task SaveAsync(
        MakiDbContext db, int seriesId, int fileId, long size, List<(int Page, WatermarkPages.Hit Hit)> hits, CancellationToken ct)
    {
        var row = await db.WatermarkScans.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.ChapterFileId == fileId, ct);
        var hadHits = row is { Hits.Length: > 0 };
        if (row is null) db.WatermarkScans.Add(row = new WatermarkScan { ChapterFileId = fileId });

        row.SeriesId = seriesId;
        row.FileSize = size;
        row.Version = Version;
        row.Hits = WatermarkPages.Format(hits);
        row.ScannedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        pages.Update(row);
        if ((hadHits || hits.Count > 0) && _enabled && upscaleCache is not null)
            await upscaleCache.RemoveFilesAsync([fileId], ct);
    }

    private async Task<List<WatermarkStamp>> LearnAsync(
        MakiDbContext db, int seriesId, List<FileSlice> files, HashSet<string> touched, CancellationToken ct)
    {
        var sample = new List<(FileSlice File, int Page, int Width, int Height)>();
        var scratch = new WatermarkLearner.Scratch();

        // Release scratch and page bytes before each wait so memory never accumulates across quiet pauses.
        IEnumerable<WatermarkBandedPage> Sampled()
        {
            long held = 0;
            foreach (var file in files.Where(f => !ComicFile.IsPdf(f.Slice.ArchivePath)).Take(SampleFiles))
            {
                touched.Add(file.Slice.ArchivePath);
                var count = file.Slice.Pages.Count;
                var step = Math.Max(1, count / SamplePages);
                for (int i = 0, taken = 0; i < count && taken < SamplePages && held < MaxSampleBytes; i += step)
                {
                    var bytes = Read(file, i, scratch.Release);
                    if (bytes is null) continue;

                    taken++;
                    held += bytes.Length;
                    if (Raster.TryNonJxlShape(bytes) is not { Width: >= 300, Height: >= 64 } shape) { bytes = null; continue; }

                    var pageBytes = bytes;
                    bytes = null;
                    var decoded = false;
                    WatermarkBandedPage? yielded = new(file.FileId, shape.Width, shape.Height, (bandHeight, overlap, onBand) =>
                        decoded = DecodeBands(pageBytes, shape.Width, shape.Height, bandHeight, overlap, onBand, ct));
                    yield return yielded;
                    yielded = null;
                    pageBytes = null!;
                    if (decoded) sample.Add((file, i, shape.Width, shape.Height));
                }
            }
        }

        IEnumerable<WatermarkColumnPage> Again(int pageWidth, int colLeft, int colRight)
        {
            foreach (var (file, i, width, height) in sample.Where(s => s.Width == pageWidth))
            {
                var bytes = Read(file, i, null);
                if (bytes is null) continue;

                (NativeRaster Columns, int X, int Width, int Height)? strip;
                using (ImageWorkGate.HoldAsync(ImageWorkGate.Weigh(width, height), ct).GetAwaiter().GetResult())
                    strip = DecodeColumns(bytes, colLeft, colRight, skipFormatCheck: true);

                bytes = null;
                if (strip is { } s) yield return new WatermarkColumnPage(s.Width, s.Height, s.X, s.Columns.Width, s.Columns);
            }
        }

        byte[]? Read(FileSlice file, int index, Action? beforeWait)
        {
            QuietAsync(ct, beforeWait).GetAwaiter().GetResult();
            try { return ReadAsync(file.Slice, index, ct).GetAwaiter().GetResult(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }

        var learned = new List<WatermarkStamp>();
        var seeds = await Task.Run(() => WatermarkLearner.Discover(Sampled(), scratch), ct);
        scratch.Release();

        var seedGroups = new List<(List<WatermarkSeed> Seeds, int ColLeft, int ColRight)>();
        foreach (var seed in seeds.Take(2))
        {
            var (left, right) = WatermarkLearner.FitColumns(seed);
            var merged = false;
            for (var g = 0; g < seedGroups.Count; g++)
            {
                var grp = seedGroups[g];
                if (grp.Seeds[0].PageWidth != seed.PageWidth) continue;

                // Only merge same-width seeds whose column strips overlap or sit within 64 px.
                var unionLeft = Math.Min(grp.ColLeft, left);
                var unionRight = Math.Max(grp.ColRight, right);
                if (unionRight - unionLeft <= Math.Max(grp.ColRight - grp.ColLeft, right - left) + 64)
                {
                    grp.Seeds.Add(seed);
                    seedGroups[g] = (grp.Seeds, unionLeft, unionRight);
                    merged = true;
                    break;
                }
            }

            if (!merged) seedGroups.Add(([seed], left, right));
        }

        foreach (var (group, colLeft, colRight) in seedGroups)
        {
            var fits = await Task.Run(() => WatermarkLearner.Fit(Again(group[0].PageWidth, colLeft, colRight), group), ct);
            for (var idx = 0; idx < group.Count; idx++)
            {
                var (seed, fit) = (group[idx], fits[idx]);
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
                    SeriesId = seriesId, PageWidth = t.PageWidth, Template = t.Serialize(),
                    Pages = seed.Pages, LearnedAtUtc = DateTime.UtcNow, Version = Version,
                };
                db.WatermarkStamps.Add(stamp);
                learned.Add(stamp);
                logger.LogInformation(
                    "Learned a watermark in series {SeriesId}: {Width}x{Height} at x {X} on pages {PageWidth} wide, seen alone on {Pages} pages",
                    seriesId, t.Mark.Width, t.Mark.Height, t.Left + t.Mark.X, t.PageWidth, seed.Pages);
            }
        }

        if (learned.Count > 0) await db.SaveChangesAsync(ct);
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
            // Read failures throw so the file is not recorded as searched.
            if (await ReadAsync(slice, i, ct) is not { } bytes
                || Raster.TryNonJxlShape(bytes) is not { Bands: 1 or 3, Width: >= 300, Height: >= 64 } shape
                || !widths.Contains(shape.Width))
                continue;

            var found = await ImageWorkGate.RunAsync(
                () => Task.FromResult(FindCore(bytes, shape.Width, finders, skipFormatCheck: true)),
                ImageWorkGate.Weigh(shape.Width, shape.Height), ct);
            hits.AddRange(found.Select(h => (i, h)));
        }

        return hits;
    }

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
            return hits;

        var (r, x, w, h) = page;
        using (r)
            foreach (var (id, t, finder) in fitting)
                foreach (var hit in finder.Find(r.Span, w, h, x, r.Width))
                    hits.Add(new WatermarkPages.Hit(id, hit.X - t.Mark.X, hit.Y - t.Mark.Y));
        return hits;
    }

    private static (NativeRaster Columns, int X, int Width, int Height)? DecodeColumns(byte[] bytes, int left, int right, bool skipFormatCheck = false)
    {
        try
        {
            if (!skipFormatCheck && !Raster.IsSupportedRasterFormat(bytes)) return null;
            var (columns, x, width, height) = Raster.DecodeColumnsNative(bytes, left, right);
            if (columns is null || width < 300 || height < 64) { columns?.Dispose(); return null; }
            return (columns, x, width, height);
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException) { return null; }
    }

    internal static bool DecodeBands(
        byte[] bytes, int width, int height, int bandHeight, int overlap, Raster.BandAction onBand, CancellationToken ct)
    {
        var weight = ImageWorkGate.Weigh(width, height);
        Exception? callbackError = null;
        void GuardedOnBand(ReadOnlySpan<byte> rgb, int w, int h, int top, int rows)
        {
            try { onBand(rgb, w, h, top, rows); }
            catch (Exception ex) { callbackError = ex; throw; }
        }

        try
        {
            return Raster.DecodeBandsNative(
                bytes, bandHeight, overlap, GuardedOnBand, out _, out _, minWidth: 300, minHeight: 64,
                acquireGate: () => ImageWorkGate.HoldAsync(weight, ct).GetAwaiter().GetResult());
        }
        catch (Exception e) when (callbackError is null && e is not OperationCanceledException and not OutOfMemoryException) { return false; }
    }

    // Read unmarked so scanning does not hold page conversion for the reading quiet window.
    private async Task<byte[]?> ReadAsync(ReaderService.ChapterSlice slice, int index, CancellationToken ct)
    {
        try
        {
            await using var source = await archives.OpenPageUnmarkedAsync(slice.ArchivePath, slice.Pages[index], ct);
            return source is null ? null : await PooledStreams.ReadAllBytesAsync(source, "watermark-page", ct);
        }
        catch (InvalidDataException) { return null; }
    }

    private bool Busy =>
        archives.SinceLastServed < ReadingQuiet || buildGate is { IsIdle: false } ||
        (browsers is { Running: > 0 } && ResolveBrowserIdleMinutes() > 0) || conversion?.Working is not null ||
        upscaleQueue is { HasForegroundWork: true } or { HasBackground: true } or { IsWorking: true } ||
        creditScan?.Current.Working is not null;

    private async Task QuietAsync(CancellationToken ct, Action? beforeWait = null)
    {
        while (true)
        {
            if (!_enabled) throw new ScanStoppedException();
            if (!Busy) { SetCurrent(c => c.Holding ? c with { Holding = false } : c); return; }

            beforeWait?.Invoke();
            beforeWait = null;
            SetCurrent(c => c.Holding ? c : c with { Holding = true });
            await Task.Delay(QuietPoll, ct);
        }
    }

    private sealed class ScanStoppedException : Exception;
}
