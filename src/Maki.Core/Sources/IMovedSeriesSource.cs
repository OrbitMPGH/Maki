namespace Maki.Core.Sources;

/// <summary>
/// Optional source capability: the site can give a series a new id, and the old one then answers 404
/// with no redirect (MangaFire's move to its v2 API). When a listing fails with 404, the sync asks the
/// source where the series went and, on an answer, rewrites the mapping and lists again.
/// <para>
/// Return null unless the series is certain: a wrong answer moves the mapping onto another work.
/// <paramref name="knownIds"/> are the series' tracker ids (<see cref="ExternalIdService"/> keys), for
/// rejecting a candidate whose ids disagree.
/// </para>
/// </summary>
public interface IMovedSeriesSource
{
    Task<SourceSeriesResult?> FindMovedSeriesAsync(
        string sourceSeriesId, IReadOnlyDictionary<string, string>? knownIds, CancellationToken ct = default);
}
