namespace Maki.Sources.Common;

internal static class BodyText {
    public static string? Plain(string? html) =>
        Blank(html) ? null : SourceHelp.ParseHtml(html).Body?.TextContent.Trim();
    public static string Snippet(string body) => body.Length <= 100 ? body : body[..100];
}
