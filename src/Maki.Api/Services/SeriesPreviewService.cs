using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using Maki.Api.Configuration;
using Maki.Api.Localization;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Http;
using Maki.Core.Sources;

namespace Maki.Api.Services;

public record SeriesPreviewSnapshot(long ProviderId, string Status, string? Error, string? SourceName,
    string? SourceDisplayName, string? ChapterLabel, int? PageCount, string? Version, IReadOnlyList<bool> Ready);

public sealed class SeriesPreviewService(IServiceScopeFactory scopes, SourceChapterListCache chapterLists,
    PageDownloader pageDownloader, DownloadQueueService queue, AppPaths paths, ILogger<SeriesPreviewService> logger)
{
    private const int MaxConcurrentJobs = 2;

    private const int MaxParallelSources = 3;

    private static readonly TimeSpan JobDeadline = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan KeepFinished = TimeSpan.FromHours(1);

    internal const int MaxFinishedJobs = 6;

    private readonly ConcurrentDictionary<long, Job> _jobs = new();
    private readonly object _sync = new();

    public SeriesPreviewSnapshot Start(long providerId, Series series, int userId, ILocalizer localizer)
    {
        Job job;
        lock (_sync)
        {
            SweepFinished();

            foreach (var (id, other) in _jobs.Where(pair => pair.Key != providerId).ToList())
            {
                if (other.Viewers.Remove(userId) && other.Viewers.Count == 0 && !other.Finished) Remove(id, other);
            }

            if (_jobs.TryGetValue(providerId, out var existing) && existing.Status != PreviewStatus.Failed)
            {
                existing.Viewers.Add(userId);
                return Snapshot(existing, localizer);
            }

            if (existing is not null) Remove(providerId, existing);

            if (_jobs.Values.Count(j => !j.Finished) >= MaxConcurrentJobs)
                throw new InvalidOperationException("Too many previews running");

            job = new Job(providerId);
            job.Viewers.Add(userId);
            _jobs[providerId] = job;
        }

        _ = Task.Run(() => RunAsync(job, series));
        return Snapshot(job, localizer);
    }

    public SeriesPreviewSnapshot? Snapshot(long providerId, int userId, ILocalizer localizer) =>
        Viewed(providerId, userId) is { } job ? Snapshot(job, localizer) : null;

    public void Release(long providerId, int userId)
    {
        lock (_sync)
        {
            if (_jobs.TryGetValue(providerId, out var job) &&
                job.Viewers.Remove(userId) && job.Viewers.Count == 0 && !job.Finished)
                Remove(providerId, job);
        }
    }

    public string? PageFile(long providerId, int userId, int index)
    {
        string? dir;
        if (Viewed(providerId, userId) is not { } job) return null;

        lock (job.Sync)
        {
            dir = job.Dir;
        }

        if (dir is null || !Directory.Exists(dir)) return null;

        return Directory.GetFiles(dir, $"{index:000}.*")
            .FirstOrDefault(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
    }

    private Job? Viewed(long providerId, int userId)
    {
        lock (_sync)
        {
            return _jobs.TryGetValue(providerId, out var job) && job.Viewers.Contains(userId) ? job : null;
        }
    }

    public static SourceChapter? PickFirstChapter(IReadOnlyList<SourceChapter> chapters) =>
        chapters.FirstOrDefault(c => c.Number == 1m)
        ?? chapters.Where(c => c.Number is not null).MinBy(c => c.Number);

    internal sealed record ListedCandidate(SourceCandidate Candidate, SourceChapter? First, string? ErrorKey);

    private async Task RunAsync(Job job, Series series)
    {
        var ct = job.Cts.Token;
        var found = Channel.CreateUnbounded<SourceCandidate>();
        var listed = Channel.CreateUnbounded<ListedCandidate>();

        // The searches run to the end under the job's own token even once the chapter is in: the
        // add that usually follows a preview reuses every one of them. Listings stop with the run.
        _ = SearchAsync(series, found.Writer, ct);
        using var listingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var listing = ListAllAsync(job, found.Reader, listed.Writer, listingCts.Token);

        try
        {
            var anyCandidate = false;
            string? lastError = null;
            var startsLater = new List<ListedCandidate>();

            // Anything that fails to hand over its pages passes to the next: "MangaDex hides the
            // licensed English chapters" is a normal answer, not an error.
            await foreach (var entry in listed.Reader.ReadAllAsync(ct))
            {
                anyCandidate = true;
                if (entry.First is null)
                {
                    lastError = entry.ErrorKey ?? lastError;
                    continue;
                }

                if (entry.First.Number != 1m)
                {
                    startsLater.Add(entry);
                    continue;
                }

                lastError = await FetchAsync(job, entry.Candidate.Source, entry.First, ct);
                if (lastError is null) return;
            }

            foreach (var entry in startsLater.OrderBy(e => e.Candidate.Priority))
            {
                ct.ThrowIfCancellationRequested();
                lastError = await FetchAsync(job, entry.Candidate.Source, entry.First!, ct);
                if (lastError is null) return;
            }

            job.Fail(anyCandidate ? lastError ?? "error.preview.noChapter" : "error.preview.noSource");
        }
        catch (OperationCanceledException)
        {
            job.Fail("error.preview.timedOut");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Preview for MangaBaka {ProviderId} ended early", job.ProviderId);
            job.Fail("error.preview.failed");
        }
        finally
        {
            listingCts.Cancel();
            await listing;
            job.MarkFinished();

            if (!_jobs.TryGetValue(job.ProviderId, out var current) || current != job) TryDelete(JobRoot(job));

            lock (_sync)
            {
                SweepFinished();
            }
        }
    }

    private void SweepFinished()
    {
        foreach (var (id, stale) in _jobs.Where(pair => pair.Value.Expired).ToList())
            Remove(id, stale);

        var finished = _jobs.Where(pair => pair.Value.Finished).ToList();
        foreach (var (id, old) in finished
                     .OrderBy(pair => pair.Value.Viewers.Count > 0).ThenBy(pair => pair.Value.FinishedAtTicks)
                     .Take(finished.Count - MaxFinishedJobs))
        {
            Remove(id, old);
        }
    }

    private async Task SearchAsync(Series series, ChannelWriter<SourceCandidate> found, CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<SourceMatchService>().FindCandidatesAsync(series, found, ct);
        }
        catch (Exception ex)
        {
            found.TryComplete(ex);
        }
    }

    private async Task ListAllAsync(
        Job job, ChannelReader<SourceCandidate> found, ChannelWriter<ListedCandidate> listed, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(MaxParallelSources, MaxParallelSources);
        var listings = new List<Task>();
        Exception? error = null;
        try
        {
            await foreach (var candidate in found.ReadAllAsync(ct))
            {
                listings.Add(ListIntoAsync(candidate));
            }
        }
        catch (Exception ex)
        {
            error = ex;
        }

        try { await Task.WhenAll(listings); }
        catch (Exception ex)
        {
            error ??= ex;
        }

        listed.TryComplete(error);

        async Task ListIntoAsync(SourceCandidate candidate)
        {
            await gate.WaitAsync(ct);
            try { listed.TryWrite(await ListAsync(job, candidate, ct)); }
            finally
            {
                gate.Release();
            }
        }
    }

    private async Task<ListedCandidate> ListAsync(Job job, SourceCandidate candidate, CancellationToken ct)
    {
        var source = candidate.Source;
        if (queue.CooldownRemaining(source.Name) > TimeSpan.Zero)
            return new ListedCandidate(candidate, null, "error.preview.rateLimited");

        try
        {
            var chapters = await chapterLists.GetAsync(source, candidate.SourceSeriesId, candidate.LanguageFilter, ct);
            return PickFirstChapter(chapters) is { } first
                ? new ListedCandidate(candidate, first, null)
                : new ListedCandidate(candidate, null, "error.preview.noChapter");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new ListedCandidate(candidate, null, Failed(job, source, ex));
        }
    }

    private async Task<string?> FetchAsync(Job job, ISource source, SourceChapter chapter, CancellationToken ct)
    {
        var dir = Path.Combine(JobRoot(job), source.Name);
        try
        {
            // Resolved now rather than at listing time: several sources hand back short-lived URLs.
            using var pages = await source.GetPagesAsync(chapter, ct);
            if (pages.Pages.Count == 0) return "error.preview.noChapter";

            job.Serve(source.Name, source.DisplayName,
                chapter.Number?.ToString(CultureInfo.InvariantCulture) ?? chapter.NumberRaw,
                pages.Pages.Count, dir);

            await pageDownloader.DownloadAsync(pages, source.Name, dir, null, ct, source as IPageClientSource);
            job.MarkReady();
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            job.Unserve();
            TryDelete(dir);
            return ex is ChapterLockedException ? "error.preview.noChapter" : Failed(job, source, ex);
        }
    }

    private string Failed(Job job, ISource source, Exception ex)
    {
        // Same shared cooldown the download queue uses, raised and never cleared from here: a
        // preview hitting a 429 holds downloads off that site too.
        if (RateLimitDetector.IsRateLimit(ex, out var retryAfter))
        {
            var until = queue.EnterRateLimitCooldown(source.Name, retryAfter);
            logger.LogInformation("Preview rate-limited by {Source} until {Until:u}", source.Name, until);
            return "error.preview.rateLimited";
        }

        logger.LogWarning(ex, "Preview failed on {Source} for MangaBaka {ProviderId}", source.Name, job.ProviderId);
        return "error.preview.failed";
    }

    private string JobRoot(Job job) =>
        Path.Combine(paths.SeriesPreviewDir, job.ProviderId.ToString(CultureInfo.InvariantCulture), job.Token);

    private void Remove(long providerId, Job job)
    {
        _jobs.TryRemove(new KeyValuePair<long, Job>(providerId, job));
        job.Cancel();

        // A cancelled run may still hold files open; it clears its own folder once it winds down.
        TryDelete(JobRoot(job));
    }

    private SeriesPreviewSnapshot Snapshot(Job job, ILocalizer localizer)
    {
        lock (job.Sync)
        {
            return new SeriesPreviewSnapshot(
                job.ProviderId,
                job.Status,
                job.ErrorKey is { } key ? localizer.Get(key) : null,
                job.SourceName,
                job.SourceDisplayName,
                job.ChapterLabel,
                job.PageCount,
                job.SourceName is null ? null : $"{job.Token}-{job.SourceName}",
                ReadyPages(job.Dir, job.PageCount ?? 0));
        }
    }

    private static bool[] ReadyPages(string? dir, int count)
    {
        var ready = new bool[count];
        if (dir is null || !Directory.Exists(dir)) return ready;

        foreach (var file in Directory.EnumerateFiles(dir))
        {
            if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;

            if (int.TryParse(Path.GetFileNameWithoutExtension(file), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                && index < count)
            {
                ready[index] = true;
            }
        }

        return ready;
    }

    private void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not clear series preview dir {Dir}", dir);
        }
    }

    private static class PreviewStatus
    {
        public const string Searching = "searching";
        public const string Fetching = "fetching";
        public const string Ready = "ready";
        public const string Failed = "failed";
    }

    private sealed class Job(long providerId)
    {
        public readonly object Sync = new();

        public readonly CancellationTokenSource Cts = new(JobDeadline);

        public readonly string Token = Guid.NewGuid().ToString("N")[..8];

        public long ProviderId { get; } = providerId;
        public HashSet<int> Viewers { get; } = [];
        public string Status { get; private set; } = PreviewStatus.Searching;
        public string? ErrorKey { get; private set; }
        public string? SourceName { get; private set; }
        public string? SourceDisplayName { get; private set; }
        public string? ChapterLabel { get; private set; }
        public int? PageCount { get; private set; }
        public string? Dir { get; private set; }
        private long _finishedAtTicks;

        public bool Finished => Interlocked.Read(ref _finishedAtTicks) != 0;

        public long FinishedAtTicks => Interlocked.Read(ref _finishedAtTicks);

        public bool Expired
        {
            get
            {
                var ticks = Interlocked.Read(ref _finishedAtTicks);
                return ticks != 0 && DateTime.UtcNow.Ticks - ticks > KeepFinished.Ticks;
            }
        }

        public void Serve(string sourceName, string displayName, string? chapterLabel, int pageCount, string dir)
        {
            lock (Sync)
            {
                Status = PreviewStatus.Fetching;
                SourceName = sourceName;
                SourceDisplayName = displayName;
                ChapterLabel = chapterLabel;
                PageCount = pageCount;
                Dir = dir;
            }
        }

        public void Unserve()
        {
            lock (Sync)
            {
                Status = PreviewStatus.Searching;
                SourceName = null;
                SourceDisplayName = null;
                ChapterLabel = null;
                PageCount = null;
                Dir = null;
            }
        }

        public void MarkReady()
        {
            lock (Sync)
            {
                Status = PreviewStatus.Ready;
            }
        }

        public void Fail(string errorKey)
        {
            lock (Sync)
            {
                Status = PreviewStatus.Failed;
                ErrorKey = errorKey;
            }
        }

        public void MarkFinished() => Interlocked.Exchange(ref _finishedAtTicks, DateTime.UtcNow.Ticks);

        public void Cancel()
        {
            try { Cts.Cancel(); }
            catch (ObjectDisposedException)
            {
                // Already finished.
            }
        }
    }
}
