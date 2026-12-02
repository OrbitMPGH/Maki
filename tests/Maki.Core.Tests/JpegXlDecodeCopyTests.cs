using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Tests;

/// <summary>
/// <see cref="ImageCodec.DecodeForUpscale"/> and <see cref="ImageCodec.LoadForSplit"/> hand back a JPEG XL
/// page without copying libjxl's raster again. The pixels must match the libvips pipeline they skip,
/// kept here as the reference.
/// </summary>
public class JpegXlDecodeCopyTests
{
    private static byte[] Jxl(int width, int height, int bands, int seed)
    {
        var random = new Random(seed);
        var pixels = new byte[width * height * bands];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        for (var b = 0; b < bands; b++)
        {
            pixels[(y * width + x) * bands + b] = (byte)((x * (b + 1) + y * 3 + random.Next(24)) & 0xFF);
        }

        return JpegXl.Encode(pixels, width, height, bands, 1f, 3);
    }

    private static (byte[] Pixels, int Width, int Height, int Bands) ReferenceUpscale(byte[] source, bool preserveGrey)
    {
        using var loaded = ImageCodec.Load(source, failOn: Enums.FailOn.Error);
        using var rotated = loaded.Autorot();
        using var flat = rotated.HasAlpha() ? rotated.Flatten(background: [255, 255, 255]) : rotated.Copy();
        using var converted = Raster.ToSrgb(flat);
        using var srgb = flat.Bands == 1 && converted.Bands > 1 ? converted.ExtractBand(1) : converted.Copy();
        if (preserveGrey && srgb.Bands == 1)
        {
            using var greyBytes = srgb.Format == Enums.BandFormat.Uchar ? srgb.Copy() : srgb.Cast(Enums.BandFormat.Uchar);
            return (greyBytes.WriteToMemory<byte>(), greyBytes.Width, greyBytes.Height, 1);
        }

        using var rgb = srgb.Bands switch
        {
            1 => srgb.Bandjoin(srgb, srgb),
            3 => srgb.Copy(),
            _ => srgb.ExtractBand(0, n: 3)
        };
        using var bytes = rgb.Format == Enums.BandFormat.Uchar ? rgb.Copy() : rgb.Cast(Enums.BandFormat.Uchar);
        return (bytes.WriteToMemory<byte>(), bytes.Width, bytes.Height, 3);
    }

    private static VipsImage ReferenceSplit(byte[] source)
    {
        using var loaded = ImageCodec.Load(source, failOn: Enums.FailOn.Error);
        using var rotated = loaded.Autorot();
        using var image = rotated.Interpretation == Enums.Interpretation.Cmyk
            ? rotated.Colourspace(Enums.Interpretation.Srgb)
            : rotated.Copy();
        return image.CopyMemory();
    }

    [JpegXlFact]
    public void An_upscale_decode_matches_the_libvips_pipeline_for_colour_and_grey()
    {
        foreach (var (bands, preserveGrey) in new[] { (3, false), (3, true), (1, true), (1, false) })
        {
            var jxl = Jxl(301, 517, bands, bands);
            var expected = ReferenceUpscale(jxl, preserveGrey);

            var (raster, skip) = ImageCodec.DecodeForUpscale(jxl, preserveGrey);

            Assert.Null(skip);
            Assert.Equal((expected.Width, expected.Height, expected.Bands), (raster!.Width, raster.Height, raster.Bands));
            Assert.Equal(expected.Pixels, raster.Pixels);
        }
    }

    [JpegXlFact]
    public void A_split_load_matches_the_copied_image_for_colour_and_grey()
    {
        foreach (var bands in new[] { 3, 1 })
        {
            var jxl = Jxl(240, 1900, bands, 10 + bands);
            using var expected = ReferenceSplit(jxl);

            using var actual = ImageCodec.LoadForSplit(jxl);

            Assert.NotNull(actual);
            Assert.Equal((expected.Width, expected.Height, expected.Bands, expected.Interpretation),
                (actual.Width, actual.Height, actual.Bands, actual.Interpretation));
            Assert.Equal(expected.WriteToMemory<byte>(), actual.WriteToMemory<byte>());
            using var piece = actual.Crop(0, 1000, 240, 400);
            using var expectedPiece = expected.Crop(0, 1000, 240, 400);
            Assert.Equal(expectedPiece.WriteToMemory<byte>(), piece.WriteToMemory<byte>());
        }
    }

    [JpegXlFact]
    public void A_broken_jpeg_xl_page_is_still_unreadable()
    {
        var jxl = Jxl(200, 300, 3, 1);
        var cut = jxl[..(jxl.Length / 2)];

        Assert.Equal((null, UpscaleReasons.Unreadable), ImageCodec.DecodeForUpscale(cut));
        Assert.Throws<VipsException>(() => ImageCodec.LoadForSplit(cut));
    }
}
