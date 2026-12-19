using System.Runtime;

namespace Maki.Core.Io;

/// <summary>Returns free Linux native heap pages to the OS and reads jemalloc/glibc accounting.</summary>
public static unsafe class NativeHeap
{
    // jemalloc MALLCTL_ARENAS_ALL (all arenas including oversize).
    private static ReadOnlySpan<byte> JemallocPurgeAll => "arena.4096.purge\0"u8;
    private static ReadOnlySpan<byte> JemallocFlushTcache => "thread.tcache.flush\0"u8;

    [DllImport("libc", EntryPoint = "malloc_trim")] private static extern int MallocTrim(nuint pad);
    [DllImport("libc", EntryPoint = "mallinfo2")] private static extern MallInfo2 MallInfo();
    [DllImport("libc", EntryPoint = "dladdr")] private static extern int DlAddr(nint addr, out DlInfo info);

    private static readonly Lazy<DetectedAllocator> Detected = new(DetectAllocator);
    private static readonly Lock JemallocStatsLock = new();
    private static readonly Lock TrimHooksLock = new();
    private static readonly List<Action> TrimHooks = [];

    private static int _trims;

    internal static void RegisterTrimHook(Action hook) { lock (TrimHooksLock) TrimHooks.Add(hook); }

    private static void RunTrimHooks()
    {
        Action[]? hooks;
        lock (TrimHooksLock) hooks = TrimHooks.Count == 0 ? null : [.. TrimHooks];
        if (hooks is null) return;
        foreach (var hook in hooks)
        {
            try { hook(); }
            catch (Exception) { }
        }
    }

    public static int Trims => Volatile.Read(ref _trims);

    public static string[] PreloadEntries(string? ldPreload) =>
        string.IsNullOrWhiteSpace(ldPreload) ? [] : ldPreload.Split([':', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);

    public static bool IsJemallocLibrary(string path)
    {
        var fileName = Path.GetFileName(path);
        return fileName.Equals("libjemalloc.so", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("libjemalloc.so.", StringComparison.OrdinalIgnoreCase);
    }

    public static bool PreloadsJemalloc(string? ldPreload) => PreloadEntries(ldPreload).Any(IsJemallocLibrary);

    public static string? Allocator => OperatingSystem.IsLinux() ? Detected.Value.Name : null;

    public static void Trim()
    {
        RunTrimHooks();
        PurgeAllocator();
    }

    public static void FlushThreadCache()
    {
        if (!OperatingSystem.IsLinux()) return;
        var allocator = Detected.Value;
        if (allocator.Kind != AllocatorKind.Jemalloc) return;
        try { _ = CallMallctlAction(allocator.Mallctl, JemallocFlushTcache); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    public static void PurgeAllocator()
    {
        if (!OperatingSystem.IsLinux()) return;
        var allocator = Detected.Value;
        try
        {
            switch (allocator.Kind)
            {
                case AllocatorKind.Jemalloc:
                    if (TrimJemalloc(allocator.Mallctl)) Interlocked.Increment(ref _trims);
                    break;
                case AllocatorKind.Glibc:
                    MallocTrim(0);
                    Interlocked.Increment(ref _trims);
                    break;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    public static void CollectAndTrim()
    {
        CompactingCollect();
        // Wait for finalizers that free native buffers before purging allocator arenas.
        GC.WaitForPendingFinalizers();
        Trim();
    }

    // Second pass reclaims managed/LOH graphs held only by finalizable handles (e.g. closed SQLite handles).
    public static void CollectFullyAndTrim()
    {
        CompactingCollect();
        GC.WaitForPendingFinalizers();
        CompactingCollect();
        Trim();
    }

    private static void CompactingCollect()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    public static NativeHeapInfo? Read()
    {
        if (!OperatingSystem.IsLinux()) return null;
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
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    private static NativeHeapInfo ReadGlibc()
    {
        var info = MallInfo();
        return new((long)info.Arena, (long)info.Uordblks, (long)info.Fordblks, (long)info.Hblkhd, (long)info.Keepcost);
    }

    private static bool TrimJemalloc(delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int> mallctl)
    {
        _ = CallMallctlAction(mallctl, JemallocFlushTcache);
        return CallMallctlAction(mallctl, JemallocPurgeAll) == 0;
    }

    private static NativeHeapInfo? ReadJemalloc(
        delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int> mallctl, long pageSize)
    {
        lock (JemallocStatsLock)
        {
            if (!AdvanceJemallocEpoch(mallctl)) return null;
            if (!TryReadJemallocSize(mallctl, "stats.allocated\0"u8, out var allocated) ||
                !TryReadJemallocSize(mallctl, "stats.metadata\0"u8, out var metadata) ||
                !TryReadJemallocSize(mallctl, "stats.resident\0"u8, out var resident) ||
                !TryReadJemallocSize(mallctl, "stats.mapped\0"u8, out var mapped))
                return null;

            long pdirty = TryReadJemallocSize(mallctl, "stats.arenas.4096.pdirty\0"u8, out var dirtyPages) ? dirtyPages : 0;
            long pmuzzy = TryReadJemallocSize(mallctl, "stats.arenas.4096.pmuzzy\0"u8, out var muzzyPages) ? muzzyPages : 0;
            long? retained = TryReadJemallocSize(mallctl, "stats.retained\0"u8, out var ret) ? ret : null;
            return BuildJemallocInfo(allocated, metadata, resident, mapped, pdirty, pmuzzy, pageSize, retained);
        }
    }

    internal static NativeHeapInfo BuildJemallocInfo(
        long allocated, long metadata, long resident, long mapped,
        long dirtyPages, long muzzyPages, long pageSize, long? retained) =>
        new(
            ArenaBytes: resident,
            InUseBytes: allocated,
            FreeBytes: Math.Max(0, resident - allocated),
            MappedBytes: mapped,
            TrimmableBytes: Math.Max(0, checked((dirtyPages + muzzyPages) * pageSize)),
            MetadataBytes: metadata,
            RetainedBytes: retained);

    private static int CallMallctlAction(
        delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int> mallctl, ReadOnlySpan<byte> nullTerminatedAscii)
    {
        fixed (byte* p = nullTerminatedAscii)
            return mallctl(p, null, null, null, 0);
    }

    private static bool AdvanceJemallocEpoch(delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int> mallctl)
    {
        ulong epoch = 1;
        nuint epochSize = (nuint)sizeof(ulong);
        fixed (byte* name = "epoch\0"u8)
            return mallctl(name, &epoch, &epochSize, &epoch, epochSize) == 0;
    }

    private static bool TryReadJemallocSize(
        delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int> mallctl,
        ReadOnlySpan<byte> nullTerminatedAscii, out long value)
    {
        nuint result = 0, size = (nuint)sizeof(nuint);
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
        if (!OperatingSystem.IsLinux()) return new(AllocatorKind.Unknown, "unknown", null, 0);
        try
        {
            var main = NativeLibrary.GetMainProgramHandle();
            nint mallocFbase = NativeLibrary.TryGetExport(main, "malloc", out var mallocPtr) &&
                TryGetSharedObjectBase(mallocPtr, out var baseAddr) ? baseAddr : 0;

            if (NativeLibrary.TryGetExport(main, "mallctl", out var mallctlPtr))
            {
                var ownsMalloc = mallocFbase != 0 && TryGetSharedObjectBase(mallctlPtr, out var mallctlFbase) && mallctlFbase == mallocFbase;
                var mallctl = (delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int>)mallctlPtr;
                if (ownsMalloc && TryVerifyJemalloc(mallctl, out var pageSize))
                    return new(AllocatorKind.Jemalloc, "jemalloc", mallctl, pageSize);

                // Non-PIE PLT stub fallback: confirm jemalloc serves live allocations before selecting it.
                if (!ownsMalloc && mallocFbase == 0 && TryVerifyJemalloc(mallctl, out pageSize) &&
                    AdvanceJemallocEpoch(mallctl) && TryReadJemallocSize(mallctl, "stats.allocated\0"u8, out var allocated) && allocated > 0)
                    return new(AllocatorKind.Jemalloc, "jemalloc", mallctl, pageSize);
            }

            if (NativeLibrary.TryGetExport(main, "mallinfo2", out var mallinfoPtr) &&
                NativeLibrary.TryGetExport(main, "malloc_trim", out _))
            {
                var ownsMalloc = mallocFbase != 0 && TryGetSharedObjectBase(mallinfoPtr, out var libcFbase) && libcFbase == mallocFbase;
                if (ownsMalloc || (mallocFbase == 0 && MallInfo().Uordblks > 0))
                    return new(AllocatorKind.Glibc, "glibc", null, 0);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException) { }

        return new(AllocatorKind.Unknown, "unknown", null, 0);
    }

    private static bool TryVerifyJemalloc(
        delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int> mallctl, out long pageSize)
    {
        pageSize = 0;
        uint narenas = 0;
        nuint narenasSize = (nuint)sizeof(uint);
        fixed (byte* name = "arenas.narenas\0"u8)
            if (mallctl(name, &narenas, &narenasSize, null, 0) != 0 || narenas == 0)
                return false;

        if (!TryReadJemallocSize(mallctl, "arenas.page\0"u8, out pageSize) || pageSize <= 0)
            pageSize = Environment.SystemPageSize;
        return true;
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
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }

        fbase = 0;
        return false;
    }

    private enum AllocatorKind { Unknown, Glibc, Jemalloc }

    private readonly struct DetectedAllocator(
        AllocatorKind kind, string name,
        delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int> mallctl, long pageSize)
    {
        public AllocatorKind Kind { get; } = kind;
        public string Name { get; } = name;
        public delegate* unmanaged[Cdecl]<byte*, void*, nuint*, void*, nuint, int> Mallctl { get; } = mallctl;
        public long PageSize { get; } = pageSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DlInfo { public nint DliFname, DliFbase, DliSname, DliSaddr; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MallInfo2
    {
        public nuint Arena, Ordblks, Smblks, Hblks, Hblkhd;
        public nuint Usmblks, Fsmblks, Uordblks, Fordblks, Keepcost;
    }
}

public sealed record NativeHeapInfo(
    long ArenaBytes,
    long InUseBytes,
    long FreeBytes,
    long MappedBytes,
    long TrimmableBytes,
    long? MetadataBytes = null,
    long? RetainedBytes = null);
