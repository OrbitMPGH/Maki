namespace Maki.Sources.Custom.Inference;

public static partial class PageListGuesser {
    public sealed record Guess(CustomPages Pages, IReadOnlyList<string> Images);
    const int MinPages = 3;
    static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp", ".avif", ".gif"];
    static readonly string[] OtherExtensions = [".js", ".css", ".json", ".svg", ".ico", ".woff", ".woff2", ".ttf", ".map", ".html", ".php", ".xml"];
    [GeneratedRegex(@"(?:https?:\\?/\\?/[A-Za-z0-9.-]+)?(?:\\?/[A-Za-z0-9._~%-]+){2,}")]
    private static partial Regex PathToken();
    [GeneratedRegex("(img|image|page|upload|cdn|media|scan|chapter)", IgnoreCase)]
    private static partial Regex ImageishDirectory();
    public static Guess? Run(CustomPage chapter, CustomPage? series) {
        var known = series is null ? [] : KnownImages(series);
        return Markup(chapter, known) ?? Script(chapter, series);
    }

    static Guess? Markup(CustomPage chapter, HashSet<string> known) {
        var groups = chapter.Document.QuerySelectorAll("img").Where(img => img.Closest("header, nav, footer") is null)
            .Select(img => (Img: img, Url: ChapterListGuesser.Resolve(chapter.Url, MadaraParser.ImageUrl(img))))
            .Where(x => x.Url is not null && !known.Contains(x.Url.AbsoluteUri))
            .Select(x => (x.Img, Url: x.Url!, Repeated: SelectorBuilder.RepeatedAncestor(x.Img)))
            .Where(x => x.Repeated?.ParentElement is not null)
            .GroupBy(x => (x.Repeated!.ParentElement, SelectorBuilder.Signature(x.Repeated)))
            .Select(g => g.ToList())
            .Where(g => g.Count >= MinPages && g.Count(x => Directory(x.Url) == Directory(g[0].Url)) * 2 >= g.Count)
            .OrderByDescending(g => g.Count);
        foreach (var group in groups) {
            var repeated = group[0].Repeated!;
            if (SelectorBuilder.ForList(repeated) is not { } css) continue;
            var pages = new CustomPages { List = new ListExtractor { Css = repeated.LocalName == "img" ? css : css + " img" } };
            var images = Images(pages, chapter);
            if (images.Count >= MinPages) return new Guess(pages, images);
        }
        return null;
    }

    static Guess? Script(CustomPage chapter, CustomPage? series) {
        var groups = PathToken().Matches(chapter.Body).Select(m => m.Value.Replace("\\/", "/"))
            .Select(v => (Value: v, Dir: v[..(v.LastIndexOf('/') + 1)], Ext: Extension(v)))
            .Where(x => !OtherExtensions.Contains(x.Ext) && (ImageExtensions.Contains(x.Ext) || ImageishDirectory().IsMatch(x.Dir)))
            .Where(x => series is null || !series.Body.Contains(x.Value, Ordinal))
            .GroupBy(x => (x.Dir, x.Ext))
            .Select(g => (g.Key.Dir, g.Key.Ext, Count: g.Select(x => x.Value).Distinct().Count()))
            .Where(g => g.Count >= MinPages)
            .OrderByDescending(g => (ImageExtensions.Contains(g.Ext) ? 1 : 0, g.Count));
        foreach (var (dir, ext, _) in groups) {
            var pattern = Regex.Escape(dir).Replace("/", @"\\?/") + "[A-Za-z0-9_-]+" + Regex.Escape(ext);
            var pages = new CustomPages { List = new ListExtractor { Regex = pattern } };
            var images = Images(pages, chapter);
            if (images.Count >= MinPages) return new Guess(pages, images);
        }
        return null;
    }

    static List<string> Images(CustomPages pages, CustomPage chapter) =>
        CustomExtractor.List(pages.List, chapter).Select(CustomExtractor.DefaultImage)
            .Select(raw => ChapterListGuesser.Resolve(chapter.Url, raw)?.AbsoluteUri)
            .OfType<string>()
            .Distinct(Ord)
            .Take(CustomSource.MaxPages)
            .ToList();
    static HashSet<string> KnownImages(CustomPage series) =>
        series.Document.QuerySelectorAll("img")
            .Select(img => ChapterListGuesser.Resolve(series.Url, MadaraParser.ImageUrl(img))?.AbsoluteUri)
            .OfType<string>()
            .ToHashSet(Ord);
    static string Directory(Uri url) => url.Host + url.AbsolutePath[..(url.AbsolutePath.LastIndexOf('/') + 1)];
    static string Extension(string value) {
        var last = value[(value.LastIndexOf('/') + 1)..];
        var dot = last.LastIndexOf('.');
        return dot < 0 ? "" : last[dot..].ToLowerInvariant();
    }
}
