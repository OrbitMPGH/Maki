namespace Maki.Core.Sources;

// Optional capability: resolves a new series id after a 404. Must return null unless certain.
public interface IMovedSeriesSource
{
    Task<SourceSeriesResult?> FindMovedSeriesAsync(
        string sourceSeriesId, IReadOnlyDictionary<string, string>? knownIds, CancellationToken ct = default);
}
