using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.MangaDex;

/// <summary>
/// MangaDex source backed by the official JSON API (api.mangadex.org).
/// Page URLs come from the at-home network and expire after ~15 minutes,
/// so GetPagesAsync must be called at download time.
/// </summary>
public partial class MangaDexSource(IHttpClientFactory httpClientFactory)
    : IScanlationGroupSource, IChapterVolumeSource, IPublisherNumberingSource, IVolumeCoverSource
{
    public const string HttpClientName = "source-mangadex";

    private const int FeedPageSize = 500;
    private const int FeedOffsetCap = 10000;

    public string Name => "mangadex";
    public string DisplayName => "MangaDex";
    public string BaseUrl => "https://mangadex.org";
    public SourceCapabilities Capabilities => SourceCapabilities.SupportsLanguageFilter;

    /// <summary>Groups upload their own releases here, under their own name, rather than the site re-hosting them.</summary>
    public SourceKind Kind => SourceKind.Scanlator;
    public SourceContent Content =>
        SourceContent.Manga | SourceContent.Manhwa | SourceContent.Manhua | SourceContent.Doujinshi;
    // Every scanlation group posts in whatever language it works in; there's no fixed catalogue,
    // so this stands in for "essentially all of them" against Maki's own 14-language UI set.
    public IReadOnlyList<string> SupportedLanguages => Core.Localization.SupportedLanguages.All;

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url)
    {
        // https://mangadex.org/title/{uuid}[/{slug}]
        var id = SourceUrl.PathTail(url, BaseUrl, "/title/", firstSegmentOnly: true);
        return id != null && Guid.TryParse(id, out _) ? id : null;
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var response = await Client.GetFromJsonAsync<MdCollectionResponse<MdManga>>(
            $"manga?title={Uri.EscapeDataString(title)}&limit=10&includes[]=cover_art" +
            "&contentRating[]=safe&contentRating[]=suggestive&contentRating[]=erotica&contentRating[]=pornographic",
            ct);

        return response?.Data.Select(m => new SourceSeriesResult(
            m.Id,
            PickTitle(m.Attributes),
            $"{BaseUrl}/title/{m.Id}",
            CoverUrlFor(m),
            PickLocalized(m.Attributes.Description),
            ExternalIdsFor(m))).ToList() ?? [];
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var response = await Client.GetFromJsonAsync<MdEntityResponse<MdManga>>(
            $"manga/{sourceSeriesId}?includes[]=cover_art&includes[]=author&includes[]=artist", ct)
            ?? throw new InvalidOperationException($"MangaDex returned no data for {sourceSeriesId}");

        var m = response.Data ?? throw new InvalidOperationException($"MangaDex manga {sourceSeriesId} not found");
        return new SourceSeriesDetail(
            m.Id,
            PickTitle(m.Attributes),
            $"{BaseUrl}/title/{m.Id}",
            CoverUrlFor(m),
            PickLocalized(m.Attributes.Description),
            m.Attributes.Status,
            SourceCredits.Of(m.Relationships.Where(r => r.Type is "author" or "artist").Select(r => r.Attributes?.Name)),
            ExternalIdsFor(m));
    }

    /// <summary>
    /// The same chapter number often exists from several scanlation groups; with no group preference
    /// <see cref="ScanlationGroupChoice.Pick"/> takes the series' main group, passing over stubs and
    /// machine translations.
    /// </summary>
    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) =>
        ScanlationGroupChoice.Pick(await ListUploadsAsync(sourceSeriesId, languageFilter, ct), ScanlationGroupPreference.None);

    public async Task<IReadOnlyList<SourceChapter>> ListUploadsAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var languages = SiteLanguageCodes.Parse(languageFilter);
        // translatedLanguage[] is a repeated parameter, so several languages cost one request per
        // page rather than one pass per language — and the feed stays ordered by chapter across all
        // of them, which is what SourceChapterList.Normalize's per-(Number, Volume, Language) group
        // expects.
        var languageQuery = string.Concat(
            languages.Select(l => $"&translatedLanguage[]={Uri.EscapeDataString(l)}"));
        var chapters = new List<SourceChapter>();
        var published = new SortedSet<decimal>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // MangaDex refuses any list request whose offset + limit passes 10000. A longer feed is read from both
        // ends: the first 10000 in chapter order, then the newest from the other end, so new chapters keep
        // arriving; only the middle of a feed over 20000 uploads is left out.
        var total = await ReadFeedAsync("asc");
        var newest = new List<SourceChapter>();
        if (total > FeedOffsetCap)
        {
            await ReadFeedAsync("desc", newest, total - FeedOffsetCap);
            newest.Reverse();
            chapters.AddRange(newest);
        }

        SetPublished(sourceSeriesId, published.Count > 0 ? [.. published] : null);
        return chapters;

        async Task<int> ReadFeedAsync(string order, List<SourceChapter>? into = null, int upTo = int.MaxValue)
        {
            var offset = 0;
            var feedTotal = 0;
            while (offset + FeedPageSize <= FeedOffsetCap)
            {
                var response = await Client.GetFromJsonAsync<MdCollectionResponse<MdChapter>>(
                    $"manga/{sourceSeriesId}/feed?limit={FeedPageSize}&offset={offset}" +
                    languageQuery +
                    $"&order[chapter]={order}&contentRating[]=safe&contentRating[]=suggestive&contentRating[]=erotica&contentRating[]=pornographic" +
                    "&includes[]=scanlation_group&includes[]=user&includeFuturePublishAt=0",
                    ct);

                if (response is null)
                {
                    break;
                }

                feedTotal = response.Total;
                Add(response, into ?? chapters);
                offset += response.Limit > 0 ? response.Limit : FeedPageSize;
                if (offset >= Math.Min(response.Total, upTo) || response.Data.Count == 0)
                {
                    break;
                }
            }

            return feedTotal;
        }

        void Add(MdCollectionResponse<MdChapter> response, List<SourceChapter> into)
        {
            foreach (var c in response.Data)
            {
                if (!seen.Add(c.Id))
                {
                    continue;
                }

                // Skip chapters with no pages on MangaDex: hosted off-site (externalUrl)
                // or delisted (isUnavailable, common for licensed titles).
                if (IsOffSite(c.Attributes) || c.Attributes.IsUnavailable)
                {
                    // An official release hosted off-site still says how the publisher numbers it.
                    if (!string.IsNullOrEmpty(c.Attributes.ExternalUrl) && IsOfficial(c) &&
                        ChapterNumberParser.Parse(c.Attributes.Chapter, c.Attributes.Volume).Number is { } number)
                    {
                        published.Add(number);
                    }

                    continue;
                }

                var parsed = ChapterNumberParser.Parse(c.Attributes.Chapter, c.Attributes.Volume);
                into.Add(new SourceChapter(
                    Name,
                    sourceSeriesId,
                    c.Id,
                    c.Attributes.Chapter,
                    parsed.Number,
                    parsed.Volume,
                    Decode(c.Attributes.Title),
                    c.Attributes.TranslatedLanguage ?? languages[0],
                    c.Attributes.PublishAt,
                    $"{BaseUrl}/chapter/{c.Id}",
                    GroupFor(c),
                    PageCount: c.Attributes.Pages > 0 ? c.Attributes.Pages : null));
            }
        }
    }

    internal const int MaxPublishedEntries = 512;

    private readonly Lock _publishedLock = new();
    private readonly Dictionary<string, (IReadOnlyList<decimal>? Numbers, LinkedListNode<string> Node)> _published = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _publishedOrder = [];

    internal int PublishedCount
    {
        get { lock (_publishedLock) return _published.Count; }
    }

    internal void SetPublished(string sourceSeriesId, IReadOnlyList<decimal>? numbers)
    {
        lock (_publishedLock)
        {
            if (_published.TryGetValue(sourceSeriesId, out var existing))
            {
                _publishedOrder.Remove(existing.Node);
                _publishedOrder.AddFirst(existing.Node);
                _published[sourceSeriesId] = (numbers, existing.Node);
                return;
            }

            while (_published.Count >= MaxPublishedEntries && _publishedOrder.Last is { } oldest)
            {
                _publishedOrder.RemoveLast();
                _published.Remove(oldest.Value);
            }

            var node = _publishedOrder.AddFirst(sourceSeriesId);
            _published[sourceSeriesId] = (numbers, node);
        }
    }

    public IReadOnlyList<decimal>? PublisherNumbers(string sourceSeriesId) =>
        TryGetPublisherNumbers(sourceSeriesId, out var numbers) ? numbers : null;

    public bool TryGetPublisherNumbers(string sourceSeriesId, out IReadOnlyList<decimal>? numbers)
    {
        lock (_publishedLock)
        {
            if (!_published.TryGetValue(sourceSeriesId, out var entry))
            {
                numbers = null;
                return false;
            }

            _publishedOrder.Remove(entry.Node);
            _publishedOrder.AddFirst(entry.Node);
            numbers = entry.Numbers;
            return true;
        }
    }

    /// <summary>
    /// A link to another site and no pages here. A single page is the notice a taken-down chapter was
    /// replaced with, unless nothing has changed since it went up.
    /// </summary>
    private static bool IsOffSite(MdChapterAttributes chapter) =>
        !string.IsNullOrEmpty(chapter.ExternalUrl) &&
        (chapter.Pages <= 0 ||
         (chapter.Pages == 1 && (chapter.UpdatedAt is null || chapter.UpdatedAt != chapter.ReadableAt)));

    private static bool IsOfficial(MdChapter chapter) =>
        chapter.Relationships.Any(r => r.Type == "scanlation_group" && r.Attributes?.Official == true);

    /// <summary>
    /// Chapter number → volume map from the full feed with includeUnavailable=1: unlike
    /// the aggregate endpoint (and the default feed), this still lists delisted chapters
    /// of licensed titles, whose volume assignment is exactly what we're after.
    /// English answers first; the feed of all languages fills the chapters English leaves out, as
    /// long as the volume it gives fits between the English volumes around it. A translated
    /// edition can split volumes differently (an omnibus numbers them lower), and that is the
    /// check that catches it.
    /// </summary>
    public Task<IReadOnlyDictionary<decimal, int>> GetChapterVolumesAsync(
        string sourceSeriesId, CancellationToken ct = default) =>
        GetChapterVolumesAsync(sourceSeriesId, null, ct);

    /// <inheritdoc cref="GetChapterVolumesAsync(string, CancellationToken)"/>
    /// <remarks>
    /// When English already maps every number in <paramref name="needed"/>, the feed of all languages is not
    /// walked: it only fills numbers English leaves out, so it cannot change the answer for those.
    /// </remarks>
    public async Task<IReadOnlyDictionary<decimal, int>> GetChapterVolumesAsync(
        string sourceSeriesId, IReadOnlyCollection<decimal>? needed, CancellationToken ct = default)
    {
        var english = await WalkVolumesAsync(sourceSeriesId, "&translatedLanguage[]=en", ct);
        if (english.Count > 0 && needed is not null && needed.All(english.ContainsKey))
        {
            return english;
        }

        var every = await WalkVolumesAsync(sourceSeriesId, string.Empty, ct);
        if (english.Count == 0)
        {
            return every;
        }

        var numbers = english.Keys.Order().ToArray();
        var merged = new Dictionary<decimal, int>(english);
        foreach (var (number, volume) in every)
        {
            if (english.ContainsKey(number))
            {
                continue;
            }

            var next = ~Array.BinarySearch(numbers, number);
            if ((next > 0 && volume < english[numbers[next - 1]]) ||
                (next < numbers.Length && volume > english[numbers[next]]))
            {
                continue;
            }

            merged[number] = volume;
        }

        return merged;
    }

    private async Task<IReadOnlyDictionary<decimal, int>> WalkVolumesAsync(
        string sourceSeriesId, string languageQuery, CancellationToken ct)
    {
        var map = new Dictionary<decimal, int>();
        var conflicted = new HashSet<decimal>();
        var offset = 0;

        // MangaDex rejects any list request whose offset + limit passes 10000, so a longer feed is
        // read as far as it can be rather than failing the whole walk with a 400.
        while (offset + FeedPageSize <= FeedOffsetCap)
        {
            var response = await Client.GetFromJsonAsync<MdCollectionResponse<MdChapter>>(
                $"manga/{sourceSeriesId}/feed?limit={FeedPageSize}&offset={offset}&includeUnavailable=1" +
                languageQuery +
                "&order[chapter]=asc&contentRating[]=safe&contentRating[]=suggestive&contentRating[]=erotica&contentRating[]=pornographic",
                ct);

            if (response is null)
            {
                break;
            }

            foreach (var c in response.Data)
            {
                var parsed = ChapterNumberParser.Parse(c.Attributes.Chapter, c.Attributes.Volume);
                if (parsed is { Number: { } number, Volume: { } volume })
                {
                    if (map.TryGetValue(number, out var existing))
                    {
                        if (existing != volume)
                        {
                            conflicted.Add(number);
                        }
                    }
                    else
                    {
                        map[number] = volume;
                    }
                }
            }

            offset += response.Limit > 0 ? response.Limit : FeedPageSize;
            if (offset >= response.Total || response.Data.Count == 0)
            {
                break;
            }
        }

        foreach (var number in conflicted)
        {
            map.Remove(number);
        }

        return map;
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var response = await Client.GetFromJsonAsync<MdAtHomeResponse>(
            $"at-home/server/{chapter.SourceChapterId}", ct)
            ?? throw new InvalidOperationException($"at-home returned no data for chapter {chapter.SourceChapterId}");

        var pages = response.Chapter.Data
            .Select(file => new PageRequest($"{response.BaseUrl}/data/{response.Chapter.Hash}/{file}"))
            .ToList();

        return new ChapterPages(pages);
    }

    /// <summary>
    /// Tracker ids for a search hit, taken from the <c>links</c> the API already returns with every
    /// manga object — so MangaDex needs no <see cref="ISource.GetExternalIdsAsync"/> override and its
    /// ids cost nothing on top of the search. The manga's own uuid is included under
    /// <see cref="ExternalIdService.MangaDex"/> so a series whose metadata already names a MangaDex
    /// title matches on that alone.
    /// </summary>
    private static IReadOnlyDictionary<string, string>? ExternalIdsFor(MdManga manga)
    {
        var ids = SourceExternalIds.From((ExternalIdService.MangaDex, manga.Id));

        if (manga.Attributes.Links is { ValueKind: JsonValueKind.Object } links)
        {
            // The site's own short codes. "mu"/"kt" are the same id forms MangaBaka stores; the rest
            // of the map is store and raw-scan links with no tracker identity in them.
            foreach (var (code, service) in MdLinkServices)
            {
                if (links.TryGetProperty(code, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    // Set drops the id forms MangaBaka doesn't use — MangaDex still carries legacy
                    // numeric "mu" ids and slug "kt" ids on older entries.
                    SourceExternalIds.Set(ids, service, value.GetString());
                }
            }
        }

        return ids;
    }

    /// <summary>
    /// The group old uploads without one were moved to. It is no group, and as one it would join
    /// every such upload into the same release.
    /// </summary>
    private const string NoGroupId = "00e03853-1b96-4f41-9542-c71b8692033b";

    /// <summary>
    /// Scanlation group name(s) of the upload, joined with ", " when a chapter carries more than
    /// one (a joint release). An upload without a group is known by its uploader's name, or every such
    /// upload would look the same. Null when it names neither.
    /// </summary>
    private static string? GroupFor(MdChapter chapter)
    {
        var names = chapter.Relationships
            .Where(r => r.Type == "scanlation_group" && r.Id != NoGroupId)
            .Select(r => r.Attributes?.Name)
            .Where(n => !string.IsNullOrEmpty(n))
            .ToList();

        return names.Count > 0
            ? string.Join(", ", names)
            : chapter.Relationships.FirstOrDefault(r => r.Type == "user")?.Attributes?.Username is { } name && !string.IsNullOrWhiteSpace(name)
                ? name.Trim()
                : null;
    }

    private static readonly (string Code, string Service)[] MdLinkServices =
    [
        ("mal", ExternalIdService.Mal),
        ("al", ExternalIdService.AniList),
        ("mu", ExternalIdService.MangaUpdates),
        ("kt", ExternalIdService.Kitsu),
    ];

    private static string PickTitle(MdMangaAttributes attributes)
    {
        if (attributes.Title.TryGetValue("en", out var en))
        {
            return Decode(en);
        }

        var alt = attributes.AltTitles.FirstOrDefault(t => t.ContainsKey("en"));
        if (alt != null)
        {
            return Decode(alt["en"]);
        }

        return Decode(attributes.Title.Values.FirstOrDefault()) ?? "Unknown";
    }

    /// <summary>Old entries still hold HTML entities ("&amp;amp;", "&amp;hearts;").</summary>
    [return: NotNullIfNotNull(nameof(text))]
    private static string? Decode(string? text) => WebUtility.HtmlDecode(text);

    private static string? PickLocalized(Dictionary<string, string> localized)
    {
        return Decode(localized.TryGetValue("en", out var en) ? en : localized.Values.FirstOrDefault());
    }

    /// <summary>The list endpoint takes 100 at most; ten pages is more volumes in more languages than any series has.</summary>
    private const int CoverPageSize = 100;
    private const int MaxCoverPages = 10;

    public async Task<IReadOnlyList<SourceVolumeCover>> ListVolumeCoversAsync(
        string sourceSeriesId, CancellationToken ct = default)
    {
        var covers = new List<SourceVolumeCover>();
        for (var page = 0; page < MaxCoverPages; page++)
        {
            var response = await Client.GetFromJsonAsync<MdCollectionResponse<MdCover>>(
                $"cover?manga[]={Uri.EscapeDataString(sourceSeriesId)}&limit={CoverPageSize}&offset={page * CoverPageSize}&order[volume]=asc",
                ct);
            if (response is null || response.Data.Count == 0)
            {
                break;
            }

            covers.AddRange(response.Data
                .Select(c => c.Attributes)
                .Where(a => !string.IsNullOrWhiteSpace(a.Volume) && a.FileName is not null)
                .Select(a => new SourceVolumeCover(a.Volume!, a.Locale ?? "", a.FileName!)));
            if ((page + 1) * CoverPageSize >= response.Total)
            {
                break;
            }
        }

        return covers;
    }

    public Uri? VolumeCoverUrl(string sourceSeriesId, string fileName) =>
        Guid.TryParseExact(sourceSeriesId, "D", out var id) && CoverFileName().IsMatch(fileName)
            ? new Uri($"https://uploads.mangadex.org/covers/{id:D}/{fileName}.256.jpg")
            : null;

    [GeneratedRegex(@"\A[A-Za-z0-9-]{1,64}\.(jpg|jpeg|png|gif|webp)\z")]
    private static partial Regex CoverFileName();

    private string? CoverUrlFor(MdManga manga)
    {
        var cover = manga.Relationships.FirstOrDefault(r => r.Type == "cover_art")?.Attributes?.FileName;
        return cover != null ? $"https://uploads.mangadex.org/covers/{manga.Id}/{cover}.256.jpg" : null;
    }
}
