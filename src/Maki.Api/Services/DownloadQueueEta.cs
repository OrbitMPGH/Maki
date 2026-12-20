namespace Maki.Api.Services;

public sealed record QueueSeriesEtaDto(int SeriesId, double? Seconds, bool Held);
public sealed record QueueEtaDto(double? QueueSeconds, IReadOnlyList<QueueSeriesEtaDto> Series, bool Held);

public class DownloadQueueEta(IServiceScopeFactory scopeFactory, TimeProvider time, IAppSettings settings,
    DownloadPauseService? pauses = null, DownloadDiskHold? diskHold = null) {
    public const int MinSourceSamples = 3;
    public const int MinPooledSamples = 5;
    public static readonly TimeSpan HistoryWindow = Days(7);
    const int MaxSamples = 500;
    const int DefaultWorkers = 2;
    const int MaxWorkers = 8;
    public sealed record Sample(string? Source, int Pages, DateTime Start, DateTime End);
    public sealed record Work(int SeriesId, string? Source, int? PagesLeft, bool InFlight, DateTime? NotBefore);
    record Rate(double PagesPerMinute, double PagesPerChapter, int Parallel);
    public async Task<QueueEtaDto> EstimateAsync(MakiDbContext db, CancellationToken ct = default) {
        var now = time.GetUtcNow().UtcDateTime;
        var pause = pauses is null ? DownloadPauseState.None : await pauses.ActiveAsync(ct);
        var heldRoots = (diskHold?.HeldRootIds ?? []).ToHashSet();
        using var scope = scopeFactory.CreateScope();
        var all = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var since = now - HistoryWindow;
        var samples = await all.DownloadQueue
            .Where(q => q.Protocol == AcquisitionProtocol.Scraper && q.Status == QueueStatus.Completed && q.StartedAt != null && q.CompletedAt != null && q.CompletedAt >= since && q.PagesTotal > 0)
            .OrderByDescending(q => q.CompletedAt)
            .Take(MaxSamples)
            .Select(q => new Sample(q.SourceMapping != null ? q.SourceMapping.SourceName : null, q.PagesTotal, q.StartedAt!.Value, q.CompletedAt!.Value))
            .ToListAsync(ct);
        var rows = await all.DownloadQueue
            .Where(
            q => q.Protocol == AcquisitionProtocol.Scraper && (q.Status == QueueStatus.Resolving || q.Status == QueueStatus.Queued || q.Status == QueueStatus.RateLimited || q.Status == QueueStatus.FetchingPages || q.Status == QueueStatus.Downloading || q.Status == QueueStatus.Validating || q.Status == QueueStatus.Packaging || q.Status == QueueStatus.Importing))
            .OrderBy(q => q.Priority)
            .ThenBy(q => q.SortOrder)
            .ThenBy(q => q.QueuedAt)
            .Select(
        q => new { q.SeriesId, q.Series!.RootFolderId, Source = q.SourceMapping != null ? q.SourceMapping.SourceName : null, q.Status, q.PagesTotal, q.PagesDone, q.NextAttempt})
            .ToListAsync(ct);
        List<Work> work = [];
        HashSet<int> heldSeries = [];
        foreach (var row in rows) {
            var inFlight = row.Status is not (QueueStatus.Resolving or QueueStatus.Queued or QueueStatus.RateLimited);
            var held = !inFlight &&
                       (pause.All is not null || pause.PausedSeries.ContainsKey(row.SeriesId) ||
                        heldRoots.Contains(row.RootFolderId) ||
                        (row.Source is { } source && pause.Sources.ContainsKey(source)));
            if (held) {
                heldSeries.Add(row.SeriesId);
                continue;
            }
            work.Add(
        new Work(
                row.SeriesId, row.Source, row.PagesTotal > 0 ? Max(0, row.PagesTotal - row.PagesDone) : null, inFlight,
                row.NextAttempt is { } next && next > now ? next : null));
        }
        var workers = await WorkersAsync(ct);
        var finish = Simulate(samples, work, workers, now);
        var queueSeconds = finish is null ? null : work.Count == 0 ? (double?)0 : finish.Values.DefaultIfEmpty(0).Max();
        var seriesIds = work.Select(w => w.SeriesId).Concat(heldSeries).Distinct().ToList();
        var visible = (await db.Series.Where(s => seriesIds.Contains(s.Id)).Select(s => s.Id).ToListAsync(ct)).ToHashSet();
        var series = seriesIds.Where(visible.Contains)
            .Select(
            id => finish is not null && finish.TryGetValue(id, out var seconds) ? new QueueSeriesEtaDto(id, seconds, false) : new QueueSeriesEtaDto(id, null, heldSeries.Contains(id) && work.All(w => w.SeriesId != id)))
            .ToList();
        return new QueueEtaDto(pause.All is not null ? null : queueSeconds, series, pause.All is not null);
    }

    async Task<int> WorkersAsync(CancellationToken ct) =>
        int.TryParse(await settings.GetAsync(DownloadConcurrentChapters, ct), out var configured)
            ? Clamp(configured, 1, MaxWorkers)
            : DefaultWorkers;
    public static Dictionary<int, double>? Simulate(IReadOnlyList<Sample> samples, IReadOnlyList<Work> work, int workers, DateTime now) {
        var usable = samples.Where(s => s.End > s.Start && s.Pages > 0).ToList();
        if (usable.Count < MinPooledSamples) return null;
        workers = Max(1, workers);
        var pooled = RateOf(usable, workers);
        var rates = usable.Where(s => s.Source is not null).GroupBy(s => s.Source!).Where(g => g.Count() >= MinSourceSamples)
            .ToDictionary(g => g.Key, g => RateOf(g.ToList(), workers));
        var free = new double[workers];
        var running = new Dictionary<string, List<double>>();
        Dictionary<int, double> done = [];

        foreach (var row in work.Where(w => w.InFlight).Concat(work.Where(w => !w.InFlight))) {
            var rate = row.Source is { } name && rates.TryGetValue(name, out var own) ? own : pooled;
            var pages = row.PagesLeft ?? rate.PagesPerChapter;
            var minutes = pages / rate.PagesPerMinute;
            var slot = Array.IndexOf(free, free.Min());
            var start = Max(free[slot], row.NotBefore is { } at ? (at - now).TotalMinutes : 0);
            if (row.Source is { } source) {
                if (!running.TryGetValue(source, out var ends)) running[source] = ends = [];

                ends.RemoveAll(end => end <= start);
                while (ends.Count >= rate.Parallel) {
                    start = Max(start, ends.Min());
                    ends.RemoveAll(end => end <= start);
                }
                ends.Add(start + minutes);
            }
            free[slot] = start + minutes;
            done[row.SeriesId] = Max(done.GetValueOrDefault(row.SeriesId), (start + minutes) * 60);
        }
        return done;
    }

    static Rate RateOf(IReadOnlyList<Sample> samples, int workers) {
        var pages = samples.Sum(s => (double)s.Pages);
        var minutes = samples.Sum(s => (s.End - s.Start).TotalMinutes);
        var busy = BusyMinutes(samples);
        var parallel = busy > 0 ? (int)Round(minutes / busy) : 1;
        return new Rate(pages / minutes, pages / samples.Count, Clamp(parallel, 1, workers));
    }

    static double BusyMinutes(IEnumerable<Sample> samples) {
        double total = 0;
        DateTime? from = null, to = null;
        foreach (var s in samples.OrderBy(s => s.Start)) {
            if (to is { } end && s.Start <= end) {
                if (s.End > end) to = s.End;
                continue;
            }
            if (from is { } a && to is { } b) total += (b - a).TotalMinutes;
            from = s.Start;
            to = s.End;
        }
        if (from is { } x && to is { } y) total += (y - x).TotalMinutes;
        return total;
    }
}
