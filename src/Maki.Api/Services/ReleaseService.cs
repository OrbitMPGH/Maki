using System.Text.Json;
using Maki.Core.Configuration;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Indexers;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public record ReleaseDto(
    string Guid,
    string Title,
    long Size,
    string Indexer,
    int? Seeders,
    int? Leechers,
    string Protocol,
    string? DownloadUrl,
    string? MagnetUrl,
    string? InfoUrl,
    string? InfoHash = null)
{
    /// <summary>
    /// How the release reads against the series' upgrade profile. Filled only on search results, and
    /// only when the series resolves to a profile.
    /// </summary>
    public Dtos.ReleaseParsedDto? Parsed { get; init; }

    /// <summary>Set for an archive a linked source lists, which Maki downloads itself.</summary>
    public DirectRelease? Direct { get; init; }
}

/// <summary>
/// A release as a client sees it. The download link is the indexer's proxy URL and carries its API key,
/// so it stays on the server; a grab names the release by guid and the server resolves the link.
/// </summary>
public record ReleaseResultDto(
    string Guid,
    string Title,
    long Size,
    string Indexer,
    int? Seeders,
    int? Leechers,
    string Protocol,
    string? InfoUrl,
    string? InfoHash,
    Dtos.ReleaseParsedDto? Parsed)
{
    public static ReleaseResultDto From(ReleaseDto release, Dtos.ReleaseParsedDto? parsed) => new(
        IndexerLinks.WithoutApiKey(release.Guid)!, release.Title, release.Size, release.Indexer, release.Seeders,
        release.Leechers, release.Protocol, IndexerLinks.WithoutApiKey(release.InfoUrl),
        release.InfoHash, parsed);
}

/// <summary><see cref="Tried"/> lists every query sent, in order, so the dialog can say what an empty search covered.</summary>
/// <param name="MinSeeders">The fewest seeders Maki takes a release with on its own, so the dialog can mark the ones below it.</param>
/// <param name="IndexerFailed">The indexer did not answer, so these are only the linked sources' releases.</param>
public record ReleaseSearchResponse(
    string Query, IReadOnlyList<string> Tried, IReadOnlyList<ReleaseResultDto> Releases,
    int MinSeeders = UpgradeOptions.DefaultMinSeeders, bool IndexerFailed = false);

/// <summary>
/// Payload persisted on torrent and direct queue items (DownloadQueueItem.ReleaseInfoJson). <see cref="ContentPath"/>
/// is where the client said the finished download is, as the client sees it (before the path map), so
/// the files can still be found once the client no longer lists the torrent. <see cref="AddedBeforeGrab"/>
/// says the client already had the torrent when Maki grabbed it (a duplicate add the client accepted, or a
/// torrent claimed by name), so it is the user's and Maki never removes it; null until the poll first sees it.
/// <see cref="RequestedChapterIds"/> is set on a volume taken in place of chapters (<see cref="VolumeSubstitution"/>):
/// those chapters, until it settles. Set at all, even empty, it means the import may not take a chapter off any file.
/// <see cref="ContentFiles"/> names the torrent's own files under <see cref="ContentPath"/> when that is a folder
/// other downloads share (<see cref="Core.Download.ClientTorrent.SharesFolder"/>); null otherwise.
/// </summary>
public record ReleaseInfo(
    string Guid,
    string Title,
    string Indexer,
    string? TorrentHash,
    string? ContentPath = null,
    bool? AddedBeforeGrab = null,
    DirectRelease? Direct = null,
    IReadOnlyList<int>? RequestedChapterIds = null,
    IReadOnlyList<string>? ContentFiles = null)
{
    /// <summary>The <c>ChapterFile.SourceName</c> of the files imported from it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Provenance => Direct is { } direct ? DirectRelease.ProvenanceOf(direct.Source) : $"torrent:{Indexer}";

    [System.Text.Json.Serialization.JsonIgnore]
    public ReleaseSpan Span => Direct?.SpanOf(Title) ?? ReleaseTitleParser.Parse(Title).Span;
}

public record ReleaseSearchResult(string Query, IReadOnlyList<ReleaseDto> Releases)
{
    public IReadOnlyList<string> Tried { get; init; } = [Query];

    /// <summary>The indexer is set up and did not answer, and a linked source had releases to show anyway.</summary>
    public bool IndexerFailed { get; init; }

    /// <summary>The backend that answered; release guids and links only mean something to it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IndexerBackend Backend { get; init; }
}

/// <summary>A release search or grab refused for a reason the caller can show, with its catalogue key.</summary>
public sealed class ReleaseRefusedException(string key, string message) : InvalidOperationException(message)
{
    public const string SeriesNotFound = "error.release.seriesNotFound";
    public const string NoDownloadLink = "error.release.noDownloadLink";
    public const string IndexerNotConfigured = "error.release.indexerNotConfigured";
    public const string DownloadClientNotConfigured = "error.release.downloadClientNotConfigured";
    public const string SeriesArchived = "error.series.archived";
    public const string AlreadyQueued = "error.release.alreadyQueued";

    /// <summary>The release's source is unlinked, switched off or signed out, which can change back.</summary>
    public const string DirectUnavailable = "error.release.directUnavailable";
    public const string DirectGone = "error.release.directGone";
    public const string DirectChanged = "error.release.directChanged";

    public string Key { get; } = key;
}

public class ReleaseService(
    MakiDbContext db,
    IndexerRegistry indexers,
    TorrentClientRegistry torrentClients,
    SettingsService settings,
    ILogger<ReleaseService> logger,
    TorrentPollState? pollState = null,
    DownloadDiskHold? diskHold = null,
    DirectReleaseService? directReleases = null,
    DownloadQueueService? queue = null)
{
    /// <summary>
    /// The indexer's releases and the linked sources' own. One failing does not hide the other: without an
    /// indexer, or with one that does not answer, the sources' releases stand alone.
    /// </summary>
    public virtual async Task<ReleaseSearchResult> SearchAsync(int seriesId, string? query = null, CancellationToken ct = default)
    {
        var series = await db.Series.FindAsync([seriesId], ct)
            ?? throw new ReleaseRefusedException(ReleaseRefusedException.SeriesNotFound, "Series not found");
        if (series.ArchivedAt is not null)
        {
            throw new ReleaseRefusedException(ReleaseRefusedException.SeriesArchived, "Series is archived");
        }

        IReadOnlyList<ReleaseDto> direct = directReleases is null ? [] : await directReleases.ListAsync(seriesId, ct);
        var configured = await IndexerSettingsStore.LoadAsync(settings, ct);
        if (!configured.IsConfigured && directReleases is not null && await directReleases.CanServeAsync(seriesId, ct))
        {
            return DirectOnly(indexerFailed: false);
        }

        try
        {
            var found = await SearchIndexerAsync(series, query, ct);
            return found with { Releases = [.. direct, .. found.Releases] };
        }
        catch (Exception ex) when (direct.Count > 0 && ex is HttpRequestException or InvalidOperationException or TaskCanceledException
                                       && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The indexer search for '{Title}' failed; showing what the linked sources have", series.Title);
            return DirectOnly(indexerFailed: true);
        }

        ReleaseSearchResult DirectOnly(bool indexerFailed)
        {
            var title = string.IsNullOrWhiteSpace(query) ? series.Title : query.Trim();
            return new ReleaseSearchResult(title, direct) { Backend = configured.Backend, Tried = [], IndexerFailed = indexerFailed };
        }
    }

    private async Task<ReleaseSearchResult> SearchIndexerAsync(Series series, string? query, CancellationToken ct)
    {
        var seriesId = series.Id;
        var indexerSettings = await GetIndexerSettingsAsync(ct);
        var indexer = indexers.For(indexerSettings.Backend);

        var candidates = string.IsNullOrWhiteSpace(query)
            ? SearchQuery.WithFallbacks(series.Title, series.OriginalTitle, series.AltTitles).ToList()
            : [query.Trim()];

        // A series with Japanese chapters is only done searching once a Japanese release has turned up: an
        // English title that finds an English pack must not stop the search before the Japanese title is
        // tried. Any other series stops at the first query with results, as before.
        var wanted = string.IsNullOrWhiteSpace(query)
            ? await WantedLanguageAsync(seriesId, ct)
            : null;
        var attempted = candidates[0];
        var tried = new List<string>();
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
            foreach (var release in fresh)
            {
                found.TryAdd(release.Guid, release);
            }

            if (fresh.Count > 0)
            {
                firstHit ??= candidate;
            }

            if (found.Count > 0 && (wanted is null || found.Values.Any(r => ReleaseLanguage.Detect(r.Title) == wanted)))
            {
                done = true;
                break;
            }

            if (fresh.Count == 0)
            {
                logger.LogInformation("No releases for '{Query}'", candidate);
            }
        }

        var results = found.Values.OrderByDescending(r => r.Seeders ?? 0).ToList();
        // Nothing found anywhere: the main title, not the last fallback, so the box doesn't read as if
        // only an alt title was searched.
        return new ReleaseSearchResult(done ? attempted : firstHit ?? candidates[0], results)
        {
            Backend = indexerSettings.Backend,
            Tried = tried,
        };
    }

    /// <summary>"ja" when any of the series' chapters is marked Japanese, otherwise null.</summary>
    private async Task<string?> WantedLanguageAsync(int seriesId, CancellationToken ct)
    {
        var languages = await db.Chapters.AsNoTracking()
            .Where(c => c.SeriesId == seriesId && c.Language != null)
            .Select(c => c.Language!)
            .Distinct()
            .ToListAsync(ct);
        return languages.Any(l => l.Split('-', '_')[0].Equals(ReleaseLanguage.Japanese, StringComparison.OrdinalIgnoreCase))
            ? ReleaseLanguage.Japanese
            : null;
    }

    /// <param name="origin">What asked for it; an unattended grab notifies, a click does not.</param>
    /// <param name="queuedByUserId">Who clicked, or null for the volume search.</param>
    /// <param name="upgradeInfoJson">A serialised <c>TorrentUpgradeInfo</c> when the grab replaces files.</param>
    public virtual async Task<DownloadQueueItem> GrabAsync(
        int seriesId, ReleaseDto release, DownloadOrigin origin, int? queuedByUserId, string? upgradeInfoJson,
        CancellationToken ct = default)
    {
        await EnsureGrabbableAsync(seriesId, ct);
        if (release.Direct is { } direct)
        {
            return await GrabDirectAsync(seriesId, release, direct, origin, queuedByUserId, upgradeInfoJson, null, null, ct);
        }

        var client = await GetClientSettingsAsync(ct);
        if (release.MagnetUrl is null && release.DownloadUrl is null)
        {
            throw new ReleaseRefusedException(ReleaseRefusedException.NoDownloadLink, "Release has no download link");
        }

        var hash = await AddToClientAsync(release, client, ct);

        var item = new DownloadQueueItem
        {
            SeriesId = seriesId,
            Protocol = AcquisitionProtocol.Torrent,
            Status = QueueStatus.Downloading,
            Title = release.Title,
            ReleaseInfoJson = JsonSerializer.Serialize(new ReleaseInfo(release.Guid, release.Title, release.Indexer, hash)),
            QueuedAt = DateTime.UtcNow,
            SortOrder = await DownloadQueueService.NextSortOrderAsync(db, ct),
            Origin = origin,
            QueuedByUserId = queuedByUserId,
            UpgradeInfoJson = upgradeInfoJson
        };
        db.DownloadQueue.Add(item);
        await db.SaveChangesAsync(ct);
        pollState?.TorrentAdded();

        logger.LogInformation("Grabbed '{Title}' from {Indexer} for series {SeriesId}",
            release.Title, release.Indexer, seriesId);
        return item;
    }

    /// <summary>
    /// Queues a linked source's volume in place of <paramref name="chapterIds"/>. Refused when none of them is
    /// still needed; one another download took meanwhile is left to it.
    /// </summary>
    public async Task<DownloadQueueItem> GrabForChaptersAsync(
        int seriesId, ReleaseDto release, IReadOnlyList<int> chapterIds, DownloadOrigin origin, int? queuedByUserId,
        QueuePriority priority, CancellationToken ct)
    {
        await EnsureGrabbableAsync(seriesId, ct);
        return await GrabDirectAsync(seriesId, release, release.Direct!, origin, queuedByUserId, null, chapterIds, priority, ct);
    }

    private async Task EnsureGrabbableAsync(int seriesId, CancellationToken ct)
    {
        var series = await db.Series
            .Where(s => s.Id == seriesId)
            .Select(s => new { s.ArchivedAt })
            .FirstOrDefaultAsync(ct)
            ?? throw new ReleaseRefusedException(ReleaseRefusedException.SeriesNotFound, "Series not found");

        // The queue's own backstop never sees this row: it is inserted here, not through an Enqueue method.
        if (series.ArchivedAt is not null)
        {
            throw new ReleaseRefusedException(ReleaseRefusedException.SeriesArchived, "Series is archived");
        }

        if (diskHold is not null) await diskHold.ThrowIfGrabHeldAsync(db, seriesId, ct);
    }

    private async Task<DownloadQueueItem> GrabDirectAsync(
        int seriesId, ReleaseDto release, DirectRelease direct, DownloadOrigin origin, int? queuedByUserId,
        string? upgradeInfoJson, IReadOnlyList<int>? chapterIds, QueuePriority? priority, CancellationToken ct)
    {
        if (directReleases is null || queue is null)
        {
            throw new InvalidOperationException("Direct releases need the catalogue and the download queue");
        }

        await directReleases.EnsureCurrentAsync(seriesId, direct, ct);
        var item = new DownloadQueueItem
        {
            SeriesId = seriesId,
            Protocol = AcquisitionProtocol.Direct,
            Status = QueueStatus.Queued,
            Title = release.Title,
            SourceMappingId = direct.MappingId,
            SourceChapterId = direct.Path,
            QueuedAt = DateTime.UtcNow,
            SortOrder = await DownloadQueueService.NextSortOrderAsync(db, ct),
            Priority = priority ?? QueuePriorities.For(origin, bulk: false),
            Origin = origin,
            QueuedByUserId = queuedByUserId,
            UpgradeInfoJson = upgradeInfoJson
        };
        await DirectReleaseService.QueueGate.WaitAsync(ct);
        try
        {
            if (await DirectReleaseService.OnQueue(db, seriesId, direct.MappingId, direct.Path).AnyAsync(ct))
            {
                throw new ReleaseRefusedException(ReleaseRefusedException.AlreadyQueued, "The release is already on the queue");
            }

            if (chapterIds is not null)
            {
                chapterIds = await DirectReleaseService.StillNeededAsync(db, seriesId, chapterIds, ct);
                if (chapterIds.Count == 0)
                {
                    throw new ReleaseRefusedException(ReleaseRefusedException.AlreadyQueued, "Its chapters are already on the queue");
                }
            }

            item.ReleaseInfoJson = JsonSerializer.Serialize(new ReleaseInfo(release.Guid, release.Title, release.Indexer,
                TorrentHash: null, Direct: direct, RequestedChapterIds: chapterIds));

            db.DownloadQueue.Add(item);
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            DirectReleaseService.QueueGate.Release();
        }

        await queue.SignalAsync(item.Id, ct);

        logger.LogInformation("Queued '{Title}' from {Source} for series {SeriesId}", release.Title, direct.Source, seriesId);
        return item;
    }

    /// <summary>
    /// Adds the release and returns its infohash, so the completed-download job can find the torrent by
    /// hash. A .torrent link is fetched and uploaded rather than handed to the client as a URL, because
    /// a URL may leave the hash unknown and the job then has to guess which torrent is this one by when
    /// it was added, which fails when the client already had it. Only when the fetch fails does the URL
    /// go over as before, with whatever hash the client reports for it.
    /// </summary>
    private async Task<string?> AddToClientAsync(ReleaseDto release, TorrentClientSettings client, CancellationToken ct)
    {
        var driver = torrentClients.For(client.Kind);
        if (release.MagnetUrl is { } magnet)
        {
            return await driver.AddAsync(client, magnet, ct) ?? TorrentInfoHash.FromMagnet(magnet) ?? NormalizedInfoHash(release.InfoHash);
        }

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
        {
            return await driver.AddAsync(client, redirected, ct) ?? TorrentInfoHash.FromMagnet(redirected)
                ?? NormalizedInfoHash(release.InfoHash);
        }

        if (link?.File is { } file && TorrentInfoHash.FromTorrentFile(file) is { } hash)
        {
            await driver.AddFileAsync(client, file, hash, ct);
            return hash;
        }

        if (link is not null)
        {
            logger.LogWarning("The download link for '{Title}' did not serve a torrent file; handing {Client} the link instead",
                release.Title, client.Kind.DisplayName());
        }

        return await driver.AddAsync(client, url, ct) ?? NormalizedInfoHash(release.InfoHash);
    }

    /// <summary>The indexer's own hash, for a URL add the client reported nothing for, in the form the clients list.</summary>
    private static string? NormalizedInfoHash(string? hash) =>
        string.IsNullOrWhiteSpace(hash) ? null : TorrentInfoHash.FromMagnet($"xt=urn:btih:{hash.Trim()}");

    public virtual Task<IndexerBackend> ActiveBackendAsync(CancellationToken ct) =>
        IndexerSettingsStore.ActiveBackendAsync(settings, ct);

    /// <summary>The active backend's settings; refused when its URL or API key is missing.</summary>
    public async Task<IndexerSettings> GetIndexerSettingsAsync(CancellationToken ct)
    {
        var indexerSettings = await IndexerSettingsStore.LoadAsync(settings, ct);
        if (!indexerSettings.IsConfigured)
        {
            throw new ReleaseRefusedException(
                ReleaseRefusedException.IndexerNotConfigured,
                $"{indexerSettings.Backend.DisplayName()} is not configured (Settings, Downloads, Indexer)");
        }

        return indexerSettings;
    }

    public async Task<TorrentClientSettings> GetClientSettingsAsync(CancellationToken ct)
    {
        var client = await DownloadClientSettingsStore.LoadAsync(settings, ct);
        if (string.IsNullOrWhiteSpace(client.Url))
        {
            throw new ReleaseRefusedException(
                ReleaseRefusedException.DownloadClientNotConfigured, "No download client is configured (Settings, Downloads)");
        }

        return client;
    }

    /// <summary>
    /// Optional prefix rewrite from the download path the client reports to the one Maki can
    /// read, for when the client runs in a container with different mounts.
    /// </summary>
    public async Task<(string? From, string? To)> GetClientPathMapAsync(CancellationToken ct) => (
        await settings.GetAsync(SettingKeys.DownloadClientPathMapFrom, ct),
        await settings.GetAsync(SettingKeys.DownloadClientPathMapTo, ct));
}
