using System.Diagnostics;
using System.Text.Json;
using Maki.Api.Services.Upscaling;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using Xunit.Abstractions;

namespace Maki.Api.Tests.Upscaling;

/// <summary>
/// The real waifu2x ArtScan N2 through the GPU path with OpenVINO's CPU device standing in for the GPU: the release
/// file (19 MB) is not in the repository, so this runs only with <c>MAKI_ARTSCAN_N2</c> set to its path and prints
/// what it measured. It cannot prove an Intel GPU's f16 arithmetic.
/// </summary>
public sealed class ArtScanN2Checks(ITestOutputHelper output)
{
    private readonly UpscaleModelCatalog _catalog = new();

    private static string? ModelFile => Environment.GetEnvironmentVariable("MAKI_ARTSCAN_N2") is { Length: > 0 } path && File.Exists(path)
        ? path
        : null;

    [Fact]
    public void The_verify_probe_passes_its_one_shape_on_openvino()
    {
        if (ModelFile is not { } path || OpenVinoTestGate.Skipped)
        {
            return;
        }

        var request = new UpscaleProbeRequest(UpscaleOptions.OpenVinoEngine, UpscaleModelId.ArtScanN2.Value, path, 1, Device: "CPU",
            Kind: UpscaleProbeRequest.VerifyKind, OpenVinoFolder: Path.Combine(AppContext.BaseDirectory, OpenVinoRuntime.FolderName),
            ContextWidth: UpscaleModelPlans.LatticeContext, ContextHeight: UpscaleModelPlans.LatticeContext);
        using var writer = new StringWriter();
        var clock = Stopwatch.StartNew();
        var code = UpscaleProbe.RunChild(JsonSerializer.Serialize(request, UpscaleProbe.Json), writer);
        output.WriteLine($"verify exit {code} in {clock.Elapsed.TotalSeconds:F1} s: {writer}");
        Assert.Equal(0, code);
    }

    [Fact]
    public void Pages_through_the_gpu_worker_match_onnx_runtime_on_the_same_tiles()
    {
        if (ModelFile is not { } path || OpenVinoTestGate.Skipped)
        {
            return;
        }

        var info = _catalog.Get(UpscaleModelId.ArtScanN2);
        using var reference = new OnnxPageUpscaler(_catalog, null!, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<OnnxPageUpscaler>.Instance)
        {
            ChooseEngine = _ => EngineChoice.OnnxRuntime,
            ModelPathOf = _ => path,
        };
        using var worker = GpuTestKit.Worker(UpscaleOptions.OpenVinoEngine);
        using var throughWorker = new OnnxPageUpscaler(_catalog, null!, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<OnnxPageUpscaler>.Instance)
        {
            ChooseEngine = _ => EngineChoice.Gpu("CPU", "CPU"),
            ModelPathOf = _ => path,
            LoadEngine = (m, _, p) => new GpuWorkerTileModel(worker, m, p),
        };

        foreach (var page in new[] { UpscaleProbe.SamplePage(true), TileConformanceTests.Page(433, 517, 3), TileConformanceTests.Page(300, 260, 1) })
        {
            var luma = page.Bands == 1 || UpscalePixels.IsExactGrey(page.Pixels);
            var clock = Stopwatch.StartNew();
            var a = reference.Run(page, info, threads: 8, luma, CancellationToken.None);
            var ortSeconds = clock.Elapsed.TotalSeconds;
            clock.Restart();
            var b = throughWorker.Run(page, info, threads: 4, luma, CancellationToken.None);
            var workerSeconds = clock.Elapsed.TotalSeconds;
            var max = a.Pixels.Zip(b.Pixels, (x, y) => Math.Abs(x - y)).Max();
            var mse = a.Pixels.Zip(b.Pixels, (x, y) => (double)(x - y) * (x - y)).Average();
            output.WriteLine($"{page.Width}x{page.Height}x{page.Bands}: {info.Plan(page.Width, page.Height).Count} tiles, ORT {ortSeconds:F1} s, "
                + $"worker (OpenVINO CPU) {workerSeconds:F1} s, max {max} levels, PSNR {(mse == 0 ? 99 : 10 * Math.Log10(255.0 * 255 / mse)):F1} dB");
            Assert.True(max <= UpscaleProbe.GpuLevels, $"{max} levels apart");
        }
    }
}
