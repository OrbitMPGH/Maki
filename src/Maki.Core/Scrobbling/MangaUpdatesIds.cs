namespace Maki.Core.Scrobbling;

public static class MangaUpdatesIds {
    const string Digits = "0123456789abcdefghijklmnopqrstuvwxyz";
    const int SlugLength = 7;
    public static string ToSlug(long seriesId) {
        if (seriesId <= 0) throw new ArgumentOutOfRangeException(nameof(seriesId));
        Span<char> buffer = stackalloc char[13];
        var i = buffer.Length;
        while (seriesId > 0) {
            buffer[--i] = Digits[(int)(seriesId % 36)];
            seriesId /= 36;
        }
        return new string(buffer[i..]);
    }

    public static bool TryToSeriesId(string? slug, out long seriesId) {
        seriesId = 0;
        if (Empty(slug) || slug.Length > 13) return false;
        long value = 0;
        try {
            foreach (var ch in slug) {
                var digit = Digits.IndexOf(char.ToLowerInvariant(ch));
                if (digit < 0) return false;
                value = checked(value * 36 + digit);
            }
        } catch (OverflowException) { return false; }
        if (value <= 0) return false;
        seriesId = value;
        return true;
    }

    public static bool TryParse(string? input, out string slug) {
        slug = "";
        var text = input?.Trim() ?? "";
        if (text.Length == 0) return false;
        if (text.All(char.IsAsciiLetterOrDigit)) {
            if ((!text.Any(char.IsAsciiLetter) && text.Length < SlugLength) || !TryToSeriesId(text, out _)) return false;
            slug = text.ToLowerInvariant();
            return true;
        }
        if (ScrobbleMatching.ParseWebLinks([text]).TryGetValue("mangaupdates", out var linked) && TryToSeriesId(linked, out _)) {
            slug = linked;
            return true;
        }
        return false;
    }
}
