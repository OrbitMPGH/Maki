using NetVips; using VipsImage = NetVips.Image;
namespace Maki.Core.Tests;
public sealed class NativeRasterTests {
    [Fact] public void FromVips_and_Rows_return_exact_zero_copy_slices() {
        const int width = 17;
        const int height = 11;
        const int bands = 3;
        var source = new byte[width * height * bands];
        for (var i = 0; i < source.Length; i++) { source[i] = (byte)((i * 37 + 13) & 0xFF); }
        using var vips = VipsImage.NewFromMemory(source, width, height, bands, Enums.BandFormat.Uchar);
        using var raster = NativeRaster.FromVips(vips);
        Equal(width, raster.Width);
        Equal(height, raster.Height);
        Equal(bands, raster.Bands);
        Equal(source, raster.Span.ToArray());
        var middle = raster.Rows(3, 5);
        Equal(5 * width * bands, middle.Length);
        Equal(source.AsSpan(3 * width * bands, 5 * width * bands).ToArray(), middle.ToArray());
        var emptyAtEnd = raster.Rows(height, 0);
        True(emptyAtEnd.IsEmpty);
    }
    [Fact] public void Rows_validates_bounds_and_disposal() {
        var pixels = new byte[4 * 6 * 3];
        using var vips = VipsImage.NewFromMemory(pixels, 4, 6, 3, Enums.BandFormat.Uchar);
        var raster = NativeRaster.FromVips(vips);
        Throws<ArgumentOutOfRangeException>(() => raster.Rows(-1, 1));
        Throws<ArgumentOutOfRangeException>(() => raster.Rows(0, -1));
        Throws<ArgumentOutOfRangeException>(() => raster.Rows(5, 2));
        Throws<ArgumentOutOfRangeException>(() => raster.Rows(7, 0));
        raster.Dispose();
        Throws<ObjectDisposedException>(() => raster.Rows(0, 1));
    }
    [Fact] public void FromVips_rejects_non_uchar_images() { var pixels = new byte[4 * 4 * 3]; using var u8 = VipsImage.NewFromMemory(pixels, 4, 4, 3, Enums.BandFormat.Uchar); using var u16 = u8.Cast(Enums.BandFormat.Ushort); Throws<ArgumentException>(() => NativeRaster.FromVips(u16)); }
}
