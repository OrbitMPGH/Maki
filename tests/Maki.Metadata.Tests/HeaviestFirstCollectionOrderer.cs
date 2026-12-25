using Xunit.Abstractions;

[assembly: TestCollectionOrderer("Maki.Metadata.Tests.HeaviestFirstCollectionOrderer", "Maki.Metadata.Tests")]

namespace Maki.Metadata.Tests;

/// <summary>Starts the longest classes first, so none of them is left running alone at the end.</summary>
public sealed class HeaviestFirstCollectionOrderer : ITestCollectionOrderer
{
    private static readonly string[] HeavyMarkers = ["EaseFactorTests", "EaseInstallerTests", "RankerModelTests"];

    public IEnumerable<ITestCollection> OrderTestCollections(IEnumerable<ITestCollection> testCollections) =>
        testCollections.OrderBy(Priority).ThenBy(c => c.DisplayName, StringComparer.Ordinal);

    private static int Priority(ITestCollection collection)
    {
        var rank = Array.FindIndex(HeavyMarkers, m => collection.DisplayName.Contains(m, StringComparison.Ordinal));
        return rank < 0 ? HeavyMarkers.Length : rank;
    }
}
