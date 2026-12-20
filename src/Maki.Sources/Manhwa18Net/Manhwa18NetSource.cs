namespace Maki.Sources.Manhwa18Net;

public partial class Manhwa18NetSource(IHtmlFetcher htmlFetcher) : FetcherSourceBase(htmlFetcher, "manhwa18net") {
    public override string Name => "manhwa18net";
    public override string DisplayName => "Manhwa18.net";
    public override string BaseUrl => "https://manhwa18.net";
    public override SourceCapabilities Capabilities => SourceCapabilities.NeedsFlareSolverr;
    public override SourceContent Content => SourceContent.Manhwa;
    public override SourceRating Rating => SourceRating.Adult;

    [GeneratedRegex(@"^(?:chap(?:ter)?)\.?\s*(\d+(?:\.\d+)?)", IgnoreCase)] private static partial Regex ChapterPrefixPattern();
    [GeneratedRegex(@"\braw\b\W*$", IgnoreCase)] private static partial Regex RawNameSuffixPattern();
    public override string? ResolveSeriesIdFromUrl(Uri url) => SingleSegmentTail(url, "/manga/");

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var props = await GetPagePropsAsync($"{BaseUrl}/tim-kiem?q={Uri.EscapeDataString(title)}", ct);
        List<SourceSeriesResult> results = [];
        foreach (var item in props.Obj("mangas")?.Items("data") ?? []) {
            var slug = item.Property("slug");
            var name = item.Property("name");
            if (Empty(slug) || Empty(name) || slug.EndsWith("-raw", OrdinalIgnoreCase) || RawNameSuffixPattern().IsMatch(name)) continue;
            results.Add(new SourceSeriesResult(slug, name, $"{BaseUrl}/manga/{slug}", item.Property("cover_url"), BodyText.Plain(item.Property("pilot"))));
        }
        return results;
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var props = await GetPagePropsAsync($"{BaseUrl}/manga/{sourceSeriesId}", ct);
        var manga = props.Obj("manga") ?? throw new InvalidOperationException($"Manhwa18.net returned no manga props for {sourceSeriesId}");
        var desc = manga.NonEmpty("description") ?? manga.Property("pilot");
        return new SourceSeriesDetail(sourceSeriesId, manga.Property("name") ?? sourceSeriesId,
            $"{BaseUrl}/manga/{sourceSeriesId}", manga.Property("cover_url"), BodyText.Plain(desc));
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var props = await GetPagePropsAsync($"{BaseUrl}/manga/{sourceSeriesId}", ct);
        if (props.Obj("manga") is not { } manga || props.Arr("chapters") is not { } rows)
            throw new InvalidOperationException($"Manhwa18.net manga/{sourceSeriesId} has no 'manga' or no chapter array");
        var lang = manga.Items("genres").Any(g => EqI(g.Property("name"), "Raw")) ? "ko" : "en";
        List<(SourceChapter Chapter, string Label)> chapters = [];
        foreach (var row in rows.EnumerateArray()) {
            var slug = row.Property("slug");
            var label = row.Property("name");
            if (Empty(slug) || Empty(label)) continue;
            var m = ChapterPrefixPattern().Match(label);
            var parsed = ChapterNumberParser.Parse(m.Success ? m.Groups[1].Value : label);
            chapters.Add((MakeChapter(sourceSeriesId, slug, label, parsed.Number, parsed.Volume,
                parsed.Number is null ? label : null, lang, row.Date("created_at"), $"{BaseUrl}/manga/{sourceSeriesId}/{slug}"), label));
        }
        return SourceChapterList.Normalize(chapters, c => c.Chapter,
            g => g.OrderByDescending(c => c.Label.Contains("Uncensored", OrdinalIgnoreCase)).First());
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var props = await GetPagePropsAsync($"{BaseUrl}/manga/{chapter.SourceSeriesId}/{chapter.SourceChapterId}", ct);
        var urls = props.Items("chapterImages").Select(i => i.Property("src")).Where(s => !Empty(s)).Cast<string>().ToList();
        if (urls.Count == 0 && props.Str("chapterContent") is { } html) {
            var doc = await SourceHelp.ParseHtmlAsync(html, ct);
            urls = doc.QuerySelectorAll("img").Select(i => i.Src() ?? i.Attr("data-src") ?? i.Attr("data-lazy-src")).OfType<string>().ToList();
        }
        return PagesOrThrow(urls, chapter.SourceChapterId, locked: true);
    }

    async Task<JsonElement> GetPagePropsAsync(string url, CancellationToken ct) {
        var raw = (await GetHtmlAsync(url, ct)).AttrOf("div#app", "data-page");
        if (Empty(raw)) throw new InvalidOperationException($"Manhwa18.net returned no #app data-page for {url}");
        return JsonRead.Parse(raw).Obj("props") ?? throw new InvalidOperationException($"Manhwa18.net data-page for {url} has no props");
    }
}
