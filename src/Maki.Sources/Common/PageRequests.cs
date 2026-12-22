using Maki.Core.Sources;

namespace Maki.Sources.Common;

/// <summary>Page lists for image hosts that only answer a request carrying the site's own Referer.</summary>
internal static class PageRequests
{
    public static Dictionary<string, string> RefererHeader(string baseUrl) => new() { ["Referer"] = $"{baseUrl}/" };

    /// <summary>
    /// One request per URL, in order, each with the site's Referer, or with no headers when
    /// <paramref name="baseUrl"/> is null. Null and empty URLs are skipped.
    /// </summary>
    public static List<PageRequest> ToPageRequests(this IEnumerable<string?> urls, string? baseUrl = null)
    {
        var headers = baseUrl is null ? null : RefererHeader(baseUrl);
        return urls
            .Where(url => !string.IsNullOrEmpty(url))
            .Select(url => new PageRequest(url!, headers))
            .ToList();
    }
}
