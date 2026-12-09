using Maki.Api.Services.Upscaling;
using Maki.Core.Images.Upscaling;

namespace Maki.Api.Tests.Upscaling;

public class FlatTileTests
{
    [Fact]
    public void Flat_value_and_all_snap_match_per_pixel_reference_on_edge_and_interior_tiles()
    {
        var catalog = new UpscaleModelCatalog();
        var maki = catalog.Get(UpscaleModelId.Maki2x);
        var span = catalog.Get(UpscaleModelId.SpanS);
        var rng = new Random(1337);

        foreach (var (w, h) in new[] { (1, 1), (3, 5), (20, 17), (100, 100), (205, 199) })
        foreach (var bands in new[] { 1, 3 })
        {
            var tiles = UpscaleTiling.Plan(w, h, multiple: 4, tile: UpscaleTiling.TileSize, square: false);
            foreach (var info in new[] { maki, span })
            {
                // Case 1: completely flat black, mid-grey, white.
                foreach (byte fill in new byte[] { 0, 128, 255 })
                {
                    var raster = TileConformanceTests.Page(w, h, bands);
                    var pixels = raster.Pixels;
                    Array.Fill(pixels, fill);
                    var src = new UpscaleSource(raster);
                    foreach (var tile in tiles)
                    {
                        Assert.Equal(RefFlatValue(src, info, tile), OnnxPageUpscaler.FlatValue(src, info, tile));
                        Assert.Equal(RefAllSnap(src, info, tile), OnnxPageUpscaler.AllSnap(src, info, tile));
                    }

                    // Case 2: single perturbed pixel at corners, borders, and random interior positions.
                    var probes = new (int X, int Y)[] { (0, 0), (w - 1, 0), (0, h - 1), (w - 1, h - 1), (w / 2, h / 2), (rng.Next(w), rng.Next(h)) };
                    foreach (var (px, py) in probes)
                    {
                        var offset = py * w * bands + px * bands;
                        pixels[offset] = (byte)(fill ^ 1);
                        foreach (var tile in tiles)
                        {
                            Assert.Equal(RefFlatValue(src, info, tile), OnnxPageUpscaler.FlatValue(src, info, tile));
                            Assert.Equal(RefAllSnap(src, info, tile), OnnxPageUpscaler.AllSnap(src, info, tile));
                        }

                        pixels[offset] = fill;
                    }
                }
            }
        }
    }

    private static byte? RefFlatValue(UpscaleSource source, UpscaleModelInfo info, UpscaleTile tile)
    {
        var pixels = source.Pixels;
        var bands = source.Bands;
        var stride = source.Stride;
        var first = tile.SourceY(0, source.Height) * stride + tile.SourceX(0, source.Width) * bands;
        var value = pixels[first];
        if (info.Id != UpscaleModelId.SpanS && value is not (0 or 255))
        {
            return null;
        }

        for (var y = 0; y < tile.ContextHeight; y++)
        {
            var row = tile.SourceY(y, source.Height) * stride;
            for (var x = 0; x < tile.ContextWidth; x++)
            {
                var p = row + tile.SourceX(x, source.Width) * bands;
                for (var c = 0; c < bands; c++)
                {
                    if (pixels[p + c] != value)
                    {
                        return null;
                    }
                }
            }
        }

        return value;
    }

    private static byte? RefAllSnap(UpscaleSource source, UpscaleModelInfo info, UpscaleTile tile)
    {
        var pixels = source.Pixels;
        var bands = source.Bands;
        var stride = source.Stride;
        var first = tile.Y * stride + tile.X * bands;
        var value = pixels[first];
        if (info.Id != UpscaleModelId.SpanS && value is not (0 or 255))
        {
            return null;
        }

        for (var y = tile.Y; y < tile.Y + tile.Height; y++)
        for (var x = tile.X; x < tile.X + tile.Width; x++)
        {
            var y0 = Math.Max(0, y - 1);
            var y1 = Math.Min(source.Height - 1, y + 1);
            var x0 = Math.Max(0, x - 1);
            var x1 = Math.Min(source.Width - 1, x + 1);
            for (var ny = y0; ny <= y1; ny++)
            for (var nx = x0; nx <= x1; nx++)
            {
                var p = ny * stride + nx * bands;
                for (var c = 0; c < bands; c++)
                {
                    if (pixels[p + c] != value)
                    {
                        return null;
                    }
                }
            }
        }

        return value;
    }
}
