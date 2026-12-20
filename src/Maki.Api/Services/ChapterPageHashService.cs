namespace Maki.Api.Services;

public sealed record PageHashRun(int Hashed, int Failed, int Skipped, int Waiting);

public interface IChapterPageHasher {
    Task<PageEvidence?> HashAsync(ISource source, SourceChapter chapter, CancellationToken ct);
}

public class ChapterPageHasher(PageDownloader pageDownloader, ILogger<ChapterPageHasher> logger) : IChapterPageHasher {
    internal const string TempFolder = "maki-page-hashes";
    public async Task<PageEvidence?> HashAsync(ISource source, SourceChapter chapter, CancellationToken ct) {
        using var pages = await source.GetPagesAsync(chapter, ct);
        if (pages.Pages.Count == 0) return null;
        var dir = Path.Combine(Path.GetTempPath(), TempFolder, Guid.NewGuid().ToString("N"));
        try {
            var files = await pageDownloader.DownloadAsync(pages, source.Name, dir, null, ct, source as IPageClientSource);
            return files.Count == pages.Pages.Count ? await PageHashStore.OfAsync(files, logger, ct) : null;
        } finally {
            try { Directory.Delete(dir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

public static class PageHashStore {
    public static async Task<PageEvidence?> OfAsync(IReadOnlyList<string> files, ILogger logger, CancellationToken ct = default) {
        if (files.Count == 0) return null;
        var hashed = await StripHash.HashFilesAsync(files, ct,
            onPageError: (file, ex) => logger.LogDebug(ex, "Could not hash page {File}", Path.GetFileName(file)),
            onStripError: ex => logger.LogDebug(ex, "Could not make the page strip of {Files} pages", files.Count));
        return hashed is { Pages.Length: > 0 } result ? new PageEvidence(result.Pages, result.Strip) : null;
    }

    public static Task StoreAsync(MakiDbContext db, int mappingId, string sourceChapterId, PageEvidence evidence, CancellationToken ct) {
        var pages = ChapterPageMatch.Format(evidence.Pages);
        var strip = evidence.Strip is { } windows ? ChapterPageMatch.FormatStrip([.. windows]) : "";
        return db.ChapterSourceLinks.Where(l => l.SourceMappingId == mappingId && l.SourceChapterId == sourceChapterId)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.PageHashes, pages).SetProperty(l => l.StripHashes, strip), ct);
    }

    public static async Task<bool> WantedForAsync(MakiDbContext db, int seriesId, decimal? number, CancellationToken ct) {
        if (number is not { } n || n <= 0) return false;
        var floor = decimal.Floor(n);
        if (n != floor) return true;
        var numbers = await db.Chapters.AsNoTracking().Where(c => c.SeriesId == seriesId && c.Number != null).Select(c => c.Number!.Value).ToListAsync(ct);
        return numbers.Any(x => x > floor && x < floor + 1);
    }
}

public class ChapterPageHashService(MakiDbContext db, ChapterFoldPreviewService folds, SourceRegistry sourceRegistry,
    DownloadQueueService queue, IChapterPageHasher hasher, PageCountFailures failures, TimeProvider time, ILogger<ChapterPageHashService> logger) {
    public const int ChaptersPerRun = 40, ChaptersPerSeries = 12, BrowserChaptersPerRun = 10;

    public async Task<PageHashRun> RunAsync(int budget, CancellationToken ct, int? seriesId = null, IReadOnlyList<FoldFloor>? decided = null) {
        var floors = decided ?? (await folds.DecideAsync(seriesId, ct)).Floors;
        var waiting = floors.Where(f => f.MissingPages.Count > 0).OrderBy(f => f.MissingPages.Count).ThenBy(f => f.SeriesId)
            .ThenBy(f => f.Decision.Floor).SelectMany(f => f.MissingPages).DistinctBy(l => (l.MappingId, l.ChapterId)).ToList();
        var (hashed, failed, skipped, total) = await PageCountFailures.RunBatchAsync(
            waiting, budget, seriesId is null ? ChaptersPerSeries : budget, seriesId is null ? BrowserChaptersPerRun : budget,
            sourceRegistry, queue, failures.RecentHashes, time, logger, "hashing",
            s => s.Capabilities.HasFlag(SourceCapabilities.NeedsBrowser),
            async (source, link, token) => {
                if (await HashAllAsync(source, link, token) is not { Pages.Count: > 0 } hashes) return false;
                await PageHashStore.StoreAsync(db, link.MappingId, link.SourceChapterId, hashes, token);
                return true;
            }, ct);
        return new PageHashRun(hashed, failed, skipped, total);
    }

    async Task<PageEvidence?> HashAllAsync(ISource source, FoldLink link, CancellationToken ct) {
        List<PageEvidence> parts = [];
        foreach (var chapter in link.ToSourceChapters()) {
            if (await hasher.HashAsync(source, chapter, ct) is not { Pages.Count: > 0 } evidence) return null;
            parts.Add(evidence);
        }
        return parts.Count == 1 ? parts[0]
            : new PageEvidence([.. parts.SelectMany(p => p.Pages)],
                parts.All(p => p.Strip is { Count: > 0 }) ? [.. parts.SelectMany(p => p.Strip!)] : null);
    }
}
