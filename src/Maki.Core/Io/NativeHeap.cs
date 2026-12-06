using System.Runtime.InteropServices;

namespace Maki.Core.Io;

/// <summary>
/// Hands the active Linux native allocator's free heap pages back to the kernel after something
/// large has been released, and reads allocator accounting for <c>GET api/v1/system/memory</c>.
///
/// <para>
/// Supports jemalloc (<c>mallctl</c>) and glibc (<c>malloc_trim</c>/<c>mallinfo2</c>), verifying
/// via <c>dladdr</c> that the library exporting those symbols is the one serving <c>malloc</c>.
/// Off Linux, on musl, or under an unrecognized custom allocator, <see cref="Trim"/> is a no-op
/// and <see cref="Read"/> returns null.
/// </para>
/// </summary>
public static unsafe class NativeHeap
{
    // jemalloc's MALLCTL_ARENAS_ALL constant (all arenas, including oversize).
    private static ReadOnlySpan<byte> JemallocPurgeAll => "arena.4096.purge\0"u8;
    private static ReadOnlySpan<byte> JemallocFlushTcache => "thread.tcache.flush\0"u8;

    [DllImport("libc", EntryPoint = "malloc_trim")]
    private static extern int MallocTrim(nuint pad);

    [DllImport("libc", EntryPoint = "mallinfo2")]
    private static extern MallInfo2 MallInfo();

    [DllImport("libc", EntryPoint = "dladdr")]
    private static extern int DlAddr(nint addr, out DlInfo info);

    private static readonly Lazy<DetectedAllocator> Detected = new(DetectAllocator);
    private static readonly Lock JemallocStatsLock = new();
    private static readonly Lock TrimHooksLock = new();
    private static readonly List<Action> TrimHooks = [];

    private static int _trims;

    /// <summary>Registers a cleanup callback run whenever <see cref="Trim"/> executes (such as dropping pooled native thread runners).</summary>
    internal static void RegisterTrimHook(Action hook)
    {
        lock (TrimHooksLock)
        {
            TrimHooks.Add(hook);
        }
    }

    private static void RunTrimHooks()
    {
        Action[]? hooks;
        lock (TrimHooksLock)
        {
            hooks = TrimHooks.Count == 0 ? null : [.. TrimHooks];
        }

        if (hooks is null)
        {
            return;
        }

        foreach (var hook in hooks)
        {
            try
            {
                hook();
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>How many trims have run since the process started.</summary>
    public static int Trims => Volatile.Read(ref _trims);

    /// <summary>The entries of an <c>LD_PRELOAD</c> value, which ld.so separates by colons, spaces or tabs.</summary>
    public static string[] PreloadEntries(string? ldPreload) =>
        string.IsNullOrWhiteSpace(ldPreload)
            ? []
            : ldPreload.Split([':', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Whether a preload entry is jemalloc: <c>libjemalloc.so</c> or a versioned <c>libjemalloc.so.N</c>, in any folder.</summary>
    public static bool IsJemallocLibrary(string path)
    {
        var fileName = Path.GetFileName(path);
        return fileName.Equals("libjemalloc.so", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("libjemalloc.so.", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether <paramref name="ldPreload"/> asks for jemalloc.</summary>
    public static bool PreloadsJemalloc(string? ldPreload) => PreloadEntries(ldPreload).Any(IsJemallocLibrary);

    /// <summary>
    /// The active Linux native allocator (<c>"jemalloc"</c>, <c>"glibc"</c>, or <c>"unknown"</c>),
    /// or null off Linux.
    /// </summary>
    public static string? Allocator => OperatingSystem.IsLinux() ? Detected.Value.Name : null;

    /// <summary>
    /// Releases idle pooled native resources (such as JXL thread runners) and hands free allocator pages
    /// back to the OS. Call on idle or after releasing large working sets, never per request.
    /// </summary>
    public static void Trim()
    {
        RunTrimHooks();
        PurgeAllocator();
    }

    /// <summary>
    /// Flushes the calling thread's jemalloc tcache without touching other arenas or trim hooks.
    /// Safe to call when a reusable worker thread finishes a native batch and is about to park.
    /// </summary>
    public static void FlushThreadCache()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var allocator = Detected.Value;
        if (allocator.Kind != AllocatorKind.Jemalloc)
        {
            return;
        }

        try
        {
            _ = CallMallctlAction(allocator.Mallctl, JemallocFlushTcache);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    /// <summary>
    /// Releases free pages back to the OS from the active native allocator without running idle trim hooks.
    /// Used at page boundaries so reusable worker threads and pooled runners do not accumulate dirty pages
    /// between consecutive native bursts.
    /// </summary>
    public static void PurgeAllocator()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var allocator = Detected.Value;
        try
        {
            switch (allocator.Kind)
            {
                case AllocatorKind.Jemalloc:
                    if (TrimJemalloc(allocator.Mallctl))
                    {
                        Interlocked.Increment(ref _trims);
                    }

                    break;
                case AllocatorKind.Glibc:
                    MallocTrim(0);
                    Interlocked.Increment(ref _trims);
                    break;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    /// <summary>
    /// A blocking, compacting collect of every generation and the large object heap, waiting for
    /// pending finalizers to release native buffers, then <see cref="Trim"/>. Aggressive, so the
    /// freed regions are decommitted rather than kept for the next burst. It stalls every thread for
    /// the length of the collect, so call it only once a burst of work is over and nothing is waiting.
    /// </summary>
    public static void CollectAndTrim()
    {
        CompactingCollect();
        // Finalizers free native buffers too, so wait for them before purging allocator arenas.
        GC.WaitForPendingFinalizers();
        Trim();
    }

    /// <summary>
    /// Like <see cref="CollectAndTrim"/>, with a second compacting pass after finalizers drain so
    /// managed graphs and LOH buffers held reachable only by finalizable objects (such as closed
    /// SQLite handles) are reclaimed immediately before purging native arenas. Use only on idle
    /// paths when both HTTP traffic and background workers are quiet.
    /// </summary>
    public static void CollectFullyAndTrim()
    {
        CompactingCollect();
        GC.WaitForPendingFinalizers();
        CompactingCollect();
        Trim();
    }

    /// <summary>One aggressive, blocking, compacting collect of every generation, the large object heap included.</summary>
    private static void CompactingCollect()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
            System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    /// <summary>
    /// The active native allocator's own accounting: live allocations, resident/arena bytes,
    /// free/overhead bytes, mapped bytes, and purgeable/trimmable bytes. Null off Linux or when
    /// the active allocator is unrecognized or compiled without stats.
    /// </summary>
    public static NativeHeapInfo? Read()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        var allocator = Detected.Value;
        try
        {
            return allocator.Kind switch
            {
                AllocatorKind.Jemalloc => ReadJemalloc(allocator.Mallctl, allocator.PageSize),
                AllocatorKind.Glibc => ReadGlibc(),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static NativeHeapInfo ReadGlibc()
    {
        var info = MallInfo();
        return new NativeHeapInfo(
            ArenaBytes: (long)info.Arena,
            InUseBytes: (long)info.Uordblks,
            FreeBytes: (long)info.Fordblks,
            MappedBytes: (long)info.Hblkhd,
            TrimmableBytes: (long)info.Keepcost);
    }

    private static bool TrimJemalloc(delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int> mallctl)
    {
        // Flushes the calling thread's tcache (best-effort: returns ENOENT when tcache is disabled),
        // then purges all dirty and muzzy pages across every arena immediately.
        _ = CallMallctlAction(mallctl, JemallocFlushTcache);
        return CallMallctlAction(mallctl, JemallocPurgeAll) == 0;
    }

    private static NativeHeapInfo? ReadJemalloc(
        delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int> mallctl,
        long pageSize)
    {
        lock (JemallocStatsLock)
        {
            ulong epoch = 1;
            nuint epochSize = (nuint)sizeof(ulong);
            fixed (byte* name = "epoch\0"u8)
            {
                if (mallctl(name, &epoch, &epochSize, &epoch, epochSize) != 0)
                {
                    return null;
                }
            }

            if (!TryReadJemallocSize(mallctl, "stats.allocated\0"u8, out var allocated) ||
                !TryReadJemallocSize(mallctl, "stats.metadata\0"u8, out var metadata) ||
                !TryReadJemallocSize(mallctl, "stats.resident\0"u8, out var resident) ||
                !TryReadJemallocSize(mallctl, "stats.mapped\0"u8, out var mapped))
            {
                return null;
            }

            long pdirty = TryReadJemallocSize(mallctl, "stats.arenas.4096.pdirty\0"u8, out var dirtyPages) ? dirtyPages : 0;
            long pmuzzy = TryReadJemallocSize(mallctl, "stats.arenas.4096.pmuzzy\0"u8, out var muzzyPages) ? muzzyPages : 0;
            long? retained = TryReadJemallocSize(mallctl, "stats.retained\0"u8, out var ret) ? ret : null;

            return BuildJemallocInfo(allocated, metadata, resident, mapped, pdirty, pmuzzy, pageSize, retained);
        }
    }

    internal static NativeHeapInfo BuildJemallocInfo(
        long allocated,
        long metadata,
        long resident,
        long mapped,
        long dirtyPages,
        long muzzyPages,
        long pageSize,
        long? retained)
    {
        var freeBytes = Math.Max(0, resident - allocated);
        var trimmableBytes = Math.Max(0, checked((dirtyPages + muzzyPages) * pageSize));

        return new NativeHeapInfo(
            ArenaBytes: resident,
            InUseBytes: allocated,
            FreeBytes: freeBytes,
            MappedBytes: mapped,
            TrimmableBytes: trimmableBytes,
            MetadataBytes: metadata,
            RetainedBytes: retained);
    }

    private static int CallMallctlAction(
        delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int> mallctl,
        ReadOnlySpan<byte> nullTerminatedAscii)
    {
        fixed (byte* p = nullTerminatedAscii)
        {
            return mallctl(p, null, null, null, 0);
        }
    }

    private static bool TryReadJemallocSize(
        delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int> mallctl,
        ReadOnlySpan<byte> nullTerminatedAscii,
        out long value)
    {
        nuint result = 0;
        nuint size = (nuint)sizeof(nuint);
        fixed (byte* name = nullTerminatedAscii)
        {
            if (mallctl(name, &result, &size, null, 0) != 0)
            {
                value = 0;
                return false;
            }
        }

        value = (long)result;
        return true;
    }

    private static DetectedAllocator DetectAllocator()
    {
        if (!OperatingSystem.IsLinux())
        {
            return new DetectedAllocator(AllocatorKind.Unknown, "unknown", null, 0);
        }

        try
        {
            var main = NativeLibrary.GetMainProgramHandle();
            nint mallocFbase = 0;
            if (NativeLibrary.TryGetExport(main, "malloc", out var mallocPtr) &&
                TryGetSharedObjectBase(mallocPtr, out var baseAddr))
            {
                mallocFbase = baseAddr;
            }

            if (NativeLibrary.TryGetExport(main, "mallctl", out var mallctlPtr))
            {
                var ownsMalloc = mallocFbase != 0
                    && TryGetSharedObjectBase(mallctlPtr, out var mallctlFbase)
                    && mallctlFbase == mallocFbase;

                var mallctl = (delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int>)mallctlPtr;
                if (ownsMalloc && TryVerifyJemalloc(mallctl, out var pageSize))
                {
                    return new DetectedAllocator(AllocatorKind.Jemalloc, "jemalloc", mallctl, pageSize);
                }

                // If malloc resolved to a non-PIE PLT stub in the main binary rather than a shared
                // library, confirm jemalloc actually serves live allocations before selecting it.
                if (!ownsMalloc && mallocFbase == 0 && TryVerifyJemalloc(mallctl, out pageSize) &&
                    TryReadJemallocAllocated(mallctl, out var allocated) && allocated > 0)
                {
                    return new DetectedAllocator(AllocatorKind.Jemalloc, "jemalloc", mallctl, pageSize);
                }
            }

            if (NativeLibrary.TryGetExport(main, "mallinfo2", out var mallinfoPtr) &&
                NativeLibrary.TryGetExport(main, "malloc_trim", out _))
            {
                var ownsMalloc = mallocFbase != 0
                    && TryGetSharedObjectBase(mallinfoPtr, out var libcFbase)
                    && libcFbase == mallocFbase;
                if (ownsMalloc || (mallocFbase == 0 && MallInfo().Uordblks > 0))
                {
                    return new DetectedAllocator(AllocatorKind.Glibc, "glibc", null, 0);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
        }

        return new DetectedAllocator(AllocatorKind.Unknown, "unknown", null, 0);
    }

    private static bool TryVerifyJemalloc(
        delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int> mallctl,
        out long pageSize)
    {
        pageSize = 0;
        uint narenas = 0;
        nuint narenasSize = (nuint)sizeof(uint);
        fixed (byte* name = "arenas.narenas\0"u8)
        {
            if (mallctl(name, &narenas, &narenasSize, null, 0) != 0 || narenas == 0)
            {
                return false;
            }
        }

        if (!TryReadJemallocSize(mallctl, "arenas.page\0"u8, out pageSize) || pageSize <= 0)
        {
            pageSize = Environment.SystemPageSize;
        }

        return true;
    }

    private static bool TryReadJemallocAllocated(
        delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int> mallctl,
        out long allocated)
    {
        ulong epoch = 1;
        nuint epochSize = (nuint)sizeof(ulong);
        fixed (byte* name = "epoch\0"u8)
        {
            if (mallctl(name, &epoch, &epochSize, &epoch, epochSize) != 0)
            {
                allocated = 0;
                return false;
            }
        }

        return TryReadJemallocSize(mallctl, "stats.allocated\0"u8, out allocated);
    }

    private static bool TryGetSharedObjectBase(nint symbolAddress, out nint fbase)
    {
        try
        {
            if (DlAddr(symbolAddress, out var info) != 0 && info.DliFbase != 0)
            {
                fbase = info.DliFbase;
                return true;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }

        fbase = 0;
        return false;
    }

    private enum AllocatorKind
    {
        Unknown,
        Glibc,
        Jemalloc,
    }

    private readonly struct DetectedAllocator(
        AllocatorKind kind,
        string name,
        delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int> mallctl,
        long pageSize)
    {
        public AllocatorKind Kind { get; } = kind;
        public string Name { get; } = name;
        public delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int> Mallctl { get; } = mallctl;
        public long PageSize { get; } = pageSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DlInfo
    {
        public nint DliFname;
        public nint DliFbase;
        public nint DliSname;
        public nint DliSaddr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MallInfo2
    {
        public nuint Arena;
        public nuint Ordblks;
        public nuint Smblks;
        public nuint Hblks;
        public nuint Hblkhd;
        public nuint Usmblks;
        public nuint Fsmblks;
        public nuint Uordblks;
        public nuint Fordblks;
        public nuint Keepcost;
    }
}

/// <param name="ArenaBytes">Total resident arena bytes held by the allocator (glibc arena, jemalloc resident).</param>
/// <param name="InUseBytes">Live allocated bytes reported by the allocator.</param>
/// <param name="FreeBytes">Under glibc, freed bytes still mapped in arenas; under jemalloc, total resident overhead above live allocations (metadata, rounding, and unpurged dirty/muzzy pages).</param>
/// <param name="MappedBytes">Mapped extent bytes reported by the allocator.</param>
/// <param name="TrimmableBytes">Under glibc, free space at the top of the main arena; under jemalloc, exact unpurged dirty and muzzy page bytes (<c>(pdirty + pmuzzy) * pageSize</c>) that <see cref="NativeHeap.Trim"/> returns to the OS.</param>
/// <param name="MetadataBytes">Internal allocator metadata bytes, when reported (jemalloc).</param>
/// <param name="RetainedBytes">Purged virtual address space retained for reuse (zero physical RSS), when reported (jemalloc).</param>
public sealed record NativeHeapInfo(
    long ArenaBytes,
    long InUseBytes,
    long FreeBytes,
    long MappedBytes,
    long TrimmableBytes,
    long? MetadataBytes = null,
    long? RetainedBytes = null);
