using System.Formats.Tar;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Maki.Api.Services.Upscaling;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace Maki.Api.Tests.Upscaling;

public sealed class GpuRuntimeTests(ITestOutputHelper output) : IDisposable
{
    private const string Cr = "26.44.40734.8";
    private const string Igc = "2.43.9";
    private const string Version = Cr + "-igc" + Igc;

    private readonly string _temp = Directory.CreateTempSubdirectory("maki-gpu-runtime-").FullName;
    private readonly FakeIntel _intel = new(Cr, Igc);
    private readonly OpenVinoTests.ListLogger<GpuRuntime> _log = new();
    private DateTimeOffset _now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private long _free = 10L << 30;

    public void Dispose()
    {
        foreach (var (level, message) in _log.Entries)
        {
            output.WriteLine($"{level}: {message}");
        }

        try
        {
            Directory.Delete(_temp, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Root => Path.Combine(_temp, "config", GpuRuntime.FolderName);
    private string SystemVendors => Path.Combine(_temp, "etc", "OpenCL", "vendors");

    private GpuRuntime NewRuntime(string? folderVariable = null) =>
        new(Root, new FakeHttpClientFactory(_intel), _log, folderVariable, SystemVendors, _ => _free, TimeSpan.FromSeconds(30), () => _now);

    private static void AssertInstalled(GpuRuntime runtime)
    {
        var snapshot = runtime.Snapshot();
        Assert.True(snapshot.State == "installed", $"{snapshot.State}: {snapshot.Problem}: {snapshot.Detail}");
    }

    private static string[] LibraryNames => ["libigc-clang.so", "libigc.so.2", "libiga64.so.2", "libigdfcl.so.2", "libigdgmm.so.12",
        "libigdrcl.so", "libopencl-clang2.so.22.1"];

    // ---- Install ----

    [Fact]
    public async Task A_good_install_has_the_layout_with_the_marker_last_and_no_leftover_download()
    {
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        AssertInstalled(runtime);

        var folder = Path.Combine(Root, "intel", Version);
        var lib = Path.Combine(folder, "lib");
        Assert.Equal(LibraryNames.Order(StringComparer.Ordinal),
            Directory.GetFiles(lib).Select(Path.GetFileName).Where(n => n != "libigc-clang.so.23.0git").Order(StringComparer.Ordinal));
        Assert.Equal("gmm library", File.ReadAllText(Path.Combine(lib, "libigdgmm.so.12")));
        Assert.Equal(Path.GetFullPath(Path.Combine(lib, "libigdrcl.so")) + "\n", File.ReadAllText(Path.Combine(folder, "vendors", "intel.icd")));
        Assert.Equal(
            ["intel-igc-core.NOTICES.txt", "intel-opencl-icd.copyright", "libigdgmm.copyright"],
            Directory.GetFiles(Path.Combine(folder, "licenses")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal("libigc-clang.so", new FileInfo(Path.Combine(lib, "libigc-clang.so.23.0git")).LinkTarget);
        }

        var marker = File.GetLastWriteTimeUtc(Path.Combine(folder, GpuRuntime.MarkerName));
        Assert.All(Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                .Where(f => new FileInfo(f).LinkTarget is null),
            f => Assert.True(File.GetLastWriteTimeUtc(f) <= marker, f));
        Assert.Equal([Version], Directory.GetDirectories(Path.Combine(Root, "intel")).Select(Path.GetFileName));
        Assert.Empty(Directory.GetFiles(Path.Combine(Root, "intel"), "*.deb", SearchOption.AllDirectories));

        var resolved = runtime.Resolve();
        Assert.NotNull(resolved);
        Assert.Equal((GpuRuntime.SourceDownload, $"intel:{Version}", Version), (resolved.Source, resolved.Identity, resolved.Version));
        var snapshot = runtime.Snapshot();
        Assert.Equal(("installed", Version, GpuRuntime.SourceDownload, (string?)null), (snapshot.State, snapshot.Version, snapshot.Source, snapshot.Problem));
        Assert.True(snapshot.Bytes > 0);

        Assert.Equal(GpuRuntimeReleases.IntelSums, runtime.LastReport!.Packages.Select(p => p.ChecksumSource).Distinct().Single());
        var info = _log.Entries.Where(e => e.Level == LogLevel.Information).Select(e => e.Message).ToList();
        Assert.Contains(info, m => m.StartsWith($"Installing Intel's GPU runtime {Version}", StringComparison.Ordinal));
        Assert.Contains(info, m => m.StartsWith($"Intel's GPU runtime {Version} installed:", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_wrong_checksum_is_rejected_before_anything_is_unpacked()
    {
        _intel.SumOverride["libigdgmm12_22.10.2_amd64.deb"] = new string('0', 64);
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);

        var snapshot = runtime.Snapshot();
        Assert.Equal(("failed", GpuRuntime.Checksum), (snapshot.State, snapshot.Problem));
        Assert.Empty(Directory.GetDirectories(Path.Combine(Root, "intel")));
        Assert.Equal(0, _intel.Requests(_intel.CoreName));
        Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Null(runtime.Resolve());
    }

    [Fact]
    public async Task A_package_that_differs_from_its_sum_is_rejected()
    {
        _intel.Tamper = _intel.CoreName;
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);

        Assert.Equal(GpuRuntime.Checksum, runtime.Snapshot().Problem);
        Assert.Empty(Directory.GetDirectories(Path.Combine(Root, "intel")));
    }

    [Fact]
    public async Task A_failed_release_lookup_backs_off_until_try_again()
    {
        _intel.ApiFails = true;
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        Assert.Equal(("failed", GpuRuntime.ReleaseUnavailable), (runtime.Snapshot().State, runtime.Snapshot().Problem));
        Assert.Equal(1, _intel.ApiCalls);

        _now += TimeSpan.FromMinutes(10);
        await runtime.InstallAsync(force: false);
        Assert.Equal(1, _intel.ApiCalls);
        using (var second = NewRuntime())
        {
            await second.InstallAsync(force: false);
        }

        Assert.Equal(1, _intel.ApiCalls);

        await runtime.TryAgain();
        Assert.Equal(2, _intel.ApiCalls);

        _intel.ApiFails = false;
        _now += TimeSpan.FromMinutes(16);
        await runtime.InstallAsync(force: false);
        Assert.Equal("installed", runtime.Snapshot().State);
    }

    [Fact]
    public async Task The_release_is_asked_for_at_most_once_a_day()
    {
        using (var runtime = NewRuntime())
        {
            await runtime.InstallAsync(force: false);
        }

        var calls = _intel.ApiCalls;
        Assert.Equal(2, calls);
        _now += TimeSpan.FromHours(23);
        using (var runtime = NewRuntime())
        {
            await runtime.InstallAsync(force: true);
        }

        Assert.Equal(calls, _intel.ApiCalls);
        _now += TimeSpan.FromHours(2);
        using (var runtime = NewRuntime())
        {
            await runtime.InstallAsync(force: false);
        }

        Assert.Equal(calls + 2, _intel.ApiCalls);
        Assert.Equal(4, _intel.PackageRequests);
    }

    [Fact]
    public async Task Too_little_space_fails_without_downloading()
    {
        _free = 100L << 20;
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);

        Assert.Equal(GpuRuntime.NoSpace, runtime.Snapshot().Problem);
        Assert.Equal(0, _intel.PackageRequests);
    }

    [Fact]
    public async Task Only_named_entries_are_written()
    {
        _intel.ExtraOpenClEntries =
        [
            Entry("../../x", "escape"),
            Entry("/usr/lib/x86_64-linux-gnu/intel-opencl/libigdrcl.so", "absolute"),
            Entry("usr/lib/x86_64-linux-gnu/intel-opencl/../../../../y", "escape"),
            Entry("usr/lib/x86_64-linux-gnu/intel-opencl/libother.so", "other"),
            Link("usr/lib/x86_64-linux-gnu/libigdgmm.so.13.0.0", "/etc/passwd", TarEntryType.SymbolicLink),
            Link("usr/local/lib/libigc.so.3.0.0", "usr/local/lib/libigc.so.2.43.9+1794319455", TarEntryType.HardLink),
        ];
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);

        var folder = Path.Combine(Root, "intel", Version);
        Assert.Equal("installed", runtime.Snapshot().State);
        Assert.Equal("driver", File.ReadAllText(Path.Combine(folder, "lib", "libigdrcl.so")));
        Assert.Equal(LibraryNames.Order(StringComparer.Ordinal),
            Directory.GetFiles(Path.Combine(folder, "lib")).Select(Path.GetFileName).Where(n => n != "libigc-clang.so.23.0git")
                .Order(StringComparer.Ordinal));
        Assert.Empty(Directory.GetFiles(_temp, "x", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(_temp, "y", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(_temp, "libother.so", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_package_set_missing_a_required_library_installs_nothing()
    {
        _intel.DropFromOpenCl = "libopencl-clang2.so.22.1";
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);

        Assert.Equal(GpuRuntime.UnpackFailed, runtime.Snapshot().Problem);
        Assert.Empty(Directory.GetDirectories(Path.Combine(Root, "intel")));
        Assert.Null(runtime.Resolve());
    }

    [Fact]
    public async Task A_folder_without_the_marker_is_not_resolved_and_is_replaced()
    {
        var folder = Path.Combine(Root, "intel", Version);
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        File.WriteAllText(Path.Combine(folder, "lib", "libigdrcl.so"), "half");
        File.WriteAllText(Path.Combine(Root, "intel", "state.json"), $$"""{"current":"{{Version}}"}""");

        using var runtime = NewRuntime();
        Assert.Null(runtime.Resolve());
        Assert.Equal("missing", runtime.Snapshot().State);

        await runtime.InstallAsync(force: false);
        Assert.Equal("driver", File.ReadAllText(Path.Combine(folder, "lib", "libigdrcl.so")));
        Assert.Equal(Version, runtime.Resolve()?.Version);
    }

    // ---- The offline folder ----

    [Fact]
    public async Task The_offline_folder_is_used_before_any_download()
    {
        WriteOffline();
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);

        Assert.Equal("installed", runtime.Snapshot().State);
        Assert.Equal(0, _intel.PackageRequests);
        Assert.True(runtime.LastReport!.Offline);
        Assert.Equal(4, Directory.GetFiles(Path.Combine(Root, "offline")).Length);
    }

    [Fact]
    public async Task An_offline_package_with_the_wrong_hash_is_refused()
    {
        WriteOffline();
        File.WriteAllBytes(Path.Combine(Root, "offline", _intel.GmmName), _intel.Package(_intel.GmmName).Concat(new byte[] { 1 }).ToArray());
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);

        Assert.Equal(GpuRuntime.Checksum, runtime.Snapshot().Problem);
        Assert.Empty(Directory.GetDirectories(Path.Combine(Root, "intel")));
        Assert.Equal(0, _intel.PackageRequests);
    }

    [Fact]
    public async Task Offline_without_the_release_list_needs_a_sums_file()
    {
        _intel.ApiFails = true;
        WriteOffline();
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        Assert.Equal(GpuRuntime.Checksum, runtime.Snapshot().Problem);

        File.WriteAllLines(Path.Combine(Root, "offline", GpuRuntime.SumsFileName),
            _intel.Names.Select(n => $"{Sha(_intel.Package(n))}  {n}"));
        await runtime.TryAgain();
        Assert.Equal(("installed", Version), (runtime.Snapshot().State, runtime.Snapshot().Version));
        Assert.Equal(GpuRuntime.SumsFileName, runtime.LastReport!.Packages.Select(p => p.ChecksumSource).Distinct().Single());

        File.WriteAllText(Path.Combine(Root, "offline", GpuRuntime.SumsFileName), $"{new string('1', 64)}  {_intel.CoreName}\n");
        Assert.True(runtime.Remove());
        await runtime.TryAgain();
        Assert.Equal(GpuRuntime.Checksum, runtime.Snapshot().Problem);
    }

    private void WriteOffline()
    {
        var offline = Path.Combine(Root, "offline");
        Directory.CreateDirectory(offline);
        foreach (var name in _intel.Names)
        {
            File.WriteAllBytes(Path.Combine(offline, name), _intel.Package(name));
        }
    }

    // ---- Resolve ----

    [Fact]
    public async Task Resolve_takes_the_folder_variable_then_a_system_driver_then_the_download()
    {
        using (var runtime = NewRuntime())
        {
            Assert.Null(runtime.Resolve());
            await runtime.InstallAsync(force: false);
            Assert.Equal(GpuRuntime.SourceDownload, runtime.Resolve()?.Source);
        }

        var driver = Path.Combine(_temp, "usr", "lib", "x86_64-linux-gnu", "intel-opencl", "libigdrcl.so");
        Directory.CreateDirectory(Path.GetDirectoryName(driver)!);
        File.WriteAllText(driver, "system driver");
        Directory.CreateDirectory(SystemVendors);
        File.WriteAllText(Path.Combine(SystemVendors, "nvidia.icd"), "libnvidia-opencl.so.1\n");
        File.WriteAllText(Path.Combine(SystemVendors, "intel.icd"), driver + "\n");
        using (var runtime = NewRuntime())
        {
            var system = runtime.Resolve();
            Assert.NotNull(system);
            Assert.Equal((GpuRuntime.SourceSystem, (string?)null, driver), (system.Source, system.LibraryFolder, system.Driver));
            Assert.StartsWith("system:", system.Identity, StringComparison.Ordinal);
            Assert.Equal(["intel.icd"], Directory.GetFiles(system.VendorsFolder).Select(Path.GetFileName));
            Assert.Equal(Path.GetFullPath(driver) + "\n", File.ReadAllText(Path.Combine(system.VendorsFolder, "intel.icd")));
        }

        var folder = Path.Combine(_temp, "baked");
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        File.WriteAllText(Path.Combine(folder, "lib", "libigdrcl.so"), "baked");
        using (var runtime = NewRuntime(folder))
        {
            var baked = runtime.Resolve();
            Assert.NotNull(baked);
            Assert.Equal((GpuRuntime.SourceFolder, Path.Combine(folder, "lib")), (baked.Source, baked.LibraryFolder));
            Assert.StartsWith("folder:", baked.Identity, StringComparison.Ordinal);
            Assert.Equal(["lib"], Directory.GetFileSystemEntries(folder).Select(Path.GetFileName));
        }

        using (var runtime = NewRuntime(Path.Combine(_temp, "empty")))
        {
            Assert.Null(runtime.Resolve());
        }
    }

    [Fact]
    public void Environment_puts_the_library_folder_first_and_names_the_private_vendors_folder()
    {
        var download = new GpuRuntimeResolved(GpuRuntime.SourceDownload, "intel:1", "1", "/config/gpu-runtime/intel/1/lib",
            "/config/gpu-runtime/intel/1/vendors", "/config/gpu-runtime/intel/1/lib/libigdrcl.so");
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["OCL_ICD_VENDORS"] = "/config/gpu-runtime/intel/1/vendors",
                ["LD_LIBRARY_PATH"] = "/config/gpu-runtime/intel/1/lib:/app/openvino",
            },
            GpuRuntime.Environment(download, "/app/openvino"));
        Assert.Equal("/config/gpu-runtime/intel/1/lib", GpuRuntime.Environment(download, null)["LD_LIBRARY_PATH"]);

        var system = download with { Source = GpuRuntime.SourceSystem, LibraryFolder = null, VendorsFolder = "/config/gpu-runtime/system/vendors" };
        Assert.Equal(
            new Dictionary<string, string> { ["OCL_ICD_VENDORS"] = "/config/gpu-runtime/system/vendors" },
            GpuRuntime.Environment(system, "/app/openvino"));
    }

    // ---- Versions ----

    [Fact]
    public async Task A_newer_release_waits_as_a_candidate_until_promoted()
    {
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        AssertInstalled(runtime);

        _intel.Publish("26.48.1.1", "2.44.1");
        const string newer = "26.48.1.1-igc2.44.1";
        _now += TimeSpan.FromDays(2);
        await runtime.InstallAsync(force: false);
        AssertInstalled(runtime);

        Assert.Equal(Version, runtime.Resolve()?.Version);
        Assert.Equal(newer, runtime.ResolveCandidate()?.Version);
        Assert.Equal(newer, runtime.Snapshot().Candidate);
        Assert.True(Directory.Exists(Path.Combine(Root, "intel", Version)));

        var old = runtime.Resolve()!;
        var lease = runtime.Use(old);
        Assert.False(runtime.Promote("26.0.0.0-igc1.0.0"));
        Assert.True(runtime.Promote(newer));
        Assert.Equal(newer, runtime.Resolve()?.Version);
        Assert.Null(runtime.ResolveCandidate());
        Assert.True(Directory.Exists(Path.Combine(Root, "intel", Version)));

        lease.Dispose();
        Assert.False(Directory.Exists(Path.Combine(Root, "intel", Version)));
        Assert.Equal(newer, runtime.Resolve()?.Version);
    }

    [Fact]
    public async Task A_rejected_release_is_deleted_and_not_downloaded_again()
    {
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        _intel.Publish("26.48.1.1", "2.44.1");
        const string newer = "26.48.1.1-igc2.44.1";
        _now += TimeSpan.FromDays(2);
        await runtime.InstallAsync(force: false);
        var requests = _intel.PackageRequests;

        Assert.False(runtime.Reject(Version));
        Assert.True(runtime.Reject(newer));
        Assert.False(Directory.Exists(Path.Combine(Root, "intel", newer)));
        Assert.Equal(Version, runtime.Resolve()?.Version);
        Assert.Null(runtime.ResolveCandidate());

        _now += TimeSpan.FromDays(2);
        await runtime.InstallAsync(force: true);
        Assert.Equal(requests, _intel.PackageRequests);
        Assert.Null(runtime.ResolveCandidate());

        _intel.Publish("26.52.2.2", "2.45.0");
        _now += TimeSpan.FromDays(2);
        await runtime.InstallAsync(force: false);
        Assert.Equal("26.52.2.2-igc2.45.0", runtime.ResolveCandidate()?.Version);
    }

    [Fact]
    public async Task Folders_it_does_not_recognise_are_left_alone()
    {
        var unknown = Path.Combine(Root, "intel", "99.0.0.0-igc9.9.9");
        Directory.CreateDirectory(Path.Combine(unknown, "lib"));
        File.WriteAllText(Path.Combine(unknown, "lib", "libigdrcl.so"), "newer");
        File.WriteAllText(Path.Combine(unknown, GpuRuntime.MarkerName), string.Empty);
        var notes = Path.Combine(Root, "intel", "notes");
        Directory.CreateDirectory(notes);

        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        Assert.Equal(Version, runtime.Resolve()?.Version);
        _intel.Publish("26.48.1.1", "2.44.1");
        _now += TimeSpan.FromDays(2);
        await runtime.InstallAsync(force: false);
        Assert.True(runtime.Promote("26.48.1.1-igc2.44.1"));
        Assert.True(runtime.Remove());

        Assert.True(Directory.Exists(unknown));
        Assert.True(Directory.Exists(notes));
        Assert.Equal(["99.0.0.0-igc9.9.9", "notes"], Directory.GetDirectories(Path.Combine(Root, "intel")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Remove_deletes_the_download_and_is_refused_while_it_is_in_use()
    {
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        var resolved = runtime.Resolve()!;

        using (runtime.Use(resolved))
        {
            Assert.False(runtime.Remove());
        }

        Assert.True(runtime.Remove());
        Assert.False(Directory.Exists(Path.Combine(Root, "intel", Version)));
        Assert.Null(runtime.Resolve());
        Assert.Equal("notNeeded", runtime.Snapshot(needed: false).State);
    }

    // ---- The trigger ----

    private static readonly IntelGpu Discrete = new("/dev/dri/renderD129", "0000:03:00.0", Integrated: false, NoAccess: false);
    private static readonly IntelGpu Integrated = new("/dev/dri/renderD128", "0000:00:02.0", Integrated: true, NoAccess: false);

    public static TheoryData<string, bool, string, IntelGpu[], string?, Architecture, bool, string?, bool> Triggers => new()
    {
        { "tier off", false, "auto", [Discrete], null, Architecture.X64, false, null, false },
        { "no GPU", true, "auto", [], null, Architecture.X64, false, null, false },
        { "no access", true, "gpu:discrete", [Discrete with { NoAccess = true }], null, Architecture.X64, false, null, false },
        { "integrated under auto", true, "auto", [Integrated], null, Architecture.X64, false, null, false },
        { "variable 0", true, "auto", [Discrete], "0", Architecture.X64, false, null, false },
        { "arm64", true, "auto", [Discrete], null, Architecture.Arm64, false, null, false },
        { "cpu picked", true, "cpu", [Discrete], null, Architecture.X64, false, null, false },
        { "runtime folder set", true, "auto", [Discrete], null, Architecture.X64, true, null, false },
        { "system driver", true, "auto", [Discrete], null, Architecture.X64, false, GpuRuntime.SourceSystem, false },
        { "discrete under auto", true, "auto", [Integrated, Discrete], null, Architecture.X64, false, null, true },
        { "integrated picked", true, "gpu:integrated", [Integrated], null, Architecture.X64, false, null, true },
        { "variable 1", true, "auto", [Discrete], "1", Architecture.X64, false, null, true },
        { "update check", true, "auto", [Discrete], null, Architecture.X64, false, GpuRuntime.SourceDownload, true },
    };

    [Theory]
    [MemberData(nameof(Triggers))]
    public void The_trigger_rule(
        string name, bool enabled, string device, IntelGpu[] gpus, string? variable, Architecture arch, bool folderSet, string? resolved,
        bool expected)
    {
        Assert.True(expected == GpuRuntime.ShouldInstall(enabled, device, gpus, variable, arch, linux: true, folderSet, resolved), name);
        Assert.False(GpuRuntime.ShouldInstall(enabled, device, gpus, variable, arch, linux: false, folderSet, resolved), name);
    }

    [Fact]
    public void Nothing_is_requested_off_Linux_or_with_the_tier_off()
    {
        using var runtime = NewRuntime();
        var options = new UpscaleOptions(false, [], 4, 1024, null);
        Assert.False(runtime.RequestInstall(options, [Discrete]));
        if (!GpuRuntime.Supported)
        {
            Assert.False(runtime.RequestInstall(options with { Enabled = true }, [Discrete]));
        }

        Assert.Equal(0, _intel.ApiCalls);
    }

    // ---- Discovery ----

    [Fact]
    public void Discovery_reads_Intels_release_notes_and_sums()
    {
        var body = """
            - Used for building runtime
               - [intel/intel-graphics-compiler@v2.43.9](https://github.com/intel/intel-graphics-compiler/releases/tag/v2.43.9)
            wget https://github.com/intel/intel-graphics-compiler/releases/download/v2.43.9/intel-igc-core-2_2.43.9+23453_amd64.deb
            For IGC related sha256 packages sums see [IGC release](https://github.com/intel/intel-graphics-compiler/releases/tag/v2.43.9)
            """;
        Assert.Equal("v2.43.9", GpuRuntimeReleases.CompilerTag(body));
        Assert.Null(GpuRuntimeReleases.CompilerTag(body + "\nintel/intel-graphics-compiler@v2.42.6"));
        Assert.Null(GpuRuntimeReleases.CompilerTag("no compiler here"));

        var sums = GpuRuntimeReleases.ParseSums("""
            Packages' sha256 checksums:
            ```
            552916f771d8ec69a04e88f7c5a760f29c9cb2302dbf721ebde2144eae94817f  intel-igc-core-2_2.43.9+23453_amd64.deb
            AEC09BF2E1F30F6BFB79597A42B3F7D9935C5835C5CFBF863F28CEFF48FC88D6 *intel-igc-opencl-2_2.43.9+23453_amd64.deb
            ```
            """);
        Assert.Equal("552916f771d8ec69a04e88f7c5a760f29c9cb2302dbf721ebde2144eae94817f", sums["intel-igc-core-2_2.43.9+23453_amd64.deb"]);
        Assert.Equal("aec09bf2e1f30f6bfb79597a42b3f7d9935c5835c5cfbf863f28ceff48fc88d6", sums["intel-igc-opencl-2_2.43.9+23453_amd64.deb"]);

        Assert.Equal(GpuRuntimePackageKind.OpenClIcd, GpuRuntimeReleases.KindOf("intel-opencl-icd_26.44.40734.8-0_amd64.deb"));
        Assert.Equal(GpuRuntimePackageKind.Gmm, GpuRuntimeReleases.KindOf("libigdgmm12_22.10.2_amd64.deb"));
        Assert.Equal(GpuRuntimePackageKind.IgcCore, GpuRuntimeReleases.KindOf("intel-igc-core-2_2.43.9+23453_amd64.deb"));
        Assert.Equal(GpuRuntimePackageKind.IgcOpenCl, GpuRuntimeReleases.KindOf("intel-igc-opencl-2_2.43.9+23453_amd64.deb"));
        Assert.Null(GpuRuntimeReleases.KindOf("intel-opencl-icd-dbgsym_26.44.40734.8-0_amd64.ddeb"));
        Assert.Null(GpuRuntimeReleases.KindOf("intel-igc-core-devel_2.43.9+23453_amd64.deb"));
        Assert.Null(GpuRuntimeReleases.KindOf("libze-intel-gpu1_26.44.40734.8-0_amd64.deb"));
        Assert.Equal("26.44.40734.8-igc2.43.9", GpuRuntimeReleases.VersionFromFiles(
            "intel-opencl-icd_26.44.40734.8-0_amd64.deb", "intel-igc-core-2_2.43.9+23453_amd64.deb"));
    }

    [Fact]
    public void A_GitHub_digest_is_used_only_when_Intel_lists_no_sum_and_must_agree_with_Intels()
    {
        var cr = GpuRuntimeReleases.ParseRelease(_intel.ComputeRuntimeJson());
        var igc = GpuRuntimeReleases.ParseRelease(_intel.CompilerJson());
        var gmm = _intel.Package(_intel.GmmName);

        var release = GpuRuntimeReleases.Build(cr, $"{Sha(_intel.Package(_intel.OpenClName))}  {_intel.OpenClName}\n", igc);
        Assert.Equal(GpuRuntimeReleases.GitHubDigest, release.Packages.Single(p => p.Kind == GpuRuntimePackageKind.Gmm).ChecksumSource);
        Assert.Equal(Sha(gmm), release.Packages.Single(p => p.Kind == GpuRuntimePackageKind.Gmm).Sha256);
        Assert.Equal(GpuRuntimeReleases.IntelSums, release.Packages.Single(p => p.Kind == GpuRuntimePackageKind.OpenClIcd).ChecksumSource);

        var disagree = Assert.Throws<GpuRuntimeException>(() =>
            GpuRuntimeReleases.Build(cr, $"{new string('a', 64)}  {_intel.GmmName}\n", igc));
        Assert.Equal(GpuRuntime.Checksum, disagree.Reason);

        var elsewhere = GpuRuntimeReleases.ParseRelease(_intel.ComputeRuntimeJson().Replace(
            "https://github.com/intel/compute-runtime/releases/download/", "https://example.com/", StringComparison.Ordinal));
        Assert.Equal(GpuRuntime.ReleaseUnavailable,
            Assert.Throws<GpuRuntimeException>(() => GpuRuntimeReleases.Build(elsewhere, _intel.Sums(), igc)).Reason);
    }

    [Fact]
    public void The_docs_name_every_package_and_the_offline_rule()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Maki.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var docs = File.ReadAllText(Path.Combine(dir.FullName, "site", "src", "content", "docs", "reference", "environment-variables.md"));
        foreach (var text in new[]
                 {
                     "intel-opencl-icd", "libigdgmm", "intel-igc-core", "intel-igc-opencl", GpuRuntime.SumsFileName,
                     GpuRuntime.GpuVariable, GpuRuntime.RuntimeDirVariable, "gpu-runtime/offline",
                 })
        {
            Assert.Contains(text, docs, StringComparison.Ordinal);
        }
    }

    // ---- Fixtures ----

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static (string Name, byte[]? Data, TarEntryType Type, string? Link) Entry(string name, string text) =>
        (name, Encoding.UTF8.GetBytes(text), TarEntryType.RegularFile, null);

    private static (string Name, byte[]? Data, TarEntryType Type, string? Link) Link(string name, string target, TarEntryType type) =>
        (name, null, type, target);

    internal static byte[] Deb(IEnumerable<(string Name, byte[]? Data, TarEntryType Type, string? Link)> entries)
    {
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Gnu, leaveOpen: true))
        {
            foreach (var (name, data, type, link) in entries)
            {
                var entry = new GnuTarEntry(type, name) { ModificationTime = new DateTimeOffset(2026, 11, 12, 12, 41, 0, TimeSpan.Zero) };
                if (data is not null)
                {
                    entry.DataStream = new MemoryStream(data);
                }

                if (link is not null)
                {
                    entry.LinkName = link;
                }

                writer.WriteEntry(entry);
            }
        }

        using var compressor = new ZstdSharp.Compressor();
        var deb = new MemoryStream();
        deb.Write("!<arch>\n"u8);
        Member(deb, "debian-binary", "2.0\n"u8.ToArray());
        Member(deb, "control.tar.zst", compressor.Wrap(new byte[1024]).ToArray());
        Member(deb, "data.tar.zst", compressor.Wrap(tar.ToArray()).ToArray());
        return deb.ToArray();
    }

    private static void Member(Stream deb, string name, byte[] data)
    {
        var header = $"{name,-16}{"0",-12}{"0",-6}{"0",-6}{"100644",-8}{data.Length,-10}`\n";
        deb.Write(Encoding.ASCII.GetBytes(header));
        deb.Write(data);
        if (data.Length % 2 == 1)
        {
            deb.WriteByte((byte)'\n');
        }
    }

    /// <summary>Serves a fake compute-runtime release, its sums, the compiler release and the four packages.</summary>
    private sealed class FakeIntel(string computeRuntime, string compiler) : HttpMessageHandler
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, int> _requests = [];
        private string _cr = computeRuntime;
        private string _igc = compiler;

        public string OpenClName => Names[0];
        public string GmmName => Names[1];
        public string CoreName => Names[2];

        public string[] Names { get; private set; } = NamesFor(computeRuntime, compiler);

        public Dictionary<string, string> SumOverride { get; } = [];
        public List<(string Name, byte[]? Data, TarEntryType Type, string? Link)> ExtraOpenClEntries { get; set; } = [];
        public string? DropFromOpenCl { get; set; }
        public string? Tamper { get; set; }
        public bool ApiFails { get; set; }
        public int ApiCalls { get; private set; }

        public int PackageRequests
        {
            get
            {
                lock (_gate)
                {
                    return _requests.Where(r => r.Key.EndsWith(".deb", StringComparison.Ordinal)).Sum(r => r.Value);
                }
            }
        }

        public int Requests(string name)
        {
            lock (_gate)
            {
                return _requests.Where(r => r.Key.EndsWith("/" + name, StringComparison.Ordinal)).Sum(r => r.Value);
            }
        }

        private static string[] NamesFor(string cr, string igc) =>
        [
            $"intel-opencl-icd_{cr}-0_amd64.deb", "libigdgmm12_22.10.2_amd64.deb", $"intel-igc-core-2_{igc}+23453_amd64.deb",
            $"intel-igc-opencl-2_{igc}+23453_amd64.deb",
        ];

        public void Publish(string cr, string igc)
        {
            _cr = cr;
            _igc = igc;
            Names = NamesFor(cr, igc);
        }

        public byte[] Package(string name)
        {
            var kind = GpuRuntimeReleases.KindOf(name);
            var igcFile = $"{_igc}+1794319455";
            var entries = kind switch
            {
                GpuRuntimePackageKind.OpenClIcd => new List<(string, byte[]?, TarEntryType, string?)>
                {
                    Entry("./etc/OpenCL/vendors/intel.icd", "/usr/lib/x86_64-linux-gnu/intel-opencl/libigdrcl.so\n"),
                    Entry("./usr/lib/x86_64-linux-gnu/intel-opencl/libigdrcl.so", "driver"),
                    Entry("./usr/share/doc/intel-opencl-icd/copyright", "MIT"),
                    Entry("./usr/share/doc/intel-opencl-icd/changelog.Debian.gz", "log"),
                },
                GpuRuntimePackageKind.Gmm =>
                [
                    Entry("./usr/lib/x86_64-linux-gnu/libigdgmm.so.12.10.2", "gmm library"),
                    Link("./usr/lib/x86_64-linux-gnu/libigdgmm.so.12", "libigdgmm.so.12.10.2", TarEntryType.SymbolicLink),
                    Entry("./usr/share/doc/libigdgmm12/copyright", "MIT"),
                ],
                GpuRuntimePackageKind.IgcCore =>
                [
                    Entry("./usr/local/lib/igc2/NOTICES.txt", "notices"),
                    Entry($"./usr/local/lib/libiga64.so.{igcFile}", "iga"),
                    Entry($"./usr/local/lib/libigc.so.{igcFile}", "igc"),
                    Link("./usr/local/lib/libigc.so.2", $"libigc.so.{igcFile}", TarEntryType.SymbolicLink),
                ],
                _ =>
                [
                    Entry("./usr/local/lib/libigc-clang.so.23.0git", "clang"),
                    Entry($"./usr/local/lib/libigdfcl.so.{igcFile}", "fcl"),
                    Entry("./usr/local/lib/libopencl-clang2.so.22.1", "opencl clang"),
                    Link("./usr/local/lib/libigc-clang.so", "libigc-clang.so.23.0git", TarEntryType.SymbolicLink),
                ],
            };
            if (kind == GpuRuntimePackageKind.OpenClIcd)
            {
                entries.AddRange(ExtraOpenClEntries);
            }

            if (kind == GpuRuntimePackageKind.IgcOpenCl && DropFromOpenCl is { } drop)
            {
                entries.RemoveAll(e => e.Item1.EndsWith("/" + drop, StringComparison.Ordinal));
            }

            return Deb(entries);
        }

        private string Url(string name) => GpuRuntimeReleases.KindOf(name) is GpuRuntimePackageKind.IgcCore or GpuRuntimePackageKind.IgcOpenCl
            ? $"{GpuRuntimeReleases.CompilerDownloads}v{_igc}/{name}"
            : $"{GpuRuntimeReleases.ComputeRuntimeDownloads}{_cr}/{name}";

        private object Asset(string name)
        {
            var data = Package(name);
            return new { name, size = data.Length, browser_download_url = Url(name), digest = "sha256:" + Sha(data) };
        }

        public string Sums() => string.Concat(Names.Take(2).Select(n => $"{SumOverride.GetValueOrDefault(n) ?? Sha(Package(n))} {n}\n"))
            + $"{new string('c', 64)} intel-ocloc_{_cr}-0_amd64.deb\n";

        public string ComputeRuntimeJson() => JsonSerializer.Serialize(new
        {
            tag_name = _cr,
            body = $"- [intel/intel-graphics-compiler@v{_igc}](https://github.com/intel/intel-graphics-compiler/releases/tag/v{_igc})\n"
                + $"wget {Url(Names[2])}\nwget {Url(Names[3])}\n",
            assets = new object[]
            {
                Asset(Names[0]), Asset(Names[1]),
                new { name = "ww44.sum", size = 700, browser_download_url = $"{GpuRuntimeReleases.ComputeRuntimeDownloads}{_cr}/ww44.sum", digest = (string?)null },
            },
        });

        public string CompilerJson() => JsonSerializer.Serialize(new
        {
            tag_name = "v" + _igc,
            body = "Packages' sha256 checksums:\n```\n"
                + string.Concat(Names.Skip(2).Select(n => $"{SumOverride.GetValueOrDefault(n) ?? Sha(Package(n))}  {n}\n")) + "```\n",
            assets = new[] { Asset(Names[2]), Asset(Names[3]) },
        });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            lock (_gate)
            {
                _requests[url] = _requests.GetValueOrDefault(url) + 1;
            }

            if (url.StartsWith("https://api.github.com/", StringComparison.Ordinal))
            {
                ApiCalls++;
                Assert.Null(request.Headers.Authorization);
                if (ApiFails)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                }

                return Task.FromResult(Text(url == GpuRuntimeReleases.LatestUrl ? ComputeRuntimeJson()
                    : url == GpuRuntimeReleases.CompilerUrl + "v" + _igc ? CompilerJson()
                    : null));
            }

            if (url.EndsWith("/ww44.sum", StringComparison.Ordinal))
            {
                return Task.FromResult(Text(Sums()));
            }

            var name = Names.FirstOrDefault(n => url == Url(n));
            if (name is null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            var data = Package(name);
            if (name == Tamper)
            {
                data[^1] ^= 0xff;
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        }

        private static HttpResponseMessage Text(string? body) => body is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
