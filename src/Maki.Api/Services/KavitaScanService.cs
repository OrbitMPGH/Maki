using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Paths;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Debounced Kavita notifications. Callers queue a series folder whenever files
/// land or change; a background loop flushes the distinct folders to Kavita's
/// scan-folder endpoint (so a 100-chapter batch triggers one scan per flush, not
/// 100). After each scan request it also pushes series metadata Kavita can't get
/// from ComicInfo.xml — the MangaBaka poster as the series cover, web links, and
/// publication status — retrying until Kavita's delayed scan has actually created
/// the series. No-op (pending work is dropped) while Kavita isn't configured.
/// </summary>
public class KavitaScanService(
    KavitaClient kavita,
    IAppSettings settings,
    IServiceScopeFactory scopeFactory,
    ILogger<KavitaScanService> logger) : BackgroundService
{
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(30);
    /// <summary>Kavita runs scan-folder scans ~1 minute after they're requested.</summary>
    private static readonly TimeSpan PushDelay = TimeSpan.FromSeconds(60);
    private const int MaxPushAttempts = 8;
    /// <summary>A failed scan request is retried after 1, 2 and 4 minutes, then dropped.</summary>
    internal static readonly TimeSpan ScanRetryBase = TimeSpan.FromMinutes(1);
    internal const int MaxScanAttempts = 4;
    private static readonly TimeSpan HoldCheckInterval = TimeSpan.FromHours(1);

    /// <param name="NewCover">Somebody chose the cover in Maki, so it goes over a locked one.</param>
    private sealed record PushWork(string SeriesFolder, DateTime NotBefore, int AttemptsLeft, bool NewCover = false);

    private sealed record ScanWork(int SeriesId, DateTime NotBefore, int Attempts);

    private readonly ConcurrentDictionary<string, ScanWork> _pendingScans = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, PushWork> _pendingPushes = new();

    /// <summary>Queue a series folder (Maki-side absolute path) for a Kavita scan + metadata push on the next flush.</summary>
    public void QueueScan(string seriesFolderPath, int seriesId) =>
        _pendingScans[seriesFolderPath] = new ScanWork(seriesId, DateTime.MinValue, 0);

    internal IReadOnlyCollection<string> PendingScans => [.. _pendingScans.Keys];

    /// <summary>
    /// Queue only the metadata/cover push (no scan) — for when Maki-side
    /// metadata changed but the files didn't.
    /// </summary>
    /// <param name="newCover">
    /// The cover was chosen in Maki just now. Every upload locks the cover in Kavita, so without this a
    /// cover from Maki could never be replaced from Maki.
    /// </param>
    public void QueuePush(string seriesFolderPath, int seriesId, bool newCover = false) =>
        Queue(seriesId, new PushWork(seriesFolderPath, DateTime.UtcNow, MaxPushAttempts, newCover));

    private void Queue(int seriesId, PushWork work) => _pendingPushes.AddOrUpdate(
        seriesId, work, (_, waiting) => work with { NewCover = work.NewCover || waiting.NewCover });

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(FlushInterval);
        var nextHoldCheck = DateTime.MinValue;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (DateTime.UtcNow >= nextHoldCheck)
                {
                    nextHoldCheck = DateTime.UtcNow + HoldCheckInterval;
                    await QueueHeldAsync(stoppingToken);
                }

                if (_pendingScans.IsEmpty && _pendingPushes.IsEmpty)
                {
                    continue;
                }

                await FlushAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Kavita notification flush failed");
            }
        }
    }

    /// <summary>
    /// Queues the scans a <see cref="KavitaNumberHold"/> still waits for: a restart forgets a queued one, and one
    /// Kavita refused too often is dropped, which would leave the series held for good.
    /// </summary>
    internal async Task QueueHeldAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        foreach (var (seriesId, folder) in await KavitaNumberHold.UnscannedAsync(
                     scope.ServiceProvider.GetRequiredService<MakiDbContext>(), ct))
        {
            _pendingScans.TryAdd(folder, new ScanWork(seriesId, DateTime.MinValue, 0));
        }
    }

    internal async Task FlushAsync(CancellationToken ct, DateTime? at = null)
    {
        var now = at ?? DateTime.UtcNow;
        var url = await settings.GetAsync(SettingKeys.KavitaUrl, ct);
        var apiKey = await settings.GetAsync(SettingKeys.KavitaApiKey, ct);
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(apiKey))
        {
            _pendingScans.Clear();
            _pendingPushes.Clear();
            return;
        }

        var mapFrom = await settings.GetAsync(SettingKeys.KavitaPathMapFrom, ct);
        var mapTo = await settings.GetAsync(SettingKeys.KavitaPathMapTo, ct);

        foreach (var (folder, scan) in _pendingScans.ToArray())
        {
            if (scan.NotBefore > now || !_pendingScans.TryRemove(new KeyValuePair<string, ScanWork>(folder, scan)))
            {
                continue;
            }

            var mapped = PathRemapper.Map(folder, mapFrom, mapTo);
            try
            {
                try
                {
                    await kavita.ScanFolderAsync(url, apiKey, mapped, ct);
                }
                catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.BadRequest && mapped.Contains(".."))
                {
                    await ScanWithoutPathAsync(scan.SeriesId, mapped, url, apiKey, ct);
                }

                logger.LogInformation("Asked Kavita to scan {Folder}", mapped);
                Queue(scan.SeriesId, new PushWork(folder, now + PushDelay, MaxPushAttempts));
                using var scope = scopeFactory.CreateScope();
                await KavitaNumberHold.ScanAskedAsync(
                    scope.ServiceProvider.GetRequiredService<MakiDbContext>(), scan.SeriesId, now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var attempts = scan.Attempts + 1;
                if (attempts < MaxScanAttempts)
                {
                    var wait = ScanRetryBase * Math.Pow(2, attempts - 1);
                    logger.LogWarning(ex, "Kavita scan-folder failed for {Folder}; retrying in {Wait}", mapped, wait);
                    _pendingScans.TryAdd(folder, scan with { NotBefore = now + wait, Attempts = attempts });
                }
                else
                {
                    logger.LogWarning(ex, "Kavita scan-folder failed for {Folder} after {Attempts} attempts; giving up",
                        mapped, attempts);
                }
            }
        }

        foreach (var (seriesId, work) in _pendingPushes.ToArray())
        {
            if (work.NotBefore > now)
            {
                continue;
            }

            var last = work.AttemptsLeft <= 1;
            var done = false;
            try
            {
                done = await PushSeriesAsync(seriesId, work, url, apiKey, mapFrom, mapTo, ct);
                if (!done && last)
                {
                    logger.LogInformation(
                        "Series {SeriesId} never appeared in Kavita — skipping metadata push (folder outside its libraries?)",
                        seriesId);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning("Kavita metadata push failed for series {SeriesId}, {Next}: {Error}",
                    seriesId, last ? "giving up" : "trying again", ex.Message);
            }

            // Only the work this pass did: a new one may have been queued meanwhile.
            if (done || last)
            {
                _pendingPushes.TryRemove(new KeyValuePair<int, PushWork>(seriesId, work));
            }
            else
            {
                _pendingPushes.TryUpdate(seriesId, work with { AttemptsLeft = work.AttemptsLeft - 1 }, work);
            }
        }
    }

    /// <summary>
    /// Kavita refuses any path with ".." in it, also inside a name, as in "Some Title... (2018)". The series is
    /// scanned by its id then, or the library while Kavita does not have the series yet.
    /// </summary>
    private async Task ScanWithoutPathAsync(int seriesId, string mapped, string url, string apiKey, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var series = await scope.ServiceProvider.GetRequiredService<MakiDbContext>().Series.FindAsync([seriesId], ct);
        if (series is not null &&
            await kavita.FindSeriesAsync(url, apiKey, [series.Title, series.FolderName], mapped, ct) is { LibraryId: > 0 } known)
        {
            await kavita.ScanSeriesAsync(url, apiKey, known.LibraryId, known.Id, ct);
        }
        else if ((await kavita.GetLibrariesAsync(url, apiKey, ct)).Find(l => l.Holds(mapped)) is { } library)
        {
            await kavita.ScanLibraryAsync(url, apiKey, library.Id, ct);
        }
        else
        {
            logger.LogInformation("No Kavita library holds {Folder}; it is picked up by Kavita's own scan", mapped);
        }
    }

    /// <summary>
    /// Pushes cover + metadata for one series. Returns false when the series
    /// isn't in Kavita yet (its scan may still be pending) so the caller retries.
    /// </summary>
    private async Task<bool> PushSeriesAsync(
        int seriesId, PushWork work, string url, string apiKey, string? mapFrom, string? mapTo, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var series = await db.Series.FindAsync([seriesId], ct);
        if (series is null)
        {
            return true; // deleted in the meantime
        }

        var mapped = PathRemapper.Map(work.SeriesFolder, mapFrom, mapTo);
        var kavitaSeries = await kavita.FindSeriesAsync(url, apiKey, [series.Title, series.FolderName], mapped, ct);
        if (kavitaSeries is null)
        {
            return false;
        }

        // Cover: upload the MangaBaka poster unless a cover is already locked —
        // either set by the user (respect it) or by an earlier push (no-op anyway).
        Exception? coverFailure = null;
        if (series.CoverPath is { } coverPath && File.Exists(coverPath) && (work.NewCover || !kavitaSeries.CoverImageLocked))
        {
            try
            {
                await kavita.UploadSeriesCoverAsync(url, apiKey, kavitaSeries.Id,
                    await File.ReadAllBytesAsync(coverPath, ct), ct);
                logger.LogInformation("Pushed cover to Kavita for {Series}", series.Title);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                coverFailure = ex;
            }
        }

        await PushMetadataAsync(db, series, kavitaSeries.Id, url, apiKey, ct);
        return coverFailure is null
            ? true
            : throw new InvalidOperationException($"the cover was refused: {coverFailure.Message}", coverFailure);
    }

    /// <summary>What the last push set, kept in <see cref="Series.KavitaSentJson"/>.</summary>
    private sealed record Sent(int? Status, int? Year, string? Links);

    /// <summary>
    /// Links, status and year. What somebody set or locked in Kavita stays: Maki only replaces its own links,
    /// and a locked status or year only when it is the one Maki sent.
    /// </summary>
    private async Task PushMetadataAsync(
        MakiDbContext db, Series series, int kavitaSeriesId, string url, string apiKey, CancellationToken ct)
    {
        var metadata = await kavita.GetSeriesMetadataAsync(url, apiKey, kavitaSeriesId, ct);
        if (metadata is null)
        {
            return;
        }

        var before = metadata.ToJsonString();
        var sent = series.KavitaSentJson is { } json ? JsonSerializer.Deserialize<Sent>(json) : null;
        var now = sent ?? new Sent(null, null, null);

        var links = SeriesWebLinks.For(series);
        var present = Links(Text("webLinks"));
        // Before the first push that records the links, a MangaBaka link of another series says that Maki wrote
        // the set for an earlier match, so the links of Maki's own form beside it are from that match too.
        var earlierMatch = sent?.Links is null && present.Except(links).Any(SeriesWebLinks.IsMangaBaka);
        var kept = present.Except(Links(sent?.Links)).Where(link => !earlierMatch || !SeriesWebLinks.IsMakiForm(link));
        metadata["webLinks"] = string.Join(',', links.Union(kept));
        now = now with { Links = string.Join(',', links) };

        if (MapPublicationStatus(series.Status) is { } status && !StatusIsKavitas(status.Value))
        {
            metadata["publicationStatus"] = status.Value;
            // Lock only what ComicInfo can't express (scans would reset Hiatus /
            // Cancelled to Ongoing). Ongoing/Ended stay unlocked so Kavita can
            // upgrade Ended → Completed itself once every chapter is present.
            metadata["publicationStatusLocked"] = status.Lock;
            now = now with { Status = status.Value };
        }

        if (series.Year is > 0 && !(Flag("releaseYearLocked") && Number("releaseYear") is var year && year != sent?.Year && year != series.Year))
        {
            metadata["releaseYear"] = series.Year;
            metadata["releaseYearLocked"] = true;
            now = now with { Year = series.Year };
        }

        if (metadata.ToJsonString() != before)
        {
            await kavita.UpdateSeriesMetadataAsync(url, apiKey, metadata, ct);
            logger.LogInformation("Pushed metadata to Kavita for {Series} (Kavita series {Id})",
                series.Title, kavitaSeriesId);
        }

        if (now != sent)
        {
            var record = JsonSerializer.Serialize(now);
            await db.Series.Where(s => s.Id == series.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.KavitaSentJson, record), ct);
        }

        string? Text(string key) => metadata[key]?.GetValue<string>();
        int? Number(string key) => metadata[key]?.GetValue<int>();
        bool Flag(string key) => metadata[key]?.GetValue<bool>() == true;

        bool StatusIsKavitas(int wanted)
        {
            var current = Number("publicationStatus");
            // Kavita raises Ended to Completed by itself once every chapter is there.
            if (wanted == Ended && current == Completed)
            {
                return true;
            }

            // Before Maki kept what it sent, a locked Hiatus or Cancelled was most likely its own.
            var ours = current is Hiatus or Cancelled && (sent?.Status is null || sent.Status == current);
            return Flag("publicationStatusLocked") && !ours;
        }
    }

    private static List<string> Links(string? joined) =>
        [.. (joined ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private const int OnGoing = 0, Hiatus = 1, Completed = 2, Cancelled = 3, Ended = 4;

    /// <summary>As Kavita's PublicationStatus.</summary>
    private static (int Value, bool Lock)? MapPublicationStatus(SeriesStatus status) => status switch
    {
        SeriesStatus.Ongoing => (OnGoing, false),
        SeriesStatus.Hiatus => (Hiatus, true),
        SeriesStatus.Cancelled => (Cancelled, true),
        SeriesStatus.Completed => (Ended, false),
        _ => null
    };
}
