namespace Maki.Sources.Common;

internal static class SourceHelp {
    public static readonly HtmlParser Html = new();
    public static async Task<IDocument> ParseHtmlAsync(string html, CancellationToken ct = default) => await Html.ParseDocumentAsync(html, ct);
    public static IDocument ParseHtml(string html) => Html.ParseDocument(html);
    public static string? NonEmpty(string? s) => Blank(s) ? null : s.Trim();
    public static string? Text(this IElement? el) => NonEmpty(el?.TextContent);
    public static string? TextOf(this IParentNode node, string selector) => Text(node.QuerySelector(selector));
    public static string? Attr(this IElement? el, string name) => NonEmpty(el?.GetAttribute(name));
    public static string? AttrOf(this IParentNode node, string selector, string attr) => Attr(node.QuerySelector(selector), attr);
    public static string? Href(this IElement? el) => Attr(el, "href");
    public static string? Src(this IElement? el) => Attr(el, "src");

    public static string? Meta(this IDocument doc, string name) =>
        NonEmpty(doc.QuerySelector($"meta[property='{name}'], meta[name='{name}']")?.GetAttribute("content"));

    public static IReadOnlyDictionary<string, string> Referer(string url) =>
        new Dictionary<string, string> { ["Referer"] = url.EndsWith('/') ? url : $"{url}/" };

    public static ChapterPages RefererPages(IEnumerable<string> urls, string referer) {
        var headers = Referer(referer);
        return new ChapterPages(urls.Select(u => new PageRequest(u, headers)).ToList());
    }

    public static string BuildFormBody(params (string Key, string Value)[] pairs) =>
        string.Join('&', pairs.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));

    public static DateTime? ParseUtc(string? text, string? exactFormat = null, CultureInfo? culture = null) {
        if (Blank(text)) return null;
        var s = text.Trim();
        var ci = culture ?? Inv;
        const DateTimeStyles style = AssumeUniversal | AdjustToUniversal;
        return exactFormat is not null
            ? (DateTime.TryParseExact(s, exactFormat, ci, style, out var dt) ? dt : null)
            : (DateTime.TryParse(s, ci, style, out var parsed) ? parsed : null);
    }

    public static string? MapStatus(string? raw, bool passthrough = false) {
        if (Blank(raw)) return null;
        var s = raw.Trim().ToLowerInvariant();
        if (s is "ongoing" or "releasing" or "publishing" or "em andamento" or "andamento" or "en curso" or "en cours" or "in corso" or "连载中" or "連載中" or "연재중" or "онгоинг" or "продолжается")
            return "Ongoing";
        if (s is "completed" or "complete" or "finished" or "ended" or "finalizado" or "completo" or "concluído" or "concluido" or "terminé" or "completato" or "完结" or "完結" or "완결" or "завершён" or "завершен")
            return "Completed";
        if (s is "hiatus" or "on hiatus" or "pausado" or "en pausa" or "in pausa" or "приостановлен" or "заморожен")
            return "Hiatus";
        if (s is "cancelled" or "canceled" or "dropped" or "cancelado" or "abandonné" or "прекращён")
            return "Cancelled";
        return passthrough ? raw.Trim() : null;
    }
}
