using Maki.Core.Images;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Tests;

/// <summary>
/// <see cref="ImageCodec.LoadForSplit"/> streams the page out of its loader (sequential access) instead
/// of decoding it whole and copying it, and only a page with an orientation tag is loaded for random
/// access. The image it hands the splitter must stay the one the old random-access load made, down to
/// the pieces' bytes, kept here as <see cref="Reference"/>.
/// </summary>
public class SplitLoadTests
{
    private static readonly PageConversionSettings Split =
        new(PageConversionFormat.Webp, PageConversionStop.High, false, SplitHeight: 2500);

    private static Raster Strip(int width, int height) => TallStrips.Strip(width, height, [(2300, 2400), (4700, 4750)]);

    internal static (string Extension, byte[] Bytes) Fixture(string name)
    {
        var strip = Strip(400, 6200);
        switch (name)
        {
            case "jpeg":
                return (".jpg", strip.EncodeJpeg(92));
            case "png":
                return (".png", strip.EncodePng());
            case "webp":
                return (".webp", strip.EncodeWebp(85));
            case "webp-lossless":
                return (".webp", strip.EncodeWebpLossless());
            case "avif":
                {
                    using var image = ImageCodec.FromMemory(strip.Pixels, strip.Width, strip.Height, 3);
                    return (".avif", image.HeifsaveBuffer(q: 60, compression: Enums.ForeignHeifCompression.Av1, effort: 0));
                }
            case "cmyk":
                {
                    using var image = ImageCodec.FromMemory(strip.Pixels, strip.Width, strip.Height, 3);
                    using var srgb = image.Copy(interpretation: Enums.Interpretation.Srgb);
                    using var cmyk = srgb.IccTransform("cmyk", inputProfile: "srgb");
                    return (".jpg", cmyk.JpegsaveBuffer(q: 92));
                }
            case "icc":
                {
                    using var image = ImageCodec.FromMemory(strip.Pixels, strip.Width, strip.Height, 3);
                    using var srgb = image.Copy(interpretation: Enums.Interpretation.Srgb);
                    using var p3 = srgb.IccTransform("p3", inputProfile: "srgb", depth: 8);
                    return (".jpg", p3.JpegsaveBuffer(q: 92));
                }
            case "rotated":
                {
                    // Stored upside down, tagged to be turned upright on load.
                    using var image = ImageCodec.FromMemory(strip.Pixels, strip.Width, strip.Height, 3);
                    using var sideways = image.Rot180();
                    using var tagged = sideways.Mutate(m => m.Set(GValue.GIntType, "orientation", 3));
                    return (".jpg", tagged.JpegsaveBuffer(q: 92));
                }
            default:
                throw new ArgumentOutOfRangeException(nameof(name), name, null);
        }
    }

    public static TheoryData<string> Fixtures => new()
    {
        "jpeg", "png", "webp", "webp-lossless", "avif", "cmyk", "icc", "rotated"
    };

    /// <summary>The load as it was: random access, decoded whole, then copied.</summary>
    private static VipsImage Reference(byte[] source)
    {
        using var loaded = ImageCodec.Load(source, failOn: Enums.FailOn.Error);
        using var rotated = loaded.Autorot();
        using var image = rotated.Interpretation == Enums.Interpretation.Cmyk
            ? rotated.Colourspace(Enums.Interpretation.Srgb)
            : rotated.Copy();
        return image.CopyMemory();
    }

    private static SplitEncoding Own(string name) => name switch
    {
        "png" => SplitEncoding.Png,
        "webp" => SplitEncoding.Webp,
        "webp-lossless" => SplitEncoding.LosslessWebp,
        "avif" => SplitEncoding.Avif,
        _ => SplitEncoding.Jpeg
    };

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void The_split_load_matches_the_random_access_copy_down_to_the_pieces(string name)
    {
        var (_, bytes) = Fixture(name);
        using var expected = Reference(bytes);

        using var actual = ImageCodec.LoadForSplit(bytes);

        Assert.NotNull(actual);
        Assert.Equal((expected.Width, expected.Height, expected.Bands, expected.Interpretation),
            (actual.Width, actual.Height, actual.Bands, actual.Interpretation));
        Assert.Equal(expected.GetFields().Order(), actual.GetFields().Order());
        Assert.Equal(expected.Contains("icc-profile-data") ? (byte[])expected.Get("icc-profile-data") : null,
            actual.Contains("icc-profile-data") ? (byte[])actual.Get("icc-profile-data") : null);
        Assert.Equal(expected.WriteToMemory<byte>(), actual.WriteToMemory<byte>());

        foreach (var encoding in new[] { Own(name), SplitEncoding.Webp })
        {
            using var expectedPiece = expected.Crop(0, 2350, expected.Width, 2400);
            using var actualPiece = actual.Crop(0, 2350, actual.Width, 2400);
            Assert.Equal(ImageCodec.EncodePiece(expectedPiece, encoding, 85, sharpYuv: false),
                ImageCodec.EncodePiece(actualPiece, encoding, 85, sharpYuv: false));
        }
    }

    [Fact]
    public void A_cut_short_jpeg_fails_inside_the_split_load_as_the_random_access_load_did()
    {
        var (extension, bytes) = Fixture("jpeg");
        var cut = bytes[..(bytes.Length * 2 / 3)];
        Assert.NotNull(ImageCodec.TryShape(cut));

        Assert.Throws<VipsException>(() => Reference(cut));
        Assert.Throws<VipsException>(() => ImageCodec.LoadForSplit(cut));
        Assert.Throws<VipsException>(() => TallPageSplitter.Split(cut, extension, Split));
        Assert.Null(TallPageSplitter.Preview(cut, 2500));
    }

    [Fact]
    public void The_fixtures_carry_what_they_are_named_for()
    {
        using (var cmyk = ImageCodec.Load(Fixture("cmyk").Bytes))
        {
            Assert.Equal(Enums.Interpretation.Cmyk, cmyk.Interpretation);
        }

        using (var icc = ImageCodec.Load(Fixture("icc").Bytes))
        {
            Assert.True(icc.Contains("icc-profile-data"));
        }

        using (var rotated = ImageCodec.Load(Fixture("rotated").Bytes))
        {
            Assert.Equal(3, rotated.Get("orientation"));
        }

        var (extension, bytes) = Fixture("rotated");
        Assert.Equal(3, TallPageSplitter.Split(bytes, extension, Split with { SplitOnly = true })!.Count);
    }
}
