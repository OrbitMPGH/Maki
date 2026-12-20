using System.Text.RegularExpressions;

namespace Maki.Metadata.Catalogue;

public static partial class CatalogueText {
    public const int MaxComparableLength = 128;
    public static string Normalize(string? text) {
        if (Blank(text)) return "";

        var span = text.AsSpan();
        if (Ascii.IsValid(span)) return NormalizeAscii(span);

        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var rune in text.Normalize(NormalizationForm.FormD).EnumerateRunes()) {

            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.NonSpacingMark) continue;
            if (Rune.IsLetterOrDigit(rune)) {
                if (pendingSpace && builder.Length > 0) builder.Append(' ');
                pendingSpace = false;
                builder.Append(Rune.ToLowerInvariant(rune));
            } else pendingSpace = true;
        }
        return builder.ToString();
    }

    static string NormalizeAscii(ReadOnlySpan<char> span) {
        char[]? rented = span.Length > 256 ? System.Buffers.ArrayPool<char>.Shared.Rent(span.Length) : null;
        Span<char> buffer = rented ?? stackalloc char[256];
        try {
            var len = 0;
            var pendingSpace = false;
            foreach (var c in span)
                if ((uint)(c - 'a') <= ('z' - 'a') || (uint)(c - '0') <= ('9' - '0')) {
                    if (pendingSpace && len > 0) buffer[len++] = ' ';
                    pendingSpace = false;
                    buffer[len++] = c;
                } else if ((uint)(c - 'A') <= ('Z' - 'A')) {
                    if (pendingSpace && len > 0) buffer[len++] = ' ';
                    pendingSpace = false;
                    buffer[len++] = (char)(c + 32);
                } else pendingSpace = true;
            return len == 0 ? "" : new string(buffer[..len]);
        } finally { if (rented is not null) System.Buffers.ArrayPool<char>.Shared.Return(rented); }
    }

    internal static int? NormalizedLetterCount(string text) {
        var count = 0;
        foreach (var c in text) {
            if (char.IsSurrogate(c) || c is >= '\uAC00' and <= '\uD7A3') return null;
            if (char.IsLetterOrDigit(c)) count++;
        }
        return count;
    }

    public static string[] Tokenize(string? text) {
        var normalized = Normalize(text);
        return normalized.Length == 0 ? [] : normalized.Split(' ', RemoveEmptyEntries);
    }

    public static string TokenSortKey(string? text) {
        var tokens = Tokenize(text);
        if (tokens.Length <= 1) return tokens.Length == 0 ? "" : tokens[0];
        Array.Sort(tokens, Ord);
        return string.Join(' ', tokens);
    }

    public static string RomanizationKey(string? text) {
        var key = TokenSortKey(text);
        if (key.Length == 0 || !(HasMacron(text) || LooksJapaneseRomanized(key))) return key;
        var builder = new StringBuilder(key.Length);
        for (var i = 0; i < key.Length; i++) {
            var c = key[i];
            var next = i + 1 < key.Length ? key[i + 1] : ' ';
            if (c == 'm' && next is 'b' or 'm' or 'p') c = 'n';
            builder.Append(c);
            if ((c == 'o' && next is 'u' or 'o') || (c == 'u' && next == 'u')) i++;
            else if (c == 'o' && next == 'h' && (i + 2 >= key.Length || !"aiueo".Contains(key[i + 2]))) i++;
        }
        return builder.ToString();
    }

    static bool HasMacron(string? text) => text is not null && text.AsSpan().IndexOfAny("āīūēōĀĪŪĒŌ") >= 0;

    [GeneratedRegex("^(?:(?:(?:kk|ss|tt|pp|tch|ssh|cch)|(?:ky|gy|ny|hy|by|py|my|ry|sy|zy|ty|dy|jy|sh|ch|ts|[kgsztdnhbpmyrwfj]))?(?:oh|[aiueo])|n(?![aiueoy])|m(?=[bmp]))+$")]
    private static partial Regex RomajiToken();
    internal static bool LooksJapaneseRomanized(string key) {
        var span = key.AsSpan();
        var regex = RomajiToken();
        var i = 0;
        while (i < span.Length) {
            while (i < span.Length && span[i] == ' ') i++;
            if (i >= span.Length) break;
            var start = i;
            while (i < span.Length && span[i] != ' ') i++;
            if (!regex.IsMatch(span.Slice(start, i - start))) return false;
        }
        return true;
    }

    public static bool IsExpandable(ReadOnlySpan<char> token) {
        if (token.Length == 0) return false;
        foreach (var c in token)
            if (c is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9'))) return false;
        return true;
    }

    internal static bool IsExpandable(ReadOnlySpan<byte> utf8) {
        if (utf8.Length == 0) return false;
        foreach (var b in utf8)
            if (b is not ((>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9')))
                return false;
        return true;
    }

    public static int BoundedDistance<T>(ReadOnlySpan<T> a, ReadOnlySpan<T> b, int max, Span<int> scratch)
        where T : IEquatable<T> {
        if (max < 0) return 1;

        if (Abs(a.Length - b.Length) > max) return max + 1;
        if (a.Length > MaxComparableLength || b.Length > MaxComparableLength) return max + 1;
        if (a.SequenceEqual(b)) return 0;
        if (a.Length == 0 || b.Length == 0) {
            var length = Max(a.Length, b.Length);
            return length <= max ? length : max + 1;
        }
        var width = b.Length + 1;
        if (scratch.Length < width * 3)
            throw new ArgumentException($"Scratch needs {width * 3} ints for a {b.Length}-byte target.", nameof(scratch));
        var twoBack = scratch[..width];
        var oneBack = scratch.Slice(width, width);
        var current = scratch.Slice(width * 2, width);
        for (var j = 0; j <= b.Length; j++) oneBack[j] = j;
        for (var i = 1; i <= a.Length; i++) {
            current[0] = i;
            var rowMin = i;
            for (var j = 1; j <= b.Length; j++) {
                var cost = a[i - 1].Equals(b[j - 1]) ? 0 : 1;
                var value = Min(Min(current[j - 1] + 1, oneBack[j] + 1), oneBack[j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1].Equals(b[j - 2]) && a[i - 2].Equals(b[j - 1]))
                    value = Min(value, twoBack[j - 2] + 1);
                current[j] = value;
                if (value < rowMin) rowMin = value;
            }

            if (rowMin > max) return max + 1;
            var recycled = twoBack;
            twoBack = oneBack;
            oneBack = current;
            current = recycled;
        }
        var distance = oneBack[b.Length];
        return distance <= max ? distance : max + 1;
    }

    public static int BoundedDistance<T>(ReadOnlySpan<T> a, ReadOnlySpan<T> b, int max)
        where T : IEquatable<T> {
        if (Abs(a.Length - b.Length) > max || a.Length > MaxComparableLength || b.Length > MaxComparableLength) return max + 1;
        return BoundedDistance(a, b, max, new int[(b.Length + 1) * 3]);
    }

    public static int[] RentScratch(int maxTargetLength) => new int[(maxTargetLength + 1) * 3];
    public static uint LetterMask(ReadOnlySpan<byte> ascii) {
        var mask = 0u;
        foreach (var c in ascii)
            mask |= c switch {
                >= (byte)'a' and <= (byte)'z' => 1u << (c - 'a'),
                >= (byte)'A' and <= (byte)'Z' => 1u << (c - 'A'),
                >= (byte)'0' and <= (byte)'9' => 1u << 26,
                _ => 1u << 27,
            };
        return mask;
    }

    public static int MaskLowerBound(uint a, uint b) =>
        Max(System.Numerics.BitOperations.PopCount(a & ~b), System.Numerics.BitOperations.PopCount(b & ~a));
}
