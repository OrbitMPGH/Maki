namespace Maki.Sources.Common;

internal static class MadaraParser
{
    private static readonly string[] LazyAttrs = ["data-src", "data-lazy-src", "data-lzl-src", "data-cfsrc", "data-manga-src"];

    public record ArchiveItem(string? PostId, string Href, string Title, string? CoverUrl);
    public record SeriesInfo(string? Title, string? CoverUrl, string? Description, string? Status);
    public record ChapterItem(string Href, string Name, string? DateText, string? VolumeRaw);

    public static IReadOnlyList<ArchiveItem> ParseArchive(IDocument doc)
    {
        var items = new List<ArchiveItem>();
        foreach (var card in doc.QuerySelectorAll("div.page-item-detail, .c-tabs-item__content, .manga__item"))
        {
            var link = card.QuerySelector(".post-title a");
            var href = link?.GetAttribute("href");
            if (link is null || string.IsNullOrEmpty(href)) continue;
            items.Add(new ArchiveItem(
                card.QuerySelector("[data-post-id]")?.GetAttribute("data-post-id"),
                href,
                link.TextContent.Trim(),
                ImageUrl(card.QuerySelector("img"))));
        }
        return items;
    }

    public static SeriesInfo ParseSeries(IDocument doc)
    {
        var titleEl = doc.QuerySelector("div.post-title h3, div.post-title h1, #manga-title > h1");
        var title = titleEl is null ? null : OwnText(titleEl);
        var cover = ImageUrl(doc.QuerySelector("div.summary_image img"));
        var description = doc
            .QuerySelector("div.description-summary div.summary__content, div.summary_content div.manga-excerpt, div.summary__content")
            ?.QuerySelector("p")?.TextContent.Trim();

        string? status = null;
        foreach (var item in doc.QuerySelectorAll("div.post-content_item"))
        {
            if (!string.Equals(item.QuerySelector(".summary-heading h5")?.TextContent.Trim(), "Status", StringComparison.OrdinalIgnoreCase)) continue;
            status = item.QuerySelector(".summary-content")?.TextContent.Trim();
            break;
        }

        return new SeriesInfo(
            string.IsNullOrEmpty(title) ? null : title,
            cover,
            string.IsNullOrEmpty(description) ? null : description,
            string.IsNullOrEmpty(status) ? null : status);
    }

    public static IReadOnlyList<ChapterItem> ParseChapters(IDocument doc)
    {
        var chapters = new List<ChapterItem>();
        var seen = new HashSet<IElement>();

        foreach (var parent in doc.QuerySelectorAll("li.parent.has-child"))
        {
            var vol = parent.Children
                .FirstOrDefault(c => c.TagName.Equals("A", StringComparison.OrdinalIgnoreCase) && c.ClassList.Contains("has-child"))
                ?.TextContent.Trim();
            foreach (var li in parent.QuerySelectorAll("ul.sub-chap li.wp-manga-chapter"))
                if (seen.Add(li) && ChapterFromLi(li, vol) is { } item) chapters.Add(item);
        }

        foreach (var li in doc.QuerySelectorAll("li.wp-manga-chapter"))
            if (seen.Add(li) && ChapterFromLi(li, null) is { } item) chapters.Add(item);

        return chapters;
    }

    private static ChapterItem? ChapterFromLi(IElement li, string? volumeRaw)
    {
        var link = li.QuerySelector("a");
        var href = link?.GetAttribute("href");
        if (link is null || string.IsNullOrEmpty(href)) return null;

        var dateText = SourceHelp.Text(li.QuerySelector("span.chapter-release-date i"))
            ?? SourceHelp.Attr(li.QuerySelector("span.chapter-release-date a[title]"), "title");
        return new ChapterItem(href, link.TextContent.Trim(), dateText, volumeRaw);
    }

    public static string? ImageUrl(IElement? img)
    {
        if (img is null) return null;
        foreach (var attr in LazyAttrs)
            if (SourceHelp.Attr(img, attr) is { } v) return v;

        if (SourceHelp.Attr(img, "srcset") is { } srcset)
        {
            var best = srcset.Split(',')
                .Select(p => p.Trim().Split(' '))
                .Where(p => p.Length > 0 && !string.IsNullOrWhiteSpace(p[0]))
                .OrderByDescending(p => p.Length > 1 && p[1].EndsWith('w') && int.TryParse(p[1][..^1], out var w) ? w : 0)
                .Select(p => p[0].Trim())
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(best)) return best;
        }

        return SourceHelp.Attr(img, "src");
    }

    public static IReadOnlyList<IElement> ParsePages(IDocument doc) =>
        doc.QuerySelector("#chapter-protector-data") is not null
            ? throw new NotSupportedException("Chapter is behind Madara's AES chapter-protector, which this parser does not support.")
            : doc.QuerySelectorAll("div.reading-content div.page-break img").ToList();

    public static string? PostId(IDocument doc) =>
        doc.QuerySelector("#manga-chapters-holder[data-id]")?.GetAttribute("data-id")
        ?? doc.QuerySelector("input.rating-post-id[value]")?.GetAttribute("value")
        ?? doc.QuerySelector("[data-post-id]")?.GetAttribute("data-post-id");

    private static string OwnText(IElement element) =>
        string.Concat(element.ChildNodes.Where(n => n.NodeType == NodeType.Text).Select(n => n.TextContent)).Trim();
}
