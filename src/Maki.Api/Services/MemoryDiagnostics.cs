using System.Globalization;
using System.Runtime;
using Maki.Core.Images;
using Maki.Core.Io;
using Maki.Data;
using Maki.Metadata.Catalogue;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.Embedding;
using Maki.Metadata.ReaderCohorts;
using Maki.Metadata.RecoGraph;
using Maki.Sources.Common;

namespace Maki.Api.Services;

/// <summary>
/// Where the process's memory actually is, broken down far enough to tell apart the three things a
/// single "Maki is using 900 MB" number cannot.
///
/// <para>
/// First, managed heap against everything else. The recommendation artifacts live on the managed
/// heap and are the part we can shrink in code; the ONNX embedder's weights, SQLite and the runtime
/// itself are native and never appear in <c>GC.GetTotalMemory</c>.
/// </para>
///
/// <para>
/// Second, live bytes against garbage the collector has not got to yet. Workstation GC on a mostly
/// idle process sits on a lot of collectable heap, so a reading taken without a collection says
/// very little. <c>collect</c> forces one, and the pair of readings is the answer.
/// </para>
///
/// <para>
/// Third, and the one that most often makes a container look twice its size: anonymous memory
/// against page cache. Container memory as most dashboards report it is the cgroup's
/// <c>memory.current</c>, which counts every file page the kernel cached on the app's behalf, so
/// every archive a scan read and every cover written lands in the number an operator is watching.
/// Those pages are reclaimable and are not the app holding anything, but they are indistinguishable
/// from a leak if one number is all you have. <c>RssAnon</c> against <c>file</c> separates them.
/// </para>
/// </summary>
public sealed class MemoryDiagnostics(
    CatalogueIndexCache catalogue,
    CoReadCache coRead,
    EaseCache ease,
    RecoGraphCache recoGraph,
    ReaderCohortCache cohorts,
    VectorIndexCache vectors,
    TextEmbedder embedder,
    IEnumerable<IIdleBrowser> browsers,
    Upscaling.OnnxPageUpscaler? upscaler = null)
{
    public object Snapshot(bool collect)
    {
        long? beforeCollect = null;
        NativeHeapInfo? beforeTrim = null;
        if (collect)
        {
            beforeCollect = GC.GetTotalMemory(false);
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            // Finalizers free native buffers too, so the trim comes after them.
            beforeTrim = NativeHeap.Read();
            NativeHeap.Trim();
        }

        var info = GC.GetGCMemoryInfo();
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        process.Refresh();

        return new
        {
            managed = new
            {
                totalBytes = GC.GetTotalMemory(false),
                beforeCollectBytes = beforeCollect,
                heapSizeBytes = info.HeapSizeBytes,
                committedBytes = info.TotalCommittedBytes,
                fragmentedBytes = info.FragmentedBytes,
                generations = Generations(info),
                serverGc = GCSettings.IsServerGC,
                latencyMode = GCSettings.LatencyMode.ToString(),
                gen2Collections = GC.CollectionCount(2),
                // The GC's settings as it resolved them. The gen0 budget follows the host's L3
                // cache unless capped, so two hosts on the same build can hold very different
                // amounts of empty allocation space.
                settings = GcSettings()
            },
            processorCount = Environment.ProcessorCount,
            process = new
            {
                workingSetBytes = process.WorkingSet64,
                privateBytes = process.PrivateMemorySize64,
                // The managed heap is a subset of the working set. What is left is the runtime, the
                // ONNX session's native arena, SQLite, and file pages mapped into the process.
                nativeApproxBytes = Math.Max(0, process.WorkingSet64 - info.TotalCommittedBytes)
            },
            linux = ReadLinux(),
            // The active native allocator's view of the heap (jemalloc or glibc). Under glibc,
            // freeBytes is freed-but-mapped arena space; under jemalloc, trimmableBytes is exact
            // unpurged dirty/muzzy bytes while freeBytes includes metadata and size-class rounding.
            // beforeTrim is only filled by a collect.
            nativeHeap = new
            {
                allocator = NativeHeap.Allocator,
                current = NativeHeap.Read(),
                beforeTrim,
                trims = NativeHeap.Trims,
                vipsTrackedBytes = ImageCodecMemory.TrackedBytes
            },
            // EF Core's model and compiled queries (EfQueryCache). Entries are 10 each, the model 250.
            efQueryCache = new
            {
                entries = EfQueryCache.Shared.Count,
                modelEntries = EfQueryCache.Shared.Keys.Count(k => k is Microsoft.EntityFrameworkCore.Infrastructure.ModelCacheKey),
                windowMinutes = EfQueryCache.Shared.SlidingWindow?.TotalMinutes,
                pendingEvictions = EfQueryCache.Shared.PendingEvictions
            },
            artifacts = new object[]
            {
                Artifact("catalogue-indexes", catalogue.IsLoaded, catalogue.IdleFor),
                Artifact("co-read-graph", coRead.IsLoaded, coRead.IdleFor),
                Artifact("ease-table", ease.IsLoaded, ease.IdleFor),
                Artifact("reco-graph", recoGraph.IsLoaded, recoGraph.IdleFor),
                Artifact("reader-cohorts", cohorts.IsLoaded, cohorts.IdleFor),
                Artifact("search-vectors", vectors.IsLoaded, vectors.IdleFor),
                Artifact("text-embedder", embedder.IsReady, idle: null)
            },
            // Native, and the largest single thing on the list when one is up: the headless
            // shell's process tree. Nothing here can see its size from inside the process, so this
            // reports only whether they are running.
            browsers = browsers
                .Select(b => new { name = b.BrowserName, running = b.IsRunning })
                .ToArray(),
            // Each loaded upscale model's engine, device and compile, and the GPU worker's own memory: it is a
            // separate process, so none of the figures above include it.
            upscaler = upscaler?.Diagnostics()
        };
    }

    internal static object GcSettings()
    {
        var variables = GC.GetConfigurationVariables();
        long? Number(string key) => variables.TryGetValue(key, out var value) && value is not null
            ? Convert.ToInt64(value, CultureInfo.InvariantCulture)
            : null;

        return new
        {
            gen0MaxBudgetBytes = Number("GCGen0MaxBudget"),
            conserveMemory = Number("GCConserveMem"),
            heapHardLimitBytes = Number("GCHeapHardLimit"),
            regionSizeBytes = Number("GCRegionSize"),
            heapCount = Number("GCHeapCount")
        };
    }

    private static object Artifact(string name, bool loaded, TimeSpan? idle) =>
        new { name, loaded, idleSeconds = loaded && idle is { } i ? (long?)i.TotalSeconds : null };

    private static object[] Generations(GCMemoryInfo info)
    {
        // gen0, gen1, gen2, LOH, POH, in that order, and the runtime may report fewer.
        string[] names = ["gen0", "gen1", "gen2", "loh", "poh"];
        var generations = info.GenerationInfo;
        var result = new object[Math.Min(names.Length, generations.Length)];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = new { name = names[i], sizeBytes = generations[i].SizeAfterBytes };
        }

        return result;
    }

    /// <summary>
    /// The kernel's own accounting, which is the only place the page-cache question can be
    /// answered. Null off Linux, and null per field where this kernel does not publish it: cgroup
    /// v1 and v2 spell all of this differently and a NAS may be running either.
    /// </summary>
    private static object? ReadLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        var status = ReadKeyedFile("/proc/self/status", ':');
        var v2 = CgroupDirectory("/sys/fs/cgroup", "0::");
        var v1 = CgroupDirectory("/sys/fs/cgroup/memory", ":memory:");
        var v2Stat = ReadKeyedFile($"{v2}/memory.stat", ' ');
        var stat = v2Stat.Count > 0 ? v2Stat : ReadKeyedFile($"{v1}/memory.stat", ' ');

        return new
        {
            // /proc/self/status reports kB; everything else here is bytes already.
            rssAnonBytes = Scale(status.GetValueOrDefault("RssAnon"), 1024),
            rssFileBytes = Scale(status.GetValueOrDefault("RssFile"), 1024),
            rssShmemBytes = Scale(status.GetValueOrDefault("RssShmem"), 1024),
            vmRssBytes = Scale(status.GetValueOrDefault("VmRSS"), 1024),
            cgroupCurrentBytes = ReadLong($"{v2}/memory.current")
                ?? ReadLong($"{v1}/memory.usage_in_bytes"),
            cgroupLimitBytes = ReadLong($"{v2}/memory.max")
                ?? ReadLong($"{v1}/memory.limit_in_bytes"),
            cgroupAnonBytes = Parse(stat.GetValueOrDefault("anon") ?? stat.GetValueOrDefault("rss")),
            cgroupFileBytes = Parse(stat.GetValueOrDefault("file") ?? stat.GetValueOrDefault("cache")),
            cgroupSlabBytes = Parse(stat.GetValueOrDefault("slab"))
        };
    }

    /// <summary>
    /// The cgroup directory this process lives in. In a container with its own cgroup namespace
    /// that is the mount root, but a systemd or bare-metal install sits under a slice and the root
    /// files are the whole machine's. <paramref name="marker"/> picks the v2 (<c>0::</c>) or v1
    /// (<c>:memory:</c>) line of <c>/proc/self/cgroup</c>.
    /// </summary>
    private static string CgroupDirectory(string root, string marker)
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/self/cgroup"))
            {
                var at = line.IndexOf(marker, StringComparison.Ordinal);
                if (at < 0 || (marker == "0::" && at != 0))
                {
                    continue;
                }

                var relative = line[(at + marker.Length)..].Trim().TrimEnd('/');
                var directory = root + relative;
                return Directory.Exists(directory) ? directory : root;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No /proc/self/cgroup: fall back to the mount root below.
        }

        return root;
    }

    private static Dictionary<string, string> ReadKeyedFile(string path, char separator)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                var at = line.IndexOf(separator);
                if (at > 0)
                {
                    values[line[..at].Trim()] = line[(at + 1)..].Trim();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A kernel that does not publish this file. The caller renders those fields null.
        }

        return values;
    }

    private static long? ReadLong(string path)
    {
        try
        {
            return Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static long? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        // "12345 kB" from /proc, "max" from an unlimited cgroup.
        var token = value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        return long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static long? Scale(string? value, long factor) => Parse(value) * factor;
}
