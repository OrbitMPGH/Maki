namespace Maki.Core.Sources;

public interface IPublisherNumberingSource {
    IReadOnlyList<decimal>? PublisherNumbers(string sourceSeriesId);

    bool TryGetPublisherNumbers(string sourceSeriesId, out IReadOnlyList<decimal>? numbers) {
        numbers = PublisherNumbers(sourceSeriesId);
        return true;
    }
}
