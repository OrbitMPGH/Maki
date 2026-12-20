namespace Maki.Api.Services;

public class KavitaScanService(KavitaClient kavita, IAppSettings settings, IServiceScopeFactory scopeFactory, ILogger<KavitaScanService> logger) : BackgroundService {
    static readonly TimeSpan FlushInterval = Secs(30);
    static readonly TimeSpan PushDelay = Secs(60);
    const int MaxPushAttempts = 8;
    internal static readonly TimeSpan ScanRetryBase = Mins(1);
    internal const int MaxScanAttempts = 4;
    record PushWork(string SeriesFolder, DateTime NotBefore, int AttemptsLeft);
    record ScanWork(int SeriesId, DateTime NotBefore, int Attempts);
    readonly ConcurrentDictionary<string, ScanWork> _pendingScans = new(OrdIgnoreCase);
    readonly ConcurrentDictionary<int, PushWork> _pendingPushes = new();
    public void QueueScan(string seriesFolderPath, int seriesId) =>
        _pendingScans[seriesFolderPath] = new ScanWork(seriesId, DateTime.MinValue, 0);
    internal IReadOnlyCollection<string> PendingScans => [.. _pendingScans.Keys];
    public void QueuePush(string seriesFolderPath, int seriesId) =>
        _pendingPushes[seriesId] = new PushWork(seriesFolderPath, UtcNow, MaxPushAttempts);
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        using var timer = new PeriodicTimer(FlushInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken)) {
            if (_pendingScans.IsEmpty && _pendingPushes.IsEmpty) continue;
            try { await FlushAsync(stoppingToken); } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; } catch (Exception ex) { logger.LogWarning(ex, "Kavita notification flush failed"); }
        }
    }

    internal async Task FlushAsync(CancellationToken ct, DateTime? at = null) {
        var now = at ?? UtcNow;
        var url = await settings.GetAsync(KavitaUrl, ct);
        var apiKey = await settings.GetAsync(KavitaApiKey, ct);
        if (Blank(url) || Blank(apiKey)) {
            _pendingScans.Clear();
            _pendingPushes.Clear();
            return;
        }
        var mapFrom = await settings.GetAsync(KavitaPathMapFrom, ct);
        var mapTo = await settings.GetAsync(KavitaPathMapTo, ct);
        foreach (var (folder, scan) in _pendingScans.ToArray()) {
            if (scan.NotBefore > now || !_pendingScans.TryRemove(new KeyValuePair<string, ScanWork>(folder, scan))) continue;
            var mapped = PathRemapper.Map(folder, mapFrom, mapTo);
            try {
                await kavita.ScanFolderAsync(url, apiKey, mapped, ct);
                logger.LogInformation("Asked Kavita to scan {Folder}", mapped);
                _pendingPushes[scan.SeriesId] = new PushWork(folder, now + PushDelay, MaxPushAttempts);
            } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
                var attempts = scan.Attempts + 1;
                if (attempts < MaxScanAttempts) {
                    var wait = ScanRetryBase * Pow(2, attempts - 1);
                    logger.LogWarning(ex, "Kavita scan-folder failed for {Folder}; retrying in {Wait}", mapped, wait);
                    _pendingScans.TryAdd(folder, scan with { NotBefore = now + wait, Attempts = attempts });
                } else
                    logger.LogWarning(ex, "Kavita scan-folder failed for {Folder} after {Attempts} attempts; giving up", mapped, attempts);
            }
        }
        foreach (var (seriesId, work) in _pendingPushes.ToArray()) {
            if (work.NotBefore > now) continue;
            bool done;
            try { done = await PushSeriesAsync(seriesId, work.SeriesFolder, url, apiKey, mapFrom, mapTo, ct); } catch (Exception ex) {
                logger.LogWarning(ex, "Kavita metadata push failed for series {SeriesId}", seriesId);
                done = true;
            }
            if (done || work.AttemptsLeft <= 1) {
                if (!done)
                    logger.LogInformation(
                        "Series {SeriesId} never appeared in Kavita — skipping metadata push (folder outside its libraries?)",
                        seriesId);
                _pendingPushes.TryRemove(seriesId, out _);
            } else _pendingPushes[seriesId] = work with { AttemptsLeft = work.AttemptsLeft - 1 };
        }
    }

    async Task<bool> PushSeriesAsync(int seriesId, string folder, string url, string apiKey, string? mapFrom, string? mapTo, CancellationToken ct) {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var series = await db.Series.FindAsync([seriesId], ct);
        if (series is null) return true;
        var mapped = PathRemapper.Map(folder, mapFrom, mapTo);
        var kavitaSeries = await kavita.FindSeriesAsync(url, apiKey, [series.Title, series.FolderName], mapped, ct);
        if (kavitaSeries is null) return false;

        if (series.CoverPath is { } coverPath && File.Exists(coverPath) && !kavitaSeries.CoverImageLocked) {
            await kavita.UploadSeriesCoverAsync(url, apiKey, kavitaSeries.Id, await File.ReadAllBytesAsync(coverPath, ct), ct);
            logger.LogInformation("Pushed cover to Kavita for {Series}", series.Title);
        }
        var metadata = await kavita.GetSeriesMetadataAsync(url, apiKey, kavitaSeries.Id, ct);
        if (metadata is null) return true;
        if (SeriesWebLinks.Joined(series) is { } webLinks) metadata["webLinks"] = webLinks;
        if (MapPublicationStatus(series.Status) is { } status) {
            metadata["publicationStatus"] = status.Value;

            metadata["publicationStatusLocked"] = status.Lock;
        }
        if (series.Year is > 0) {
            metadata["releaseYear"] = series.Year;
            metadata["releaseYearLocked"] = true;
        }
        await kavita.UpdateSeriesMetadataAsync(url, apiKey, metadata, ct);
        logger.LogInformation("Pushed metadata to Kavita for {Series} (Kavita series {Id})", series.Title, kavitaSeries.Id);
        return true;
    }

    static (int Value, bool Lock)? MapPublicationStatus(SeriesStatus status) => status switch {
        SeriesStatus.Ongoing => (0, false),
        SeriesStatus.Hiatus => (1, true),
        SeriesStatus.Cancelled => (3, true),
        SeriesStatus.Completed => (4, false),
        _ => null
    };
}
