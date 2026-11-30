using System.Text.Json.Nodes;
using Maki.Api.Services.Upscaling;
using Maki.Core.Images.Upscaling;

namespace Maki.Api.Tests.Upscaling;

public sealed class UpscaleCheckTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("maki-upscale-check-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_temp, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private (int Code, string Output) Run(string[] args, Dictionary<string, string>? environment = null, CheckHooks? hooks = null)
    {
        var output = new StringWriter();
        var code = UpscaleCheck.Run(args, output, name => environment?.GetValueOrDefault(name), new NoHttp(), hooks);
        return (code, output.ToString());
    }

    /// <summary>Each JSON line a mode printed.</summary>
    private static List<JsonObject> Lines(string output) =>
        [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith('{'))
            .Select(line => JsonNode.Parse(line)!.AsObject())];

    private static string Step(JsonObject line) => line["step"]!.GetValue<string>();

    private string Pages()
    {
        var cbz = Path.Combine(_temp, "pages", "c1.cbz");
        UpscaleTestKit.WriteCbz(cbz, pages: 2, width: 120, height: 160);
        return cbz;
    }

    /// <summary>The GPU worker with ONNX Runtime standing in for the GPU, on the device <c>CPU</c>.</summary>
    private static CheckHooks CpuWorker() => new(new UpscaleGpuDevice("CPU", "CPU", UpscaleGpuDevice.Discrete), GpuTestKit.Launch(),
        ProbeChild.Command() is var (executable, prefix) ? (executable, prefix) : null);

    [Theory]
    [InlineData]
    [InlineData("bogus")]
    [InlineData("devices", "--threads", "none")]
    [InlineData("bench", "--engine", "cuda")]
    [InlineData("compare", "--models", "waifu")]
    [InlineData("runtime", "--threads", "2")]
    [InlineData("runtime-offline", "--prepare", "--other", "a")]
    [InlineData("runtime", "--config-dir")]
    [InlineData("runtime", "--config-dir", "a", "b")]
    [InlineData("runtime", "--other", "a")]
    [InlineData("runtime", "extra")]
    public void Anything_else_prints_the_usage(params string[] args)
    {
        var (code, output) = Run(args);
        Assert.Equal(2, code);
        Assert.StartsWith("Usage: --upscale-check runtime", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Gpu_off_refuses()
    {
        var (code, output) = Run(["runtime", "--config-dir", _temp], new() { [GpuRuntime.GpuVariable] = "0" });
        Assert.Equal(1, code);
        Assert.Contains(GpuRuntime.GpuVariable, output, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(_temp));
    }

    [Fact]
    public void A_runtime_folder_is_reported_and_nothing_is_installed()
    {
        var folder = Path.Combine(_temp, "baked");
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        File.WriteAllText(Path.Combine(folder, "lib", GpuRuntime.DriverName), "driver");
        var config = Path.Combine(_temp, "config");

        var (code, output) = Run(["runtime", "--config-dir", config], new() { [GpuRuntime.RuntimeDirVariable] = folder });
        Assert.Equal(0, code);
        var json = JsonNode.Parse(output)!;
        Assert.Equal("skipped", json["install"]!["outcome"]!.GetValue<string>());
        Assert.Equal(GpuRuntime.SourceFolder, json["resolved"]!["source"]!.GetValue<string>());
        Assert.False(Directory.Exists(Path.Combine(config, GpuRuntime.FolderName, "intel")));

        var (missing, _) = Run(["runtime", "--config-dir", config], new() { [GpuRuntime.RuntimeDirVariable] = Path.Combine(_temp, "none") });
        Assert.Equal(1, missing);
    }

    [Fact]
    public void Another_owner_refuses()
    {
        var root = Path.Combine(_temp, GpuRuntime.FolderName);
        using var server = new GpuRuntime(root, null, new OpenVinoTests.ListLogger<GpuRuntime>(), null);
        using var hold = server.TryTakeOwnership();
        Assert.NotNull(hold);

        var (code, output) = Run(["runtime", "--config-dir", _temp]);
        Assert.Equal(1, code);
        Assert.Contains("Another Maki process", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(root, "intel")));
    }

    [Fact]
    public void A_failed_install_exits_non_zero()
    {
        var (code, output) = Run(["runtime", "--config-dir", _temp]);
        Assert.Equal(1, code);
        var json = JsonNode.Parse(output[output.IndexOf('{', StringComparison.Ordinal)..])!;
        Assert.Equal(GpuRuntime.OutcomeFailed, json["install"]!["outcome"]!.GetValue<string>());
        Assert.Equal(GpuRuntime.ReleaseUnavailable, json["install"]!["problem"]!.GetValue<string>());
    }

    [Fact]
    public void Devices_without_an_intel_gpu_says_so_and_starts_nothing()
    {
        if (IntelGpuDevices.Find().Count > 0)
        {
            return;
        }

        var (code, output) = Run(["devices", "--config-dir", _temp]);

        Assert.Equal(0, code);
        Assert.Equal("no Intel GPU", Lines(output).Single(l => Step(l) == "devices")["result"]!.GetValue<string>());
        Assert.False(Directory.Exists(Path.Combine(_temp, GpuRuntime.FolderName)));
    }

    [Theory]
    [InlineData("compare")]
    [InlineData("mixed")]
    [InlineData("runtime-update")]
    public void The_gpu_modes_skip_without_an_intel_gpu(string mode)
    {
        if (IntelGpuDevices.Find().Count > 0)
        {
            return;
        }

        var (code, output) = Run([mode, "--config-dir", _temp]);

        Assert.Equal(0, code);
        Assert.Contains(Lines(output), l => l["result"]?.GetValue<string>() == "no Intel GPU");
    }

    [Fact]
    public void The_gpu_modes_refuse_with_the_gpu_turned_off()
    {
        var (code, output) = Run(["compare", "--config-dir", _temp], new() { [GpuRuntime.GpuVariable] = "0" });

        Assert.Equal(1, code);
        Assert.Equal("refused", Step(Lines(output).Single()));
    }

    [ProbeChildFact]
    public void Compare_through_the_worker_finds_every_tile_equal_to_onnx_runtime_in_process()
    {
        var (code, output) = Run(["compare", "--config-dir", _temp, "--models", "maki-2x", "--pages", Pages(), "--threads", "2"],
            hooks: CpuWorker());

        Assert.Equal(0, code);
        var pages = Lines(output).Where(l => Step(l) == "page").ToList();
        Assert.Equal(2 + UpscaleCheckEngines.SyntheticPages().Count(), pages.Count);
        Assert.All(pages, page => Assert.Equal(0, page["maxDifference"]!.GetValue<int>()));
        Assert.Contains(pages, page => page["shape"]!.GetValue<string>() == "280x280");
        Assert.True(Lines(output).Single(l => Step(l) == "result")["ok"]!.GetValue<bool>());
    }

    [Fact]
    public void A_tile_past_four_levels_is_found_where_it_is()
    {
        var tiles = UpscaleTiling.Plan(600, 300, multiple: 4, tile: UpscaleTiling.GpuTileSize);
        var a = new OnnxPageUpscaler.StitchedPage(new byte[1200 * 600 * 3], 1200, 600, 3);
        var b = a with { Pixels = (byte[])a.Pixels.Clone() };
        var last = tiles[^1];
        b.Pixels[((last.Y * 2 + 3) * 1200 + last.X * 2 + 5) * 3 + 1] = 5;

        var diffs = tiles.Select(tile => UpscaleCheckEngines.TileDifference(a, b, tile, 2)).ToArray();

        Assert.Equal(5, diffs[^1]);
        Assert.All(diffs[..^1], d => Assert.Equal(0, d));
    }

    [ProbeChildFact]
    public void Bench_runs_each_engine_in_a_child_both_ways_and_compares_them_with_onnx_runtime()
    {
        var (code, output) = Run(["bench", "--config-dir", _temp, "--models", "maki-2x", "--pages", Pages(), "--threads", "2"],
            hooks: CpuWorker() with { GpuDevice = null });

        Assert.Equal(0, code);
        var lines = Lines(output);
        Assert.Equal(2, lines.Count(l => Step(l) == "summary" && l["engine"]!.GetValue<string>() == "ort"));
        var ort = lines.Single(l => Step(l) == "result" && l["engine"]!.GetValue<string>() == "ort");
        Assert.Equal(1, ort["tilesSpeedup"]!.GetValue<double>());
        Assert.Equal(2, ort["runs"]!.GetValue<int>());
        Assert.All(lines.Where(l => Step(l) == "page"), page => Assert.Equal("Ready", page["outcome"]!.GetValue<string>()));
    }

    [ProbeChildFact]
    public void Lifecycle_on_the_worker_reads_memory_after_the_burst_the_release_and_the_unload()
    {
        var (code, output) = Run(["lifecycle", "--engine", "gpu", "--config-dir", _temp, "--models", "maki-2x", "--pages", Pages(),
            "--count", "2", "--threads", "2"], hooks: CpuWorker());

        Assert.Equal(0, code);
        var summary = Lines(output).Single(l => Step(l) == "summary");
        Assert.NotNull(summary["afterBurst"]?["rssMb"]);
        Assert.NotNull(summary["afterRelease"]?["rssMb"]);
        Assert.NotNull(summary["afterUnload"]?["rssMb"]);
        Assert.NotNull(summary["workerWhileWorking"]?["rssBytes"]);
        Assert.True(summary["workerExited"]!.GetValue<bool>());
    }

    [ProbeChildFact]
    public void Mixed_counts_the_recompiles_as_the_page_size_changes()
    {
        var (code, output) = Run(["mixed", "--config-dir", _temp, "--models", "maki-2x", "--count", "4", "--threads", "2"],
            hooks: CpuWorker());

        Assert.Equal(0, code);
        var summary = Lines(output).Single(l => Step(l) == "summary");
        Assert.Equal(4, summary["pages"]!.GetValue<int>());
        Assert.Equal(3, summary["pagesWithACompile"]!.GetValue<int>());
    }

    [Fact]
    public void Runtime_offline_without_packages_says_to_prepare_first()
    {
        var (code, output) = Run(["runtime-offline", "--config-dir", _temp]);

        Assert.Equal(1, code);
        Assert.Contains("--prepare", Lines(output).Single()["detail"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("26.44.40734.8-igc2.43.9", "25.44.40734.8-igc2.43.9")]
    public void An_older_version_sorts_below(string version, string older)
    {
        Assert.Equal(older, UpscaleCheck.OlderVersion(version));
    }

    [Fact]
    public void Mixed_pages_change_size_every_page_then_every_four()
    {
        var sizes = Enumerable.Range(0, 20).Select(i => UpscaleCheckEngines.MixedSize(i, 20)).ToArray();

        Assert.Equal([0, 1, 2, 3, 4, 5, 0, 1, 2, 3], sizes[..10]);
        Assert.Equal([0, 0, 0, 0, 1, 1, 1, 1, 2, 2], sizes[10..]);
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Refuse());

        private sealed class Refuse : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        }
    }
}
