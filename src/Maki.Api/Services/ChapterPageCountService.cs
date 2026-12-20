namespace Maki.Api.Services;

public sealed record PageCountRun(int Counted, int Failed, int Skipped, int Waiting);

public sealed class PageCountFailures {
    static readonly TimeSpan RetryFailedAfter = Days(1);
    internal ConcurrentDictionary<(int MappingId, string SourceChapterId), DateTimeOffset> Recent { get; } = new();
    internal ConcurrentDictionary<(int MappingId, string SourceChapterId), DateTimeOffset> RecentHashes { get; } = new();

    internal static async Task<(int Done, int Failed, int Skipped, int Waiting)> RunBatchAsync(
        IReadOnlyList<FoldLink> waiting, int budget, int perSeriesLimit, int browserLimit,
        SourceRegistry sourceRegistry, DownloadQueueService queue,
        ConcurrentDictionary<(int MappingId, string SourceChapterId), DateTimeOffset> recent,
        TimeProvider time, ILogger logger, string verb, Func<ISource, bool> countsAsBrowser,
        Func<ISource, FoldLink, CancellationToken, Task<bool>> work, CancellationToken ct) {
        var now = time.GetUtcNow();
        var blocked = new HashSet<string>(await queue.HeldSourcesAsync(ct), OrdIgnoreCase);
        Dictionary<int, int> perSeries = [];
        var perBrowser = new Dictionary<string, int>(OrdIgnoreCase);
        int done = 0, failed = 0, skipped = 0, spent = 0;
        foreach (var link in waiting) {
            if (spent >= budget) break;
            if (perSeries.GetValueOrDefault(link.SeriesId) >= perSeriesLimit || blocked.Contains(link.SourceName) ||
                (recent.TryGetValue((link.MappingId, link.SourceChapterId), out var failedAt) && now - failedAt < RetryFailedAfter)) {
                skipped++;
                continue;
            }
            if (sourceRegistry.Find(link.SourceName) is not { } source || queue.CooldownRemaining(link.SourceName) > TimeSpan.Zero) {
                blocked.Add(link.SourceName);
                skipped++;
                continue;
            }
            if (countsAsBrowser(source)) {
                if (perBrowser.GetValueOrDefault(source.Name) >= browserLimit) {
                    blocked.Add(link.SourceName);
                    skipped++;
                    continue;
                }
                perBrowser[source.Name] = perBrowser.GetValueOrDefault(source.Name) + 1;
            }
            spent++;
            perSeries[link.SeriesId] = perSeries.GetValueOrDefault(link.SeriesId) + 1;
            try {
                if (await work(source, link, ct)) done++;
                else { recent[(link.MappingId, link.SourceChapterId)] = now; failed++; }
            } catch (Exception ex) when (RateLimitDetector.IsRateLimit(ex, out var retryAfter)) {
                var until = queue.EnterRateLimitCooldown(link.SourceName, retryAfter);
                logger.LogInformation("Page {Verb} rate-limited by {Source} until {Until:u}", verb, link.SourceName, until);
                blocked.Add(link.SourceName);
                failed++;
            } catch (Exception ex) when (!ct.IsCancellationRequested) {
                logger.LogDebug(ex, "Could not {Verb} pages of {Source} chapter {Chapter}", verb, link.SourceName, link.SourceChapterId);
                recent[(link.MappingId, link.SourceChapterId)] = now;
                failed++;
            }
        }
        if (done + failed > 0)
            logger.LogInformation("Page {Verb}: {Done} done ({Failed} failed, {Skipped} skipped, {Waiting} waiting)", verb, done, failed, skipped, waiting.Count);
        return (done, failed, skipped, waiting.Count);
    }
}

public class ChapterPageCountService(MakiDbContext db, ChapterFoldPreviewService folds, SourceRegistry sourceRegistry,
    DownloadQueueService queue, PageCountFailures failures, TimeProvider time, ILogger<ChapterPageCountService> logger) {
    public const int RequestsPerRun = 120, RequestsPerSeries = 30, BrowserRequestsPerRun = 20;

    public async Task<PageCountRun> RunAsync(int budget, CancellationToken ct, int? seriesId = null, IReadOnlyList<FoldFloor>? decided = null) {
        var floors = decided ?? (await folds.DecideAsync(seriesId, ct)).Floors;
        var waiting = floors.Where(f => f.Missing.Count > 0)
            .SelectMany(f => f.Missing.Select(l => (Link: l, Spans: f.Decision.Wholes.Concat(f.Decision.Parts.Keys).Distinct().Count() > 1)))
            .GroupBy(w => (w.Link.MappingId, w.Link.ChapterId)).OrderByDescending(g => g.Count())
            .ThenByDescending(g => g.Any(w => w.Spans)).Select(g => g.First().Link).ToList();
        var (counted, failed, skipped, total) = await PageCountFailures.RunBatchAsync(
            waiting, budget, seriesId is null ? RequestsPerSeries : budget, seriesId is null ? BrowserRequestsPerRun : budget,
            sourceRegistry, queue, failures.Recent, time, logger, "counting",
            s => s is not IPageCountSource && s.Capabilities.HasFlag(SourceCapabilities.NeedsBrowser),
            async (source, link, token) => {
                var pages = 0;
                foreach (var chapter in link.ToSourceChapters()) {
                    int count;
                    if (source is IPageCountSource counter) count = await counter.CountPagesAsync(chapter, token);
                    else { using var resolved = await source.GetPagesAsync(chapter, token); count = resolved.Pages.Count; }
                    if (count <= 0) return false;
                    pages += count;
                }
                if (pages <= 0) return false;
                await db.ChapterSourceLinks
                    .Where(l => l.ChapterId == link.ChapterId && l.SourceMappingId == link.MappingId && l.SourceChapterId == link.SourceChapterId)
                    .ExecuteUpdateAsync(s => s.SetProperty(l => l.PageCount, pages), token);
                return true;
            }, ct);
        return new PageCountRun(counted, failed, skipped, total);
    }
}
