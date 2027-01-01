using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Maki.Core.Images;

namespace Maki.Core.Parsing;

/// <summary>
/// Reads a volume's contents page: which printed page each chapter starts on, from the text lines and
/// where they stand. Contents pages come as lists, columns and collages, and the reader sometimes drops
/// a digit, so a chapter is paired with the number nearest to it, once the numbers have to rise with the
/// chapters, and a chapter left without one is left out rather than guessed.
/// </summary>
public static partial class ContentsPage
{
    /// <param name="Chapter">A chapter of the volume.</param>
    /// <param name="Page">The page number printed for it.</param>
    public readonly record struct Entry(decimal Chapter, int Page);

    // A number with the letters the reader mistakes for digits in it: "1I", "9O".
    [GeneratedRegex(@"[0-9OoIl|\]]+(?:\.[0-9]+)?")]
    private static partial Regex Digits();

    // A page number standing on its own, maybe spaced out ("0 9 1") or with a leader (".047", "- 25").
    [GeneratedRegex(@"^[^\p{L}\p{N}|\]]*([0-9OoIl|\]](?:\s?[0-9OoIl|\]]){0,3})[^\p{L}\p{N}]*$")]
    private static partial Regex Alone();

    // One closing a line that starts with the chapter: "27 Have You Ever Seen a Cattle Mutilation? = 75".
    [GeneratedRegex(@"(?<=[\s.=:…\-])([0-9OoIl|\]]{1,4})\s*\.?$")]
    private static partial Regex Closing();

    private readonly record struct Spot(double Left, double Top, double Right, double Bottom)
    {
        public double CentreX => (Left + Right) / 2;
        public double CentreY => (Top + Bottom) / 2;
    }

    /// <param name="Word">The word in front of the number, in lower case.</param>
    private sealed record Label(int Chapter, Spot Spot, int Line, bool Named, string? Word);

    private sealed record Number(int Value, Spot Spot, int Line, int Digits)
    {
        public bool Padded => Digits >= 3 && Value < 100;
    }

    /// <summary>What it costs to leave a chapter without a page, in shares of the page's diagonal.</summary>
    private const double Skip = 0.35;

    /// <summary>What a chapter label with no word in front of it ("12") costs over one with ("Chapter 12").</summary>
    private const double Bare = 0.03;

    /// <param name="Entries">In chapter order with rising pages.</param>
    /// <param name="Pages">Every page number on the page, the ones for bonus stories included.</param>
    /// <param name="Word">What it calls a chapter ("chapter", "game"), or null when it only numbers them.</param>
    public sealed record Reading(IReadOnlyList<Entry> Entries, IReadOnlyList<int> Pages, string? Word);

    /// <summary>
    /// Null unless the entries cover at least half of <paramref name="chapters"/> and two of them, which a
    /// story page full of numbers does not.
    /// </summary>
    public static Reading? Read(IReadOnlyList<TextLine> lines, IReadOnlyCollection<decimal> chapters, int pageCount)
    {
        var ordered = chapters.Distinct().Order().ToList();
        if (lines.Count == 0 || ordered.Count < 2)
        {
            return null;
        }

        var texts = Texts(lines);
        var numbers = Numbers(lines, texts, ordered, pageCount);
        if (numbers.Count(n => n.Padded) >= 2)
        {
            // Page numbers written "007" never appear as "7", so a "7" on such a page is a chapter.
            numbers = numbers.Where(n => n.Digits >= 3).ToList();
        }

        var labels = Labels(lines, texts, ordered);
        // "70", "71", "72" down the page are the chapters, each written once, not where they start.
        var alone = labels.Where(l => numbers.Any(n => n.Line == l.Line && n.Value == ordered[l.Chapter] && !n.Padded))
            .DistinctBy(l => l.Chapter).ToList();
        if (alone.Count * 2 >= ordered.Count && !numbers.Any(n => n.Padded))
        {
            var chapterLines = alone.Select(l => l.Line).ToHashSet();
            numbers = numbers.Where(n => !(chapterLines.Contains(n.Line) && ordered.Contains(n.Value))).ToList();
        }

        if (numbers.Count < 2)
        {
            return null;
        }

        var width = lines.Max(l => l.Right) - lines.Min(l => l.Left);
        var height = lines.Max(l => l.Bottom) - lines.Min(l => l.Top);
        var diagonal = Math.Max(1, Math.Sqrt((width * width) + (height * height)));
        var entries = Pair(ordered, labels, numbers, (label, number) => Distance(label.Spot, number.Spot) / diagonal);

        // The layout repeats: once a few pairs are known, the others stand the same way from each other.
        if (entries.Count >= 3)
        {
            var dx = Median(entries.Select(e => e.Number.Spot.CentreX - e.Label.Spot.CentreX));
            var dy = Median(entries.Select(e => e.Number.Spot.CentreY - e.Label.Spot.CentreY));
            var again = Pair(ordered, labels, numbers, (label, number) =>
            {
                var offX = number.Spot.CentreX - label.Spot.CentreX - dx;
                var offY = number.Spot.CentreY - label.Spot.CentreY - dy;
                return Math.Min(
                    Distance(label.Spot, number.Spot),
                    Math.Sqrt((offX * offX * 0.25) + (offY * offY))) / diagonal;
            });
            entries = again.Count >= entries.Count ? again : entries;
        }

        var found = entries.ToDictionary(e => e.Label.Chapter, e => e.Number.Value);
        Fill(ordered.Count, found, numbers);
        return found.Count < 2 || found.Count * 2 < ordered.Count
            ? null
            : new Reading(
                [.. found.OrderBy(f => f.Key).Select(f => new Entry(ordered[f.Key], f.Value))],
                [.. numbers.Select(n => n.Value).Distinct().Order()],
                labels.Where(l => l.Word is not null).GroupBy(l => l.Word).OrderByDescending(g => g.Select(l => l.Chapter).Distinct().Count())
                    .FirstOrDefault(g => g.Select(l => l.Chapter).Distinct().Count() > 1)?.Key);
    }

    /// <summary>
    /// The chapter a page says it opens ("Chapter 12"), or null when it names none of
    /// <paramref name="chapters"/> or more than one. A number after any other word is part of the story.
    /// </summary>
    /// <param name="word">What the contents page calls a chapter.</param>
    public static decimal? ChapterNamed(IReadOnlyList<TextLine> lines, IReadOnlyCollection<decimal> chapters, string? word)
    {
        var ordered = chapters.Distinct().Order().ToList();
        var named = Labels(lines, Texts(lines), ordered)
            .Where(l => l.Named && (l.Word is null || l.Word == word || l.Word is "chapter" or "episode"))
            .Select(l => l.Chapter).Distinct().ToList();
        return named.Count == 1 ? ordered[named[0]] : null;
    }

    private static List<string> Texts(IReadOnlyList<TextLine> lines) =>
        [.. lines.Select(l => l.Text.Normalize(NormalizationForm.FormKC).Replace('○', '0'))];

    private static List<Number> Numbers(IReadOnlyList<TextLine> lines, List<string> texts, List<decimal> chapters, int pageCount)
    {
        var numbers = new List<Number>();
        for (var i = 0; i < lines.Count; i++)
        {
            var match = Alone().Match(texts[i]);
            if (!match.Success)
            {
                match = Closing().Match(texts[i]);
                // "Chapter 24" ends in a number too, and that one is the chapter.
                if (!match.Success || !(HasNumberBefore(texts[i], match.Index) || IsPage(match.Groups[1].Value, chapters)))
                {
                    continue;
                }
            }

            var digits = Clean(match.Groups[1].Value);
            if (digits.Length is > 0 and <= 4 && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
                value > 0 && value <= pageCount + 10)
            {
                numbers.Add(new Number(value, SpotOf(lines[i], texts[i], match.Groups[1].Index, match.Groups[1].Length), i,
                    digits.Length));
            }
        }

        return numbers;
    }

    /// <summary>A number closing a line of words that cannot be a chapter of the volume: padded, or not one of them.</summary>
    private static bool IsPage(string digits, List<decimal> chapters) =>
        Clean(digits) is { Length: >= 3 } page && (page[0] == '0' || !chapters.Contains(decimal.Parse(page, CultureInfo.InvariantCulture)));

    private static bool HasNumberBefore(string text, int index) => text.AsSpan(0, index).IndexOfAnyInRange('0', '9') >= 0;

    private static List<Label> Labels(IReadOnlyList<TextLine> lines, List<string> texts, List<decimal> chapters)
    {
        var labels = new List<Label>();
        for (var i = 0; i < lines.Count; i++)
        {
            foreach (Match match in Digits().Matches(texts[i]))
            {
                var text = texts[i];
                if (match.Index > 0 && char.IsAsciiDigit(text[match.Index - 1]))
                {
                    continue;
                }

                var end = match.Index + match.Length;
                var before = text.AsSpan(0, match.Index).TrimEnd(" .:#-".AsSpan());
                var named = before.Length > 0 && char.IsLetter(before[^1]);
                // Letters read as digits only after a word: "Chapter 1I", never the "I" in a title.
                if ((!char.IsAsciiDigit(match.Value[0]) && !match.Value.Any(char.IsAsciiDigit)) ||
                    (!named && match.Value.Any(c => !char.IsAsciiDigit(c) && c != '.')) ||
                    (end < text.Length && char.IsLetter(text[end]) && !IsCounter(text[end])))
                {
                    continue;
                }

                if (decimal.TryParse(Clean(match.Value), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) &&
                    chapters.IndexOf(value) is >= 0 and var chapter && !(match.Value.Length >= 3 && match.Value[0] == '0'))
                {
                    labels.Add(new Label(chapter, SpotOf(lines[i], text, match.Index, match.Length), i, named || IsCounted(text, end),
                        named ? WordBefore(before) : null));
                }
            }
        }

        return labels;
    }

    private static string WordBefore(ReadOnlySpan<char> before)
    {
        var start = before.Length;
        while (start > 0 && char.IsLetter(before[start - 1]))
        {
            start--;
        }

        return before[start..].ToString().ToLowerInvariant();
    }

    /// <summary>"第12话": the counter stands after the number.</summary>
    private static bool IsCounted(string text, int end) => end < text.Length && IsCounter(text[end]);

    private static bool IsCounter(char c) => c >= '\u3400';

    private static string Clean(string digits)
    {
        var text = new StringBuilder(digits.Length);
        foreach (var c in digits)
        {
            if (!char.IsWhiteSpace(c))
            {
                text.Append(c switch { 'O' or 'o' => '0', 'I' or 'l' or '|' or ']' => '1', _ => c });
            }
        }

        return text.ToString();
    }

    /// <summary>Where part of a line stands, taking its characters as equally wide.</summary>
    private static Spot SpotOf(TextLine line, string text, int index, int length)
    {
        var each = (line.Right - line.Left) / Math.Max(1, text.Length);
        return new Spot(line.Left + (each * index), line.Top, line.Left + (each * (index + length)), line.Bottom);
    }

    /// <summary>The gap between two spots. Along a line it counts a third: a leader spans the page.</summary>
    private static double Distance(Spot a, Spot b)
    {
        var x = Math.Max(0, Math.Max(a.Left, b.Left) - Math.Min(a.Right, b.Right));
        var y = Math.Max(0, Math.Max(a.Top, b.Top) - Math.Min(a.Bottom, b.Bottom));
        var level = Math.Abs(a.CentreY - b.CentreY) < Math.Max(a.Bottom - a.Top, b.Bottom - b.Top) * 0.6;
        return level ? x / 3 : Math.Sqrt((x * x) + (y * y)) + (Math.Abs(a.CentreY - b.CentreY) * 0.1);
    }

    /// <summary>The cheapest way to give the chapters rising pages, each number used once, where leaving one out costs <see cref="Skip"/>.</summary>
    private static List<(Label Label, Number Number)> Pair(
        List<decimal> chapters, List<Label> labels, List<Number> numbers, Func<Label, Number, double> cost)
    {
        var byValue = numbers.OrderBy(n => n.Value).ToList();
        var best = new (double Cost, Label? Label)[chapters.Count, byValue.Count];
        for (var c = 0; c < chapters.Count; c++)
        {
            for (var n = 0; n < byValue.Count; n++)
            {
                best[c, n] = (double.MaxValue, null);
                foreach (var label in labels)
                {
                    // One box is the chapter or its page, unless the line holds both.
                    if (label.Chapter != c || (label.Line == byValue[n].Line && Overlap(label.Spot, byValue[n].Spot)))
                    {
                        continue;
                    }

                    var total = cost(label, byValue[n]) + (label.Named ? 0 : Bare);
                    if (total < best[c, n].Cost)
                    {
                        best[c, n] = (total, label);
                    }
                }
            }
        }

        // total[c, n]: chapters before c settled with numbers before n.
        var totals = new double[chapters.Count + 1, byValue.Count + 1];
        var choice = new byte[chapters.Count + 1, byValue.Count + 1];
        for (var c = 1; c <= chapters.Count; c++)
        {
            totals[c, 0] = c * Skip;
            choice[c, 0] = 1;
            for (var n = 1; n <= byValue.Count; n++)
            {
                (totals[c, n], choice[c, n]) = (totals[c, n - 1], 0);
                if (totals[c - 1, n] + Skip < totals[c, n])
                {
                    (totals[c, n], choice[c, n]) = (totals[c - 1, n] + Skip, 1);
                }

                // The same number read twice stands for one page.
                var before = n - 1;
                while (before > 0 && byValue[before - 1].Value == byValue[n - 1].Value)
                {
                    before--;
                }

                if (best[c - 1, n - 1].Label is not null && totals[c - 1, before] + best[c - 1, n - 1].Cost < totals[c, n])
                {
                    (totals[c, n], choice[c, n]) = (totals[c - 1, before] + best[c - 1, n - 1].Cost, 2);
                }
            }
        }

        var pairs = new List<(Label, Number)>();
        for (int c = chapters.Count, n = byValue.Count; c > 0;)
        {
            switch (choice[c, n])
            {
                case 0:
                    n--;
                    break;
                case 1:
                    c--;
                    break;
                default:
                    pairs.Add((best[c - 1, n - 1].Label!, byValue[n - 1]));
                    var value = byValue[n - 1].Value;
                    c--;
                    n--;
                    while (n > 0 && byValue[n - 1].Value == value)
                    {
                        n--;
                    }

                    break;
            }
        }

        pairs.Reverse();
        return pairs;
    }

    private static bool Overlap(Spot a, Spot b) => a.Left < b.Right && b.Left < a.Right;

    /// <summary>
    /// Chapters whose label did not read ("Chapter ...."), where as many unused numbers lie between
    /// their neighbours' pages as chapters are missing there.
    /// </summary>
    private static void Fill(int chapters, Dictionary<int, int> found, List<Number> numbers)
    {
        for (var first = 0; first < chapters; first++)
        {
            if (found.ContainsKey(first))
            {
                continue;
            }

            var last = first;
            while (last + 1 < chapters && !found.ContainsKey(last + 1))
            {
                last++;
            }

            var above = first == 0 ? 0 : found[first - 1];
            var below = last == chapters - 1 ? int.MaxValue : found[last + 1];
            var between = numbers.Select(n => n.Value).Distinct().Where(v => v > above && v < below).Order().ToList();
            if (between.Count == last - first + 1)
            {
                for (var i = first; i <= last; i++)
                {
                    found[i] = between[i - first];
                }
            }

            first = last;
        }
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted[sorted.Count / 2];
    }
}
