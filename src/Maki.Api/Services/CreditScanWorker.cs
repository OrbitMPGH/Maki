using Maki.Api.Services.Ocr;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Io;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Finds every chapter's credit pages ahead of time, so the reader opens with them already left out
/// (<see cref="CreditStore"/>). Nothing here holds up an import or a read: it runs one chapter at a
/// time with one decode, after downloads and imports have finished, and waits while anyone is being
/// served pages or a heavy artifact build runs.
/// <para>
/// The unit is a series in one language, in reading order, so each chapter's neighbours were just
/// decoded. A series is due when a chapter with a file has no current answer (a new or replaced file,
/// a version bump, a failure a day old); its pass then also searches again every chapter whose
/// neighbours changed. Series read in the last two weeks come first, from the chapter after the last
/// one read, then series with new files, then the rest, series marked Reading first. A series with a
/// download in flight, an import link pending or a file queued for conversion waits, so a volume
/// download is searched once, whole.
/// </para>
/// <para>
/// Volumes are left out unless they are a scanlation pack: a volume file, or a chapter cut from one,
/// is only searched once the text on some volume file's first or last pages in its series reads as a
/// scanlator's (<see cref="ReaderCreditsCache.ProbeAsync"/>). Published volumes carry no credits, and
/// a volume download is where most of the work would be.
/// </para>
/// <para>
/// Off unless an admin turns it on (<see cref="SettingKeys.CreditScanEnabled"/>, <see cref="SetEnabled"/>).
/// </para>
/// </summary>
public sealed class CreditScanWorker(
    IServiceScopeFactory scopes, IAppSettings settings, ReaderCreditsCache credits, CreditStore store,
    ReaderArchiveCache archives, PageConversionWorker conversion, CreditBank bank, CreditStrips strips,
    ILogger<CreditScanWorker> logger, Maki.Api.Jobs.ArtifactBuildGate? buildGate = null,
    PageTextReader? ocr = null,
    Maki.Sources.Common.HeadlessBrowserLauncher? browsers = null,
    Maki.Api.Services.Upscaling.UpscaleQueue? upscaleQueue = null,
    RewritingSeries? rewritingSeries = null) : BackgroundService
{
    internal Action<string> DropCache { get; init; } = PageCache.DropAfterScan;
    internal TimeSpan QuietPoll { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>Chapters one bank recheck looks at before the worker looks for due series again.</summary>
    private const int BankBatch = 200;

    /// <summary>The longest the worker sleeps with nothing due; downloads, imports and the first request signal it.</summary>
    internal static readonly TimeSpan IdleFallback = TimeSpan.FromMinutes(30);

    /// <summary>A reader served a page this recently holds the scan.</summary>
    internal static readonly TimeSpan ReadingQuiet = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);
    internal TimeSpan BetweenChapters { get; set; } = TimeSpan.Zero;
    private static readonly TimeSpan FailedRetry = TimeSpan.FromDays(1);
    private static readonly TimeSpan ReadRecently = TimeSpan.FromDays(14);
    private static readonly TimeSpan AddedRecently = TimeSpan.FromDays(1);

    /// <summary>How long a series a pass could not settle stays out of the pick.</summary>
    private static readonly TimeSpan Backoff = TimeSpan.FromHours(1);

    private static readonly SemaphoreSlim Wake = new(0, 1);
    private volatile bool _enabled;

    private readonly Lock _sync = new();
    private readonly Dictionary<string, DateTime> _backoff = [];
    private bool _paused;
    private int _done;
    private string? _working;
    private (DateTime At, int Count)? _waiting;

    /// <summary>What the Health page shows: whether the scan is on and paused, chapters searched since start, the series being searched.</summary>
    public sealed record Snapshot(bool Enabled, bool Paused, int Done, string? Working);

    public Snapshot Current
    {
        get
        {
            lock (_sync)
            {
                return new Snapshot(_enabled, _paused, _done, _working);
            }
        }
    }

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

    /// <summary>Whether the admin turned the scan on. The warm-up follows it too.</summary>
    public bool Enabled => _enabled;

    /// <summary>Applies the admin's switch at once; the caller stores it (<see cref="SettingKeys.CreditScanEnabled"/>).</summary>
    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (enabled)
        {
            Signal();
        }
    }

    /// <summary>Holds the scan after the chapter in hand, until <see cref="Resume"/> or a restart.</summary>
    public void Pause()
    {
        lock (_sync)
        {
            _paused = true;
        }
    }

    public void Resume()
    {
        lock (_sync)
        {
            _paused = false;
        }

        Signal();
    }

    private bool Paused
    {
        get
        {
            lock (_sync)
            {
                return _paused;
            }
        }
    }

    /// <summary>Chapters with a file and no current answer, counted at most every 20 seconds for the Health page.</summary>
    public async Task<int> WaitingAsync(CancellationToken ct)
    {
        lock (_sync)
        {
            if (_waiting is { } cached && DateTime.UtcNow - cached.At < TimeSpan.FromSeconds(20))
            {
                return cached.Count;
            }
        }

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var count = await Dirty(db, DateTime.UtcNow, store.OcrAvailable).CountAsync(ct);
        lock (_sync)
        {
            _waiting = (DateTime.UtcNow, count);
        }

        return count;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _enabled = await settings.GetAsync(SettingKeys.CreditScanEnabled, stoppingToken) == "true";
            await Task.Delay(StartDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var collect = new DeferredCollect();
        var worked = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                collect.Busy();
                if (_enabled && !Paused && await NextSeriesAsync(stoppingToken) is { } next)
                {
                    worked = true;
                    collect.Worked();
                    await ScanSeriesAsync(next.SeriesId, next.Language, stoppingToken);
                    continue;
                }

                if (_enabled && !Paused && await RecheckBankAsync(stoppingToken) > 0)
                {
                    worked = true;
                    collect.Worked();
                    continue;
                }

                SetWorking(null);
                if (worked)
                {
                    worked = false;
                    if (!ReleaseOcrIfIdle())
                    {
                        ShrinkOcrArenaIfIdle();
                    }
                }

                collect.Idle();
                await Wake.WaitAsync(IdleFallback, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Credit page scan failed");
                SetWorking(null);
                if (worked)
                {
                    worked = false;
                    if (!ReleaseOcrIfIdle())
                    {
                        ShrinkOcrArenaIfIdle();
                    }
                }

                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
        }
    }

    /// <summary>
    /// Chapters with a file whose answer is missing or no longer current by what SQL can see: another
    /// file or size (a ComicInfo rewrite is only restamped), a version bump, or a failure a day old.
    /// Neighbour changes are found by the series pass itself.
    /// </summary>
    internal static IQueryable<Chapter> Dirty(MakiDbContext db, DateTime now, bool ocrAvailable)
    {
        var retry = now - FailedRetry;
        return db.Chapters.IgnoreQueryFilters()
            .Where(c => c.ChapterFileId != null && c.Series!.ArchivedAt == null)
            .Where(c => !db.ChapterCredits.IgnoreQueryFilters().Any(r =>
                r.ChapterId == c.Id && r.ChapterFileId == c.ChapterFileId && r.FileSize == c.ChapterFile!.Size &&
                r.DetectorVersion == CreditDetector.Version && r.TextVersion == CreditText.Version &&
                r.OcrVersion == PageTextReader.Version && (!r.Failed || r.ScannedAtUtc > retry) &&
                (r.Judge == CreditJudge.Ocr || !ocrAvailable)));
    }

    /// <summary>The series to scan next, in priority order, or null when nothing is due.</summary>
    internal async Task<(int SeriesId, string Language)?> NextSeriesAsync(CancellationToken ct)
    {
        if (await conversion.StateAsync(ct) == PageConversionPassState.Running)
        {
            // A pass rewrites files, which would only make this work again.
            return null;
        }

        var now = DateTime.UtcNow;
        List<string> held;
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
        // A conversion swap changes a file's pages, so a series waits until every queued file is converted.
        // A list SQLite makes once from the few queued files: asked per chapter, it read the whole series each time.
        var converting = db.Chapters.IgnoreQueryFilters()
            .Where(o => o.ChapterFile != null && o.ChapterFile.ConversionQueuedAtUtc != null)
            .Select(o => o.SeriesId);
        var rewriting = rewritingSeries?.Ids ?? [];
        var due = Dirty(db, now, store.OcrAvailable)
            .Where(c => c.Series!.PendingImportLink == PendingImportLink.None)
            .Where(c => !rewriting.Contains(c.SeriesId))
            .Where(c => !converting.Contains(c.SeriesId))
            .Where(c => !db.DownloadQueue.Any(q => q.SeriesId == c.SeriesId && q.ActiveChapterId != null
                && q.Status != QueueStatus.Waiting))
            .Where(c => !held.Contains(c.SeriesId + "|" + c.Language));

        var readSince = now - ReadRecently;
        var read = await db.ChapterProgress.IgnoreQueryFilters()
            .Where(p => p.UpdatedAt > readSince)
            .Join(db.Chapters.IgnoreQueryFilters(), p => p.ChapterId, c => c.Id, (p, c) => new { c.SeriesId, p.UpdatedAt })
            .GroupBy(x => x.SeriesId)
            .Select(g => new { SeriesId = g.Key, Last = g.Max(x => x.UpdatedAt) })
            .OrderByDescending(x => x.Last)
            .Select(x => x.SeriesId)
            .Take(50)
            .ToListAsync(ct);
        foreach (var seriesId in read)
        {
            if (await due.Where(c => c.SeriesId == seriesId).Select(c => c.Language).FirstOrDefaultAsync(ct) is { } language)
            {
                return (seriesId, language);
            }
        }

        var addedSince = now - AddedRecently;
        var added = await due
            .Where(c => c.ChapterFile!.DateAdded > addedSince)
            .OrderByDescending(c => c.ChapterFile!.DateAdded)
            .Select(c => new { c.SeriesId, c.Language })
            .FirstOrDefaultAsync(ct);
        if (added is not null)
        {
            return (added.SeriesId, added.Language);
        }

        var next = await due
            .Where(c => db.UserSeriesStates.IgnoreQueryFilters().Any(s => s.SeriesId == c.SeriesId && s.Status == ReadingStatus.Reading))
            .OrderBy(c => c.SeriesId)
            .Select(c => new { c.SeriesId, c.Language })
            .FirstOrDefaultAsync(ct)
            ?? await due
                .OrderBy(c => c.SeriesId)
                .Select(c => new { c.SeriesId, c.Language })
                .FirstOrDefaultAsync(ct);
        return next is null ? null : (next.SeriesId, next.Language);
    }

    /// <summary>
    /// One pass over a series in one language. A chapter the pass could not settle keeps the series out
    /// of the pick for <see cref="Backoff"/>, so it never spins the worker.
    /// </summary>
    internal async Task ScanSeriesAsync(int seriesId, string language, CancellationToken ct)
    {
        try
        {
            using (var scope = scopes.CreateScope())
            {
                await PassAsync(scope.ServiceProvider, seriesId, language, ct);
            }

            using var check = scopes.CreateScope();
            var db = check.ServiceProvider.GetRequiredService<MakiDbContext>();
            if (Paused || !await Dirty(db, DateTime.UtcNow, store.OcrAvailable).AnyAsync(c => c.SeriesId == seriesId && c.Language == language, ct))
            {
                return;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Credit page scan of series {SeriesId} failed; trying it again in an hour", seriesId);
        }

        lock (_sync)
        {
            _backoff[$"{seriesId}|{language}"] = DateTime.UtcNow + Backoff;
        }
    }

    /// <summary>
    /// Searches every chapter without a current answer, or whose neighbours changed, and restamps a
    /// chapter whose file was only rewritten. Starts after the chapter last read and wraps round, so
    /// what is read next is ready first.
    /// </summary>
    private async Task PassAsync(IServiceProvider services, int seriesId, string language, CancellationToken ct)
    {
        var reader = services.GetRequiredService<ReaderService>();
        var db = services.GetRequiredService<MakiDbContext>();
        var order = await reader.ReadingOrderAsync(seriesId, language, ct);
        var slices = await reader.SlicesAsync(order, ct);
        var ordered = order.Select(id => slices.GetValueOrDefault(id)).ToList();
        SetWorking(ordered.OfType<ReaderService.ChapterSlice>().FirstOrDefault()?.Series.Title);

        var rows = await db.ChapterCredits.AsNoTracking().IgnoreQueryFilters()
            .Where(r => r.SeriesId == seriesId)
            .ToDictionaryAsync(r => r.ChapterId, ct);
        var files = await db.Chapters.IgnoreQueryFilters()
            .Where(c => c.SeriesId == seriesId && c.Language == language && c.ChapterFileId != null)
            .Select(c => new { c.Id, FileId = c.ChapterFileId!.Value, c.ChapterFile!.Size, Queued = c.ChapterFile.ConversionQueuedAtUtc != null })
            .ToListAsync(ct);
        var queued = files.Where(f => f.Queued).Select(f => f.Id).ToHashSet();
        var shares = files.GroupBy(f => f.FileId).ToDictionary(g => g.Key, g => g.Count());
        bool IsVolume(ReaderService.ChapterSlice s) => Chapter.IsVolumeEntry(s.Chapter) || shares.GetValueOrDefault(s.ChapterFileId) > 1;

        // A file that could not be read gets a failed row, or its chapter would keep the series due.
        foreach (var file in files.Where(f => !slices.ContainsKey(f.Id)))
        {
            await store.SaveUnreadableAsync(file.Id, seriesId, file.FileId, file.Size, ct);
        }

        // Each volume file is probed once, and the answer kept on its rows; a hit on any makes the whole
        // series a scanlation pack. A probe that could not tell (null) leaves the volumes as they are.
        var touched = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var probes = new Dictionary<int, bool?>();
            foreach (var slice in ordered.OfType<ReaderService.ChapterSlice>().Where(IsVolume))
            {
                if (probes.ContainsKey(slice.ChapterFileId))
                {
                    continue;
                }

                var known = ordered.OfType<ReaderService.ChapterSlice>()
                    .Where(s => s.ChapterFileId == slice.ChapterFileId)
                    .Select(s => (Slice: s, Row: rows.GetValueOrDefault(s.Chapter.Id)))
                    .FirstOrDefault(x => x.Row is { ProbeHit: not null } && x.Row.EdgeKey == x.Slice.EdgeKey);
                if (known.Row?.ProbeHit is { } knownHit)
                {
                    probes[slice.ChapterFileId] = knownHit;
                }
                else
                {
                    probes[slice.ChapterFileId] = await ProbeAsync(slice, ct);
                    touched.Add(slice.ArchivePath);
                }
            }

            var pack = probes.Values.Any(hit => hit == true);
            if (!pack && touched.Count > 0)
            {
                DropTouchedArchives(touched);
            }

            var volumesKnown = pack || probes.Values.All(hit => hit is not null);
            var lastRead = await db.ChapterProgress.IgnoreQueryFilters()
                .Where(p => order.Contains(p.ChapterId))
                .OrderByDescending(p => p.UpdatedAt)
                .Select(p => (int?)p.ChapterId)
                .FirstOrDefaultAsync(ct);
            var start = lastRead is { } readId && order.IndexOf(readId) is var at and >= 0 ? at + 1 : 0;

            var lastStep = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var step = 0; step < ordered.Count; step++)
            {
                var i = (start + step) % ordered.Count;
                if (ordered[i] is not { } slice || queued.Contains(slice.Chapter.Id) ||
                    !ReaderCreditsCache.Applies(slice) || slice.EdgeKey is null || (IsVolume(slice) && !pack))
                {
                    continue;
                }

                lastStep[slice.ArchivePath] = step;
                var (before, after) = ReaderService.NearbyOf(ordered, i, CreditDetector.References, ReaderCreditsCache.Usable);
                foreach (var r in before)
                {
                    lastStep[r.ArchivePath] = step;
                }

                foreach (var r in after)
                {
                    lastStep[r.ArchivePath] = step;
                }
            }

            for (var step = 0; step < ordered.Count && !Paused; step++)
            {
                var i = (start + step) % ordered.Count;
                if (ordered[i] is not { } slice)
                {
                    DropFinishedArchives(touched, lastStep, step);
                    continue;
                }

                var row = rows.GetValueOrDefault(slice.Chapter.Id);
                if (queued.Contains(slice.Chapter.Id))
                {
                    DropFinishedArchives(touched, lastStep, step);
                    continue;
                }

                var current = row is not null && store.Current(row, slice.EdgeKey);
                if (!ReaderCreditsCache.Applies(slice) || slice.EdgeKey is null)
                {
                    if (row is null || !CreditStore.Settled(row, slice))
                    {
                        await store.SaveAsync(slice, string.Empty, CreditPages.None, CreditJudge.Ocr, [], ct);
                    }

                    DropFinishedArchives(touched, lastStep, step);
                    continue;
                }

                var volume = IsVolume(slice);
                if (volume && !pack)
                {
                    if (!volumesKnown)
                    {
                        DropFinishedArchives(touched, lastStep, step);
                        continue;
                    }

                    if (current && row is { Skipped: true })
                    {
                        await RestampAsync(row, slice, ct);
                    }
                    else
                    {
                        await store.SaveSkippedAsync(slice, probes.GetValueOrDefault(slice.ChapterFileId) == true, ct);
                    }

                    DropFinishedArchives(touched, lastStep, step);
                    continue;
                }

                var (before, after) = ReaderService.NearbyOf(ordered, i, CreditDetector.References, ReaderCreditsCache.Usable);
                List<ReaderService.ChapterSlice> references = [.. before, .. after];
                var referencesKey = CreditStore.ReferencesKey(references);
                if (current && row is { Skipped: false } && row.ReferencesKey == referencesKey)
                {
                    await RestampAsync(row, slice, ct);
                    DropFinishedArchives(touched, lastStep, step);
                    continue;
                }

                await QuietAsync(ct);
                var (found, failed) = await credits.SearchAsync(slice, references, ct, parallelism: 1);
                touched.Add(slice.ArchivePath);
                foreach (var reference in references)
                {
                    touched.Add(reference.ArchivePath);
                }

                var probe = volume ? probes.GetValueOrDefault(slice.ChapterFileId) : null;
                if (!failed)
                {
                    // A run the cache already held answers without writing (or wrote for other neighbours);
                    // store it so the chapter is settled under the neighbours it has now.
                    var written = await store.RowAsync(slice.Chapter.Id, ct);
                    if (written is null || !store.Current(written, slice.EdgeKey) || written.ReferencesKey != referencesKey)
                    {
                        await store.SaveAsync(slice, referencesKey, found, written?.Judge ?? CreditJudge.Ocr, [], ct, probe);
                    }
                    else if (probe is { } hit && written.ProbeHit != hit)
                    {
                        await store.SetProbeAsync(slice.Chapter.Id, hit, ct);
                    }
                }

                DropFinishedArchives(touched, lastStep, step);

                lock (_sync)
                {
                    _done++;
                }

                if (BetweenChapters > TimeSpan.Zero)
                {
                    await Task.Delay(BetweenChapters, ct);
                }
            }
        }
        finally
        {
            DropTouchedArchives(touched);
            ShrinkOcrArenaIfIdle();
        }
    }

    /// <summary>
    /// Compares chapters already searched with the bank entries added since (<see cref="ChapterCredits.BankSeen"/>),
    /// at the edges the bank would be asked about (nothing hidden, nothing repetition proposed), from their
    /// stored strips, so a new entry reaches the whole library without searching it again. A chapter an
    /// entry matches goes back for a full search, where the nearby-chapter rule and the text judge decide.
    /// Returns how many chapters it looked at.
    /// </summary>
    internal async Task<int> RecheckBankAsync(CancellationToken ct)
    {
        var entries = await bank.EntriesAsync(ct);
        var newest = CreditBank.NewestId(entries);
        if (newest == 0)
        {
            return 0;
        }

        List<ChapterCredits> rows;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            // A chapter too short to search is settled without one, so requeueing it would loop forever.
            // PageCount 0 is a row from before it was stored; one pass writes it.
            rows = await db.ChapterCredits.AsNoTracking().IgnoreQueryFilters()
                .Where(r => r.BankSeen < newest && !r.Skipped && !r.Failed && r.EdgeKey != "" &&
                            (r.PageCount == 0 || r.PageCount >= CreditDetector.MinPages) &&
                            r.DetectorVersion == CreditDetector.Version && (r.HeadPages == 0 && r.HeadOffset == 0 || r.TailPages == 0))
                .OrderBy(r => r.ChapterId)
                .Take(BankBatch)
                .ToListAsync(ct);
        }

        foreach (var row in rows)
        {
            if (Paused)
            {
                break;
            }

            await QuietAsync(ct);
            if (strips.Read(row.EdgeKey) is not { } edges)
            {
                // No strips to compare: a full search decodes them, and checks the bank on the way.
                await store.RequeueAsync(row.ChapterId, ct);
                continue;
            }

            // Only edges the bank would be asked about: nothing hidden and nothing repetition proposed. A tail
            // whose only repeated region is part of its last page still asks the bank (ReaderCreditsCache), so it
            // stays open as it was before tails had partials, cut or not. An entry from the chapter's own
            // neighbours may match here; the full search leaves those out.
            var pageCount = row.PageCount > 0 ? row.PageCount : CreditDetector.MinPages * 3;
            var repeated = CreditStore.Candidates(row).Where(c => !c.FromBank).ToList();
            bool Open(bool tail)
            {
                var edge = repeated.Where(c => c.Tail == tail).Select(c => new CreditCandidate(c.Page, c.Share, c.Colour)).ToList();
                return tail
                    ? row.TailPages == 0 && (edge.Count == 0 || ReaderCreditsCache.OnlyPartial(edge))
                    : edge.Count == 0 && row is { HeadPages: 0, HeadOffset: 0 };
            }

            bool Eligible(CreditBank.Entry e) => e.SourceChapterId != row.ChapterId;
            var matched =
                (Open(false) && await bank.FindAsync(pageCount, edges, tail: false, entries, Eligible, row.BankSeen, ct) is not null) ||
                (Open(true) && await bank.FindAsync(pageCount, edges, tail: true, entries, Eligible, row.BankSeen, ct) is not null);
            if (matched)
            {
                await store.RequeueAsync(row.ChapterId, ct);
                Signal();
            }
            else
            {
                await store.MarkBankSeenAsync(row.ChapterId, newest, ct);
            }
        }

        return rows.Count;
    }

    private async Task<bool?> ProbeAsync(ReaderService.ChapterSlice slice, CancellationToken ct)
    {
        await QuietAsync(ct);
        try
        {
            return await credits.ProbeAsync(slice, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogDebug(e, "Could not probe {Path} for scanlator pages", slice.ArchivePath);
            return null;
        }
    }

    private Task RestampAsync(ChapterCredits row, ReaderService.ChapterSlice slice, CancellationToken ct) =>
        row.ChapterFileId == slice.ChapterFileId && row.FileSize == slice.ArchiveSize
            ? Task.CompletedTask
            : store.RestampAsync(row.ChapterId, slice.ChapterFileId, slice.ArchiveSize, ct);

    internal Func<int> ResolveBrowserIdleMinutes { get; set; } = static () =>
        Maki.Api.Jobs.BrowserIdleShutdownJob.Resolve(
            Environment.GetEnvironmentVariable(Maki.Api.Jobs.BrowserIdleShutdownJob.IdleMinutesVariable));

    private bool BrowserBlocking =>
        browsers is { Running: > 0 } && ResolveBrowserIdleMinutes() > 0;

    /// <summary>
    /// Waits while a reader is being served pages, the scan is paused, or another heavy subsystem
    /// (artifact build, headless browser, file conversion, or upscaling) is active so decode and
    /// OCR bursts never stack on top of them.
    /// </summary>
    private async Task QuietAsync(CancellationToken ct)
    {
        while (archives.SinceLastServed < ReadingQuiet || Paused || buildGate is { IsIdle: false } ||
               BrowserBlocking || conversion.Working is not null ||
               upscaleQueue is { HasForegroundWork: true } or { HasBackground: true } or { IsWorking: true })
        {
            if (archives.SinceLastServed >= ReadingQuiet)
            {
                ShrinkOcrArenaIfIdle();
            }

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

    internal bool ShrinkOcrArenaIfIdle()
    {
        if (ocr is null || credits.IsActive)
        {
            return false;
        }

        try
        {
            return ocr.ShrinkArenaIfIdle();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not shrink OCR arena");
            return false;
        }
    }

    internal bool ReleaseOcrIfIdle()
    {
        if (ocr is null || credits.IsActive || archives.SinceLastServed < ReadingQuiet)
        {
            return false;
        }

        if (!ocr.ReleaseIfIdle(TimeSpan.Zero))
        {
            return false;
        }

        NativeHeap.Trim();
        return true;
    }

    private void DropFinishedArchives(HashSet<string> touched, Dictionary<string, int> lastStep, int step)
    {
        if (touched.Count == 0)
        {
            return;
        }

        List<string>? done = null;
        foreach (var path in touched)
        {
            if (lastStep.GetValueOrDefault(path, -1) <= step)
            {
                (done ??= []).Add(path);
            }
        }

        if (done is null)
        {
            return;
        }

        foreach (var path in done)
        {
            touched.Remove(path);
            DropScannedArchive(path);
        }
    }

    private void DropTouchedArchives(HashSet<string> touched)
    {
        foreach (var path in touched)
        {
            DropScannedArchive(path);
        }

        touched.Clear();
    }

    private void DropScannedArchive(string path)
    {
        if (!archives.ReadWithin(path, PageConversionService.ReadingQuiet))
        {
            DropCache(path);
        }
    }

    private void SetWorking(string? title)
    {
        lock (_sync)
        {
            _working = title;
        }
    }
}
