namespace Maki.Sources.Common;

internal static class SourceHelp
{
    public static readonly HtmlParser Html = new();

    public static Task<IDocument> ParseHtmlAsync(string html, CancellationToken ct = default) => Html.ParseDocumentAsync(html, ct);

    public static IDocument ParseHtml(string html) => Html.ParseDocument(html);

    public static string? NonEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    public static string? Text(IElement? el) => NonEmpty(el?.TextContent);

    public static string? Attr(IElement? el, string name) => NonEmpty(el?.GetAttribute(name));

    public static string? Meta(IDocument doc, string name) =>
        NonEmpty(doc.QuerySelector($"meta[property='{name}'], meta[name='{name}']")?.GetAttribute("content"));

    public static IReadOnlyDictionary<string, string> Referer(string url) =>
        new Dictionary<string, string> { ["Referer"] = url.EndsWith('/') ? url : $"{url}/" };

    public static ChapterPages RefererPages(IEnumerable<string> urls, string referer)
    {
        var headers = Referer(referer);
        return new ChapterPages(urls.Select(u => new PageRequest(u, headers)).ToList());
    }

    public static string BuildFormBody(params (string Key, string Value)[] pairs) =>
        string.Join('&', pairs.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
}
