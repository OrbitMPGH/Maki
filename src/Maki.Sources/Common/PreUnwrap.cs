namespace Maki.Sources.Common;

// FlareSolverr wraps raw JSON responses in an HTML <pre>.
internal static class PreUnwrap
{
    public static async Task<string> UnwrapAsync(string body, string? url = null, CancellationToken ct = default)
    {
        var trimmed = body.TrimStart();
        if (!trimmed.StartsWith('<')) return body;
        var doc = await SourceHelp.ParseHtmlAsync(body, ct);
        return PreOrThrow(doc.QuerySelector("pre")?.TextContent, trimmed, url);
    }

    public static string Unwrap(string body, string? url = null)
    {
        var trimmed = body.TrimStart();
        return !trimmed.StartsWith('<') ? body : PreOrThrow(SourceHelp.ParseHtml(body).QuerySelector("pre")?.TextContent, trimmed, url);
    }

    private static string PreOrThrow(string? pre, string trimmed, string? url) =>
        pre ?? throw new InvalidOperationException(
            $"Response for {url ?? "(unknown URL)"} looks like HTML with no <pre> to unwrap: \"{BodyText.Snippet(trimmed)}\"");
}
