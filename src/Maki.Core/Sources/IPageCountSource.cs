namespace Maki.Core.Sources;

// Optional capability: counts chapter pages without running GetPagesAsync's heavier path (e.g. browser fetch).
public interface IPageCountSource
{
    Task<int> CountPagesAsync(SourceChapter chapter, CancellationToken ct = default);
}
