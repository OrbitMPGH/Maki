using Xunit.Abstractions;

[assembly: TestCollectionOrderer("Maki.Api.Tests.SlowFirstCollectionOrderer", "Maki.Api.Tests")]

namespace Maki.Api.Tests;

/// <summary>
/// Starts <see cref="OneRunPerProcessCollection"/> first so its serial chain finishes early, then
/// schedules the longest-running classes in descending weight order interleaved with fast DB classes
/// so native thread pools do not collide at t=0 and no slow class starts late in the tail.
/// </summary>
public sealed class SlowFirstCollectionOrderer : ITestCollectionOrderer
{
    // Ordered roughly slowest-first so the longest collections always launch in the opening wave.
    private static readonly string[] HeavyMarkers =
    [
        "OnnxPageUpscaler",
        "TileConformanceBundled",
        "UpscaleProbe",
        "PageConversionSwap",
        "PageConversionTests",
        "PageConversionHistory",
        "ReaderCreditsBank",
        "ReaderCreditsScan",
        "WatermarkPagesScan",
        "TileConformanceGpu",
        "TileConformanceSquare",
        "TileConformanceTests",
        "PageConversionPlan",
        "PageConversionSplit",
        "PageConversionPreview",
        "PageTextReader",
        "UpscaleWorker",
        "UpscaleCheck",
        "GpuWorker",
        "GpuRuntime",
        "WatermarkPages",
        "UpgradeScan",
        "UpgradeVolume",
        "Backup",
        "RecycleBin",
        "AnimeResume",
        "ArchiveGuard",
        "ChapterSync",
        "ReaderService",
        "UpscaleCalibration",
        "UpscaleEngines",
        "ChapterDownloadProcessorUpgrade",
    ];

    public IEnumerable<ITestCollection> OrderTestCollections(IEnumerable<ITestCollection> testCollections)
    {
        var all = testCollections.ToList();
        var oneRun = new List<ITestCollection>();
        var heavy = new List<(int Rank, ITestCollection Collection)>();
        var normal = new List<ITestCollection>();

        foreach (var c in all)
        {
            if (c.DisplayName.Contains(OneRunPerProcessCollection.Name, StringComparison.OrdinalIgnoreCase))
            {
                oneRun.Add(c);
            }
            else if (HeavyRank(c.DisplayName) is var rank && rank >= 0)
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

        foreach (var c in oneRun)
        {
            yield return c;
        }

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
