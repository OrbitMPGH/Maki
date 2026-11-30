using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Maki.Api.Configuration;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using Maki.Metadata.Embedding;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Maki.Api.Tests.Upscaling;

/// <summary>
/// Runs pages through the upscaler on each tile plan and engine path, and compares them with a reference
/// written here, independent of <c>RunTiles</c>: plan the tiles, run each context through a bare session
/// one at a time, crop, place, snap. Same session options, same contexts, so no tolerance. The GPU plan
/// goes through the GPU code path (host workers, an in-flight gate, a shape per page) with an ONNX
/// Runtime runner underneath, which proves the tiling, buffers, stitch and shape handling on small and
/// odd pages. It cannot prove a GPU's arithmetic.
/// </summary>
public class TileConformanceTests : IDisposable
{
    public enum Plan
    {
        Cpu,
        Square,
        Gpu,
    }

    private static readonly EngineChoice GpuChoice = new(
        UpscaleEngineKind.OpenVinoGpu, "GPU.test", "Test GPU", UpscaleTiling.GpuTileSize, false, 0, false, 2);

    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "maki-conformance-" + Guid.NewGuid().ToString("N"));
    private readonly FakeAppSettings _settings = new FakeAppSettings().Set(SettingKeys.UpscalingThreads, "3");
    private readonly UpscaleModelCatalog _catalog = new();

    public void Dispose() => UpscaleTestKit.TryDelete(_configDir);

    public static TheoryData<string, Plan, int, int, int> FixturePages()
    {
        var data = new TheoryData<string, Plan, int, int, int>();
        (int, int)[] sizes = [(1, 1), (3, 300), (255, 257), (256, 256), (257, 255), (300, 513), (784, 1145)];
        foreach (var fixture in new[] { "identity-2x-crop12.onnx", "identity-2x-fp16.onnx" })
        foreach (var plan in Enum.GetValues<Plan>())
        foreach (var (width, height) in sizes)
        foreach (var bands in new[] { 3, 1 })
        {
            data.Add(fixture, plan, width, height, bands);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(FixturePages))]
    public void A_fixture_model_matches_the_reference_on_every_plan(string fixture, Plan plan, int width, int height, int bands)
    {
        var id = fixture.Contains("crop12", StringComparison.Ordinal) ? UpscaleModelId.Maki2x : UpscaleModelId.SpanS;
        using var upscaler = NewUpscaler(id, plan, fixture);
        var source = Page(width, height, bands);

        AssertMatchesReference(upscaler, id, plan, source, ModelPath(id, fixture));
    }

    public static TheoryData<string, Plan, int, int, int> BundledPages()
    {
        var data = new TheoryData<string, Plan, int, int, int>();
        foreach (var id in new[] { UpscaleModelId.Maki2x.Value, UpscaleModelId.Maki2xHq.Value })
        foreach (var plan in Enum.GetValues<Plan>())
        foreach (var (width, height) in new[] { (255, 257), (300, 513) })
        foreach (var bands in new[] { 3, 1 })
        {
            data.Add(id, plan, width, height, bands);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(BundledPages))]
    public void A_bundled_model_matches_the_reference_on_every_plan(string model, Plan plan, int width, int height, int bands)
    {
        var id = UpscaleModelId.Parse(model);
        using var upscaler = NewUpscaler(id, plan, fixture: null);
        var source = Page(width, height, bands);

        AssertMatchesReference(upscaler, id, plan, source, ModelPath(id, fixture: null));
    }

    [Fact]
    public void A_gpu_page_of_another_shape_is_prepared_for_that_shape()
    {
        var probe = new GpuProbe();
        using var upscaler = NewUpscaler(UpscaleModelId.Maki2x, Plan.Gpu, "identity-2x-crop12.onnx", probe);

        foreach (var (width, height) in new[] { (300, 513), (784, 1145), (300, 513) })
        {
            AssertMatchesReference(upscaler, UpscaleModelId.Maki2x, Plan.Gpu, Page(width, height, 3),
                ModelPath(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx"));
        }

        Assert.Equal([(176, 196), (220, 256), (176, 196)], probe.Shapes);
    }

    [Fact]
    public void A_gpu_page_runs_a_few_host_workers_and_two_tiles_on_the_device_at_once()
    {
        var probe = new GpuProbe();
        using var upscaler = NewUpscaler(UpscaleModelId.Maki2x, Plan.Gpu, "identity-2x-crop12.onnx", probe);
        var workers = 0;
        upscaler.WorkerStarted = _ => workers++;

        upscaler.Run(Page(784, 1145, 3), _catalog.Get(UpscaleModelId.Maki2x), threads: 16, luma: false, CancellationToken.None);

        Assert.Equal(4, workers);
        Assert.Equal(2, probe.MostInFlight);
    }

    [Theory]
    [InlineData("identity-2x-crop12.onnx", "maki-2x", 3)]
    [InlineData("identity-2x-crop12.onnx", "maki-2x", 1)]
    [InlineData(null, "maki-2x", 3)]
    [InlineData(null, "maki-2x", 1)]
    [InlineData(null, "maki-2x-hq", 3)]
    [InlineData(null, "maki-2x-hq", 1)]
    public void Tiles_snap_would_overwrite_are_filled_and_give_the_same_pixels(string? fixture, string model, int bands)
    {
        var id = UpscaleModelId.Parse(model);
        var info = _catalog.Get(id);
        var source = Panel(border: 255, bands);
        using var upscaler = NewUpscaler(id, Plan.Cpu, fixture);
        var skipped = 0;
        upscaler.TileSkipped = _ => Interlocked.Increment(ref skipped);

        upscaler.SkipSnappedTiles = false;
        var before = upscaler.Run(source, info, threads: 3, luma: bands == 1, CancellationToken.None);
        var skippedBefore = skipped;
        skipped = 0;
        upscaler.SkipSnappedTiles = true;
        var after = upscaler.Run(source, info, threads: 3, luma: bands == 1, CancellationToken.None);

        Assert.Equal(before.Pixels, after.Pixels);
        Assert.True(skipped > skippedBefore, $"{skipped} tiles skipped with the snap check, {skippedBefore} without.");
    }

    [Fact]
    public void Maki_2x_hq_still_infers_a_mid_grey_border_it_does_not_keep_flat()
    {
        var source = Panel(border: 200, bands: 3);
        var skippedBy = new Dictionary<UpscaleModelId, int>();
        foreach (var id in new[] { UpscaleModelId.Maki2x, UpscaleModelId.Maki2xHq })
        {
            using var upscaler = NewUpscaler(id, Plan.Cpu, "identity-2x-crop12.onnx");
            var skipped = 0;
            upscaler.TileSkipped = _ => Interlocked.Increment(ref skipped);
            var page = upscaler.Run(source, _catalog.Get(id), threads: 3, luma: false, CancellationToken.None);
            skippedBy[id] = skipped;
            Assert.Equal(Reference(_catalog.Get(id), Plan.Cpu, source, ModelPath(id, "identity-2x-crop12.onnx")), page.Pixels);
        }

        // Only the tiles inside the black panel are left for HQ; Maki 2x also fills the grey border.
        Assert.True(skippedBy[UpscaleModelId.Maki2xHq] < skippedBy[UpscaleModelId.Maki2x]);
        Assert.True(skippedBy[UpscaleModelId.Maki2xHq] > 0);
    }

    private OnnxPageUpscaler NewUpscaler(UpscaleModelId id, Plan plan, string? fixture, GpuProbe? probe = null)
    {
        var info = _catalog.Get(id);
        string? bundled = null;
        if (fixture is null)
        {
            bundled = Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder);
        }
        else
        {
            var models = Path.Combine(_configDir, "models", "upscale");
            Directory.CreateDirectory(models);
            File.Copy(Path.Combine(Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!, fixture),
                Path.Combine(models, info.FileName), overwrite: true);
        }

        var store = new UpscaleModelStore(new UpscaleTestKit.NoHttp(), new AppPaths(_configDir), _settings, _catalog,
            NullLogger<UpscaleModelStore>.Instance, bundled);
        var upscaler = new OnnxPageUpscaler(_catalog, store, _settings, NullLogger<OnnxPageUpscaler>.Instance);
        switch (plan)
        {
            case Plan.Square:
                upscaler.ChooseEngine = _ => EngineChoice.OnnxRuntime with { SquareContext = true };
                break;
            case Plan.Gpu:
                probe ??= new GpuProbe();
                upscaler.ChooseEngine = _ => GpuChoice;
                upscaler.LoadEngine = (model, choice, path) =>
                    new GpuLikeModel(OnnxTileModel.Load(path, model.InputName), choice.InFlight, probe);
                break;
        }

        return upscaler;
    }

    private string ModelPath(UpscaleModelId id, string? fixture) =>
        fixture is null
            ? Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder, _catalog.Get(id).FileName)
            : Path.Combine(Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!, fixture);

    private void AssertMatchesReference(OnnxPageUpscaler upscaler, UpscaleModelId id, Plan plan, Raster source, string path)
    {
        var info = _catalog.Get(id);
        var luma = source.Bands == 1;
        var page = upscaler.Run(source, info, threads: 3, luma, CancellationToken.None);
        var expected = Reference(info, plan, source, path);
        Assert.Equal((source.Width * 2, source.Height * 2, luma ? 1 : 3), (page.Width, page.Height, page.Bands));
        if (!expected.AsSpan().SequenceEqual(page.Pixels))
        {
            var first = expected.AsSpan().CommonPrefixLength(page.Pixels);
            Assert.Fail($"{plan} plan differs from the reference at byte {first} of a {source.Width}x{source.Height} page.");
        }
    }

    /// <summary>Plan, infer each tile alone, stitch, then snap: what every engine path must produce.</summary>
    private static byte[] Reference(UpscaleModelInfo info, Plan plan, Raster source, string modelPath)
    {
        using var options = OnnxMemoryOptions.Create(intraOpThreads: 1, fixedShapes: true);
        using var session = new InferenceSession(modelPath, options);
        var crop = session.ModelMetadata.CustomMetadataMap.TryGetValue(OnnxPageUpscaler.ContextCropKey, out var text)
            ? int.Parse(text, CultureInfo.InvariantCulture)
            : 0;
        var halfInput = session.InputMetadata[info.InputName].ElementDataType == TensorElementType.Float16;
        var output = session.OutputNames[0];
        var scale = info.OutputScale;
        var bands = source.Bands == 1 ? 1 : 3;
        var width = source.Width * scale;
        var page = new OnnxPageUpscaler.StitchedPage(new byte[width * source.Height * scale * bands], width, source.Height * scale, bands);
        var tiles = UpscaleTiling.Plan(source.Width, source.Height, multiple: 4,
            tile: plan == Plan.Gpu ? UpscaleTiling.GpuTileSize : UpscaleTiling.TileSize, square: plan == Plan.Square);
        using var runOptions = new RunOptions();
        foreach (var tile in tiles)
        {
            var w = tile.ContextWidth;
            var h = tile.ContextHeight;
            var input = new float[3 * w * h];
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var p = tile.SourceY(y, source.Height) * source.Stride + tile.SourceX(x, source.Width) * source.Bands;
                for (var c = 0; c < 3; c++)
                {
                    input[c * w * h + y * w + x] = source.Pixels[p + (source.Bands == 1 ? 0 : c)] / 255f;
                }
            }

            using var tensor = halfInput
                ? OrtValue.CreateTensorValueFromMemory(
                    MemoryMarshal.Cast<Half, Float16>(input.Select(v => (Half)v).ToArray()).ToArray(), [1, 3, h, w])
                : OrtValue.CreateTensorValueFromMemory(input, [1, 3, h, w]);
            using var results = session.Run(runOptions, [info.InputName], [tensor], [output]);
            var resultWidth = (w - 2 * crop) * info.ModelScale;
            var plane = resultWidth * (h - 2 * crop) * info.ModelScale;
            var values = results[0].GetTensorTypeAndShape().ElementDataType == TensorElementType.Float16
                ? MemoryMarshal.Cast<Float16, Half>(results[0].GetTensorDataAsSpan<Float16>()).ToArray().Select(v => (float)v).ToArray()
                : results[0].GetTensorDataAsSpan<float>().ToArray();

            var offset = (tile.Pad - crop) * scale;
            for (var y = 0; y < tile.Height * scale; y++)
            {
                var row = page.Row(tile.Y * scale + y);
                for (var x = 0; x < tile.Width * scale; x++)
                {
                    var s = (offset + y) * resultWidth + offset + x;
                    var (r, g, b) = (ToByte(values[s]), ToByte(values[plane + s]), ToByte(values[2 * plane + s]));
                    var o = (tile.X * scale + x) * bands;
                    if (bands == 1)
                    {
                        row[o] = (byte)UpscalePixels.Luma(r, g, b);
                    }
                    else
                    {
                        (row[o], row[o + 1], row[o + 2]) = (r, g, b);
                    }
                }
            }

            OnnxPageUpscaler.SnapFlat(source, info, tile, scale, page, bands);
        }

        return page.Pixels;
    }

    private static byte ToByte(float value) =>
        value > 0f ? value < 1f ? (byte)(value * 255f + 0.5f) : (byte)255 : (byte)0;

    /// <summary>A white page edge, flat runs, a black block and a dense patch, so plans meet flat, snapped and inferred tiles.</summary>
    private static Raster Page(int width, int height, int bands)
    {
        var page = NewRaster(width, height, bands);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            byte v = x < width / 5 ? (byte)255
                : y > height * 2 / 3 && x > width / 2 ? (byte)0
                : (byte)((x * 7 + y * 13 + (x * y) % 17) % 256);
            if (bands == 1)
            {
                page.Pixels[y * page.Stride + x] = v;
            }
            else
            {
                page[x, y] = new Rgba(v, (byte)((v + x) % 256), (byte)((v + 2 * y) % 256));
            }
        }

        return page;
    }

    /// <summary>
    /// A 600 x 500 page: a border of one grey wider than a tile, a black panel from x 176 and y 176 to 430,
    /// and a white line at x 350 inside it. The border tiles next to the panel and the panel tiles next to
    /// the line see the edge only in their context, so their interiors are what <c>SnapFlat</c> would set.
    /// </summary>
    private static Raster Panel(byte border, int bands)
    {
        var page = NewRaster(600, 500, bands);
        for (var y = 0; y < 500; y++)
        for (var x = 0; x < 600; x++)
        {
            var inPanel = x is >= 176 and < 430 && y is >= 176 and < 430;
            var v = !inPanel ? border : x == 350 ? (byte)255 : (byte)0;
            if (bands == 1)
            {
                page.Pixels[y * page.Stride + x] = v;
            }
            else
            {
                page[x, y] = new Rgba(v, v, v);
            }
        }

        return page;
    }

    /// <summary>A one-band raster comes only from decoding a grey file; the internal factory builds one directly.</summary>
    private static Raster NewRaster(int width, int height, int bands) =>
        bands == 3
            ? new Raster(width, height, bands: 3)
            : (Raster)typeof(Raster).GetMethod("Wrap", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [width, height, 1, new byte[width * height]])!;

    private sealed class GpuProbe
    {
        private int _inFlight;
        private int _most;

        public List<(int Width, int Height)> Shapes { get; } = [];

        public int MostInFlight => _most;

        public void Enter()
        {
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while (now > (seen = _most) && Interlocked.CompareExchange(ref _most, now, seen) != seen)
            {
            }
        }

        public void Leave() => Interlocked.Decrement(ref _inFlight);
    }

    /// <summary>ONNX Runtime underneath, the GPU engine's page and runner shape on top: one gate of InFlight slots.</summary>
    private sealed class GpuLikeModel(OnnxTileModel inner, int inFlight, GpuProbe probe) : TileModel
    {
        public override UpscaleEngineKind Kind => UpscaleEngineKind.OpenVinoGpu;
        public override int ContextCrop => inner.ContextCrop;
        public override bool HalfInput => inner.HalfInput;
        public override bool HalfOutput => inner.HalfOutput;

        public override TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers)
        {
            lock (probe)
            {
                probe.Shapes.Add((contextWidth, contextHeight));
            }

            return new GatedPage(inner.Prepare(contextWidth, contextHeight, modelScale, workers), inFlight, probe);
        }

        public override void Dispose() => inner.Dispose();
    }

    private sealed class GatedPage(TilePage inner, int inFlight, GpuProbe probe) : TilePage
    {
        private readonly SemaphoreSlim _gate = new(inFlight);

        public override int Concurrency => inFlight;

        public override TileRunner CreateRunner(TileBuffers buffers, CancellationToken stop) =>
            new GatedRunner(inner.CreateRunner(buffers, stop), _gate, probe);

        public override void Dispose()
        {
            inner.Dispose();
            _gate.Dispose();
        }
    }

    private sealed class GatedRunner(TileRunner inner, SemaphoreSlim gate, GpuProbe probe) : TileRunner
    {
        public override void Run(CancellationToken ct)
        {
            gate.Wait(ct);
            probe.Enter();
            try
            {
                Thread.Sleep(1);
                inner.Run(ct);
            }
            finally
            {
                probe.Leave();
                gate.Release();
            }
        }

        public override void Dispose() => inner.Dispose();
    }
}
