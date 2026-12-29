using Maki.Sources.Common;

namespace Maki.Api.Http;

/// <summary>
/// The name a cover is asked for under. A browser's for nearly every host: this stands in for the page's
/// own <c>img</c> request, and cdn.atsu.moe answers 403 to a name that starts with "Maki/". MangaDex is the
/// other way round: it sends whatever calls itself a browser to a challenge page.
/// </summary>
internal static class CoverUserAgent
{
    public static string For(Uri cover) =>
        cover.Host.Equals("mangadex.org", StringComparison.OrdinalIgnoreCase)
        || cover.Host.EndsWith(".mangadex.org", StringComparison.OrdinalIgnoreCase)
            ? HttpClientRegistrationExtensions.UserAgent
            : BrowserUserAgent.Value;
}
