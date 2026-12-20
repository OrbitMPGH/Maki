namespace Maki.Sources.Custom;

public static class CustomTemplate {
    public const string Query = "{query}";
    public const string SeriesId = "{seriesId}";
    public const string ChapterId = "{chapterId}";
    static readonly string[] Placeholders = [Query, SeriesId, ChapterId];
    public static Uri Expand(Uri baseUri, string template, string? seriesId = null, string? chapterId = null, string? query = null) {
        var text = template.Replace(SeriesId, seriesId ?? "", Ordinal)
            .Replace(ChapterId, chapterId ?? "", Ordinal)
            .Replace(Query, query is null ? "" : Uri.EscapeDataString(query), Ordinal);
        return new Uri(baseUri, text);
    }

    public static string? Match(Uri baseUri, string template, Uri url, string placeholder) {
        var templateUri = new Uri(baseUri, StripPlaceholders(template));
        if (!CustomHost.Same(templateUri.Host, url.Host)) return null;
        var pattern = PathPattern(new Uri(baseUri, template.Replace("{", "%7B").Replace("}", "%7D")).AbsolutePath, placeholder);
        var match = Regex.Match(url.AbsolutePath, pattern, CultureInvariant, Ms(250));
        return match.Success && match.Groups["id"].Value is { Length: > 0 } id ? Uri.UnescapeDataString(id) : null;
    }

    public static bool Mentions(string template, string placeholder) => template.Contains(placeholder, Ordinal);
    static string StripPlaceholders(string template) {
        var text = template;
        foreach (var p in Placeholders) text = text.Replace(p, "x", Ordinal);
        return text;
    }

    static string PathPattern(string escapedPath, string placeholder) {
        var escapedPlaceholder = placeholder.Replace("{", "%7B").Replace("}", "%7D");
        var builder = new StringBuilder("^");
        var rest = escapedPath;
        var named = false;
        while (rest.Length > 0) {
            var next = NextPlaceholder(rest, out var length);
            if (next < 0) {
                builder.Append(Regex.Escape(rest));
                break;
            }
            builder.Append(Regex.Escape(rest[..next]));
            var found = rest.Substring(next, length);
            if (!named && found == escapedPlaceholder) {
                builder.Append("(?<id>[^?#]+?)");
                named = true;
            } else builder.Append("[^/?#]+?");
            rest = rest[(next + length)..];
        }

        var pattern = builder.ToString();
        if (pattern.EndsWith('/')) pattern = pattern[..^1];
        return pattern + "/?$";
    }

    static int NextPlaceholder(string text, out int length) {
        var best = -1;
        length = 0;
        foreach (var p in Placeholders) {
            var escaped = p.Replace("{", "%7B").Replace("}", "%7D");
            var at = text.IndexOf(escaped, Ordinal);
            if (at >= 0 && (best < 0 || at < best)) {
                best = at;
                length = escaped.Length;
            }
        }
        return best;
    }
}

public static class CustomHost {
    public static bool Same(string a, string b) => string.Equals(Strip(a), Strip(b), OrdinalIgnoreCase);
    public static string Strip(string host) => host.StartsWith("www.", OrdinalIgnoreCase) ? host[4..] : host;
}
