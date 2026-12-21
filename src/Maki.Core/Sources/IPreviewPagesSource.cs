namespace Maki.Core.Sources;

/// <summary>
/// Optional source capability: a chapter's pages fetched one at a time, for a source whose
/// <see cref="ISource.GetPagesAsync"/> downloads the whole chapter before it returns. The list is the
/// same length and order; only the pages that are read cost anything.
/// </summary>
public interface IPreviewPagesSource
{
    Task<ChapterPages> GetPreviewPagesAsync(SourceChapter chapter, CancellationToken ct = default);
}

public static class PreviewPages
{
    /// <summary>The pages to sample a few of: the preview list where the source has one.</summary>
    public static Task<ChapterPages> GetSamplePagesAsync(this ISource source, SourceChapter chapter, CancellationToken ct = default) =>
        source is IPreviewPagesSource preview ? preview.GetPreviewPagesAsync(chapter, ct) : source.GetPagesAsync(chapter, ct);
}
