using System.Globalization;
using System.Text.RegularExpressions;
using Maki.Core.Sources;
using Maki.Metadata.Catalogue;
using Maki.Metadata.MangaBaka;
using Maki.Sources.Custom;
using Maki.Sources.Suwayomi;
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Services;

/// <summary>What a pasted link turned out to be, beside the results it led to.</summary>
/// <param name="Status">One of the <see cref="CatalogueLinkStatus"/> values.</param>
/// <param name="Site">The source's or tracker's name, or the host of a site Maki does not know.</param>
/// <param name="Title">The title on the page, when a page was read.</param>
/// <param name="Names">The writers and artists the page credits.</param>
public sealed record CatalogueLink(
    string Status, string Site, string? Title = null, IReadOnlyList<string>? Names = null);

public static class CatalogueLinkStatus
{
    /// <summary>The series, by a tracker id or by its exact title.</summary>
    public const string Found = "found";

    /// <summary>The title is not in the catalogue; these share its credits or its words.</summary>
    public const string Suggested = "suggested";

    public const string None = "none";

    /// <summary>The series is above the caller's content rating.</summary>
    public const string Restricted = "restricted";

    /// <summary>No source reads this site, so nothing was fetched.</summary>
    public const string UnknownSite = "unknownSite";

    /// <summary>A known site, but not a series page: a chapter, a search, the front page.</summary>
    public const string NotSeries = "notSeries";

    public const string SourceOff = "sourceOff";
    public const string Failed = "failed";
}

/// <summary>
/// Answers a catalogue search whose text is a link: a tracker link by its id, a source's series page by the
/// tracker ids it publishes, else by its title and credits (<see cref="LinkedSeriesMatcher"/>).
/// <para>
/// Every signed-in user may search, so the only pages fetched are series pages of sources that are switched
/// on, through the source's own client. An address no source recognises is never requested.
/// </para>
/// </summary>
public sealed partial class CatalogueLinkService(
    SourceRegistry sources,
    SourceAvailability availability,
    MangaBakaLocalStore store,
    LinkedSeriesMatcher matcher,
    HiddenContentService hidden,
    KitsuReactionClient kitsu,
    IMemoryCache cache,
    ILogger<CatalogueLinkService> logger)
{
    private const int MaxLength = 2000;
    private const int MaxSuggestions = 40;
    private const int SuggestionBatch = 100;
    private static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan KeepPage = TimeSpan.FromMinutes(10);

    private static readonly (string Host, string Name)[] Trackers =
    [
        ("mangabaka.org", "MangaBaka"), ("mangabaka.dev", "MangaBaka"), ("anilist.co", "AniList"),
        ("myanimelist.net", "MyAnimeList"), ("mangaupdates.com", "MangaUpdates"),
        ("kitsu.app", "Kitsu"), ("kitsu.io", "Kitsu"),
    ];

    private sealed record Page(string Title, IReadOnlyList<string> Names, IReadOnlyDictionary<string, string> Ids);

    [GeneratedRegex(@"^/manga/([^/]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex KitsuPath();

    [GeneratedRegex(@"^[a-z0-9-]+(\.[a-z0-9-]+)*\.[a-z]{2,}/\S+$", RegexOptions.IgnoreCase)]
    private static partial Regex BareLink();

    /// <summary>
    /// The link a search text is, or null for ordinary text. Without a scheme it has to be on a site Maki
    /// knows, so a title that happens to look like an address is still searched for.
    /// </summary>
    public Uri? Parse(string? query)
    {
        var text = query?.Trim() ?? "";
        if (text.Length is 0 or > MaxLength || text.Any(char.IsWhiteSpace))
        {
            return null;
        }

        if (Uri.TryCreate(text, UriKind.Absolute, out var url) &&
            (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps))
        {
            return url;
        }

        return BareLink().IsMatch(text) && Uri.TryCreate("https://" + text, UriKind.Absolute, out url) &&
               (TrackerOf(url) is not null || SourcesOf(url).Any())
            ? url
            : null;
    }

    /// <param name="useLogins">Whether the caller may have a source read that only answers to the saved login.</param>
    public async Task<DiscoverSearchResponse> SearchAsync(
        Uri link, string maxContentRating, bool useLogins, CancellationToken ct = default)
    {
        if (!await store.IsAvailableAsync(ct))
        {
            throw new LocalCatalogueUnavailableException("error.recommendation.discoverNeedsLocalDb");
        }

        if (TrackerOf(link) is { } tracker)
        {
            IReadOnlyDictionary<string, string> ids = SourceExternalIds.FromUrls([link.GetLeftPart(UriPartial.Path)]);
            if (ids.Count == 0 && tracker == "Kitsu" && KitsuPath().Match(link.AbsolutePath) is { Success: true } path)
            {
                // Kitsu's own pages carry the series' name, and the catalogue only its number.
                try
                {
                    ids = await KitsuIdAsync(Uri.UnescapeDataString(path.Groups[1].Value), ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not look up a pasted Kitsu link");
                    return Answer(CatalogueLinkStatus.Failed, tracker);
                }

                if (ids.Count == 0)
                {
                    return Answer(CatalogueLinkStatus.None, tracker);
                }
            }

            return ids.Count == 0
                ? Answer(CatalogueLinkStatus.NotSeries, tracker)
                : await ByIdsAsync(ids, tracker, null, maxContentRating, ct) ?? Answer(CatalogueLinkStatus.None, tracker);
        }

        // A site can have two sources, a custom one beside a built-in one that is off, so an answer that
        // leads nowhere waits until the others were asked.
        DiscoverSearchResponse? failed = null;
        DiscoverSearchResponse? unread = null;
        foreach (var source in SourcesOf(link).Where(s => useLogins || !s.Capabilities.HasFlag(SourceCapabilities.NeedsLogin)))
        {
            if (!await availability.IsEnabledAsync(source.Name, ct))
            {
                unread ??= Answer(CatalogueLinkStatus.SourceOff, source.DisplayName);
                continue;
            }

            Page? page;
            try
            {
                page = await ReadAsync(source, link, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(
                    ex, "Could not read the pasted series page {Path} from {Source}", link.AbsolutePath, source.Name);
                failed ??= Answer(CatalogueLinkStatus.Failed, source.DisplayName);
                continue;
            }

            if (page is null)
            {
                unread ??= Answer(CatalogueLinkStatus.NotSeries, source.DisplayName);
                continue;
            }

            return await ByIdsAsync(page.Ids, source.DisplayName, page, maxContentRating, ct)
                   ?? await ByPageAsync(page, source.DisplayName, maxContentRating, ct);
        }

        return failed ?? unread ?? Answer(CatalogueLinkStatus.UnknownSite, StripWww(link.Host));
    }

    private async Task<Page?> ReadAsync(ISource source, Uri link, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PageTimeout);
        if (source is InvalidCustomSource broken)
        {
            throw new InvalidOperationException(broken.Reason);
        }

        if (await source.ResolveSeriesIdFromUrlAsync(link, timeout.Token) is not { } seriesId)
        {
            return null;
        }

        // Keyed on the source object, not its name: an edited custom source is a new one, and reads the page anew.
        var key = (nameof(CatalogueLinkService), source, seriesId);
        if (cache.TryGetValue(key, out Page? known))
        {
            return known;
        }

        var detail = await source.GetSeriesAsync(seriesId, timeout.Token);
        var ids = detail.ExternalIds;
        var complete = true;
        if (ids is null)
        {
            try
            {
                ids = await source.GetExternalIdsAsync(seriesId, timeout.Token);
            }
            catch (Exception ex) when (!timeout.IsCancellationRequested)
            {
                complete = false;
                logger.LogDebug(ex, "No tracker ids for {SeriesId} from {Source}", seriesId, source.Name);
            }
        }

        var page = new Page(detail.Title, detail.Authors ?? [], ids ?? new Dictionary<string, string>());
        return complete ? cache.Set(key, page, KeepPage) : page;
    }

    private async Task<IReadOnlyDictionary<string, string>> KitsuIdAsync(string slug, CancellationToken ct)
    {
        var key = (nameof(CatalogueLinkService), "kitsu", slug.ToLowerInvariant());
        if (cache.TryGetValue(key, out IReadOnlyDictionary<string, string>? known))
        {
            return known!;
        }

        var ids = SourceExternalIds.From((ExternalIdService.Kitsu, await kitsu.FindMangaIdAsync(slug, ct)));
        return cache.Set(key, ids, KeepPage);
    }

    /// <summary>The series tracker ids name, or null when the catalogue has none of them.</summary>
    private async Task<DiscoverSearchResponse?> ByIdsAsync(
        IReadOnlyDictionary<string, string> ids, string site, Page? page, string maxContentRating, CancellationToken ct)
    {
        foreach (var service in new[]
                 {
                     ExternalIdService.MangaBaka, ExternalIdService.AniList, ExternalIdService.Mal,
                     ExternalIdService.MangaUpdates, ExternalIdService.Kitsu
                 })
        {
            // GetAsync follows a merged series to the one it became, and leaves novels out.
            if (!ids.TryGetValue(service, out var raw) || await CatalogueIdAsync(service, raw, ct) is not { } id ||
                await store.GetAsync(id.ToString(CultureInfo.InvariantCulture), ct) is not { } metadata)
            {
                continue;
            }

            if (!ContentRating.Permits(metadata.ContentRating, maxContentRating))
            {
                return Answer(CatalogueLinkStatus.Restricted, site);
            }

            var items = await store.GetByIdsAsync(
                [long.Parse(metadata.ProviderId, CultureInfo.InvariantCulture)], ContentRating.Allowed(maxContentRating), ct);
            return Answer(CatalogueLinkStatus.Found, site, page, items);
        }

        return null;
    }

    private async Task<long?> CatalogueIdAsync(string service, string raw, CancellationToken ct)
    {
        if (service == ExternalIdService.MangaUpdates)
        {
            return (await store.GetIdsByMangaUpdatesIdsAsync([raw], ct)).TryGetValue(raw.ToLowerInvariant(), out var found)
                ? found
                : null;
        }

        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            return null;
        }

        MangaBakaLocalStore.ExternalSource? column = service switch
        {
            ExternalIdService.AniList => MangaBakaLocalStore.ExternalSource.AniList,
            ExternalIdService.Mal => MangaBakaLocalStore.ExternalSource.MyAnimeList,
            ExternalIdService.Kitsu => MangaBakaLocalStore.ExternalSource.Kitsu,
            _ => null
        };
        if (column is null)
        {
            return id;
        }

        return (await store.GetIdsByExternalIdsAsync(column.Value, [id], ct)).TryGetValue(id, out var mapped) ? mapped : null;
    }

    private async Task<DiscoverSearchResponse> ByPageAsync(Page page, string site, string maxContentRating, CancellationToken ct)
    {
        var match = await matcher.MatchAsync(page.Title, page.Names, maxContentRating, ct);
        var allowed = ContentRating.Allowed(maxContentRating);
        if (match.Certain)
        {
            return Answer(CatalogueLinkStatus.Found, site, page,
                await store.GetByIdsAsync(match.Ids.Take(MaxSuggestions).ToList(), allowed, ct), match.Credits);
        }

        if (match.AboveRating)
        {
            return Answer(CatalogueLinkStatus.Restricted, site);
        }

        // The never-show list holds for guesses, not for the series the link names. It goes before the cut,
        // so a creator whose best-known works are hidden still brings up the others.
        var shown = new List<long>();
        foreach (var batch in match.Ids.Chunk(SuggestionBatch))
        {
            var isHidden = await hidden.PredicateAsync(batch, ct);
            shown.AddRange(isHidden is null ? batch : batch.Where(id => !isHidden(id)));
            if (shown.Count >= MaxSuggestions)
            {
                break;
            }
        }

        var items = await store.GetByIdsAsync(shown.Take(MaxSuggestions).ToList(), allowed, ct);
        // Nothing says how the page's own series is rated, so a limited account is not told its name.
        var named = ContentRating.Permits(null, maxContentRating) ? page : null;
        return items.Count > 0
            ? Answer(CatalogueLinkStatus.Suggested, site, named, items, match.Credits)
            : Answer(CatalogueLinkStatus.None, site, named);
    }

    private static DiscoverSearchResponse Answer(
        string status, string site, Page? page = null, IReadOnlyList<MangaBakaRecommendation>? items = null,
        IReadOnlyList<ResolvedCredit>? credits = null) =>
        new(DiscoverSearchRequest.LinkMode, items ?? [], Credits: credits,
            Link: new CatalogueLink(status, site, page?.Title, page?.Names));

    private static string? TrackerOf(Uri link) =>
        Trackers.FirstOrDefault(t => IsHost(link.Host, t.Host)).Name;

    /// <summary>
    /// The sources for the link's site: by host, or for a second address like a mobile site, by its own link
    /// rule. Suwayomi sources are left out: theirs is the server's private address, which only admins may learn.
    /// </summary>
    private IEnumerable<ISource> SourcesOf(Uri link) =>
        sources.All.Where(s => s is not SuwayomiSource &&
                               (OnHost(s, link) || s.ResolveSeriesIdFromUrl(link) is not null));

    private static bool OnHost(ISource source, Uri link) =>
        Uri.TryCreate(source.BaseUrl, UriKind.Absolute, out var site) && IsHost(link.Host, StripWww(site.Host));

    private static bool IsHost(string host, string wanted) =>
        StripWww(host).Equals(wanted, StringComparison.OrdinalIgnoreCase);

    private static string StripWww(string host) =>
        host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
}
