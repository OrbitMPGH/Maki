using Maki.Core.Images;

namespace Maki.Core.Tests;

/// <summary>
/// The hashes evanw/thumbhash's own encoder gives for the same pictures. <c>thumbhash.test.ts</c> decodes
/// these strings with the SPA's decoder and checks the colours that come out.
/// </summary>
public class ThumbHashTests
{
    private static Raster Paint(int width, int height, Func<int, int, Rgba> colour)
    {
        var raster = new Raster(width, height, bands: 3);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            raster[x, y] = colour(x, y);
        }

        return raster;
    }

    /// <summary>A wave a picture does not have lands on the middle of two steps, where the last bit of a cosine decides.</summary>
    private static void Same(string expected, string actual)
    {
        var (want, got) = (Convert.FromBase64String(expected), Convert.FromBase64String(actual));
        Assert.Equal(want[..5], got[..5]);
        Assert.Equal(want.Length, got.Length);
        for (var i = 5; i < want.Length; i++)
        {
            Assert.InRange((want[i] >> 4) - (got[i] >> 4), -1, 1);
            Assert.InRange((want[i] & 15) - (got[i] & 15), -1, 1);
        }
    }

    [Fact]
    public void A_gradient_and_a_landscape_give_the_reference_hashes()
    {
        Same("XyYKhRh2d3CIiId4iId4d3B1COeI", ThumbHash.FromRaster(
            Paint(48, 67, (x, y) => new Rgba((byte)(x * 5), (byte)(y * 3), (byte)(255 - x * 4)))));
        Same("nNkJPZhwd3eJiIiHiIh3eHGPB0eI", ThumbHash.FromRaster(
            Paint(60, 40, (x, y) => new Rgba((byte)(x * 4), (byte)(200 - y * 3), (byte)(40 + y * 2)))));
        Same("n/gJ3Qx4eHCIiIioiIhoeIhwhwiH", ThumbHash.FromRaster(
            Paint(48, 72, (_, y) => y < 36 ? new Rgba(30, 70, 200) : new Rgba(230, 200, 20))));
    }

    [Fact]
    public void One_read_gives_the_accent_and_the_blur()
    {
        var bytes = new Raster(60, 84, new Rgba(190, 28, 46), bands: 3).EncodeJpeg(90);

        var (accent, blur) = CoverAccent.Read(bytes);

        Assert.Equal(CoverAccent.FromImage(bytes), accent);
        Assert.InRange(Convert.FromBase64String(blur).Length, 20, 30);
    }
}
