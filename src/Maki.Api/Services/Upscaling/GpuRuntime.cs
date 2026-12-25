using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Maki.Api.Configuration;
using Maki.Core.Storage;

namespace Maki.Api.Services.Upscaling;

/// <summary>A runtime the GPU children can load.</summary>
/// <param name="Source"><see cref="GpuRuntime.SourceFolder"/>, <see cref="GpuRuntime.SourceSystem"/> or <see cref="GpuRuntime.SourceDownload"/>.</param>
/// <param name="Identity">Changes whenever the driver does; part of every GPU state key.</param>
/// <param name="Version">The downloaded version, null for the other sources.</param>
/// <param name="LibraryFolder">Goes in front of <c>LD_LIBRARY_PATH</c>; null for a system driver.</param>
/// <param name="VendorsFolder">Holds Intel's <c>.icd</c> and nothing else, for <c>OCL_ICD_VENDORS</c>.</param>
/// <param name="Driver">The <c>libigdrcl.so</c> the <c>.icd</c> names.</param>
public sealed record GpuRuntimeResolved(
    string Source, string Identity, string? Version, string? LibraryFolder, string VendorsFolder, string Driver);

/// <summary>What Settings and Health show about the runtime.</summary>
/// <param name="State"><c>notNeeded</c>, <c>missing</c>, <c>installing</c>, <c>installed</c> or <c>failed</c>.</param>
/// <param name="Percent">Bytes received over the release's total while installing or updating.</param>
/// <param name="Version">The runtime in use when installed.</param>
/// <param name="Bytes">Its size on disk, for a download or a folder.</param>
/// <param name="Problem">A reason code such as <see cref="GpuRuntime.NoSpace"/>, only when not installed.</param>
/// <param name="Candidate">A newer download waiting for the GPU probe.</param>
/// <param name="Updating">Installed, and a newer release is being downloaded beside it.</param>
public sealed record GpuRuntimeSnapshot(
    string State, int? Percent, string? Version, long? Bytes, string? Source, string? Problem, string? Detail, string? Candidate,
    bool Updating = false);

/// <summary>How the last install went, for <c>--upscale-check runtime</c>.</summary>
public sealed record GpuRuntimeInstallReport(
    string Version, IReadOnlyList<GpuRuntimePackage> Packages, bool Offline, double DownloadSeconds, double UnpackSeconds, long Bytes);

public sealed class GpuRuntimeException(string reason, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Reason { get; } = reason;

    public DateTimeOffset? RetryAt { get; init; }
}

/// <summary>A runtime a GPU child runs from. A downloaded one's folder is not deleted until this is disposed.</summary>
public sealed class GpuRuntimeLease : IDisposable
{
    private readonly GpuRuntime? _owner;
    private readonly string? _version;
    private readonly Action? _released;
    private int _disposed;

    /// <param name="released">Called once when the lease is disposed. Tests only.</param>
    internal GpuRuntimeLease(GpuRuntimeResolved runtime, GpuRuntime? owner, string? version, Action? released = null)
    {
        Runtime = runtime;
        _owner = owner;
        _version = version;
        _released = released;
    }

    public GpuRuntimeResolved Runtime { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_owner is not null && _version is not null)
        {
            _owner.Release(_version);
        }

        _released?.Invoke();
    }
}

/// <summary>
/// Intel's OpenCL runtime for the GPU engine, which is too big for the image and is fetched from Intel's GitHub releases
/// when a GPU would be used. It tracks Intel's latest compute-runtime release: integrity comes from the SHA-256 values
/// Intel publishes with each release, every file is hashed while written and checked before anything is unpacked.
///
/// <para>
/// Layout: <c>{ConfigDir}/gpu-runtime/intel/&lt;version&gt;/</c> holds <c>lib/</c>, <c>vendors/intel.icd</c>,
/// <c>licenses/</c> and <c>INSTALLATION_COMPLETE</c>, written last with every library's size. <c>intel/state.json</c>
/// records the version in use (current), at most one newer one waiting for the GPU probe (candidate, which
/// <see cref="Promote"/> or <see cref="Reject"/> settles), the versions that failed the probe, and old folders waiting
/// until nothing runs from them. A folder the state does not name is never deleted.
/// </para>
///
/// <para>
/// One process owns the store at a time: the one that installs, changes the state or holds a lease keeps
/// <c>gpu-runtime/owner.lock</c> open and exclusive until it no longer does, so a second process (such as
/// <c>--upscale-check runtime</c> beside the server) can neither delete a folder a child runs from nor race on
/// <c>state.json</c>. The state is saved before any folder is deleted. Nothing here runs at startup or loads a library.
/// The install is one task on its own token for every waiter, cancelled only by shutdown, with a 15-minute back-off
/// after a failure that <see cref="TryAgain"/> skips.
/// </para>
/// </summary>
public sealed partial class GpuRuntime : IGpuRuntime, IDisposable
{
    public const string HttpClientName = "intel-gpu-runtime";

    /// <summary><c>0</c> turns the GPU path off: no GPU is looked for or used, and the runtime is never downloaded.</summary>
    public const string GpuVariable = "MAKI_UPSCALE_GPU";

    /// <summary>A folder that already holds the runtime's <c>lib/</c>; used as it is, and nothing is downloaded.</summary>
    public const string RuntimeDirVariable = "MAKI_GPU_RUNTIME_DIR";

    public const string FolderName = "gpu-runtime";
    public const string MarkerName = "INSTALLATION_COMPLETE";
    public const string DriverName = "libigdrcl.so";
    public const string SumsFileName = "SHA256SUMS";
    public const string OwnerFileName = "owner.lock";
    public const string SystemVendorsFolder = "/etc/OpenCL/vendors";

    public const string SourceFolder = "folder";
    public const string SourceSystem = "system";
    public const string SourceDownload = "download";

    public const string NoSpace = "noSpace";
    public const string DownloadFailed = "downloadFailed";
    public const string Checksum = "checksum";
    public const string UnpackFailed = "unpackFailed";
    public const string ReleaseUnavailable = "releaseUnavailable";
    public const string RuntimeNotLoadable = "runtimeNotLoadable";
    public const string NoRuntime = "noRuntime";
    public const string StoreBusy = "storeBusy";

    public const string OutcomeInstalled = "installed";
    public const string OutcomeUpToDate = "upToDate";
    public const string OutcomeFailed = "failed";

    /// <summary>The download (about 112 MB) and the unpacked runtime (about 430 MB), with room to spare.</summary>
    public const long RequiredFreeBytes = 700L * 1024 * 1024;

    /// <summary>
    /// Free space a release needs, as a multiple of its packages' total: the packages themselves, and the unpacked
    /// libraries, which came to 3.8 times the packages on 26.44.
    /// </summary>
    internal const int FreeSpaceFactor = 6;

    internal static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan ReleaseCacheFor = TimeSpan.FromHours(24);
    private static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DefaultOwnerWait = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan OwnerPoll = TimeSpan.FromMilliseconds(250);
    private const int RejectedKept = 10;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _root;
    private readonly IHttpClientFactory? _http;
    private readonly ILogger _logger;
    private readonly string? _folderVariable;
    private readonly string _systemVendors;
    private readonly Func<string, long?> _freeSpace;
    private readonly TimeSpan _stallTimeout;
    private readonly TimeSpan _ownerWait;
    private readonly Func<DateTimeOffset> _now;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<string, int> _leases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _sizes = new(StringComparer.Ordinal);
    private FileStream? _owner;
    private int _holds;
    private bool _disposed;
    private Task? _install;
    private bool _installing;
    private bool _downloading;
    private int? _percent;
    private string? _problem;
    private string? _detail;
    private DateTimeOffset? _backoffFrom;
    private DateTimeOffset? _checkedAt;

    public GpuRuntime(AppPaths paths, IHttpClientFactory http, ILogger<GpuRuntime> logger)
        : this(Path.Combine(paths.ConfigDir, FolderName), http, logger,
            System.Environment.GetEnvironmentVariable(RuntimeDirVariable))
    {
    }

    /// <param name="root"><c>{ConfigDir}/gpu-runtime</c>.</param>
    /// <param name="folderVariable">The <see cref="RuntimeDirVariable"/> value.</param>
    /// <param name="systemVendors">Stands in for <see cref="SystemVendorsFolder"/>.</param>
    /// <param name="freeSpace">Free bytes at a folder; <see cref="DiskSpace.AvailableFor"/> when null.</param>
    /// <param name="ownerWait">How long an install waits for another process to give up the store.</param>
    internal GpuRuntime(
        string root, IHttpClientFactory? http, ILogger logger, string? folderVariable, string? systemVendors = null,
        Func<string, long?>? freeSpace = null, TimeSpan? stallTimeout = null, Func<DateTimeOffset>? now = null, TimeSpan? ownerWait = null)
    {
        _root = root;
        _http = http;
        _logger = logger;
        _folderVariable = string.IsNullOrWhiteSpace(folderVariable) ? null : folderVariable;
        _systemVendors = systemVendors ?? SystemVendorsFolder;
        _freeSpace = freeSpace ?? DiskSpace.AvailableFor;
        _stallTimeout = stallTimeout ?? DefaultStallTimeout;
        _ownerWait = ownerWait ?? DefaultOwnerWait;
        _now = now ?? (static () => DateTimeOffset.UtcNow);
    }

    internal string Root => _root;
    internal string IntelFolder => Path.Combine(_root, "intel");
    internal string OfflineFolder => Path.Combine(_root, "offline");
    internal string ReleaseFile => Path.Combine(_root, "release.json");
    private string StateFile => Path.Combine(IntelFolder, "state.json");
    private string OwnerFile => Path.Combine(_root, OwnerFileName);

    internal string VersionFolder(string version) => Path.Combine(IntelFolder, version);

    /// <summary>The last install's figures. The <c>--upscale-check runtime</c> command prints them.</summary>
    internal GpuRuntimeInstallReport? LastReport { get; private set; }

    /// <summary>How the last install run ended: <see cref="OutcomeInstalled"/>, <see cref="OutcomeUpToDate"/> or <see cref="OutcomeFailed"/>.</summary>
    internal string? LastOutcome { get; private set; }

    /// <summary>The reason and message when <see cref="LastOutcome"/> is <see cref="OutcomeFailed"/>.</summary>
    internal (string Reason, string Detail)? LastFailure { get; private set; }

    /// <summary>Test hook: runs before each JSON file is written, and can throw to fail the write.</summary>
    internal Action<string>? WriteHook { get; set; }

    /// <summary>Test hook: runs inside <see cref="ResolveAndUse"/> between reading the state and taking the lease.</summary>
    internal Action? AfterResolve { get; set; }

    /// <summary>Whether this process could ever use the runtime: Linux on x64.</summary>
    public static bool Supported => OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    // ---- The trigger (7.7.4) ----

    /// <summary>
    /// Whether a GPU would be used and the runtime should be installed or checked for an update: the tier is on, an
    /// Intel GPU opens, the device setting would use it (any GPU when one is picked by hand; Automatic only takes a
    /// discrete card), <see cref="GpuVariable"/> is not <c>0</c>, the process is x64 Linux, no
    /// <see cref="RuntimeDirVariable"/> is set, and the runtime in use, if any, is a download (a system driver needs none).
    /// </summary>
    internal static bool ShouldInstall(
        bool enabled, string device, IReadOnlyList<IntelGpu> gpus, string? gpuVariable, Architecture arch, bool linux,
        bool folderVariableSet, string? resolvedSource)
    {
        if (!enabled || gpuVariable?.Trim() == "0" || arch != Architecture.X64 || !linux || folderVariableSet)
        {
            return false;
        }

        if (resolvedSource is not null && resolvedSource != SourceDownload)
        {
            return false;
        }

        var usable = gpus.Where(g => !g.NoAccess).ToList();
        return device switch
        {
            "gpu:discrete" or "gpu:integrated" => usable.Count > 0,
            UpscaleOptions.Auto => usable.Any(g => !g.Integrated),
            _ => false,
        };
    }

    /// <summary>
    /// Starts an install when <see cref="ShouldInstall"/> holds for these settings and GPUs, no back-off is running,
    /// and the runtime is not already Intel's latest as last seen (checked at most once a day, from memory or
    /// <c>release.json</c>, without touching the state). Returns at once; true while an install runs. Phase 5b calls
    /// this when settings are saved and whenever a page picks an engine.
    /// </summary>
    public bool RequestInstall(UpscaleOptions options, IReadOnlyList<IntelGpu> gpus)
    {
        var gpuVariable = System.Environment.GetEnvironmentVariable(GpuVariable);
        var arch = RuntimeInformation.ProcessArchitecture;
        var linux = OperatingSystem.IsLinux();
        if (!ShouldInstall(options.Enabled, options.Device, gpus, gpuVariable, arch, linux, _folderVariable is not null, null))
        {
            return false;
        }

        var now = _now();
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            if (_install is { IsCompleted: false })
            {
                return true;
            }

            if (_checkedAt is { } checkedAt && now - checkedAt < ReleaseCacheFor && checkedAt <= now
                || _backoffFrom is { } failed && now - failed < RetryAfterFailure)
            {
                return false;
            }
        }

        if (!ShouldInstall(options.Enabled, options.Device, gpus, gpuVariable, arch, linux, false, Resolve()?.Source) || CachedUpToDate(now))
        {
            return false;
        }

        return Start(force: false) is not null;
    }

    /// <inheritdoc/>
    public event Action? Installed;

    /// <summary>Installs or updates now, skipping the back-off.</summary>
    public Task TryAgain() => Start(force: true) ?? Task.CompletedTask;

    /// <summary>Waits for an install, starting one unless a back-off is running (or <paramref name="force"/>).</summary>
    public Task InstallAsync(bool force, CancellationToken ct = default) =>
        (Start(force) ?? Task.CompletedTask).WaitAsync(ct);

    private Task? Start(bool force)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            if (_install is { IsCompleted: false })
            {
                return _install;
            }

            if (!force && _backoffFrom is { } failed && _now() - failed < RetryAfterFailure)
            {
                return null;
            }

            _installing = true;
            _downloading = false;
            _percent = 0;
            var token = _shutdown.Token;
            _install = Task.Run(() => RunInstallAsync(force, token));
            return _install;
        }
    }

    /// <summary>The release cache says the runtime is Intel's latest: remembered, so the next day of requests returns at once.</summary>
    private bool CachedUpToDate(DateTimeOffset now)
    {
        var cache = Read<ReleaseCache>(ReleaseFile);
        if (cache?.Release is not { } release || !GpuRuntimeReleases.IsValid(release) || cache.CheckedAt is not { } at
            || now - at >= ReleaseCacheFor || at > now || !IsUpToDate(release.Version, ReadStore()))
        {
            return false;
        }

        lock (_gate)
        {
            _checkedAt = at;
        }

        return true;
    }

    // ---- Resolve (7.7.3) ----

    /// <summary>
    /// The runtime real work would use: <see cref="RuntimeDirVariable"/> when set (that folder or nothing), else a
    /// system Intel driver, else the current download when its folder is complete, else null (<see cref="NoRuntime"/>).
    /// For showing only: a child gets its runtime from <see cref="ResolveAndUse"/>, which holds the folder.
    /// </summary>
    public GpuRuntimeResolved? Resolve()
    {
        if (ResolveOther() is { } other)
        {
            return other;
        }

        if (_folderVariable is not null)
        {
            return null;
        }

        var current = ReadStore().Current;
        return current is not null ? FromDownload(current) : null;
    }

    /// <summary>The newer download waiting for the GPU probe, or null. For showing only; the probe uses <see cref="ResolveCandidateAndUse"/>.</summary>
    public GpuRuntimeResolved? ResolveCandidate() => ReadStore().Candidate is { } candidate ? FromDownload(candidate) : null;

    /// <summary>
    /// The runtime a GPU child runs from, as in <see cref="Resolve"/>, with a lease that keeps a downloaded folder until
    /// it is disposed. The state is read and the lease taken in one step, so a promotion cannot delete the folder in
    /// between. Null when there is none, or when another process owns the downloaded runtime's store.
    /// </summary>
    public GpuRuntimeLease? ResolveAndUse()
    {
        if (ResolveOther() is { } other)
        {
            return new GpuRuntimeLease(other, null, null);
        }

        return _folderVariable is null ? LeaseDownload(candidate: false) : null;
    }

    /// <summary>The candidate with a lease, for the GPU probe.</summary>
    public GpuRuntimeLease? ResolveCandidateAndUse() => _folderVariable is null ? LeaseDownload(candidate: true) : null;

    private GpuRuntimeLease? LeaseDownload(bool candidate)
    {
        if (!File.Exists(StateFile))
        {
            return null;
        }

        lock (_gate)
        {
            if (_disposed || !OwnLocked())
            {
                return null;
            }

            try
            {
                var store = ReadStore();
                var version = candidate ? store.Candidate : store.Current;
                var resolved = version is null ? null : FromDownload(version);
                AfterResolve?.Invoke();
                if (resolved is null)
                {
                    return null;
                }

                _leases[version!] = _leases.GetValueOrDefault(version!) + 1;
                return new GpuRuntimeLease(resolved, this, version);
            }
            finally
            {
                ReleaseOwnerIfIdleLocked();
            }
        }
    }

    private GpuRuntimeResolved? ResolveOther() =>
        _folderVariable is { } folder ? FromFolder(folder) : FromSystem();

    /// <summary>The variables a GPU child starts with: the private vendors folder, and the library folder in front of the inherited path.</summary>
    public static IReadOnlyDictionary<string, string> Environment(GpuRuntimeResolved runtime, string? inheritedLibraryPath)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["OCL_ICD_VENDORS"] = runtime.VendorsFolder };
        if (runtime.LibraryFolder is { } lib)
        {
            variables["LD_LIBRARY_PATH"] = string.IsNullOrEmpty(inheritedLibraryPath) ? lib : $"{lib}:{inheritedLibraryPath}";
        }

        return variables;
    }

    public static IReadOnlyDictionary<string, string> Environment(GpuRuntimeResolved runtime) =>
        Environment(runtime, System.Environment.GetEnvironmentVariable("LD_LIBRARY_PATH"));

    private GpuRuntimeResolved? FromFolder(string folder)
    {
        var lib = Path.Combine(folder, "lib");
        var driver = Path.Combine(lib, DriverName);
        if (!File.Exists(driver))
        {
            return null;
        }

        var vendors = WriteIcd(Path.Combine(_root, SourceFolder, "vendors"), driver);
        return vendors is null ? null : new GpuRuntimeResolved(SourceFolder, $"folder:{FolderHash(lib)}", null, lib, vendors, driver);
    }

    private GpuRuntimeResolved? FromSystem()
    {
        string[] icds;
        try
        {
            if (!Directory.Exists(_systemVendors))
            {
                return null;
            }

            icds = Directory.GetFiles(_systemVendors, "*.icd");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        foreach (var icd in icds.Order(StringComparer.Ordinal))
        {
            try
            {
                var driver = File.ReadLines(icd).FirstOrDefault()?.Trim();
                if (driver is null || !driver.Contains("libigdrcl", StringComparison.Ordinal) || !Path.IsPathRooted(driver)
                    || !File.Exists(driver))
                {
                    continue;
                }

                var vendors = WriteIcd(Path.Combine(_root, SourceSystem, "vendors"), driver);
                if (vendors is null)
                {
                    return null;
                }

                var info = new FileInfo(driver);
                return new GpuRuntimeResolved(SourceSystem, $"system:{driver}:{info.Length}:{info.LastWriteTimeUtc.Ticks}", null, null,
                    vendors, driver);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not read {File}", icd);
            }
        }

        return null;
    }

    private GpuRuntimeResolved? FromDownload(string version)
    {
        if (!IsComplete(version))
        {
            return null;
        }

        var folder = VersionFolder(version);
        var driver = Path.Combine(folder, "lib", DriverName);
        var vendors = WriteIcd(Path.Combine(folder, "vendors"), driver);
        return vendors is null
            ? null
            : new GpuRuntimeResolved(SourceDownload, $"intel:{version}", version, Path.Combine(folder, "lib"), vendors, driver);
    }

    /// <summary>Writes <c>intel.icd</c> naming <paramref name="driver"/> by its absolute path, only when it says anything else, so a moved config dir still works.</summary>
    private string? WriteIcd(string vendors, string driver)
    {
        try
        {
            var icd = Path.Combine(vendors, "intel.icd");
            var line = Path.GetFullPath(driver) + "\n";
            if (!File.Exists(icd) || File.ReadAllText(icd) != line)
            {
                Directory.CreateDirectory(vendors);
                WriteDurably(icd, System.Text.Encoding.UTF8.GetBytes(line));
            }

            return vendors;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not write the OpenCL vendor file in {Folder}", vendors);
            return null;
        }
    }

    private static string FolderHash(string lib)
    {
        try
        {
            var files = Directory.GetFiles(lib).Select(f => new FileInfo(f)).OrderBy(f => f.Name, StringComparer.Ordinal)
                .Select(f => $"{f.Name}:{f.Length}");
            return Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', files))))[..16];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "unreadable";
        }
    }

    /// <summary>
    /// The marker is there and every library it lists has the size it was written with, so a folder a power loss left
    /// with a truncated library is not resolved.
    /// </summary>
    internal bool IsComplete(string version)
    {
        if (!GpuRuntimeReleases.IsSafeVersion(version))
        {
            return false;
        }

        var folder = VersionFolder(version);
        if (Read<Marker>(Path.Combine(folder, MarkerName)) is not { Files: { Count: > 0 } files } marker
            || !files.ContainsKey("lib/" + DriverName))
        {
            return false;
        }

        try
        {
            foreach (var (name, size) in files)
            {
                if (!IsMarkerPath(name))
                {
                    return false;
                }

                var file = new FileInfo(Path.Combine(folder, name));
                if (!file.Exists || file.LinkTarget is not null || file.Length != size)
                {
                    return false;
                }
            }

            return marker.Links.All(link => IsMarkerPath(link) && File.Exists(Path.Combine(folder, link)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsMarkerPath(string name) =>
        name.StartsWith("lib/", StringComparison.Ordinal) && name.Length > 4 && name.IndexOfAny(['/', '\\'], 4) < 0
        && name[4..] is not ("." or "..");

    // ---- Snapshot (7.7.5) ----

    /// <param name="needed">Whether a GPU would be used, which tells <c>missing</c> from <c>notNeeded</c>.</param>
    public GpuRuntimeSnapshot Snapshot(bool needed = true)
    {
        var candidate = ReadStore().Candidate;
        var resolved = Resolve();
        bool installing, downloading;
        int? percent;
        string? problem, detail;
        lock (_gate)
        {
            (installing, downloading, percent, problem, detail) = (_installing, _downloading, _percent, _problem, _detail);
        }

        if (resolved is not null)
        {
            long? bytes = resolved.Version is { } v ? SizeOf(v) : resolved.LibraryFolder is { } lib ? FolderSize(lib) : null;
            var updating = installing && downloading;
            return new GpuRuntimeSnapshot("installed", updating ? percent : null, resolved.Version, bytes, resolved.Source, null, null,
                candidate, updating);
        }

        if (installing)
        {
            return new GpuRuntimeSnapshot("installing", percent, null, null, null, null, null, candidate);
        }

        return problem is not null
            ? new GpuRuntimeSnapshot("failed", null, null, null, null, problem, detail, candidate)
            : new GpuRuntimeSnapshot(needed ? "missing" : "notNeeded", null, null, null, null, null, null, candidate);
    }

    private long SizeOf(string version)
    {
        lock (_gate)
        {
            if (_sizes.TryGetValue(version, out var known))
            {
                return known;
            }
        }

        var size = FolderSize(VersionFolder(version));
        lock (_gate)
        {
            _sizes[version] = size;
        }

        return size;
    }

    internal static long FolderSize(string folder)
    {
        try
        {
            return new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories)
                .Where(f => f.LinkTarget is null)
                .Sum(f => f.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    // ---- Owning the store ----

    /// <summary>
    /// Takes the store for as long as the result is held, or null when another process owns it. The check command
    /// holds it for its whole run.
    /// </summary>
    internal IDisposable? TryTakeOwnership()
    {
        lock (_gate)
        {
            if (_disposed || !OwnLocked())
            {
                return null;
            }

            _holds++;
            return new Hold(this);
        }
    }

    private sealed class Hold(GpuRuntime owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                lock (owner._gate)
                {
                    owner._holds--;
                    owner.ReleaseOwnerIfIdleLocked();
                }
            }
        }
    }

    /// <summary>Opens <c>owner.lock</c> exclusively unless this instance has it already. Under <see cref="_gate"/>.</summary>
    private bool OwnLocked()
    {
        if (_owner is not null)
        {
            return true;
        }

        if (_disposed)
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(_root);
            _owner = new FileStream(OwnerFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Gives the store up once nothing in this process needs it: no hold, no install, no lease. Under <see cref="_gate"/>.</summary>
    private void ReleaseOwnerIfIdleLocked()
    {
        if (_owner is not null && _holds == 0 && !_installing && (_leases.Count == 0 || _disposed))
        {
            _owner.Dispose();
            _owner = null;
        }
    }

    private async Task OwnAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + _ownerWait;
        var waiting = false;
        while (true)
        {
            lock (_gate)
            {
                if (OwnLocked())
                {
                    return;
                }
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new GpuRuntimeException(StoreBusy, $"Another Maki process is using {_root}.");
            }

            if (!waiting)
            {
                _logger.LogInformation("Another Maki process is using Intel's GPU runtime folder; waiting for it");
                waiting = true;
            }

            await Task.Delay(OwnerPoll, ct);
        }
    }

    // ---- Versions: candidate, promote, reject, remove ----

    internal void Release(string version)
    {
        lock (_gate)
        {
            var left = _leases.GetValueOrDefault(version) - 1;
            if (left > 0)
            {
                _leases[version] = left;
                return;
            }

            _leases.Remove(version);
            if (_owner is not null && !_disposed)
            {
                SweepLocked();
            }

            ReleaseOwnerIfIdleLocked();
        }
    }

    /// <summary>The candidate passed the GPU probe: it becomes current, and the old current folder goes once nothing runs from it.</summary>
    public bool Promote(string candidate)
    {
        var done = Mutate(store =>
        {
            if (store.Candidate != candidate || !IsComplete(candidate))
            {
                return false;
            }

            if (store.Current is { } old && old != candidate)
            {
                store.Retired.Add(old);
            }

            store.Current = candidate;
            store.Candidate = null;
            return true;
        });
        if (done)
        {
            _logger.LogInformation("Intel's GPU runtime {Version} is now in use", candidate);
        }

        return done;
    }

    /// <summary>
    /// The candidate failed the GPU probe: its folder is deleted and the version is not downloaded again until Intel
    /// publishes a newer one. The current runtime stays in use.
    /// </summary>
    public bool Reject(string candidate)
    {
        var done = Mutate(store =>
        {
            if (store.Candidate != candidate)
            {
                return false;
            }

            store.Candidate = null;
            store.Retired.Add(candidate);
            store.Rejected.Remove(candidate);
            store.Rejected.Add(candidate);
            while (store.Rejected.Count > RejectedKept)
            {
                store.Rejected.RemoveAt(0);
            }

            return true;
        });
        if (done)
        {
            _logger.LogInformation("Intel's GPU runtime {Version} failed the GPU check and was removed", candidate);
        }

        return done;
    }

    /// <summary>
    /// Deletes every downloaded version this code installed. Refused (false, nothing written) while an install runs, a
    /// child runs from one, or another process owns the store. The versions that failed the probe stay remembered.
    /// </summary>
    public bool Remove()
    {
        lock (_gate)
        {
            if (_installing || _leases.Count > 0 || _disposed || !OwnLocked())
            {
                return false;
            }

            try
            {
                MutateLocked(store =>
                {
                    if (store.Current is null && store.Candidate is null)
                    {
                        return false;
                    }

                    foreach (var version in new[] { store.Current, store.Candidate }.OfType<string>())
                    {
                        store.Retired.Add(version);
                    }

                    store.Current = null;
                    store.Candidate = null;
                    return true;
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Could not save {File}: {Error}", StateFile, ex.Message);
                return false;
            }
            finally
            {
                ReleaseOwnerIfIdleLocked();
            }

            _sizes.Clear();
            _problem = null;
            _detail = null;
            _backoffFrom = null;
            _checkedAt = null;
        }

        _logger.LogInformation("Intel's GPU runtime was removed");
        return true;
    }

    /// <summary>Applies a change under the store's ownership; false when it was refused, another process owns the store, or the state could not be saved.</summary>
    private bool Mutate(Func<Store, bool> change)
    {
        lock (_gate)
        {
            if (_disposed || !OwnLocked())
            {
                return false;
            }

            try
            {
                return MutateLocked(change);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Could not save {File}: {Error}", StateFile, ex.Message);
                return false;
            }
            finally
            {
                ReleaseOwnerIfIdleLocked();
            }
        }
    }

    /// <summary>
    /// Reads the state, applies <paramref name="change"/>, saves it when the change says something changed (a failed
    /// save throws and leaves the file as it was), and only then deletes the retired folders nothing runs from, saving
    /// again after. Under <see cref="_gate"/>, owning the store.
    /// </summary>
    private bool MutateLocked(Func<Store, bool> change)
    {
        var store = ReadStore();
        var changed = change(store);
        if (changed)
        {
            WriteJson(StateFile, store);
        }

        if (DeleteRetired(store))
        {
            TryWriteState(store);
        }

        return changed;
    }

    /// <summary>Deletes retired folders nothing runs from. Under <see cref="_gate"/>, owning the store.</summary>
    private void SweepLocked()
    {
        var store = ReadStore();
        if (DeleteRetired(store))
        {
            TryWriteState(store);
        }
    }

    private void TryWriteState(Store store)
    {
        try
        {
            WriteJson(StateFile, store);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not save {File}", StateFile);
        }
    }

    /// <summary>Deletes retired folders nothing runs from; true when the retired list changed. Only versions the state names are ever deleted.</summary>
    private bool DeleteRetired(Store store)
    {
        var changed = false;
        foreach (var version in store.Retired.Distinct(StringComparer.Ordinal).ToList())
        {
            if (_leases.ContainsKey(version))
            {
                continue;
            }

            if (version == store.Current || version == store.Candidate
                || !GpuRuntimeReleases.IsSafeVersion(version) || TryDeleteFolder(VersionFolder(version)))
            {
                store.Retired.RemoveAll(v => v == version);
                _sizes.Remove(version);
                changed = true;
            }
        }

        return changed;
    }

    private bool TryDeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not delete {Folder} yet", folder);
            return false;
        }
    }

    // ---- The installer ----

    private async Task RunInstallAsync(bool force, CancellationToken ct)
    {
        try
        {
            await OwnAsync(ct);
            Directory.CreateDirectory(IntelFolder);
            lock (_gate)
            {
                SweepLocked();
            }

            var (outcome, checkedLatest) = await InstallLatestAsync(force, ct);
            LastOutcome = outcome;
            LastFailure = null;
            lock (_gate)
            {
                _problem = null;
                _detail = null;
                if (checkedLatest)
                {
                    _checkedAt = _now();
                    _backoffFrom = null;
                }
                else
                {
                    _backoffFrom = _now();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            LastOutcome = OutcomeFailed;
            LastFailure = (DownloadFailed, "Maki is shutting down.");
        }
        catch (Exception ex)
        {
            var reason = ex is GpuRuntimeException g ? g.Reason
                : ex is IOException or UnauthorizedAccessException ? UnpackFailed
                : DownloadFailed;
            LastOutcome = OutcomeFailed;
            LastFailure = (reason, ex.Message);
            lock (_gate)
            {
                _problem = reason;
                _detail = ex.Message;
                _backoffFrom = _now();
            }

            _logger.LogWarning("Could not install Intel's GPU runtime ({Reason}): {Detail}", reason, ex.Message);
        }
        finally
        {
            lock (_gate)
            {
                _installing = false;
                _downloading = false;
                _percent = null;
                ReleaseOwnerIfIdleLocked();
            }
        }

        if (LastFailure is null)
        {
            Installed?.Invoke();
        }
    }

    /// <returns>The outcome, and whether Intel's release list was read (or was fresh in the cache) rather than a fallback.</returns>
    private async Task<(string Outcome, bool CheckedLatest)> InstallLatestAsync(bool force, CancellationToken ct)
    {
        var offline = OfflinePackages();
        GpuRuntimeRelease release;
        Dictionary<GpuRuntimePackageKind, string>? local = null;
        LatestRelease? latest = null;
        GpuRuntimeException? unavailable = null;
        try
        {
            latest = await LatestReleaseAsync(force, ct);
        }
        catch (GpuRuntimeException ex) when (offline is not null && ex.Reason == ReleaseUnavailable)
        {
            unavailable = ex;
        }

        if (latest is not null)
        {
            release = latest.Release;
            if (offline is not null && release.Packages.All(p => offline.TryGetValue(p.Kind, out var path) && Path.GetFileName(path) == p.Name))
            {
                local = offline;
            }
            else if (latest.Stale && offline is not null && NewerOffline(offline, release) is { } newer)
            {
                release = newer;
                local = offline;
            }
        }
        else
        {
            release = OfflineRelease(offline!, unavailable);
            local = offline;
        }

        var checkedLatest = latest is { Stale: false };
        var version = release.Version;
        if (IsUpToDate(version, ReadStore()))
        {
            return (OutcomeUpToDate, checkedLatest);
        }

        if (IsComplete(version))
        {
            Register(version);
            return (OutcomeInstalled, checkedLatest);
        }

        var needed = Math.Max(RequiredFreeBytes, release.TotalBytes * FreeSpaceFactor);
        var free = _freeSpace(ExistingAncestor(IntelFolder));
        if (free is { } bytes && bytes < needed)
        {
            throw new GpuRuntimeException(NoSpace,
                $"{bytes / 1048576} MB free at {IntelFolder}, {needed / 1048576} MB needed.");
        }

        lock (_gate)
        {
            _downloading = true;
            _percent = 0;
        }

        _logger.LogInformation("Installing Intel's GPU runtime {Version} ({Megabytes} MB to download)",
            version, local is null ? release.TotalBytes / 1048576 : 0);
        var clock = Stopwatch.StartNew();
        var downloads = Path.Combine(IntelFolder, version + ".download");
        var staging = Path.Combine(IntelFolder, version + ".tmp");
        try
        {
            TryDeleteFolder(downloads);
            Directory.CreateDirectory(downloads);
            var files = new Dictionary<GpuRuntimePackageKind, string>();
            long done = 0;
            foreach (var package in release.Packages)
            {
                var path = Path.Combine(downloads, package.Name);
                if (local is not null)
                {
                    await CopyOfflineAsync(local[package.Kind], package, path, done, release.TotalBytes, ct);
                }
                else
                {
                    await DownloadAsync(package, path, done, release.TotalBytes, ct);
                }

                files[package.Kind] = path;
                done += package.Size;
            }

            var downloaded = clock.Elapsed.TotalSeconds;
            lock (_gate)
            {
                _percent = 100;
            }

            var target = VersionFolder(version);
            await Task.Run(() => Unpack(files, staging, target, ct), ct);
            TryDeleteFolder(downloads);
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }

            Directory.Move(staging, target);
            NativeFiles.FlushDirectory(IntelFolder);
            var size = FolderSize(target);
            lock (_gate)
            {
                _sizes[version] = size;
            }

            Register(version);
            LastReport = new GpuRuntimeInstallReport(version, release.Packages, local is not null, downloaded,
                clock.Elapsed.TotalSeconds - downloaded, size);
            _logger.LogInformation("Intel's GPU runtime {Version} installed: {Megabytes} MB on disk in {Seconds:F0} s",
                version, size / 1048576, clock.Elapsed.TotalSeconds);
            return (OutcomeInstalled, checkedLatest);
        }
        finally
        {
            TryDeleteFolder(downloads);
            TryDeleteFolder(staging);
        }
    }

    /// <summary>
    /// Nothing to install: the version failed the probe before, or the current or waiting runtime is complete and at
    /// least as new (so an older release, such as a stale cached answer, never replaces a newer one).
    /// </summary>
    private bool IsUpToDate(string version, Store store) =>
        store.Rejected.Contains(version)
        || store.Current is { } current && AtMost(version, current) && IsComplete(current)
        || store.Candidate is { } candidate && AtMost(version, candidate) && IsComplete(candidate);

    private static bool AtMost(string version, string other) =>
        version == other || GpuRuntimeReleases.Compare(version, other) is <= 0;

    /// <summary>The offline packages, with their <c>SHA256SUMS</c>, when they are newer than a stale cached release.</summary>
    private GpuRuntimeRelease? NewerOffline(Dictionary<GpuRuntimePackageKind, string> offline, GpuRuntimeRelease stale)
    {
        if (!File.Exists(Path.Combine(OfflineFolder, SumsFileName)))
        {
            return null;
        }

        try
        {
            var release = OfflineRelease(offline, null);
            return GpuRuntimeReleases.Compare(release.Version, stale.Version) is > 0 ? release : null;
        }
        catch (Exception ex) when (ex is GpuRuntimeException or IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation("The offline GPU runtime packages were not used: {Error}", ex.Message);
            return null;
        }
    }

    /// <summary>The first install becomes current; a later one waits beside it as the candidate, replacing an older candidate. A failed save fails the install.</summary>
    private void Register(string version)
    {
        lock (_gate)
        {
            try
            {
                MutateLocked(store =>
                {
                    if (store.Current is null || !IsComplete(store.Current))
                    {
                        if (store.Current is { } broken && broken != version)
                        {
                            store.Retired.Add(broken);
                        }

                        store.Current = version;
                        if (store.Candidate == version)
                        {
                            store.Candidate = null;
                        }
                    }
                    else if (store.Current != version)
                    {
                        if (store.Candidate is { } old && old != version)
                        {
                            store.Retired.Add(old);
                        }

                        store.Candidate = version;
                    }

                    return true;
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new GpuRuntimeException(UnpackFailed, $"{version} was unpacked but {StateFile} could not be saved: {ex.Message}", ex);
            }
        }
    }

    private async Task DownloadAsync(GpuRuntimePackage package, string path, long before, long total, CancellationToken ct)
    {
        if (!GpuRuntimeReleases.IsDownloadUrl(package.Url,
                package.Kind is GpuRuntimePackageKind.IgcCore or GpuRuntimePackageKind.IgcOpenCl
                    ? GpuRuntimeReleases.CompilerDownloads
                    : GpuRuntimeReleases.ComputeRuntimeDownloads))
        {
            throw new GpuRuntimeException(DownloadFailed, $"{package.Name} is listed at an unexpected address.");
        }

        var client = _http?.CreateClient(HttpClientName)
            ?? throw new GpuRuntimeException(DownloadFailed, "This build cannot download the runtime.");
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            stall.CancelAfter(_stallTimeout);
            using var response = await client.GetAsync(new Uri(package.Url), HttpCompletionOption.ResponseHeadersRead, stall.Token);
            response.EnsureSuccessStatusCode();
            GpuRuntimeReleases.CheckLanding(response, package.Url);
            if (response.Content.Headers.ContentLength is { } length && length > package.Size)
            {
                throw new GpuRuntimeException(Checksum, $"{package.Name} is {length} bytes; Intel lists {package.Size}.");
            }

            await using var source = await response.Content.ReadAsStreamAsync(stall.Token);
            await ReceiveAsync(source, package, path, before, total, stall, ct);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new GpuRuntimeException(DownloadFailed, $"{package.Url} stopped sending data.", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new GpuRuntimeException(DownloadFailed, $"{package.Url}: {ex.Message}", ex);
        }
    }

    /// <summary>Copies an offline package into private staging while hashing it, so what is unpacked is exactly what was checked.</summary>
    private async Task CopyOfflineAsync(string source, GpuRuntimePackage package, string path, long before, long total, CancellationToken ct)
    {
        await using var file = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        await ReceiveAsync(file, package, path, before, total, null, ct);
    }

    /// <summary>
    /// Writes <paramref name="source"/> to <paramref name="path"/>, hashing it on the way. More bytes than the package's
    /// size stop it at once, and a size or hash that differs from the one published is a <see cref="Checksum"/>
    /// failure; either way the partial file is deleted.
    /// </summary>
    private async Task ReceiveAsync(
        Stream source, GpuRuntimePackage package, string path, long before, long total, CancellationTokenSource? stall, CancellationToken ct)
    {
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long read = 0;
            await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                var buffer = new byte[81920];
                while (true)
                {
                    stall?.CancelAfter(_stallTimeout);
                    var n = await source.ReadAsync(buffer, stall?.Token ?? ct);
                    if (n == 0)
                    {
                        break;
                    }

                    read += n;
                    if (read > package.Size)
                    {
                        throw new GpuRuntimeException(Checksum, $"{package.Name} is longer than the {package.Size} bytes published for it.");
                    }

                    hash.AppendData(buffer, 0, n);
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                    if (total > 0)
                    {
                        var percent = (int)Math.Min(99, (before + read) * 100 / total);
                        lock (_gate)
                        {
                            _percent = percent;
                        }
                    }
                }
            }

            var sha = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (read != package.Size || sha != package.Sha256)
            {
                throw new GpuRuntimeException(Checksum,
                    $"{package.Name}: {read} bytes with SHA-256 {sha}, expected {package.Size} bytes with {package.Sha256}.");
            }
        }
        catch
        {
            TryDeleteFile(path);
            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // ---- Unpacking (7.7.2) ----

    /// <summary>A library written to <c>lib/</c>: its role (every role in <see cref="RequiredRoles"/> must be found once), the name it is loaded by, and an optional link to it.</summary>
    internal sealed record LibraryTarget(string Role, string Name, string? Link = null);

    internal static readonly string[] RequiredRoles = ["driver", "gmm", "igc", "iga64", "fcl", "opencl-clang", "igc-clang"];

    [GeneratedRegex(@"^usr/(?:local/)?lib(?:64)?(?:/x86_64-linux-gnu)?(?:/intel-opencl)?/(?<file>[^/]+)$")]
    private static partial Regex LibraryPath();

    [GeneratedRegex(@"^libigdgmm\.so\.(?<major>[0-9]+)\.[0-9][0-9.]*$")]
    private static partial Regex GmmFile();

    [GeneratedRegex(@"^lib(?<name>igc|iga64|igdfcl)\.so\.(?<major>[0-9]+)\.[0-9][0-9A-Za-z.+_-]*$")]
    private static partial Regex CompilerFile();

    [GeneratedRegex(@"^libopencl-clang[0-9]*\.so\.[0-9][0-9.]*$")]
    private static partial Regex OpenClClangFile();

    [GeneratedRegex(@"^libigc-clang\.so(?<suffix>\.[0-9][0-9A-Za-z.]*)?$")]
    private static partial Regex IgcClangFile();

    [GeneratedRegex(@"^usr/share/doc/[^/]+/copyright$")]
    private static partial Regex CopyrightPath();

    [GeneratedRegex(@"^usr/(?:local/)?lib/igc[0-9]*/NOTICES\.txt$")]
    private static partial Regex NoticesPath();

    /// <summary>
    /// Which library a package entry is, by pattern, so a new release with new version numbers in its file names keeps
    /// working. The whole entry name is matched; it is never joined onto a path. The name written is the one other
    /// libraries load it by (<c>libigc.so.2</c> for <c>libigc.so.2.43.9+1794319455</c>).
    /// </summary>
    internal static LibraryTarget? LibraryFor(GpuRuntimePackageKind kind, string entry)
    {
        var path = LibraryPath().Match(entry);
        if (!path.Success)
        {
            return null;
        }

        var file = path.Groups["file"].Value;
        switch (kind)
        {
            case GpuRuntimePackageKind.OpenClIcd:
                return file == DriverName ? new LibraryTarget("driver", DriverName) : null;
            case GpuRuntimePackageKind.Gmm:
                return GmmFile().Match(file) is { Success: true } gmm
                    ? new LibraryTarget("gmm", $"libigdgmm.so.{gmm.Groups["major"].Value}")
                    : null;
            case GpuRuntimePackageKind.IgcCore:
            case GpuRuntimePackageKind.IgcOpenCl:
                if (CompilerFile().Match(file) is { Success: true } compiler)
                {
                    var name = compiler.Groups["name"].Value;
                    var expected = name == "igdfcl" ? GpuRuntimePackageKind.IgcOpenCl : GpuRuntimePackageKind.IgcCore;
                    return kind == expected
                        ? new LibraryTarget(name == "igdfcl" ? "fcl" : name, $"lib{name}.so.{compiler.Groups["major"].Value}")
                        : null;
                }

                if (kind == GpuRuntimePackageKind.IgcOpenCl && OpenClClangFile().IsMatch(file))
                {
                    return new LibraryTarget("opencl-clang", file);
                }

                if (kind == GpuRuntimePackageKind.IgcOpenCl && IgcClangFile().Match(file) is { Success: true } clang)
                {
                    var suffix = clang.Groups["suffix"].Value;
                    return new LibraryTarget("igc-clang", "libigc-clang.so", suffix.Length > 0 ? "libigc-clang.so" + suffix : null);
                }

                return null;
            default:
                return null;
        }
    }

    internal static string? LicenseFor(GpuRuntimePackageKind kind, string entry)
    {
        var prefix = kind switch
        {
            GpuRuntimePackageKind.OpenClIcd => "intel-opencl-icd",
            GpuRuntimePackageKind.Gmm => "libigdgmm",
            GpuRuntimePackageKind.IgcCore => "intel-igc-core",
            _ => "intel-igc-opencl",
        };
        return CopyrightPath().IsMatch(entry) ? $"{prefix}.copyright"
            : NoticesPath().IsMatch(entry) ? $"{prefix}.NOTICES.txt"
            : null;
    }

    /// <summary>What <c>INSTALLATION_COMPLETE</c> holds: every library's size, and the links beside them.</summary>
    internal sealed class Marker
    {
        public Dictionary<string, long> Files { get; set; } = new(StringComparer.Ordinal);
        public List<string> Links { get; set; } = [];
    }

    /// <summary>
    /// Unpacks the libraries the patterns name into <paramref name="staging"/>, then the <c>.icd</c>, then the marker,
    /// each flushed to disk, and the folders after them. Every required library must be there, once, or nothing is
    /// installed. The <c>.icd</c> names the driver where it will be once <paramref name="staging"/> is renamed to
    /// <paramref name="target"/>. A link that cannot be made (a share without symlinks) is written as a second copy.
    /// </summary>
    /// <param name="createLink">Makes a symbolic link (path, target); a test seam.</param>
    internal static void Unpack(
        IReadOnlyDictionary<GpuRuntimePackageKind, string> packages, string staging, string target, CancellationToken ct = default,
        Action<string, string>? createLink = null)
    {
        if (Directory.Exists(staging))
        {
            Directory.Delete(staging, recursive: true);
        }

        var lib = Path.Combine(staging, "lib");
        var licenses = Path.Combine(staging, "licenses");
        Directory.CreateDirectory(lib);
        Directory.CreateDirectory(licenses);
        var roles = new HashSet<string>(StringComparer.Ordinal);
        var written = new HashSet<string>(StringComparer.Ordinal);
        var links = new List<(string Link, string Target)>();
        try
        {
            foreach (var (kind, package) in packages.OrderBy(p => p.Key))
            {
                DebArchive.Extract(package, entry =>
                {
                    if (LibraryFor(kind, entry) is { } library)
                    {
                        if (!roles.Add(library.Role) || !written.Add(library.Name))
                        {
                            throw new GpuRuntimeException(UnpackFailed,
                                $"{Path.GetFileName(package)} holds a second {library.Role} library ({entry}).");
                        }

                        if (library.Link is { } link)
                        {
                            links.Add((link, library.Name));
                        }

                        return Path.Combine(lib, library.Name);
                    }

                    return LicenseFor(kind, entry) is { } license && written.Add("licenses/" + license)
                        ? Path.Combine(licenses, license)
                        : null;
                }, ct);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or ZstdSharp.ZstdException or IOException)
        {
            throw new GpuRuntimeException(UnpackFailed, $"A package could not be unpacked: {ex.Message}", ex);
        }

        var missing = RequiredRoles.Where(r => !roles.Contains(r)).ToList();
        if (missing.Count > 0)
        {
            throw new GpuRuntimeException(UnpackFailed, $"The packages lack {string.Join(", ", missing)}.");
        }

        var marker = new Marker();
        foreach (var (link, linkTarget) in links)
        {
            var path = Path.Combine(lib, link);
            try
            {
                (createLink ?? ((p, t) => File.CreateSymbolicLink(p, t)))(path, linkTarget);
                marker.Links.Add("lib/" + link);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try
                {
                    TryDeleteFile(path);
                    using var from = new FileStream(Path.Combine(lib, linkTarget), FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var to = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    from.CopyTo(to);
                    to.Flush(flushToDisk: true);
                }
                catch (Exception copy) when (copy is IOException or UnauthorizedAccessException)
                {
                    throw new GpuRuntimeException(UnpackFailed, $"{link} could not be written as a link ({ex.Message}) or a copy ({copy.Message}).", copy);
                }
            }
        }

        foreach (var file in new DirectoryInfo(lib).EnumerateFiles().Where(f => f.LinkTarget is null))
        {
            marker.Files["lib/" + file.Name] = file.Length;
        }

        var vendors = Path.Combine(staging, "vendors");
        Directory.CreateDirectory(vendors);
        WriteDurably(Path.Combine(vendors, "intel.icd"),
            System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(Path.Combine(target, "lib", DriverName)) + "\n"));
        foreach (var folder in new[] { lib, licenses, vendors })
        {
            NativeFiles.FlushDirectory(folder);
        }

        WriteDurably(Path.Combine(staging, MarkerName), JsonSerializer.SerializeToUtf8Bytes(marker, Json));
        NativeFiles.FlushDirectory(staging);
    }

    private static void WriteDurably(string path, byte[] data)
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        file.Write(data);
        file.Flush(flushToDisk: true);
    }

    // ---- Discovery cache and the offline folder ----

    private sealed class ReleaseCache
    {
        public DateTimeOffset? CheckedAt { get; set; }
        public GpuRuntimeRelease? Release { get; set; }
        public DateTimeOffset? RetryAfter { get; set; }
        public string? Failure { get; set; }
        public string? FailureReason { get; set; }
        public bool RateLimited { get; set; }
    }

    /// <param name="Stale">Older than a day: the lookup failed and this is the last answer.</param>
    internal sealed record LatestRelease(GpuRuntimeRelease Release, bool Stale);

    /// <summary>
    /// Intel's latest release, from <c>release.json</c> when it was asked for in the last 24 hours (and still passes the
    /// checks a fresh answer does). A failure backs off 15 minutes, or until GitHub's rate limit resets (which a forced
    /// install respects too), and keeps its reason. Meanwhile an older answer is used for an unreadable list, never for a
    /// <see cref="Checksum"/> failure: Intel's sums disagreeing with GitHub's digests stops the install.
    /// </summary>
    internal async Task<LatestRelease> LatestReleaseAsync(bool force, CancellationToken ct)
    {
        var cache = Read<ReleaseCache>(ReleaseFile) ?? new ReleaseCache();
        if (cache.Release is not null && !GpuRuntimeReleases.IsValid(cache.Release))
        {
            _logger.LogDebug("Ignoring {File}: its release does not pass the checks", ReleaseFile);
            cache.Release = null;
            cache.CheckedAt = null;
        }

        var now = _now();
        if (cache.Release is { } fresh && cache.CheckedAt is { } at && now - at < ReleaseCacheFor && at <= now)
        {
            return new LatestRelease(fresh, false);
        }

        if (cache.RetryAfter is { } retry && retry > now && (!force || cache.RateLimited))
        {
            return Fallback(cache, cache.FailureReason ?? ReleaseUnavailable,
                $"Intel's release list could not be read ({cache.Failure}); trying again after {retry:u}.", null);
        }

        var client = _http?.CreateClient(HttpClientName)
            ?? throw new GpuRuntimeException(ReleaseUnavailable, "This build cannot download the runtime.");
        try
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(_stallTimeout);
            var release = await GpuRuntimeReleases.DiscoverAsync(client, _now, stall.Token);
            TryWriteJson(ReleaseFile, new ReleaseCache { CheckedAt = now, Release = release });
            return new LatestRelease(release, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var reason = ex is GpuRuntimeException { Reason: Checksum } ? Checksum : ReleaseUnavailable;
            var retryAt = now + RetryAfterFailure;
            var rateLimited = ex is GpuRuntimeException { RetryAt: { } reset } && reset > retryAt;
            if (rateLimited)
            {
                retryAt = ((GpuRuntimeException)ex).RetryAt!.Value;
            }

            TryWriteJson(ReleaseFile, new ReleaseCache
            {
                CheckedAt = cache.CheckedAt, Release = cache.Release, RetryAfter = retryAt, Failure = ex.Message, FailureReason = reason,
                RateLimited = rateLimited,
            });
            return Fallback(cache, reason, reason == Checksum ? ex.Message : $"Intel's release list could not be read: {ex.Message}", ex);
        }
    }

    private LatestRelease Fallback(ReleaseCache cache, string reason, string message, Exception? inner)
    {
        if (reason != Checksum && cache.Release is { } stale)
        {
            _logger.LogInformation("Could not ask GitHub for Intel's latest GPU runtime ({Error}); using {Version}", message, stale.Version);
            return new LatestRelease(stale, true);
        }

        throw new GpuRuntimeException(reason, message, inner);
    }

    /// <summary>The four packages in the offline folder, one per pattern, or null when any is missing or doubled.</summary>
    internal Dictionary<GpuRuntimePackageKind, string>? OfflinePackages()
    {
        try
        {
            if (!Directory.Exists(OfflineFolder))
            {
                return null;
            }

            var found = Directory.GetFiles(OfflineFolder, "*.deb")
                .Select(f => (Path: f, Kind: GpuRuntimeReleases.KindOf(Path.GetFileName(f))))
                .Where(f => f.Kind is not null)
                .GroupBy(f => f.Kind!.Value)
                .ToList();
            return found.Count == 4 && found.All(g => g.Count() == 1)
                ? found.ToDictionary(g => g.Key, g => g.Single().Path)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The offline folder's packages when Intel's release list cannot be read: accepted only with a <c>SHA256SUMS</c>
    /// file beside them that lists each of the four (Intel's own <c>ww*.sum</c> lines and the compiler release's sums
    /// pasted together will do).
    /// </summary>
    private GpuRuntimeRelease OfflineRelease(Dictionary<GpuRuntimePackageKind, string> files, GpuRuntimeException? discoveryFailure)
    {
        var sumsFile = Path.Combine(OfflineFolder, SumsFileName);
        if (!File.Exists(sumsFile))
        {
            throw new GpuRuntimeException(Checksum,
                $"Intel's release list could not be read ({discoveryFailure?.Message}), and {OfflineFolder} has no {SumsFileName} to check its packages against.",
                discoveryFailure);
        }

        var sums = GpuRuntimeReleases.ParseSums(File.ReadAllText(sumsFile));
        var packages = new List<GpuRuntimePackage>();
        foreach (var (kind, path) in files.OrderBy(f => f.Key))
        {
            var name = Path.GetFileName(path);
            if (!sums.TryGetValue(name, out var sha))
            {
                throw new GpuRuntimeException(Checksum, $"{SumsFileName} has no line for {name}.");
            }

            packages.Add(new GpuRuntimePackage(kind, name, path, new FileInfo(path).Length, sha, SumsFileName));
        }

        var version = GpuRuntimeReleases.VersionFromFiles(
            Path.GetFileName(files[GpuRuntimePackageKind.OpenClIcd]), Path.GetFileName(files[GpuRuntimePackageKind.IgcCore]))
            ?? throw new GpuRuntimeException(UnpackFailed, "The offline packages' names carry no usable version.");
        var dash = version.IndexOf("-igc", StringComparison.Ordinal);
        return new GpuRuntimeRelease(version, version[..dash], version[(dash + 4)..], packages);
    }

    // ---- The state file ----

    internal sealed class Store
    {
        public string? Current { get; set; }
        public string? Candidate { get; set; }
        public List<string> Rejected { get; set; } = [];
        public List<string> Retired { get; set; } = [];
    }

    internal Store ReadStore() => Read<Store>(StateFile) ?? new Store();

    private T? Read<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogDebug(ex, "Could not read {Path}", path);
            return null;
        }
    }

    /// <summary>Writes through a temp file of its own, flushed to disk, then renamed over <paramref name="path"/>. Throws when it cannot.</summary>
    private void WriteJson<T>(string path, T value)
    {
        WriteHook?.Invoke(path);
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            WriteDurably(temp, JsonSerializer.SerializeToUtf8Bytes(value, Json));
            File.Move(temp, path, overwrite: true);
            NativeFiles.FlushDirectory(folder);
        }
        catch
        {
            TryDeleteFile(temp);
            throw;
        }
    }

    private void TryWriteJson<T>(string path, T value)
    {
        try
        {
            WriteJson(path, value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not write {Path}", path);
        }
    }

    private static string ExistingAncestor(string path)
    {
        var current = path;
        while (!Directory.Exists(current) && Path.GetDirectoryName(current) is { } parent)
        {
            current = parent;
        }

        return current;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ReleaseOwnerIfIdleLocked();
        }

        _shutdown.Cancel();
        _shutdown.Dispose();
    }
}
