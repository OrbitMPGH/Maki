namespace Maki.Core.Sources;

/// <summary>
/// A source whose site posts notices (a contest, a hiatus announcement) in between the chapters.
/// <see cref="ISource.ListChaptersAsync"/> leaves them out; the sync also asks which ones, so a notice
/// stored before is not taken for a chapter the site removed.
/// </summary>
public interface INoticeSource : ISource
{
    /// <summary>The whole list, with <see cref="ChapterListing.Notices"/> filled in.</summary>
    Task<ChapterListing> ListWithNoticesAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default);
}
