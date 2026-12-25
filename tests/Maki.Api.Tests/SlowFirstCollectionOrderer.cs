using Xunit.Abstractions;

[assembly: TestCollectionOrderer("Maki.Api.Tests.SlowFirstCollectionOrderer", "Maki.Api.Tests")]

namespace Maki.Api.Tests;

/// <summary>
/// Starts the longest-running classes in descending weight order, interleaved with fast DB classes
/// so native thread pools do not collide at t=0 and no slow class starts late in the tail.
/// </summary>
public sealed class SlowFirstCollectionOrderer : ITestCollectionOrderer
{
    // Slowest first, by each class's time when it runs alone.
    private static readonly string[] HeavyMarkers =
    [
        "PageTextReaderLifecycle",
        "PageTextReaderTests",
        "TileConformanceBundled",
        "TileConformanceGpu",
        "UpscaleProbeChild",
        "TileConformanceOpenVino",
        "OpenVinoConformance",
        "GpuRuntime",
        "UpscaleWorker",
        "UpgradeScanService",
        "GpuWorker",
        "OpenVinoTests",
        "DirectRelease",
        "HealthFindingWorkflow",
        "UpscaleCheck",
        "AnimeSignalSync",
        "OnnxPageUpscaler",
        "TileConformance",
        "ReaderCreditsScan",
        "PageConversionTests",
        "UpscaleCalibration",
        "ReaderCreditsBank",
        "ReaderArchiveCache",
        "TorrentUpgradeService",
        "PageTextReaderDecode",
        "WebReleaseOrder",
        "PageConversion",
        "ReaderService",
        "ReaderCreditsEndpoint",
        "UpgradesController",
        "WatermarkPages",
        "ChapterDownloadProcessor",
        "SourceProxyTester",
        "ArchiveGuard",
        "LibraryImportUndo",
        "UpscaleEngines",
        "ChapterFileMeasure",
        "ChapterPartJoin",
        "BehavioralTaste",
        "UpgradeScanJob",
        "DeferredCollect",
        "Backup",
        "RecycleBin",
        "AnimeResume",
        "ChapterSync",
    ];

    public IEnumerable<ITestCollection> OrderTestCollections(IEnumerable<ITestCollection> testCollections)
    {
        var all = testCollections.ToList();
        var heavy = new List<(int Rank, ITestCollection Collection)>();
        var normal = new List<ITestCollection>();

        foreach (var c in all)
        {
            if (HeavyRank(c.DisplayName) is var rank && rank >= 0)
            {
                heavy.Add((rank, c));
            }
            else
            {
                normal.Add(c);
            }
        }

        heavy.Sort((a, b) =>
        {
            var cmp = a.Rank.CompareTo(b.Rank);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Collection.DisplayName, b.Collection.DisplayName);
        });
        normal.Sort((a, b) => string.CompareOrdinal(a.DisplayName, b.DisplayName));

        // Launch the slowest heavy classes immediately (interleaved 1:1 with fast DB classes so the
        // first 32 worker slots hold the entire critical-path set without starving DB throughput).
        var hi = 0;
        var ni = 0;
        while (hi < heavy.Count || ni < normal.Count)
        {
            if (hi < heavy.Count)
            {
                yield return heavy[hi++].Collection;
            }

            if (ni < normal.Count)
            {
                yield return normal[ni++];
            }
        }
    }

    private static int HeavyRank(string name)
    {
        for (var i = 0; i < HeavyMarkers.Length; i++)
        {
            if (name.Contains(HeavyMarkers[i], StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}
