using Maki.Core.Paths;
using Maki.Api.Configuration;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Images.Watermarks;
using Maki.Core.Io;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using NetVips;

namespace Maki.Api.Services.Watermarks;

/// <summary>
/// Finds the marks sites put on pages ahead of time, so pages are cleaned as they are served
/// (<see cref="WatermarkPages"/>). Off unless an admin turns it on (<see cref="SettingKeys.WatermarkRemoval"/>).
/// <para>
/// Every chapter file without a current answer is searched page by page (<see cref="IWatermarkNet"/>),
/// <see cref="WatermarkFilter"/> then decides over the whole file which finds are marks,
/// <see cref="WatermarkCopies"/> finds the copies that were missed, and from the copies each mark is worked
/// out by itself (<see cref="WatermarkCutouts"/>), so the art under it can be brought back. It runs one page
/// at a time and waits while anyone is served pages or heavier work runs.
/// </para>
/// </summary>
public sealed class WatermarkScanWorker(
    IServiceScopeFactory scopes, IAppSettings settings, WatermarkPages pages, IWatermarkNet net, ReaderArchiveCache archives,
    ILogger<WatermarkScanWorker> logger, Upscaling.UpscaleCache? upscaleCache = null,
    Upscaling.UpscaleQueue? upscaleQueue = null, Jobs.ArtifactBuildGate? buildGate = null,
    Maki.Sources.Common.HeadlessBrowserLauncher? browsers = null, PageConversionWorker? conversion = null,
    CreditScanWorker? creditScan = null, RewritingSeries? rewriting = null) : BackgroundService
{
    /// <summary>Bump when the detector or the filter changes what is found; every file is searched again.</summary>
    public const int Version = 3;

    /// <summary>Pages smaller than this are thumbnails. A strip's last page can be a few rows, with the end of a mark on them.</summary>
    internal const int MinWidth = 300;
    internal const int MinHeight = 16;

    /// <summary>The largest page at the detector's size, about 180 MB. Only strips under 768 px wide with over 78,000 rows at that size are left out.</summary>
    internal const long MaxWorkingPixels = 60_000_000;

    /// <summary>Memory for the surroundings of one file's finds. Finds past it are still found, but teach nothing.</summary>
    private const long MaxPatchBytes = 32 << 20;

    /// <summary>Two pages in a row are worked on together up to this size.</summary>
    private const long MaxAheadPixels = 10_000_000;

    internal static readonly TimeSpan ReadingQuiet = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan NetworkQuiet = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan IdleFallback = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan Backoff = TimeSpan.FromHours(1);
    private static readonly SemaphoreSlim Wake = new(0, 1);
    private static int _signals;
    private readonly SemaphoreSlim _switch = new(1, 1);
    private readonly SemaphoreSlim _counting = new(1, 1);

    private readonly Lock _sync = new();
    private readonly Dictionary<int, DateTime> _backoff = [];
    private volatile bool _enabled;
    private Snapshot _current = new(null, 0, 0, false, false);
    private readonly Counted _progress = new();
    private readonly Counted _marked = new();
    private int _generation;

    /// <summary>
    /// What the scan is doing now: the series in hand, how far it is in that series' files (<c>File</c> of
    /// <c>Files</c>, both 0 while it opens them), and whether it is waiting for readers or heavier work to
    /// go quiet. The last series stays until the next one is picked, so nothing blinks between them.
    /// <c>Idle</c>: nothing can be picked now; files left are in a series tried again later.
    /// </summary>
    public sealed record Snapshot(string? Series, int File, int Files, bool Holding, bool Idle);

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

    /// <summary>Chapter files the scan covers and how many of them have a current answer, as <see cref="CountAsync"/> counts.</summary>
    public Task<(int Searched, int Total)> ProgressAsync(CancellationToken ct) => CountAsync(
        _progress,
        async db =>
        {
            var total = await InScope(db).CountAsync(ct);
            var left = await Dirty(db).CountAsync(ct);
            return (Math.Max(0, total - left), total);
        },
        ct);

    /// <summary>Series and chapter files with a mark found, as <see cref="CountAsync"/> counts.</summary>
    public Task<(int Series, int Files)> MarkedAsync(CancellationToken ct) => CountAsync(
        _marked,
        async db =>
        {
            var marked = db.WatermarkScans.IgnoreQueryFilters().Where(r => r.Version == Version && r.Hits != "");
            return (await marked.Select(r => r.SeriesId).Distinct().CountAsync(ct), await marked.CountAsync(ct));
        },
        ct);

    /// <summary>
    /// Counts at most every 20 seconds and once at a time. A finished series or a new file makes the next read
    /// count again, and a count that started before either is not kept.
    /// </summary>
    private async Task<(int, int)> CountAsync(Counted kept, Func<MakiDbContext, Task<(int, int)>> count, CancellationToken ct)
    {
        if (Cached(kept) is { } hit)
        {
            return hit;
        }

        await _counting.WaitAsync(ct);
        try
        {
            if (Cached(kept) is { } counted)
            {
                return counted;
            }

            int generation;
            lock (_sync)
            {
                generation = Generation;
            }

            using var scope = scopes.CreateScope();
            var fresh = await count(scope.ServiceProvider.GetRequiredService<MakiDbContext>());
            lock (_sync)
            {
                if (Generation == generation)
                {
                    kept.Last = (DateTime.UtcNow, generation, fresh);
                }
            }

            return fresh;
        }
        finally
        {
            _counting.Release();
        }
    }

    private sealed class Counted
    {
        public (DateTime At, int Generation, (int, int) Counts)? Last { get; set; }
    }

    private int Generation => _generation + Volatile.Read(ref _signals);

    private (int, int)? Cached(Counted kept)
    {
        lock (_sync)
        {
            return kept.Last is { } last && last.Generation == Generation && DateTime.UtcNow - last.At < TimeSpan.FromSeconds(20)
                ? last.Counts
                : null;
        }
    }

    private void ForgetProgress()
    {
        lock (_sync)
        {
            _generation++;
        }
    }

    internal TimeSpan QuietPoll { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long the scan waits for other work before it lets go of the networks.</summary>
    internal TimeSpan HoldRelease { get; init; } = TimeSpan.FromSeconds(30);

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
            var was = pages.Enabled;
            if (enabled && !was)
            {
                await pages.ReloadAsync(ct);
            }

            await settings.SetAsync(SettingKeys.WatermarkRemoval, enabled ? "true" : "false", ct);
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

        // The networks go with the rest of a scan's memory, unless a reader has pages cleaned.
        using var collect = new DeferredCollect(() =>
        {
            net.ReleaseIfIdle(NetworkQuiet);
            NativeHeap.CollectAndTrim();
        }, NetworkQuiet);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                collect.Busy();
                if (_enabled && net.Available && await NextSeriesAsync(stoppingToken) is { } seriesId)
                {
                    collect.Worked();
                    await ScanSeriesAsync(seriesId, stoppingToken);
                    continue;
                }

                SetCurrent(_ => new Snapshot(null, 0, 0, false, true));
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

            held = [.. _backoff.Keys, .. rewriting?.Ids ?? []];
        }

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        return await Dirty(db)
            .Where(f => !held.Contains(f.SeriesId))
            .Where(f => db.Series.IgnoreQueryFilters().Any(s => s.Id == f.SeriesId && s.PendingImportLink == PendingImportLink.None))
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
            SetCurrent(_ => new Snapshot(null, 0, 0, false, false));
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
        var series = await db.Series.IgnoreQueryFilters().Where(s => s.Id == seriesId)
            .Select(s => new { s.Title, Root = s.RootFolder!.Path }).FirstOrDefaultAsync(ct);
        SetCurrent(_ => new Snapshot(series?.Title, 0, 0, false, false));
        if (series?.Root is not { } root || !await RootAvailability.IsOnlineAsync(root, holdsFiles: true, ct))
        {
            return;
        }

        var rows = await db.Chapters.IgnoreQueryFilters()
            .Where(c => c.SeriesId == seriesId && c.ChapterFileId != null)
            .Where(c => c.ChapterFile!.ConversionQueuedAtUtc == null)
            .Select(c => new { c.Id, FileId = c.ChapterFileId!.Value, c.ChapterFile!.Size, c.ChapterFile.DateAdded, c.ChapterFile.RelativePath })
            .ToListAsync(ct);
        var current = await db.WatermarkScans.AsNoTracking().IgnoreQueryFilters()
            .Where(r => r.SeriesId == seriesId && r.Version == Version)
            .Select(r => new { r.ChapterFileId, r.FileSize })
            .ToDictionaryAsync(r => r.ChapterFileId, r => r.FileSize, ct);
        var firsts = rows.GroupBy(r => r.FileId).Select(g => g.OrderBy(r => r.Id).First())
            .Where(r => !(current.TryGetValue(r.FileId, out var size) && size == r.Size))
            .ToList();
        var slices = await reader.SlicesAsync(firsts.Select(r => r.Id).ToList(), ct);
        var due = firsts
            .Where(r => slices.ContainsKey(r.Id))
            .Select(r => new FileSlice(r.FileId, r.Size, r.DateAdded, slices[r.Id]))
            .OrderByDescending(f => f.Added)
            .ToList();

        // Files that cannot be read get an empty answer, or they would keep the series due. One that is not there has no
        // answer: its share may have gone since the check above, and an empty one would stand when it is back.
        foreach (var unreadable in firsts.Where(r => !slices.ContainsKey(r.Id)))
        {
            if (LibraryPaths.Resolve(root, unreadable.RelativePath) is not { } path || File.Exists(path))
            {
                await SaveAsync(db, seriesId, unreadable.FileId, unreadable.Size, [], [], ct);
            }
        }

        for (var n = 0; n < due.Count; n++)
        {
            var file = due[n];
            var at = n + 1;
            SetCurrent(c => c with { File = at, Files = due.Count });
            List<WatermarkHit> marks = [];
            List<WatermarkInk> inks = [];
            if (!ComicFile.IsPdf(file.Slice.ArchivePath))
            {
                try
                {
                    marks = await MarksAsync(file.Slice, ct);
                    (marks, inks) = await LearnAsync(file.Slice, marks, ct);
                }
                catch (Exception e) when (e is not (OperationCanceledException or ScanStoppedException or IOException or UnauthorizedAccessException))
                {
                    // Stays due, so the series is tried again later; the files after it are not held up.
                    logger.LogWarning(e, "Could not search {Archive} for watermarks", file.Slice.ArchivePath);
                    continue;
                }
                finally
                {
                    DropScanned(file.Slice.ArchivePath);
                }

                if (!net.Available)
                {
                    // The detector is missing or broken, so this is no answer.
                    throw new ScanStoppedException();
                }
            }

            await SaveAsync(db, seriesId, file.FileId, file.Size, marks, inks, ct);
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

    private async Task SaveAsync(MakiDbContext db, int seriesId, int fileId, long size, List<WatermarkHit> marks, List<WatermarkInk> inks, CancellationToken ct)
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
        row.Hits = WatermarkPages.Format(marks);
        row.Inks = inks.Count > 0 ? WatermarkInk.Pack(inks) : null;
        row.ScannedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        // One context serves the whole series, and would hold every file's marks until its end.
        db.Entry(row).State = EntityState.Detached;
        pages.Update(row);
        if ((hadHits || marks.Count > 0) && _enabled && upscaleCache is not null)
        {
            await upscaleCache.RemoveFilesAsync([fileId], ct);
        }
    }

    /// <summary>
    /// The marks of a file. Every page is shown to the detector, and only a file in which a mark repeats is
    /// then read a second time, for the copies the detector missed.
    /// </summary>
    private async Task<List<WatermarkHit>> MarksAsync(ReaderService.ChapterSlice slice, CancellationToken ct)
    {
        var seen = new List<WatermarkSeen>();
        long patches = 0;
        await PagesAheadAsync(
            slice,
            async (page, bytes, width, height) =>
                (await net.FindAsync(bytes, width, height, ct)).ConvertAll(f => new WatermarkSeen(page, width, height, f)),
            finds =>
            {
                foreach (var find in finds)
                {
                    patches += find.Find.Patch?.Grey.Length ?? 0;
                    seen.Add(patches > MaxPatchBytes ? find with { Find = find.Find with { Patch = null } } : find);
                }
            },
            ct);
        var kept = WatermarkFilter.Keep(seen);
        var copies = WatermarkCopies.Learn(seen, kept);
        if (copies.Any)
        {
            seen.Clear();
            try
            {
                await PagesAheadAsync(
                    slice,
                    async (page, bytes, width, height) =>
                    {
                        await net.LookAgainAsync(copies, page, bytes, width, height, ct);
                        return true;
                    },
                    _ => { },
                    ct);
            }
            finally
            {
                copies.Release();
            }
        }

        return WatermarkCopies.Merge(kept, copies.Found());
    }

    /// <summary>
    /// Works out the marks that repeat by themselves, from some of the pages they are on. Their hits then name
    /// the mark and cover all of it, since a mark can be larger than what was found of it.
    /// </summary>
    private async Task<(List<WatermarkHit> Marks, List<WatermarkInk> Inks)> LearnAsync(ReaderService.ChapterSlice slice, List<WatermarkHit> marks, CancellationToken ct)
    {
        var votes = new WatermarkVotes();
        var repeats = WatermarkCopies.Repeats(marks).ConvertAll(r => (r.Mark, Cut: new WatermarkCutouts(r)));
        if (repeats.Count > 0)
        {
            await EachPageAsync(slice, async (page, bytes, width, height) =>
            {
                using var raster = await ImageWorkGate.RunAsync(
                    () => Task.FromResult(Raster.DecodeNative(bytes)), ImageWorkGate.Weigh(width, height), ct);
                var here = repeats.FindAll(r => r.Cut.Pages.Contains(page));
                here.ForEach(r => r.Cut.Add(page, raster));
                foreach (var hit in marks.Where(m => m.Page == page && here.Exists(r => r.Mark == m.Mark)))
                {
                    votes.Add(hit, net.Sure(raster, hit.Box));
                }
            }, ct, repeats.SelectMany(r => r.Cut.Pages).ToHashSet());
        }

        // What the comic itself repeats is not worth learning, and backs up nothing else.
        var art = votes.Art();
        marks = marks.FindAll(m => !art.Contains(m.Mark));
        var cutouts = repeats.FindAll(r => !art.Contains(r.Mark)).ConvertAll(r => r.Cut);

        // From here a hit's number is its place among the marks that could be worked out.
        var named = marks.ConvertAll(m => m with { Mark = -1 });
        var inks = new List<WatermarkInk>();
        var known = new List<WatermarkCutouts>();
        foreach (var cut in cutouts)
        {
            await QuietAsync(ct);
            if (net.Learn(cut, ct) is { } mark)
            {
                for (var i = 0; i < marks.Count; i++)
                {
                    named[i] = cut.Name(marks[i], inks.Count, mark) ?? named[i];
                }

                inks.Add(mark.Ink);
                known.Add(cut);
            }
        }

        // The rest may be one of them that the search for copies did not take for one, a copy may have a size of its own,
        // and the detector may have missed some. What is none of them has to look like a mark at every size. The second time round is for a mark that
        // goes on on the page before one found the first time.
        var pages = named.Where(m => m.Mark < 0 || inks.Count > 0).Select(m => m.Page).ToHashSet();
        pages.UnionWith(WatermarkPlaces.Pages(named, inks, slice.Pages.Count));
        for (var look = 0; look < 2 && pages.Count > 0; look++)
        {
            await EachPageAsync(slice, async (page, bytes, width, height) =>
            {
                using var raster = await ImageWorkGate.RunAsync(
                    () => Task.FromResult(Raster.DecodeNative(bytes)), ImageWorkGate.Weigh(width, height), ct);
                WatermarkCutouts.Recognise(named, page, raster, known, inks);
                WatermarkPlaces.Look(named, page, raster, inks, slice.Pages.Count);
                foreach (var hit in named.FindAll(m => m.Page == page && m.Mark < 0))
                {
                    var sure = net.Sure(raster, hit.Box);
                    votes.Add(hit, sure);
                    if (sure < WatermarkFilter.Sure && !WatermarkFilter.IsInPlace(hit, marks))
                    {
                        named.Remove(hit);
                    }
                }
            }, ct, pages);
            pages = WatermarkPlaces.Pages(named, inks, slice.Pages.Count, onlyCut: true);
        }

        return (named.FindAll(m => m.Mark >= 0 || !votes.IsArt(m, named)), inks);
    }

    private async Task EachPageAsync(ReaderService.ChapterSlice slice, Func<int, byte[], int, int, Task> look, CancellationToken ct, HashSet<int>? only = null)
    {
        for (var i = 0; i < slice.Pages.Count; i++)
        {
            if (only?.Contains(i) == false)
            {
                continue;
            }

            if (await OpenAsync(slice, i, ct) is var (bytes, width, height))
            {
                try
                {
                    await look(i, bytes, width, height);
                }
                catch (VipsException e)
                {
                    logger.LogDebug(e, "Could not decode page {Page} of {Archive}", i, slice.ArchivePath);
                }
            }
        }
    }

    /// <summary>
    /// Goes over every page with the next one on its way: that is read and decoded while a network or a search works on
    /// this one. A tall strip has the memory to itself. What comes of the pages is taken in their order.
    /// </summary>
    private async Task PagesAheadAsync<T>(ReaderService.ChapterSlice slice, Func<int, byte[], int, int, Task<T>> look, Action<T> take, CancellationToken ct)
    {
        Task<(bool, T?)>? before = null;
        var pixels = 0L;
        try
        {
            for (var i = 0; i < slice.Pages.Count; i++)
            {
                if (await OpenAsync(slice, i, ct) is not var (bytes, width, height))
                {
                    continue;
                }

                var (page, size) = (i, (long)width * height);
                if (pixels + size > MaxAheadPixels)
                {
                    (before, var alone) = (null, before);
                    await TakeAsync(alone);
                }

                (before, var last) = (Task.Run(() => LookAsync(page, bytes, width, height), ct), before);
                pixels = size;
                await TakeAsync(last);
            }

            (before, var end) = (null, before);
            await TakeAsync(end);
        }
        finally
        {
            // Stopped on the way: the page that is still out ends before its file is let go.
            if (before is not null)
            {
                await ((Task)before).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        async Task<(bool, T?)> LookAsync(int page, byte[] bytes, int width, int height)
        {
            try
            {
                return (true, await look(page, bytes, width, height));
            }
            catch (VipsException e)
            {
                logger.LogDebug(e, "Could not decode page {Page} of {Archive}", page, slice.ArchivePath);
                return (false, default);
            }
        }

        async Task TakeAsync(Task<(bool, T?)>? done)
        {
            if (done is not null && await done is (true, { } found))
            {
                take(found);
            }
        }
    }

    /// <summary>A page's bytes and size once nothing more urgent runs, null for one that is not searched.</summary>
    private async Task<(byte[] Bytes, int Width, int Height)?> OpenAsync(ReaderService.ChapterSlice slice, int index, CancellationToken ct)
    {
        await QuietAsync(ct);

        // A read failure throws, so the file is not saved as searched; the series is tried again later.
        return await ReadAsync(slice, index, ct) is { } bytes
            && Raster.TryPageShape(bytes) is { Bands: 1 or 3, Width: >= MinWidth, Height: >= MinHeight } shape
            && (long)shape.Width * shape.Height <= ArchiveHealthAnalyzer.MaxPixels
            && WatermarkCopies.WorkingPixels(shape.Width, shape.Height) <= MaxWorkingPixels
            // Taking a mark off would leave one still picture.
            && !ImageCodec.IsAnimated(bytes)
                ? (bytes, shape.Width, shape.Height)
                : null;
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
    /// during a long build. A wait that lasts gives the networks back, once: a reader may be using them too,
    /// and those in use lately stay.
    /// </summary>
    private async Task QuietAsync(CancellationToken ct)
    {
        long? since = Environment.TickCount64;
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

            SetCurrent(c => c.Holding ? c : c with { Holding = true });
            if (since is { } held && Environment.TickCount64 - held >= HoldRelease.TotalMilliseconds)
            {
                since = null;
                if (net.ReleaseIfIdle(HoldRelease))
                {
                    NativeHeap.CollectAndTrim();
                }
            }

            await Task.Delay(QuietPoll, ct);
        }
    }

    private sealed class ScanStoppedException : Exception;
}
