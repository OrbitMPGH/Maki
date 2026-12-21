using Maki.Core.Entities;

namespace Maki.Api.Services;

/// <summary>
/// The order some chapters of one series try their sources in. It is the series' own order, except that a
/// chapter's web release (<see cref="Maki.Core.Sources.IWebReleaseSource"/>) moves ahead of the first source
/// that doesn't measure better, and a paused or cooling-down source always goes last. The other sources
/// never trade places.
/// </summary>
/// <param name="web">Per chapter id, the mapping with its web release and the mappings that beat it.</param>
public sealed class ChapterSourceOrder(
    IReadOnlyList<SourceMapping> series, IReadOnlyDictionary<int, ChapterSourceOrder.WebRelease> web, IReadOnlySet<string>? held)
{
    public sealed record WebRelease(int MappingId, IReadOnlySet<int> BeatenBy);

    public IReadOnlyList<SourceMapping> For(int chapterId)
    {
        var order = series.OrderBy(m => Held(m) ? 1 : 0).ToList();
        if (web.GetValueOrDefault(chapterId) is not { } release)
        {
            return order;
        }

        var from = order.FindIndex(m => m.Id == release.MappingId);
        var mapping = order[from];
        var to = order.FindIndex(m => Held(m) == Held(mapping) && !release.BeatenBy.Contains(m.Id));
        order.RemoveAt(from);
        order.Insert(to, mapping);
        return order;
    }

    private bool Held(SourceMapping mapping) => held?.Contains(mapping.SourceName) == true;
}
