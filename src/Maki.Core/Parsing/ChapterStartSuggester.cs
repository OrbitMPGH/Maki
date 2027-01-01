using System.Globalization;
using System.Text.RegularExpressions;
using Maki.Core.Images;

namespace Maki.Core.Parsing;

/// <summary>
/// Works out where a volume file's chapters start, for somebody to check: from the folders its pages are
/// in, else from the contents page and the pages it lists. A chapter found neither way is left out.
/// </summary>
public static partial class ChapterStartSuggester
{
    public enum Evidence
    {
        None,
        Folders,
        ContentsPage
    }

    /// <param name="Page">Zero-based position in the file.</param>
    /// <param name="Confirmed">The folder or the page itself names the chapter. False when only the contents page says so.</param>
    public readonly record struct Start(decimal Chapter, int Page, bool Confirmed);

    /// <param name="ContentsPage">Zero-based position of the contents page, when that is where the starts came from.</param>
    public sealed record Suggestion(Evidence From, int? ContentsPage, IReadOnlyList<Start> Starts)
    {
        public static readonly Suggestion Nothing = new(Evidence.None, null, []);
    }

    /// <summary>How far in the contents page is looked for: past the cover, colour pages and title page.</summary>
    public const int ContentsWithin = 14;

    private const int SilentOpenings = 4;

    [GeneratedRegex("[0-9]+(?:\\.[0-9]+)?")]
    private static partial Regex Number();

    /// <param name="pageNames">The file's pages in reading order.</param>
    /// <param name="chapters">The chapters linked to the file.</param>
    /// <param name="read">Reads one page's text. Null when it cannot; asked for a page once.</param>
    public static async Task<Suggestion> SuggestAsync(IReadOnlyList<string> pageNames, IReadOnlyCollection<decimal> chapters,
        Func<int, CancellationToken, Task<IReadOnlyList<TextLine>?>> read, CancellationToken ct)
    {
        if (FromFolders(pageNames, chapters) is { Count: >= 2 } folders)
        {
            return new Suggestion(Evidence.Folders, null, folders);
        }

        var texts = new Dictionary<int, IReadOnlyList<TextLine>>();
        async Task<IReadOnlyList<TextLine>> TextAsync(int page)
        {
            if (!texts.TryGetValue(page, out var lines))
            {
                texts[page] = lines = await read(page, ct) ?? [];
            }

            return lines;
        }

        ContentsPage.Reading? contents = null;
        var at = 0;
        for (var i = 0; i < Math.Min(ContentsWithin, pageNames.Count); i++)
        {
            if (ContentsPage.Read(await TextAsync(i), chapters, pageNames.Count) is { } reading &&
                (contents is null || reading.Entries.Count > contents.Entries.Count))
            {
                (contents, at) = (reading, i);
            }

            // Every chapter has its page: nothing later can be a better one.
            if (contents?.Entries.Count == chapters.Distinct().Count())
            {
                break;
            }
        }

        if (contents is null)
        {
            return Suggestion.Nothing;
        }

        var labels = PageLabels.Of(pageNames);
        var paired = contents.Entries.ToDictionary(e => e.Page, e => e.Chapter);
        var starts = new List<Start>();
        var silent = 0;
        int? found = null;
        foreach (var printed in contents.Pages)
        {
            if ((labels is null ? printed : PageLabels.IndexOf(labels, printed)) is not { } expected)
            {
                continue;
            }

            // The page itself says which chapter it opens, whatever number the contents page seemed to
            // give it. A release whose first few openings say nothing will not start to later.
            decimal? named = null;
            var page = expected + (labels is null ? found ?? 0 : 0);
            foreach (var step in silent >= SilentOpenings && found is null ? [] : Steps(found, labels is not null))
            {
                var index = expected + step;
                if (index <= at || index >= pageNames.Count ||
                    ContentsPage.ChapterNamed(await TextAsync(index), chapters, contents.Word) is not { } chapter)
                {
                    continue;
                }

                // The title is often printed a page or two in, so with printed numbers to go by it says
                // which chapter this is and not where it starts.
                (named, found) = (chapter, step);
                page = labels is null ? index : Math.Min(index, expected);
                break;
            }

            silent += named is null ? 1 : 0;
            if (named is { } certain)
            {
                starts.Add(new Start(certain, page, Confirmed: true));
            }
            else if (paired.TryGetValue(printed, out var likely) && page > at && page < pageNames.Count)
            {
                starts.Add(new Start(likely, page, Confirmed: false));
            }
        }

        var rising = Rising(starts);
        // The first chapter follows the contents page, and its number is the one most often not read.
        var first = chapters.Min();
        if (rising.Count > 0 && rising[0].Chapter > first && rising[0].Page > at + 1)
        {
            rising.Insert(0, new Start(first, at + 1, Confirmed: false));
        }

        return rising.Count == 0 ? Suggestion.Nothing : new Suggestion(Evidence.ContentsPage, at, rising);
    }

    /// <summary>Where to look for the chapter's title around the expected page: where the last one was, then further off.</summary>
    private static IEnumerable<int> Steps(int? known, bool numbered) =>
        (numbered ? [0, 1, 2, -1] : known is { } last ? [last, last + 1, last - 1] : new[] { 0, 1, 2, 3, 4, -1, -2 })
        .OrderByDescending(step => step == known);

    /// <summary>
    /// The largest set of starts whose chapters rise with their pages, a confirmed one weighing more than
    /// any pairing: a page that only mentions another chapter falls out.
    /// </summary>
    private static List<Start> Rising(List<Start> starts)
    {
        var ordered = starts.OrderBy(s => s.Page).ThenByDescending(s => s.Confirmed).ToList();
        var weight = new int[ordered.Count];
        var before = new int[ordered.Count];
        var last = -1;
        for (var i = 0; i < ordered.Count; i++)
        {
            var own = ordered[i].Confirmed ? 3 : 1;
            (weight[i], before[i]) = (own, -1);
            for (var j = 0; j < i; j++)
            {
                if (ordered[j].Page < ordered[i].Page && ordered[j].Chapter < ordered[i].Chapter && weight[j] + own > weight[i])
                {
                    (weight[i], before[i]) = (weight[j] + own, j);
                }
            }

            last = last < 0 || weight[i] > weight[last] ? i : last;
        }

        var kept = new List<Start>();
        for (var i = last; i >= 0; i = before[i])
        {
            kept.Add(ordered[i]);
        }

        kept.Reverse();
        return kept;
    }

    /// <summary>One folder per chapter, named with its number: "Freezing 060 Doubt/003.jpg".</summary>
    private static List<Start> FromFolders(IReadOnlyList<string> pageNames, IReadOnlyCollection<decimal> chapters)
    {
        var starts = new List<Start>();
        var known = chapters.ToHashSet();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? last = null;
        for (var i = 0; i < pageNames.Count; i++)
        {
            var name = pageNames[i].Replace('\\', '/');
            var folder = name.LastIndexOf('/') is >= 0 and var slash ? name[..slash] : string.Empty;
            if (folder == last)
            {
                continue;
            }

            last = folder;
            if (!seen.Add(folder))
            {
                return [];
            }

            var own = folder[(folder.LastIndexOf('/') + 1)..];
            foreach (Match match in Number().Matches(own))
            {
                if (decimal.TryParse(match.Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) &&
                    known.Contains(number))
                {
                    if (starts.Any(s => s.Chapter == number))
                    {
                        return [];
                    }

                    starts.Add(new Start(number, i, Confirmed: true));
                    break;
                }
            }
        }

        return starts;
    }
}
