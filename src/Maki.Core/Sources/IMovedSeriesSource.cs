namespace Maki.Core.Sources;

public interface IMovedSeriesSource {
    Task<SourceSeriesResult?> FindMovedSeriesAsync(string sourceSeriesId, IReadOnlyDictionary<string, string>? knownIds, CancellationToken ct = default);
}
