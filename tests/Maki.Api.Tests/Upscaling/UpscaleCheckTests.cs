using System.Text.Json.Nodes;
using Maki.Core.Images.Upscaling;
namespace Maki.Api.Tests.Upscaling;
public abstract class UpscaleCheckTestBase : IDisposable {
    protected readonly string _temp = Directory.CreateTempSubdirectory("maki-upscale-check-").FullName;
    protected readonly string _pages = Directory.CreateTempSubdirectory("maki-upscale-check-pages-").FullName;
    public void Dispose() {
        foreach (var dir in new[] { _temp, _pages }) {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) {
            }
        }
    }
    private protected (int Code, string Output) Run(string[] args, Dictionary<string, string>? environment = null, CheckHooks? hooks = null) { var output = new StringWriter(); var code = UpscaleCheck.Run(args, output, name => environment?.GetValueOrDefault(name), new NoHttp(), hooks); return (code, output.ToString()); }
    protected static List<JsonObject> Lines(string output) => [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(line => line.StartsWith('{')).Select(line => JsonNode.Parse(line)!.AsObject())];
    protected static string Step(JsonObject line) => line["step"]!.GetValue<string>();
    protected string Pages() { var cbz = Combine(_pages, "c1.cbz"); UpscaleTestKit.WriteCbz(cbz, pages: 2, width: 120, height: 160); return cbz; }
    private protected static CheckHooks CpuWorker() => new(new UpscaleGpuDevice("CPU", "CPU", UpscaleGpuDevice.Discrete), GpuTestKit.Launch(), ProbeChild.Command() is var (executable, prefix) ? (executable, prefix) : null);
    private sealed class NoHttp : IHttpClientFactory {
        public HttpClient CreateClient(string name) => new(new Refuse());
        private sealed class Refuse : HttpMessageHandler { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => FromResult(new HttpResponseMessage(ServiceUnavailable)); }
    }
}
public sealed class UpscaleCheckTests : UpscaleCheckTestBase {
    [Theory] [InlineData]
    [InlineData("bogus")]
    [InlineData("devices", "--threads", "none")]
    [InlineData("bench", "--engine", "cuda")]
    [InlineData("compare", "--models", "waifu")]
    [InlineData("runtime", "--threads", "2")]
    [InlineData("runtime-offline", "--prepare", "--other", "a")]
    [InlineData("runtime", "--config-dir")]
    public void Anything_else_prints_the_usage(params string[] args) { var (code, output) = Run(args); Equal(2, code); StartsWith("Usage: --upscale-check runtime", output, Ordinal); }
    [Fact] public void Gpu_off_refuses() {
        var (code, output) = Run(["runtime", "--config-dir", _temp], new() { [GpuRuntime.GpuVariable] = "0" });
        Equal(1, code);
        Contains(GpuRuntime.GpuVariable, output, Ordinal);
        Empty(Directory.GetFileSystemEntries(_temp));
    }
    [Fact] public void A_runtime_folder_is_reported_and_nothing_is_installed() {
        var folder = Combine(_temp, "baked");
        Directory.CreateDirectory(Combine(folder, "lib"));
        File.WriteAllText(Combine(folder, "lib", GpuRuntime.DriverName), "driver");
        var config = Combine(_temp, "config");
        var (code, output) = Run(["runtime", "--config-dir", config], new() { [GpuRuntime.RuntimeDirVariable] = folder });
        Equal(0, code);
        var json = JsonNode.Parse(output)!;
        Equal("skipped", json["install"]!["outcome"]!.GetValue<string>());
        Equal(GpuRuntime.SourceFolder, json["resolved"]!["source"]!.GetValue<string>());
        False(Directory.Exists(Combine(config, GpuRuntime.FolderName, "intel")));
        var (missing, _) = Run(["runtime", "--config-dir", config], new() { [GpuRuntime.RuntimeDirVariable] = Combine(_temp, "none") });
        Equal(1, missing);
    }
    [Fact] public void Another_owner_refuses() {
        var root = Combine(_temp, GpuRuntime.FolderName);
        using var server = new GpuRuntime(root, null, new OpenVinoTests.ListLogger<GpuRuntime>(), null);
        using var hold = server.TryTakeOwnership();
        NotNull(hold);
        File.WriteAllText(Combine(_temp, UpscaleCheck.MarkerFile), "");
        var (code, output) = Run(["runtime", "--config-dir", _temp]);
        Equal(1, code);
        Contains("Another Maki process", output, Ordinal);
        False(Directory.Exists(Combine(root, "intel")));
    }
    [Theory] [InlineData("runtime")]
    [InlineData("devices")]
    public void A_folder_the_check_did_not_make_is_refused_and_left_alone(string mode) {
        File.WriteAllText(Combine(_temp, "maki.db"), "real");
        var (code, output) = Run([mode, "--config-dir", _temp]);
        Equal(2, code);
        Contains(UpscaleCheck.MarkerFile, output, Ordinal);
        Equal([Combine(_temp, "maki.db")], Directory.GetFileSystemEntries(_temp));
    }
    [Fact] public void A_marked_folder_is_used_again() {
        Null(UpscaleCheck.ClaimConfigDir(Combine(_temp, "new")));
        File.WriteAllText(Combine(_temp, "new", "upscale-engines.json"), "{}");
        Null(UpscaleCheck.ClaimConfigDir(Combine(_temp, "new")));
        NotNull(UpscaleCheck.ClaimConfigDir(Combine(_temp, "new", "upscale-engines.json")));
    }
    [Fact] public void Runtime_without_a_config_dir_works_in_a_temporary_one_and_deletes_it() {
        var (code, output) = Run(["runtime"]);
        Equal(1, code);
        var json = JsonNode.Parse(output[output.IndexOf('{', Ordinal)..])!;
        var dir = json["configDir"]!.GetValue<string>();
        StartsWith(GetTempPath(), dir, OrdinalIgnoreCase);
        False(Directory.Exists(dir));
    }
    [Fact] public void A_failed_install_exits_non_zero() {
        var (code, output) = Run(["runtime", "--config-dir", _temp]);
        Equal(1, code);
        var json = JsonNode.Parse(output[output.IndexOf('{', Ordinal)..])!;
        Equal(GpuRuntime.OutcomeFailed, json["install"]!["outcome"]!.GetValue<string>());
        Equal(GpuRuntime.ReleaseUnavailable, json["install"]!["problem"]!.GetValue<string>());
    }
    [Fact] public void Devices_without_an_intel_gpu_says_so_and_starts_nothing() {
        if (IntelGpuDevices.Find().Count > 0) { return; }
        var (code, output) = Run(["devices", "--config-dir", _temp]);
        Equal(0, code);
        Equal("no Intel GPU", Lines(output).Single(l => Step(l) == "devices")["result"]!.GetValue<string>());
        False(Directory.Exists(Combine(_temp, GpuRuntime.FolderName)));
    }
    [Theory] [InlineData("compare")]
    [InlineData("runtime-update")]
    public void The_gpu_modes_skip_without_an_intel_gpu(string mode) {
        if (IntelGpuDevices.Find().Count > 0) { return; }
        var (code, output) = Run([mode, "--config-dir", _temp]);
        Equal(0, code);
        Contains(Lines(output), l => l["result"]?.GetValue<string>() == "no Intel GPU");
    }
    [Fact] public void The_gpu_modes_refuse_with_the_gpu_turned_off() {
        var (code, output) = Run(["compare", "--config-dir", _temp], new() { [GpuRuntime.GpuVariable] = "0" });
        Equal(1, code);
        Equal("refused", Step(Lines(output).Single()));
    }
    [Fact] public void A_tile_past_four_levels_is_found_where_it_is() {
        var tiles = UpscaleTiling.Plan(600, 300, multiple: 4, tile: UpscaleTiling.GpuTileSize);
        var a = new OnnxPageUpscaler.StitchedPage(new byte[1200 * 600 * 3], 1200, 600, 3);
        var b = a with { Pixels = (byte[])a.Pixels.Clone() };
        var last = tiles[^1];
        b.Pixels[((last.Y * 2 + 3) * 1200 + last.X * 2 + 5) * 3 + 1] = 5;
        var diffs = tiles.Select(tile => UpscaleCheckEngines.TileDifference(a, b, tile, 2)).ToArray();
        Equal(5, diffs[^1]);
        All(diffs[..^1], d => Equal(0, d));
    }
    [Fact] public void Runtime_offline_without_packages_says_to_prepare_first() { var (code, output) = Run(["runtime-offline", "--config-dir", _temp]); Equal(1, code); Contains("--prepare", Lines(output).Single()["detail"]!.GetValue<string>(), Ordinal); }
    [Theory] [InlineData("26.44.40734.8-igc2.43.9", "25.44.40734.8-igc2.43.9")]
    public void An_older_version_sorts_below(string version, string older) { Equal(older, UpscaleCheck.OlderVersion(version)); }
    [Fact] public void Mixed_pages_change_size_every_page_then_every_four() { var sizes = Enumerable.Range(0, 20).Select(i => UpscaleCheckEngines.MixedSize(i, 20)).ToArray(); Equal([0, 1, 2, 3, 4, 5, 0, 1, 2, 3], sizes[..10]); Equal([0, 0, 0, 0, 1, 1, 1, 1, 2, 2], sizes[10..]); }
}
public sealed class UpscaleCheckCompareTests : UpscaleCheckTestBase {
    [ProbeChildFact]
    public void Compare_through_the_worker_finds_every_tile_equal_to_onnx_runtime_in_process() {
        var hooks = CpuWorker() with {
            SyntheticPages =
            [("portrait", new Raster(120, 160, new Rgba(40, 80, 120), bands: 3)), ("tiled", new Raster(240, 240, new Rgba(90, 130, 170), bands: 3)), ("landscape", new Raster(160, 120, new Rgba(120, 60, 180), bands: 3)),],
        };
        var (code, output) = Run(["compare", "--config-dir", _temp, "--models", "maki-2x", "--pages", Pages(), "--threads", "4"], hooks: hooks);
        Equal(0, code);
        var pages = Lines(output).Where(l => Step(l) == "page").ToList();
        Equal(2 + hooks.SyntheticPages.Count, pages.Count);
        All(pages, page => Equal(0, page["maxDifference"]!.GetValue<int>()));
        Contains(pages, page => page["shape"]!.GetValue<string>() == "280x280");
        True(Lines(output).Single(l => Step(l) == "result")["ok"]!.GetValue<bool>());
    }
}
public sealed class UpscaleCheckCompareErrorsTests : UpscaleCheckTestBase {
    [ProbeChildFact]
    public void Compare_stops_at_a_tile_past_four_levels_and_says_where() {
        var hooks = CpuWorker() with { GpuLaunch = GpuTestKit.Launch(skew: 9), SyntheticPages = [("small", new Raster(120, 160, new Rgba(40, 80, 120), bands: 3))], };
        var (code, output) = Run(["compare", "--config-dir", _temp, "--models", "maki-2x", "--threads", "4"], hooks: hooks);
        Equal(1, code);
        var lines = Lines(output);
        var stop = lines.Single(l => Step(l) == "stop");
        Equal("maki-2x", stop["model"]!.GetValue<string>());
        Equal(9, stop["difference"]!.GetValue<int>());
        NotNull(stop["shape"]);
        NotNull(stop["tile"]);
        DoesNotContain(lines, l => Step(l) == "result");
    }
    [ProbeChildFact]
    public void Compare_fails_when_a_model_cannot_be_loaded_and_names_it() {
        var hooks = CpuWorker() with { SyntheticPages = [("small", new Raster(120, 160, new Rgba(40, 80, 120), bands: 3))], };
        var (code, output) = Run(["compare", "--config-dir", _temp, "--models", "maki-2x,span-s", "--threads", "4"], hooks: hooks);
        Equal(1, code);
        var result = Lines(output).Single(l => Step(l) == "result");
        False(result["ok"]!.GetValue<bool>());
        Equal(["maki-2x"], result["modelsRun"]!.AsArray().Select(m => m!.GetValue<string>()));
        Equal(["span-s"], result["modelsNotLoaded"]!.AsArray().Select(m => m!.GetValue<string>()));
    }
}
public sealed class UpscaleCheckMixedTests : UpscaleCheckTestBase {
    [ProbeChildFact]
    public void Mixed_stops_at_the_deadline_and_still_prints_its_summary() {
        var (code, output) = Run(["mixed", "--config-dir", _temp, "--models", "maki-2x", "--count", "50", "--threads", "2", "--deadline", "1"], hooks: CpuWorker());
        Equal(1, code);
        var summary = Lines(output).Single(l => Step(l) == "summary");
        True(summary["stoppedEarly"]!.GetValue<bool>());
        Equal(0, summary["pages"]!.GetValue<int>());
    }
    [ProbeChildFact]
    public void Mixed_counts_the_recompiles_as_the_page_size_changes() {
        var hooks = CpuWorker() with { MixedSizes = [(120, 160), (160, 120), (200, 200), (120, 240)], };
        var (code, output) = Run(["mixed", "--config-dir", _temp, "--models", "maki-2x", "--count", "4", "--threads", "4"], hooks: hooks);
        Equal(0, code);
        var summary = Lines(output).Single(l => Step(l) == "summary");
        Equal(4, summary["pages"]!.GetValue<int>());
        Equal(3, summary["pagesWithACompile"]!.GetValue<int>());
    }
}
public sealed class UpscaleCheckBenchTests : UpscaleCheckTestBase {
    [ProbeChildFact]
    public void Pages_over_the_pixel_cap_are_skipped_before_they_are_decoded() {
        var cbz = Combine(_pages, "big.cbz");
        Directory.CreateDirectory(GetDirectoryName(cbz)!);
        using (var zip = ZipFile.Open(cbz, ZipArchiveMode.Create)) {
            foreach (var (name, width, height) in new[] { ("001.png", 4100, 4000), ("002.png", 120, 160) }) { using var entry = zip.CreateEntry(name).Open(); entry.Write(new Raster(width, height, new Rgba(30, 60, 90), bands: 3).EncodePng(compression: 1)); }
        }
        var (code, output) = Run(["bench", "--engine", "ort", "--config-dir", _temp, "--models", "maki-2x", "--pages", cbz, "--threads", "2"]);
        Equal(0, code);
        var lines = Lines(output);
        var skipped = lines.Single(l => Step(l) == "page-skipped");
        Equal("big.cbz/001.png", skipped["page"]!.GetValue<string>());
        Equal(4100, skipped["width"]!.GetValue<int>());
        Equal(["big.cbz/002.png"], lines.Where(l => Step(l) == "page").Select(l => l["page"]!.GetValue<string>()));
    }
    [ProbeChildFact]
    public void Bench_runs_each_engine_in_a_child_both_ways_and_compares_them_with_onnx_runtime() {
        var (code, output) = Run(["bench", "--config-dir", _temp, "--models", "maki-2x", "--pages", Pages(), "--threads", "2"], hooks: CpuWorker() with { GpuDevice = null });
        Equal(0, code);
        var lines = Lines(output);
        Equal(2, lines.Count(l => Step(l) == "summary" && l["engine"]!.GetValue<string>() == "ort"));
        var ort = lines.Single(l => Step(l) == "result" && l["engine"]!.GetValue<string>() == "ort");
        Equal(1, ort["tilesSpeedup"]!.GetValue<double>());
        Equal(2, ort["runs"]!.GetValue<int>());
        All(lines.Where(l => Step(l) == "page"), page => Equal("Ready", page["outcome"]!.GetValue<string>()));
    }
    [ProbeChildFact]
    public void Lifecycle_on_the_worker_reads_memory_after_the_burst_the_release_and_the_unload() {
        var (code, output) = Run(["lifecycle", "--engine", "gpu", "--config-dir", _temp, "--models", "maki-2x", "--pages", Pages(), "--count", "2", "--threads", "2"], hooks: CpuWorker());
        Equal(0, code);
        var summary = Lines(output).Single(l => Step(l) == "summary");
        NotNull(summary["afterBurst"]?["rssMb"]);
        NotNull(summary["afterRelease"]?["rssMb"]);
        NotNull(summary["afterUnload"]?["rssMb"]);
        NotNull(summary["workerWhileWorking"]?["rssBytes"]);
        True(summary["workerExited"]!.GetValue<bool>());
    }
}
