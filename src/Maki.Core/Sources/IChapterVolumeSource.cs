namespace Maki.Core.Sources;

// Optional capability: maps chapter numbers to volume numbers (including delisted titles) for volume CBZ linking.
public interface IChapterVolumeSource
{
    Task<IReadOnlyDictionary<decimal, int>> GetChapterVolumesAsync(string sourceSeriesId, CancellationToken ct = default);

    Task<IReadOnlyDictionary<decimal, int>> GetChapterVolumesAsync(
        string sourceSeriesId, IReadOnlyCollection<decimal> needed, CancellationToken ct = default) =>
        GetChapterVolumesAsync(sourceSeriesId, ct);
}
