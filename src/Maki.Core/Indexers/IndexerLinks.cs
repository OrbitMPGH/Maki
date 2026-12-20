namespace Maki.Core.Indexers;

public static class IndexerLinks {
    static readonly HashSet<string> KeyParameters = new(OrdIgnoreCase) { "apikey", "api_key", "jackett_apikey", };

    public static string? WithoutApiKey(string? link) {
        if (link is null || link.StartsWith("magnet:", OrdinalIgnoreCase)) return link;
        var queryStart = link.IndexOf('?');
        if (queryStart < 0) return link;
        var fragmentStart = link.IndexOf('#', queryStart);
        var queryEnd = fragmentStart < 0 ? link.Length : fragmentStart;
        var parts = link[(queryStart + 1)..queryEnd].Split('&');
        var kept = parts.Where(p => !KeyParameters.Contains(p.Split('=', 2)[0])).ToArray();
        if (kept.Length == parts.Length) return link;
        var query = kept.Length == 0 ? "" : "?" + string.Join('&', kept);
        return link[..queryStart] + query + link[queryEnd..];
    }
}
