namespace Maki.Api.Services;

public record SourceCompareCandidate(int MappingId, string SourceName, string SourceSeriesId, string? LanguageFilter);

public record ComparePage(string Url, int? Width, int? Height, long Bytes, string? Format = null,
    [property: System.Text.Json.Serialization.JsonIgnore] double? Falloff = null,
    [property: System.Text.Json.Serialization.JsonIgnore] string? File = null);

public record ComparePanel(
    int MappingId, string SourceName, string DisplayName, string Status, string? Error, string? ChapterLabel, int? PageCount,
    bool Aligned, List<ComparePage?> Pages, ComparePanelQuality? Quality = null);

public record CompareSnapshot(
    int SeriesId, bool Running, bool MixedChapters, bool PagesAligned, decimal? ChapterNumber, List<decimal> CommonChapters,
    List<ComparePanel> Panels);

public sealed class SourceComparePreviewService(
    SourceRegistry sourceRegistry, SourceChapterListCache chapterLists, PageDownloader pageDownloader, DownloadQueueService queue,
    AppPaths paths, ILogger<SourceComparePreviewService> logger) {
    const int MaxParallelSources = 3;
    const int MaxConcurrentJobs = 2;
    const int AlignmentLookahead = 3;
    static readonly TimeSpan JobDeadline = Mins(3);
    const int PickerEnds = 15;
    readonly ConcurrentDictionary<int, Job> _jobs = new();
    const int SampleCount = 6;
    public CompareSnapshot Start(int seriesId, IReadOnlyList<SourceCompareCandidate> candidates, decimal? chapterNumber, ILocalizer localizer) {

        foreach (var (id, stale) in _jobs.Where(pair => pair.Value.Expired).ToList()) {
            _jobs.TryRemove(id, out _);
            TryDelete(Path.Combine(paths.SourcePreviewDir, id.ToString()));
            stale.Cancel();
        }
        if (_jobs.TryRemove(seriesId, out var previous)) previous.Cancel();
        else if (_jobs.Count(pair => !pair.Value.Finished) >= MaxConcurrentJobs)
            throw new InvalidOperationException("Too many source comparisons running");

        var seriesDir = Path.Combine(paths.SourcePreviewDir, seriesId.ToString());
        TryDelete(seriesDir);
        var job = new Job(seriesId, SampleCount, chapterNumber) {
            Panels = [.. candidates.Select(
        c => new PanelState {
            MappingId = c.MappingId, SourceName = c.SourceName,
            DisplayName = sourceRegistry.Find(c.SourceName)?.DisplayName ?? c.SourceName, SourceSeriesId = c.SourceSeriesId,
            LanguageFilter = c.LanguageFilter})]
        };
        _jobs[seriesId] = job;
        job.Work = Task.Run(() => RunAsync(job));
        return Snapshot(job, localizer);
    }

    public CompareSnapshot? Snapshot(int seriesId, ILocalizer localizer) =>
        _jobs.TryGetValue(seriesId, out var job) ? Snapshot(job, localizer) : null;
    public string? PageFile(int seriesId, string sourceName, int index) {
        if (!_jobs.TryGetValue(seriesId, out var job)) return null;
        var dir = Path.Combine(JobDir(job), sourceName);
        if (!Directory.Exists(dir)) return null;
        return Directory.GetFiles(dir, $"{index:000}.*")
            .FirstOrDefault(f => !f.EndsWith(".tmp", OrdinalIgnoreCase));
    }

    async Task RunAsync(Job job) {
        var ct = job.Cts.Token;
        var gate = new SemaphoreSlim(MaxParallelSources, MaxParallelSources);
        try {

            await Task.WhenAll(job.Panels.Select(panel => WithGate(gate, () => ListAsync(job, panel, ct), ct)));
            PickChapter(job);

            await Task.WhenAll(job.Panels.Select(panel => WithGate(gate, () => FetchAsync(job, panel, ct), ct)));

            AlignPages(job);

            await CheckUpscaleAsync(job, ct);
        } catch (Exception ex) {
            logger.LogWarning(ex, "Source comparison for series {SeriesId} ended early", job.SeriesId);
            foreach (var panel in job.Panels.Where(p => p.Status is not (PanelStatus.Ready or PanelStatus.Failed)))
                HandleFailure(job, panel, ex);
        } finally {
            job.MarkFinished();
            gate.Dispose();
            if (!_jobs.TryGetValue(job.SeriesId, out var current) || current != job) TryDelete(JobDir(job));
        }
    }

    string JobDir(Job job) => Path.Combine(paths.SourcePreviewDir, job.SeriesId.ToString(), job.Token);
    static async Task WithGate(SemaphoreSlim gate, Func<Task> work, CancellationToken ct) {
        await gate.WaitAsync(ct);
        try { await work(); } finally { gate.Release(); }
    }

    async Task ListAsync(Job job, PanelState panel, CancellationToken ct) {
        try {

            if (queue.CooldownRemaining(panel.SourceName) > TimeSpan.Zero) {
                Fail(job, panel, "error.sourceMapping.compareRateLimited");
                return;
            }
            var source = sourceRegistry.Find(panel.SourceName);
            if (source is null) {
                Fail(job, panel, "error.sourceMapping.compareSourceUnregistered");
                return;
            }

            var chapters = await chapterLists.GetAsync(source, panel.SourceSeriesId, panel.LanguageFilter, ct);
            lock (job.Sync) panel.Chapters = chapters;
            if (chapters.Count == 0) Fail(job, panel, "error.sourceMapping.compareNoChaptersListed");
        } catch (Exception ex) { HandleFailure(job, panel, ex); }
    }

    public static (List<decimal> Picker, decimal? Target) PlanChapter(IReadOnlyList<IReadOnlyList<SourceChapter>> listings, decimal? requested) {
        var present = listings.Where(l => l.Count > 0).ToList();
        if (present.Count == 0) return ([], requested);

        var carriers = present.SelectMany(Numbers).GroupBy(n => n).ToDictionary(g => g.Key, g => g.Count());
        var union = carriers.Keys.OrderBy(n => n).ToList();

        var picker = union.Count <= PickerEnds * 2 ? union : [.. union.Take(PickerEnds), .. union.TakeLast(PickerEnds)];
        decimal? target = requested ?? (union.Count == 0 ? null : union.OrderByDescending(n => carriers[n]).ThenBy(n => n).First());
        return (picker, target);
        static IEnumerable<decimal> Numbers(IReadOnlyList<SourceChapter> listing) =>
            listing.Where(c => c.Number is not null).Select(c => c.Number!.Value).Distinct();
    }

    static void PickChapter(Job job) {
        lock (job.Sync) {
            var listed = job.Panels.Where(p => p.Chapters is { Count: > 0 }).ToList();
            if (listed.Count == 0) return;
            var (picker, target) = PlanChapter([.. listed.Select(p => p.Chapters!)], job.RequestedChapter);
            job.CommonChapters = picker;
            job.ChapterNumber = target;
            foreach (var panel in listed) {
                panel.Target = target is { } number ? panel.Chapters!.FirstOrDefault(c => c.Number == number) : null;

                if (panel.Target is null && job.RequestedChapter is null)
                    panel.Target = panel.Chapters!.Where(c => c.Number is not null).MinBy(c => c.Number)
                        ?? (target is null ? panel.Chapters!.First() : null);
                if (panel.Target?.Number != target) job.MixedChapters = true;
            }
        }
    }

    async Task FetchAsync(Job job, PanelState panel, CancellationToken ct) {
        SourceChapter? target;
        lock (job.Sync) {
            if (panel.Status == PanelStatus.Failed) return;
            target = panel.Target;
            panel.Status = PanelStatus.Fetching;
        }
        if (target is null) {
            Fail(job, panel, "error.sourceMapping.compareChapterNotListed");
            return;
        }
        try {
            var source = sourceRegistry.GetRequired(panel.SourceName);

            using var pages = await source.GetPagesAsync(target, ct);
            if (pages.Pages.Count == 0) {
                Fail(job, panel, "error.sourceMapping.compareNoPages");
                return;
            }

            var depth = Min(job.SampleCount + AlignmentLookahead, pages.Pages.Count);
            var sample = new ChapterPages([.. pages.Pages.Take(depth)]);
            var dir = Path.Combine(JobDir(job), panel.SourceName);
            var files = await pageDownloader.DownloadAsync(sample, panel.SourceName, dir, null, ct, source as IPageClientSource);
            List<ComparePage?> rendered = [];
            List<ulong?> hashes = [];
            for (var i = 0; i < files.Count; i++) {

                int? width = null;
                int? height = null;
                string? format = null;
                ulong? hash = null;
                try {
                    ct.ThrowIfCancellationRequested();
                    var file = files[i];
                    var info = ImageCodec.IdentifyFile(file);
                    width = info.Width;
                    height = info.Height;
                    format = ChapterFileMeasurer.FormatName(info.Format);
                    var weight = info.Format is ImageFormat.Jxl or ImageFormat.Avif ? ImageWorkGate.Weigh(info.Width, info.Height) : 1;
                    using (await ImageWorkGate.HoldAsync(weight, ct)) hash = PerceptualHash.OfFile(file);
                } catch (Exception ex) when (ex is not OperationCanceledException) {
                    logger.LogDebug(ex, "Could not read {File} for comparison", files[i]);
                }
                rendered.Add(
        new ComparePage(
                    $"/api/v1/sourcemapping/compare/image/{job.SeriesId}/{panel.SourceName}/{i}?v={job.Token}", width, height,
                    new FileInfo(files[i]).Length, format, File: files[i]));
                hashes.Add(hash);
            }
            lock (job.Sync) {

                panel.Pages = rendered;
                panel.Hashes = hashes;
                panel.PageCount = pages.Pages.Count;
                panel.Status = PanelStatus.Ready;
            }
        } catch (Exception ex) { HandleFailure(job, panel, ex); }
    }

    static void AlignPages(Job job) {
        lock (job.Sync) {
            var ready = job.Panels.Where(p => p.Status == PanelStatus.Ready && p.Pages.Count > 0).ToList();
            if (ready.Count == 0) return;
            var result = PageAlignment.Align([.. ready.Select(p => (IReadOnlyList<ulong?>)p.Hashes)], job.SampleCount);
            if (result.Slots.Count == 0) return;
            for (var p = 0; p < ready.Count; p++) {
                var index = p;
                ready[index].Pages = [.. result.Slots.Select(slot => slot[index] is { } page ? ready[index].Pages[page] : null)];
                ready[index].Aligned = result.Aligned[index];
            }

            job.PagesAligned = result.Aligned.Count(a => a) > 1;
        }
    }

    async Task CheckUpscaleAsync(Job job, CancellationToken ct) {
        List<(PanelState Panel, List<int> Rows)> work;
        lock (job.Sync)
            work = [.. job.Panels.Where(p => p.Status == PanelStatus.Ready)
                .Select(p => (p, Rows: Enumerable.Range(0, p.Pages.Count).Where(i => p.Pages[i] is not null).ToList()))
                .Where(x => x.Rows.Count > 0 && UpscaleDetector.Judges(ChapterFileMeasurer.Median([.. x.Rows.Select(i => x.p.Pages[i]!.Width).OfType<int>()])))];
        if (work.Count == 0) return;
        try {
            foreach (var (panel, rows) in work)
                foreach (var row in ChapterFileMeasurer.UpscaleSample(rows.Count).Select(i => rows[i])) {
                    ct.ThrowIfCancellationRequested();
                    ComparePage? page;
                    lock (job.Sync) page = row < panel.Pages.Count ? panel.Pages[row] : null;
                    if (page?.File is not { } file) continue;
                    double? falloff = null;
                    try { if (File.Exists(file)) falloff = await UpscaleDetector.AnalyseFileAsync(file, ct); } catch (Exception ex) when (ex is not OperationCanceledException) {
                        logger.LogDebug(ex, "Could not check {File} for upscaling", file);
                    }
                    if (falloff is null) continue;
                    lock (job.Sync)
                        if (row < panel.Pages.Count && ReferenceEquals(panel.Pages[row], page))
                            panel.Pages[row] = page with { Falloff = falloff };
                }
        } finally { UpscaleDetector.ResetPools(); }
    }

    void HandleFailure(Job job, PanelState panel, Exception ex) {
        if (ex is OperationCanceledException) {
            Fail(job, panel, "error.sourceMapping.compareTimedOut");
            return;
        }

        if (RateLimitDetector.IsRateLimit(ex, out var retryAfter)) {
            var until = queue.EnterRateLimitCooldown(panel.SourceName, retryAfter);
            logger.LogInformation("Source comparison rate-limited by {Source} until {Until:u}", panel.SourceName, until);
            Fail(job, panel, "error.sourceMapping.compareRateLimited");
            return;
        }
        logger.LogWarning(ex, "Source comparison failed on {Source} for series {SeriesId}", panel.SourceName, job.SeriesId);
        FailRaw(job, panel, ex.Message);
    }

    static void Fail(Job job, PanelState panel, string errorKey, object? args = null) {
        lock (job.Sync) {
            panel.Status = PanelStatus.Failed;
            panel.ErrorKey = errorKey;
            panel.ErrorArgs = args;
        }
    }

    static void FailRaw(Job job, PanelState panel, string error) {
        lock (job.Sync) {
            panel.Status = PanelStatus.Failed;
            panel.Error = error;
        }
    }

    static CompareSnapshot Snapshot(Job job, ILocalizer localizer) {
        lock (job.Sync)
            return new CompareSnapshot(
                job.SeriesId,
                !job.Finished,
                job.MixedChapters,
                job.PagesAligned,
                job.ChapterNumber,
                job.CommonChapters,
                [.. job.Panels.Select(p => new ComparePanel(
                    p.MappingId,
                    p.SourceName,
                    p.DisplayName,
                    p.Status,
                    p.ErrorKey is not null ? localizer.Get(p.ErrorKey, p.ErrorArgs) : p.Error,

                    p.Target?.Number?.ToString(Inv) ?? p.Target?.NumberRaw,
                    p.PageCount,
                    p.Aligned,
                    p.Pages))]);
    }

    void TryDelete(string dir) {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (Exception ex) { logger.LogDebug(ex, "Could not clear source preview dir {Dir}", dir); }
    }

    static class PanelStatus {
        public const string Listing = "listing";
        public const string Fetching = "fetching";
        public const string Ready = "ready";
        public const string Failed = "failed";
    }

    class PanelState {
        public required int MappingId { get; init; }
        public required string SourceName { get; init; }
        public required string DisplayName { get; init; }
        public required string SourceSeriesId { get; init; }
        public required string? LanguageFilter { get; init; }
        public string Status { get; set; } = PanelStatus.Listing;
        public string? Error { get; set; }
        public string? ErrorKey { get; set; }
        public object? ErrorArgs { get; set; }
        public IReadOnlyList<SourceChapter>? Chapters { get; set; }
        public SourceChapter? Target { get; set; }
        public int? PageCount { get; set; }
        public List<ComparePage?> Pages { get; set; } = [];
        public List<ulong?> Hashes { get; set; } = [];
        public bool Aligned { get; set; }
    }

    class Job(int seriesId, int sampleCount, decimal? requestedChapter) {
        public readonly object Sync = new();
        public readonly CancellationTokenSource Cts = new(JobDeadline);
        public readonly string Token = Guid.NewGuid().ToString("N")[..8];
        public int SeriesId { get; } = seriesId;
        public int SampleCount { get; } = sampleCount;
        public decimal? RequestedChapter { get; } = requestedChapter;
        public List<PanelState> Panels { get; init; } = [];
        public List<decimal> CommonChapters { get; set; } = [];
        public decimal? ChapterNumber { get; set; }
        public bool MixedChapters { get; set; }
        public bool PagesAligned { get; set; }
        public Task? Work { get; set; }
        long _finishedAtTicks;
        public bool Finished => Interlocked.Read(ref _finishedAtTicks) != 0;
        public bool Expired {
            get {
                var ticks = Interlocked.Read(ref _finishedAtTicks);
                return ticks != 0 && UtcNow.Ticks - ticks > Hours(1).Ticks;
            }
        }
        public void MarkFinished() => Interlocked.Exchange(ref _finishedAtTicks, UtcNow.Ticks);
        public void Cancel() {
            try { Cts.Cancel(); } catch (ObjectDisposedException) {

            }
        }
    }
}
