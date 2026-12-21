using Maki.Core.Entities;

namespace Maki.Api.Services;

/// <summary>
/// The order some chapters of one series try their sources in. It is the series' own order, except that a
/// chapter's web release (<see cref="Maki.Core.Sources.IWebReleaseSource"/>) may go first, and a paused or
/// cooling-down source always goes last.
/// </summary>
/// <param name="first">Per chapter id, the mapping that goes ahead of the series' order.</param>
public sealed class ChapterSourceOrder(
    IReadOnlyList<SourceMapping> series, IReadOnlyDictionary<int, int> first, IReadOnlySet<string>? held)
{
    public IReadOnlyList<SourceMapping> For(int chapterId)
    {
        int? lead = first.TryGetValue(chapterId, out var mappingId) ? mappingId : null;
        return
        [
            .. series
                .OrderBy(m => held?.Contains(m.SourceName) == true ? 1 : 0)
                .ThenBy(m => m.Id == lead ? 0 : 1)
        ];
    }
}
