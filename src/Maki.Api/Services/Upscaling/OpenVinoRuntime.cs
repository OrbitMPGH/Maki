using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text;
using Maki.Api.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static Maki.Api.Services.Upscaling.OpenVinoNative;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// The OpenVINO libraries in <c>openvino/</c> beside the app and the one <c>ov_core_t</c> the server's
/// models share. Nothing loads until the first model asks for the core, so startup stays silent with
/// or without the folder. The core is freed by <see cref="ReleaseCoreIfUnused"/> once no model holds
/// it; the library itself stays loaded and is used again (never <c>ov_shutdown</c>).
/// </summary>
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

    [ActivatorUtilitiesConstructor]
    public OpenVinoRuntime(ILogger<OpenVinoRuntime> logger, AppPaths paths)
        : this(logger, Path.Combine(AppContext.BaseDirectory, FolderName), Path.Combine(paths.CacheDir, CacheFolderName))
    {
    }

    public OpenVinoRuntime(ILogger<OpenVinoRuntime> logger)
        : this(logger, Path.Combine(AppContext.BaseDirectory, FolderName), cacheRoot: null)
    {
    }

    internal OpenVinoRuntime(ILogger<OpenVinoRuntime> logger, string folder, string? cacheRoot = null)
    {
        _logger = logger;
        Folder = folder;
        CacheRoot = cacheRoot;
    }

    internal string Folder { get; }

    /// <summary>Root directory for persistent OpenVINO compiled-model blobs (<c>{ConfigDir}/cache/openvino</c>), or null when caching is off.</summary>
    internal string? CacheRoot { get; }

    /// <summary>
    /// Host architecture, x86 ISA capabilities, and machine name for CPU <c>CACHE_DIR</c> keying so moving a config
    /// directory to another host or CPU never imports a compiled blob built for an incompatible ISA.
    /// </summary>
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

    /// <summary>
    /// Returns a version-keyed subfolder under <see cref="CacheRoot"/> for <paramref name="prefix"/> (such as <c>cpu</c>
    /// or <c>gpu</c>), pruning stale sibling folders with the same prefix and capping total cached files/bytes.
    /// Returns null when caching is disabled or the directory cannot be created.
    /// </summary>
    internal string? ResolveCacheDir(string prefix, string? extraKey = null) =>
        PrepareCacheDir(CacheRoot, prefix, string.IsNullOrEmpty(extraKey) ? Identity : $"{Identity}|{extraKey}");

    internal static string? PrepareCacheDir(
        string? cacheRoot, string prefix, string versionKey,
        TimeSpan? pruneMinAge = null, int maxFiles = MaxCacheFiles, long maxBytes = MaxCacheBytes, TimeSpan? activeFileGrace = null)
    {
        if (string.IsNullOrWhiteSpace(cacheRoot))
        {
            return null;
        }

        try
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(versionKey)))[..16];
            var name = $"{prefix}-{hash}";
            var target = Path.Combine(cacheRoot, name);
            var created = !Directory.Exists(target);
            if (created)
            {
                Directory.CreateDirectory(target);
            }

            PruneStaleCacheDirs(cacheRoot, $"{prefix}-", name, pruneMinAge ?? DefaultPruneMinAge);
            if (!created)
            {
                EnforceCacheCap(target, maxFiles, maxBytes, activeFileGrace ?? ActiveFileGrace);
            }

            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void PruneStaleCacheDirs(string cacheRoot, string prefix, string keepName, TimeSpan minAge)
    {
        try
        {
            var cutoff = DateTime.UtcNow - minAge;
            foreach (var dir in Directory.GetDirectories(cacheRoot, $"{prefix}*"))
            {
                if (string.Equals(Path.GetFileName(dir), keepName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    if (minAge > TimeSpan.Zero && IsRecentlyModified(dir, cutoff))
                    {
                        continue;
                    }

                    Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsRecentlyModified(string dir, DateTime cutoffUtc)
    {
        if (Directory.GetLastWriteTimeUtc(dir) > cutoffUtc)
        {
            return true;
        }

        foreach (var file in Directory.EnumerateFiles(dir))
        {
            if (File.GetLastWriteTimeUtc(file) > cutoffUtc)
            {
                return true;
            }
        }

        return false;
    }

    private static void EnforceCacheCap(string dir, int maxFiles, long maxBytes, TimeSpan activeGrace)
    {
        try
        {
            var files = Directory.GetFiles(dir)
                .Select(path => new FileInfo(path))
                .Where(f => f.Exists)
                .ToList();
            if (files.Count <= maxFiles && files.Sum(f => f.Length) <= maxBytes)
            {
                return;
            }

            var totalBytes = files.Sum(f => f.Length);
            var remainingFiles = files.Count;
            var activeCutoff = DateTime.UtcNow - activeGrace;
            foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (remainingFiles <= maxFiles && totalBytes <= maxBytes)
                {
                    break;
                }

                if (activeGrace > TimeSpan.Zero && file.LastWriteTimeUtc > activeCutoff)
                {
                    continue;
                }

                try
                {
                    var len = file.Length;
                    file.Delete();
                    remainingFiles--;
                    totalBytes -= len;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Whether OpenVINO ships for this process: x64 Windows or Linux.</summary>
    internal static bool Shipped =>
        RuntimeInformation.ProcessArchitecture == Architecture.X64 && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux());

    /// <summary>Shipped and its C library is in <see cref="Folder"/>. Loads nothing.</summary>
    internal bool Available => Shipped && File.Exists(Path.Combine(Folder, FileName));

    /// <summary>
    /// The shipped libraries' names and sizes, hashed, or <c>none</c>. Stored measurements are only valid for the
    /// libraries they were taken with. Read from the folder, never by loading OpenVINO: the server does not load it
    /// before a child process has run the configuration.
    /// </summary>
    internal string Identity => _identity ??= ReadIdentity();

    private string? _identity;

    private string ReadIdentity()
    {
        if (!Available)
        {
            return "none";
        }

        try
        {
            var files = Directory.GetFiles(Folder)
                .Select(f => new FileInfo(f))
                .OrderBy(f => f.Name, StringComparer.Ordinal)
                .Select(f => $"{f.Name}:{f.Length}");
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', files)));
            return $"{FileName}#{Convert.ToHexStringLower(hash)[..16]}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{FileName}#unreadable";
        }
    }

    /// <summary>Whether a core exists now. Tests only.</summary>
    internal bool HasCore
    {
        get
        {
            lock (_gate)
            {
                return _core != IntPtr.Zero;
            }
        }
    }

    /// <summary>How many times a model asked for the core. Tests only.</summary>
    internal int CoreRequests => Volatile.Read(ref _coreRequests);

    /// <summary>The shared core, loading the library and creating the core first if need be. Pair with <see cref="ReleaseCore"/>.</summary>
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

    /// <summary>A model is done with the core. It stays until <see cref="ReleaseCoreIfUnused"/>.</summary>
    internal void ReleaseCore()
    {
        lock (_gate)
        {
            _users = Math.Max(0, _users - 1);
        }
    }

    /// <summary>Frees the core when no model holds it. Called after the upscaler unloads models.</summary>
    public void ReleaseCoreIfUnused()
    {
        lock (_gate)
        {
            if (_users == 0 && _core != IntPtr.Zero)
            {
                ov_core_free(_core);
                _core = IntPtr.Zero;
            }
        }
    }

    public void Dispose() => ReleaseCoreIfUnused();
}
