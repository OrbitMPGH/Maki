using System.Text;

namespace Maki.Core.Text;

/// <summary>
/// Character-by-character Simplified and Traditional Chinese conversion from OpenCC's tables
/// (<c>Text/OpenCC</c>), so 名侦探柯南 and 名偵探柯南 can be compared as one title. A character
/// with several readings takes OpenCC's first, which is enough for matching but not for display.
/// </summary>
public static class ChineseScript
{
    private static readonly Lazy<(Dictionary<int, int> ToSimplified, Dictionary<int, int> ToTraditional)> Tables =
        new(() => (Load("TSCharacters.txt"), Load("STCharacters.txt")));

    public static string ToSimplified(string text) => Convert(text, Tables.Value.ToSimplified);

    public static string ToTraditional(string text) => Convert(text, Tables.Value.ToTraditional);

    /// <summary>The text as given, then its Simplified and Traditional forms where they differ from it.</summary>
    public static IReadOnlyList<string> Variants(string text)
    {
        if (!HasHan(text))
        {
            return [text];
        }

        var variants = new List<string> { text };
        foreach (var form in new[] { ToSimplified(text), ToTraditional(text) })
        {
            if (!variants.Contains(form, StringComparer.Ordinal))
            {
                variants.Add(form);
            }
        }

        return variants;
    }

    public static bool HasHan(string text)
    {
        foreach (var c in text)
        {
            if (c is >= '㐀' and <= '鿿' or >= '豈' and <= '﫿' || char.IsSurrogate(c))
            {
                return true;
            }
        }

        return false;
    }

    private static string Convert(string text, Dictionary<int, int> map)
    {
        if (!HasHan(text))
        {
            return text;
        }

        StringBuilder? converted = null;
        var index = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (map.TryGetValue(rune.Value, out var target) && target != rune.Value)
            {
                converted ??= new StringBuilder(text.Length).Append(text, 0, index);
                converted.Append(char.ConvertFromUtf32(target));
            }
            else
            {
                converted?.Append(rune.ToString());
            }

            index += rune.Utf16SequenceLength;
        }

        return converted?.ToString() ?? text;
    }

    private static Dictionary<int, int> Load(string name)
    {
        using var stream = typeof(ChineseScript).Assembly.GetManifestResourceStream($"Maki.Core.Text.OpenCC.{name}")
                           ?? throw new InvalidOperationException($"Missing embedded OpenCC table {name}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var map = new Dictionary<int, int>(4200);
        while (reader.ReadLine() is { } line)
        {
            var tab = line.IndexOf('\t');
            if (tab <= 0 || tab + 1 >= line.Length)
            {
                continue;
            }

            if (Rune.TryGetRuneAt(line, 0, out var from) && from.Utf16SequenceLength == tab &&
                Rune.TryGetRuneAt(line, tab + 1, out var to))
            {
                map.TryAdd(from.Value, to.Value);
            }
        }

        return map;
    }
}
