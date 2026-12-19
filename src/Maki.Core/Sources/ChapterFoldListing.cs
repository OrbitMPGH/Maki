namespace Maki.Core.Sources;

public sealed record FoldedListing(
    IReadOnlyList<SourceChapter> Chapters, IReadOnlyDictionary<string, string> Parts, IReadOnlyList<ChapterFold> Broken);

// Rewrites a listing through its ChapterFolds. Partial listings omit fold parts instead of breaking folds.
public static class ChapterFoldListing
{
    public static FoldedListing Rewrite(IReadOnlyList<SourceChapter> listing, IReadOnlyList<ChapterFold> folds, bool complete)
    {
        if (folds.Count == 0) return new FoldedListing(listing, new Dictionary<string, string>(), []);

        var chapters = listing.ToList();
        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        var broken = new List<ChapterFold>();
        foreach (var fold in folds)
        {
            var wanted = fold.Parts;
            var listed = wanted
                .Select(p => chapters.FirstOrDefault(c =>
                    c.SourceChapterId == p.SourceChapterId && c.Number == p.Number && SourceLanguages.Same(c.Language, fold.Language)))
                .ToList();
            if (wanted.Count == 0 || listed.Any(l => l is null))
            {
                if (complete) broken.Add(fold);
                else chapters.RemoveAll(c => listed.Contains(c) ||
                    (wanted.Any(p => p.Number == c.Number) && SourceLanguages.Same(c.Language, fold.Language)));
                continue;
            }

            var present = listed.OfType<SourceChapter>().ToList();
            var index = chapters.IndexOf(present[0]);
            chapters.RemoveAll(present.Contains);
            if (chapters.Any(c => c.Number == fold.Floor && SourceLanguages.Same(c.Language, fold.Language))) continue;

            var whole = present[0] with
            {
                Number = fold.Floor,
                NumberRaw = fold.Floor.ToString(CultureInfo.InvariantCulture),
                Title = null,
                ReleaseDate = present.Select(p => p.ReleaseDate).Min(),
                Locked = present.Any(p => p.Locked),
                PageCount = present.All(p => p.PageCount is > 0) ? present.Sum(p => p.PageCount) : null,
            };
            chapters.Insert(Math.Min(index, chapters.Count), whole);
            parts[whole.SourceChapterId] = fold.PartsJson;
        }

        return new FoldedListing(chapters, parts, broken);
    }
}
