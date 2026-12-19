using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using static Maki.Api.Services.Upscaling.OpenVinoNative;

namespace Maki.Api.Services.Upscaling;

// Shared ov_core_t for shipped openvino/; freed when unused (never ov_shutdown).
public sealed class OpenVinoRuntime : IDisposable
{
    public const string FolderName = "openvino";
    public const string CacheFolderName = "openvino";
    internal const int MaxCacheFiles = 64;
    internal const long MaxCacheBytes = 128L << 20;
    internal static readonly TimeSpan DefaultPruneMinAge = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ActiveFileGrace = TimeSpan.FromSeconds(30);

    private readonly ILogger<OpenVinoRuntime> _logger;
    private readonly Lock _gate = new();
    private IntPtr _core;
    private int _users;
    private int _coreRequests;
    private string? _identity;

    [ActivatorUtilitiesConstructor]
    public OpenVinoRuntime(ILogger<OpenVinoRuntime> logger, AppPaths paths)
        : this(logger, Path.Combine(AppContext.BaseDirectory, FolderName), Path.Combine(paths.CacheDir, CacheFolderName)) { }

    public OpenVinoRuntime(ILogger<OpenVinoRuntime> logger)
        : this(logger, Path.Combine(AppContext.BaseDirectory, FolderName), cacheRoot: null) { }

    internal OpenVinoRuntime(ILogger<OpenVinoRuntime> logger, string folder, string? cacheRoot = null)
    {
        _logger = logger;
        Folder = folder;
        CacheRoot = cacheRoot;
    }

    internal string Folder { get; }
    internal string? CacheRoot { get; }

    internal static string CpuHostKey()
    {
        var isa = 0;
        if (Sse42.IsSupported) isa |= 1 << 0;
        if (Avx.IsSupported) isa |= 1 << 1;
        if (Avx2.IsSupported) isa |= 1 << 2;
        if (Fma.IsSupported) isa |= 1 << 3;
        if (Avx512F.IsSupported) isa |= 1 << 4;
        if (Avx512Vbmi.IsSupported) isa |= 1 << 5;
        if (AvxVnni.IsSupported) isa |= 1 << 6;
        return $"{RuntimeInformation.ProcessArchitecture}|isa:{isa:x}|host:{Environment.MachineName}";
    }

    internal string? ResolveCacheDir(string prefix, string? extraKey = null) =>
        PrepareCacheDir(CacheRoot, prefix, string.IsNullOrEmpty(extraKey) ? Identity : $"{Identity}|{extraKey}");

    internal static string? PrepareCacheDir(
        string? cacheRoot, string prefix, string versionKey,
        TimeSpan? pruneMinAge = null, int maxFiles = MaxCacheFiles, long maxBytes = MaxCacheBytes, TimeSpan? activeFileGrace = null)
    {
        if (string.IsNullOrWhiteSpace(cacheRoot)) return null;
        try
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(versionKey)))[..16];
            var name = $"{prefix}-{hash}";
            var target = Path.Combine(cacheRoot, name);
            var created = !Directory.Exists(target);
            if (created) Directory.CreateDirectory(target);

            PruneStaleCacheDirs(cacheRoot, $"{prefix}-", name, pruneMinAge ?? DefaultPruneMinAge);
            if (!created) EnforceCacheCap(target, maxFiles, maxBytes, activeFileGrace ?? ActiveFileGrace);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void PruneStaleCacheDirs(string cacheRoot, string prefix, string keepName, TimeSpan minAge)
    {
        try
        {
            var cutoff = DateTime.UtcNow - minAge;
            foreach (var dir in Directory.GetDirectories(cacheRoot, $"{prefix}*"))
            {
                if (string.Equals(Path.GetFileName(dir), keepName, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (minAge > TimeSpan.Zero && IsRecentlyModified(dir, cutoff)) continue;
                    Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsRecentlyModified(string dir, DateTime cutoffUtc) =>
        Directory.GetLastWriteTimeUtc(dir) > cutoffUtc
        || Directory.EnumerateFiles(dir).Any(file => File.GetLastWriteTimeUtc(file) > cutoffUtc);

    private static void EnforceCacheCap(string dir, int maxFiles, long maxBytes, TimeSpan activeGrace)
    {
        try
        {
            var files = Directory.GetFiles(dir).Select(p => new FileInfo(p)).Where(f => f.Exists).ToList();
            var totalBytes = files.Sum(f => f.Length);
            var remainingFiles = files.Count;
            if (remainingFiles <= maxFiles && totalBytes <= maxBytes) return;

            var activeCutoff = DateTime.UtcNow - activeGrace;
            foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (remainingFiles <= maxFiles && totalBytes <= maxBytes) break;
                if (activeGrace > TimeSpan.Zero && file.LastWriteTimeUtc > activeCutoff) continue;
                try { var len = file.Length; file.Delete(); remainingFiles--; totalBytes -= len; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static bool Shipped =>
        RuntimeInformation.ProcessArchitecture == Architecture.X64 && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux());

    internal bool Available => Shipped && File.Exists(Path.Combine(Folder, FileName));
    internal string Identity => _identity ??= ReadIdentity();

    private string ReadIdentity()
    {
        if (!Available) return "none";
        try
        {
            var files = Directory.GetFiles(Folder)
                .Select(f => new FileInfo(f))
                .OrderBy(f => f.Name, StringComparer.Ordinal)
                .Select(f => $"{f.Name}:{f.Length}");
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', files)));
            return $"{FileName}#{Convert.ToHexStringLower(hash)[..16]}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"{FileName}#unreadable"; }
    }

    internal bool HasCore { get { lock (_gate) return _core != IntPtr.Zero; } }
    internal int CoreRequests => Volatile.Read(ref _coreRequests);

    internal IntPtr AcquireCore()
    {
        Interlocked.Increment(ref _coreRequests);
        lock (_gate)
        {
            if (_core == IntPtr.Zero)
            {
                OpenVinoNative.Load(Folder);
                Check(ov_core_create(out var core), "creating its core");
                _core = core;
                _logger.LogDebug("OpenVINO {Version} loaded from {Folder}", OpenVinoNative.Version(), Folder);
            }
            _users++;
            return _core;
        }
    }

    internal void ReleaseCore() { lock (_gate) _users = Math.Max(0, _users - 1); }

    public void ReleaseCoreIfUnused()
    {
        lock (_gate)
        {
            if (_users == 0 && _core != IntPtr.Zero) { ov_core_free(_core); _core = IntPtr.Zero; }
        }
    }

    public void Dispose() => ReleaseCoreIfUnused();
}
