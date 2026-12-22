using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Maki.Core.Http;

namespace Maki.Sources.Common;

/// <summary>Fetching and reading the HTML pages the scrapers share.</summary>
internal static class HtmlRead
{
    private static readonly HtmlParser Parser = new();

    public static IHtmlDocument Parse(string html) => Parser.ParseDocument(html);

    public static Task<IHtmlDocument> ParseAsync(string html, CancellationToken ct) => Parser.ParseDocumentAsync(html, ct);

    public static async Task<IHtmlDocument> GetDocumentAsync(this HttpClient client, string path, CancellationToken ct) =>
        await ParseAsync(await client.GetStringAsync(path, ct), ct);

    public static async Task<IHtmlDocument> GetDocumentAsync(this IHtmlFetcher fetcher, string url, CancellationToken ct) =>
        await ParseAsync(await fetcher.GetHtmlAsync(url, ct), ct);

    /// <summary>Trimmed text of the first match, "" when that element is empty, null when nothing matches.</summary>
    public static string? TextOf(this IParentNode node, string selector) =>
        node.QuerySelector(selector)?.TextContent.Trim();

    /// <summary>An attribute of the first match, untrimmed; null when nothing matches or it lacks the attribute.</summary>
    public static string? AttrOf(this IParentNode node, string selector, string attribute) =>
        node.QuerySelector(selector)?.GetAttribute(attribute);
}
