using Maki.Core.Sources;

namespace Maki.Sources.Common;

internal static class BodyText
{
    /// <summary>The text content of an HTML fragment; null for a blank one.</summary>
    public static string? Plain(string? html) =>
        string.IsNullOrWhiteSpace(html) ? null : HtmlRead.Parse(html).Body?.TextContent.Trim();

    /// <summary>The first 100 characters of a response body, for an error message.</summary>
    public static string Snippet(string body) => body.Length <= 100 ? body : body[..100];

    /// <summary>The failure for a response that is not the shape a source reads, quoting the start of its body.</summary>
    public static SourceErrorException Unexpected(object url, string body) =>
        new($"Unexpected response from {url}: {Snippet(body)}");
}
