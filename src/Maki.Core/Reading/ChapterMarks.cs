using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Maki.Core.Images;

namespace Maki.Core.Reading;

/// <summary>
/// Where each chapter of a volume file starts, as somebody marked it by hand. Takes the place of the
/// chapter markers in the page names (<see cref="Parsing.VolumeChapterScanner"/>) for a file that has
/// none, or whose markers number the chapters differently. Stored on <c>ChapterFile.ChapterMarks</c> as
/// "179|11:6,12:26": the page count the marks were set on, then each chapter and its zero-based first
/// page. A file with another page count is not the one that was marked, so its marks are ignored.
/// </summary>
public sealed class ChapterMarks
{
    private ChapterMarks(int pageCount, List<(decimal Chapter, int Page)> starts)
    {
        PageCount = pageCount;
        Starts = starts;
    }

    public int PageCount { get; }

    /// <summary>In page order, as marked.</summary>
    public IReadOnlyList<(decimal Chapter, int Page)> Starts { get; }

    /// <summary>
    /// The marks as the reader cuts the file. The pages before the first mark (the cover, the contents)
    /// go with the first chapter, or no chapter would show them.
    /// </summary>
    public IReadOnlyList<(decimal Chapter, int PageIndex)> Boundaries =>
        [.. Starts.Select((s, i) => (s.Chapter, i == 0 ? 0 : s.Page))];

    /// <summary>Null when there are no starts, one is outside the file, or a chapter or page is named twice.</summary>
    public static ChapterMarks? Create(int pageCount, IEnumerable<(decimal Chapter, int Page)> starts)
    {
        var ordered = starts.OrderBy(s => s.Page).ToList();
        return ordered.Count == 0 ||
               ordered.Any(s => s.Page < 0 || s.Page >= pageCount) ||
               ordered.DistinctBy(s => s.Page).Count() != ordered.Count ||
               ordered.DistinctBy(s => s.Chapter).Count() != ordered.Count
            ? null
            : new ChapterMarks(pageCount, ordered);
    }

    /// <summary>Null for an empty or unreadable value.</summary>
    public static ChapterMarks? Parse(string? stored)
    {
        if (string.IsNullOrEmpty(stored) || stored.IndexOf('|') is not (> 0 and var bar) ||
            !int.TryParse(stored.AsSpan(0, bar), NumberStyles.None, CultureInfo.InvariantCulture, out var pageCount))
        {
            return null;
        }

        var starts = new List<(decimal, int)>();
        foreach (var part in stored[(bar + 1)..].Split(','))
        {
            var colon = part.IndexOf(':');
            if (colon <= 0 ||
                !decimal.TryParse(part.AsSpan(0, colon), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var chapter) ||
                !int.TryParse(part.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var page))
            {
                return null;
            }

            starts.Add((chapter, page));
        }

        return Create(pageCount, starts);
    }

    /// <summary>
    /// Part of a page URL's version: the same chapter page is another image once the marks change, though
    /// the file does not. Empty without marks, so clearing them gives the old URLs back.
    /// </summary>
    public static string TagOf(string? stored) => string.IsNullOrEmpty(stored)
        ? string.Empty
        : "-c" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(stored)).AsSpan(0, 4));

    /// <summary>The marks after some chapters got other numbers; null when that leaves two chapters with one.</summary>
    public ChapterMarks? Renumbered(IReadOnlyDictionary<decimal, decimal> numbers) =>
        Create(PageCount, Starts.Select(s => (numbers.GetValueOrDefault(s.Chapter, s.Chapter), s.Page)));

    /// <summary>
    /// The marks on the same file after its tall pages were split, or after that was undone. Two chapters
    /// that started on pieces of one page cannot both start there again: the later one gets the next page.
    /// </summary>
    public ChapterMarks? Carried(PageSplitMap map, bool undo)
    {
        if (!undo)
        {
            return Create(map.NewStart(PageCount), Starts.Select(s => (s.Chapter, map.NewStart(s.Page))));
        }

        var pageCount = map.OldIndex(PageCount - 1) + 1;
        var starts = new List<(decimal, int)>();
        var free = 0;
        foreach (var (chapter, page) in Starts)
        {
            var start = Math.Max(free, map.OldIndex(page));
            if (start < pageCount)
            {
                starts.Add((chapter, start));
            }

            free = start + 1;
        }

        return Create(pageCount, starts);
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{PageCount}|{string.Join(',', Starts.Select(s => string.Create(CultureInfo.InvariantCulture, $"{s.Chapter:0.############################}:{s.Page}")))}");
}
