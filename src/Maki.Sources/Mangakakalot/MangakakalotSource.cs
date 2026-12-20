namespace Maki.Sources.Mangakakalot;

public class MangakakalotSource(IHtmlFetcher htmlFetcher) : FetcherSourceBase(htmlFetcher, "mangakakalot") {
    const int ChapterPageSize = 100, MaxChapterPages = 100;

    public override string Name => "mangakakalot";
    public override string DisplayName => "MangaKakalot";
    public override bool ReleaseDatesAreReliable => false;
    public override string BaseUrl => "https://www.mangakakalot.gg";
    public override SourceCapabilities Capabilities => SourceCapabilities.NeedsFlareSolverr;
    public override SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;
    public override IReadOnlyList<string> CoverHosts => ["2xstorage.com"];

    public override string? ResolveSeriesIdFromUrl(Uri url) => PathTail(url, "/manga/", true);
    internal static string SearchKeyword(string title) => UrlText.Slugify(title, '_');

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var keyword = SearchKeyword(title);
        if (keyword.Length == 0) return [];
        var doc = await GetHtmlAsync($"{BaseUrl}/search/story/{keyword}", ct);
        List<SourceSeriesResult> results = [];
        var seen = new HashSet<string>(Ord);
        foreach (var item in doc.QuerySelectorAll(".panel_story_list .story_item")) {
            var link = item.QuerySelector("h3.story_name a");
            if (link.Href() is not { } href || SeriesIdFromHref(href) is not { } id || !seen.Add(id)) continue;
            results.Add(new SourceSeriesResult(id, link.Text() ?? id, $"{BaseUrl}/manga/{id}", item.AttrOf("img", "src")));
        }
        return results;
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var seriesId = NormalizeSeriesId(sourceSeriesId);
        var doc = await GetHtmlAsync($"{BaseUrl}/manga/{seriesId}", ct);
        var statusText = doc.QuerySelectorAll("ul.manga-info-text li").Select(li => li.TextContent.Trim())
            .FirstOrDefault(t => t.StartsWith("Status", OrdinalIgnoreCase));
        var status = statusText switch {
            not null when statusText.Contains("Ongoing", OrdinalIgnoreCase) => "Ongoing",
            not null when statusText.Contains("Completed", OrdinalIgnoreCase) => "Completed",
            _ => null
        };
        return new SourceSeriesDetail(seriesId, doc.TextOf("ul.manga-info-text h1") ?? seriesId,
            $"{BaseUrl}/manga/{seriesId}", doc.AttrOf(".manga-info-pic img", "src"), Description(doc), status);
    }

    static string? Description(IDocument doc) {
        var box = doc.QuerySelector("#contentBox");
        if (box is null) return null;
        foreach (var h in box.QuerySelectorAll("h2")) h.Remove();
        var desc = string.Join("\n", box.TextContent.Replace("\u200B", "").Split('\n').Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('+'))).Trim();
        return desc.Length == 0 ? null : desc;
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var seriesId = NormalizeSeriesId(sourceSeriesId);
        List<SourceChapter> chapters = [];
        var seen = new HashSet<string>(Ord);
        for (var page = 0; page < MaxChapterPages; page++) {
            var root = await GetJsonAsync($"{BaseUrl}/api/manga/{seriesId}/chapters?offset={page * ChapterPageSize}&limit={ChapterPageSize}", ct);
            if (root.Obj("data") is not { } data) break;
            int parsed = 0, added = 0;
            foreach (var entry in data.Items("chapters")) {
                if (entry.Str("chapter_slug") is not { Length: > 0 } slug) continue;
                var label = entry.Str("chapter_name");
                var p = ChapterNumberParser.Parse(label);
                var number = entry.Dec("chapter_num") ?? p.Number;
                var chTitle = number is null ? label : null;
                number ??= ChapterNumberParser.FromSlug(slug);
                chapters.Add(MakeChapter(seriesId, slug, label, number, p.Volume, chTitle,
                    releaseDate: entry.Date("updated_at"), url: $"{BaseUrl}/manga/{seriesId}/{slug}"));
                parsed++;
                if (seen.Add(slug)) added++;
            }
            if ((parsed > 0 && added == 0) || data.Obj("pagination")?.Bool("has_more") != true) break;
        }
        return Normalize(chapters);
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var doc = await GetHtmlAsync($"{BaseUrl}/manga/{NormalizeSeriesId(chapter.SourceSeriesId)}/{chapter.SourceChapterId}", ct);
        return PagesOrThrow(doc.QuerySelectorAll(".container-chapter-reader img").Select(i => i.Src()).OfType<string>(), chapter.SourceChapterId);
    }

    static string NormalizeSeriesId(string id) =>
        id.StartsWith("http", OrdinalIgnoreCase) && Uri.TryCreate(id, UriKind.Absolute, out var uri)
            ? SeriesIdFromHref(uri.AbsolutePath) ?? id : id.Trim('/');

    static string? SeriesIdFromHref(string href) {
        var path = Uri.TryCreate(href, UriKind.Absolute, out var uri) ? uri.AbsolutePath : href;
        var idx = path.IndexOf("/manga/", OrdinalIgnoreCase);
        if (idx < 0) return null;
        var tail = path[(idx + 7)..].Trim('/').Split('/')[0];
        return tail.Length == 0 ? null : tail;
    }
}
