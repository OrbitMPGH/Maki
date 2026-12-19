using System.Text.Json;
using Maki.Core.Configuration;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Indexers;
using Maki.Core.Parsing;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public record ReleaseDto(
    string Guid, string Title, long Size, string Indexer, int? Seeders, int? Leechers,
    string Protocol, string? DownloadUrl, string? MagnetUrl, string? InfoUrl, string? InfoHash = null)
{
    public Dtos.ReleaseParsedDto? Parsed { get; init; }
}

// Client-safe release view; download URLs carry indexer API keys and stay server-side.
public record ReleaseResultDto(
    string Guid, string Title, long Size, string Indexer, int? Seeders, int? Leechers,
    string Protocol, string? InfoUrl, string? InfoHash, Dtos.ReleaseParsedDto? Parsed)
{
    public static ReleaseResultDto From(ReleaseDto r, Dtos.ReleaseParsedDto? parsed) => new(
        IndexerLinks.WithoutApiKey(r.Guid)!, r.Title, r.Size, r.Indexer, r.Seeders,
        r.Leechers, r.Protocol, IndexerLinks.WithoutApiKey(r.InfoUrl), r.InfoHash, parsed);
}

public record ReleaseSearchResponse(
    string Query, IReadOnlyList<string> Tried, IReadOnlyList<ReleaseResultDto> Releases,
    int MinSeeders = UpgradeOptions.DefaultMinSeeders);

public record ReleaseInfo(
    string Guid, string Title, string Indexer, string? TorrentHash,
    string? ContentPath = null, bool? AddedBeforeGrab = null);

public record ReleaseSearchResult(string Query, IReadOnlyList<ReleaseDto> Releases)
{
    public IReadOnlyList<string> Tried { get; init; } = [Query];
    [System.Text.Json.Serialization.JsonIgnore]
    public IndexerBackend Backend { get; init; }
}

public sealed class ReleaseRefusedException(string key, string message) : InvalidOperationException(message)
{
    public const string SeriesNotFound = "error.release.seriesNotFound";
    public const string NoDownloadLink = "error.release.noDownloadLink";
    public const string IndexerNotConfigured = "error.release.indexerNotConfigured";
    public const string DownloadClientNotConfigured = "error.release.downloadClientNotConfigured";
    public const string SeriesArchived = "error.series.archived";
    public string Key { get; } = key;
}

public class ReleaseService(
    MakiDbContext db, IndexerRegistry indexers, TorrentClientRegistry torrentClients,
    SettingsService settings, ILogger<ReleaseService> logger,
    TorrentPollState? pollState = null, DownloadDiskHold? diskHold = null)
{
    public virtual async Task<ReleaseSearchResult> SearchAsync(int seriesId, string? query = null, CancellationToken ct = default)
    {
        var series = await db.Series.FindAsync([seriesId], ct)
            ?? throw new ReleaseRefusedException(ReleaseRefusedException.SeriesNotFound, "Series not found");
        if (series.ArchivedAt is not null)
            throw new ReleaseRefusedException(ReleaseRefusedException.SeriesArchived, "Series is archived");

        var indexerSettings = await GetIndexerSettingsAsync(ct);
        var indexer = indexers.For(indexerSettings.Backend);
        var candidates = string.IsNullOrWhiteSpace(query)
            ? SearchQuery.WithFallbacks(series.Title, series.OriginalTitle, series.AltTitles).ToList()
            : [query.Trim()];

        // Series with Japanese chapters keep falling back until a Japanese release turns up.
        var wanted = string.IsNullOrWhiteSpace(query) ? await WantedLanguageAsync(seriesId, ct) : null;
        var attempted = candidates[0];
        List<string> tried = [];
        string? firstHit = null;
        var done = false;
        var found = new Dictionary<string, ReleaseDto>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            attempted = candidate;
            tried.Add(candidate);
            var releases = await indexer.SearchAsync(indexerSettings, candidate, ct);
            var fresh = releases
                .Where(r => r.Protocol.Equals("torrent", StringComparison.OrdinalIgnoreCase))
                .Select(r => new ReleaseDto(
                    r.Guid, r.Title, r.Size, r.Indexer, r.Seeders, r.Leechers,
                    r.Protocol, r.DownloadUrl, r.MagnetUrl, r.InfoUrl, r.InfoHash))
                .ToList();
            foreach (var release in fresh) found.TryAdd(release.Guid, release);
            if (fresh.Count > 0) firstHit ??= candidate;
            if (found.Count > 0 && (wanted is null || found.Values.Any(r => ReleaseLanguage.Detect(r.Title) == wanted)))
            {
                done = true;
                break;
            }
            if (fresh.Count == 0) logger.LogInformation("No releases for '{Query}'", candidate);
        }

        var results = found.Values.OrderByDescending(r => r.Seeders ?? 0).ToList();
        return new ReleaseSearchResult(done ? attempted : firstHit ?? candidates[0], results)
        {
            Backend = indexerSettings.Backend,
            Tried = tried,
        };
    }

    private async Task<string?> WantedLanguageAsync(int seriesId, CancellationToken ct)
    {
        var languages = await db.Chapters.AsNoTracking()
            .Where(c => c.SeriesId == seriesId && c.Language != null)
            .Select(c => c.Language!).Distinct().ToListAsync(ct);
        return languages.Any(l => l.Split('-', '_')[0].Equals(ReleaseLanguage.Japanese, StringComparison.OrdinalIgnoreCase))
            ? ReleaseLanguage.Japanese : null;
    }

    public virtual async Task<DownloadQueueItem> GrabAsync(
        int seriesId, ReleaseDto release, DownloadOrigin origin, int? queuedByUserId, string? upgradeInfoJson,
        CancellationToken ct = default)
    {
        var series = await db.Series.Where(s => s.Id == seriesId).Select(s => new { s.ArchivedAt }).FirstOrDefaultAsync(ct)
            ?? throw new ReleaseRefusedException(ReleaseRefusedException.SeriesNotFound, "Series not found");
        if (series.ArchivedAt is not null)
            throw new ReleaseRefusedException(ReleaseRefusedException.SeriesArchived, "Series is archived");
        if (diskHold is not null) await diskHold.ThrowIfGrabHeldAsync(db, seriesId, ct);

        var client = await GetClientSettingsAsync(ct);
        if (release.MagnetUrl is null && release.DownloadUrl is null)
            throw new ReleaseRefusedException(ReleaseRefusedException.NoDownloadLink, "Release has no download link");

        var hash = await AddToClientAsync(release, client, ct);
        var item = new DownloadQueueItem
        {
            SeriesId = seriesId, Protocol = AcquisitionProtocol.Torrent, Status = QueueStatus.Downloading,
            Title = release.Title,
            ReleaseInfoJson = JsonSerializer.Serialize(new ReleaseInfo(release.Guid, release.Title, release.Indexer, hash)),
            QueuedAt = DateTime.UtcNow, SortOrder = await DownloadQueueService.NextSortOrderAsync(db, ct),
            Origin = origin, QueuedByUserId = queuedByUserId, UpgradeInfoJson = upgradeInfoJson
        };
        db.DownloadQueue.Add(item);
        await db.SaveChangesAsync(ct);
        pollState?.TorrentAdded();

        logger.LogInformation("Grabbed '{Title}' from {Indexer} for series {SeriesId}", release.Title, release.Indexer, seriesId);
        return item;
    }

    // Fetch .torrent files so we know the infohash up front; fall back to passing the URL on failure.
    private async Task<string?> AddToClientAsync(ReleaseDto release, TorrentClientSettings client, CancellationToken ct)
    {
        var driver = torrentClients.For(client.Kind);
        if (release.MagnetUrl is { } magnet)
            return await driver.AddAsync(client, magnet, ct) ?? TorrentInfoHash.FromMagnet(magnet) ?? NormalizedInfoHash(release.InfoHash);

        var url = release.DownloadUrl!;
        TorrentLink? link = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var indexer = indexers.For(await ActiveBackendAsync(ct));
            link = await indexer.FetchTorrentAsync(url, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or UriFormatException ||
                                   (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Could not fetch the torrent file for '{Title}' ({Error}); handing {Client} the link instead",
                release.Title, ex.Message, client.Kind.DisplayName());
        }

        if (link?.Magnet is { } redirected)
            return await driver.AddAsync(client, redirected, ct) ?? TorrentInfoHash.FromMagnet(redirected) ?? NormalizedInfoHash(release.InfoHash);
        if (link?.File is { } file && TorrentInfoHash.FromTorrentFile(file) is { } hash)
        {
            await driver.AddFileAsync(client, file, hash, ct);
            return hash;
        }
        if (link is not null)
            logger.LogWarning("The download link for '{Title}' did not serve a torrent file; handing {Client} the link instead",
                release.Title, client.Kind.DisplayName());

        return await driver.AddAsync(client, url, ct) ?? NormalizedInfoHash(release.InfoHash);
    }

    private static string? NormalizedInfoHash(string? hash) =>
        string.IsNullOrWhiteSpace(hash) ? null : TorrentInfoHash.FromMagnet($"xt=urn:btih:{hash.Trim()}");

    public virtual Task<IndexerBackend> ActiveBackendAsync(CancellationToken ct) =>
        IndexerSettingsStore.ActiveBackendAsync(settings, ct);

    public async Task<IndexerSettings> GetIndexerSettingsAsync(CancellationToken ct)
    {
        var indexerSettings = await IndexerSettingsStore.LoadAsync(settings, ct);
        return indexerSettings.IsConfigured
            ? indexerSettings
            : throw new ReleaseRefusedException(ReleaseRefusedException.IndexerNotConfigured,
                $"{indexerSettings.Backend.DisplayName()} is not configured (Settings, Downloads, Indexer)");
    }

    public async Task<TorrentClientSettings> GetClientSettingsAsync(CancellationToken ct)
    {
        var client = await DownloadClientSettingsStore.LoadAsync(settings, ct);
        return !string.IsNullOrWhiteSpace(client.Url)
            ? client
            : throw new ReleaseRefusedException(ReleaseRefusedException.DownloadClientNotConfigured,
                "No download client is configured (Settings, Downloads)");
    }

    public async Task<(string? From, string? To)> GetClientPathMapAsync(CancellationToken ct) => (
        await settings.GetAsync(SettingKeys.DownloadClientPathMapFrom, ct),
        await settings.GetAsync(SettingKeys.DownloadClientPathMapTo, ct));
}
