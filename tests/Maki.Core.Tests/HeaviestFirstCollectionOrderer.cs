using Xunit.Abstractions;

[assembly: TestCollectionOrderer("Maki.Core.Tests.HeaviestFirstCollectionOrderer", "Maki.Core.Tests")]

namespace Maki.Core.Tests;

/// <summary>Starts the heaviest image/encoding test collections first to avoid tail stragglers.</summary>
public sealed class HeaviestFirstCollectionOrderer : ITestCollectionOrderer
{
    private static readonly string[] HeavyPrefixes =
    [
        "TallPageSplitter",
        "ArchivePageConverter",
        "Watermark",
        "AvifGrid",
        "CreditRowCompare",
        "ChapterStripMatch",
        "UpscaleDetectorParity",
        "ZeroLohImagePipeline",
        "JpegXl",
        "SplitLoad",
        "ImageCodec",
        "SourceProxy",
        "PageConversion",
        "ArchiveHealth",
    ];

    public IEnumerable<ITestCollection> OrderTestCollections(IEnumerable<ITestCollection> testCollections) =>
        testCollections.OrderBy(Priority).ThenBy(c => c.DisplayName, StringComparer.Ordinal);

    private static int Priority(ITestCollection collection)
    {
        var name = collection.DisplayName;
        for (var i = 0; i < HeavyPrefixes.Length; i++)
        {
            if (name.Contains(HeavyPrefixes[i], StringComparison.Ordinal))
            {
                return i;
            }
        }

        return HeavyPrefixes.Length;
    }
}
