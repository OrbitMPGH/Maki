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
/// the shared map, concurrent runs, the in-flight limit, stats, quit, standard input closing, crashes, timeouts, idle,
/// shutdown, cancelled pages, the runtime a page was chosen for, and the child's lifetime. Nothing here opens a GPU or
/// loads Intel's runtime.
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

    private FakeGpuRuntime? _gpuRuntime;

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

    /// <summary>ONNX Runtime in this process on the GPU's 256 px plan: what the worker must give, pixel for pixel.</summary>
    private OnnxPageUpscaler InProcess() => Own(new OnnxPageUpscaler(_catalog, null!, _settings, NullLogger<OnnxPageUpscaler>.Instance)
    {
        ChooseEngine = _ => EngineChoice.OnnxRuntime with { TileSize = UpscaleTiling.GpuTileSize },
        ModelPathOf = _ => Fixture,
    });

    /// <summary>The conformance page with every level inverted: another page with the same shape.</summary>
    private static Maki.Core.Images.Raster Inverted(int width, int height)
    {
        var page = TileConformanceTests.Page(width, height, 3);
        for (var i = 0; i < page.Pixels.Length; i++)
        {
            page.Pixels[i] = (byte)(255 - page.Pixels[i]);
        }

        return page;
    }

    [ProbeChildFact]
    public void Concurrent_runs_in_the_worker_give_the_pixels_of_the_engine_in_process()
    {
        var worker = Own(GpuTestKit.Worker());
        var upscaler = ForcedUpscaler(worker);
        var inProcess = InProcess();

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
    public void A_cancelled_page_never_leaves_a_late_tile_in_the_next_pages_slots()
    {
        var worker = Own(GpuTestKit.Worker(delayMs: 150));
        var upscaler = ForcedUpscaler(worker);
        var inProcess = InProcess();

        // The next page has the same shape, then another one; each time it starts the moment the cancelled one returns.
        foreach (var (width, height) in new[] { (784, 1145), (600, 700) })
        {
            using var cancel = new CancellationTokenSource();
            upscaler.TileCompleted = _ => cancel.Cancel();
            var clock = Stopwatch.StartNew();
            Assert.ThrowsAny<OperationCanceledException>(() =>
                upscaler.Run(TileConformanceTests.Page(784, 1145, 3), Info, threads: 4, luma: false, cancel.Token));
            output.WriteLine($"The cancelled page returned after {clock.ElapsedMilliseconds} ms");
            upscaler.TileCompleted = null;

            var next = Inverted(width, height);
            var expected = inProcess.Run(next, Info, threads: 4, luma: false, CancellationToken.None);
            Assert.Equal(expected.Pixels, upscaler.Run(next, Info, threads: 4, luma: false, CancellationToken.None).Pixels);
        }

        Assert.Equal(1, worker.Starts);
        Assert.True(worker.Running);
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
        Assert.NotNull(thrown.Worker);
        Assert.True(GpuTestKit.Gone(Assert.Single(pids)));
        Assert.False(worker.Running);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20));
    }

    [ProbeChildFact]
    public void Stopping_the_worker_under_a_page_fails_it_as_no_crash()
    {
        var worker = Own(GpuTestKit.Worker(hangAt: 2));
        (worker.StopWait, worker.QuitWait) = (TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1));
        var upscaler = ForcedUpscaler(worker);
        var started = new ManualResetEventSlim();
        worker.Started = _ => started.Set();
        var page = Task.Run(() => upscaler.Run(TileConformanceTests.Page(784, 1145, 3), Info, threads: 4, luma: false, CancellationToken.None));
        Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
        Thread.Sleep(500);

        worker.Stop();

        var thrown = Assert.Throws<GpuWorkerException>(() => page.GetAwaiter().GetResult());
        Assert.False(thrown.Crash);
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
    public void A_retired_model_closing_beside_its_replacement_keeps_the_child_and_its_compile()
    {
        var worker = Own(GpuTestKit.Worker());
        var retired = new GpuWorkerTileModel(worker, Info, Fixture);
        using var replacement = new GpuWorkerTileModel(worker, Info, Fixture);
        using (replacement.Prepare(120, 120, 2, 1))
        {
        }

        retired.Dispose();

        Assert.True(worker.Running);
        Assert.Equal((120, 120), worker.ShapeOf(Info.Id.Value));
        using (replacement.Prepare(120, 120, 2, 1))
        {
        }

        Assert.Equal((1, 1), (worker.Starts, replacement.Compiles));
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
        Assert.Equal(_gpuRuntime!.Leases, _gpuRuntime.Released);
    }

    [ProbeChildFact]
    public async Task A_killed_child_fails_the_page_to_the_cpu_and_the_second_crash_in_a_day_stops_the_gpu()
    {
        var gpu = Gpu(out var state, out var probe);
        var upscaler = EngineUpscaler(gpu, out var engines);
        var pids = Pids(gpu);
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
        Assert.Single(state.Gpu(Identity).Crashes[GpuTestKit.DiscreteKey]);
        Assert.Empty(state.Gpu(Identity).Unusable);

        // The first crash lets the next page start a fresh worker.
        upscaler.TileCompleted = null;
        Assert.Equal(onGpu, upscaler.Run(source, Info, threads: 4, luma: false, CancellationToken.None, options: options).Pixels);
        Assert.Equal(2, pids.Count);
        Assert.True(GpuTestKit.Gone(pids[0]));

        KillAfter(upscaler, pids, tiles: 3);
        Assert.Equal(onCpu, upscaler.Run(source, Info, threads: 4, luma: false, CancellationToken.None, options: options).Pixels);
        Assert.Equal(2, state.Gpu(Identity).Crashes[GpuTestKit.DiscreteKey].Count);
        Assert.Equal(UpscaleGpu.Crashed, state.Gpu(Identity).Unusable[GpuTestKit.DiscreteKey].Reason);

        upscaler.TileCompleted = null;
        Assert.Equal(EngineChoice.OnnxRuntime, engines.Choose(Info, 4, null, new GpuPage(options, source.Width, source.Height)));
        Assert.Equal(onCpu, upscaler.Run(source, Info, threads: 4, luma: false, CancellationToken.None, options: options).Pixels);
        Assert.Equal(2, pids.Count);
        Assert.DoesNotContain(probe.Requests, r => r.Kind != UpscaleProbeRequest.DevicesKind);
    }

    [ProbeChildFact]
    public async Task A_runtime_promoted_while_a_child_runs_restarts_the_child_on_the_new_runtime()
    {
        var gpu = Gpu(out var state, out _);
        gpu.CacheFor = TimeSpan.Zero;
        var upscaler = EngineUpscaler(gpu, out _);
        var workers = new List<GpuWorker>();
        var pids = Pids(gpu, workers);
        var options = await UpscaleOptions.LoadAsync(_settings, default);
        var source = TileConformanceTests.Page(784, 1145, 3);
        var onGpu = TileConformanceTests.Reference(Info, TileConformanceTests.Plan.Gpu, source, Fixture);
        Seed(state, source);

        Assert.Equal(onGpu, upscaler.Run(source, Info, threads: 4, luma: false, CancellationToken.None, options: options).Pixels);
        Assert.Equal(Identity, Assert.Single(workers).Runtime);

        // The candidate passed and was promoted, with its results, while the first child still runs.
        _gpuRuntime!.Current = FakeGpuRuntime.Folder(_dir, "next", "27.1.1-igc2.44.1");
        Seed(state, source, "intel:27.1.1-igc2.44.1");

        Assert.Equal(onGpu, upscaler.Run(source, Info, threads: 4, luma: false, CancellationToken.None, options: options).Pixels);
        Assert.Equal(2, pids.Count);
        Assert.True(GpuTestKit.Gone(pids[0]));
        Assert.Equal("intel:27.1.1-igc2.44.1", workers[0].Runtime);
        Assert.Empty(state.Gpu("intel:27.1.1-igc2.44.1").Crashes);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(_gpuRuntime.Leases - 1, _gpuRuntime.Released);
    }

    [ProbeChildFact]
    public async Task A_page_checked_on_one_runtime_runs_on_the_cpu_when_the_worker_would_lease_another()
    {
        var gpu = Gpu(out var state, out _);
        var upscaler = EngineUpscaler(gpu, out _);
        var pids = Pids(gpu);
        var options = await UpscaleOptions.LoadAsync(_settings, default);
        var source = TileConformanceTests.Page(784, 1145, 3);
        var onCpu = TileConformanceTests.Reference(Info, TileConformanceTests.Plan.Cpu, source, Fixture);
        Seed(state, source);

        // The page is chosen on the runtime resolved a moment ago; the cold worker's lease finds a newer one.
        _gpuRuntime!.LeaseInstead = FakeGpuRuntime.Folder(_dir, "next", "27.1.1-igc2.44.1");

        Assert.Equal(onCpu, upscaler.Run(source, Info, threads: 4, luma: false, CancellationToken.None, options: options).Pixels);
        Assert.Empty(pids);
        Assert.Empty(state.Gpu(Identity).Crashes);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(_gpuRuntime.Leases, _gpuRuntime.Released);
    }

    [ProbeChildFact]
    public async Task A_gpu_failure_on_a_whole_buffer_page_runs_it_again_on_the_cpu()
    {
        var gpu = Gpu(out var state, out _);
        var upscaler = EngineUpscaler(gpu, out _);
        var pids = Pids(gpu);
        var source = TileConformanceTests.Page(784, 1145, 1);
        Seed(state, source);
        KillAfter(upscaler, pids, tiles: 3);

        var result = await upscaler.UpscaleAsync(source.EncodePng(), UpscaleModelId.Maki2x, CancellationToken.None);

        Assert.Equal((UpscaleOutcome.Ready, "webp"), (result.Outcome, result.Extension));
        Assert.Single(pids);
        Assert.Single(state.Gpu(Identity).Crashes[GpuTestKit.DiscreteKey]);
    }

    [JpegXlFact]
    public async Task A_gpu_failure_on_a_streamed_jpeg_xl_page_runs_it_again_whole_on_the_cpu()
    {
        if (ProbeChild.Command() is null)
        {
            return;
        }

        var gpu = Gpu(out var state, out _);
        var upscaler = EngineUpscaler(gpu, out _);
        var pids = Pids(gpu);
        var streamed = 0;
        upscaler.StreamStarted = _ => streamed++;
        var source = TileConformanceTests.Page(784, 1145, 3);
        Seed(state, source);
        KillAfter(upscaler, pids, tiles: 3);

        var result = await upscaler.UpscaleAsync(source.EncodePng(), UpscaleModelId.Maki2x, CancellationToken.None);

        Assert.Equal((UpscaleOutcome.Ready, "jxl"), (result.Outcome, result.Extension));
        Assert.Equal(1, streamed);
        Assert.Single(pids);
        Assert.Single(state.Gpu(Identity).Crashes[GpuTestKit.DiscreteKey]);
    }

    [Fact]
    public void A_map_that_cannot_be_made_or_a_child_that_cannot_start_releases_the_lease()
    {
        var runtime = new FakeGpuRuntime(_dir);
        var launch = new GpuWorkerLaunch(UpscaleOptions.OnnxRuntimeEngine, null, runtime.ResolveAndUse,
            (Path.Combine(_dir, "no-such-program"), []), Device: "CPU");
        var worker = Own(new GpuWorker("key", launch, NullLogger.Instance));
        var target = new GpuTarget("GPU.0", Identity);
        worker.CreateMap = () => throw new IOException("No room for the map.");

        using (worker.EnterPage())
        {
            Assert.Throws<IOException>(() => worker.Load("maki-2x", Fixture, 120, 120, 12, 2, target, out _));
        }

        Assert.Equal((1, 1, 0), (runtime.Leases, runtime.Released, worker.Starts));

        var folder = Path.Combine(_dir, "maps");
        Directory.CreateDirectory(folder);
        worker.CreateMap = () => GpuTileMap.Create(folder);
        using (worker.EnterPage())
        {
            Assert.False(Assert.Throws<GpuWorkerException>(() => worker.Load("maki-2x", Fixture, 120, 120, 12, 2, target, out _)).Crash);
        }

        Assert.Equal((2, 2, 0), (runtime.Leases, runtime.Released, worker.Starts));
        Assert.Empty(Directory.GetFiles(folder));
    }

    [Fact]
    public async Task A_page_waiting_for_the_worker_can_be_cancelled_and_a_probe_sends_pages_away_at_once()
    {
        var gate = new GpuDeviceGate();
        var worker = Own(new GpuWorker("key", new GpuWorkerLaunch(UpscaleOptions.OnnxRuntimeEngine, null, null), NullLogger.Instance, gate));

        using (worker.EnterPage())
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            Assert.ThrowsAny<OperationCanceledException>(() => worker.EnterPage(cancel.Token));
        }

        var probe = gate.ProbeAsync(CancellationToken.None);
        Assert.True(probe.IsCompleted);
        using (await probe)
        {
            Assert.True(gate.Probing);
            Assert.False(Assert.Throws<GpuWorkerException>(() => worker.EnterPage()).Crash);
        }

        // A probe waits for the page on the device; pages after it go elsewhere until it is done.
        var page = worker.EnterPage();
        var waiting = gate.ProbeAsync(CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        Assert.Throws<GpuWorkerException>(() => worker.EnterPage());
        page.Dispose();
        (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        worker.EnterPage().Dispose();
    }

    [Fact]
    public void A_background_probe_starts_only_on_a_quiet_device_and_a_page_stops_it()
    {
        var gate = new GpuDeviceGate();
        Assert.True(gate.QuietFor(TimeSpan.Zero));

        Assert.True(gate.TryEnterPage());
        Assert.Null(gate.TryBackground());
        Assert.False(gate.QuietFor(TimeSpan.Zero));
        gate.ExitPage();
        Assert.False(gate.QuietFor(TimeSpan.FromMinutes(1)));
        Assert.Null(gate.TryBackground(TimeSpan.FromMinutes(1)));

        var hold = gate.TryBackground()!;
        Assert.NotNull(hold);
        Assert.False(gate.Probing);
        Assert.False(gate.QuietFor(TimeSpan.Zero));
        Assert.Null(gate.TryBackground());
        using var stopped = hold.Stop.Register(hold.Dispose);

        Assert.True(gate.TryEnterPage());
        Assert.True(hold.Stop.IsCancellationRequested);
        gate.ExitPage();

        var cancelled = gate.TryBackground()!;
        gate.CancelBackground();
        Assert.True(cancelled.Stop.IsCancellationRequested);
        Assert.False(gate.Probing);
        cancelled.Dispose();

        gate.BackgroundYield = TimeSpan.FromMilliseconds(100);
        var stuck = gate.TryBackground()!;
        Assert.False(gate.TryEnterPage());
        stuck.Dispose();
        Assert.True(gate.TryEnterPage());
        gate.ExitPage();
    }

    [Fact]
    public void A_second_background_probe_cannot_take_the_device_from_a_page_that_stopped_the_first()
    {
        var gate = new GpuDeviceGate();
        var first = gate.TryBackground()!;
        GpuDeviceGate.BackgroundHold? second = null;
        using var stopped = first.Stop.Register(() =>
        {
            first.Dispose();
            second = gate.TryBackground();
        });

        Assert.True(gate.TryEnterPage());
        Assert.Null(second);
        gate.ExitPage();
    }

    [Fact]
    public async Task A_probe_stops_a_background_probe_before_it_takes_the_device()
    {
        var gate = new GpuDeviceGate();
        var hold = gate.TryBackground()!;
        using var stopped = hold.Stop.Register(hold.Dispose);

        using (await gate.ProbeAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.True(hold.Stop.IsCancellationRequested);
            Assert.True(gate.Probing);
            Assert.Null(gate.TryBackground());
        }

        Assert.False(gate.Probing);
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
        Assert.False(Ask(child, new GpuWorkerRequest(11, GpuWorkerRequest.Run, "maki-2x", Slot: 7)).Ok);

        child.StandardInput.WriteLine(JsonSerializer.Serialize(new GpuWorkerRequest(12, GpuWorkerRequest.Quit), UpscaleProbe.Json));
        child.StandardInput.Flush();
        Assert.True(child.WaitForExit(10_000));
        Assert.Equal(0, child.ExitCode);
    }

    [ProbeChildFact]
    public void Runs_on_one_slot_are_answered_in_order_and_a_load_waits_for_them()
    {
        using var map = GpuTileMap.Create(Path.GetTempPath());
        using var child = StartRaw(map.Path, delayMs: 100);
        Assert.True(Ask(child, new GpuWorkerRequest(1, GpuWorkerRequest.Load, "maki-2x", Fixture, 120, 120)).Ok);

        foreach (var id in new long[] { 2, 3, 4 })
        {
            Write(child, new GpuWorkerRequest(id, GpuWorkerRequest.Run, "maki-2x", Slot: 1));
        }

        Write(child, new GpuWorkerRequest(5, GpuWorkerRequest.Load, "maki-2x", Fixture, 176, 196));
        Write(child, new GpuWorkerRequest(6, GpuWorkerRequest.Run, "maki-2x", Slot: 1));

        var answered = Enumerable.Range(0, 5).Select(_ => Read(child)).ToList();
        Assert.Equal([2L, 3, 4, 5, 6], answered.Select(r => r.Id));
        Assert.All(answered, r => Assert.True(r.Ok, r.Error));
        Assert.Equal((152 * 2, 172 * 2), (answered[3].OutputWidth, answered[3].OutputHeight));
        child.StandardInput.Close();
        Assert.True(child.WaitForExit(10_000));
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

    [ProbeChildFact]
    public void Closing_standard_input_while_a_tile_hangs_ends_the_child_within_its_bound()
    {
        using var map = GpuTileMap.Create(Path.GetTempPath());
        using var child = StartRaw(map.Path, hangAt: 1, shutdownMs: 1500);
        Assert.True(Ask(child, new GpuWorkerRequest(1, GpuWorkerRequest.Load, "maki-2x", Fixture, 120, 120)).Ok);
        Write(child, new GpuWorkerRequest(2, GpuWorkerRequest.Run, "maki-2x", Slot: 0));

        // A load queued behind the hung tile never runs; the input thread still sees the pipe close.
        Write(child, new GpuWorkerRequest(3, GpuWorkerRequest.Load, "maki-2x", Fixture, 176, 196));
        Thread.Sleep(300);
        var clock = Stopwatch.StartNew();
        child.StandardInput.Close();

        Assert.True(child.WaitForExit(15_000));
        output.WriteLine($"The child exited {clock.ElapsedMilliseconds} ms after its input closed, code {child.ExitCode}");
        Assert.Equal(UpscaleGpuWorker.ExitUnfinished, child.ExitCode);
        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(1000), TimeSpan.FromSeconds(10));
    }

    [ProbeChildFact]
    public void On_linux_the_child_dies_with_its_parent_even_with_its_input_open()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        Assert.True(WorkerDiesWithItsShell(tied: true));

        // The control: a child that never asked for the signal outlives the shell, so its input is still open.
        Assert.False(WorkerDiesWithItsShell(tied: false));
    }

    /// <summary>Starts a worker from a shell standing in for the server, kills the shell, and says whether the worker went too.</summary>
    private static bool WorkerDiesWithItsShell(bool tied)
    {
        using var map = GpuTileMap.Create(Path.GetTempPath());
        var (executable, prefix) = ProbeChild.Command()!.Value;
        const int Placeholder = 999_999_999;
        var options = JsonSerializer.Serialize(
            new GpuWorkerOptions(UpscaleOptions.OnnxRuntimeEngine, "CPU", map.Path, ParentPid: tied ? Placeholder : 0), UpscaleProbe.Json);
        var command = string.Join(' ', new[] { executable }.Concat(prefix).Append(UpscaleGpuWorker.Argument).Select(a => $"'{a}'"));

        // A shell stands in for the server: it starts the worker with the test's pipe as its input and then is killed.
        // The pipe goes through fd 3, since a background command's own standard input is /dev/null before any redirection.
        var start = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(
            $"exec 3<&0; {command} \"$(printf '%s' \"$MAKI_TEST_OPTIONS\" | sed \"s/{Placeholder}/$$/\")\" <&3 3<&- & echo \"pid $!\"; wait");
        start.Environment["MAKI_TEST_OPTIONS"] = options;
        using var shell = Process.Start(start)!;
        int? pid = null;
        var ready = false;
        while ((pid is null || !ready) && shell.StandardOutput.ReadLine() is { } line)
        {
            if (line.StartsWith("pid ", StringComparison.Ordinal))
            {
                pid = int.Parse(line[4..], System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (line.StartsWith('{'))
            {
                ready = JsonSerializer.Deserialize<GpuWorkerReply>(line, UpscaleProbe.Json)!.Ready;
            }
        }

        Assert.True(ready);
        Assert.False(GpuTestKit.Gone(pid!.Value, 500));

        shell.Kill();

        var gone = GpuTestKit.Gone(pid.Value, tied ? 5000 : 1500);
        if (!gone)
        {
            using var stray = Process.GetProcessById(pid.Value);
            stray.Kill();
        }

        shell.StandardInput.Close();
        return gone;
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

    /// <summary>Kills the newest child once <paramref name="tiles"/> tiles completed, the child that runs then.</summary>
    private static void KillAfter(OnnxPageUpscaler upscaler, List<int> pids, int tiles)
    {
        var done = 0;
        upscaler.TileCompleted = _ =>
        {
            if (++done != tiles)
            {
                return;
            }

            int pid;
            lock (pids)
            {
                pid = pids[^1];
            }

            using var process = Process.GetProcessById(pid);
            process.Kill();
        };
    }

    /// <summary>Every child the GPU step's workers start, in order.</summary>
    private static List<int> Pids(UpscaleGpu gpu, List<GpuWorker>? workers = null)
    {
        var pids = new List<int>();
        gpu.WorkerCreated = w =>
        {
            workers?.Add(w);
            w.Started = p =>
            {
                lock (pids)
                {
                    pids.Add(p.Id);
                }
            };
        };
        return pids;
    }

    /// <summary>A devices probe, an engine probe and a verified shape for <paramref name="source"/>, all passed, on <paramref name="identity"/>.</summary>
    private void Seed(UpscaleEngineState state, Maki.Core.Images.Raster source, string identity = Identity)
    {
        var model = ModelFingerprint.Of(ModelFile)!;
        var key = GpuTestKit.DiscreteKey;
        var (width, height) = UpscaleGpu.Shape(Info, source.Width, source.Height);
        state.ReplaceGpu(new UpscaleEngineState.GpuView(identity,
            new UpscaleGpuDevicesEntry(true, DateTimeOffset.UtcNow, UpscaleGpu.SysfsSignature([GpuTestKit.Discrete]), [GpuTestKit.DiscreteDevice]),
            new Dictionary<string, UpscaleProbeEntry>
            {
                [UpscaleGpu.ProbeKey(key, UpscaleModelId.Maki2x)] = new(true, DateTimeOffset.UtcNow, Model: model),
            },
            new Dictionary<string, UpscaleProbeEntry>
            {
                [UpscaleGpu.ShapeKey(key, UpscaleModelId.Maki2x, width, height)] = new(true, DateTimeOffset.UtcNow, Model: model),
            },
            new Dictionary<string, IReadOnlyList<UpscaleGpuCrash>>(), new Dictionary<string, UpscaleGpuUnusable>()));
    }

    private string ModelFile => Path.Combine(_dir, "config", "models", "upscale", Info.FileName);

    /// <summary>The GPU step over a fake runtime and probe, with every worker on ONNX Runtime and leasing the fake runtime.</summary>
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
        var gpuRuntime = _gpuRuntime = new FakeGpuRuntime(_dir);
        var gpu = new UpscaleGpu(gpuRuntime, state, probe, runtime, _ => ModelFile, () => [GpuTestKit.Discrete], null, null,
            NullLogger.Instance, _ => GpuTestKit.Launch(lease: gpuRuntime.ResolveAndUse));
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

    private static Process StartRaw(string map, int delayMs = 0, int hangAt = 0, int shutdownMs = 3000)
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
        start.ArgumentList.Add(JsonSerializer.Serialize(new GpuWorkerOptions(UpscaleOptions.OnnxRuntimeEngine, "CPU", map, TestDelayMs: delayMs,
            TestHangAt: hangAt, ParentPid: Environment.ProcessId, ShutdownMs: shutdownMs), UpscaleProbe.Json));
        var process = Process.Start(start)!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        var ready = JsonSerializer.Deserialize<GpuWorkerReply>(process.StandardOutput.ReadLine()!, UpscaleProbe.Json)!;
        Assert.True(ready.Ready);
        return process;
    }

    private static void Write(Process child, GpuWorkerRequest request)
    {
        child.StandardInput.WriteLine(JsonSerializer.Serialize(request, UpscaleProbe.Json));
        child.StandardInput.Flush();
    }

    private static GpuWorkerReply Read(Process child) =>
        JsonSerializer.Deserialize<GpuWorkerReply>(child.StandardOutput.ReadLine()!, UpscaleProbe.Json)!;

    private static GpuWorkerReply Ask(Process child, GpuWorkerRequest request)
    {
        Write(child, request);
        var reply = Read(child);
        Assert.Equal(request.Id, reply.Id);
        return reply;
    }
}
