using Maki.Api.Configuration;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests.Upscaling;

/// <summary>
/// The identity fixture is a nearest-neighbour 2× with no learned weights, installed under the SPAN-S
/// file name: SPAN-S is the catalogue's plain 2× entry, and the upscaler takes the tensor type from
/// the model file rather than the catalogue, so the float32 and float16 fixtures both run there.
/// </summary>
public abstract class OnnxPageUpscalerTestBase : IDisposable
{
    protected readonly string _configDir = Path.Combine(Path.GetTempPath(), "maki-upscaler-" + Guid.NewGuid().ToString("N"));
    private protected readonly FakeAppSettings _settings = new FakeAppSettings().Set(SettingKeys.UpscalingThreads, "2");
    protected readonly UpscaleModelCatalog _catalog = new();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_configDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    protected OnnxPageUpscaler NewUpscaler(string fixture = "identity-2x.onnx", UpscaleModelId? installAs = null)
    {
        var models = Path.Combine(_configDir, "models", "upscale");
        Directory.CreateDirectory(models);
        var info = _catalog.Get(installAs ?? UpscaleModelId.SpanS);
        File.Copy(Path.Combine(Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!, fixture),
            Path.Combine(models, info.FileName), overwrite: true);
        var store = new UpscaleModelStore(new NoHttp(), new AppPaths(_configDir), _settings, _catalog,
            NullLogger<UpscaleModelStore>.Instance);
        return new OnnxPageUpscaler(_catalog, store, _settings, NullLogger<OnnxPageUpscaler>.Instance);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int W, int H, bool Grey), Raster> PatternCache = new();

    protected static Raster Pattern(int width, int height, bool grey = false) =>
        PatternCache.GetOrAdd((width, height, grey), static key =>
        {
            var (w, h, g) = key;
            var image = new Raster(w, h, bands: 3);
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var v = (byte)((x * 7 + y * 13 + (x * y) % 17) % 256);
                image[x, y] = g ? new Rgba(v, v, v) : new Rgba(v, (byte)(x % 256), (byte)((y * 3) % 256));
            }

            return image;
        }).Clone();

    private protected static void AssertNearest2x(Raster source, OnnxPageUpscaler.StitchedPage page)
    {
        Assert.Equal((source.Width * 2, source.Height * 2), (page.Width, page.Height));
        for (var y = 0; y < page.Height; y++)
        for (var x = 0; x < page.Width; x++)
        {
            var expected = source[x / 2, y / 2];
            var o = (y * page.Width + x) * 3;
            if (page.Pixels[o] != expected.R || page.Pixels[o + 1] != expected.G || page.Pixels[o + 2] != expected.B)
            {
                Assert.Fail($"Pixel ({x}, {y}) is ({page.Pixels[o]}, {page.Pixels[o + 1]}, {page.Pixels[o + 2]}), expected {expected}.");
            }
        }
    }

    protected static UpscaledImage WholePageJpegXl(OnnxPageUpscaler upscaler, UpscaleModelInfo info, byte[] png)
    {
        var source = ImageCodec.DecodeForUpscale(png).Raster!;
        var whole = upscaler.Run(source, info, threads: 2, luma: false, CancellationToken.None);
        UpscalePixels.TakeColourFrom(whole.Pixels, whole.Width, whole.Height, source.Pixels, source.Width, source.Height, 2);
        return ImageCodec.EncodeUpscaled(whole.Pixels, whole.Width, whole.Height, grey: false, jpegXl: true);
    }

    protected sealed class CountingGate
    {
        private int _held;
        public int Held => Volatile.Read(ref _held);
        public int Taken { get; private set; }

        public async Task<IDisposable> HoldAsync(int megapixels, CancellationToken ct)
        {
            var inner = await ImageWorkGate.HoldAsync(megapixels, ct);
            Interlocked.Increment(ref _held);
            Taken++;
            return new Releaser(this, inner);
        }

        private sealed class Releaser(CountingGate gate, IDisposable inner) : IDisposable
        {
            private int _released;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    inner.Dispose();
                    Interlocked.Decrement(ref gate._held);
                }
            }
        }
    }

    protected sealed class FreeGate : IDisposable
    {
        public void Dispose()
        {
        }
    }

    protected sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new NotSupportedException();
    }
}

public class OnnxPageUpscalerTests : OnnxPageUpscalerTestBase
{

    [Theory]
    [InlineData("identity-2x.onnx")]
    [InlineData("identity-2x-fp16.onnx")]
    public void A_tiled_run_equals_a_whole_page_nearest_2x_with_no_seams(string fixture)
    {
        using var upscaler = NewUpscaler(fixture);
        var source = Pattern(900, 1300);
        var tiles = 0;
        upscaler.TileCompleted = _ => tiles++;

        var page = upscaler.Run(source, _catalog.Get(UpscaleModelId.SpanS), threads: 2, luma: false, CancellationToken.None);

        Assert.Equal(10 * 14, tiles);
        AssertNearest2x(source, page);
    }

    [Fact]
    public void A_model_that_returns_only_the_interior_is_stitched_without_a_shift()
    {
        using var upscaler = NewUpscaler("identity-2x-crop12.onnx", UpscaleModelId.Maki2x);
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        // 10 columns of 90 or 91 px and 14 rows of 93 or 94 px: contexts of 115 and 118 round up to 116 and 120.
        var source = Pattern(901, 1307);

        var grey = Pattern(901, 1307, grey: true);

        var page = upscaler.Run(source, info, threads: 2, luma: false, CancellationToken.None);
        var luma = upscaler.Run(grey, info, threads: 2, luma: true, CancellationToken.None);

        AssertNearest2x(source, page);
        Assert.Equal((1, 1802, 2614), (luma.Bands, luma.Width, luma.Height));
        for (var y = 0; y < luma.Height; y++)
        for (var x = 0; x < luma.Width; x++)
        {
            if (luma.Pixels[y * luma.Width + x] != grey[x / 2, y / 2].R)
            {
                Assert.Fail($"Luma pixel ({x}, {y}) is {luma.Pixels[y * luma.Width + x]}, expected {grey[x / 2, y / 2].R}.");
            }
        }
    }

    [Fact]
    public async Task A_model_cropped_past_the_tile_pad_fails_to_load()
    {
        using var upscaler = NewUpscaler("identity-2x-crop16.onnx", UpscaleModelId.Maki2x);

        var result = await upscaler.UpscaleAsync(Pattern(200, 200).EncodePng(compression: 1), "maki-2x", CancellationToken.None);

        Assert.Equal((UpscaleOutcome.Failed, UpscaleReasons.ModelUnavailable), (result.Outcome, result.Reason));
        Assert.False(upscaler.IsLoaded(UpscaleModelId.Maki2x));
    }

    [Theory]
    [InlineData("maki-2x.onnx", UpscaleTiling.ContextPad)]
    [InlineData("maki-2x-pro-bw.onnx", UpscaleTiling.ContextPad)]
    [InlineData("maki-2x-pro-colour.onnx", UpscaleTiling.MaxContextPad)]
    public void A_bundled_maki_model_is_a_2x_model_cropped_for_the_tile_pad(string file, int pad)
    {
        var path = Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder, file);
        using var session = new Microsoft.ML.OnnxRuntime.InferenceSession(path);
        var input = Assert.Single(session.InputMetadata);
        var side = 2 * pad + 16;
        using var tensor = Microsoft.ML.OnnxRuntime.OrtValue.CreateTensorValueFromMemory(new float[3 * side * side], [1, 3, side, side]);

        using var outputs = session.Run(new Microsoft.ML.OnnxRuntime.RunOptions(), [input.Key], [tensor], session.OutputNames);

        Assert.Equal("input", input.Key);
        Assert.Equal(pad.ToString(System.Globalization.CultureInfo.InvariantCulture),
            session.ModelMetadata.CustomMetadataMap[OnnxPageUpscaler.ContextCropKey]);
        Assert.Equal([1L, 3, 32, 32], outputs[0].GetTensorTypeAndShape().Shape);
    }

    [Fact]
    public void Workers_are_capped_by_the_memory_budget()
    {
        var tile = UpscaleTiling.Plan(96, 96, multiple: 4).Single();

        var span = _catalog.Get(UpscaleModelId.SpanS);
        var maki = _catalog.Get(UpscaleModelId.Maki2x);

        Assert.Equal(2, OnnxPageUpscaler.MaxWorkers(tile, span));
        Assert.Equal(20, OnnxPageUpscaler.MaxWorkers(tile, maki));
        Assert.Equal(18, OnnxPageUpscaler.MaxWorkers(tile, maki, openVino: true));
        Assert.Equal(1, OnnxPageUpscaler.MaxWorkers(tile with { ContextWidth = 4000, ContextHeight = 4000 }, span));
    }

    [Fact]
    public void Heavy_onnx_models_share_excess_threads_within_narrow_and_max_caps_while_maki_stays_single_intra_op()
    {
        var maki = _catalog.Get(UpscaleModelId.Maki2x);
        var esrgan = _catalog.Get(UpscaleModelId.RealEsrganAv3);
        var span = _catalog.Get(UpscaleModelId.SpanS);

        var maki10 = OnnxPageUpscaler.TuneOnnxCpuChoice(EngineChoice.OnnxRuntime, maki, threads: 10);
        Assert.Equal(1, maki10.IntraOpThreads);

        var esrgan6 = OnnxPageUpscaler.TuneOnnxCpuChoice(EngineChoice.OnnxRuntime, esrgan, threads: 6);
        Assert.Equal(3, esrgan6.IntraOpThreads);

        var esrgan8 = OnnxPageUpscaler.TuneOnnxCpuChoice(EngineChoice.OnnxRuntime, esrgan, threads: 8);
        Assert.Equal(4, esrgan8.IntraOpThreads);

        var esrgan10 = OnnxPageUpscaler.TuneOnnxCpuChoice(EngineChoice.OnnxRuntime, esrgan, threads: 10);
        Assert.Equal(5, esrgan10.IntraOpThreads);

        var esrgan32 = OnnxPageUpscaler.TuneOnnxCpuChoice(EngineChoice.OnnxRuntime, esrgan, threads: 32);
        Assert.Equal(OnnxPageUpscaler.MaxHeavyIntraOpThreads, esrgan32.IntraOpThreads);

        var span12 = OnnxPageUpscaler.TuneOnnxCpuChoice(EngineChoice.OnnxRuntime, span, threads: 12);
        Assert.Equal(6, span12.IntraOpThreads);
    }

    [Fact]
    public void A_gpu_page_gets_four_host_workers_for_every_model_at_the_largest_context()
    {
        var tile = UpscaleTiling.Plan(1000, 1400, multiple: 1, tile: UpscaleTiling.GpuTileSize)[0];
        Assert.Equal((280, 280), (tile.ContextWidth, tile.ContextHeight));

        Assert.Equal(4, OnnxPageUpscaler.GpuHostWorkers(14, tile, _catalog.Get(UpscaleModelId.RealEsrganAv3), crop: 0));
        Assert.Equal(4, OnnxPageUpscaler.GpuHostWorkers(14, tile, _catalog.Get(UpscaleModelId.Maki2x), crop: 12));
        Assert.Equal(2, OnnxPageUpscaler.GpuHostWorkers(2, tile, _catalog.Get(UpscaleModelId.RealEsrganAv3), crop: 0));

        var colourPro = _catalog.Get(UpscaleModelId.Maki2xPro).ForPage(grey: false);
        var proTile = UpscaleTiling.Plan(1000, 1400, multiple: 4, tile: UpscaleTiling.GpuTileSize, pad: colourPro.ContextPad)[0];
        Assert.Equal((296, 296), (proTile.ContextWidth, proTile.ContextHeight));
        Assert.Equal(296, GpuTileMap.MaxContext);
        Assert.Equal(4, OnnxPageUpscaler.GpuHostWorkers(14, proTile, colourPro, crop: 20));
    }

    [Fact]
    public void More_threads_than_tiles_still_upscales_every_tile_once()
    {
        using var upscaler = NewUpscaler();
        var source = Pattern(150, 100);
        var tiles = new List<int>();
        upscaler.TileCompleted = tiles.Add;

        var page = upscaler.Run(source, _catalog.Get(UpscaleModelId.SpanS), threads: 16, luma: false, CancellationToken.None);

        Assert.Equal([0, 1, 2, 3], tiles.Order());
        AssertNearest2x(source, page);
    }

    [Fact]
    public void A_narrow_run_takes_half_the_workers_and_gives_the_same_pixels()
    {
        using var upscaler = NewUpscaler("identity-2x.onnx", UpscaleModelId.Maki2x);
        var source = Pattern(900, 1300);
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        var workers = 0;
        upscaler.WorkerStarted = _ => workers++;

        var full = upscaler.Run(source, info, threads: 6, luma: false, CancellationToken.None);
        var fullWorkers = workers;
        workers = 0;
        var narrow = upscaler.Run(source, info, threads: 6, luma: false, CancellationToken.None, new UpscaleRun { Narrow = true });

        Assert.Equal((6, 3), (fullWorkers, workers));
        Assert.Equal(full.Pixels, narrow.Pixels);
    }

    [Fact]
    public void A_narrow_run_starts_the_other_workers_once_widened()
    {
        using var upscaler = NewUpscaler("identity-2x.onnx", UpscaleModelId.Maki2x);
        using var widen = new CancellationTokenSource();
        var source = Pattern(900, 1300);
        var workers = 0;
        upscaler.WorkerStarted = _ => workers++;
        upscaler.TileCompleted = _ => widen.Cancel();

        var page = upscaler.Run(source, _catalog.Get(UpscaleModelId.Maki2x), threads: 6, luma: false, CancellationToken.None,
            new UpscaleRun { Narrow = true, Widen = widen.Token });

        Assert.Equal(6, workers);
        AssertNearest2x(source, page);
    }

    [Fact]
    public void Flat_tiles_are_filled_without_inference_and_match_the_model()
    {
        using var upscaler = NewUpscaler("identity-2x-fp16.onnx");
        var source = Pattern(900, 1300);
        for (var y = 0; y < 700; y++)
        for (var x = 0; x < 900; x++)
        {
            source[x, y] = new Rgba(37, 37, 37);
        }

        var skipped = new List<int>();
        upscaler.TileSkipped = skipped.Add;

        var page = upscaler.Run(source, _catalog.Get(UpscaleModelId.SpanS), threads: 2, luma: false, CancellationToken.None);

        // Ten columns, rows of 93 px with 12 px of context: row 6 reads y 546 to 663, row 7 639 to 756.
        Assert.Equal(Enumerable.Range(0, 7 * 10), skipped.Order());
        AssertNearest2x(source, page);
    }

    [Theory]
    [InlineData(255, true)]
    [InlineData(0, true)]
    [InlineData(128, false)]
    public void Real_esrgan_skips_only_black_and_white_flat_tiles(byte level, bool skips)
    {
        using var upscaler = NewUpscaler("identity-4x.onnx", UpscaleModelId.RealEsrganAv3);
        var source = new Raster(200, 200, new Rgba(level, level, level), bands: 3);
        var skipped = 0;
        upscaler.TileSkipped = _ => skipped++;

        var page = upscaler.Run(source, _catalog.Get(UpscaleModelId.RealEsrganAv3), threads: 2, luma: true, CancellationToken.None);

        Assert.Equal(skips ? 3 * 3 : 0, skipped);
        Assert.All(page.Pixels, v => Assert.Equal(level, v));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(230, false)]
    public void Maki_2x_skips_only_black_and_white_flat_tiles(byte level, bool skips)
    {
        using var upscaler = NewUpscaler("identity-2x.onnx", UpscaleModelId.Maki2x);
        var source = new Raster(200, 200, new Rgba(level, level, level), bands: 3);
        var skipped = 0;
        upscaler.TileSkipped = _ => skipped++;

        var page = upscaler.Run(source, _catalog.Get(UpscaleModelId.Maki2x), threads: 2, luma: true, CancellationToken.None);

        Assert.Equal(skips ? 3 * 3 : 0, skipped);
        Assert.All(page.Pixels, v => Assert.Equal(level, v));
    }

    [Fact]
    public void Flat_areas_inside_an_inferred_tile_are_snapped_to_their_exact_value()
    {
        var source = new Raster(40, 40, new Rgba(0, 0, 0), bands: 3);
        for (var y = 0; y < 40; y++)
        {
            source[20, y] = new Rgba(255, 255, 255);
        }

        var tile = UpscaleTiling.Plan(40, 40, multiple: 4).Single();
        var output = new byte[80 * 80 * 3];
        Array.Fill(output, (byte)1);

        OnnxPageUpscaler.SnapFlat(source, _catalog.Get(UpscaleModelId.Maki2x), tile, 2,
            new OnnxPageUpscaler.StitchedPage(output, 80, output.Length / 240, 3), 3);

        for (var x = 0; x < 80; x++)
        {
            var o = (30 * 80 + x) * 3;
            var nearLine = x / 2 is >= 19 and <= 21;
            Assert.Equal(nearLine ? (byte)1 : (byte)0, output[o]);
        }
    }

    [Fact]
    public void Maki_2x_leaves_a_mid_grey_flat_area_to_the_model()
    {
        var source = new Raster(40, 40, new Rgba(200, 200, 200), bands: 3);
        var tile = UpscaleTiling.Plan(40, 40, multiple: 4).Single();
        var output = new byte[80 * 80 * 3];
        Array.Fill(output, (byte)203);

        OnnxPageUpscaler.SnapFlat(source, _catalog.Get(UpscaleModelId.Maki2x), tile, 2,
            new OnnxPageUpscaler.StitchedPage(output, 80, output.Length / 240, 3), 3);

        Assert.All(output, v => Assert.Equal(203, v));
    }

    [Fact]
    public void A_4x_model_is_halved_per_tile_like_halving_the_whole_page()
    {
        using var upscaler = NewUpscaler("identity-4x.onnx", UpscaleModelId.RealEsrganAv3);
        var source = Pattern(900, 1300);
        var whole = new byte[source.Width * 4 * source.Height * 4 * 3];
        for (var y = 0; y < source.Height * 4; y++)
        for (var x = 0; x < source.Width * 4; x++)
        {
            var p = source[x / 4, y / 4];
            var o = (y * source.Width * 4 + x) * 3;
            (whole[o], whole[o + 1], whole[o + 2]) = (p.R, p.G, p.B);
        }

        var expected = new byte[Lanczos3.HalfLength(source.Width * 4) * Lanczos3.HalfLength(source.Height * 4) * 3];
        var (width, height) = Lanczos3.DownscaleHalfRgb(whole, source.Width * 4, source.Height * 4, expected);
        using var wholeImage = NetVips.Image.NewFromMemory(whole, source.Width * 4, source.Height * 4, 3, NetVips.Enums.BandFormat.Uchar);
        using var vipsHalved = wholeImage.Resize(0.5, kernel: NetVips.Enums.Kernel.Lanczos3);
        var vipsExpected = vipsHalved.WriteToMemory<byte>();

        var page = upscaler.Run(source, _catalog.Get(UpscaleModelId.RealEsrganAv3), threads: 2, luma: false, CancellationToken.None);

        Assert.Equal((width, height), (page.Width, page.Height));
        var edge = 0;
        var vipsInteriorMax = 0;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        for (var c = 0; c < 3; c++)
        {
            var o = (y * width + x) * 3 + c;
            var diff = Math.Abs(page.Pixels[o] - expected[o]);
            var nearBorder = x < 4 || y < 4 || x >= width - 4 || y >= height - 4;
            if (nearBorder)
            {
                edge = Math.Max(edge, diff);
            }
            else
            {
                if (diff != 0)
                {
                    Assert.Fail($"Pixel ({x}, {y}) channel {c} is {page.Pixels[o]}, whole-page halving gives {expected[o]}.");
                }

                vipsInteriorMax = Math.Max(vipsInteriorMax, Math.Abs(page.Pixels[o] - vipsExpected[o]));
            }
        }

        // A tile's context is reflected at the page edge where whole-page halving extends the edge pixel instead.
        Assert.True(edge <= 16, $"Border pixels differ by up to {edge}.");
        Assert.True(vipsInteriorMax <= 1, $"Interior pixels differ from libvips by up to {vipsInteriorMax}.");
    }

    [Theory]
    [InlineData("identity-2x-fp16.onnx", "span-s")]
    [InlineData("identity-4x.onnx", "realesrgan-av3")]
    public void A_luma_run_on_an_exact_grey_page_equals_the_colour_pass_and_band_average(string fixture, string model)
    {
        var id = UpscaleModelId.Parse(model);
        using var upscaler = NewUpscaler(fixture, id);
        var info = _catalog.Get(id);
        var source = Pattern(500, 700, grey: true);

        var rgb = upscaler.Run(source, info, threads: 2, luma: false, CancellationToken.None);
        var luma = upscaler.Run(source, info, threads: 2, luma: true, CancellationToken.None);
        UpscalePixels.TakeColourFrom(rgb.Pixels, rgb.Width, rgb.Height, source.Pixels, source.Width, source.Height, 2);

        Assert.Equal((1, rgb.Width, rgb.Height), (luma.Bands, luma.Width, luma.Height));
        Assert.Equal(UpscalePixels.ToSingleBand(rgb.Pixels), luma.Pixels);
    }

    [Fact]
    public async Task A_colour_page_comes_back_three_band_at_twice_the_size_as_jpeg_xl_unless_turned_off()
    {
        using var upscaler = NewUpscaler();
        var png = Pattern(400, 500).EncodePng(compression: 1);

        var result = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None);
        _settings.Set(SettingKeys.UpscalingJpegXl, "false");
        var webp = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None);

        Assert.Equal(UpscaleOutcome.Ready, result.Outcome);
        Assert.Equal((JpegXl.IsAvailable ? "jxl" : "webp", 800, 1000), (result.Extension, result.Width, result.Height));
        Assert.Equal(("webp", 800, 1000), (webp.Extension, webp.Width, webp.Height));
        using var decoded = NetVips.Image.NewFromBuffer(webp.Bytes!);
        Assert.Equal((3, 800, 1000), (decoded.Bands, decoded.Width, decoded.Height));
        if (JpegXl.IsAvailable)
        {
            Assert.Equal((800, 1000, 3), JpegXl.Decode(result.Bytes!, 1_000_000) is var (_, w, h, b) ? (w, h, b) : default);
        }
    }

    [Fact]
    public async Task A_colour_page_nobody_can_show_as_jpeg_xl_is_encoded_as_webp_asked_before_the_tiles_and_at_the_encode()
    {
        using var upscaler = NewUpscaler();
        var png = Pattern(400, 500).EncodePng(compression: 1);
        var asked = 0;

        var pending = await upscaler.StartAsync(png, UpscaleModelId.SpanS,
            new UpscaleRun { JpegXl = () => ++asked < 0 }, CancellationToken.None);
        Assert.Equal(JpegXl.IsAvailable ? 1 : 0, asked);
        var result = await pending.FinishAsync(CancellationToken.None);

        if (JpegXl.IsAvailable)
        {
            Assert.Equal(2, asked);
        }

        Assert.Equal((UpscaleOutcome.Ready, "webp"), (result.Outcome, result.Extension));
        Assert.Equal(ImageFormat.Webp, ImageCodec.DetectFormat(result.Bytes!));
    }

    [JpegXlFact]
    public async Task A_streamed_page_whose_readers_said_no_only_after_its_tiles_started_is_stored_as_the_jpeg_xl_it_streamed()
    {
        using var upscaler = NewUpscaler();
        var png = Pattern(400, 500).EncodePng(compression: 1);
        var asked = 0;
        var direct = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None);

        var pending = await upscaler.StartAsync(png, UpscaleModelId.SpanS,
            new UpscaleRun { JpegXl = () => ++asked == 1 }, CancellationToken.None);
        var result = await pending.FinishAsync(CancellationToken.None);

        // Converting it in the finish would store a second lossy generation under a direct encode's cache name.
        Assert.Equal(1, asked);
        Assert.Equal((UpscaleOutcome.Ready, "jxl"), (result.Outcome, result.Extension));
        Assert.Equal(direct.Bytes, result.Bytes);
    }
}

public class OnnxPageUpscalerStreamTests : OnnxPageUpscalerTestBase
{
    [JpegXlFact]
    public async Task Flat_rows_below_the_art_do_not_run_ahead_of_the_encoder()
    {
        using var upscaler = NewUpscaler();
        // Art in the top 100 rows, white below: 24000 output rows, twelve strips, all but the first flat.
        var source = new Raster(100, 12000, new Rgba(255, 255, 255), bands: 3);
        var art = Pattern(100, 100);
        for (var y = 0; y < 100; y++)
        for (var x = 0; x < 100; x++)
        {
            source[x, y] = art[x, y];
        }

        var png = source.EncodePng(compression: 1);
        StreamedJpegXlPage? page = null;
        upscaler.StreamStarted = started => page = started;
        // The bound lifts by design while the encoder waits for the gate, and the real gate is shared with
        // every test running in parallel, so this page gets one nobody else holds.
        upscaler.HoldGate = (_, _) => Task.FromResult<IDisposable>(new FreeGate());

        var result = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal((UpscaleOutcome.Ready, "jxl"), (result.Outcome, result.Extension));
        Assert.Equal(WholePageJpegXl(upscaler, _catalog.Get(UpscaleModelId.SpanS), png).Bytes, result.Bytes);
        // The strip being encoded, the one above it until it is freed, and Ahead below it.
        Assert.InRange(page!.MostChunksHeld, 1, StreamedJpegXlPage.Ahead + 2);
    }

    [JpegXlFact]
    public async Task A_streamed_encode_that_fails_after_the_tiles_is_made_again_whole_and_releases_the_gate()
    {
        using var upscaler = NewUpscaler();
        var gate = new CountingGate();
        upscaler.HoldGate = gate.HoldAsync;
        var png = Pattern(300, 2500).EncodePng(compression: 1);
        var expected = WholePageJpegXl(upscaler, _catalog.Get(UpscaleModelId.SpanS), png);
        using var started = new ManualResetEventSlim();
        upscaler.StreamStarted = page => page.StripReady = strip =>
        {
            // The last strip waits for every tile, so this fails the encode inside the finish.
            if (strip == 2)
            {
                started.Wait(TimeSpan.FromSeconds(30));
                throw new JpegXlException("libjxl ran out of memory");
            }
        };

        var pending = await upscaler.StartAsync(png, UpscaleModelId.SpanS, CancellationToken.None);
        upscaler.StreamStarted = null;
        started.Set();
        var result = await pending.FinishAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
        var next = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal((UpscaleOutcome.Ready, "jxl"), (result.Outcome, result.Extension));
        Assert.Equal(expected.Bytes, result.Bytes);
        Assert.Equal(expected.Bytes, next.Bytes);
        Assert.True(gate.Taken > 0);
        Assert.Equal(0, gate.Held);
    }

    [JpegXlFact]
    public async Task A_streamed_encode_that_fails_during_the_tiles_stops_them_and_is_made_again_whole()
    {
        using var upscaler = NewUpscaler();
        var gate = new CountingGate();
        upscaler.HoldGate = gate.HoldAsync;
        var png = Pattern(300, 2500).EncodePng(compression: 1);
        var expected = WholePageJpegXl(upscaler, _catalog.Get(UpscaleModelId.SpanS), png);
        upscaler.StreamStarted = page => page.StripReady = _ => throw new JpegXlException("libjxl failed");

        var result = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal((UpscaleOutcome.Ready, "jxl"), (result.Outcome, result.Extension));
        Assert.Equal(expected.Bytes, result.Bytes);
        Assert.Equal(0, gate.Held);
    }

    [JpegXlFact]
    public async Task A_streamed_page_with_a_4x_model_halved_per_tile_has_the_bytes_of_the_whole_page_encode()
    {
        using var upscaler = NewUpscaler("identity-4x.onnx", UpscaleModelId.RealEsrganAv3);
        var gate = new CountingGate();
        upscaler.HoldGate = gate.HoldAsync;
        var png = Pattern(300, 2500).EncodePng(compression: 1);
        var expected = WholePageJpegXl(upscaler, _catalog.Get(UpscaleModelId.RealEsrganAv3), png);

        var result = await upscaler.UpscaleAsync(png, "realesrgan-av3", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(120));

        Assert.Equal((UpscaleOutcome.Ready, "jxl", 600, 5000), (result.Outcome, result.Extension, result.Width, result.Height));
        Assert.Equal(expected.Bytes, result.Bytes);
        Assert.Equal(0, gate.Held);
    }

    [JpegXlTheory]
    [InlineData(400, 500)]
    [InlineData(300, 2500)]
    [InlineData(1100, 1200)]
    [InlineData(37, 3001)]
    public async Task A_colour_page_streamed_into_jpeg_xl_has_the_bytes_of_the_whole_page_encode(int width, int height)
    {
        using var upscaler = NewUpscaler();
        var png = Pattern(width, height).EncodePng(compression: 1);
        var source = ImageCodec.DecodeForUpscale(png).Raster!;
        var whole = upscaler.Run(source, _catalog.Get(UpscaleModelId.SpanS), threads: 2, luma: false, CancellationToken.None);
        UpscalePixels.TakeColourFrom(whole.Pixels, whole.Width, whole.Height, source.Pixels, source.Width, source.Height, 2);
        var expected = ImageCodec.EncodeUpscaled(whole.Pixels, whole.Width, whole.Height, grey: false, jpegXl: true);

        var streamed = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None);

        Assert.Equal(("jxl", "jxl"), (expected.Extension, streamed.Extension));
        Assert.Equal(expected.Bytes, streamed.Bytes);
    }
}

public sealed class OnnxPageUpscalerVipsStreamTests : OnnxPageUpscalerTestBase
{
    [Fact]
    public async Task A_tall_colour_page_streamed_into_jpeg_has_the_bytes_of_the_whole_page_encode()
    {
        _settings.Set(SettingKeys.UpscalingJpegXl, "false");
        using var upscaler = NewUpscaler();
        var png = Pattern(16, 8200).EncodePng(compression: 1);
        var source = ImageCodec.DecodeForUpscale(png).Raster!;
        var whole = upscaler.Run(source, _catalog.Get(UpscaleModelId.SpanS), threads: 2, luma: false, CancellationToken.None);
        UpscalePixels.TakeColourFrom(whole.Pixels, whole.Width, whole.Height, source.Pixels, source.Width, source.Height, 2);
        var expected = ImageCodec.EncodeUpscaled(whole.Pixels, whole.Width, whole.Height, grey: false, jpegXl: false);

        StreamedVipsPage? streamedPage = null;
        var strips = 0;
        var tiles = 0;
        upscaler.TileCompleted = _ => tiles++;
        upscaler.VipsStreamStarted = p =>
        {
            streamedPage = p;
            p.StripReady = _ => Interlocked.Increment(ref strips);
        };
        var streamed = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None);

        Assert.NotNull(streamedPage);
        Assert.True(streamedPage.Encoded.IsCompletedSuccessfully);
        Assert.True(strips > 0);
        Assert.Equal(UpscaleTiling.Plan(16, 8200, multiple: 4).Count, tiles);
        Assert.Equal(("jpg", "jpg"), (expected.Extension, streamed.Extension));
        Assert.Equal(expected.Bytes, streamed.Bytes);
    }

    [Theory]
    [InlineData(100, 300, true)]
    [InlineData(100, 300, false)]
    [InlineData(16, 8200, true)]
    [InlineData(16, 8200, false)]
    public async Task A_grey_page_streamed_into_vips_matches_the_whole_page_encode(int width, int height, bool exactGrey)
    {
        using var upscaler = NewUpscaler();
        var raster = Pattern(width, height, grey: true);
        if (!exactGrey)
        {
            // Tiny channel spread keeps it greyscale (not colour) while forcing the non-luma 3-band + fold path.
            for (var y = 0; y < height; y += 5)
            {
                var p = raster[0, y];
                raster[0, y] = new Rgba(p.R, (byte)Math.Min(255, p.G + 1), p.B);
            }
        }

        var png = raster.EncodePng(1);
        var source = ImageCodec.DecodeForUpscale(png, preserveGrey: true).Raster!;
        var luma = source.Bands == 1 || UpscalePixels.IsExactGrey(source.Pixels);
        Assert.Equal(exactGrey, luma);
        var whole = upscaler.Run(source, _catalog.Get(UpscaleModelId.SpanS), threads: 2, luma: luma, CancellationToken.None);
        UpscaledImage expected;
        if (luma)
        {
            expected = ImageCodec.EncodeUpscaledGrey(whole.Pixels, whole.Width, whole.Height);
        }
        else
        {
            UpscalePixels.TakeColourFrom(whole.Pixels, whole.Width, whole.Height, source.Pixels, source.Width, source.Height, 2);
            expected = ImageCodec.EncodeUpscaled(whole.Pixels, whole.Width, whole.Height, grey: true, jpegXl: false);
        }

        StreamedVipsPage? streamedPage = null;
        var tiles = 0;
        upscaler.TileCompleted = _ => tiles++;
        upscaler.VipsStreamStarted = p => streamedPage = p;
        var streamed = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None);

        Assert.NotNull(streamedPage);
        Assert.True(streamedPage.Encoded.IsCompletedSuccessfully);
        Assert.Equal(UpscaleTiling.Plan(width, height, multiple: 4).Count, tiles);
        Assert.Equal((expected.Extension, expected.Width, expected.Height), (streamed.Extension, streamed.Width, streamed.Height));
        Assert.Equal(expected.Bytes, streamed.Bytes);
    }

    [Fact]
    public async Task Streamed_vips_flat_rows_below_the_art_do_not_run_ahead_of_the_encoder()
    {
        _settings.Set(SettingKeys.UpscalingJpegXl, "false");
        using var upscaler = NewUpscaler();
        var source = new Raster(60, 8200, new Rgba(255, 255, 255), bands: 3);
        var art = Pattern(60, 100);
        for (var y = 0; y < 100; y++)
        for (var x = 0; x < 60; x++)
        {
            source[x, y] = art[x, y];
        }

        var png = source.EncodePng(1);
        StreamedVipsPage? page = null;
        var tiles = 0;
        upscaler.TileCompleted = _ => tiles++;
        upscaler.VipsStreamStarted = started => page = started;
        upscaler.HoldGate = (_, _) => Task.FromResult<IDisposable>(new FreeGate());

        var result = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal((UpscaleOutcome.Ready, "jpg"), (result.Outcome, result.Extension));
        Assert.True(page!.Encoded.IsCompletedSuccessfully);
        Assert.Equal(UpscaleTiling.Plan(60, 8200, multiple: 4).Count, tiles);
        Assert.InRange(page.MostChunksHeld, 1, StreamedVipsPage.Ahead + 2);
    }

    [Fact]
    public async Task A_streamed_vips_encode_that_fails_during_the_tiles_stops_them_and_is_made_again_whole()
    {
        _settings.Set(SettingKeys.UpscalingJpegXl, "false");
        using var upscaler = NewUpscaler();
        var gate = new CountingGate();
        upscaler.HoldGate = gate.HoldAsync;
        var png = Pattern(80, 1600).EncodePng(1);
        var source = ImageCodec.DecodeForUpscale(png).Raster!;
        var whole = upscaler.Run(source, _catalog.Get(UpscaleModelId.SpanS), threads: 2, luma: false, CancellationToken.None);
        UpscalePixels.TakeColourFrom(whole.Pixels, whole.Width, whole.Height, source.Pixels, source.Width, source.Height, 2);
        var expected = ImageCodec.EncodeUpscaled(whole.Pixels, whole.Width, whole.Height, grey: false, jpegXl: false);

        upscaler.VipsStreamStarted = page => page.StripReady = _ => throw new NetVips.VipsException("libvips failed");

        var result = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal((UpscaleOutcome.Ready, "webp"), (result.Outcome, result.Extension));
        Assert.Equal(expected.Bytes, result.Bytes);
        Assert.Equal(0, gate.Held);
    }

    [Fact]
    public async Task A_streamed_vips_encode_that_fails_after_the_tiles_is_made_again_whole_and_releases_the_gate()
    {
        _settings.Set(SettingKeys.UpscalingJpegXl, "false");
        using var upscaler = NewUpscaler();
        var gate = new CountingGate();
        upscaler.HoldGate = gate.HoldAsync;
        var png = Pattern(80, 1600).EncodePng(1);
        var source = ImageCodec.DecodeForUpscale(png).Raster!;
        var whole = upscaler.Run(source, _catalog.Get(UpscaleModelId.SpanS), threads: 2, luma: false, CancellationToken.None);
        UpscalePixels.TakeColourFrom(whole.Pixels, whole.Width, whole.Height, source.Pixels, source.Width, source.Height, 2);
        var expected = ImageCodec.EncodeUpscaled(whole.Pixels, whole.Width, whole.Height, grey: false, jpegXl: false);
        using var started = new ManualResetEventSlim();
        upscaler.VipsStreamStarted = page => page.StripReady = strip =>
        {
            if (strip == 3)
            {
                started.Wait(TimeSpan.FromSeconds(30));
                throw new NetVips.VipsException("libvips failed late");
            }
        };

        var pending = await upscaler.StartAsync(png, UpscaleModelId.SpanS, CancellationToken.None);
        upscaler.VipsStreamStarted = null;
        started.Set();
        var result = await pending.FinishAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal((UpscaleOutcome.Ready, "webp"), (result.Outcome, result.Extension));
        Assert.Equal(expected.Bytes, result.Bytes);
        Assert.True(gate.Taken > 0);
        Assert.Equal(0, gate.Held);
    }

    [Fact]
    public async Task A_4x_model_streams_through_vips_and_matches_the_whole_page_encode()
    {
        _settings.Set(SettingKeys.UpscalingJpegXl, "false");
        using var upscaler = NewUpscaler("identity-4x.onnx", UpscaleModelId.RealEsrganAv3);
        var gate = new CountingGate();
        upscaler.HoldGate = gate.HoldAsync;
        StreamedVipsPage? streamedPage = null;
        var strips = 0;
        upscaler.VipsStreamStarted = p =>
        {
            streamedPage = p;
            p.StripReady = _ => Interlocked.Increment(ref strips);
        };
        var png = Pattern(80, 1600).EncodePng(1);
        var source = ImageCodec.DecodeForUpscale(png).Raster!;
        var whole = upscaler.Run(source, _catalog.Get(UpscaleModelId.RealEsrganAv3), threads: 2, luma: false, CancellationToken.None);
        UpscalePixels.TakeColourFrom(whole.Pixels, whole.Width, whole.Height, source.Pixels, source.Width, source.Height, 2);
        var expected = ImageCodec.EncodeUpscaled(whole.Pixels, whole.Width, whole.Height, grey: false, jpegXl: false);

        var result = await upscaler.UpscaleAsync(png, "realesrgan-av3", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(120));

        Assert.NotNull(streamedPage);
        Assert.True(streamedPage.Encoded.IsCompletedSuccessfully);
        Assert.True(strips > 0);
        Assert.Equal((UpscaleOutcome.Ready, "webp", 160, 3200), (result.Outcome, result.Extension, result.Width, result.Height));
        Assert.Equal(expected.Bytes, result.Bytes);
        Assert.Equal(0, gate.Held);
    }

    [Fact]
    public async Task A_tall_4x_page_streams_into_jpeg_with_bounded_chunks_and_matches_the_whole_page_encode()
    {
        _settings.Set(SettingKeys.UpscalingJpegXl, "false");
        using var upscaler = NewUpscaler("identity-4x.onnx", UpscaleModelId.RealEsrganAv3);
        var png = Pattern(16, 8200).EncodePng(1);
        var source = ImageCodec.DecodeForUpscale(png).Raster!;
        var whole = upscaler.Run(source, _catalog.Get(UpscaleModelId.RealEsrganAv3), threads: 2, luma: false, CancellationToken.None);
        UpscalePixels.TakeColourFrom(whole.Pixels, whole.Width, whole.Height, source.Pixels, source.Width, source.Height, 2);
        var expected = ImageCodec.EncodeUpscaled(whole.Pixels, whole.Width, whole.Height, grey: false, jpegXl: false);

        StreamedVipsPage? streamedPage = null;
        upscaler.VipsStreamStarted = p => streamedPage = p;
        upscaler.HoldGate = (_, _) => Task.FromResult<IDisposable>(new FreeGate());

        var result = await upscaler.UpscaleAsync(png, "realesrgan-av3", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(120));

        Assert.NotNull(streamedPage);
        Assert.True(streamedPage.Encoded.IsCompletedSuccessfully);
        Assert.InRange(streamedPage.MostChunksHeld, 1, StreamedVipsPage.Ahead + 2);
        Assert.Equal((UpscaleOutcome.Ready, "jpg", 32, 16400), (result.Outcome, result.Extension, result.Width, result.Height));
        Assert.Equal(expected.Bytes, result.Bytes);
    }

    [Fact]
    public async Task A_streamed_vips_page_cancelled_during_its_tiles_releases_the_encoder_and_the_gate_for_the_next_page()
    {
        _settings.Set(SettingKeys.UpscalingJpegXl, "false");
        using var upscaler = NewUpscaler();
        var gate = new CountingGate();
        upscaler.HoldGate = gate.HoldAsync;
        var png = Pattern(80, 1600).EncodePng(1);
        using var cts = new CancellationTokenSource();
        upscaler.VipsStreamStarted = page => page.StripReady = strip =>
        {
            if (strip == 1)
            {
                cts.Cancel();
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upscaler.UpscaleAsync(png, "span-s", cts.Token));
        upscaler.VipsStreamStarted = null;
        var taken = gate.Taken;
        var held = gate.Held;
        var next = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(taken > 0);
        Assert.Equal(0, held);
        Assert.Equal((UpscaleOutcome.Ready, "webp"), (next.Outcome, next.Extension));
        Assert.Equal(0, gate.Held);
    }
}

public sealed class OnnxPageUpscalerJxlStreamTests : OnnxPageUpscalerTestBase
{
    [JpegXlTheory]
    [InlineData(true, 8, 500)]
    [InlineData(true, 2, 500)]
    [InlineData(false, 8, 500)]
    [InlineData(false, 8, 2500)]
    public async Task Gpu_and_deferred_cpu_jxl_pages_encode_on_up_to_six_threads_and_streamed_tall_cpu_pages_on_one(
        bool gpu, int threads, int height)
    {
        _settings.Set(SettingKeys.UpscalingThreads, threads.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var upscaler = NewUpscaler();
        upscaler.ChooseEngine = _ => gpu ? EngineChoice.Gpu("GPU.0", "Test GPU") : EngineChoice.OnnxRuntime;
        upscaler.LoadEngine = (info, _, path) => OnnxTileModel.Load(path, info.InputName);
        StreamedJpegXlPage? streamed = null;
        upscaler.StreamStarted = page => streamed = page;
        var started = new List<UpscaleStarted>();
        var png = Pattern(400, height).EncodePng(compression: 1);

        var pending = await upscaler.StartAsync(png, UpscaleModelId.SpanS, new UpscaleRun { Started = started.Add }, CancellationToken.None);
        var result = await pending.FinishAsync(CancellationToken.None);

        var deferredCpu = !gpu && height * 2 <= StreamedJpegXlPage.StripRows * 2;
        var expected = gpu || deferredCpu ? Math.Min(Math.Min(threads, Environment.ProcessorCount), OnnxPageUpscaler.MaxGpuEncodeThreads) : 1;
        Assert.Equal((UpscaleOutcome.Ready, "jxl"), (result.Outcome, result.Extension));
        Assert.Equal(expected, streamed!.EncodeThreads);
        Assert.Equal([new UpscaleStarted(gpu ? "OpenVinoGpu" : "OnnxCpu", gpu, 400 * height)], started);
    }

    [JpegXlFact]
    public async Task Compact_cpu_jxl_pages_defer_libjxl_until_tiles_finish_and_match_whole_page_bytes()
    {
        _settings.Set(SettingKeys.UpscalingThreads, "6");
        using var upscaler = NewUpscaler();
        var png = Pattern(400, 500).EncodePng(compression: 1);
        var expected = WholePageJpegXl(upscaler, _catalog.Get(UpscaleModelId.SpanS), png);
        var tilesDone = 0;
        var stripReadyBeforeAllTiles = false;
        var expectedTiles = UpscaleTiling.Plan(400, 500, multiple: 4).Count;
        upscaler.TileCompleted = _ => Interlocked.Increment(ref tilesDone);
        upscaler.StreamStarted = page => page.StripReady = _ =>
        {
            if (Volatile.Read(ref tilesDone) < expectedTiles)
            {
                stripReadyBeforeAllTiles = true;
            }
        };

        var result = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal((UpscaleOutcome.Ready, "jxl"), (result.Outcome, result.Extension));
        Assert.False(stripReadyBeforeAllTiles);
        Assert.Equal(expected.Bytes, result.Bytes);
    }

    [Fact]
    public async Task Heavy_onnx_session_with_shared_env_arena_and_intra_op_matches_single_threaded_output()
    {
        using var single = NewUpscaler("identity-4x.onnx", UpscaleModelId.RealEsrganAv3);
        using var multi = NewUpscaler("identity-4x.onnx", UpscaleModelId.RealEsrganAv3);
        var info = _catalog.Get(UpscaleModelId.RealEsrganAv3);
        var source = Pattern(320, 420);

        var baseline = single.Run(source, info, threads: 2, luma: false, CancellationToken.None);
        var tuned = multi.Run(source, info, threads: 8, luma: false, CancellationToken.None);

        var model = Assert.IsType<OnnxTileModel>(multi.LoadedModelOf(UpscaleModelId.RealEsrganAv3, UpscaleEngineKind.OnnxCpu));
        Assert.Equal(4, model.IntraOpThreads);
        Assert.Equal(baseline.Pixels, tuned.Pixels);
    }

    [Fact]
    public void Heavy_onnx_small_tile_and_narrow_runs_respect_total_thread_budget()
    {
        using var upscaler = NewUpscaler("identity-4x.onnx", UpscaleModelId.RealEsrganAv3);
        var info = _catalog.Get(UpscaleModelId.RealEsrganAv3);
        // Thin page produces small context tiles whose raw MaxWorkers exceeds threads=8.
        var thin = Pattern(32, 1600);
        var fullWorkers = 0;
        upscaler.WorkerStarted = _ => Interlocked.Increment(ref fullWorkers);

        upscaler.Run(thin, info, threads: 8, luma: false, CancellationToken.None);
        var model = Assert.IsType<OnnxTileModel>(upscaler.LoadedModelOf(UpscaleModelId.RealEsrganAv3, UpscaleEngineKind.OnnxCpu));
        Assert.Equal(4, model.IntraOpThreads);
        Assert.True(fullWorkers + (model.IntraOpThreads - 1) <= 8,
            $"Full thin run used {fullWorkers} workers + {model.IntraOpThreads - 1} intra-op pool threads (> 8).");

        var narrowWorkers = 0;
        upscaler.WorkerStarted = _ => Interlocked.Increment(ref narrowWorkers);
        upscaler.Run(thin, info, threads: 8, luma: false, CancellationToken.None, new UpscaleRun { Narrow = true });
        Assert.True(narrowWorkers + (model.IntraOpThreads - 1) <= UpscaleRun.NarrowWorkers(8),
            $"Narrow thin run used {narrowWorkers} workers + {model.IntraOpThreads - 1} intra-op pool threads (> 4).");
    }

    [Fact]
    public async Task Prepare_async_loads_tuned_heavy_onnx_session_without_reloading_on_timed_run()
    {
        _settings.Set(SettingKeys.UpscalingThreads, "10");
        var effectiveThreads = Math.Clamp(10, 1, Math.Max(Environment.ProcessorCount, 1));
        var expectedIntraOp = OnnxPageUpscaler.TuneOnnxCpuChoice(
            EngineChoice.OnnxRuntime, _catalog.Get(UpscaleModelId.RealEsrganAv3), effectiveThreads).IntraOpThreads;
        using var upscaler = NewUpscaler("identity-4x.onnx", UpscaleModelId.RealEsrganAv3);

        var prepared = await upscaler.PrepareAsync(UpscaleModelId.RealEsrganAv3, 320, 420, CancellationToken.None);
        var loadedBefore = Assert.IsType<OnnxTileModel>(upscaler.LoadedModelOf(UpscaleModelId.RealEsrganAv3, UpscaleEngineKind.OnnxCpu));
        Assert.Equal(expectedIntraOp, prepared.IntraOpThreads);
        Assert.Equal(expectedIntraOp, loadedBefore.IntraOpThreads);

        var result = await upscaler.UpscaleAsync(Pattern(320, 420).EncodePng(compression: 1), UpscaleModelId.RealEsrganAv3, CancellationToken.None);
        var loadedAfter = upscaler.LoadedModelOf(UpscaleModelId.RealEsrganAv3, UpscaleEngineKind.OnnxCpu);
        Assert.Equal(UpscaleOutcome.Ready, result.Outcome);
        Assert.Same(loadedBefore, loadedAfter);
    }

    [Fact]
    public void Heavy_webp_threshold_keeps_normal_manga_pages_unserialized_and_gates_large_webp_pages()
    {
        Assert.False(StreamedVipsPage.IsHeavyWebp(2000, 2800, 1));
        Assert.False(StreamedVipsPage.IsHeavyWebp(2000, 2800, 3));
        Assert.True(StreamedVipsPage.IsHeavyWebp(2160, 7000, 3));
        Assert.True(StreamedVipsPage.IsHeavyWebp(1440, 16000, 1));
        Assert.False(StreamedVipsPage.IsHeavyWebp(1440, 17000, 3));
    }

    [JpegXlFact]
    public async Task Tall_jxl_finish_and_overlapping_heavy_webp_page_never_deadlock()
    {
        _settings.Set(SettingKeys.UpscalingThreads, "2");
        using var upscaler = NewUpscaler();
        var holdPage1Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var page1WaitingOnGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var page1TilesDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateCalls = 0;

        upscaler.HoldGate = async (weight, ct) =>
        {
            // Call 1 = tall JXL strip 0 (acquires _encoderSlot); Call 2 = strip 1 (pauses AFTER tiles finish so it holds _encoderSlot and needs _heavyEncodeGate).
            if (Interlocked.Increment(ref gateCalls) == 2)
            {
                await page1TilesDone.Task.WaitAsync(ct);
                page1WaitingOnGate.TrySetResult();
                await holdPage1Gate.Task.WaitAsync(ct);
            }

            return await ImageWorkGate.HoldAsync(weight, ct);
        };

        // Page 1: tall colour JXL (400x2500 -> 800x5000, 3 DC strips, holds _encoderSlot across strips and needs _heavyEncodeGate).
        var tallJxlPng = Pattern(400, 2500).EncodePng(compression: 1);
        var pending1 = await upscaler.StartAsync(tallJxlPng, UpscaleModelId.SpanS, UpscaleRun.Default, CancellationToken.None);
        page1TilesDone.TrySetResult();
        var finish1 = pending1.FinishAsync(CancellationToken.None);
        await page1WaitingOnGate.Task.WaitAsync(TimeSpan.FromSeconds(15));

        // Page 2: heavy grey WebP (1200x3200 -> 2400x6400 = 15.36 MP) starts while Page 1 holds _encoderSlot.
        var heavyGrey = Pattern(1200, 3200, grey: true).EncodePng(compression: 1);
        var strip0Ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        upscaler.VipsStreamStarted = page =>
        {
            Assert.True(page.RequiresHeavyGate);
            page.StripReady = chunk =>
            {
                if (chunk == 0)
                {
                    strip0Ready.TrySetResult();
                }
            };
        };

        var start2Task = upscaler.StartAsync(heavyGrey, UpscaleModelId.SpanS, UpscaleRun.Default, CancellationToken.None);
        await strip0Ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var pending2 = await start2Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Release Page 1's HoldGate: Page 1 holds _encoderSlot and waits on _heavyEncodeGate, which Page 2's TransferHeavyGate must have released.
        holdPage1Gate.TrySetResult();
        var finish2 = pending2.FinishAsync(CancellationToken.None);

        var r1 = await finish1.WaitAsync(TimeSpan.FromSeconds(30));
        var r2 = await finish2.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal((UpscaleOutcome.Ready, "jxl"), (r1.Outcome, r1.Extension));
        Assert.Equal((UpscaleOutcome.Ready, "webp"), (r2.Outcome, r2.Extension));
    }

    [JpegXlFact]
    public async Task Encoder_waiting_on_heavy_gate_does_not_hold_image_work_gate()
    {
        _settings.Set(SettingKeys.UpscalingThreads, "2");
        using var upscaler = NewUpscaler();
        var heldGateCount = 0;
        var page1ReachedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePage1Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var page2TileStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePage2Tile = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var calls = 0;
        upscaler.HoldGate = async (weight, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                page1ReachedGate.TrySetResult();
                await releasePage1Gate.Task.WaitAsync(ct);
            }

            Interlocked.Increment(ref heldGateCount);
            return new GateTracker(await ImageWorkGate.HoldAsync(weight, ct), () => Interlocked.Decrement(ref heldGateCount));
        };

        // Page 1: compact colour JXL (deferred) whose encoder blocks on HoldGate and releases _heavyEncodeGate.
        var page1Png = Pattern(400, 500).EncodePng(compression: 1);
        var pending1 = await upscaler.StartAsync(page1Png, UpscaleModelId.SpanS, UpscaleRun.Default, CancellationToken.None);
        var finish1 = pending1.FinishAsync(CancellationToken.None);
        await page1ReachedGate.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Page 2 acquires _heavyEncodeGate during CPU tiles and pauses mid-tile.
        upscaler.TileCompleted = _ =>
        {
            page2TileStarted.TrySetResult();
            releasePage2Tile.Task.GetAwaiter().GetResult();
        };
        var page2Task = Task.Run(() => upscaler.Run(Pattern(240, 240), _catalog.Get(UpscaleModelId.SpanS), 2, false, CancellationToken.None));
        await page2TileStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Release Page 1's HoldGate: Page 1 gets ImageWorkGate, finds _heavyEncodeGate held by Page 2, and must drop ImageWorkGate while waiting.
        releasePage1Gate.TrySetResult();
        await Task.Delay(150);
        var heldWhileBlocked = Volatile.Read(ref heldGateCount);

        releasePage2Tile.TrySetResult();
        await page2Task.WaitAsync(TimeSpan.FromSeconds(10));
        var r1 = await finish1.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal((UpscaleOutcome.Ready, "jxl"), (r1.Outcome, r1.Extension));
        Assert.Equal(0, heldWhileBlocked);
    }

    [Fact]
    public void Heavy_encode_tracker_fires_idle_callbacks_when_last_lease_exits()
    {
        var tracker = new HeavyEncodeTracker();
        Assert.False(tracker.IsActive);

        var immediate = 0;
        using (tracker.RegisterIdle(() => immediate++))
        {
            Assert.Equal(1, immediate);
        }

        var fired = 0;
        var a = tracker.Enter();
        var b = tracker.Enter();
        Assert.True(tracker.IsActive);
        using var reg = tracker.RegisterIdle(() => fired++);
        a.Dispose();
        a.Dispose();
        Assert.True(tracker.IsActive);
        Assert.Equal(0, fired);

        b.Dispose();
        Assert.False(tracker.IsActive);
        Assert.Equal(1, fired);
    }

    [Theory]
    [InlineData(6, 4)]
    [InlineData(8, 5)]
    [InlineData(10, 7)]
    [InlineData(16, 10)]
    public void Maki_overlap_limit_scales_monotonically_within_bounds(int threads, int expected)
    {
        Assert.Equal(expected, OnnxPageUpscaler.MakiOverlapLimit(threads));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    public void Snap_flat_fast_path_matches_3x3_flat_neighbourhood_rule(int bands, bool spanS)
    {
        const int w = 18, h = 16, scale = 2;
        var src = new byte[w * h * bands];
        var rng = new Random(bands * 97 + (spanS ? 1 : 0));
        rng.NextBytes(src);
        // Carve 3x3+ flat blocks: black (0), white (255), and mid-grey (128, only snapped by SPAN-S).
        void FillBlock(int bx, int by, int bw, int bh, byte v)
        {
            for (var y = by; y < by + bh; y++)
            for (var x = bx; x < bx + bw; x++)
            {
                var o = (y * w + x) * bands;
                for (var c = 0; c < bands; c++) src[o + c] = v;
            }
        }

        FillBlock(0, 0, 4, 4, 0);
        FillBlock(5, 5, 5, 5, 255);
        FillBlock(12, 10, 6, 6, 128);

        Raster source;
        if (bands == 3)
        {
            source = new Raster(w, h, bands: 3);
            src.CopyTo(source.Pixels, 0);
        }
        else
        {
            using var img = NetVips.Image.NewFromMemory(src, w, h, 1, NetVips.Enums.BandFormat.Uchar);
            var (decoded, _) = ImageCodec.DecodeForUpscale(img.PngsaveBuffer(compression: 0), preserveGrey: true);
            source = decoded!;
            Assert.Equal(1, source.Bands);
        }
        var info = _catalog.Get(spanS ? UpscaleModelId.SpanS : UpscaleModelId.Maki2x);
        var tile = new UpscaleTile(0, 0, w, h, 0, w, h);
        var outPixels = Enumerable.Repeat((byte)77, w * scale * h * scale * bands).ToArray();
        var target = new OnnxPageUpscaler.StitchedPage(outPixels, w * scale, h * scale, bands);

        OnnxPageUpscaler.SnapFlat(source, info, tile, scale, target, bands);

        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var c0 = src[(y * w + x) * bands];
            var allEqual = (spanS || c0 is 0 or 255) && (bands == 1 || (src[(y * w + x) * bands + 1] == c0 && src[(y * w + x) * bands + 2] == c0));
            if (allEqual)
            {
                for (var ny = Math.Max(0, y - 1); ny <= Math.Min(h - 1, y + 1) && allEqual; ny++)
                for (var nx = Math.Max(0, x - 1); nx <= Math.Min(w - 1, x + 1) && allEqual; nx++)
                {
                    var no = (ny * w + nx) * bands;
                    for (var c = 0; c < bands; c++)
                    {
                        if (src[no + c] != c0) allEqual = false;
                    }
                }
            }

            var expected = allEqual ? c0 : (byte)77;
            for (var dy = 0; dy < scale; dy++)
            for (var dx = 0; dx < scale; dx++)
            {
                var oo = ((y * scale + dy) * w * scale + (x * scale + dx)) * bands;
                for (var c = 0; c < bands; c++)
                {
                    Assert.Equal(expected, outPixels[oo + c]);
                }
            }
        }
    }

    [Fact]
    public void Snap_flat_rejects_out_of_bounds_tile()
    {
        var source = new Raster(16, 16, bands: 3);
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        var target = new OnnxPageUpscaler.StitchedPage(new byte[32 * 32 * 3], 32, 32, 3);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            OnnxPageUpscaler.SnapFlat(source, info, new UpscaleTile(-1, 0, 8, 8, 0, 8, 8), 2, target, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            OnnxPageUpscaler.SnapFlat(source, info, new UpscaleTile(0, 10, 8, 8, 0, 8, 8), 2, target, 3));
    }

    [Fact]
    public async Task Maki_narrow_page_widened_during_heavy_encode_reaches_full_workers_when_encode_exits()
    {
        using var upscaler = NewUpscaler("identity-2x-crop12.onnx", UpscaleModelId.Maki2x);
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        var source = Pattern(1000, 1400);

        var startedWorkers = 0;
        var reachedNarrow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reachedOverlap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reachedFull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseTiles = new ManualResetEventSlim(false);

        upscaler.LoadEngine = (m, c, path) => new PausingTileModel(OnnxTileModel.Load(path, m.InputName, c.IntraOpThreads), releaseTiles);
        upscaler.WorkerStarted = _ =>
        {
            var count = Interlocked.Increment(ref startedWorkers);
            if (count == 5) reachedNarrow.TrySetResult();
            if (count == 7) reachedOverlap.TrySetResult();
            if (count == 10) reachedFull.TrySetResult();
        };

        using var heavyLease = upscaler.HeavyTracker.Enter();
        using var widenCts = new CancellationTokenSource();
        var run = new UpscaleRun { Narrow = true, Widen = widenCts.Token };

        var task = Task.Run(() => upscaler.Run(source, info, threads: 10, luma: false, CancellationToken.None, run));

        // 1. Starts narrow at 5 workers (below MakiOverlapLimit(10) = 7).
        await reachedNarrow.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50);
        Assert.Equal(5, Volatile.Read(ref startedWorkers));

        // 2. Reader widens during active heavy encode: rises to MakiOverlapLimit(10) = 7 and registers idle callback.
        widenCts.Cancel();
        await reachedOverlap.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50);
        Assert.Equal(7, Volatile.Read(ref startedWorkers));

        // 3. Heavy encode exits: remaining 3 workers spawn to reach full 10 workers.
        heavyLease.Dispose();
        await reachedFull.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(10, Volatile.Read(ref startedWorkers));

        releaseTiles.Set();
        await task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private sealed class PausingTileModel(TileModel inner, ManualResetEventSlim release) : TileModel
    {
        public override UpscaleEngineKind Kind => inner.Kind;
        public override int ContextCrop => inner.ContextCrop;
        public override bool HalfInput => inner.HalfInput;
        public override bool HalfOutput => inner.HalfOutput;
        public override TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers) =>
            new PausingPage(inner.Prepare(contextWidth, contextHeight, modelScale, workers), release);
        public override void Dispose() => inner.Dispose();

        private sealed class PausingPage(TilePage inner, ManualResetEventSlim release) : TilePage
        {
            public override int Concurrency => inner.Concurrency;
            public override TileBuffers CreateBuffers(TileModel model, int contextWidth, int contextHeight, int modelScale, int outputScale) =>
                inner.CreateBuffers(model, contextWidth, contextHeight, modelScale, outputScale);
            public override TileRunner CreateRunner(TileBuffers buffers, CancellationToken stop) =>
                new PausingRunner(inner.CreateRunner(buffers, stop), release);
            public override void Dispose() => inner.Dispose();
        }

        private sealed class PausingRunner(TileRunner inner, ManualResetEventSlim release) : TileRunner
        {
            public override void Run(CancellationToken ct)
            {
                release.Wait(ct);
                inner.Run(ct);
            }
            public override void Dispose() => inner.Dispose();
        }
    }

    private sealed class GateTracker(IDisposable inner, Action onDispose) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                onDispose();
                inner.Dispose();
            }
        }
    }

    [Fact]
    public async Task A_page_decoded_ahead_is_not_decoded_again()
    {
        using var upscaler = NewUpscaler();
        var png = Pattern(64, 48).EncodePng(compression: 1);
        var decoded = await upscaler.DecodeAsync(png, CancellationToken.None);

        var result = await (await upscaler.StartAsync([], UpscaleModelId.SpanS, new UpscaleRun { Decoded = decoded }, CancellationToken.None))
            .FinishAsync(CancellationToken.None);

        Assert.Equal((UpscaleOutcome.Ready, 128, 96), (result.Outcome, result.Width, result.Height));
        Assert.Equal(UpscaleReasons.Unreadable,
            (await upscaler.UpscaleAsync([1, 2, 3], "span-s", CancellationToken.None)).Reason);
    }

    [Fact]
    public async Task A_prefetched_native_raster_is_disposed_when_start_exits_early()
    {
        using var upscaler = NewUpscaler();
        var png = Pattern(64, 48).EncodePng(1);

        var cancelled = await upscaler.DecodeAsync(png, CancellationToken.None);
        Assert.NotNull(cancelled?.NativeSource);
        Assert.Equal((64, 48), (cancelled.Width, cancelled.Height));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            upscaler.StartAsync([], UpscaleModelId.SpanS, new UpscaleRun { Decoded = cancelled }, cts.Token));
        Assert.Throws<ObjectDisposedException>(() => _ = cancelled.NativeSource!.Pointer);

        var unavailable = await upscaler.DecodeAsync(png, CancellationToken.None);
        Assert.NotNull(unavailable?.NativeSource);
        var failed = await upscaler.StartAsync([], UpscaleModelId.RealEsrganAv3, new UpscaleRun { Decoded = unavailable }, CancellationToken.None);
        Assert.Equal(UpscaleReasons.ModelUnavailable, failed.Result?.Reason);
        Assert.Throws<ObjectDisposedException>(() => _ = unavailable.NativeSource!.Pointer);
    }

    [JpegXlFact]
    public async Task A_page_cancelled_during_its_tiles_releases_the_encoder_and_the_gate_for_the_next_page()
    {
        using var upscaler = NewUpscaler();
        var gate = new CountingGate();
        upscaler.HoldGate = gate.HoldAsync;
        var png = Pattern(300, 2500).EncodePng(compression: 1);
        using var cts = new CancellationTokenSource();
        // At the second strip, so the encoder holds the slot and has had the gate.
        upscaler.StreamStarted = page => page.StripReady = strip =>
        {
            if (strip == 1)
            {
                cts.Cancel();
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upscaler.UpscaleAsync(png, "span-s", cts.Token));
        upscaler.StreamStarted = null;
        var taken = gate.Taken;
        var held = gate.Held;
        var next = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(taken > 0);
        Assert.Equal(0, held);
        Assert.Equal((UpscaleOutcome.Ready, "jxl"), (next.Outcome, next.Extension));
        Assert.Equal(0, gate.Held);
    }

    [JpegXlFact]
    public async Task A_shutdown_cancels_a_streamed_finish_waiting_for_the_gate_and_the_one_queued_behind_it_for_the_encoder()
    {
        using var upscaler = NewUpscaler();
        // Every gate permit is taken elsewhere: the first page's encoder waits on it holding the encoder slot.
        upscaler.HoldGate = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("never granted");
        };
        var first = await upscaler.StartAsync(Pattern(300, 2500).EncodePng(compression: 1), UpscaleModelId.SpanS, CancellationToken.None);
        var second = await upscaler.StartAsync(Pattern(310, 2400).EncodePng(compression: 1), UpscaleModelId.SpanS, CancellationToken.None);
        using var shutdown = new CancellationTokenSource();

        var finishes = new[] { first.FinishAsync(shutdown.Token), second.FinishAsync(shutdown.Token) };
        await Task.WhenAny(finishes.Append(Task.Delay(300)));
        Assert.DoesNotContain(finishes, finish => finish.IsCompleted);
        shutdown.Cancel();

        foreach (var finish in finishes)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => finish.WaitAsync(TimeSpan.FromSeconds(30)));
        }

        upscaler.HoldGate = ImageWorkGate.HoldAsync;
        var next = await upscaler.UpscaleAsync(Pattern(300, 2500).EncodePng(compression: 1), "span-s", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal((UpscaleOutcome.Ready, "jxl"), (next.Outcome, next.Extension));
    }

    [Fact]
    public async Task Two_stages_give_the_same_bytes_as_one_call_and_the_session_is_free_in_between()
    {
        using var upscaler = NewUpscaler();
        var png = Pattern(400, 500).EncodePng(compression: 1);

        var whole = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None);
        var pending = await ((IPageUpscaler)upscaler).StartAsync(png, "span-s", UpscaleRun.Default, CancellationToken.None);
        upscaler.ReleaseModel(UpscaleModelId.SpanS);
        Assert.False(upscaler.IsLoaded(UpscaleModelId.SpanS));
        var staged = await pending.FinishAsync(CancellationToken.None);

        Assert.Equal(UpscaleOutcome.Ready, staged.Outcome);
        Assert.Equal(whole.Bytes, staged.Bytes);
    }

    [Fact]
    public async Task A_grey_page_is_encoded_from_a_single_channel()
    {
        using var upscaler = NewUpscaler();
        var source = Pattern(300, 420, grey: true);

        var grey = await upscaler.UpscaleAsync(source.EncodePng(compression: 1), "span-s", CancellationToken.None);
        var tall = await upscaler.UpscaleAsync(Pattern(30, 8200, grey: true).EncodePng(compression: 1), "span-s", CancellationToken.None);

        Assert.Equal((UpscaleOutcome.Ready, "webp"), (grey.Outcome, grey.Extension));
        Assert.Equal(ImageFormat.Webp, ImageCodec.DetectFormat(grey.Bytes!));
        // WebP has no greyscale mode: a one-band input decodes as three identical bands.
        using (var decoded = NetVips.Image.NewFromBuffer(grey.Bytes!))
        {
            Assert.Equal(3, decoded.Bands);
            Assert.True(UpscalePixels.IsGreyscale(decoded.WriteToMemory<byte>()));
        }

        Assert.Equal("jpg", tall.Extension);
        using var jpeg = NetVips.Image.NewFromBuffer(tall.Bytes!);
        Assert.Equal(1, jpeg.Bands);
    }

    [Fact]
    public async Task An_output_taller_than_webp_allows_is_a_jpeg_or_jpeg_xl_which_has_no_edge_limit()
    {
        using var upscaler = NewUpscaler();
        var png = Pattern(40, 8200).EncodePng(compression: 1);

        var result = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None);
        _settings.Set(SettingKeys.UpscalingJpegXl, "false");
        var jpeg = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None);

        Assert.Equal(UpscaleOutcome.Ready, result.Outcome);
        Assert.Equal((JpegXl.IsAvailable ? "jxl" : "jpg", 80, 16400), (result.Extension, result.Width, result.Height));
        Assert.Equal(("jpg", 80, 16400), (jpeg.Extension, jpeg.Width, jpeg.Height));
        Assert.Equal(ImageFormat.Jpeg, ImageCodec.DetectFormat(jpeg.Bytes!));
    }

    [Fact]
    public async Task A_corrupt_page_is_skipped()
    {
        using var upscaler = NewUpscaler();
        var jpeg = Pattern(200, 200).EncodeJpeg(90);

        var garbage = await upscaler.UpscaleAsync("not an image"u8.ToArray(), "span-s", CancellationToken.None);
        var truncated = await upscaler.UpscaleAsync(jpeg[..(jpeg.Length / 2)], "span-s", CancellationToken.None);

        Assert.Equal((UpscaleOutcome.Skipped, UpscaleReasons.Unreadable), (garbage.Outcome, garbage.Reason));
        Assert.Equal((UpscaleOutcome.Skipped, UpscaleReasons.Unreadable), (truncated.Outcome, truncated.Reason));
        Assert.Null(garbage.Bytes);
    }

    [Fact]
    public async Task A_page_over_the_server_pixel_limit_is_skipped_as_too_large()
    {
        using var upscaler = NewUpscaler();
        var tiles = 0;
        upscaler.TileCompleted = _ => tiles++;
        using var big = NetVips.Image.Black(4000, 4001).Cast(NetVips.Enums.BandFormat.Uchar);

        var result = await upscaler.UpscaleAsync(big.PngsaveBuffer(compression: 1), "span-s", CancellationToken.None);

        Assert.Equal((UpscaleOutcome.Skipped, UpscaleReasons.TooLarge), (result.Outcome, result.Reason));
        Assert.Equal(0, tiles);
    }

    [Fact]
    public async Task Cancelling_stops_between_tiles_with_an_operation_cancelled_exception()
    {
        using var upscaler = NewUpscaler();
        using var cts = new CancellationTokenSource();
        var tiles = 0;
        upscaler.TileCompleted = _ =>
        {
            tiles++;
            cts.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            upscaler.UpscaleAsync(Pattern(900, 1300).EncodePng(compression: 1), "span-s", cts.Token));

        // Each of the two workers finishes at most the tile it was on.
        Assert.InRange(tiles, 1, 2);
    }

    [Fact]
    public async Task Unknown_and_missing_models_fail_without_throwing()
    {
        using var upscaler = NewUpscaler();
        var png = Pattern(20, 20).EncodePng(compression: 1);

        var unknown = await upscaler.UpscaleAsync(png, "nope", CancellationToken.None);
        var missing = await upscaler.UpscaleAsync(png, "realesrgan-av3", CancellationToken.None);

        Assert.Equal((UpscaleOutcome.Failed, UpscaleReasons.UnknownModel), (unknown.Outcome, unknown.Reason));
        Assert.Equal((UpscaleOutcome.Failed, UpscaleReasons.ModelUnavailable), (missing.Outcome, missing.Reason));
    }

    [Fact]
    public async Task A_model_whose_output_is_not_the_adapter_scale_fails_the_page()
    {
        using var upscaler = NewUpscaler(installAs: UpscaleModelId.RealEsrganAv3);

        var result = await upscaler.UpscaleAsync(Pattern(50, 60).EncodePng(compression: 1), "realesrgan-av3", CancellationToken.None);

        Assert.Equal((UpscaleOutcome.Failed, UpscaleReasons.InferenceFailed), (result.Outcome, result.Reason));
    }

    [Fact]
    public async Task Sessions_unload_when_idle_and_when_their_model_is_released()
    {
        using var upscaler = NewUpscaler();
        var png = Pattern(20, 20).EncodePng(compression: 1);

        await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None);
        Assert.True(upscaler.IsLoaded(UpscaleModelId.SpanS));
        Assert.Equal(0, upscaler.ReleaseIfIdle(TimeSpan.FromMinutes(10)));
        Assert.Equal(1, upscaler.ReleaseIfIdle(TimeSpan.Zero));
        Assert.False(upscaler.IsLoaded(UpscaleModelId.SpanS));

        var again = await upscaler.UpscaleAsync(png, "span-s", CancellationToken.None);
        Assert.Equal(UpscaleOutcome.Ready, again.Outcome);
        upscaler.ReleaseModel(UpscaleModelId.SpanS);
        Assert.False(upscaler.IsLoaded(UpscaleModelId.SpanS));
        File.Delete(Path.Combine(_configDir, "models", "upscale", "span-s-2x.onnx"));
    }

    [Fact]
    public async Task An_unloading_model_does_not_hold_the_upscaler_while_it_disposes()
    {
        // A GPU model's dispose stops its worker child, which can take seconds. The lock every acquire
        // and diagnostics read takes must not be held through it.
        using var upscaler = NewUpscaler();
        using var disposing = new ManualResetEventSlim(false);
        using var finishDispose = new ManualResetEventSlim(false);
        upscaler.LoadEngine = (info, c, path) =>
            new SlowDisposeTileModel(OnnxTileModel.Load(path, info.InputName, c.IntraOpThreads), disposing, finishDispose);
        await upscaler.UpscaleAsync(Pattern(20, 20).EncodePng(compression: 1), "span-s", CancellationToken.None);

        var unload = Task.Run(() => upscaler.ReleaseIfIdle(TimeSpan.Zero));
        Assert.True(await Task.Run(() => disposing.Wait(TimeSpan.FromSeconds(10))));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var read = Task.Run(() => (upscaler.IsLoaded(UpscaleModelId.SpanS), upscaler.Diagnostics()));
        var first = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(2)));
        var waited = watch.ElapsedMilliseconds;
        finishDispose.Set();

        Assert.True(first == read, $"waited {waited} ms behind the dispose");
        Assert.False((await read).Item1);
        Assert.Equal(1, await unload);
    }

    private sealed class SlowDisposeTileModel(TileModel inner, ManualResetEventSlim disposing, ManualResetEventSlim finish) : TileModel
    {
        public override UpscaleEngineKind Kind => inner.Kind;
        public override int ContextCrop => inner.ContextCrop;
        public override bool HalfInput => inner.HalfInput;
        public override bool HalfOutput => inner.HalfOutput;
        public override TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers) =>
            inner.Prepare(contextWidth, contextHeight, modelScale, workers);
        public override void Dispose()
        {
            disposing.Set();
            finish.Wait(TimeSpan.FromSeconds(10));
            inner.Dispose();
        }
    }

    [Fact]
    public async Task Narrow_background_upscale_acquires_and_disposes_background_memory_lease()
    {
        using var upscaler = NewUpscaler();
        var png = Pattern(40, 40).EncodePng(compression: 1);
        var acquiredMegabytes = 0;
        var activeLeases = 0;
        var disposed = 0;
        var sawActiveDuringTile = false;

        upscaler.AcquireBackgroundMemory = (mb, _) =>
        {
            acquiredMegabytes = mb;
            Interlocked.Increment(ref activeLeases);
            return Task.FromResult<IDisposable>(new Lease(() =>
            {
                Interlocked.Decrement(ref activeLeases);
                Interlocked.Increment(ref disposed);
            }));
        };
        upscaler.TileCompleted = _ =>
        {
            if (Volatile.Read(ref activeLeases) == 1)
            {
                sawActiveDuringTile = true;
            }
        };

        var pending = await upscaler.StartAsync(
            png,
            UpscaleModelId.SpanS,
            new UpscaleRun { Narrow = true },
            CancellationToken.None);

        Assert.Equal(OnnxPageUpscaler.BackgroundMemoryMegabytes, acquiredMegabytes);
        Assert.True(sawActiveDuringTile);
        Assert.Equal(0, Volatile.Read(ref activeLeases));
        Assert.Equal(1, Volatile.Read(ref disposed));

        var result = await pending.FinishAsync(CancellationToken.None);
        Assert.Equal(UpscaleOutcome.Ready, result.Outcome);
    }

    [Fact]
    public async Task Foreground_upscale_does_not_acquire_background_memory_lease()
    {
        using var upscaler = NewUpscaler();
        var png = Pattern(40, 40).EncodePng(compression: 1);
        var acquired = 0;

        upscaler.AcquireBackgroundMemory = (_, _) =>
        {
            Interlocked.Increment(ref acquired);
            return Task.FromResult<IDisposable>(new Lease(static () => { }));
        };

        var result = await upscaler.UpscaleAsync(png, UpscaleModelId.SpanS, UpscaleRun.Default, CancellationToken.None);

        Assert.Equal(UpscaleOutcome.Ready, result.Outcome);
        Assert.Equal(0, Volatile.Read(ref acquired));
    }

    [Fact]
    public async Task Maki_2x_pro_routes_grey_and_colour_pages_to_their_bundled_models_and_keeps_native_colour()
    {
        var bundledDir = Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder);
        var store = new UpscaleModelStore(new UpscaleTestKit.NoHttp(), new AppPaths(_configDir), _settings, _catalog,
            NullLogger<UpscaleModelStore>.Instance, bundledDir);
        Assert.True(store.IsBundled(UpscaleModelId.Maki2xPro));
        Assert.True(store.IsReady(UpscaleModelId.Maki2xPro));

        using var upscaler = new OnnxPageUpscaler(_catalog, store, _settings, NullLogger<OnnxPageUpscaler>.Instance);
        var greyPng = Pattern(64, 48, grey: true).EncodePng(compression: 1);
        var colourPng = Pattern(64, 48, grey: false).EncodePng(compression: 1);

        var greyResult = await upscaler.UpscaleAsync(greyPng, UpscaleModelId.Maki2xPro, UpscaleRun.Default, CancellationToken.None);
        Assert.Equal((UpscaleOutcome.Ready, "webp"), (greyResult.Outcome, greyResult.Extension));
        Assert.NotNull(upscaler.LoadedModelOf("maki-2x-pro", UpscaleEngineKind.OnnxCpu));
        Assert.Null(upscaler.LoadedModelOf("maki-2x-pro:colour", UpscaleEngineKind.OnnxCpu));
        Assert.True(upscaler.IsLoaded(UpscaleModelId.Maki2xPro));

        var colourResult = await upscaler.UpscaleAsync(colourPng, UpscaleModelId.Maki2xPro, new UpscaleRun { JpegXl = () => false }, CancellationToken.None);
        Assert.Equal((UpscaleOutcome.Ready, "webp"), (colourResult.Outcome, colourResult.Extension));
        Assert.NotNull(upscaler.LoadedModelOf("maki-2x-pro:colour", UpscaleEngineKind.OnnxCpu));

        var (decoded, skip) = ImageCodec.DecodeForUpscale(colourResult.Bytes!);
        Assert.Null(skip);
        Assert.Equal((128, 96), (decoded!.Width, decoded.Height));
        Assert.False(UpscalePixels.IsGreyscale(decoded.Pixels));

        // Direct model output without TakeColourFrom must match whole WebP, streamed Vips WebP, and streamed JPEG XL byte for byte.
        var colourSource = Pattern(64, 48, grey: false);
        var rawDirect = upscaler.Run(colourSource, _catalog.Get(UpscaleModelId.Maki2xPro).ForPage(grey: false),
            threads: 2, luma: false, CancellationToken.None);
        Assert.Equal((128, 96, 3), (rawDirect.Width, rawDirect.Height, rawDirect.Bands));
        var expectedWebp = ImageCodec.EncodeUpscaled(rawDirect.Pixels, rawDirect.Width, rawDirect.Height, grey: false, jpegXl: false);
        Assert.Equal(expectedWebp.Bytes, colourResult.Bytes);

        // With server JPEG XL disabled, colour WebP takes the streamed Vips path and must also skip TakeColourFrom.
        var vipsStreamed = false;
        upscaler.VipsStreamStarted = _ => vipsStreamed = true;
        _settings.Set(SettingKeys.UpscalingJpegXl, "false");
        var streamedWebpResult = await upscaler.UpscaleAsync(colourPng, UpscaleModelId.Maki2xPro, UpscaleRun.Default, CancellationToken.None);
        Assert.Equal((UpscaleOutcome.Ready, "webp"), (streamedWebpResult.Outcome, streamedWebpResult.Extension));
        if (VipsStream.IsAvailable)
        {
            Assert.True(vipsStreamed);
        }
        Assert.Equal(expectedWebp.Bytes, streamedWebpResult.Bytes);
        _settings.Set(SettingKeys.UpscalingJpegXl, "true");

        if (JpegXl.IsAvailable)
        {
            var jxlStreamed = false;
            upscaler.StreamStarted = _ => jxlStreamed = true;
            var jxlResult = await upscaler.UpscaleAsync(colourPng, UpscaleModelId.Maki2xPro, new UpscaleRun { JpegXl = () => true }, CancellationToken.None);
            Assert.Equal((UpscaleOutcome.Ready, "jxl"), (jxlResult.Outcome, jxlResult.Extension));
            Assert.True(jxlStreamed);
            var expectedJxl = ImageCodec.EncodeUpscaled(rawDirect.Pixels, rawDirect.Width, rawDirect.Height, grey: false, jpegXl: true);
            Assert.Equal(expectedJxl.Bytes, jxlResult.Bytes);
        }

        // Verify NativeColour differs from TakeColourFrom on this pattern so the byte equality above proves TakeColourFrom was skipped.
        var withTakeColour = (byte[])rawDirect.Pixels.Clone();
        UpscalePixels.TakeColourFrom(withTakeColour, rawDirect.Width, rawDirect.Height, colourSource.Pixels, colourSource.Width, colourSource.Height, threads: 1);
        Assert.NotEqual(rawDirect.Pixels, withTakeColour);

        upscaler.ReleaseModel(UpscaleModelId.Maki2xPro);
        Assert.False(upscaler.IsLoaded(UpscaleModelId.Maki2xPro));
        Assert.Null(upscaler.LoadedModelOf("maki-2x-pro", UpscaleEngineKind.OnnxCpu));
        Assert.Null(upscaler.LoadedModelOf("maki-2x-pro:colour", UpscaleEngineKind.OnnxCpu));
    }

    private sealed class Lease(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}
