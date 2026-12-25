using Maki.Api.Configuration;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Images.Upscaling;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Maki.Api.Tests.Upscaling;

/// <summary>Upscalers on OpenVINO's CPU engine, disposed with the test.</summary>
public abstract class OpenVinoTestBase : IDisposable
{
    private static readonly string LibraryFolder = Path.Combine(AppContext.BaseDirectory, OpenVinoRuntime.FolderName);

    private protected readonly string _configDir = Path.Combine(Path.GetTempPath(), "maki-openvino-" + Guid.NewGuid().ToString("N"));
    private protected readonly FakeAppSettings _settings = new FakeAppSettings().Set(SettingKeys.UpscalingThreads, "2");
    private protected readonly UpscaleModelCatalog _catalog = new();
    private protected readonly OpenVinoTests.ListLogger<UpscaleEngines> _engineLog = new();
    private readonly List<(OnnxPageUpscaler Upscaler, OpenVinoRuntime Runtime)> _made = [];

    public void Dispose()
    {
        foreach (var (upscaler, runtime) in _made)
        {
            upscaler.Dispose();
            runtime.Dispose();
        }

        UpscaleTestKit.TryDelete(_configDir);
    }

    private protected (OnnxPageUpscaler Upscaler, OpenVinoRuntime Runtime) New(
        UpscaleModelId id, string? fixture, string? engine = "openvino", string? folder = null,
        Func<CpuTopology.Snapshot>? topology = null)
    {
        string? bundled = null;
        if (fixture is null)
        {
            bundled = Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder);
        }
        else
        {
            var models = Path.Combine(_configDir, "models", "upscale");
            Directory.CreateDirectory(models);
            File.Copy(Fixture(fixture), Path.Combine(models, _catalog.Get(id).FileName), overwrite: true);
        }

        var store = new UpscaleModelStore(new UpscaleTestKit.NoHttp(), new AppPaths(_configDir), _settings, _catalog,
            NullLogger<UpscaleModelStore>.Instance, bundled);
        var runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, folder ?? LibraryFolder);
        var upscaler = new OnnxPageUpscaler(_catalog, store, _settings, NullLogger<OnnxPageUpscaler>.Instance,
            new UpscaleEngines(runtime, _engineLog, engine, topology));
        _made.Add((upscaler, runtime));
        return (upscaler, runtime);
    }

    private protected static string Fixture(string name) => Path.Combine(Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!, name);

    private protected static string Bundled(UpscaleModelInfo info) =>
        Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder, info.FileName);

    private static (int Max, int Over1) Difference(byte[] expected, byte[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        int max = 0, over = 0;
        for (var i = 0; i < expected.Length; i++)
        {
            var d = Math.Abs(expected[i] - actual[i]);
            max = Math.Max(max, d);
            over += d > 1 ? 1 : 0;
        }

        return (max, over);
    }

    private protected void AssertWithinALevel(ITestOutputHelper output, string model, int width, int height, int bands)
    {
        var id = UpscaleModelId.Parse(model);
        var info = _catalog.Get(id);
        var source = TileConformanceTests.Page(width, height, bands);
        var today = TileConformanceTests.Reference(info, TileConformanceTests.Plan.Cpu, source, Bundled(info));
        var squareOrt = TileConformanceTests.Reference(info, TileConformanceTests.Plan.Square, source, Bundled(info));
        var (upscaler, _) = New(id, fixture: null);
        var squarePage = upscaler.Run(source, info, threads: 3, luma: bands == 1, CancellationToken.None);
        upscaler.ChooseEngine = _ => UpscaleEngines.OpenVinoCpu(info, threads: 3, physicalCores: 3, pinned: false) with { SquareContext = false };
        var exact = upscaler.Run(source, info, threads: 3, luma: bands == 1, CancellationToken.None);

        var exactDiff = Difference(today, exact.Pixels);
        var squareDiff = Difference(squareOrt, squarePage.Pixels);
        var squareToday = Difference(today, squarePage.Pixels);
        var ortSquareToday = Difference(today, squareOrt);
        output.WriteLine($"{model} {width}x{height}x{bands}: exact {exactDiff}, square vs ORT square {squareDiff}, " +
                         $"square vs today {squareToday}, ORT square vs today {ortSquareToday} ({today.Length} values)");
        Assert.InRange(exactDiff.Max, 0, 1);
        Assert.InRange(squareDiff.Max, 0, 1);
        // The square plan alone moves a few values on ONNX Runtime too (4 levels on a 3 px wide page); OpenVINO adds at most one.
        Assert.InRange(squareToday.Max, 0, Math.Max(3, ortSquareToday.Max + 1));
    }
}

/// <summary>The bundled model on small and odd pages. Apart from the large page, so the two run side by side.</summary>
public sealed class OpenVinoConformanceTests(ITestOutputHelper output) : OpenVinoTestBase
{
    public static TheoryData<string, int, int, int> SmallPages()
    {
        var data = new TheoryData<string, int, int, int>();
        foreach (var model in new[] { "maki-2x" })
        {
            foreach (var (width, height) in new[] { (1, 1), (3, 300), (255, 257), (256, 256), (257, 255), (300, 513) })
            {
                data.Add(model, width, height, 3);
            }

            data.Add(model, 300, 513, 1);
        }

        return data;
    }

    [OpenVinoTheory]
    [MemberData(nameof(SmallPages))]
    public void Openvino_stays_within_a_level_of_onnx_runtime_on_the_same_contexts(string model, int width, int height, int bands) =>
        AssertWithinALevel(output, model, width, height, bands);
}

public sealed class OpenVinoConformanceLargePageTests(ITestOutputHelper output) : OpenVinoTestBase
{
    [OpenVinoFact]
    public void Openvino_stays_within_a_level_of_onnx_runtime_on_a_large_page() =>
        AssertWithinALevel(output, "maki-2x", 784, 1145, 3);
}
