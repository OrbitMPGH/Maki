namespace Maki.Core.Sources;

public interface IPageCountSource {
    Task<int> CountPagesAsync(SourceChapter chapter, CancellationToken ct = default);
}
