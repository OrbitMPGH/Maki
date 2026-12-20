using System.Diagnostics;
using Maki.Core.Images.Upscaling;
using Xunit.Abstractions;
namespace Maki.Api.Tests.Upscaling;
public sealed class UpscaleProbeTests(ITestOutputHelper output) {
    private static readonly UpscaleModelCatalog Catalog = new();
    private static string Bundled(UpscaleModelId id) => Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder, Catalog.Get(id).FileName);
    private static UpscaleProbe Probe() => ProbeChild.Command() is var (executable, prefix) ? new UpscaleProbe(NullLogger.Instance, executable, prefix) : throw new InvalidOperationException("Maki.Api is not in the test output.");
    private static UpscaleProbeRequest Ort(double seconds = 0, string? path = null) => new(UpscaleOptions.OnnxRuntimeEngine, "maki-2x", path ?? Bundled(UpscaleModelId.Maki2x), Threads: 4, Seconds: seconds);
    private static UpscaleProbeRequest OpenVino(bool pinned, string model = "maki-2x", double seconds = 0.5) {
        var info = Catalog.Get(UpscaleModelId.Parse(model));
        var choice = UpscaleEngines.OpenVinoCpu(info, threads: 2, physicalCores: 2, pinned);
        return new UpscaleProbeRequest(UpscaleOptions.OpenVinoEngine, model, Bundled(info.Id), Threads: 2, choice.TileSize, Square: true, Streams: choice.Streams, Pinned: pinned, Seconds: seconds);
    }
    [Fact] public void The_child_writes_exactly_one_json_line() {
        var writer = new StringWriter();
        var code = UpscaleProbe.RunChild(JsonSerializer.Serialize(Ort(), UpscaleProbe.Json), writer);
        var lines = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Single(lines);
        var result = UpscaleProbe.Parse(writer.ToString())!;
        output.WriteLine(lines[0]);
        Equal((0, true), (code, result.Ok));
        True(result.Tiles > 0);
        Equal(1, result.Passes);
    }
    [Theory] [InlineData("not json")]
    [InlineData("{\"kind\":\"elsewhere\",\"engine\":\"openvino\",\"model\":\"maki-2x\",\"path\":\"x\",\"threads\":1}")]
    public void A_bad_request_fails_with_one_line_and_exit_1(string request) {
        var writer = new StringWriter();
        Equal(1, UpscaleProbe.RunChild(request, writer));
        Single(writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Equal((false, UpscaleProbe.Failed), (UpscaleProbe.Parse(writer.ToString())!.Ok, UpscaleProbe.Parse(writer.ToString())!.Reason));
    }
    [Fact] public void A_sample_request_times_a_few_tiles_and_counts_the_page() {
        var writer = new StringWriter();
        var code = UpscaleProbe.RunChild(JsonSerializer.Serialize(Ort() with { SampleTiles = 6 }, UpscaleProbe.Json), writer);
        var result = UpscaleProbe.Parse(writer.ToString())!;
        output.WriteLine(writer.ToString());
        Equal((0, true, 6), (code, result.Ok, result.Tiles));
        True(result.SecondsPerTile > 0);
        True(result.PageTiles > 6);
    }
    [Fact] public void Output_after_the_json_line_does_not_hide_it() {
        var stdout = "loading plugins\n{\"ok\":true,\"tiles\":12}\n[ WARN ] something a library printed at exit\n\n";
        var parsed = UpscaleProbe.Parse(stdout);
        Equal((true, 12), (parsed!.Ok, parsed.Tiles));
        Null(UpscaleProbe.Parse("no json here\n{ not json either"));
    }
    [Theory] [InlineData(0, "{\"ok\":true}", true, null)]
    [InlineData(2, "{\"ok\":false,\"reason\":\"wrongOutput\",\"maxDifference\":9}", false, UpscaleProbe.WrongOutput)]
    [InlineData(1, "{\"ok\":false,\"reason\":\"failed\",\"error\":\"boom\"}", false, UpscaleProbe.Failed)]
    [InlineData(0, "{\"ok\":false,\"reason\":\"failed\",\"error\":\"boom\"}", false, UpscaleProbe.Failed)]
    [InlineData(1, "", false, UpscaleProbe.Failed)]
    [InlineData(2, "", false, UpscaleProbe.Crashed)]
    [InlineData(-1, "{\"ok\":true}", false, UpscaleProbe.Crashed)]
    public void An_exit_code_and_its_line_map_to_a_reason(int code, string stdout, bool passed, string? reason) {
        var result = UpscaleProbe.Interpret(code, stdout + "\ntrailing noise\n", "an error line");
        Equal((passed, reason), (result.Passed, result.Reason));
        if (reason == UpscaleProbe.WrongOutput) { Contains("9 levels", result.Detail, Ordinal); }
    }
    [Fact] public void The_default_command_is_the_apphost_or_dotnet_with_the_entry_assembly() {
        var host = Combine("app", OperatingSystem.IsWindows() ? "Maki.Api.exe" : "Maki.Api");
        var dotnet = Combine("usr", "share", "dotnet", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var entry = Combine("app", "Maki.Api.dll");
        var apphost = UpscaleProbe.DefaultCommand(host, entry)!.Value;
        Equal(host, apphost.Executable);
        Empty(apphost.Prefix);
        var underDotnet = UpscaleProbe.DefaultCommand(dotnet, entry)!.Value;
        Equal(dotnet, underDotnet.Executable);
        Equal([entry], underDotnet.Prefix);
        Null(UpscaleProbe.DefaultCommand(dotnet, null));
        Null(UpscaleProbe.DefaultCommand(null, entry));
        var start = UpscaleProbe.StartInfo(dotnet, [entry], Ort());
        Equal(dotnet, start.FileName);
        Equal([entry, UpscaleProbe.Argument], start.ArgumentList.Take(2));
        Equal("maki-2x", JsonSerializer.Deserialize<UpscaleProbeRequest>(start.ArgumentList[2], UpscaleProbe.Json)!.Model);
        Equal(3, start.ArgumentList.Count);
    }
    [Fact] public void A_child_is_given_time_for_the_work_it_was_asked_for() {
        Equal(Secs(60), UpscaleProbe.DefaultTimeout(Ort()));
        Equal(Secs(60 + 2 + 40), UpscaleProbe.DefaultTimeout(Ort(seconds: 2) with { ExpectedSeconds = 10 }));
    }
}
public sealed class UpscaleProbeChildTests(ITestOutputHelper output) {
    private static readonly UpscaleModelCatalog Catalog = new();
    private static string Bundled(UpscaleModelId id) => Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder, Catalog.Get(id).FileName);
    private static UpscaleProbe Probe() => ProbeChild.Command() is var (executable, prefix) ? new UpscaleProbe(NullLogger.Instance, executable, prefix) : throw new InvalidOperationException("Maki.Api is not in the test output.");
    private static UpscaleProbeRequest Ort(double seconds = 0, string? path = null) => new(UpscaleOptions.OnnxRuntimeEngine, "maki-2x", path ?? Bundled(UpscaleModelId.Maki2x), Threads: 4, Seconds: seconds);
    private static UpscaleProbeRequest OpenVino(bool pinned, string model = "maki-2x", double seconds = 0.5) {
        var info = Catalog.Get(UpscaleModelId.Parse(model));
        var choice = UpscaleEngines.OpenVinoCpu(info, threads: 2, physicalCores: 2, pinned);
        return new UpscaleProbeRequest(UpscaleOptions.OpenVinoEngine, model, Bundled(info.Id), Threads: 2, choice.TileSize, Square: true, Streams: choice.Streams, Pinned: pinned, Seconds: seconds);
    }
    [Fact] public async Task An_onnx_runtime_run_passes_and_reports_tiles_a_second() {
        using var probe = Probe();
        var result = await probe.RunAsync(Ort(seconds: 0.5), default);
        output.WriteLine(JsonSerializer.Serialize(result, UpscaleProbe.Json));
        True(result.Passed, result.Detail);
        True(result.Output!.TilesPerSecond > 0);
        True(result.Output.Passes >= 1);
    }
    [Fact] public async Task A_child_started_as_dotnet_with_the_entry_assembly_passes() {
        var dll = Combine(AppContext.BaseDirectory, "Maki.Api.dll");
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } path && File.Exists(path) ? path : Combine(GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var command = UpscaleProbe.DefaultCommand(GetFullPath(host), dll);
        True(File.Exists(command!.Value.Executable), command.Value.Executable);
        using var probe = new UpscaleProbe(NullLogger.Instance, command.Value.Executable, command.Value.Prefix);
        var result = await probe.RunAsync(Ort(), default);
        True(result.Passed, result.Detail);
        True(result.Output!.Tiles > 0);
    }
    [ProbeChildFact]
    public async Task A_missing_model_fails_with_a_reason_and_a_non_zero_exit() {
        using var probe = Probe();
        var result = await probe.RunAsync(Ort(path: Combine(GetTempPath(), "no-such-model.onnx")), default);
        Equal((false, UpscaleProbe.Failed), (result.Passed, result.Reason));
        Contains("FileNotFoundException", result.Detail, Ordinal);
    }
    [ProbeChildFact]
    public async Task A_child_killed_mid_run_is_crashed() {
        using var probe = Probe();
        probe.Started = process => _ = Task.Delay(500).ContinueWith(_ => { try { process.Kill(); } catch (InvalidOperationException) { } }, TaskScheduler.Default);
        var result = await probe.RunAsync(Ort(seconds: 30), default);
        output.WriteLine(result.Detail);
        Equal((false, UpscaleProbe.Crashed), (result.Passed, result.Reason));
    }
    [ProbeChildFact]
    public async Task A_child_that_does_not_answer_in_time_is_killed() {
        using var probe = Probe();
        probe.TimeoutOf = _ => Secs(1);
        var clock = Stopwatch.StartNew();
        var result = await probe.RunAsync(Ort(seconds: 30), default);
        Equal((false, UpscaleProbe.TimedOut), (result.Passed, result.Reason));
        InRange(clock.Elapsed.TotalSeconds, 0.9, 15);
    }
    [ProbeChildFact]
    public async Task Cancelling_kills_the_child() {
        using var probe = Probe();
        using var cts = new CancellationTokenSource();
        int? pid = null;
        probe.Started = process => { pid = process.Id; cts.CancelAfter(500); };
        await ThrowsAnyAsync<OperationCanceledException>(() => probe.RunAsync(Ort(seconds: 30), cts.Token));
        NotNull(pid);
        Throws<ArgumentException>(() => Process.GetProcessById(pid!.Value));
    }
    [ProbeChildOpenVinoFact]
    public async Task Openvino_unpinned_passes_within_two_levels_and_reports_its_build() {
        using var probe = Probe();
        var result = await probe.RunAsync(OpenVino(pinned: false), default);
        output.WriteLine(JsonSerializer.Serialize(result, UpscaleProbe.Json));
        True(result.Passed, result.Detail);
        InRange(result.Output!.MaxDifference!.Value, 0, UpscaleProbe.CpuLevels);
        StartsWith("2026.4.1", result.Output.OpenVino, Ordinal);
        Equal(("2", "NO"), (result.Output.Effective!["NUM_STREAMS"], result.Output.Effective["ENABLE_CPU_PINNING"]));
        True(result.Output.TilesPerSecond > 0);
    }
    [ProbeChildOpenVinoFact]
    public async Task A_verify_request_compares_four_tiles_of_one_shape_and_passes_on_the_cpu_device() {
        using var probe = Probe();
        var request = new UpscaleProbeRequest(UpscaleOptions.OpenVinoEngine, "maki-2x", Bundled(UpscaleModelId.Maki2x), 1, Device: "CPU", Kind: UpscaleProbeRequest.VerifyKind, ContextWidth: 176, ContextHeight: 196);
        var result = await probe.RunAsync(request, new Dictionary<string, string> { ["MAKI_PROBE_TEST"] = "1" }, default);
        output.WriteLine(JsonSerializer.Serialize(result, UpscaleProbe.Json));
        True(result.Passed, result.Detail);
        Equal(4, result.Output!.Tiles);
        InRange(result.Output.MaxDifference!.Value, 0, UpscaleProbe.GpuLevels);
        False(request.OnGpu);
    }
    [ProbeChildOpenVinoFact]
    public async Task One_verify_child_checks_every_shape_it_is_given_and_answers_for_each() {
        using var probe = Probe();
        int[][] shapes = [[280, 280], [224, 96], [160, 64]];
        var request = new UpscaleProbeRequest(UpscaleOptions.OpenVinoEngine, "maki-2x", Bundled(UpscaleModelId.Maki2x), 3, Device: "CPU", Kind: UpscaleProbeRequest.VerifyKind, ContextWidth: 280, ContextHeight: 280, Shapes: shapes);
        var result = await probe.RunAsync(request, new Dictionary<string, string> { ["MAKI_PROBE_TEST"] = "1" }, default);
        output.WriteLine(JsonSerializer.Serialize(result, UpscaleProbe.Json));
        True(result.Passed, result.Detail);
        Equal(12, result.Output!.Tiles);
        Equal(shapes.Select(s => (s[0], s[1])), result.Output.ShapeChecks!.Select(c => (c.Width, c.Height)));
        All(result.Output.ShapeChecks!, c => InRange(c.MaxDifference, 0, UpscaleProbe.GpuLevels));
    }
    [ProbeChildOpenVinoFact]
    public async Task The_gpu_plan_runs_in_the_probe_on_the_cpu_device_with_two_in_flight() {
        using var probe = Probe();
        var request = new UpscaleProbeRequest(UpscaleOptions.OpenVinoEngine, "maki-2x", Bundled(UpscaleModelId.Maki2x), 2, UpscaleTiling.GpuTileSize, Square: false, Streams: 2, InFlight: 2, Device: "CPU");
        var result = await probe.RunAsync(request, default);
        output.WriteLine(JsonSerializer.Serialize(result, UpscaleProbe.Json));
        True(result.Passed, result.Detail);
        InRange(result.Output!.MaxDifference!.Value, 0, UpscaleProbe.CpuLevels);
    }
    [Fact] public void Verify_inputs_are_the_sample_a_dark_ramp_a_checker_and_noise() {
        var inputs = UpscaleProbe.VerifyInputs(176, 196);
        Equal(4, inputs.Count);
        All(inputs, i => Equal(176 * 196 * 3, i.Length));
        InRange(inputs[1].Max(), 30, 32);
        Equal(new byte[] { 0, 255 }, inputs[2].Distinct().Order());
    }
    [ProbeChildOpenVinoFact(NeedsWholeMachine = true)]
    public async Task Openvino_pinned_passes_and_keeps_its_pinning() {
        using var probe = Probe();
        var result = await probe.RunAsync(OpenVino(pinned: true, model: "maki-2x", seconds: 0), default);
        output.WriteLine(JsonSerializer.Serialize(result, UpscaleProbe.Json));
        True(result.Passed, result.Detail);
        Equal("YES", result.Output!.Effective!["ENABLE_CPU_PINNING"]);
        InRange(result.Output.MaxDifference!.Value, 0, UpscaleProbe.CpuLevels);
    }
}
internal static class ProbeChild {
    public static (string Executable, string[] Prefix)? Command() {
        var folder = AppContext.BaseDirectory;
        var host = Combine(folder, OperatingSystem.IsWindows() ? "Maki.Api.exe" : "Maki.Api");
        if (File.Exists(host)) { return (host, []); }
        var dll = Combine(folder, "Maki.Api.dll");
        return File.Exists(dll) && File.Exists(Combine(folder, "Maki.Api.runtimeconfig.json")) ? (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", [dll]) : null;
    }
}
public sealed class ProbeChildFactAttribute : FactAttribute {
    public ProbeChildFactAttribute() {
        if (ProbeChild.Command() is null) { Skip = "Maki.Api is not in the test output to start as a probe child."; }
    }
}
public sealed class ProbeChildOpenVinoFactAttribute : FactAttribute {
    public ProbeChildOpenVinoFactAttribute() {
        if (OpenVinoTestGate.Skipped) { Skip = OpenVinoTestGate.Reason; }
        else if (ProbeChild.Command() is null) { Skip = "Maki.Api is not in the test output to start as a probe child."; }
    }
    public bool NeedsWholeMachine {
        get => field;
        set {
            field = value;
            if (value && Skip is null && !CpuTopology.MayPin) { Skip = "Pinning is only allowed on the whole machine: " + CpuTopology.Current.Detail + "."; }
        }
    }
}
