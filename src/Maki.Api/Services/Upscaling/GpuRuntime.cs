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
/// <param name="Percent">Bytes received over the release's total while installing.</param>
/// <param name="Version">The runtime in use when installed.</param>
/// <param name="Bytes">Its size on disk, for a download or a folder.</param>
/// <param name="Problem">A reason code such as <see cref="GpuRuntime.NoSpace"/>, only when not installed.</param>
/// <param name="Candidate">A newer download waiting for the GPU probe.</param>
public sealed record GpuRuntimeSnapshot(
    string State, int? Percent, string? Version, long? Bytes, string? Source, string? Problem, string? Detail, string? Candidate);

/// <summary>How the last install went, for <c>--upscale-check runtime</c>.</summary>
public sealed record GpuRuntimeInstallReport(
    string Version, IReadOnlyList<GpuRuntimePackage> Packages, bool Offline, double DownloadSeconds, double UnpackSeconds, long Bytes);

public sealed class GpuRuntimeException(string reason, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Reason { get; } = reason;

    public DateTimeOffset? RetryAt { get; init; }
}

/// <summary>
/// Intel's OpenCL runtime for the GPU engine, which is too big for the image and is fetched from Intel's GitHub releases
/// when a GPU would be used. It tracks Intel's latest compute-runtime release: integrity comes from the SHA-256 values
/// Intel publishes with each release, every file is hashed while written and checked before anything is unpacked.
///
/// <para>
/// Layout: <c>{ConfigDir}/gpu-runtime/intel/&lt;version&gt;/</c> holds <c>lib/</c>, <c>vendors/intel.icd</c>,
/// <c>licenses/</c> and <c>INSTALLATION_COMPLETE</c>, written last. <c>intel/state.json</c> records the version in use
/// (current), at most one newer one waiting for the GPU probe (candidate, which <see cref="Promote"/> or
/// <see cref="Reject"/> settles), the versions that failed the probe, and old folders waiting until nothing runs from
/// them. A folder the state does not name is never deleted.
/// </para>
///
/// <para>
/// Nothing here runs at startup or loads a library. The install is one task on its own token for every waiter,
/// cancelled only by shutdown, with a lock file against a second Maki process and a 15-minute back-off after a failure
/// that <see cref="TryAgain"/> skips.
/// </para>
/// </summary>
public sealed partial class GpuRuntime : IDisposable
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

    /// <summary>The download (about 112 MB) and the unpacked runtime (about 430 MB), with room to spare.</summary>
    public const long RequiredFreeBytes = 700L * 1024 * 1024;

    internal static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan ReleaseCacheFor = TimeSpan.FromHours(24);
    private static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LockWait = TimeSpan.FromMinutes(30);
    private const int RejectedKept = 10;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _root;
    private readonly IHttpClientFactory? _http;
    private readonly ILogger _logger;
    private readonly string? _folderVariable;
    private readonly string _systemVendors;
    private readonly Func<string, long?> _freeSpace;
    private readonly TimeSpan _stallTimeout;
    private readonly Func<DateTimeOffset> _now;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<string, int> _leases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _sizes = new(StringComparer.Ordinal);
    private Task? _install;
    private bool _installing;
    private int? _percent;
    private string? _problem;
    private string? _detail;
    private DateTimeOffset? _failedAt;

    public GpuRuntime(AppPaths paths, IHttpClientFactory http, ILogger<GpuRuntime> logger)
        : this(Path.Combine(paths.ConfigDir, FolderName), http, logger,
            System.Environment.GetEnvironmentVariable(RuntimeDirVariable))
    {
    }

    /// <param name="root"><c>{ConfigDir}/gpu-runtime</c>.</param>
    /// <param name="folderVariable">The <see cref="RuntimeDirVariable"/> value.</param>
    /// <param name="systemVendors">Stands in for <see cref="SystemVendorsFolder"/>.</param>
    /// <param name="freeSpace">Free bytes at a folder; <see cref="DiskSpace.AvailableFor"/> when null.</param>
    internal GpuRuntime(
        string root, IHttpClientFactory? http, ILogger logger, string? folderVariable, string? systemVendors = null,
        Func<string, long?>? freeSpace = null, TimeSpan? stallTimeout = null, Func<DateTimeOffset>? now = null)
    {
        _root = root;
        _http = http;
        _logger = logger;
        _folderVariable = string.IsNullOrWhiteSpace(folderVariable) ? null : folderVariable;
        _systemVendors = systemVendors ?? SystemVendorsFolder;
        _freeSpace = freeSpace ?? DiskSpace.AvailableFor;
        _stallTimeout = stallTimeout ?? DefaultStallTimeout;
        _now = now ?? (static () => DateTimeOffset.UtcNow);
    }

    internal string Root => _root;
    internal string IntelFolder => Path.Combine(_root, "intel");
    internal string OfflineFolder => Path.Combine(_root, "offline");
    internal string ReleaseFile => Path.Combine(_root, "release.json");
    private string StateFile => Path.Combine(IntelFolder, "state.json");

    internal string VersionFolder(string version) => Path.Combine(IntelFolder, version);

    /// <summary>The last install's figures. The <c>--upscale-check runtime</c> command prints them.</summary>
    internal GpuRuntimeInstallReport? LastReport { get; private set; }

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
    /// Starts an install when <see cref="ShouldInstall"/> holds for these settings and GPUs and no back-off is running.
    /// Returns at once; the install runs on its own. Phase 5b calls this when settings are saved and when a page picks
    /// an engine.
    /// </summary>
    public bool RequestInstall(UpscaleOptions options, IReadOnlyList<IntelGpu> gpus)
    {
        if (!ShouldInstall(options.Enabled, options.Device, gpus, System.Environment.GetEnvironmentVariable(GpuVariable),
                RuntimeInformation.ProcessArchitecture, OperatingSystem.IsLinux(), _folderVariable is not null, Resolve()?.Source))
        {
            return false;
        }

        return Start(force: false) is not null;
    }

    /// <summary>Installs or updates now, skipping the back-off.</summary>
    public Task TryAgain() => Start(force: true) ?? Task.CompletedTask;

    /// <summary>Waits for an install, starting one unless a back-off is running (or <paramref name="force"/>).</summary>
    public Task InstallAsync(bool force, CancellationToken ct = default) =>
        (Start(force) ?? Task.CompletedTask).WaitAsync(ct);

    private Task? Start(bool force)
    {
        lock (_gate)
        {
            if (_install is { IsCompleted: false })
            {
                return _install;
            }

            if (!force && _failedAt is { } failed && _now() - failed < RetryAfterFailure)
            {
                return null;
            }

            _installing = true;
            _percent = 0;
            _install = Task.Run(() => RunInstallAsync(force, _shutdown.Token));
            return _install;
        }
    }

    // ---- Resolve (7.7.3) ----

    /// <summary>
    /// The runtime real work uses: <see cref="RuntimeDirVariable"/> when set (that folder or nothing), else a system
    /// Intel driver, else the current download when its folder is complete, else null (<see cref="NoRuntime"/>).
    /// A candidate is never returned here; <see cref="ResolveCandidate"/> is for the probe.
    /// </summary>
    public GpuRuntimeResolved? Resolve()
    {
        if (_folderVariable is { } folder)
        {
            return FromFolder(folder);
        }

        if (FromSystem() is { } system)
        {
            return system;
        }

        var current = ReadStore().Current;
        return current is not null ? FromDownload(current) : null;
    }

    /// <summary>The newer download waiting for the GPU probe, or null.</summary>
    public GpuRuntimeResolved? ResolveCandidate() => ReadStore().Candidate is { } candidate ? FromDownload(candidate) : null;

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
        try
        {
            if (!Directory.Exists(_systemVendors))
            {
                return null;
            }

            foreach (var icd in Directory.GetFiles(_systemVendors, "*.icd").Order(StringComparer.Ordinal))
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
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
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

    /// <summary>Writes <c>intel.icd</c> naming <paramref name="driver"/> by its absolute path, when it says anything else, so a moved config dir still works.</summary>
    private string? WriteIcd(string vendors, string driver)
    {
        try
        {
            var icd = Path.Combine(vendors, "intel.icd");
            var line = Path.GetFullPath(driver) + "\n";
            if (!File.Exists(icd) || File.ReadAllText(icd) != line)
            {
                Directory.CreateDirectory(vendors);
                File.WriteAllText(icd, line);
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

    internal bool IsComplete(string version) =>
        GpuRuntimeReleases.IsSafeVersion(version)
        && File.Exists(Path.Combine(VersionFolder(version), MarkerName))
        && File.Exists(Path.Combine(VersionFolder(version), "lib", DriverName));

    // ---- Snapshot (7.7.5) ----

    /// <param name="needed">Whether a GPU would be used, which tells <c>missing</c> from <c>notNeeded</c>.</param>
    public GpuRuntimeSnapshot Snapshot(bool needed = true)
    {
        var candidate = ReadStore().Candidate;
        lock (_gate)
        {
            if (_installing)
            {
                return new GpuRuntimeSnapshot("installing", _percent, null, null, null, null, null, candidate);
            }
        }

        if (Resolve() is { } resolved)
        {
            long? bytes = resolved.Version is { } v ? SizeOf(v) : resolved.LibraryFolder is { } lib ? FolderSize(lib) : null;
            return new GpuRuntimeSnapshot("installed", null, resolved.Version, bytes, resolved.Source, null, null, candidate);
        }

        lock (_gate)
        {
            return _problem is not null
                ? new GpuRuntimeSnapshot("failed", null, null, null, null, _problem, _detail, candidate)
                : new GpuRuntimeSnapshot(needed ? "missing" : "notNeeded", null, null, null, null, null, null, candidate);
        }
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

    // ---- Versions: candidate, promote, reject, remove ----

    /// <summary>Holds a downloaded runtime's folder while a child runs from it, so a promotion or removal does not delete it under the child.</summary>
    public IDisposable Use(GpuRuntimeResolved runtime)
    {
        if (runtime.Version is not { } version)
        {
            return new Lease(null, null);
        }

        lock (_gate)
        {
            _leases[version] = _leases.GetValueOrDefault(version) + 1;
        }

        return new Lease(this, version);
    }

    private void Release(string version)
    {
        bool last;
        lock (_gate)
        {
            var left = _leases.GetValueOrDefault(version) - 1;
            last = left <= 0;
            if (last)
            {
                _leases.Remove(version);
            }
            else
            {
                _leases[version] = left;
            }
        }

        if (last)
        {
            MutateStore(store => DeleteRetired(store));
        }
    }

    /// <summary>The candidate passed the GPU probe: it becomes current, and the old current folder goes once nothing runs from it.</summary>
    public bool Promote(string candidate) => MutateStore(store =>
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
        DeleteRetired(store);
        _logger.LogInformation("Intel's GPU runtime {Version} is now in use", candidate);
        return true;
    });

    /// <summary>
    /// The candidate failed the GPU probe: its folder is deleted and the version is not downloaded again until Intel
    /// publishes a newer one. The current runtime stays in use.
    /// </summary>
    public bool Reject(string candidate) => MutateStore(store =>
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

        DeleteRetired(store);
        _logger.LogInformation("Intel's GPU runtime {Version} failed the GPU check and was removed", candidate);
        return true;
    });

    /// <summary>
    /// Deletes every downloaded version this code installed. Refused (false) while an install runs or a child runs
    /// from one. The versions that failed the probe stay remembered.
    /// </summary>
    public bool Remove()
    {
        lock (_gate)
        {
            if (_installing || _leases.Count > 0)
            {
                return false;
            }
        }

        MutateStore(store =>
        {
            foreach (var version in new[] { store.Current, store.Candidate }.OfType<string>())
            {
                store.Retired.Add(version);
            }

            store.Current = null;
            store.Candidate = null;
            DeleteRetired(store);
            return true;
        });
        lock (_gate)
        {
            _sizes.Clear();
            _problem = null;
            _detail = null;
            _failedAt = null;
        }

        _logger.LogInformation("Intel's GPU runtime was removed");
        return true;
    }

    /// <summary>Deletes retired folders nothing runs from. Only versions the state names are ever deleted.</summary>
    private void DeleteRetired(Store store)
    {
        foreach (var version in store.Retired.Distinct(StringComparer.Ordinal).ToList())
        {
            bool leased;
            lock (_gate)
            {
                leased = _leases.ContainsKey(version);
            }

            if (leased || version == store.Current || version == store.Candidate)
            {
                if (!leased)
                {
                    store.Retired.RemoveAll(v => v == version);
                }

                continue;
            }

            if (!GpuRuntimeReleases.IsSafeVersion(version) || TryDeleteFolder(VersionFolder(version)))
            {
                store.Retired.RemoveAll(v => v == version);
                lock (_gate)
                {
                    _sizes.Remove(version);
                }
            }
        }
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
            Directory.CreateDirectory(IntelFolder);
            await using (await LockAsync(ct))
            {
                MutateStore(store => DeleteRetired(store));
                await InstallLatestAsync(force, ct);
            }

            lock (_gate)
            {
                _problem = null;
                _detail = null;
                _failedAt = null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            var reason = ex is GpuRuntimeException g ? g.Reason
                : ex is IOException or UnauthorizedAccessException ? UnpackFailed
                : DownloadFailed;
            lock (_gate)
            {
                _problem = reason;
                _detail = ex.Message;
                _failedAt = _now();
            }

            _logger.LogWarning("Could not install Intel's GPU runtime ({Reason}): {Detail}", reason, ex.Message);
        }
        finally
        {
            lock (_gate)
            {
                _installing = false;
                _percent = null;
            }
        }
    }

    private async Task InstallLatestAsync(bool force, CancellationToken ct)
    {
        var offline = OfflinePackages();
        GpuRuntimeRelease release;
        Dictionary<GpuRuntimePackageKind, string>? local = null;
        GpuRuntimeException? discoveryFailure = null;
        GpuRuntimeRelease? latest;
        try
        {
            latest = await LatestReleaseAsync(force, ct);
        }
        catch (GpuRuntimeException ex) when (offline is not null)
        {
            latest = null;
            discoveryFailure = ex;
        }

        if (latest is not null)
        {
            release = latest;
            if (offline is not null && release.Packages.All(p => offline.TryGetValue(p.Kind, out var path) && Path.GetFileName(path) == p.Name))
            {
                local = offline;
            }
        }
        else
        {
            release = OfflineRelease(offline!, discoveryFailure);
            local = offline;
        }

        var store = ReadStore();
        var version = release.Version;
        if (store.Rejected.Contains(version) || store.Current == version && IsComplete(version)
            || store.Candidate == version && IsComplete(version))
        {
            return;
        }

        if (IsComplete(version))
        {
            Register(version);
            return;
        }

        var free = _freeSpace(ExistingAncestor(IntelFolder));
        if (free is { } bytes && bytes < RequiredFreeBytes)
        {
            throw new GpuRuntimeException(NoSpace,
                $"{bytes / 1048576} MB free at {IntelFolder}, {RequiredFreeBytes / 1048576} MB needed.");
        }

        _logger.LogInformation("Installing Intel's GPU runtime {Version} ({Megabytes} MB to download)",
            version, local is null ? release.TotalBytes / 1048576 : 0);
        var clock = Stopwatch.StartNew();
        var downloads = Path.Combine(IntelFolder, version + ".download");
        var staging = Path.Combine(IntelFolder, version + ".tmp");
        try
        {
            var files = new Dictionary<GpuRuntimePackageKind, string>();
            long done = 0;
            foreach (var package in release.Packages)
            {
                if (local is not null)
                {
                    var path = local[package.Kind];
                    var sha = await HashFileAsync(path, ct);
                    if (sha != package.Sha256)
                    {
                        throw new GpuRuntimeException(Checksum, $"{path} has SHA-256 {sha}, expected {package.Sha256}.");
                    }

                    files[package.Kind] = path;
                }
                else
                {
                    Directory.CreateDirectory(downloads);
                    var path = Path.Combine(downloads, package.Name);
                    await DownloadAsync(package, path, done, release.TotalBytes, ct);
                    files[package.Kind] = path;
                }

                done += package.Size;
            }

            var downloaded = clock.Elapsed.TotalSeconds;
            lock (_gate)
            {
                _percent = 100;
            }

            var target = VersionFolder(version);
            await Task.Run(() => Unpack(files, staging, target, ct), ct);
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }

            Directory.Move(staging, target);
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
        }
        finally
        {
            TryDeleteFolder(downloads);
            TryDeleteFolder(staging);
        }
    }

    /// <summary>The first install becomes current; a later one waits beside it as the candidate, replacing an older candidate.</summary>
    private void Register(string version) => MutateStore(store =>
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

        DeleteRetired(store);
        return true;
    });

    private async Task DownloadAsync(GpuRuntimePackage package, string path, long before, long total, CancellationToken ct)
    {
        var client = _http?.CreateClient(HttpClientName)
            ?? throw new GpuRuntimeException(DownloadFailed, "This build cannot download the runtime.");
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            stall.CancelAfter(_stallTimeout);
            using var response = await client.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(stall.Token);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long read = 0;
            await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                var buffer = new byte[81920];
                while (true)
                {
                    stall.CancelAfter(_stallTimeout);
                    var n = await source.ReadAsync(buffer, stall.Token);
                    if (n == 0)
                    {
                        break;
                    }

                    hash.AppendData(buffer, 0, n);
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                    read += n;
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
                File.Delete(path);
                throw new GpuRuntimeException(Checksum,
                    $"{package.Name}: {read} bytes with SHA-256 {sha}, expected {package.Size} bytes with {package.Sha256}.");
            }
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

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
    }

    // ---- Unpacking (7.7.2) ----

    /// <summary>A library written to <c>lib/</c>: its role (every role in <see cref="RequiredRoles"/> must be found), the name it is loaded by, and an optional link to it.</summary>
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

    /// <summary>
    /// Unpacks the libraries the patterns name into <paramref name="staging"/>, then the <c>.icd</c>, then the marker.
    /// Every required library must be there, once, or nothing is installed. The <c>.icd</c> names the driver where it
    /// will be once <paramref name="staging"/> is renamed to <paramref name="target"/>.
    /// </summary>
    internal static void Unpack(
        IReadOnlyDictionary<GpuRuntimePackageKind, string> packages, string staging, string target, CancellationToken ct = default)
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
                        if (!written.Add(library.Name))
                        {
                            throw new GpuRuntimeException(UnpackFailed, $"{Path.GetFileName(package)} holds {library.Name} twice.");
                        }

                        roles.Add(library.Role);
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

        foreach (var (link, linkTarget) in links)
        {
            try
            {
                File.CreateSymbolicLink(Path.Combine(lib, link), linkTarget);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Only for something asking for the library's own recorded name; Windows without the privilege skips it.
            }
        }

        var vendors = Path.Combine(staging, "vendors");
        Directory.CreateDirectory(vendors);
        File.WriteAllText(Path.Combine(vendors, "intel.icd"), Path.GetFullPath(Path.Combine(target, "lib", DriverName)) + "\n");
        using (var marker = new FileStream(Path.Combine(staging, MarkerName), FileMode.Create, FileAccess.Write))
        {
            marker.Flush(flushToDisk: true);
        }
    }

    // ---- Discovery cache and the offline folder ----

    private sealed class ReleaseCache
    {
        public DateTimeOffset? CheckedAt { get; set; }
        public GpuRuntimeRelease? Release { get; set; }
        public DateTimeOffset? RetryAfter { get; set; }
        public string? Failure { get; set; }
    }

    /// <summary>
    /// Intel's latest release, from <c>release.json</c> when it was asked for in the last 24 hours. A failure backs off
    /// 15 minutes (or until GitHub's rate limit resets), and an older answer is used meanwhile when there is one.
    /// </summary>
    internal async Task<GpuRuntimeRelease> LatestReleaseAsync(bool force, CancellationToken ct)
    {
        var cache = Read<ReleaseCache>(ReleaseFile) ?? new ReleaseCache();
        var now = _now();
        if (cache.Release is { } fresh && cache.CheckedAt is { } at && now - at < ReleaseCacheFor && at <= now)
        {
            return fresh;
        }

        if (!force && cache.RetryAfter is { } retry && retry > now)
        {
            return cache.Release ?? throw new GpuRuntimeException(ReleaseUnavailable,
                $"Intel's release list could not be read ({cache.Failure}); trying again after {retry:u}.");
        }

        var client = _http?.CreateClient(HttpClientName)
            ?? throw new GpuRuntimeException(ReleaseUnavailable, "This build cannot download the runtime.");
        try
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(_stallTimeout);
            var release = await GpuRuntimeReleases.DiscoverAsync(client, stall.Token);
            Write(ReleaseFile, new ReleaseCache { CheckedAt = now, Release = release });
            return release;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var reason = ex as GpuRuntimeException;
            var retryAt = now + RetryAfterFailure;
            if (reason?.RetryAt is { } reset && reset > retryAt)
            {
                retryAt = reset;
            }

            Write(ReleaseFile, new ReleaseCache { CheckedAt = cache.CheckedAt, Release = cache.Release, RetryAfter = retryAt, Failure = ex.Message });
            if (cache.Release is { } stale)
            {
                _logger.LogInformation("Could not ask GitHub for Intel's latest GPU runtime ({Error}); using {Version}", ex.Message, stale.Version);
                return stale;
            }

            if (reason?.Reason == Checksum)
            {
                throw;
            }

            throw new GpuRuntimeException(ReleaseUnavailable, $"Intel's release list could not be read: {ex.Message}", ex);
        }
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

    private T MutateStore<T>(Func<Store, T> change)
    {
        lock (_gate)
        {
            var store = ReadStore();
            var result = change(store);
            Write(StateFile, store);
            return result;
        }
    }

    private void MutateStore(Action<Store> change) => MutateStore(store =>
    {
        change(store);
        return true;
    });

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

    private void Write<T>(string path, T value)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, value, Json);
                file.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not write {Path}", path);
        }
    }

    /// <summary>Holds <c>intel/installing.lock</c> for the install, against a second Maki process sharing the config dir.</summary>
    private async Task<FileStream> LockAsync(CancellationToken ct)
    {
        var path = Path.Combine(IntelFolder, "installing.lock");
        var deadline = DateTime.UtcNow + LockWait;
        var waiting = false;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                if (!waiting)
                {
                    _logger.LogInformation("Another Maki process is installing Intel's GPU runtime; waiting for it");
                    waiting = true;
                }

                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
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
        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    private sealed class Lease(GpuRuntime? owner, string? version) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (owner is not null && version is not null && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(version);
            }
        }
    }
}
