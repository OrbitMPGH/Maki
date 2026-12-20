using System.Diagnostics;
using Maki.Core.Images.Upscaling;
using Xunit.Abstractions;
namespace Maki.Api.Tests.Upscaling;
public abstract class GpuWorkerTestBase(ITestOutputHelper output) : IDisposable {
    protected readonly ITestOutputHelper output = output;
    protected const string Identity = "folder:current";
    protected readonly string _dir = Combine(GetTempPath(), "maki-gpu-worker-" + Guid.NewGuid().ToString("N"));
    protected readonly UpscaleModelCatalog _catalog = new();
    protected readonly List<IDisposable> _owned = [];
    private protected readonly FakeAppSettings _settings = new FakeAppSettings().Set(SettingKeys.UpscalingEnabled, "true").Set(SettingKeys.UpscalingModels, "maki-2x").Set(SettingKeys.UpscalingThreads, "4");
    private protected FakeGpuRuntime? _gpuRuntime;
    protected string Fixture => Combine(GetDirectoryName(UpscaleFixture.IdentityModelPath)!, "identity-2x-crop12.onnx");
    protected UpscaleModelInfo Info => _catalog.Get(UpscaleModelId.Maki2x);
    public void Dispose() {
        foreach (var owned in Enumerable.Reverse(_owned)) { owned.Dispose(); }
        UpscaleTestKit.TryDelete(_dir);
    }
    protected T Own<T>(T disposable) where T : IDisposable { _owned.Add(disposable); return disposable; }
    private protected OnnxPageUpscaler ForcedUpscaler(GpuWorker worker) {
        var upscaler = Own(new OnnxPageUpscaler(_catalog, null!, _settings, NullLogger<OnnxPageUpscaler>.Instance) { ChooseEngine = _ => EngineChoice.Gpu("GPU.0", "Test GPU"), ModelPathOf = _ => Fixture, });
        upscaler.LoadEngine = (model, _, path) => new GpuWorkerTileModel(worker, model, path);
        return upscaler;
    }
    protected OnnxPageUpscaler InProcess() => Own(new OnnxPageUpscaler(_catalog, null!, _settings, NullLogger<OnnxPageUpscaler>.Instance) { ChooseEngine = _ => EngineChoice.OnnxRuntime with { TileSize = UpscaleTiling.GpuTileSize }, ModelPathOf = _ => Fixture, });
    protected static Raster Inverted(int width, int height) {
        var page = TileConformanceTests.Page(width, height, 3);
        for (var i = 0; i < page.Pixels.Length; i++) { page.Pixels[i] = (byte)(255 - page.Pixels[i]); }
        return page;
    }
    protected static void KillAfter(OnnxPageUpscaler upscaler, List<int> pids, int tiles) {
        var done = 0;
        upscaler.TileCompleted = _ => {
            if (++done != tiles) { return; }
            int pid;
            lock (pids) { pid = pids[^1]; }
            using var process = Process.GetProcessById(pid);
            process.Kill();
        };
    }
    private protected static List<int> Pids(UpscaleGpu gpu, List<GpuWorker>? workers = null) {
        var pids = new List<int>();
        gpu.WorkerCreated = w => {
            workers?.Add(w);
            w.Started = p => {
                lock (pids) { pids.Add(p.Id); }
            };
        };
        return pids;
    }
    protected void Seed(UpscaleEngineState state, Raster source, string identity = Identity) {
        var model = ModelFingerprint.Of(ModelFile)!;
        var key = GpuTestKit.DiscreteKey;
        var (width, height) = UpscaleGpu.Shape(Info, source.Width, source.Height);
        state.ReplaceGpu(new UpscaleEngineState.GpuView(identity, new UpscaleGpuDevicesEntry(true, DateTimeOffset.UtcNow, UpscaleGpu.SysfsSignature([GpuTestKit.Discrete]), [GpuTestKit.DiscreteDevice]), new Dictionary<string, UpscaleProbeEntry> { [UpscaleGpu.ProbeKey(key, UpscaleModelId.Maki2x)] = new(true, DateTimeOffset.UtcNow, Model: model), }, new Dictionary<string, UpscaleProbeEntry> {
                [UpscaleGpu.ShapeKey(key, UpscaleModelId.Maki2x, width, height)] = new(true, DateTimeOffset.UtcNow, Model: model),
            },
            new Dictionary<string, IReadOnlyList<UpscaleGpuCrash>>(), new Dictionary<string, UpscaleGpuUnusable>()));
    }
    protected string ModelFile => Combine(_dir, "config", "models", "upscale", Info.FileName);
    private protected UpscaleGpu Gpu(out UpscaleEngineState state, out FakeProbe probe) {
        Directory.CreateDirectory(GetDirectoryName(ModelFile)!);
        File.Copy(Fixture, ModelFile, overwrite: true);
        var library = Combine(_dir, "openvino");
        Directory.CreateDirectory(library);
        File.WriteAllText(Combine(library, OpenVinoNative.FileName), "");
        var runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, library);
        state = new UpscaleEngineState(Combine(_dir, UpscaleEngineState.FileName), () => "ov", () => "Test CPU | 0-15 | max", NullLogger.Instance);
        probe = new FakeProbe();
        var gpuRuntime = _gpuRuntime = new FakeGpuRuntime(_dir);
        var gpu = new UpscaleGpu(gpuRuntime, state, probe, runtime, _ => ModelFile, () => [GpuTestKit.Discrete], null, null, NullLogger.Instance, _ => GpuTestKit.Launch(lease: gpuRuntime.ResolveAndUse));
        _owned.Add(gpu);
        return gpu;
    }
    protected OnnxPageUpscaler EngineUpscaler(UpscaleGpu gpu, out UpscaleEngines engines) {
        var library = Combine(_dir, "openvino");
        var runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, library);
        var state = new UpscaleEngineState(Combine(_dir, "cpu-" + UpscaleEngineState.FileName), () => "ov", () => "Test CPU | 0-15 | max", NullLogger.Instance);
        var calibration = Own(new UpscaleCalibration(new FakeProbe(), state, _catalog, _ => null, _settings, null, runtime, null, () => new CpuTopology.Snapshot(8, true, "the whole machine", "Test CPU | 0-15 | max"), NullLogger.Instance) { QuietBefore = Hours(1), });
        engines = new UpscaleEngines(runtime, NullLogger<UpscaleEngines>.Instance, null, () => new CpuTopology.Snapshot(8, true, "the whole machine", "Test CPU | 0-15 | max"), state, calibration, _ => ModelFile, gpu: gpu);
        var store = new UpscaleModelStore(new UpscaleTestKit.NoHttp(), new AppPaths(Combine(_dir, "config")), _settings, _catalog, NullLogger<UpscaleModelStore>.Instance);
        return Own(new OnnxPageUpscaler(_catalog, store, _settings, NullLogger<OnnxPageUpscaler>.Instance, engines));
    }
    protected static Process StartRaw(string map, int delayMs = 0, int hangAt = 0, int shutdownMs = 3000) {
        var (executable, prefix) = ProbeChild.Command()!.Value;
        var start = new ProcessStartInfo(executable) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false), UseShellExecute = false, CreateNoWindow = true, };
        foreach (var argument in prefix) { start.ArgumentList.Add(argument); }
        start.ArgumentList.Add(UpscaleGpuWorker.Argument);
        start.ArgumentList.Add(JsonSerializer.Serialize(new GpuWorkerOptions(UpscaleOptions.OnnxRuntimeEngine, "CPU", map, TestDelayMs: delayMs, TestHangAt: hangAt, ParentPid: Environment.ProcessId, ShutdownMs: shutdownMs), UpscaleProbe.Json));
        var process = Process.Start(start)!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        var ready = JsonSerializer.Deserialize<GpuWorkerReply>(process.StandardOutput.ReadLine()!, UpscaleProbe.Json)!;
        True(ready.Ready);
        return process;
    }
    private protected static void Write(Process child, GpuWorkerRequest request) { child.StandardInput.WriteLine(JsonSerializer.Serialize(request, UpscaleProbe.Json)); child.StandardInput.Flush(); }
    private protected static GpuWorkerReply Read(Process child) => JsonSerializer.Deserialize<GpuWorkerReply>(child.StandardOutput.ReadLine()!, UpscaleProbe.Json)!;
    private protected static GpuWorkerReply Ask(Process child, GpuWorkerRequest request) { Write(child, request); var reply = Read(child); Equal(request.Id, reply.Id); return reply; }
}
public sealed class GpuWorkerTests(ITestOutputHelper output) : GpuWorkerTestBase(output) {
    [ProbeChildFact]
    public void Concurrent_runs_in_the_worker_give_the_pixels_of_the_engine_in_process() {
        var worker = Own(GpuTestKit.Worker());
        var upscaler = ForcedUpscaler(worker);
        var inProcess = InProcess();
        foreach (var bands in new[] { 3, 1 }) { var source = TileConformanceTests.Page(784, 1145, bands); var expected = inProcess.Run(source, Info, threads: 4, luma: bands == 1, default); var page = upscaler.Run(source, Info, threads: 4, luma: bands == 1, default); Equal(expected.Pixels, page.Pixels); }
        Equal(1, worker.Starts);
        var stats = worker.Stats()!;
        output.WriteLine($"worker {stats.Pid}: rss {stats.RssBytes / 1048576} MiB, {stats.Runs} runs, at most {stats.MostInFlight} in flight");
        True(stats.Runs > 0);
        Equal(worker.Process!.Id, stats.Pid);
        True(stats.RssBytes > 0);
    }
    [ProbeChildFact]
    public void Never_more_than_two_tiles_are_inside_the_backend_while_four_host_workers_feed_it() {
        var worker = Own(GpuTestKit.Worker(delayMs: 25));
        var upscaler = ForcedUpscaler(worker);
        var workers = 0;
        upscaler.WorkerStarted = _ => Interlocked.Increment(ref workers);
        upscaler.Run(TileConformanceTests.Page(784, 1145, 3), Info, threads: 16, luma: false, default);
        Equal(4, workers);
        Equal(EngineChoice.GpuInFlight, worker.Stats()!.MostInFlight);
    }
    [ProbeChildFact]
    public void A_cancelled_page_never_leaves_a_late_tile_in_the_next_pages_slots() {
        var worker = Own(GpuTestKit.Worker(delayMs: 40));
        var upscaler = ForcedUpscaler(worker);
        var inProcess = InProcess();
        foreach (var (width, height) in new[] { (784, 1145), (600, 700) }) {
            using var cancel = new CancellationTokenSource();
            upscaler.TileCompleted = _ => cancel.Cancel();
            var clock = Stopwatch.StartNew();
            ThrowsAny<OperationCanceledException>(() => upscaler.Run(TileConformanceTests.Page(784, 1145, 3), Info, threads: 4, luma: false, cancel.Token));
            output.WriteLine($"The cancelled page returned after {clock.ElapsedMilliseconds} ms");
            upscaler.TileCompleted = null;
            var next = Inverted(width, height);
            var expected = inProcess.Run(next, Info, threads: 4, luma: false, default);
            Equal(expected.Pixels, upscaler.Run(next, Info, threads: 4, luma: false, default).Pixels);
        }
        Equal(1, worker.Starts);
        True(worker.Running);
    }
    [ProbeChildFact]
    public void A_run_that_never_answers_times_out_and_kills_the_child() {
        var worker = Own(GpuTestKit.Worker(hangAt: 3));
        worker.RunTimeout = Ms(750);
        var pids = new List<int>();
        worker.Started = p => pids.Add(p.Id);
        var upscaler = ForcedUpscaler(worker);
        var clock = Stopwatch.StartNew();
        var thrown = Throws<GpuWorkerException>(() => upscaler.Run(TileConformanceTests.Page(784, 1145, 3), Info, threads: 4, luma: false, default));
        output.WriteLine($"{thrown.Message} after {clock.Elapsed.TotalSeconds:F1} s");
        True(thrown.Crash);
        NotNull(thrown.Worker);
        True(GpuTestKit.Gone(Single(pids)));
        False(worker.Running);
        True(clock.Elapsed < Secs(20));
    }
    [ProbeChildFact]
    public void Stopping_the_worker_under_a_page_fails_it_as_no_crash() {
        var worker = Own(GpuTestKit.Worker(hangAt: 2));
        (worker.StopWait, worker.QuitWait) = (Ms(150), Ms(250));
        var upscaler = ForcedUpscaler(worker);
        using var firstTile = new ManualResetEventSlim();
        upscaler.TileCompleted = _ => firstTile.Set();
        var page = Task.Run(() => upscaler.Run(TileConformanceTests.Page(784, 1145, 3), Info, threads: 4, luma: false, default));
        True(firstTile.Wait(Secs(30)));
        Thread.Sleep(50);
        worker.Stop();
        var thrown = Throws<GpuWorkerException>(() => page.GetAwaiter().GetResult());
        False(thrown.Crash);
    }
    [ProbeChildFact]
    public void Releasing_the_last_model_ends_the_child_and_the_next_page_starts_another() {
        var worker = Own(GpuTestKit.Worker());
        var pids = new List<int>();
        worker.Started = p => pids.Add(p.Id);
        var upscaler = ForcedUpscaler(worker);
        var source = TileConformanceTests.Page(300, 513, 3);
        upscaler.Run(source, Info, threads: 4, luma: false, default);
        Equal(0, upscaler.ReleaseIfIdle(Mins(3)));
        True(worker.Running);
        Equal(1, upscaler.ReleaseIfIdle(TimeSpan.Zero));
        True(GpuTestKit.Gone(pids[0]));
        False(worker.Running);
        upscaler.Run(source, Info, threads: 4, luma: false, default);
        Equal(2, pids.Count);
        True(worker.Running);
    }
    [ProbeChildFact]
    public void A_retired_model_closing_beside_its_replacement_keeps_the_child_and_its_compile() {
        var worker = Own(GpuTestKit.Worker());
        var retired = new GpuWorkerTileModel(worker, Info, Fixture);
        using var replacement = new GpuWorkerTileModel(worker, Info, Fixture);
        using (replacement.Prepare(120, 120, 2, 1)) {
        }
        retired.Dispose();
        True(worker.Running);
        Equal((120, 120), worker.ShapeOf(Info.Id.Value));
        using (replacement.Prepare(120, 120, 2, 1)) {
        }
        Equal((1, 1), (worker.Starts, replacement.Compiles));
    }
}
public sealed class GpuWorkerRecoveryTests(ITestOutputHelper output) : GpuWorkerTestBase(output) {
    [ProbeChildFact]
    public async Task Shutdown_leaves_no_child() {
        var gpu = Gpu(out var state, out _);
        var upscaler = EngineUpscaler(gpu, out _);
        var pids = new List<int>();
        gpu.WorkerCreated = w => w.Started = p => pids.Add(p.Id);
        var options = await UpscaleOptions.LoadAsync(_settings, default);
        var source = TileConformanceTests.Page(300, 513, 3);
        Seed(state, source);
        upscaler.Run(source, Info, threads: 4, luma: false, default, options: options);
        Single(pids);
        upscaler.Dispose();
        gpu.Dispose();
        True(GpuTestKit.Gone(pids[0], 6000));
        Equal(_gpuRuntime!.Leases, _gpuRuntime.Released);
    }
    [ProbeChildFact]
    public async Task A_killed_child_fails_the_page_to_the_cpu_and_the_second_crash_in_a_day_stops_the_gpu() {
        var gpu = Gpu(out var state, out var probe);
        var upscaler = EngineUpscaler(gpu, out var engines);
        var pids = Pids(gpu);
        var options = await UpscaleOptions.LoadAsync(_settings, default);
        var source = TileConformanceTests.Page(784, 1145, 3);
        var onGpu = TileConformanceTests.Reference(Info, TileConformanceTests.Plan.Gpu, source, Fixture);
        var onCpu = TileConformanceTests.Reference(Info, TileConformanceTests.Plan.Cpu, source, Fixture);
        Seed(state, source);
        Equal(onGpu, upscaler.Run(source, Info, threads: 4, luma: false, default, options: options).Pixels);
        Single(pids);
        KillAfter(upscaler, pids, tiles: 3);
        var page = upscaler.Run(source, Info, threads: 4, luma: false, default, options: options);
        Equal(onCpu, page.Pixels);
        Single(state.Gpu(Identity).Crashes[GpuTestKit.DiscreteKey]);
        Empty(state.Gpu(Identity).Unusable);
        upscaler.TileCompleted = null;
        Equal(onGpu, upscaler.Run(source, Info, threads: 4, luma: false, default, options: options).Pixels);
        Equal(2, pids.Count);
        True(GpuTestKit.Gone(pids[0]));
        KillAfter(upscaler, pids, tiles: 3);
        Equal(onCpu, upscaler.Run(source, Info, threads: 4, luma: false, default, options: options).Pixels);
        Equal(2, state.Gpu(Identity).Crashes[GpuTestKit.DiscreteKey].Count);
        Equal(UpscaleGpu.Crashed, state.Gpu(Identity).Unusable[GpuTestKit.DiscreteKey].Reason);
        upscaler.TileCompleted = null;
        Equal(EngineChoice.OnnxRuntime, engines.Choose(Info, 4, null, new GpuPage(options, source.Width, source.Height)));
        Equal(onCpu, upscaler.Run(source, Info, threads: 4, luma: false, default, options: options).Pixels);
        Equal(2, pids.Count);
        DoesNotContain(probe.Requests, r => r.Kind != UpscaleProbeRequest.DevicesKind);
    }
    [ProbeChildFact]
    public async Task A_runtime_promoted_while_a_child_runs_restarts_the_child_on_the_new_runtime() {
        var gpu = Gpu(out var state, out _);
        gpu.CacheFor = TimeSpan.Zero;
        var upscaler = EngineUpscaler(gpu, out _);
        var workers = new List<GpuWorker>();
        var pids = Pids(gpu, workers);
        var options = await UpscaleOptions.LoadAsync(_settings, default);
        var source = TileConformanceTests.Page(784, 1145, 3);
        var onGpu = TileConformanceTests.Reference(Info, TileConformanceTests.Plan.Gpu, source, Fixture);
        Seed(state, source);
        Equal(onGpu, upscaler.Run(source, Info, threads: 4, luma: false, default, options: options).Pixels);
        Equal(Identity, Single(workers).Runtime);
        _gpuRuntime!.Current = FakeGpuRuntime.Folder(_dir, "next", "27.1.1-igc2.44.1");
        Seed(state, source, "intel:27.1.1-igc2.44.1");
        Equal(onGpu, upscaler.Run(source, Info, threads: 4, luma: false, default, options: options).Pixels);
        Equal(2, pids.Count);
        True(GpuTestKit.Gone(pids[0]));
        Equal("intel:27.1.1-igc2.44.1", workers[0].Runtime);
        Empty(state.Gpu("intel:27.1.1-igc2.44.1").Crashes);
        await gpu.Probing.WaitAsync(Secs(10));
        Equal(_gpuRuntime.Leases - 1, _gpuRuntime.Released);
    }
    [ProbeChildFact]
    public async Task A_page_checked_on_one_runtime_runs_on_the_cpu_when_the_worker_would_lease_another() {
        var gpu = Gpu(out var state, out _);
        var upscaler = EngineUpscaler(gpu, out _);
        var pids = Pids(gpu);
        var options = await UpscaleOptions.LoadAsync(_settings, default);
        var source = TileConformanceTests.Page(784, 1145, 3);
        var onCpu = TileConformanceTests.Reference(Info, TileConformanceTests.Plan.Cpu, source, Fixture);
        Seed(state, source);
        _gpuRuntime!.LeaseInstead = FakeGpuRuntime.Folder(_dir, "next", "27.1.1-igc2.44.1");
        Equal(onCpu, upscaler.Run(source, Info, threads: 4, luma: false, default, options: options).Pixels);
        Empty(pids);
        Empty(state.Gpu(Identity).Crashes);
        await gpu.Probing.WaitAsync(Secs(10));
        Equal(_gpuRuntime.Leases, _gpuRuntime.Released);
    }
    [ProbeChildFact]
    public async Task A_gpu_failure_on_a_whole_buffer_page_runs_it_again_on_the_cpu() {
        var gpu = Gpu(out var state, out _);
        var upscaler = EngineUpscaler(gpu, out _);
        var pids = Pids(gpu);
        var source = TileConformanceTests.Page(784, 1145, 1);
        Seed(state, source);
        KillAfter(upscaler, pids, tiles: 3);
        var result = await upscaler.UpscaleAsync(source.EncodePng(), UpscaleModelId.Maki2x, default);
        Equal((UpscaleOutcome.Ready, "webp"), (result.Outcome, result.Extension));
        Single(pids);
        Single(state.Gpu(Identity).Crashes[GpuTestKit.DiscreteKey]);
    }
    [JpegXlFact] public async Task A_gpu_failure_on_a_streamed_jpeg_xl_page_runs_it_again_whole_on_the_cpu() {
        if (ProbeChild.Command() is null) { return; }
        var gpu = Gpu(out var state, out _);
        var upscaler = EngineUpscaler(gpu, out _);
        var pids = Pids(gpu);
        var streamed = 0;
        upscaler.StreamStarted = _ => streamed++;
        var source = TileConformanceTests.Page(784, 1145, 3);
        Seed(state, source);
        KillAfter(upscaler, pids, tiles: 3);
        var result = await upscaler.UpscaleAsync(source.EncodePng(), UpscaleModelId.Maki2x, default);
        Equal((UpscaleOutcome.Ready, "jxl"), (result.Outcome, result.Extension));
        Equal(1, streamed);
        Single(pids);
        Single(state.Gpu(Identity).Crashes[GpuTestKit.DiscreteKey]);
    }
    [Fact] public void A_map_that_cannot_be_made_or_a_child_that_cannot_start_releases_the_lease() {
        var runtime = new FakeGpuRuntime(_dir);
        var launch = new GpuWorkerLaunch(UpscaleOptions.OnnxRuntimeEngine, null, runtime.ResolveAndUse, (Combine(_dir, "no-such-program"), []), Device: "CPU");
        var worker = Own(new GpuWorker("key", launch, NullLogger.Instance));
        var target = new GpuTarget("GPU.0", Identity);
        worker.CreateMap = () => throw new IOException("No room for the map.");
        using (worker.EnterPage()) { Throws<IOException>(() => worker.Load("maki-2x", Fixture, 120, 120, 12, 2, target, out _)); }
        Equal((1, 1, 0), (runtime.Leases, runtime.Released, worker.Starts));
        var folder = Combine(_dir, "maps");
        Directory.CreateDirectory(folder);
        worker.CreateMap = () => GpuTileMap.Create(folder);
        using (worker.EnterPage()) { False(Throws<GpuWorkerException>(() => worker.Load("maki-2x", Fixture, 120, 120, 12, 2, target, out _)).Crash); }
        Equal((2, 2, 0), (runtime.Leases, runtime.Released, worker.Starts));
        Empty(Directory.GetFiles(folder));
    }
    [Fact] public async Task A_page_waiting_for_the_worker_can_be_cancelled_and_a_probe_sends_pages_away_at_once() {
        var gate = new GpuDeviceGate();
        var worker = Own(new GpuWorker("key", new GpuWorkerLaunch(UpscaleOptions.OnnxRuntimeEngine, null, null), NullLogger.Instance, gate));
        using (worker.EnterPage()) { using var cancel = new CancellationTokenSource(Ms(200)); ThrowsAny<OperationCanceledException>(() => worker.EnterPage(cancel.Token)); }
        var probe = gate.ProbeAsync(default);
        True(probe.IsCompleted);
        using (await probe) { True(gate.Probing); False(Throws<GpuWorkerException>(() => worker.EnterPage()).Crash); }
        var page = worker.EnterPage();
        var waiting = gate.ProbeAsync(default);
        False(waiting.IsCompleted);
        Throws<GpuWorkerException>(() => worker.EnterPage());
        page.Dispose();
        (await waiting.WaitAsync(Secs(5))).Dispose();
        worker.EnterPage().Dispose();
    }
    [Fact] public async Task A_second_probe_waits_for_the_first_instead_of_failing() {
        var gate = new GpuDeviceGate();
        var first = await gate.ProbeAsync(default);
        var second = gate.ProbeAsync(default);
        False(second.IsCompleted);
        first.Dispose();
        (await second.WaitAsync(Secs(5))).Dispose();
        False(gate.Probing);
    }
    [Fact] public void A_background_probe_starts_only_on_a_quiet_device_and_a_page_stops_it() {
        var gate = new GpuDeviceGate();
        True(gate.QuietFor(TimeSpan.Zero));
        True(gate.TryEnterPage());
        Null(gate.TryBackground());
        False(gate.QuietFor(TimeSpan.Zero));
        gate.ExitPage();
        False(gate.QuietFor(Mins(1)));
        Null(gate.TryBackground(Mins(1)));
        var hold = gate.TryBackground()!;
        NotNull(hold);
        False(gate.Probing);
        False(gate.QuietFor(TimeSpan.Zero));
        Null(gate.TryBackground());
        using var stopped = hold.Stop.Register(hold.Dispose);
        True(gate.TryEnterPage());
        True(hold.Stop.IsCancellationRequested);
        gate.ExitPage();
        var cancelled = gate.TryBackground()!;
        gate.CancelBackground();
        True(cancelled.Stop.IsCancellationRequested);
        False(gate.Probing);
        cancelled.Dispose();
        gate.BackgroundYield = Ms(100);
        var stuck = gate.TryBackground()!;
        False(gate.TryEnterPage());
        stuck.Dispose();
        True(gate.TryEnterPage());
        gate.ExitPage();
    }
    [Fact] public void A_second_background_probe_cannot_take_the_device_from_a_page_that_stopped_the_first() {
        var gate = new GpuDeviceGate();
        var first = gate.TryBackground()!;
        GpuDeviceGate.BackgroundHold? second = null;
        using var stopped = first.Stop.Register(() => { first.Dispose(); second = gate.TryBackground(); });
        True(gate.TryEnterPage());
        Null(second);
        gate.ExitPage();
    }
    [Fact] public async Task A_probe_stops_a_background_probe_before_it_takes_the_device() {
        var gate = new GpuDeviceGate();
        var hold = gate.TryBackground()!;
        using var stopped = hold.Stop.Register(hold.Dispose);
        using (await gate.ProbeAsync(default).WaitAsync(Secs(5))) { True(hold.Stop.IsCancellationRequested); True(gate.Probing); Null(gate.TryBackground()); }
        False(gate.Probing);
    }
}
public sealed class GpuWorkerRawProtocolTests(ITestOutputHelper output) : GpuWorkerTestBase(output) {
    [ProbeChildFact]
    public void The_protocol_loads_runs_reshapes_answers_stats_and_quits_with_exit_0() {
        using var map = GpuTileMap.Create(GetTempPath());
        using var child = StartRaw(map.Path);
        var info = Info;
        using var model = OnnxTileModel.Load(Fixture, info.InputName);
        foreach (var (width, height, id) in new[] { (176, 196, 1), (220, 256, 3) }) {
            var load = Ask(child, new GpuWorkerRequest(id, GpuWorkerRequest.Load, "maki-2x", Fixture, width, height));
            True(load.Ok, load.Error);
            Equal(((width - 24) * 2, (height - 24) * 2), (load.OutputWidth, load.OutputHeight));
            var input = new byte[width * height * 3];
            new Random(id).NextBytes(input);
            input.CopyTo(map.Input(2, input.Length));
            True(Ask(child, new GpuWorkerRequest(id + 1, GpuWorkerRequest.Run, "maki-2x", Slot: 2)).Ok);
            using var page = model.Prepare(width, height, 2, 1);
            var buffers = new PinnedTileBuffers(model, width, height, 2, 2);
            using var runner = page.CreateRunner(buffers, default);
            buffers.FillInterleaved(input);
            runner.Run(default);
            var expected = new byte[buffers.OutputLength];
            buffers.ReadInto(expected);
            Equal(expected, map.Output(2, expected.Length).ToArray());
        }
        var stats = Ask(child, new GpuWorkerRequest(9, GpuWorkerRequest.Stats));
        Equal((child.Id, 2L), (stats.Stats!.Pid, stats.Stats.Runs));
        False(Ask(child, new GpuWorkerRequest(10, GpuWorkerRequest.Run, "span-s", Slot: 0)).Ok);
        False(Ask(child, new GpuWorkerRequest(11, GpuWorkerRequest.Run, "maki-2x", Slot: 7)).Ok);
        child.StandardInput.WriteLine(JsonSerializer.Serialize(new GpuWorkerRequest(12, GpuWorkerRequest.Quit), UpscaleProbe.Json));
        child.StandardInput.Flush();
        True(child.WaitForExit(10_000));
        Equal(0, child.ExitCode);
    }
    [ProbeChildFact]
    public void Runs_on_one_slot_are_answered_in_order_and_a_load_waits_for_them() {
        using var map = GpuTileMap.Create(GetTempPath());
        using var child = StartRaw(map.Path, delayMs: 100);
        True(Ask(child, new GpuWorkerRequest(1, GpuWorkerRequest.Load, "maki-2x", Fixture, 120, 120)).Ok);
        foreach (var id in new long[] { 2, 3, 4 }) { Write(child, new GpuWorkerRequest(id, GpuWorkerRequest.Run, "maki-2x", Slot: 1)); }
        Write(child, new GpuWorkerRequest(5, GpuWorkerRequest.Load, "maki-2x", Fixture, 176, 196));
        Write(child, new GpuWorkerRequest(6, GpuWorkerRequest.Run, "maki-2x", Slot: 1));
        var answered = Enumerable.Range(0, 5).Select(_ => Read(child)).ToList();
        Equal([2L, 3, 4, 5, 6], answered.Select(r => r.Id));
        All(answered, r => True(r.Ok, r.Error));
        Equal((152 * 2, 172 * 2), (answered[3].OutputWidth, answered[3].OutputHeight));
        child.StandardInput.Close();
        True(child.WaitForExit(10_000));
    }
    [ProbeChildFact]
    public void Closing_standard_input_ends_the_child() { using var map = GpuTileMap.Create(GetTempPath()); using var child = StartRaw(map.Path); True(Ask(child, new GpuWorkerRequest(1, GpuWorkerRequest.Load, "maki-2x", Fixture, 120, 120)).Ok); child.StandardInput.Close(); True(child.WaitForExit(10_000)); Equal(0, child.ExitCode); }
    [ProbeChildFact]
    public void Closing_standard_input_while_a_tile_hangs_ends_the_child_within_its_bound() {
        using var map = GpuTileMap.Create(GetTempPath());
        using var child = StartRaw(map.Path, hangAt: 1, shutdownMs: 1500);
        True(Ask(child, new GpuWorkerRequest(1, GpuWorkerRequest.Load, "maki-2x", Fixture, 120, 120)).Ok);
        Write(child, new GpuWorkerRequest(2, GpuWorkerRequest.Run, "maki-2x", Slot: 0));
        Write(child, new GpuWorkerRequest(3, GpuWorkerRequest.Load, "maki-2x", Fixture, 176, 196));
        Thread.Sleep(300);
        var clock = Stopwatch.StartNew();
        child.StandardInput.Close();
        True(child.WaitForExit(15_000));
        output.WriteLine($"The child exited {clock.ElapsedMilliseconds} ms after its input closed, code {child.ExitCode}");
        Equal(UpscaleGpuWorker.ExitUnfinished, child.ExitCode);
        InRange(clock.Elapsed, Ms(1000), Secs(10));
    }
    [ProbeChildFact]
    public void On_linux_the_child_dies_with_its_parent_even_with_its_input_open() {
        if (!OperatingSystem.IsLinux()) { return; }
        True(WorkerDiesWithItsShell(tied: true));
        False(WorkerDiesWithItsShell(tied: false));
    }
    private static bool WorkerDiesWithItsShell(bool tied) {
        using var map = GpuTileMap.Create(GetTempPath());
        var (executable, prefix) = ProbeChild.Command()!.Value;
        const int Placeholder = 999_999_999;
        var options = JsonSerializer.Serialize(new GpuWorkerOptions(UpscaleOptions.OnnxRuntimeEngine, "CPU", map.Path, ParentPid: tied ? Placeholder : 0), UpscaleProbe.Json);
        var command = string.Join(' ', new[] { executable }.Concat(prefix).Append(UpscaleGpuWorker.Argument).Select(a => $"'{a}'"));
        var start = new ProcessStartInfo("/bin/sh") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add($"exec 3<&0; {command} \"$(printf '%s' \"$MAKI_TEST_OPTIONS\" | sed \"s/{Placeholder}/$$/\")\" <&3 3<&- & echo \"pid $!\"; wait");
        start.Environment["MAKI_TEST_OPTIONS"] = options;
        using var shell = Process.Start(start)!;
        int? pid = null;
        var ready = false;
        while ((pid is null || !ready) && shell.StandardOutput.ReadLine() is { } line) {
            if (line.StartsWith("pid ", Ordinal)) { pid = int.Parse(line[4..], System.Globalization.CultureInfo.InvariantCulture); }
            else if (line.StartsWith('{')) { ready = JsonSerializer.Deserialize<GpuWorkerReply>(line, UpscaleProbe.Json)!.Ready; }
        }
        True(ready);
        False(GpuTestKit.Gone(pid!.Value, 500));
        shell.Kill();
        var gone = GpuTestKit.Gone(pid.Value, tied ? 5000 : 1500);
        if (!gone) { using var stray = Process.GetProcessById(pid.Value); stray.Kill(); }
        shell.StandardInput.Close();
        return gone;
    }
}
