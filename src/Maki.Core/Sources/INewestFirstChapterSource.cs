namespace Maki.Core.Sources;

// Optional capability: newest-first paged listing that can stop once all entries on a page are already known.
public interface INewestFirstChapterSource
{
    Task<ChapterListing> ListNewChaptersAsync(
        string sourceSeriesId, string? languageFilter, KnownChapters known, CancellationToken ct = default);
}

public sealed record ChapterListing(
    IReadOnlyList<SourceChapter> Chapters, bool Complete, IReadOnlyList<SourceChapter>? Withheld = null,
    IReadOnlyList<SourceChapter>? Uploads = null);

// Unnumbered chapters match by id only so distinct specials don't collide on null number.
public sealed class KnownChapters(
    IEnumerable<string> ids, IEnumerable<(decimal? Number, int? Volume, string Language)> keys)
{
    private readonly HashSet<string> _ids = new(ids, StringComparer.Ordinal);
    private readonly HashSet<(decimal? Number, int? Volume, string Language)> _keys =
        keys.Where(k => k.Number is not null)
            .Select(k => (k.Number, k.Volume, SourceLanguages.Canonical(k.Language))).ToHashSet();

    public int Count => _ids.Count;

    public bool Knows(SourceChapter chapter) =>
        _ids.Contains(chapter.SourceChapterId) ||
        (chapter.Number is not null &&
         _keys.Contains((chapter.Number, chapter.Volume, SourceLanguages.Canonical(chapter.Language))));

    public bool CoversPage(IReadOnlyCollection<SourceChapter> page) => page.Count > 0 && page.All(Knows);
}
