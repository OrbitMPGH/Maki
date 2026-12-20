using System.Runtime;

namespace Maki.Api.Services;

public sealed class MemoryDiagnostics(
    CatalogueIndexCache catalogue, CoReadCache coRead, EaseCache ease, RecoGraphCache recoGraph, ReaderCohortCache cohorts,
    VectorIndexCache vectors, TextEmbedder embedder, IEnumerable<IIdleBrowser> browsers,
    Upscaling.OnnxPageUpscaler? upscaler = null) {
    public object Snapshot(bool collect) {
        long? beforeCollect = null;
        NativeHeapInfo? beforeTrim = null;
        if (collect) {
            beforeCollect = GC.GetTotalMemory(false);
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

            beforeTrim = NativeHeap.Read();
            NativeHeap.Trim();
        }
        var info = GC.GetGCMemoryInfo();
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        process.Refresh();
        return new {
            managed = new {
                totalBytes = GC.GetTotalMemory(false),
                beforeCollectBytes = beforeCollect,
                heapSizeBytes = info.HeapSizeBytes,
                committedBytes = info.TotalCommittedBytes,
                fragmentedBytes = info.FragmentedBytes,
                generations = Generations(info),
                serverGc = GCSettings.IsServerGC,
                latencyMode = GCSettings.LatencyMode.ToString(),
                gen2Collections = GC.CollectionCount(2),

                settings = GcSettings()
            },
            processorCount = Environment.ProcessorCount,
            process = new {
                workingSetBytes = process.WorkingSet64,
                privateBytes = process.PrivateMemorySize64,

                nativeApproxBytes = Max(0, process.WorkingSet64 - info.TotalCommittedBytes)
            },
            linux = ReadLinux(),

            nativeHeap = new {
            allocator = NativeHeap.Allocator, current = NativeHeap.Read(), beforeTrim, trims = NativeHeap.Trims,
            vipsTrackedBytes = ImageCodecMemory.TrackedBytes},

            efQueryCache = new {
            entries = EfQueryCache.Shared.Count,
            modelEntries = EfQueryCache.Shared.Keys.Count(k => k is Microsoft.EntityFrameworkCore.Infrastructure.ModelCacheKey),
            windowMinutes = EfQueryCache.Shared.SlidingWindow?.TotalMinutes,
            pendingEvictions = EfQueryCache.Shared.PendingEvictions},
            artifacts = new object[] {
            Artifact("catalogue-indexes", catalogue.IsLoaded, catalogue.IdleFor),
            Artifact("co-read-graph", coRead.IsLoaded, coRead.IdleFor), Artifact("ease-table", ease.IsLoaded, ease.IdleFor),
            Artifact("reco-graph", recoGraph.IsLoaded, recoGraph.IdleFor),
            Artifact("reader-cohorts", cohorts.IsLoaded, cohorts.IdleFor),
            Artifact("search-vectors", vectors.IsLoaded, vectors.IdleFor), Artifact("text-embedder", embedder.IsReady, idle: null)},

            browsers = browsers.Select(b => new { name = b.BrowserName, running = b.IsRunning }).ToArray(),

            upscaler = upscaler?.Diagnostics()
        };
    }

    internal static object GcSettings() {
        var variables = GC.GetConfigurationVariables();
        long? Number(string key) => variables.TryGetValue(key, out var value) && value is not null
            ? Convert.ToInt64(value, Inv)
            : null;
        return new {
            gen0MaxBudgetBytes = Number("GCGen0MaxBudget"), conserveMemory = Number("GCConserveMem"),
            heapHardLimitBytes = Number("GCHeapHardLimit"), regionSizeBytes = Number("GCRegionSize"),
            heapCount = Number("GCHeapCount")};
    }

    static object Artifact(string name, bool loaded, TimeSpan? idle) =>
        new { name, loaded, idleSeconds = loaded && idle is { } i ? (long?)i.TotalSeconds : null };
    static object[] Generations(GCMemoryInfo info) {

        string[] names = ["gen0", "gen1", "gen2", "loh", "poh"];
        var generations = info.GenerationInfo;
        var result = new object[Min(names.Length, generations.Length)];
        for (var i = 0; i < result.Length; i++)
            result[i] = new { name = names[i], sizeBytes = generations[i].SizeAfterBytes };
        return result;
    }

    static object? ReadLinux() {
        if (!OperatingSystem.IsLinux()) return null;
        var status = ReadKeyedFile("/proc/self/status", ':');
        var v2 = CgroupDirectory("/sys/fs/cgroup", "0::");
        var v1 = CgroupDirectory("/sys/fs/cgroup/memory", ":memory:");
        var v2Stat = ReadKeyedFile($"{v2}/memory.stat", ' ');
        var stat = v2Stat.Count > 0 ? v2Stat : ReadKeyedFile($"{v1}/memory.stat", ' ');
        return new {

            rssAnonBytes = Scale(status.GetValueOrDefault("RssAnon"), 1024),
            rssFileBytes = Scale(status.GetValueOrDefault("RssFile"), 1024),
            rssShmemBytes = Scale(status.GetValueOrDefault("RssShmem"), 1024),
            vmRssBytes = Scale(status.GetValueOrDefault("VmRSS"), 1024),
            cgroupCurrentBytes = ReadLong($"{v2}/memory.current") ?? ReadLong($"{v1}/memory.usage_in_bytes"),
            cgroupLimitBytes = ReadLong($"{v2}/memory.max") ?? ReadLong($"{v1}/memory.limit_in_bytes"),
            cgroupAnonBytes = Parse(stat.GetValueOrDefault("anon") ?? stat.GetValueOrDefault("rss")),
            cgroupFileBytes = Parse(stat.GetValueOrDefault("file") ?? stat.GetValueOrDefault("cache")),
            cgroupSlabBytes = Parse(stat.GetValueOrDefault("slab"))
        };
    }

    static string CgroupDirectory(string root, string marker) {
        try {
            foreach (var line in File.ReadLines("/proc/self/cgroup")) {
                var at = line.IndexOf(marker, Ordinal);
                if (at < 0 || (marker == "0::" && at != 0)) continue;
                var relative = line[(at + marker.Length)..].Trim().TrimEnd('/');
                var directory = root + relative;
                return Directory.Exists(directory) ? directory : root;
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {

        }
        return root;
    }

    static Dictionary<string, string> ReadKeyedFile(string path, char separator) {
        var values = new Dictionary<string, string>(Ord);
        try {
            foreach (var line in File.ReadLines(path)) {
                var at = line.IndexOf(separator);
                if (at > 0) values[line[..at].Trim()] = line[(at + 1)..].Trim();
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {

        }
        return values;
    }

    static long? ReadLong(string path) {
        try { return Parse(File.ReadAllText(path)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    static long? Parse(string? value) {
        if (Blank(value)) return null;

        var token = value.Trim().Split(' ', RemoveEmptyEntries)[0];
        return long.TryParse(token, Integer, Inv, out var parsed) ? parsed : null;
    }

    static long? Scale(string? value, long factor) => Parse(value) * factor;
}
