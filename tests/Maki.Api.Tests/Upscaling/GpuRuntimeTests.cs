using System.Formats.Tar;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;
namespace Maki.Api.Tests.Upscaling;
public sealed class GpuRuntimeTests(ITestOutputHelper output) : IDisposable {
    private const string Cr = "26.44.40734.8";
    private const string Igc = "2.43.9";
    private const string Version = Cr + "-igc" + Igc;
    private const string Newer = "26.48.1.1-igc2.44.1";
    private readonly string _temp = Directory.CreateTempSubdirectory("maki-gpu-runtime-").FullName;
    private readonly FakeIntel _intel = new(Cr, Igc);
    private readonly OpenVinoTests.ListLogger<GpuRuntime> _log = new();
    private DateTimeOffset _now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private long _free = 10L << 30;
    public void Dispose() {
        foreach (var (level, message) in _log.Entries) {
            output.WriteLine($"{level}: {message}");
        }
        try { Directory.Delete(_temp, recursive: true); }
        catch (IOException) {
        }
    }
    private string Root => Combine(_temp, "config", GpuRuntime.FolderName);
    private string SystemVendors => Combine(_temp, "etc", "OpenCL", "vendors");
    private string StateFile => Combine(Root, "intel", "state.json");
    private GpuRuntime NewRuntime(string? folderVariable = null, TimeSpan? ownerWait = null) => new(Root, new FakeHttpClientFactory(_intel), _log, folderVariable, SystemVendors, _ => _free, Secs(30), () => _now, ownerWait);
    private static void AssertInstalled(GpuRuntime runtime) {
        var snapshot = runtime.Snapshot();
        True(snapshot.State == "installed", $"{snapshot.State}: {snapshot.Problem}: {snapshot.Detail}");
    }
    private static string[] LibraryNames => ["libigc-clang.so", "libigc.so.2", "libiga64.so.2", "libigdfcl.so.2", "libigdgmm.so.12", "libigdrcl.so", "libopencl-clang2.so.22.1"];
    private async Task InstallWithCandidate(GpuRuntime runtime) { await runtime.InstallAsync(force: false); AssertInstalled(runtime); _intel.Publish("26.48.1.1", "2.44.1"); _now += Days(2); await runtime.InstallAsync(force: false); Equal(Newer, runtime.ResolveCandidate()?.Version); }
    [Fact] public async Task A_good_install_has_the_layout_with_the_marker_last_and_no_leftover_download() {
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        AssertInstalled(runtime);
        var folder = Combine(Root, "intel", Version);
        var lib = Combine(folder, "lib");
        Equal(LibraryNames.Order(StringComparer.Ordinal), Directory.GetFiles(lib).Select(Path.GetFileName).Where(n => n != "libigc-clang.so.23.0git").Order(StringComparer.Ordinal));
        Equal("gmm library", File.ReadAllText(Combine(lib, "libigdgmm.so.12")));
        Equal(GetFullPath(Combine(lib, "libigdrcl.so")) + "\n", File.ReadAllText(Combine(folder, "vendors", "intel.icd")));
        Equal(["intel-igc-core.NOTICES.txt", "intel-opencl-icd.copyright", "libigdgmm.copyright"], Directory.GetFiles(Combine(folder, "licenses")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        if (OperatingSystem.IsLinux()) { Equal("libigc-clang.so", new FileInfo(Combine(lib, "libigc-clang.so.23.0git")).LinkTarget); }
        var marker = JsonNode.Parse(File.ReadAllText(Combine(folder, GpuRuntime.MarkerName)))!;
        foreach (var name in LibraryNames) { Equal(new FileInfo(Combine(lib, name)).Length, marker["files"]!["lib/" + name]!.GetValue<long>()); }
        var markerTime = File.GetLastWriteTimeUtc(Combine(folder, GpuRuntime.MarkerName));
        All(Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Where(f => new FileInfo(f).LinkTarget is null), f => True(File.GetLastWriteTimeUtc(f) <= markerTime, f));
        Equal([Version], Directory.GetDirectories(Combine(Root, "intel")).Select(Path.GetFileName));
        Empty(Directory.GetFiles(Combine(Root, "intel"), "*.deb", SearchOption.AllDirectories));
        Empty(Directory.GetFiles(Combine(Root, "intel"), "*.tmp"));
        var resolved = runtime.Resolve();
        NotNull(resolved);
        Equal((GpuRuntime.SourceDownload, $"intel:{Version}", Version), (resolved.Source, resolved.Identity, resolved.Version));
        var snapshot = runtime.Snapshot();
        Equal(("installed", Version, GpuRuntime.SourceDownload, (string?)null, false), (snapshot.State, snapshot.Version, snapshot.Source, snapshot.Problem, snapshot.Updating));
        True(snapshot.Bytes > 0);
        Equal(GpuRuntime.OutcomeInstalled, runtime.LastOutcome);
        Equal(GpuRuntimeReleases.IntelSums, runtime.LastReport!.Packages.Select(p => p.ChecksumSource).Distinct().Single());
        var info = _log.Entries.Where(e => e.Level == LogLevel.Information).Select(e => e.Message).ToList();
        Contains(info, m => m.StartsWith($"Installing Intel's GPU runtime {Version}", Ordinal));
        Contains(info, m => m.StartsWith($"Intel's GPU runtime {Version} installed:", Ordinal));
        DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning);
    }
    [Fact] public async Task A_truncated_library_is_not_resolved() { using var runtime = NewRuntime(); await runtime.InstallAsync(force: false); NotNull(runtime.Resolve()); File.WriteAllText(Combine(Root, "intel", Version, "lib", "libigc.so.2"), "ig"); Null(runtime.Resolve()); Null(runtime.ResolveAndUse()); }
    [Fact] public async Task A_wrong_checksum_is_rejected_before_anything_is_unpacked() {
        _intel.SumOverride["libigdgmm12_22.10.2_amd64.deb"] = new string('0', 64);
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        var snapshot = runtime.Snapshot();
        Equal(("failed", GpuRuntime.Checksum), (snapshot.State, snapshot.Problem));
        Empty(Directory.GetDirectories(Combine(Root, "intel")));
        Equal(0, _intel.Requests(_intel.CoreName));
        Single(_log.Entries, e => e.Level == LogLevel.Warning);
        Null(runtime.Resolve());
        Equal((GpuRuntime.OutcomeFailed, GpuRuntime.Checksum), (runtime.LastOutcome, runtime.LastFailure?.Reason));
    }
    [Fact] public async Task A_checksum_failure_in_discovery_does_not_fall_back_to_the_offline_folder() {
        _intel.SumOverride["libigdgmm12_22.10.2_amd64.deb"] = new string('0', 64);
        WriteOffline(withSums: true);
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        Equal(GpuRuntime.Checksum, runtime.Snapshot().Problem);
        Empty(Directory.GetDirectories(Combine(Root, "intel")));
        var calls = _intel.ApiCalls;
        _now += Mins(5);
        using (var second = NewRuntime()) { await second.InstallAsync(force: false); Equal(GpuRuntime.Checksum, second.LastFailure?.Reason); }
        Equal(calls, _intel.ApiCalls);
        await runtime.TryAgain();
        Equal(GpuRuntime.Checksum, runtime.Snapshot().Problem);
        Empty(Directory.GetDirectories(Combine(Root, "intel")));
    }
    [Fact] public async Task A_package_that_differs_from_its_sum_is_rejected() { _intel.Tamper = _intel.CoreName; using var runtime = NewRuntime(); await runtime.InstallAsync(force: false); Equal(GpuRuntime.Checksum, runtime.Snapshot().Problem); Empty(Directory.GetDirectories(Combine(Root, "intel"))); }
    [Fact] public async Task A_download_longer_than_its_size_stops_and_leaves_no_file() {
        _intel.Oversize = _intel.CoreName;
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        Equal(GpuRuntime.Checksum, runtime.Snapshot().Problem);
        Contains("longer than", runtime.LastFailure?.Detail, Ordinal);
        Empty(Directory.GetDirectories(Combine(Root, "intel")));
        Empty(Directory.GetFiles(Root, "*.deb", SearchOption.AllDirectories));
    }
    [Fact] public async Task A_failed_release_lookup_backs_off_until_try_again() {
        _intel.ApiFails = true;
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        Equal(("failed", GpuRuntime.ReleaseUnavailable), (runtime.Snapshot().State, runtime.Snapshot().Problem));
        Equal(1, _intel.ApiCalls);
        _now += Mins(10);
        await runtime.InstallAsync(force: false);
        Equal(1, _intel.ApiCalls);
        using (var second = NewRuntime()) { await second.InstallAsync(force: false); }
        Equal(1, _intel.ApiCalls);
        await runtime.TryAgain();
        Equal(2, _intel.ApiCalls);
        _intel.ApiFails = false;
        _now += Mins(16);
        await runtime.InstallAsync(force: false);
        Equal("installed", runtime.Snapshot().State);
    }
    [Fact] public async Task A_rate_limit_waits_for_its_reset_even_when_forced() {
        var reset = _now + Hours(1);
        _intel.ApiResponse = () => { var response = new HttpResponseMessage(Forbidden); response.Headers.Add("X-RateLimit-Remaining", "0"); response.Headers.Add("X-RateLimit-Reset", reset.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)); return response; };
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        Equal(GpuRuntime.ReleaseUnavailable, runtime.Snapshot().Problem);
        Equal(1, _intel.ApiCalls);
        _intel.ApiResponse = null;
        _now += Mins(30);
        await runtime.TryAgain();
        Equal(1, _intel.ApiCalls);
        _now += Mins(31);
        await runtime.TryAgain();
        Equal(3, _intel.ApiCalls);
        AssertInstalled(runtime);
    }
    [Fact] public async Task Retry_after_on_a_secondary_rate_limit_is_honoured() {
        _intel.ApiResponse = () => { var response = new HttpResponseMessage(TooManyRequests); response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(Mins(40)); return response; };
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        Equal(1, _intel.ApiCalls);
        _intel.ApiResponse = null;
        _now += Mins(20);
        await runtime.InstallAsync(force: true);
        Equal(1, _intel.ApiCalls);
        _now += Mins(21);
        await runtime.InstallAsync(force: false);
        Equal(3, _intel.ApiCalls);
        AssertInstalled(runtime);
    }
    [Fact] public void Rate_limit_headers_give_the_time_to_ask_again() {
        var now = UtcOff(2026, 11, 30, 12, 0, 0);
        using var reset = new HttpResponseMessage(Forbidden);
        reset.Headers.Add("X-RateLimit-Remaining", "0");
        reset.Headers.Add("X-RateLimit-Reset", "1796040000");
        Equal(DateTimeOffset.FromUnixTimeSeconds(1796040000), GpuRuntimeReleases.RateLimitedUntil(reset, now));
        using var retry = new HttpResponseMessage(Forbidden);
        retry.Headers.Add("Retry-After", "120");
        retry.Headers.Add("X-RateLimit-Remaining", "0");
        retry.Headers.Add("X-RateLimit-Reset", "1796040000");
        Equal(now + Secs(120), GpuRuntimeReleases.RateLimitedUntil(retry, now));
        using var plain = new HttpResponseMessage(Forbidden);
        plain.Headers.Add("X-RateLimit-Remaining", "12");
        Null(GpuRuntimeReleases.RateLimitedUntil(plain, now));
    }
    [Fact] public async Task The_release_is_asked_for_at_most_once_a_day() {
        using (var runtime = NewRuntime()) { await runtime.InstallAsync(force: false); }
        var calls = _intel.ApiCalls;
        Equal(2, calls);
        _now += Hours(23);
        using (var runtime = NewRuntime()) { await runtime.InstallAsync(force: true); Equal(GpuRuntime.OutcomeUpToDate, runtime.LastOutcome); }
        Equal(calls, _intel.ApiCalls);
        _now += Hours(2);
        using (var runtime = NewRuntime()) { await runtime.InstallAsync(force: false); }
        Equal(calls + 2, _intel.ApiCalls);
        Equal(4, _intel.PackageRequests);
    }
    [Fact] public async Task A_stale_release_is_used_when_GitHub_cannot_be_reached_after_a_day() {
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        _intel.ApiFails = true;
        _now += Hours(25);
        await runtime.TryAgain();
        Equal(GpuRuntime.OutcomeUpToDate, runtime.LastOutcome);
        Equal(3, _intel.ApiCalls);
        AssertInstalled(runtime);
        Equal(4, _intel.PackageRequests);
        Contains(_log.Entries, e => e.Level == LogLevel.Information && e.Message.Contains($"using {Version}", Ordinal));
    }
    [Fact] public async Task A_tampered_cached_release_is_ignored() {
        using (var runtime = NewRuntime()) { await runtime.InstallAsync(force: false); }
        var cache = JsonNode.Parse(File.ReadAllText(Combine(Root, "release.json")))!;
        cache["release"]!["packages"]![0]!["url"] =
            $"{GpuRuntimeReleases.ComputeRuntimeDownloads}{Cr}/../../../../../evil/x/releases/download/{Cr}/{_intel.OpenClName}";
        File.WriteAllText(Combine(Root, "release.json"), cache.ToJsonString());
        var calls = _intel.ApiCalls;
        using (var runtime = NewRuntime()) { await runtime.InstallAsync(force: false); Equal(GpuRuntime.OutcomeUpToDate, runtime.LastOutcome); }
        Equal(calls + 2, _intel.ApiCalls);
    }
    [Fact] public async Task Too_little_space_fails_without_downloading() { _free = 100L << 20; using var runtime = NewRuntime(); await runtime.InstallAsync(force: false); Equal(GpuRuntime.NoSpace, runtime.Snapshot().Problem); Equal(0, _intel.PackageRequests); }
    [Fact] public async Task Only_named_entries_are_written() {
        _intel.Extra[GpuRuntimePackageKind.OpenClIcd] =
        [Entry("../../x", "escape"), Entry("/usr/lib/x86_64-linux-gnu/intel-opencl/libigdrcl.so", "absolute"), Entry("usr/lib/x86_64-linux-gnu/intel-opencl/../../../../y", "escape"), Entry("usr/lib/x86_64-linux-gnu/intel-opencl/libother.so", "other"),];
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        var folder = Combine(Root, "intel", Version);
        AssertInstalled(runtime);
        Equal("driver", File.ReadAllText(Combine(folder, "lib", "libigdrcl.so")));
        Equal(LibraryNames.Order(StringComparer.Ordinal), Directory.GetFiles(Combine(folder, "lib")).Select(Path.GetFileName).Where(n => n != "libigc-clang.so.23.0git").Order(StringComparer.Ordinal));
        Empty(Directory.GetFiles(_temp, "x", SearchOption.AllDirectories));
        Empty(Directory.GetFiles(_temp, "y", SearchOption.AllDirectories));
        Empty(Directory.GetFiles(_temp, "libother.so", SearchOption.AllDirectories));
    }
    [Fact] public async Task Links_with_library_names_are_never_written() {
        NotNull(GpuRuntime.LibraryFor(GpuRuntimePackageKind.Gmm, "usr/lib/x86_64-linux-gnu/libigdgmm.so.13.0.0"));
        NotNull(GpuRuntime.LibraryFor(GpuRuntimePackageKind.IgcCore, "usr/local/lib/libiga64.so.3.0.0"));
        _intel.Extra[GpuRuntimePackageKind.Gmm] = [Link("./usr/lib/x86_64-linux-gnu/libigdgmm.so.13.0.0", "/etc/passwd", TarEntryType.SymbolicLink)];
        _intel.Extra[GpuRuntimePackageKind.IgcCore] =
            [Link("./usr/local/lib/libiga64.so.3.0.0", $"./usr/local/lib/libiga64.so.{Igc}+1794319455", TarEntryType.HardLink)];
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        AssertInstalled(runtime);
        var lib = Combine(Root, "intel", Version, "lib");
        False(File.Exists(Combine(lib, "libigdgmm.so.13")));
        False(File.Exists(Combine(lib, "libiga64.so.3")));
        Equal("gmm library", File.ReadAllText(Combine(lib, "libigdgmm.so.12")));
        Equal("iga", File.ReadAllText(Combine(lib, "libiga64.so.2")));
    }
    [Theory] [InlineData(GpuRuntimePackageKind.Gmm, "./usr/lib/x86_64-linux-gnu/libigdgmm.so.13.0.0")]
    [InlineData(GpuRuntimePackageKind.IgcOpenCl, "./usr/local/lib/libopencl-clang.so.14")]
    [InlineData(GpuRuntimePackageKind.IgcCore, "./usr/lib/x86_64-linux-gnu/libigc.so.3.0.0")]
    public async Task A_second_library_for_one_role_fails_the_install(GpuRuntimePackageKind kind, string entry) {
        _intel.Extra[kind] = [Entry(entry, "second")];
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        Equal(GpuRuntime.UnpackFailed, runtime.Snapshot().Problem);
        Empty(Directory.GetDirectories(Combine(Root, "intel")));
        Null(runtime.Resolve());
    }
    [Fact] public void A_link_that_cannot_be_made_is_written_as_a_copy() {
        var packages = new Dictionary<GpuRuntimePackageKind, string>();
        foreach (var name in _intel.Names) { var path = Combine(_temp, name); File.WriteAllBytes(path, _intel.Package(name)); packages[GpuRuntimeReleases.KindOf(name)!.Value] = path; }
        var staging = Combine(_temp, "staging");
        GpuRuntime.Unpack(packages, staging, Combine(_temp, "target"), createLink: (_, _) => throw new IOException("Operation not supported"));
        var copy = new FileInfo(Combine(staging, "lib", "libigc-clang.so.23.0git"));
        Null(copy.LinkTarget);
        Equal("clang", File.ReadAllText(copy.FullName));
        var marker = JsonNode.Parse(File.ReadAllText(Combine(staging, GpuRuntime.MarkerName)))!;
        Equal(copy.Length, marker["files"]!["lib/libigc-clang.so.23.0git"]!.GetValue<long>());
        Empty(marker["links"]!.AsArray());
    }
    [Fact] public async Task A_package_set_missing_a_required_library_installs_nothing() {
        _intel.DropFromOpenCl = "libopencl-clang2.so.22.1";
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        Equal(GpuRuntime.UnpackFailed, runtime.Snapshot().Problem);
        Empty(Directory.GetDirectories(Combine(Root, "intel")));
        Null(runtime.Resolve());
    }
    [Fact] public async Task A_folder_without_the_marker_is_not_resolved_and_is_replaced() {
        var folder = Combine(Root, "intel", Version);
        Directory.CreateDirectory(Combine(folder, "lib"));
        File.WriteAllText(Combine(folder, "lib", "libigdrcl.so"), "half");
        File.WriteAllText(StateFile, $$"""{"current":"{{Version}}"}""");
        using var runtime = NewRuntime();
        Null(runtime.Resolve());
        Equal("missing", runtime.Snapshot().State);
        await runtime.InstallAsync(force: false);
        Equal("driver", File.ReadAllText(Combine(folder, "lib", "libigdrcl.so")));
        Equal(Version, runtime.Resolve()?.Version);
    }
    [Fact] public async Task A_state_that_cannot_be_saved_fails_the_install() {
        using var runtime = NewRuntime();
        runtime.WriteHook = path => {
            if (path.EndsWith("state.json", Ordinal)) { throw new IOException("disk full"); }
        };
        await runtime.InstallAsync(force: false);
        Equal((GpuRuntime.OutcomeFailed, GpuRuntime.UnpackFailed), (runtime.LastOutcome, runtime.LastFailure?.Reason));
        Null(runtime.Resolve());
        False(File.Exists(StateFile));
        Empty(Directory.GetFiles(Combine(Root, "intel"), "*.tmp"));
        runtime.WriteHook = null;
        await runtime.TryAgain();
        Equal(Version, runtime.Resolve()?.Version);
        Equal(4, _intel.PackageRequests);
    }
    [Fact] public async Task Nothing_is_written_when_the_runtime_is_already_the_latest() {
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        var written = File.GetLastWriteTimeUtc(StateFile);
        var files = Directory.GetFiles(Combine(Root, "intel")).Order(StringComparer.Ordinal).ToList();
        await runtime.InstallAsync(force: true);
        Equal(GpuRuntime.OutcomeUpToDate, runtime.LastOutcome);
        Equal(written, File.GetLastWriteTimeUtc(StateFile));
        Equal(files, Directory.GetFiles(Combine(Root, "intel")).Order(StringComparer.Ordinal));
    }
    [Fact] public async Task The_offline_folder_is_used_before_any_download() {
        WriteOffline();
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        AssertInstalled(runtime);
        Equal(0, _intel.PackageRequests);
        True(runtime.LastReport!.Offline);
        Equal(4, Directory.GetFiles(Combine(Root, "offline")).Length);
        Empty(Directory.GetDirectories(Combine(Root, "intel"), "*.download"));
    }
    [Fact] public async Task An_offline_package_with_the_wrong_hash_is_refused() {
        WriteOffline();
        File.WriteAllBytes(Combine(Root, "offline", _intel.GmmName), _intel.Package(_intel.GmmName).Concat(new byte[] { 1 }).ToArray());
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        Equal(GpuRuntime.Checksum, runtime.Snapshot().Problem);
        Empty(Directory.GetDirectories(Combine(Root, "intel")));
        Equal(0, _intel.PackageRequests);
    }
    [Fact] public async Task Offline_without_the_release_list_needs_a_sums_file() {
        _intel.ApiFails = true;
        WriteOffline();
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        Equal(GpuRuntime.Checksum, runtime.Snapshot().Problem);
        WriteSums();
        await runtime.TryAgain();
        Equal(("installed", Version), (runtime.Snapshot().State, runtime.Snapshot().Version));
        Equal(GpuRuntime.SumsFileName, runtime.LastReport!.Packages.Select(p => p.ChecksumSource).Distinct().Single());
        File.WriteAllText(Combine(Root, "offline", GpuRuntime.SumsFileName), $"{new string('1', 64)}  {_intel.CoreName}\n");
        True(runtime.Remove());
        await runtime.TryAgain();
        Equal(GpuRuntime.Checksum, runtime.Snapshot().Problem);
    }
    [Fact] public async Task Newer_offline_packages_win_over_a_stale_cached_release() {
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        var requests = _intel.PackageRequests;
        _intel.Publish("26.48.1.1", "2.44.1");
        WriteOffline(withSums: true);
        _intel.ApiFails = true;
        _now += Hours(25);
        await runtime.TryAgain();
        Equal(GpuRuntime.OutcomeInstalled, runtime.LastOutcome);
        True(runtime.LastReport!.Offline);
        Equal(Newer, runtime.ResolveCandidate()?.Version);
        Equal(Version, runtime.Resolve()?.Version);
        Equal(requests, _intel.PackageRequests);
    }
    [Fact] public async Task Older_offline_packages_lose_to_a_stale_cached_release() {
        _intel.Publish("26.48.1.1", "2.44.1");
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        Equal(Newer, runtime.Resolve()?.Version);
        _intel.Publish(Cr, Igc);
        WriteOffline(withSums: true);
        _intel.ApiFails = true;
        _now += Hours(25);
        await runtime.TryAgain();
        Equal(GpuRuntime.OutcomeUpToDate, runtime.LastOutcome);
        Null(runtime.ResolveCandidate());
        False(Directory.Exists(Combine(Root, "intel", Version)));
    }
    private void WriteOffline(bool withSums = false) {
        var offline = Combine(Root, "offline");
        Directory.CreateDirectory(offline);
        foreach (var name in _intel.Names) { File.WriteAllBytes(Combine(offline, name), _intel.Package(name)); }
        if (withSums) { WriteSums(); }
    }
    private void WriteSums() => File.WriteAllLines(Combine(Root, "offline", GpuRuntime.SumsFileName), _intel.Names.Select(n => $"{Sha(_intel.Package(n))}  {n}"));
    [Fact] public async Task Resolve_takes_the_folder_variable_then_a_system_driver_then_the_download() {
        using (var runtime = NewRuntime()) { Null(runtime.Resolve()); await runtime.InstallAsync(force: false); Equal(GpuRuntime.SourceDownload, runtime.Resolve()?.Source); }
        var driver = Combine(_temp, "usr", "lib", "x86_64-linux-gnu", "intel-opencl", "libigdrcl.so");
        Directory.CreateDirectory(GetDirectoryName(driver)!);
        File.WriteAllText(driver, "system driver");
        Directory.CreateDirectory(SystemVendors);
        File.WriteAllText(Combine(SystemVendors, "nvidia.icd"), "libnvidia-opencl.so.1\n");
        File.WriteAllText(Combine(SystemVendors, "intel.icd"), driver + "\n");
        using (var runtime = NewRuntime()) {
            var system = runtime.Resolve();
            NotNull(system);
            Equal((GpuRuntime.SourceSystem, (string?)null, driver), (system.Source, system.LibraryFolder, system.Driver));
            StartsWith("system:", system.Identity, Ordinal);
            Equal(["intel.icd"], Directory.GetFiles(system.VendorsFolder).Select(Path.GetFileName));
            Equal(GetFullPath(driver) + "\n", File.ReadAllText(Combine(system.VendorsFolder, "intel.icd")));
            using var lease = runtime.ResolveAndUse();
            Equal(GpuRuntime.SourceSystem, lease?.Runtime.Source);
        }
        var folder = Combine(_temp, "baked");
        Directory.CreateDirectory(Combine(folder, "lib"));
        File.WriteAllText(Combine(folder, "lib", "libigdrcl.so"), "baked");
        using (var runtime = NewRuntime(folder)) {
            var baked = runtime.Resolve();
            NotNull(baked);
            Equal((GpuRuntime.SourceFolder, Combine(folder, "lib")), (baked.Source, baked.LibraryFolder));
            StartsWith("folder:", baked.Identity, Ordinal);
            Equal(["lib"], Directory.GetFileSystemEntries(folder).Select(Path.GetFileName));
        }
        using (var runtime = NewRuntime(Combine(_temp, "empty"))) { Null(runtime.Resolve()); Null(runtime.ResolveAndUse()); }
    }
    [Fact] public void An_unreadable_icd_does_not_hide_Intels() {
        var driver = Combine(_temp, "usr", "lib", "x86_64-linux-gnu", "intel-opencl", "libigdrcl.so");
        Directory.CreateDirectory(GetDirectoryName(driver)!);
        File.WriteAllText(driver, "system driver");
        Directory.CreateDirectory(SystemVendors);
        File.WriteAllText(Combine(SystemVendors, "aaa.icd"), "libother.so\n");
        File.WriteAllText(Combine(SystemVendors, "intel.icd"), driver + "\n");
        using var held = new FileStream(Combine(SystemVendors, "aaa.icd"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var runtime = NewRuntime();
        Equal(GpuRuntime.SourceSystem, runtime.Resolve()?.Source);
    }
    [Fact] public void Environment_puts_the_library_folder_first_and_names_the_private_vendors_folder() {
        var download = new GpuRuntimeResolved(GpuRuntime.SourceDownload, "intel:1", "1", "/config/gpu-runtime/intel/1/lib", "/config/gpu-runtime/intel/1/vendors", "/config/gpu-runtime/intel/1/lib/libigdrcl.so");
        Equal(new Dictionary<string, string> { ["OCL_ICD_VENDORS"] = "/config/gpu-runtime/intel/1/vendors", ["LD_LIBRARY_PATH"] = "/config/gpu-runtime/intel/1/lib:/app/openvino", }, GpuRuntime.Environment(download, "/app/openvino"));
        Equal("/config/gpu-runtime/intel/1/lib", GpuRuntime.Environment(download, null)["LD_LIBRARY_PATH"]);
        var system = download with { Source = GpuRuntime.SourceSystem, LibraryFolder = null, VendorsFolder = "/config/gpu-runtime/system/vendors" };
        Equal(new Dictionary<string, string> { ["OCL_ICD_VENDORS"] = "/config/gpu-runtime/system/vendors" }, GpuRuntime.Environment(system, "/app/openvino"));
    }
    [Fact] public async Task A_newer_release_waits_as_a_candidate_until_promoted() {
        using var runtime = NewRuntime();
        await InstallWithCandidate(runtime);
        AssertInstalled(runtime);
        Equal(Version, runtime.Resolve()?.Version);
        Equal(Newer, runtime.Snapshot().Candidate);
        True(Directory.Exists(Combine(Root, "intel", Version)));
        var lease = runtime.ResolveAndUse()!;
        Equal(Version, lease.Runtime.Version);
        False(runtime.Promote("26.0.0.0-igc1.0.0"));
        True(runtime.Promote(Newer));
        Equal(Newer, runtime.Resolve()?.Version);
        Null(runtime.ResolveCandidate());
        True(Directory.Exists(Combine(Root, "intel", Version)));
        lease.Dispose();
        False(Directory.Exists(Combine(Root, "intel", Version)));
        Equal(Newer, runtime.Resolve()?.Version);
    }
    [Fact] public async Task A_promotion_waits_for_a_lease_being_taken() {
        using var runtime = NewRuntime();
        await InstallWithCandidate(runtime);
        Task<bool>? promote = null;
        runtime.AfterResolve = () => { runtime.AfterResolve = null; promote = Task.Run(() => runtime.Promote(Newer)); False(promote.Wait(Ms(300))); };
        using var lease = runtime.ResolveAndUse();
        NotNull(promote);
        True(await promote);
        Equal(Version, lease?.Runtime.Version);
        True(File.Exists(lease!.Runtime.Driver));
        Equal(Newer, runtime.Resolve()?.Version);
        lease.Dispose();
        False(Directory.Exists(Combine(Root, "intel", Version)));
    }
    [Fact] public async Task A_promotion_that_cannot_be_saved_deletes_nothing() {
        using var runtime = NewRuntime();
        await InstallWithCandidate(runtime);
        var state = File.ReadAllText(StateFile);
        runtime.WriteHook = _ => throw new IOException("read-only");
        False(runtime.Promote(Newer));
        False(runtime.Reject(Newer));
        False(runtime.Remove());
        Equal(state, File.ReadAllText(StateFile));
        True(Directory.Exists(Combine(Root, "intel", Version)));
        True(Directory.Exists(Combine(Root, "intel", Newer)));
        Equal(Version, runtime.Resolve()?.Version);
        runtime.WriteHook = null;
        True(runtime.Promote(Newer));
        False(Directory.Exists(Combine(Root, "intel", Version)));
        Equal(Newer, runtime.Resolve()?.Version);
    }
    [Fact] public async Task An_update_shows_as_installed_and_updating() {
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        _intel.Publish("26.48.1.1", "2.44.1");
        _now += Days(2);
        _intel.HoldPackages = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _intel.PackageAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var update = runtime.InstallAsync(force: false);
        await _intel.PackageAsked.Task.WaitAsync(Secs(30));
        var during = runtime.Snapshot();
        Equal(("installed", Version, true), (during.State, during.Version, during.Updating));
        NotNull(during.Percent);
        _intel.HoldPackages.SetResult();
        await update;
        var after = runtime.Snapshot();
        Equal(("installed", Version, false, Newer), (after.State, after.Version, after.Updating, after.Candidate));
    }
    [Fact] public async Task A_rejected_release_is_deleted_and_not_downloaded_again() {
        using var runtime = NewRuntime();
        await InstallWithCandidate(runtime);
        var requests = _intel.PackageRequests;
        False(runtime.Reject(Version));
        True(runtime.Reject(Newer));
        False(Directory.Exists(Combine(Root, "intel", Newer)));
        Equal(Version, runtime.Resolve()?.Version);
        Null(runtime.ResolveCandidate());
        _now += Days(2);
        await runtime.InstallAsync(force: true);
        Equal(requests, _intel.PackageRequests);
        Null(runtime.ResolveCandidate());
        _intel.Publish("26.52.2.2", "2.45.0");
        _now += Days(2);
        await runtime.InstallAsync(force: false);
        Equal("26.52.2.2-igc2.45.0", runtime.ResolveCandidate()?.Version);
    }
    [Fact] public async Task Folders_it_does_not_recognise_are_left_alone() {
        var unknown = Combine(Root, "intel", "99.0.0.0-igc9.9.9");
        Directory.CreateDirectory(Combine(unknown, "lib"));
        File.WriteAllText(Combine(unknown, "lib", "libigdrcl.so"), "newer");
        File.WriteAllText(Combine(unknown, GpuRuntime.MarkerName), string.Empty);
        var notes = Combine(Root, "intel", "notes");
        Directory.CreateDirectory(notes);
        using var runtime = NewRuntime();
        await InstallWithCandidate(runtime);
        True(runtime.Promote(Newer));
        True(runtime.Remove());
        True(Directory.Exists(unknown));
        True(Directory.Exists(notes));
        Equal(["99.0.0.0-igc9.9.9", "notes"], Directory.GetDirectories(Combine(Root, "intel")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }
    [Fact] public async Task Remove_deletes_the_download_and_is_refused_while_it_is_in_use() {
        using var runtime = NewRuntime();
        await runtime.InstallAsync(force: false);
        var written = File.GetLastWriteTimeUtc(StateFile);
        using (var lease = runtime.ResolveAndUse()) { NotNull(lease); False(runtime.Remove()); }
        Equal(written, File.GetLastWriteTimeUtc(StateFile));
        True(runtime.Remove());
        False(Directory.Exists(Combine(Root, "intel", Version)));
        Null(runtime.Resolve());
        Equal("notNeeded", runtime.Snapshot(needed: false).State);
    }
    [Fact] public async Task Starting_after_dispose_does_nothing() { var runtime = NewRuntime(); runtime.Dispose(); await runtime.InstallAsync(force: false); await runtime.TryAgain(); Null(runtime.ResolveAndUse()); Equal(0, _intel.ApiCalls); runtime.Dispose(); }
    [Fact] public async Task Another_owner_blocks_changes_leases_and_installs() {
        using var first = NewRuntime();
        await InstallWithCandidate(first);
        using var second = NewRuntime(ownerWait: Ms(600));
        using (var hold = first.TryTakeOwnership()) {
            NotNull(hold);
            Null(second.TryTakeOwnership());
            Null(second.ResolveAndUse());
            Null(second.ResolveCandidateAndUse());
            False(second.Promote(Newer));
            False(second.Reject(Newer));
            False(second.Remove());
            await second.InstallAsync(force: true);
            Equal((GpuRuntime.OutcomeFailed, GpuRuntime.StoreBusy), (second.LastOutcome, second.LastFailure?.Reason));
            Equal(Newer, first.ResolveCandidate()?.Version);
        }
        using (var lease = first.ResolveAndUse()) { NotNull(lease); Null(second.TryTakeOwnership()); }
        using (var hold = second.TryTakeOwnership()) { NotNull(hold); True(second.Promote(Newer)); }
        Equal(Newer, first.Resolve()?.Version);
        True(File.Exists(Combine(Root, GpuRuntime.OwnerFileName)));
    }
    [Fact] public async Task Two_instances_installing_at_once_download_once() {
        using var first = NewRuntime();
        using var second = NewRuntime();
        await WhenAll(first.InstallAsync(force: false), second.InstallAsync(force: false));
        Equal(4, _intel.PackageRequests);
        Equal(2, _intel.ApiCalls);
        Equal([GpuRuntime.OutcomeInstalled, GpuRuntime.OutcomeUpToDate], new[] { first.LastOutcome, second.LastOutcome }.Order(StringComparer.Ordinal));
        Equal(Version, first.Resolve()?.Version);
        Equal(Version, second.Resolve()?.Version);
        Equal([Version], Directory.GetDirectories(Combine(Root, "intel")).Select(Path.GetFileName));
        using var hold = first.TryTakeOwnership();
        NotNull(hold);
    }
    private static readonly IntelGpu Discrete = new("/dev/dri/renderD129", "0000:03:00.0", Integrated: false, NoAccess: false);
    private static readonly IntelGpu Integrated = new("/dev/dri/renderD128", "0000:00:02.0", Integrated: true, NoAccess: false);
    public static TheoryData<string, bool, string, IntelGpu[], string?, Architecture, bool, string?, bool> Triggers => new() {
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
    [Theory] [MemberData(nameof(Triggers))]
    public void The_trigger_rule(string name, bool enabled, string device, IntelGpu[] gpus, string? variable, Architecture arch, bool folderSet, string? resolved, bool expected) {
        True(expected == GpuRuntime.ShouldInstall(enabled, device, gpus, variable, arch, linux: true, folderSet, resolved), name);
        False(GpuRuntime.ShouldInstall(enabled, device, gpus, variable, arch, linux: false, folderSet, resolved), name);
    }
    [Fact] public void Nothing_is_requested_off_Linux_or_with_the_tier_off() {
        using var runtime = NewRuntime();
        var options = new UpscaleOptions(false, [], 4, 1024, null);
        False(runtime.RequestInstall(options, [Discrete]));
        if (!GpuRuntime.Supported) {
            False(runtime.RequestInstall(options with { Enabled = true }, [Discrete]));
        }
        Equal(0, _intel.ApiCalls);
    }
    [Fact] public async Task A_request_on_every_page_starts_nothing_while_the_runtime_is_the_latest() {
        if (!GpuRuntime.Supported) { return; }
        using var runtime = NewRuntime();
        var options = new UpscaleOptions(true, [], 4, 1024, null);
        True(runtime.RequestInstall(options, [Discrete]));
        await runtime.InstallAsync(force: false);
        AssertInstalled(runtime);
        var calls = _intel.ApiCalls;
        var written = File.GetLastWriteTimeUtc(StateFile);
        for (var i = 0; i < 50; i++) { False(runtime.RequestInstall(options, [Discrete])); }
        using (var restarted = NewRuntime()) { False(restarted.RequestInstall(options, [Discrete])); Null(restarted.LastOutcome); }
        Equal(calls, _intel.ApiCalls);
        Equal(written, File.GetLastWriteTimeUtc(StateFile));
    }
    [Fact] public void Discovery_reads_Intels_release_notes_and_sums() {
        var body = """
            - Used for building runtime
               - [intel/intel-graphics-compiler@v2.43.9](https://github.com/intel/intel-graphics-compiler/releases/tag/v2.43.9)
            wget https://github.com/intel/intel-graphics-compiler/releases/download/v2.43.9/intel-igc-core-2_2.43.9+23453_amd64.deb
            For IGC related sha256 packages sums see [IGC release](https://github.com/intel/intel-graphics-compiler/releases/tag/v2.43.9)
            """;
        Equal("v2.43.9", GpuRuntimeReleases.CompilerTag(body));
        Null(GpuRuntimeReleases.CompilerTag(body + "\nintel/intel-graphics-compiler@v2.42.6"));
        Null(GpuRuntimeReleases.CompilerTag("no compiler here"));
        var sums = GpuRuntimeReleases.ParseSums("""
            Packages' sha256 checksums:
            ```
            552916f771d8ec69a04e88f7c5a760f29c9cb2302dbf721ebde2144eae94817f  intel-igc-core-2_2.43.9+23453_amd64.deb
            AEC09BF2E1F30F6BFB79597A42B3F7D9935C5835C5CFBF863F28CEFF48FC88D6 *intel-igc-opencl-2_2.43.9+23453_amd64.deb
            ```
            """);
        Equal("552916f771d8ec69a04e88f7c5a760f29c9cb2302dbf721ebde2144eae94817f", sums["intel-igc-core-2_2.43.9+23453_amd64.deb"]);
        Equal("aec09bf2e1f30f6bfb79597a42b3f7d9935c5835c5cfbf863f28ceff48fc88d6", sums["intel-igc-opencl-2_2.43.9+23453_amd64.deb"]);
        Equal(GpuRuntimePackageKind.OpenClIcd, GpuRuntimeReleases.KindOf("intel-opencl-icd_26.44.40734.8-0_amd64.deb"));
        Equal(GpuRuntimePackageKind.Gmm, GpuRuntimeReleases.KindOf("libigdgmm12_22.10.2_amd64.deb"));
        Equal(GpuRuntimePackageKind.IgcCore, GpuRuntimeReleases.KindOf("intel-igc-core-2_2.43.9+23453_amd64.deb"));
        Equal(GpuRuntimePackageKind.IgcOpenCl, GpuRuntimeReleases.KindOf("intel-igc-opencl-2_2.43.9+23453_amd64.deb"));
        Null(GpuRuntimeReleases.KindOf("intel-opencl-icd-dbgsym_26.44.40734.8-0_amd64.ddeb"));
        Null(GpuRuntimeReleases.KindOf("intel-igc-core-devel_2.43.9+23453_amd64.deb"));
        Null(GpuRuntimeReleases.KindOf("libze-intel-gpu1_26.44.40734.8-0_amd64.deb"));
        Equal("26.44.40734.8-igc2.43.9", GpuRuntimeReleases.VersionFromFiles("intel-opencl-icd_26.44.40734.8-0_amd64.deb", "intel-igc-core-2_2.43.9+23453_amd64.deb"));
    }
    [Fact] public void A_GitHub_digest_is_used_only_when_Intel_lists_no_sum_and_must_agree_with_Intels() {
        var cr = GpuRuntimeReleases.ParseRelease(_intel.ComputeRuntimeJson());
        var igc = GpuRuntimeReleases.ParseRelease(_intel.CompilerJson());
        var gmm = _intel.Package(_intel.GmmName);
        var release = GpuRuntimeReleases.Build(cr, $"{Sha(_intel.Package(_intel.OpenClName))}  {_intel.OpenClName}\n", igc);
        Equal(GpuRuntimeReleases.GitHubDigest, release.Packages.Single(p => p.Kind == GpuRuntimePackageKind.Gmm).ChecksumSource);
        Equal(Sha(gmm), release.Packages.Single(p => p.Kind == GpuRuntimePackageKind.Gmm).Sha256);
        Equal(GpuRuntimeReleases.IntelSums, release.Packages.Single(p => p.Kind == GpuRuntimePackageKind.OpenClIcd).ChecksumSource);
        True(GpuRuntimeReleases.IsValid(release));
        var disagree = Throws<GpuRuntimeException>(() => GpuRuntimeReleases.Build(cr, $"{new string('a', 64)}  {_intel.GmmName}\n", igc));
        Equal(GpuRuntime.Checksum, disagree.Reason);
        var elsewhere = GpuRuntimeReleases.ParseRelease(_intel.ComputeRuntimeJson().Replace("https://github.com/intel/compute-runtime/releases/download/", "https://example.com/", Ordinal));
        Equal(GpuRuntime.ReleaseUnavailable, Throws<GpuRuntimeException>(() => GpuRuntimeReleases.Build(elsewhere, _intel.Sums(), igc)).Reason);
    }
    [Theory] [InlineData("https://github.com/intel/compute-runtime/releases/download/26.44.40734.8/intel-opencl-icd_26.44.40734.8-0_amd64.deb", true)]
    [InlineData("https://GitHub.com/intel/compute-runtime/releases/download/26.44.40734.8/ww44.sum", true)]
    [InlineData("https://github.com/intel/compute-runtime/releases/download/../../../evil/x/releases/download/a/b.deb", false)]
    [InlineData("https://github.com/intel/compute-runtime/releases/download/26.44/../../../../evil/compute-runtime/releases/download/a/b.deb", false)]
    [InlineData("https://github.com/intel/compute-runtime/releases/download/26.44/%2e%2e/b.deb", false)]
    [InlineData("https://github.com/intel/compute-runtime/releases/download/%2E%2E/%2E%2E/b.deb", false)]
    [InlineData("https://github.com/intel/compute-runtime/releases/download/26.44/./b.deb", true)]
    [InlineData("https://github.com/intel/compute-runtime/releases/download/26.44/sub/b.deb", false)]
    [InlineData("https://github.com/intel/compute-runtime/releases/download/26.44/", false)]
    [InlineData("http://github.com/intel/compute-runtime/releases/download/26.44/b.deb", false)]
    [InlineData("https://github.com:8443/intel/compute-runtime/releases/download/26.44/b.deb", false)]
    [InlineData("https://user@github.com/intel/compute-runtime/releases/download/26.44/b.deb", false)]
    [InlineData("https://github.com.example.com/intel/compute-runtime/releases/download/26.44/b.deb", false)]
    [InlineData("https://github.com/intel/compute-runtime/releases/download/26.44/b.deb?x=1", false)]
    [InlineData("https://github.com/intel/intel-graphics-compiler/releases/download/v2.43.9/b.deb", false)]
    [InlineData("not a url", false)]
    public void Only_files_of_Intels_release_folder_are_downloaded(string url, bool expected) { Equal(expected, GpuRuntimeReleases.IsDownloadUrl(url, GpuRuntimeReleases.ComputeRuntimeDownloads)); }
    [Fact] public void Versions_order_by_compute_runtime_then_compiler() {
        Equal(0, GpuRuntimeReleases.Compare(Version, Version));
        True(GpuRuntimeReleases.Compare(Newer, Version) > 0);
        True(GpuRuntimeReleases.Compare("26.44.40734.8-igc2.44.0", Version) > 0);
        True(GpuRuntimeReleases.Compare("26.44.40734.10-igc2.43.9", Version) > 0);
        True(GpuRuntimeReleases.Compare("25.99.1.1-igc9.0.0", Version) < 0);
        Null(GpuRuntimeReleases.Compare("26.44.x-igc2.43.9", Version));
    }
    internal static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    internal static (string Name, byte[]? Data, TarEntryType Type, string? Link) Entry(string name, string text) => (name, UTF8.GetBytes(text), TarEntryType.RegularFile, null);
    internal static (string Name, byte[]? Data, TarEntryType Type, string? Link) Link(string name, string target, TarEntryType type) => (name, null, type, target);
    internal static byte[] Deb(IEnumerable<(string Name, byte[]? Data, TarEntryType Type, string? Link)> entries, string dataMember = "data.tar.zst") {
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Gnu, leaveOpen: true)) {
            foreach (var (name, data, type, link) in entries) {
                var entry = new GnuTarEntry(type, name) { ModificationTime = UtcOff(2026, 11, 12, 12, 41, 0) };
                if (data is not null) { entry.DataStream = new MemoryStream(data); }
                if (link is not null) { entry.LinkName = link; }
                writer.WriteEntry(entry);
            }
        }
        using var compressor = new ZstdSharp.Compressor();
        var deb = new MemoryStream();
        deb.Write("!<arch>\n"u8);
        Member(deb, "debian-binary", "2.0\n"u8.ToArray());
        Member(deb, "control.tar.zst", compressor.Wrap(new byte[1024]).ToArray());
        Member(deb, dataMember, dataMember switch { "data.tar.zst" => compressor.Wrap(tar.ToArray()).ToArray(), "data.tar.gz" => Gzip(tar.ToArray()), _ => tar.ToArray(), });
        return deb.ToArray();
    }
    private static byte[] Gzip(byte[] data) {
        var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) { gzip.Write(data); }
        return compressed.ToArray();
    }
    internal static void Member(Stream deb, string name, byte[] data) {
        var header = $"{name,-16}{"0",-12}{"0",-6}{"0",-6}{"100644",-8}{data.Length,-10}`\n";
        deb.Write(Encoding.ASCII.GetBytes(header));
        deb.Write(data);
        if (data.Length % 2 == 1) { deb.WriteByte((byte)'\n'); }
    }
    private sealed class FakeIntel(string computeRuntime, string compiler) : HttpMessageHandler {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, int> _requests = [];
        private string _cr = computeRuntime;
        private string _igc = compiler;
        private int _apiCalls;
        public string OpenClName => Names[0];
        public string GmmName => Names[1];
        public string CoreName => Names[2];
        public string[] Names { get; private set; } = NamesFor(computeRuntime, compiler);
        public Dictionary<string, string> SumOverride { get; } = [];
        public Dictionary<GpuRuntimePackageKind, List<(string Name, byte[]? Data, TarEntryType Type, string? Link)>> Extra { get; } = [];
        public string? DropFromOpenCl { get; set; }
        public string? Tamper { get; set; }
        public string? Oversize { get; set; }
        public bool ApiFails { get; set; }
        public Func<HttpResponseMessage?>? ApiResponse { get; set; }
        public TaskCompletionSource? HoldPackages { get; set; }
        public TaskCompletionSource PackageAsked { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ApiCalls => Volatile.Read(ref _apiCalls);
        public int PackageRequests {
            get {
                lock (_gate) { return _requests.Where(r => r.Key.EndsWith(".deb", Ordinal)).Sum(r => r.Value); }
            }
        }
        public int Requests(string name) {
            lock (_gate) { return _requests.Where(r => r.Key.EndsWith("/" + name, Ordinal)).Sum(r => r.Value); }
        }
        private static string[] NamesFor(string cr, string igc) => [$"intel-opencl-icd_{cr}-0_amd64.deb", "libigdgmm12_22.10.2_amd64.deb", $"intel-igc-core-2_{igc}+23453_amd64.deb", $"intel-igc-opencl-2_{igc}+23453_amd64.deb",];
        public void Publish(string cr, string igc) { _cr = cr; _igc = igc; Names = NamesFor(cr, igc); }
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Cr, string Igc, GpuRuntimePackageKind Kind), byte[]> DefaultPackageCache = new();
        public byte[] Package(string name) {
            var kind = GpuRuntimeReleases.KindOf(name)!.Value;
            if (Extra.Count == 0 && DropFromOpenCl is null) { return DefaultPackageCache.GetOrAdd((_cr, _igc, kind), static key => BuildPackage(key.Igc, key.Kind, null, null)); }
            return BuildPackage(_igc, kind, Extra.GetValueOrDefault(kind), DropFromOpenCl);
        }
        private static byte[] BuildPackage(string igc, GpuRuntimePackageKind kind, List<(string Name, byte[]? Data, TarEntryType Type, string? Link)>? extra, string? dropFromOpenCl) {
            var igcFile = $"{igc}+1794319455";
            var entries = kind switch {
                GpuRuntimePackageKind.OpenClIcd => new List<(string, byte[]?, TarEntryType, string?)> {
                    Entry("./etc/OpenCL/vendors/intel.icd", "/usr/lib/x86_64-linux-gnu/intel-opencl/libigdrcl.so\n"),
                    Entry("./usr/lib/x86_64-linux-gnu/intel-opencl/libigdrcl.so", "driver"),
                    Entry("./usr/share/doc/intel-opencl-icd/copyright", "MIT"),
                    Entry("./usr/share/doc/intel-opencl-icd/changelog.Debian.gz", "log"),
                },
                GpuRuntimePackageKind.Gmm => [Entry("./usr/lib/x86_64-linux-gnu/libigdgmm.so.12.10.2", "gmm library"), Link("./usr/lib/x86_64-linux-gnu/libigdgmm.so.12", "libigdgmm.so.12.10.2", TarEntryType.SymbolicLink), Entry("./usr/share/doc/libigdgmm12/copyright", "MIT"),],
                GpuRuntimePackageKind.IgcCore => [Entry("./usr/local/lib/igc2/NOTICES.txt", "notices"), Entry($"./usr/local/lib/libiga64.so.{igcFile}", "iga"), Entry($"./usr/local/lib/libigc.so.{igcFile}", "igc"), Link("./usr/local/lib/libigc.so.2", $"libigc.so.{igcFile}", TarEntryType.SymbolicLink),],
                _ => [Entry("./usr/local/lib/libigc-clang.so.23.0git", "clang"), Entry($"./usr/local/lib/libigdfcl.so.{igcFile}", "fcl"), Entry("./usr/local/lib/libopencl-clang2.so.22.1", "opencl clang"), Link("./usr/local/lib/libigc-clang.so", "libigc-clang.so.23.0git", TarEntryType.SymbolicLink),],
            };
            if (extra is not null) { entries.AddRange(extra); }
            if (kind == GpuRuntimePackageKind.IgcOpenCl && dropFromOpenCl is { } drop) { entries.RemoveAll(e => e.Item1.EndsWith("/" + drop, Ordinal)); }
            return Deb(entries);
        }
        private string Url(string name) => GpuRuntimeReleases.KindOf(name) is GpuRuntimePackageKind.IgcCore or GpuRuntimePackageKind.IgcOpenCl ? $"{GpuRuntimeReleases.CompilerDownloads}v{_igc}/{name}" : $"{GpuRuntimeReleases.ComputeRuntimeDownloads}{_cr}/{name}";
        private object Asset(string name) {
            var data = Package(name);
            return new { name, size = data.Length, browser_download_url = Url(name), digest = "sha256:" + Sha(data) };
        }
        public string Sums() => string.Concat(Names.Take(2).Select(n => $"{SumOverride.GetValueOrDefault(n) ?? Sha(Package(n))} {n}\n"))
            + $"{new string('c', 64)} intel-ocloc_{_cr}-0_amd64.deb\n";
        public string ComputeRuntimeJson() => JsonSerializer.Serialize(new { tag_name = _cr, body = $"- [intel/intel-graphics-compiler@v{_igc}](https://github.com/intel/intel-graphics-compiler/releases/tag/v{_igc})\n" + $"wget {Url(Names[2])}\nwget {Url(Names[3])}\n", assets = new object[] { Asset(Names[0]), Asset(Names[1]),
                new { name = "ww44.sum", size = 700, browser_download_url = $"{GpuRuntimeReleases.ComputeRuntimeDownloads}{_cr}/ww44.sum", digest = (string?)null },
            },
        });
        public string CompilerJson() => JsonSerializer.Serialize(new { tag_name = "v" + _igc, body = "Packages' sha256 checksums:\n```\n" + string.Concat(Names.Skip(2).Select(n => $"{SumOverride.GetValueOrDefault(n) ?? Sha(Package(n))}  {n}\n")) + "```\n", assets = new[] { Asset(Names[2]), Asset(Names[3]) }, });
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var url = request.RequestUri!.ToString();
            lock (_gate) { _requests[url] = _requests.GetValueOrDefault(url) + 1; }
            if (url.StartsWith("https://api.github.com/", Ordinal)) {
                Interlocked.Increment(ref _apiCalls);
                Null(request.Headers.Authorization);
                if (ApiResponse?.Invoke() is { } response) { return FromResult(response); }
                if (ApiFails) { return FromResult(new HttpResponseMessage(InternalServerError)); }
                return FromResult(Text(url == GpuRuntimeReleases.LatestUrl ? ComputeRuntimeJson() : url == GpuRuntimeReleases.CompilerUrl + "v" + _igc ? CompilerJson() : null));
            }
            if (url.EndsWith("/ww44.sum", Ordinal)) { return FromResult(Text(Sums())); }
            var name = Names.FirstOrDefault(n => url == Url(n));
            return name is null ? FromResult(new HttpResponseMessage(NotFound)) : PackageAsync(name, ct);
        }
        private async Task<HttpResponseMessage> PackageAsync(string name, CancellationToken ct) {
            PackageAsked.TrySetResult();
            if (HoldPackages is { } hold) { await hold.Task.WaitAsync(ct); }
            var data = Package(name);
            if (name == Tamper) { data = [.. data]; data[^1] ^= 0xff; }
            return name == Oversize ? new HttpResponseMessage(OK) { Content = new StreamContent(new Unsized(new MemoryStream([.. data, .. new byte[1 << 20]]))) }
                : new HttpResponseMessage(OK) { Content = new ByteArrayContent(data) };
        }
        private sealed class Unsized(Stream inner) : Stream {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
            public override void Flush() {
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
        private static HttpResponseMessage Text(string? body) => body is null ? new HttpResponseMessage(NotFound) : new HttpResponseMessage(OK) { Content = new StringContent(body) };
    }
    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
}
