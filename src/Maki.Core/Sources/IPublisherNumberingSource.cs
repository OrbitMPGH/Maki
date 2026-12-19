namespace Maki.Core.Sources;

// Optional capability: publisher chapter numbers captured during the last ListChaptersAsync call.
public interface IPublisherNumberingSource
{
    IReadOnlyList<decimal>? PublisherNumbers(string sourceSeriesId);

    // False when evicted from cache so stored numbers are not overwritten.
    bool TryGetPublisherNumbers(string sourceSeriesId, out IReadOnlyList<decimal>? numbers)
    {
        numbers = PublisherNumbers(sourceSeriesId);
        return true;
    }
}
