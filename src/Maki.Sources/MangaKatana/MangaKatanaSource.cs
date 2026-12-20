namespace Maki.Sources.MangaKatana;

public partial class MangaKatanaSource(IHttpClientFactory httpClientFactory) : HttpSourceBase(httpClientFactory, HttpClientName) {
    public const string HttpClientName = "source-mangakatana";

    public override string Name => "mangakatana";
    public override string DisplayName => "MangaKatana";
    public override string BaseUrl => "https://mangakatana.com";
    public override SourceContent Content => SourceContent.Manga | SourceContent.Manhwa | SourceContent.Manhua;

    static string NormalizeSeriesId(string id) {
        if (!id.StartsWith("http", OrdinalIgnoreCase) || !Uri.TryCreate(id, UriKind.Absolute, out var uri)) return id;
        var path = uri.AbsolutePath.TrimStart('/');
        return path.StartsWith("manga/", Ordinal) ? path["manga/".Length..] : path;
    }

    public override string? ResolveSeriesIdFromUrl(Uri url) => SingleSegmentTail(url, "/manga/");

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        using var res = await Client.GetAsync($"page/1?search={Uri.EscapeDataString(title)}&search_by=book_name", ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return [];
        res.EnsureSuccessStatusCode();
        var doc = await SourceHelp.ParseHtmlAsync(await res.Content.ReadAsStringAsync(ct), ct);
        var finalUrl = res.RequestMessage?.RequestUri;
        if (finalUrl is not null && ResolveSeriesIdFromUrl(finalUrl) is { } redirectedId)
            return [new SourceSeriesResult(redirectedId, doc.TextOf("h1.heading") ?? title, finalUrl.ToString(), doc.AttrOf("div.media div.cover img", "src"))];
        List<SourceSeriesResult> results = [];
        var seen = new HashSet<string>(Ord);
        foreach (var item in doc.QuerySelectorAll("div#book_list > div.item")) {
            var link = item.QuerySelector("div.text > h3 > a");
            if (link is null || ResolveHref(link.Href()) is not { } hrefUri) continue;
            var path = hrefUri.AbsolutePath.TrimStart('/');
            var seriesId = path.StartsWith("manga/", Ordinal) ? path["manga/".Length..] : path;
            if (!seen.Add(seriesId)) continue;
            var titleText = (link.HasChildNodes ? link.FirstChild!.TextContent : link.TextContent).Trim();
            results.Add(new SourceSeriesResult(seriesId, titleText, hrefUri.AbsoluteUri, item.AttrOf("img", "src")));
        }
        return results;
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        sourceSeriesId = NormalizeSeriesId(sourceSeriesId);
        var doc = await GetHtmlAsync($"manga/{sourceSeriesId}", ct);
        var statusText = doc.TextOf(".value.status");
        var status = statusText switch {
            not null when statusText.Contains("Ongoing", OrdinalIgnoreCase) => "Ongoing",
            not null when statusText.Contains("Completed", OrdinalIgnoreCase) => "Completed",
            _ => null
        };
        return new SourceSeriesDetail(sourceSeriesId, doc.TextOf("h1.heading") ?? sourceSeriesId,
            $"{BaseUrl}/manga/{sourceSeriesId}", doc.AttrOf("div.media div.cover img", "src"), doc.TextOf(".summary > p"), status);
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        sourceSeriesId = NormalizeSeriesId(sourceSeriesId);
        var doc = await GetHtmlAsync($"manga/{sourceSeriesId}", ct);
        List<SourceChapter> chapters = [];
        foreach (var row in doc.QuerySelectorAll("tr:has(.chapter)")) {
            var link = row.QuerySelector("a");
            var href = link.Href();
            if (link is null || href is null) continue;
            var beforeC = href.LastIndexOf("/c", Ordinal);
            var chapterId = beforeC >= 0 ? href[(beforeC + 1)..] : href;
            chapters.Add(ParsedChapter(sourceSeriesId, chapterId, link.TextContent.Trim(), slug: href,
                releaseDate: SourceHelp.ParseUtc(row.TextOf(".update_time"), "MMM-dd-yyyy"), url: href));
        }
        return Normalize(chapters);
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var pageUrl = $"manga/{NormalizeSeriesId(chapter.SourceSeriesId)}/{chapter.SourceChapterId}";
        var doc = await GetHtmlAsync(pageUrl, ct);
        var script = doc.QuerySelectorAll("script").FirstOrDefault(s => s.TextContent.Contains("data-src"))?.TextContent
            ?? throw new InvalidOperationException($"No image script on {pageUrl}");
        var nameMatch = ArrayNameRegex().Match(script);
        if (!nameMatch.Success) throw new InvalidOperationException($"No image array name in the script on {pageUrl}");
        var arrayName = nameMatch.Groups[1].Value;
        var arrMatch = ArrayDeclarationRegex().Matches(script).FirstOrDefault(m => m.Groups[1].Value == arrayName)
            ?? throw new InvalidOperationException($"No '{arrayName}' image array in the script on {pageUrl}");
        return SourceHelp.RefererPages(ImageUrlRegex().Matches(arrMatch.Groups[2].Value).Select(m => m.Groups[1].Value).Where(u => !Empty(u)), BaseUrl);
    }

    [GeneratedRegex(@"data-src['""],\s*(\w+)")] private static partial Regex ArrayNameRegex();
    [GeneratedRegex(@"var\s+(\w+)\s*=\s*\[([^\]]*)]", Singleline)] private static partial Regex ArrayDeclarationRegex();
    [GeneratedRegex(@"'([^']*)'")] private static partial Regex ImageUrlRegex();
}
