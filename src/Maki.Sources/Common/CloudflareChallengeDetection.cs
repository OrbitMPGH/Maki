namespace Maki.Sources.Common;

public sealed class ChallengeException(string? message = null) : Exception(message);

public enum PageVerdict { Unknown, Challenge, Blocked }
public static class CloudflareChallengeDetection {
    public static async Task<PageVerdict> ClassifyAsync(IPage page, IReadOnlyList<string> blockedTitleContains, IReadOnlyList<string> blockedContentContains) {
        try {
            var title = await page.GetTitleAsync();
            var content = await page.GetContentAsync();
            if (blockedTitleContains.Any(s => title.Contains(s, OrdinalIgnoreCase))
                || blockedContentContains.Any(s => content.Contains(s, OrdinalIgnoreCase)))
                return PageVerdict.Blocked;
            return IsChallenge(title, content) ? PageVerdict.Challenge : PageVerdict.Unknown;
        } catch (PuppeteerException) { return PageVerdict.Unknown; }
    }

    internal static bool IsChallenge(string title, string content) =>
        title.Contains("Just a moment", OrdinalIgnoreCase)
        || content.Contains("cf-challenge", OrdinalIgnoreCase)
        || content.Contains("cf-chl", OrdinalIgnoreCase)
        || content.Contains("__cf_chl", OrdinalIgnoreCase);
    public static async Task<string> GetContentHtmlAsync(this IHtmlFetcher fetcher, string url, CancellationToken ct) {
        var html = await fetcher.GetHtmlAsync(url, ct);
        return ChallengeAwareFetcher.LooksLikeChallenge(html)
            ? throw new SourceErrorException($"{url} answered with a Cloudflare challenge page instead of content")
            : html;
    }
}
