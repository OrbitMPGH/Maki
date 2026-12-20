namespace Maki.Sources.MangaDex;

public class MangaDexSource(IHttpClientFactory httpClientFactory)
    : IScanlationGroupSource, IChapterVolumeSource, IPublisherNumberingSource {
    public const string HttpClientName = "source-mangadex";
    const int FeedPageSize = 500;
    const int FeedOffsetCap = 10000;
    public string Name => "mangadex";
    public string DisplayName => "MangaDex";
    public string BaseUrl => "https://mangadex.org";
    public SourceCapabilities Capabilities => SourceCapabilities.SupportsLanguageFilter;
    public SourceKind Kind => SourceKind.Scanlator;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa | SourceContent.Manhua | SourceContent.Doujinshi;

    public IReadOnlyList<string> SupportedLanguages => Core.Localization.SupportedLanguages.All;
    HttpClient Client => httpClientFactory.CreateClient(HttpClientName);
    public string? ResolveSeriesIdFromUrl(Uri url) {

        var id = SourceUrl.PathTail(url, BaseUrl, "/title/", firstSegmentOnly: true);
        return id != null && Guid.TryParse(id, out _) ? id : null;
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var response = await Client.GetFromJsonAsync<MdCollectionResponse<MdManga>>(
            $"manga?title={Uri.EscapeDataString(title)}&limit=10&includes[]=cover_art" + "&contentRating[]=safe&contentRating[]=suggestive&contentRating[]=erotica&contentRating[]=pornographic",
            ct);
        return response?.Data.Select(
        m => new SourceSeriesResult(m.Id, PickTitle(m.Attributes), $"{BaseUrl}/title/{m.Id}", CoverUrlFor(m), PickLocalized(m.Attributes.Description), ExternalIdsFor(m))).ToList() ?? [];
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var response = await Client.GetFromJsonAsync<MdEntityResponse<MdManga>>($"manga/{sourceSeriesId}?includes[]=cover_art", ct)
            ?? throw new InvalidOperationException($"MangaDex returned no data for {sourceSeriesId}");
        var m = response.Data ?? throw new InvalidOperationException($"MangaDex manga {sourceSeriesId} not found");
        return new SourceSeriesDetail(
            m.Id, PickTitle(m.Attributes), $"{BaseUrl}/title/{m.Id}", CoverUrlFor(m), PickLocalized(m.Attributes.Description),
            m.Attributes.Status);
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) =>
        ScanlationGroupChoice.Pick(await ListUploadsAsync(sourceSeriesId, languageFilter, ct), ScanlationGroupPreference.None);
    public async Task<IReadOnlyList<SourceChapter>> ListUploadsAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var languages = SiteLanguageCodes.Parse(languageFilter);

        var languageQuery = string.Concat(languages.Select(l => $"&translatedLanguage[]={Uri.EscapeDataString(l)}"));
        List<SourceChapter> chapters = [];
        var published = new SortedSet<decimal>();
        var seen = new HashSet<string>(Ord);

        var total = await ReadFeedAsync("asc");
        List<SourceChapter> newest = [];
        if (total > FeedOffsetCap) {
            await ReadFeedAsync("desc", newest, total - FeedOffsetCap);
            newest.Reverse();
            chapters.AddRange(newest);
        }
        SetPublished(sourceSeriesId, published.Count > 0 ? [.. published] : null);
        return chapters;
        async Task<int> ReadFeedAsync(string order, List<SourceChapter>? into = null, int upTo = int.MaxValue) {
            var offset = 0;
            var feedTotal = 0;
            while (offset + FeedPageSize <= FeedOffsetCap) {
                var response = await Client.GetFromJsonAsync<MdCollectionResponse<MdChapter>>(
        $"manga/{sourceSeriesId}/feed?limit={FeedPageSize}&offset={offset}" + languageQuery + $"&order[chapter]={order}&contentRating[]=safe&contentRating[]=suggestive&contentRating[]=erotica&contentRating[]=pornographic" + "&includes[]=scanlation_group",
        ct);
                if (response is null) break;
                feedTotal = response.Total;
                Add(response, into ?? chapters);
                offset += response.Limit > 0 ? response.Limit : FeedPageSize;
                if (offset >= Min(response.Total, upTo) || response.Data.Count == 0) break;
            }
            return feedTotal;
        }
        void Add(MdCollectionResponse<MdChapter> response, List<SourceChapter> into) {
            foreach (var c in response.Data) {
                if (!seen.Add(c.Id)) continue;

                if (!Empty(c.Attributes.ExternalUrl) || c.Attributes.IsUnavailable) {

                    if (!Empty(c.Attributes.ExternalUrl) && IsOfficial(c) &&
                        ChapterNumberParser.Parse(c.Attributes.Chapter, c.Attributes.Volume).Number is { } number)
                        published.Add(number);
                    continue;
                }
                var parsed = ChapterNumberParser.Parse(c.Attributes.Chapter, c.Attributes.Volume);
                into.Add(
        new SourceChapter(
                    Name, sourceSeriesId, c.Id, c.Attributes.Chapter, parsed.Number, parsed.Volume, c.Attributes.Title,
                    c.Attributes.TranslatedLanguage ?? languages[0], c.Attributes.PublishAt, $"{BaseUrl}/chapter/{c.Id}",
                    GroupFor(c), PageCount: c.Attributes.Pages > 0 ? c.Attributes.Pages : null));
            }
        }
    }

    internal const int MaxPublishedEntries = 512;
    readonly Lock _publishedLock = new();
    readonly Dictionary<string, (IReadOnlyList<decimal>? Numbers, LinkedListNode<string> Node)> _published = new(Ord);
    readonly LinkedList<string> _publishedOrder = [];
    internal int PublishedCount {
        get { lock (_publishedLock) return _published.Count; }
    }

    internal void SetPublished(string sourceSeriesId, IReadOnlyList<decimal>? numbers) {
        lock (_publishedLock) {
            if (_published.TryGetValue(sourceSeriesId, out var existing)) {
                _publishedOrder.Remove(existing.Node);
                _publishedOrder.AddFirst(existing.Node);
                _published[sourceSeriesId] = (numbers, existing.Node);
                return;
            }
            while (_published.Count >= MaxPublishedEntries && _publishedOrder.Last is { } oldest) {
                _publishedOrder.RemoveLast();
                _published.Remove(oldest.Value);
            }
            var node = _publishedOrder.AddFirst(sourceSeriesId);
            _published[sourceSeriesId] = (numbers, node);
        }
    }

    public IReadOnlyList<decimal>? PublisherNumbers(string sourceSeriesId) =>
        TryGetPublisherNumbers(sourceSeriesId, out var numbers) ? numbers : null;
    public bool TryGetPublisherNumbers(string sourceSeriesId, out IReadOnlyList<decimal>? numbers) {
        lock (_publishedLock) {
            if (!_published.TryGetValue(sourceSeriesId, out var entry)) {
                numbers = null;
                return false;
            }
            _publishedOrder.Remove(entry.Node);
            _publishedOrder.AddFirst(entry.Node);
            numbers = entry.Numbers;
            return true;
        }
    }

    static bool IsOfficial(MdChapter chapter) =>
        chapter.Relationships.Any(r => r.Type == "scanlation_group" && r.Attributes?.Official == true);
    public Task<IReadOnlyDictionary<decimal, int>> GetChapterVolumesAsync(string sourceSeriesId, CancellationToken ct = default) =>
        GetChapterVolumesAsync(sourceSeriesId, null, ct);
    public async Task<IReadOnlyDictionary<decimal, int>> GetChapterVolumesAsync(string sourceSeriesId, IReadOnlyCollection<decimal>? needed, CancellationToken ct = default) {
        var english = await WalkVolumesAsync(sourceSeriesId, "&translatedLanguage[]=en", ct);
        if (english.Count > 0 && needed is not null && needed.All(english.ContainsKey)) return english;
        var every = await WalkVolumesAsync(sourceSeriesId, "", ct);
        if (english.Count == 0) return every;
        var numbers = english.Keys.Order().ToArray();
        var merged = new Dictionary<decimal, int>(english);
        foreach (var (number, volume) in every) {
            if (english.ContainsKey(number)) continue;
            var next = ~Array.BinarySearch(numbers, number);
            if ((next > 0 && volume < english[numbers[next - 1]]) || (next < numbers.Length && volume > english[numbers[next]]))
                continue;
            merged[number] = volume;
        }
        return merged;
    }

    async Task<IReadOnlyDictionary<decimal, int>> WalkVolumesAsync(string sourceSeriesId, string languageQuery, CancellationToken ct) {
        Dictionary<decimal, int> map = [];
        HashSet<decimal> conflicted = [];
        var offset = 0;

        while (offset + FeedPageSize <= FeedOffsetCap) {
            var response = await Client.GetFromJsonAsync<MdCollectionResponse<MdChapter>>(
        $"manga/{sourceSeriesId}/feed?limit={FeedPageSize}&offset={offset}&includeUnavailable=1" + languageQuery + "&order[chapter]=asc&contentRating[]=safe&contentRating[]=suggestive&contentRating[]=erotica&contentRating[]=pornographic",
        ct);
            if (response is null) break;
            foreach (var c in response.Data) {
                var parsed = ChapterNumberParser.Parse(c.Attributes.Chapter, c.Attributes.Volume);
                if (parsed is { Number: { } number, Volume: { } volume })
                    if (map.TryGetValue(number, out var existing)) {
                        if (existing != volume) conflicted.Add(number);
                    } else map[number] = volume;
            }
            offset += response.Limit > 0 ? response.Limit : FeedPageSize;
            if (offset >= response.Total || response.Data.Count == 0) break;
        }
        foreach (var number in conflicted) map.Remove(number);
        return map;
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var response = await Client.GetFromJsonAsync<MdAtHomeResponse>($"at-home/server/{chapter.SourceChapterId}", ct)
            ?? throw new InvalidOperationException($"at-home returned no data for chapter {chapter.SourceChapterId}");
        var pages = response.Chapter.Data
            .Select(file => new PageRequest($"{response.BaseUrl}/data/{response.Chapter.Hash}/{file}"))
            .ToList();
        return new ChapterPages(pages);
    }

    static IReadOnlyDictionary<string, string>? ExternalIdsFor(MdManga manga) {
        var ids = SourceExternalIds.From((ExternalIdService.MangaDex, manga.Id));
        if (manga.Attributes.Links is { ValueKind: JsonValueKind.Object } links) {

            foreach (var (code, service) in MdLinkServices)
                if (links.TryGetProperty(code, out var value) && value.ValueKind == JsonValueKind.String) {

                    SourceExternalIds.Set(ids, service, value.GetString());
                }
        }
        return ids;
    }

    static string? GroupFor(MdChapter chapter) {
        var names = chapter.Relationships.Where(r => r.Type == "scanlation_group").Select(r => r.Attributes?.Name)
            .Where(n => !Empty(n))
            .ToList();
        return names.Count > 0 ? string.Join(", ", names) : null;
    }

    static readonly (string Code, string Service)[] MdLinkServices =
    [
        ("mal", ExternalIdService.Mal), ("al", ExternalIdService.AniList), ("mu", ExternalIdService.MangaUpdates),
        ("kt", ExternalIdService.Kitsu)];
    static string PickTitle(MdMangaAttributes attributes) {
        if (attributes.Title.TryGetValue("en", out var en)) return en;
        var alt = attributes.AltTitles.FirstOrDefault(t => t.ContainsKey("en"));
        if (alt != null) return alt["en"];
        return attributes.Title.Values.FirstOrDefault() ?? "Unknown";
    }

    static string? PickLocalized(Dictionary<string, string> localized) => localized.TryGetValue("en", out var en) ? en : localized.Values.FirstOrDefault();
    string? CoverUrlFor(MdManga manga) {
        var cover = manga.Relationships.FirstOrDefault(r => r.Type == "cover_art")?.Attributes?.FileName;
        return cover != null ? $"https://uploads.mangadex.org/covers/{manga.Id}/{cover}.256.jpg" : null;
    }
}
