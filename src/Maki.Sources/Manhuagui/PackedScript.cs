namespace Maki.Sources.Manhuagui;

public static partial class PackedScript {
    [GeneratedRegex(@"\}\('(?<p>.*?)',(?<a>\d+),(?<c>\d+),'(?<k>[A-Za-z0-9+/=]+)'\[", RegexOptions.Singleline)]
    private static partial Regex PackedCallRegex();
    [GeneratedRegex(@"\{.*\}", RegexOptions.Singleline)]
    private static partial Regex JsonBodyRegex();
    [GeneratedRegex(@"\b\w+\b")]
    private static partial Regex TokenRegex();
    public static ManhuaguiChapterData Unpack(string html) {
        var match = PackedCallRegex().Match(html);
        if (!match.Success)
            throw new InvalidDataException("manhuagui: packed script layout changed, no match for the packer call");
        // The packer escapes single quotes inside its own string literal; undo that before
        // the string is used as a plain JS-ish template.
        var template = match.Groups["p"].Value.Replace("\\'", "'");
        var baseN = int.Parse(match.Groups["a"].Value, CultureInfo.InvariantCulture);
        var words = LzString.DecompressFromBase64(match.Groups["k"].Value).Split('|');
        var unpacked = TokenRegex().Replace(template, m => Substitute(m.Value, baseN, words));
        var jsonMatch = JsonBodyRegex().Match(unpacked);
        if (!jsonMatch.Success) throw new InvalidDataException("manhuagui: unpacked script has no JSON body");
        return JsonSerializer.Deserialize<ManhuaguiChapterData>(jsonMatch.Value)
            ?? throw new InvalidDataException("manhuagui: chapter JSON deserialized to null");
    }

    private static string Substitute(string token, int baseN, string[] words) {
        var value = 0;
        foreach (var ch in token) {
            var digit = BaseDigit(ch);
            if (digit < 0) return token;
            value = value * baseN + digit;
        }
        return value < words.Length && words[value].Length > 0 ? words[value] : token;
    }

    private static int BaseDigit(char ch) => ch switch {
        >= '0' and <= '9' => ch - '0',
        >= 'a' and <= 'z' => ch - 'a' + 10,
        >= 'A' and <= 'Z' => ch - 'A' + 36,
        _ => -1
    };
}

public record ManhuaguiChapterData(
    [property: JsonPropertyName("bid")] int Bid, [property: JsonPropertyName("bname")] string? Bname,
    [property: JsonPropertyName("cid")] int Cid, [property: JsonPropertyName("cname")] string? Cname,
    [property: JsonPropertyName("files")] List<string> Files, [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("sl")] ManhuaguiSl Sl);

public record ManhuaguiSl([property: JsonPropertyName("e")] long E, [property: JsonPropertyName("m")] string M);
