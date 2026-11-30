using System.Diagnostics;
using Maki.Api.Services.Upscaling;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Maki.Api.Tests.Upscaling;

/// <summary>
/// What the process boundary costs: the GPU plan's tile stage through the worker against the same engine in this
/// process, with the same host workers and two tiles in flight, paired and alternating. Runs only with
/// <c>MAKI_GPU_WORKER_BENCH=1</c>; prints the figures.
/// </summary>
public sealed class GpuWorkerBench(ITestOutputHelper output)
{
    private readonly UpscaleModelCatalog _catalog = new();

    [Theory]
    [InlineData("onnxruntime", "maki-2x")]
    [InlineData("onnxruntime", "maki-2x-hq")]
    [InlineData("openvino", "maki-2x")]
    [InlineData("openvino", "maki-2x-hq")]
    [InlineData("onnxruntime", "identity")]
    public void Tile_stage_through_the_worker_against_in_process(string backend, string model)
    {
        if (Environment.GetEnvironmentVariable("MAKI_GPU_WORKER_BENCH") != "1"
            || (backend == "openvino" && OpenVinoTestGate.Skipped))
        {
            return;
        }

        // The identity fixture costs almost nothing to infer, so its figures are the process boundary alone.
        var info = _catalog.Get(model == "identity" ? UpscaleModelId.Maki2x : UpscaleModelId.Parse(model));
        var path = model == "identity"
            ? Path.Combine(Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!, "identity-2x-crop12.onnx")
            : Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder, info.FileName);
        var choice = EngineChoice.Gpu("CPU", "CPU");
        using var runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, Path.Combine(AppContext.BaseDirectory, OpenVinoRuntime.FolderName));
        using var inProcess = new OnnxPageUpscaler(_catalog, null!, null!, NullLogger<OnnxPageUpscaler>.Instance)
        {
            ChooseEngine = _ => choice,
            ModelPathOf = _ => path,
            LoadEngine = (m, c, p) => backend == "openvino"
                ? OpenVinoTileModel.Load(runtime, p, m, c with { Streams = 2 }, NullLogger.Instance)
                : new GatedOrt(OnnxTileModel.Load(p, m.InputName), EngineChoice.GpuInFlight),
        };
        using var worker = GpuTestKit.Worker(backend);
        using var throughWorker = new OnnxPageUpscaler(_catalog, null!, null!, NullLogger<OnnxPageUpscaler>.Instance)
        {
            ChooseEngine = _ => choice,
            ModelPathOf = _ => path,
            LoadEngine = (m, _, p) => new GpuWorkerTileModel(worker, m, p),
        };

        var pages = new[] { UpscaleProbe.SamplePage(false), TileConformanceTests.Page(784, 1145, 3), TileConformanceTests.Page(1080, 1899, 3) };
        foreach (var page in pages)
        {
            var luma = page.Bands == 1 || UpscalePixels.IsExactGrey(page.Pixels);
            var a = inProcess.Run(page, info, threads: 4, luma, CancellationToken.None);
            var b = throughWorker.Run(page, info, threads: 4, luma, CancellationToken.None);
            var max = a.Pixels.Zip(b.Pixels, (x, y) => Math.Abs(x - y)).Max();
            var ratios = new List<double>();
            double sumA = 0, sumB = 0, cpuA = 0, cpuB = 0;
            using var child = Process.GetProcessById(worker.Process!.Id);
            using var self = Process.GetCurrentProcess();
            double Cpu()
            {
                child.Refresh();
                self.Refresh();
                return self.TotalProcessorTime.TotalSeconds + child.TotalProcessorTime.TotalSeconds;
            }

            var rounds = int.TryParse(Environment.GetEnvironmentVariable("MAKI_GPU_WORKER_BENCH_ROUNDS"), out var r) ? r : 8;
            for (var round = 0; round < rounds; round++)
            {
                var first = round % 2 == 0;
                var c0 = Cpu();
                var tA = Time(() => (first ? inProcess : throughWorker).Run(page, info, 4, luma, CancellationToken.None));
                var c1 = Cpu();
                var tB = Time(() => (first ? throughWorker : inProcess).Run(page, info, 4, luma, CancellationToken.None));
                var c2 = Cpu();
                cpuA += first ? c1 - c0 : c2 - c1;
                cpuB += first ? c2 - c1 : c1 - c0;
                var (inP, worked) = first ? (tA, tB) : (tB, tA);
                sumA += inP;
                sumB += worked;
                ratios.Add(worked / inP);
            }

            ratios.Sort();
            var tiles = throughWorker.InferredTiles(page, info, choice);
            output.WriteLine(
                $"{backend} {model} {page.Width}x{page.Height}: in process {sumA / rounds * 1000:F1} ms, worker {sumB / rounds * 1000:F1} ms, " +
                $"worker/in-process median {ratios[rounds / 2]:F3} (min {ratios[0]:F3}, max {ratios[^1]:F3}), max diff {max}, " +
                $"{tiles} tiles, {(sumB - sumA) / rounds / tiles * 1000:F2} ms a tile more through the worker, CPU s a page {cpuA / rounds:F2} against {cpuB / rounds:F2}");
        }
    }

    private static double Time(Action run)
    {
        var clock = Stopwatch.StartNew();
        run();
        return clock.Elapsed.TotalSeconds;
    }

    /// <summary>ONNX Runtime with the worker's two-in-flight gate, so both sides run the same way.</summary>
    private sealed class GatedOrt(OnnxTileModel inner, int inFlight) : TileModel
    {
        private readonly SemaphoreSlim _gate = new(inFlight);

        public override UpscaleEngineKind Kind => UpscaleEngineKind.OpenVinoGpu;
        public override int ContextCrop => inner.ContextCrop;
        public override bool HalfInput => inner.HalfInput;
        public override bool HalfOutput => inner.HalfOutput;

        public override TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers) =>
            new Page(this, inner.Prepare(contextWidth, contextHeight, modelScale, workers));

        public override void Dispose() => inner.Dispose();

        private sealed class Page(GatedOrt owner, TilePage page) : TilePage
        {
            public override int Concurrency => page.Concurrency;

            public override TileRunner CreateRunner(TileBuffers buffers, CancellationToken stop) => new Runner(owner, page.CreateRunner(buffers, stop));

            public override void Dispose() => page.Dispose();
        }

        private sealed class Runner(GatedOrt owner, TileRunner runner) : TileRunner
        {
            public override void Run(CancellationToken ct)
            {
                owner._gate.Wait(ct);
                try
                {
                    runner.Run(ct);
                }
                finally
                {
                    owner._gate.Release();
                }
            }

            public override void Dispose() => runner.Dispose();
        }
    }
}
