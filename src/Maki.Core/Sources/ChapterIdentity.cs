namespace Maki.Core.Sources;

public static class ChapterIdentity
{
    public static bool Matches(Chapter chapter, SourceChapter sourceChapter)
    {
        sourceChapter = Labelled(sourceChapter);
        if (sourceChapter.Number is not null)
            return chapter.Number == sourceChapter.Number &&
                   SourceLanguages.Same(chapter.Language, sourceChapter.Language) &&
                   (chapter.Volume is null || sourceChapter.Volume is null || chapter.Volume == sourceChapter.Volume);

        return chapter.IsOneShot &&
               SourceLanguages.Same(chapter.Language, sourceChapter.Language) &&
               string.Equals(chapter.Title, sourceChapter.Title, StringComparison.OrdinalIgnoreCase);
    }

    // Unnumbered chapters use Title as identity; fall back to NumberRaw ("Special", "Extra") so they don't collapse.
    public static SourceChapter Labelled(SourceChapter chapter) =>
        chapter is { Number: null, Title: null } && !string.IsNullOrWhiteSpace(chapter.NumberRaw)
            ? chapter with { Title = chapter.NumberRaw.Trim() }
            : chapter;
}
