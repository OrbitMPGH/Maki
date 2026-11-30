using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Maki.Api.Configuration;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Images.Upscaling;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Maki.Api.Tests.Upscaling;

/// <summary>
/// The GPU worker as a real child process (the built Maki.Api) with ONNX Runtime standing in for the GPU: the protocol,
/// the shared map, concurrent runs, the in-flight limit, stats, quit, standard input closing, crashes, timeouts, idle
/// and shutdown. Nothing here opens a GPU or loads Intel's runtime.
/// </summary>
public sealed class GpuWorkerTests(ITestOutputHelper output) : IDisposable
{
    private const string Identity = "folder:current";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maki-gpu-worker-" + Guid.NewGuid().ToString("N"));
    private readonly UpscaleModelCatalog _catalog = new();
    private readonly List<IDisposable> _owned = [];
    private readonly FakeAppSettings _settings = new FakeAppSettings()
        .Set(SettingKeys.UpscalingEnabled, "true")
        .Set(SettingKeys.UpscalingModels, "maki-2x")
        .Set(SettingKeys.UpscalingThreads, "4");

    private string Fixture => Path.Combine(Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!, "identity-2x-crop12.onnx");

    private UpscaleModelInfo Info => _catalog.Get(UpscaleModelId.Maki2x);

    public void Dispose()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            owned.Dispose();
        }

        UpscaleTestKit.TryDelete(_dir);
    }

    private T Own<T>(T disposable) where T : IDisposable
    {
        _owned.Add(disposable);
        return disposable;
    }

    /// <summary>An upscaler whose every page goes to <paramref name="worker"/>, chosen by hand.</summary>
    private OnnxPageUpscaler ForcedUpscaler(GpuWorker worker)
    {
        var upscaler = Own(new OnnxPageUpscaler(_catalog, null!, _settings, NullLogger<OnnxPageUpscaler>.Instance)
        {
            ChooseEngine = _ => EngineChoice.Gpu("GPU.0", "Test GPU"),
            ModelPathOf = _ => Fixture,
        });
        upscaler.LoadEngine = (model, _, path) => new GpuWorkerTileModel(worker, model, path);
        return upscaler;
    }

    [ProbeChildFact]
    public void Concurrent_runs_in_the_worker_give_the_pixels_of_the_engine_in_process()
    {
        var worker = Own(GpuTestKit.Worker());
        var upscaler = ForcedUpscaler(worker);
        using var inProcess = new OnnxPageUpscaler(_catalog, null!, _settings, NullLogger<OnnxPageUpscaler>.Instance)
        {
            ChooseEngine = _ => EngineChoice.OnnxRuntime with { TileSize = UpscaleTiling.GpuTileSize },
            ModelPathOf = _ => Fixture,
        };

        foreach (var bands in new[] { 3, 1 })
        {
            var source = TileConformanceTests.Page(784, 1145, bands);
            var expected = inProcess.Run(source, Info, threads: 4, luma: bands == 1, CancellationToken.None);
            var page = upscaler.Run(source, Info, threads: 4, luma: bands == 1, CancellationToken.None);
            Assert.Equal(expected.Pixels, page.Pixels);
        }

        Assert.Equal(1, worker.Starts);
        var stats = worker.Stats()!;
        output.WriteLine($"worker {stats.Pid}: rss {stats.RssBytes / 1048576} MiB, {stats.Runs} runs, at most {stats.MostInFlight} in flight");
        Assert.True(stats.Runs > 0);
        Assert.Equal(worker.Process!.Id, stats.Pid);
        Assert.True(stats.RssBytes > 0);
    }

    [ProbeChildFact]
    public void Never_more_than_two_tiles_are_inside_the_backend_while_four_host_workers_feed_it()
    {
        var worker = Own(GpuTestKit.Worker(delayMs: 25));
        var upscaler = ForcedUpscaler(worker);
        var workers = 0;
        upscaler.WorkerStarted = _ => Interlocked.Increment(ref workers);

        upscaler.Run(TileConformanceTests.Page(784, 1145, 3), Info, threads: 16, luma: false, CancellationToken.None);

        Assert.Equal(4, workers);
        Assert.Equal(EngineChoice.GpuInFlight, worker.Stats()!.MostInFlight);
    }

    [ProbeChildFact]
    public void A_run_that_never_answers_times_out_and_kills_the_child()
    {
        var worker = Own(GpuTestKit.Worker(hangAt: 3));
        worker.RunTimeout = TimeSpan.FromSeconds(2);
        var pids = new List<int>();
        worker.Started = p => pids.Add(p.Id);
        var upscaler = ForcedUpscaler(worker);
        var clock = Stopwatch.StartNew();

        var thrown = Assert.Throws<GpuWorkerException>(() =>
            upscaler.Run(TileConformanceTests.Page(784, 1145, 3), Info, threads: 4, luma: false, CancellationToken.None));

        output.WriteLine($"{thrown.Message} after {clock.Elapsed.TotalSeconds:F1} s");
        Assert.True(thrown.Crash);
        Assert.True(GpuTestKit.Gone(Assert.Single(pids)));
        Assert.False(worker.Running);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20));
    }

    [ProbeChildFact]
    public void Releasing_the_last_model_ends_the_child_and_the_next_page_starts_another()
    {
        var worker = Own(GpuTestKit.Worker());
        var pids = new List<int>();
        worker.Started = p => pids.Add(p.Id);
        var upscaler = ForcedUpscaler(worker);
        var source = TileConformanceTests.Page(300, 513, 3);

        upscaler.Run(source, Info, threads: 4, luma: false, CancellationToken.None);
        Assert.Equal(0, upscaler.ReleaseIfIdle(TimeSpan.FromMinutes(3)));
        Assert.True(worker.Running);

        // The idle job's three minutes, injected.
        Assert.Equal(1, upscaler.ReleaseIfIdle(TimeSpan.Zero));
        Assert.True(GpuTestKit.Gone(pids[0]));
        Assert.False(worker.Running);

        upscaler.Run(source, Info, threads: 4, luma: false, CancellationToken.None);
        Assert.Equal(2, pids.Count);
        Assert.True(worker.Running);
    }

    [ProbeChildFact]
    public async Task Shutdown_leaves_no_child()
    {
        var gpu = Gpu(out var state, out _);
        var upscaler = EngineUpscaler(gpu, out _);
        var pids = new List<int>();
        gpu.WorkerCreated = w => w.Started = p => pids.Add(p.Id);
        var options = await UpscaleOptions.LoadAsync(_settings, default);
        var source = TileConformanceTests.Page(300, 513, 3);
        Seed(state, source);

        upscaler.Run(source, Info, threads: 4, luma: false, CancellationToken.None, options: options);
        Assert.Single(pids);

        // The host disposes singletons in reverse: the upscaler, then the GPU step with its workers.
        upscaler.Dispose();
        gpu.Dispose();

        Assert.True(GpuTestKit.Gone(pids[0], 6000));
    }

    [ProbeChildFact]
    public async Task A_killed_child_fails_the_page_to_the_cpu_and_the_second_crash_in_a_day_stops_the_gpu()
    {
        var gpu = Gpu(out var state, out var probe);
        var upscaler = EngineUpscaler(gpu, out var engines);
        var pids = new List<int>();
        gpu.WorkerCreated = w => w.Started = p =>
        {
            lock (pids)
            {
                pids.Add(p.Id);
            }
        };
        var options = await UpscaleOptions.LoadAsync(_settings, default);
        var source = TileConformanceTests.Page(784, 1145, 3);
        var onGpu = TileConformanceTests.Reference(Info, TileConformanceTests.Plan.Gpu, source, Fixture);
        var onCpu = TileConformanceTests.Reference(Info, TileConformanceTests.Plan.Cpu, source, Fixture);
        Seed(state, source);

        Assert.Equal(onGpu, upscaler.Run(source, Info, threads: 4, luma: false, CancellationToken.None, options: options).Pixels);
        Assert.Single(pids);

        KillAfter(upscaler, pids, tiles: 3);
        var page = upscaler.Run(source, Info, threads: 4, luma: false, CancellationToken.None, options: options);
        Assert.Equal(onCpu, page.Pixels);
        Assert.Single(state.Gpu(Identity).Crashes);
        Assert.Empty(state.Gpu(Identity).Unusable);

        // The first crash lets the next page start a fresh worker.
        upscaler.TileCompleted = null;
        Assert.Equal(onGpu, upscaler.Run(source, Info, threads: 4, luma: false, CancellationToken.None, options: options).Pixels);
        Assert.Equal(2, pids.Count);
        Assert.True(GpuTestKit.Gone(pids[0]));

        KillAfter(upscaler, pids, tiles: 3);
        Assert.Equal(onCpu, upscaler.Run(source, Info, threads: 4, luma: false, CancellationToken.None, options: options).Pixels);
        Assert.Equal(2, state.Gpu(Identity).Crashes.Count);
        Assert.Equal(UpscaleGpu.Crashed, state.Gpu(Identity).Unusable["Test GPU"].Reason);

        upscaler.TileCompleted = null;
        Assert.Equal(EngineChoice.OnnxRuntime, engines.Choose(Info, 4, null, new GpuPage(options, source.Width, source.Height)));
        Assert.Equal(onCpu, upscaler.Run(source, Info, threads: 4, luma: false, CancellationToken.None, options: options).Pixels);
        Assert.Equal(2, pids.Count);
        Assert.DoesNotContain(probe.Requests, r => r.Kind != UpscaleProbeRequest.DevicesKind);
    }

    [ProbeChildFact]
    public void The_protocol_loads_runs_reshapes_answers_stats_and_quits_with_exit_0()
    {
        using var map = GpuTileMap.Create(Path.GetTempPath());
        using var child = StartRaw(map.Path);
        var info = Info;
        using var model = OnnxTileModel.Load(Fixture, info.InputName);

        foreach (var (width, height, id) in new[] { (176, 196, 1), (220, 256, 3) })
        {
            var load = Ask(child, new GpuWorkerRequest(id, GpuWorkerRequest.Load, "maki-2x", Fixture, width, height));
            Assert.True(load.Ok, load.Error);
            Assert.Equal(((width - 24) * 2, (height - 24) * 2), (load.OutputWidth, load.OutputHeight));

            var input = new byte[width * height * 3];
            new Random(id).NextBytes(input);
            input.CopyTo(map.Input(2, input.Length));
            Assert.True(Ask(child, new GpuWorkerRequest(id + 1, GpuWorkerRequest.Run, "maki-2x", Slot: 2)).Ok);

            using var page = model.Prepare(width, height, 2, 1);
            var buffers = new PinnedTileBuffers(model, width, height, 2, 2);
            using var runner = page.CreateRunner(buffers, CancellationToken.None);
            buffers.FillInterleaved(input);
            runner.Run(CancellationToken.None);
            var expected = new byte[buffers.OutputLength];
            buffers.ReadInto(expected);
            Assert.Equal(expected, map.Output(2, expected.Length).ToArray());
        }

        var stats = Ask(child, new GpuWorkerRequest(9, GpuWorkerRequest.Stats));
        Assert.Equal((child.Id, 2L), (stats.Stats!.Pid, stats.Stats.Runs));
        Assert.False(Ask(child, new GpuWorkerRequest(10, GpuWorkerRequest.Run, "span-s", Slot: 0)).Ok);

        child.StandardInput.WriteLine(JsonSerializer.Serialize(new GpuWorkerRequest(11, GpuWorkerRequest.Quit), UpscaleProbe.Json));
        child.StandardInput.Flush();
        Assert.True(child.WaitForExit(10_000));
        Assert.Equal(0, child.ExitCode);
    }

    [ProbeChildFact]
    public void Closing_standard_input_ends_the_child()
    {
        using var map = GpuTileMap.Create(Path.GetTempPath());
        using var child = StartRaw(map.Path);
        Assert.True(Ask(child, new GpuWorkerRequest(1, GpuWorkerRequest.Load, "maki-2x", Fixture, 120, 120)).Ok);

        child.StandardInput.Close();

        Assert.True(child.WaitForExit(10_000));
        Assert.Equal(0, child.ExitCode);
    }

    [Fact]
    public async Task Real_three_idle_minutes_end_the_child()
    {
        if (Environment.GetEnvironmentVariable("MAKI_GPU_WORKER_REAL_IDLE") != "1" || ProbeChild.Command() is null)
        {
            return;
        }

        var worker = Own(GpuTestKit.Worker());
        var pids = new List<int>();
        worker.Started = p => pids.Add(p.Id);
        var upscaler = ForcedUpscaler(worker);
        var job = new Maki.Api.Jobs.UpscalerIdleUnloadJob(upscaler, new Maki.Api.Services.Ocr.PageTextReader(
            NullLogger<Maki.Api.Services.Ocr.PageTextReader>.Instance));
        upscaler.Run(TileConformanceTests.Page(300, 513, 3), Info, threads: 4, luma: false, CancellationToken.None);
        var clock = Stopwatch.StartNew();

        while (worker.Running)
        {
            await job.Execute(null!);
            await Task.Delay(5000);
        }

        output.WriteLine($"The child ended {clock.Elapsed.TotalSeconds:F0} s after its last page.");
        Assert.InRange(clock.Elapsed, Maki.Api.Jobs.UpscalerIdleUnloadJob.IdleWindow, Maki.Api.Jobs.UpscalerIdleUnloadJob.IdleWindow + TimeSpan.FromSeconds(15));
        Assert.True(GpuTestKit.Gone(pids[0]));
    }

    private void KillAfter(OnnxPageUpscaler upscaler, List<int> pids, int tiles)
    {
        var done = 0;
        int pid;
        lock (pids)
        {
            pid = pids[^1];
        }

        upscaler.TileCompleted = _ =>
        {
            if (++done == tiles)
            {
                using var process = Process.GetProcessById(pid);
                process.Kill();
            }
        };
    }

    /// <summary>A devices probe, an engine probe and a verified shape for <paramref name="source"/>, all passed.</summary>
    private void Seed(UpscaleEngineState state, Maki.Core.Images.Raster source)
    {
        var model = ModelFingerprint.Of(ModelFile)!;
        state.SetGpuDevices(Identity, new UpscaleGpuDevicesEntry(true, DateTimeOffset.UtcNow, UpscaleGpu.SysfsSignature([GpuTestKit.Discrete]),
            [new UpscaleGpuDevice("GPU.0", "Test GPU", UpscaleGpuDevice.Discrete)]));
        state.SetGpuProbe(Identity, UpscaleGpu.ProbeKey("Test GPU", UpscaleModelId.Maki2x), new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: model));
        var (width, height) = UpscaleGpu.Shape(Info, source.Width, source.Height);
        state.SetGpuShape(Identity, UpscaleGpu.ShapeKey("Test GPU", UpscaleModelId.Maki2x, width, height),
            new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: model));
    }

    private string ModelFile => Path.Combine(_dir, "config", "models", "upscale", Info.FileName);

    /// <summary>The GPU step over a fake runtime and probe, with every worker on ONNX Runtime.</summary>
    private UpscaleGpu Gpu(out UpscaleEngineState state, out FakeProbe probe)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ModelFile)!);
        File.Copy(Fixture, ModelFile, overwrite: true);
        var library = Path.Combine(_dir, "openvino");
        Directory.CreateDirectory(library);
        File.WriteAllText(Path.Combine(library, OpenVinoNative.FileName), "");
        var runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, library);
        state = new UpscaleEngineState(Path.Combine(_dir, UpscaleEngineState.FileName), () => "ov", () => "Test CPU | 0-15 | max",
            NullLogger.Instance);
        probe = new FakeProbe();
        var gpu = new UpscaleGpu(new FakeGpuRuntime(_dir), state, probe, runtime, _ => ModelFile, () => [GpuTestKit.Discrete], null, null,
            NullLogger.Instance, _ => GpuTestKit.Launch());
        _owned.Add(gpu);
        return gpu;
    }

    private OnnxPageUpscaler EngineUpscaler(UpscaleGpu gpu, out UpscaleEngines engines)
    {
        var library = Path.Combine(_dir, "openvino");
        var runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, library);
        var state = new UpscaleEngineState(Path.Combine(_dir, "cpu-" + UpscaleEngineState.FileName), () => "ov", () => "Test CPU | 0-15 | max",
            NullLogger.Instance);
        var calibration = Own(new UpscaleCalibration(new FakeProbe(), state, _catalog, _ => null, _settings, null, runtime, null,
            () => new CpuTopology.Snapshot(8, true, "the whole machine", "Test CPU | 0-15 | max"), NullLogger.Instance)
        {
            QuietBefore = TimeSpan.FromHours(1),
        });
        engines = new UpscaleEngines(runtime, NullLogger<UpscaleEngines>.Instance, null,
            () => new CpuTopology.Snapshot(8, true, "the whole machine", "Test CPU | 0-15 | max"), state, calibration, _ => ModelFile, gpu: gpu);
        var store = new UpscaleModelStore(new UpscaleTestKit.NoHttp(), new AppPaths(Path.Combine(_dir, "config")), _settings, _catalog,
            NullLogger<UpscaleModelStore>.Instance);
        return Own(new OnnxPageUpscaler(_catalog, store, _settings, NullLogger<OnnxPageUpscaler>.Instance, engines));
    }

    private static Process StartRaw(string map)
    {
        var (executable, prefix) = ProbeChild.Command()!.Value;
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in prefix)
        {
            start.ArgumentList.Add(argument);
        }

        start.ArgumentList.Add(UpscaleGpuWorker.Argument);
        start.ArgumentList.Add(JsonSerializer.Serialize(new GpuWorkerOptions(UpscaleOptions.OnnxRuntimeEngine, "CPU", map), UpscaleProbe.Json));
        var process = Process.Start(start)!;
        var ready = JsonSerializer.Deserialize<GpuWorkerReply>(process.StandardOutput.ReadLine()!, UpscaleProbe.Json)!;
        Assert.True(ready.Ready);
        return process;
    }

    private static GpuWorkerReply Ask(Process child, GpuWorkerRequest request)
    {
        child.StandardInput.WriteLine(JsonSerializer.Serialize(request, UpscaleProbe.Json));
        child.StandardInput.Flush();
        var reply = JsonSerializer.Deserialize<GpuWorkerReply>(child.StandardOutput.ReadLine()!, UpscaleProbe.Json)!;
        Assert.Equal(request.Id, reply.Id);
        return reply;
    }
}
