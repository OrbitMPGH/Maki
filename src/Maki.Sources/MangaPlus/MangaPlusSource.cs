namespace Maki.Sources.MangaPlus;

// Official Shueisha protobuf web API (requires SESSION-TOKEN header; ?format=json is 403'd).
public class MangaPlusSource(IHttpClientFactory httpClientFactory) : ISource, INextReleaseSource
{
    public const string HttpClientName = "source-mangaplus";

    private const int ResponseSuccess = 1, ResponseError = 2;
    private const int ErrorEnglishPopup = 2, PopupSubject = 1, PopupBody = 2;
    private const string SubscriptionRequiredCode = "(11302)";

    private const int SuccessAllTitlesView = 25, AllTitlesGroups = 1, GroupTitles = 2;
    private const int TitleId = 1, TitleName = 2, TitlePortraitImageUrl = 4, TitleLanguage = 7;

    private const int SuccessTitleDetailView = 8, DetailTitle = 1, DetailOverview = 3, DetailNextTimestamp = 5, DetailChapterListGroups = 28;
    private static readonly int[] ChapterLists = [2, 3, 4]; // first / mid (paywalled) / last
    private const int ChapterId = 2, ChapterName = 3, ChapterSubTitle = 4, ChapterStartTimestamp = 6;

    private const int SuccessMangaViewer = 10, ViewerPages = 1, PageMangaPage = 1, MangaPageImageUrl = 1, MangaPageEncryptionKey = 5;

    private readonly SourceCatalog _catalog = new(TimeSpan.FromHours(1));
    private readonly ConcurrentDictionary<string, DateTime?> _nextRelease = new();

    public string Name => "mangaplus";
    public string DisplayName => "MANGA Plus";
    public string BaseUrl => "https://mangaplus.shueisha.co.jp";
    // Each language has its own title id, so per-mapping language filtering does not apply.
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceKind Kind => SourceKind.Official;
    public IReadOnlyList<string> SupportedLanguages => MangaPlusLanguages.Codes;
    public IReadOnlyList<string> CoverHosts => ["tokyo-cdn.com"];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url) => SourceUrl.PathTail(url, BaseUrl, "/titles/", firstSegmentOnly: true);

    public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) =>
        _catalog.SearchAsync(title, FetchCatalogAsync, ct);

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var view = (await GetAsync("title_detailV3", ct, ("title_id", sourceSeriesId)))?.Message(SuccessTitleDetailView);
        var title = view?.Message(DetailTitle);
        return new SourceSeriesDetail(
            sourceSeriesId,
            title?.String(TitleName) ?? sourceSeriesId,
            $"{BaseUrl}/titles/{sourceSeriesId}",
            title?.String(TitlePortraitImageUrl),
            WithLanguage(view?.String(DetailOverview), MangaPlusLanguages.Code(title?.Number(TitleLanguage))));
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var view = (await GetAsync("title_detailV3", ct, ("title_id", sourceSeriesId)))?.Message(SuccessTitleDetailView)
            ?? throw new InvalidOperationException($"mangaplus: no title detail for title '{sourceSeriesId}'");

        var languageId = view.Message(DetailTitle)?.Number(TitleLanguage);
        var language = MangaPlusLanguages.Code(languageId)
            ?? throw new InvalidOperationException($"mangaplus: unknown language id {languageId} for title '{sourceSeriesId}'");

        var chapters = new List<SourceChapter>();
        foreach (var group in view.Messages(DetailChapterListGroups))
            foreach (var list in ChapterLists)
                foreach (var ch in group.Messages(list))
                {
                    var chapterId = ch.Number(ChapterId)?.ToString();
                    if (string.IsNullOrEmpty(chapterId)) continue;

                    var raw = ch.String(ChapterName)?.TrimStart('#');
                    var parsed = ChapterNumberParser.Parse(raw);
                    var subTitle = ch.String(ChapterSubTitle);
                    chapters.Add(new SourceChapter(
                        Name, sourceSeriesId, chapterId, raw, parsed.Number, parsed.Volume,
                        Title: string.IsNullOrWhiteSpace(subTitle) ? null : subTitle,
                        Language: language,
                        ReleaseDate: UnixTime(ch.Number(ChapterStartTimestamp)),
                        Url: $"{BaseUrl}/viewer/{chapterId}"));
                }

        _nextRelease[sourceSeriesId] = UnixTime(view.Number(DetailNextTimestamp));
        return SourceChapterList.Normalize(chapters);
    }

    public DateTime? AnnouncedNextRelease(string sourceSeriesId) =>
        _nextRelease.TryGetValue(sourceSeriesId, out var next) ? next : null;

    private static DateTime? UnixTime(ulong? seconds) =>
        seconds is > 0 and < 4_000_000_000 ? DateTimeOffset.FromUnixTimeSeconds((long)seconds.Value).UtcDateTime : null;

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        PbMessage? data;
        try
        {
            data = await GetAsync("manga_viewer", ct, ("chapter_id", chapter.SourceChapterId), ("split", "yes"), ("img_quality", "super_high"));
        }
        catch (SourceErrorException ex) when (ex.Message.Contains(SubscriptionRequiredCode, StringComparison.Ordinal))
        {
            // Paid middle stretch: surface as 404 so the downloader falls back to other sources.
            throw new HttpRequestException(
                $"mangaplus: chapter {chapter.SourceChapterId} needs a MANGA Plus subscription ({ex.Message})",
                ex, HttpStatusCode.NotFound);
        }

        var pages = new List<PageRequest>();
        if (data?.Message(SuccessMangaViewer) is { } viewer)
        {
            foreach (var page in viewer.Messages(ViewerPages))
            {
                var mangaPage = page.Message(PageMangaPage);
                var imageUrl = mangaPage?.String(MangaPageImageUrl);
                if (!string.IsNullOrEmpty(imageUrl))
                    pages.Add(new PageRequest(imageUrl, Headers: null, XorKeyHex: mangaPage!.String(MangaPageEncryptionKey)));
            }
        }
        return new ChapterPages(pages);
    }

    private async Task<List<SourceSeriesResult>> FetchCatalogAsync(CancellationToken ct)
    {
        var view = (await GetAsync("title_list/allV2", ct))?.Message(SuccessAllTitlesView)
            ?? throw new InvalidOperationException("MANGA Plus title_list/allV2 has no all-titles view");

        var catalog = new List<SourceSeriesResult>();
        var translated = new List<SourceSeriesResult>();
        var seen = new HashSet<string>();

        foreach (var group in view.Messages(AllTitlesGroups))
            foreach (var title in group.Messages(GroupTitles))
            {
                var language = MangaPlusLanguages.Code(title.Number(TitleLanguage));
                var id = title.Number(TitleId)?.ToString();
                var name = title.String(TitleName);
                if (language is null || string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name) || !seen.Add(id)) continue;

                var entry = new SourceSeriesResult(
                    id, name, $"{BaseUrl}/titles/{id}", title.String(TitlePortraitImageUrl),
                    WithLanguage(null, language), Language: language);
                (language == SourceLanguages.Default ? catalog : translated).Add(entry);
            }

        // Keep English ahead of translations so stable ranking preserves English auto-match priority.
        catalog.AddRange(translated);
        return catalog;
    }

    private static string? WithLanguage(string? description, string? language)
    {
        if (language is null || language == SourceLanguages.Default) return description;
        var label = $"[{MangaPlusLanguages.Name(language)}]";
        return string.IsNullOrWhiteSpace(description) ? label : $"{label} {description}";
    }

    private async Task<PbMessage?> GetAsync(string path, CancellationToken ct, params (string Key, string Value)[] parameters)
    {
        var query = parameters.Length == 0 ? "" : "?" + SourceHelp.BuildFormBody(parameters);
        var root = PbMessage.Parse(await Client.GetByteArrayAsync(path + query, ct));

        if (root.Message(ResponseError) is { } error)
        {
            var popup = error.Message(ErrorEnglishPopup);
            var (subject, detail) = (popup?.String(PopupSubject), popup?.String(PopupBody));
            throw new SourceErrorException((subject, detail) switch
            {
                (null, null) => "MangaPlus API error",
                (_, null) => subject!,
                (null, _) => detail!,
                _ when detail!.Contains(subject!, StringComparison.Ordinal) => detail,
                _ => $"{subject}: {detail}"
            });
        }
        return root.Message(ResponseSuccess);
    }
}
