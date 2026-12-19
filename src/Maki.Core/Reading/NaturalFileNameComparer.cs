namespace Maki.Core.Reading;

/// <summary>Total-order natural filename comparer (ASCII digit runs by numeric value, then padding, then ordinal).</summary>
public sealed class NaturalFileNameComparer : StringComparer
{
    public static readonly NaturalFileNameComparer Instance = new();
    private NaturalFileNameComparer() { }

    public override int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            char cx = x[i], cy = y[j];
            if (char.IsAsciiDigit(cx) && char.IsAsciiDigit(cy))
            {
                int startX = i, startY = j;
                while (i < x.Length && char.IsAsciiDigit(x[i])) i++;
                while (j < y.Length && char.IsAsciiDigit(y[j])) j++;

                var digitsX = TrimLeadingZeros(x.AsSpan(startX, i - startX));
                var digitsY = TrimLeadingZeros(y.AsSpan(startY, j - startY));
                var byValue = digitsX.Length != digitsY.Length
                    ? digitsX.Length.CompareTo(digitsY.Length)
                    : digitsX.CompareTo(digitsY, StringComparison.Ordinal);
                if (byValue != 0) return byValue;

                // Less padding ("1") sorts before more ("01") for deterministic ordering.
                var byPadding = (i - startX).CompareTo(j - startY);
                if (byPadding != 0) return byPadding;
                continue;
            }

            var byChar = char.ToUpperInvariant(cx).CompareTo(char.ToUpperInvariant(cy));
            if (byChar != 0) return byChar;
            i++;
            j++;
        }

        if (i < x.Length) return 1;
        if (j < y.Length) return -1;
        // Ordinal tie-break makes equal-under-Compare imply exact equality (matching Equals).
        return string.CompareOrdinal(x, y);
    }

    private static ReadOnlySpan<char> TrimLeadingZeros(ReadOnlySpan<char> digits)
    {
        var k = 0;
        while (k < digits.Length - 1 && digits[k] == '0') k++;
        return digits[k..];
    }

    public override bool Equals(string? x, string? y) => string.Equals(x, y, StringComparison.Ordinal);
    public override int GetHashCode(string obj) => Ordinal.GetHashCode(obj);
}
