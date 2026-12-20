namespace Maki.Core.Sources;

public interface IChapterVolumeSource {
    Task<IReadOnlyDictionary<decimal, int>> GetChapterVolumesAsync(string sourceSeriesId, CancellationToken ct = default);
    Task<IReadOnlyDictionary<decimal, int>> GetChapterVolumesAsync(string sourceSeriesId, IReadOnlyCollection<decimal> needed, CancellationToken ct = default) =>
        GetChapterVolumesAsync(sourceSeriesId, ct);
}
