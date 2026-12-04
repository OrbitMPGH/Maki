using System.Runtime.InteropServices;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Tests;

public class VipsStreamTests
{
    private static byte[] Pattern(int width, int height, int bands)
    {
        var pixels = new byte[width * height * bands];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var i = (y * width + x) * bands;
            var n = (int)((uint)(x * 73856093 ^ y * 19349663) % 9);
            if (bands == 1)
            {
                pixels[i] = (byte)((x / 3 + y / 7 + n) & 255);
            }
            else
            {
                pixels[i] = (byte)((x / 3 + y / 7 + n) & 255);
                pixels[i + 1] = (byte)(((x ^ y) % 97 < 3 ? 20 : 200) + n);
                pixels[i + 2] = (byte)((y / 5) & 255);
            }
        }

        return pixels;
    }

    private sealed class BufferRows(byte[] pixels, int width, int bands, int failAt = -1, Func<Exception>? failure = null)
        : IVipsRows
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public void CopyRows(int left, int top, int widthPixels, int height, IntPtr dest, int destStride)
        {
            var call = Interlocked.Increment(ref _calls) - 1;
            if (failAt >= 0 && call >= failAt)
            {
                throw failure?.Invoke() ?? new TimeoutException("rows never came");
            }

            var srcStride = width * bands;
            var rowBytes = widthPixels * bands;
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(pixels, (top + y) * srcStride + left * bands, dest + y * destStride, rowBytes);
            }
        }
    }

    [Fact]
    public void Vips_streaming_is_available()
    {
        Assert.True(VipsStream.IsAvailable);
    }

    [Theory]
    [InlineData(64, 48, 3)]
    [InlineData(64, 48, 1)]
    [InlineData(301, 513, 3)]
    [InlineData(301, 513, 1)]
    [InlineData(80, 16400, 3)]
    [InlineData(80, 16400, 1)]
    public void Streamed_jpeg_matches_whole_buffer_encode_byte_for_byte(int width, int height, int bands)
    {
        var pixels = Pattern(width, height, bands);
        var expected = bands == 1
            ? ImageCodec.EncodeUpscaledGrey(pixels, width, height)
            : ImageCodec.EncodeUpscaled(pixels, width, height, grey: false, jpegXl: false);
        byte[] expectedJpeg;
        if (expected.Extension == "jpg")
        {
            expectedJpeg = expected.Bytes;
        }
        else
        {
            using var raw = VipsImage.NewFromMemory(pixels, width, height, bands, Enums.BandFormat.Uchar);
            using var img = raw.Copy(interpretation: bands == 1 ? Enums.Interpretation.Bw : Enums.Interpretation.Srgb);
            expectedJpeg = img.JpegsaveBuffer(q: 90, subsampleMode: Enums.ForeignSubsample.On, keep: Enums.ForeignKeep.None);
        }

        var rows = new BufferRows(pixels, width, bands);
        var streamed = VipsStream.EncodeJpeg(rows, width, height, bands, 90);

        Assert.Equal(expectedJpeg, streamed);
        Assert.True(rows.Calls > 0);
    }

    [Theory]
    [InlineData(64, 48, 3)]
    [InlineData(64, 48, 1)]
    [InlineData(301, 513, 3)]
    [InlineData(301, 513, 1)]
    [InlineData(400, 2200, 3)]
    public void Streamed_webp_matches_whole_buffer_encode_byte_for_byte(int width, int height, int bands)
    {
        var pixels = Pattern(width, height, bands);
        var expected = bands == 1
            ? ImageCodec.EncodeUpscaledGrey(pixels, width, height)
            : ImageCodec.EncodeUpscaled(pixels, width, height, grey: false, jpegXl: false);

        var rows = new BufferRows(pixels, width, bands);
        var streamed = ImageCodec.EncodeUpscaledStream(rows, width, height, bands);

        Assert.Equal(expected.Extension, streamed.Extension);
        Assert.Equal(expected.Bytes, streamed.Bytes);
        Assert.True(rows.Calls > 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_exception_in_the_generate_callback_aborts_cleanly_and_propagates(bool jpeg)
    {
        var pixels = Pattern(200, 600, 3);
        var rows = new BufferRows(pixels, 200, 3, failAt: 1, failure: () => new OperationCanceledException("stopped"));

        Assert.Throws<OperationCanceledException>(() => jpeg
            ? VipsStream.EncodeJpeg(rows, 200, 600, 3, 90)
            : VipsStream.EncodeWebp(rows, 200, 600, 3, 88, 2));
    }

    [Fact]
    public void Out_of_memory_in_generate_callback_propagates_without_crashing()
    {
        var pixels = Pattern(200, 600, 3);
        var rows = new BufferRows(pixels, 200, 3, failAt: 2, failure: () => new OutOfMemoryException("chunk"));

        Assert.Throws<OutOfMemoryException>(() => VipsStream.EncodeJpeg(rows, 200, 600, 3, 90));
    }

    [Fact]
    public void DecodeForUpscaleNative_matches_DecodeForUpscale_across_formats_and_exif_rotation()
    {
        var colour = new Raster(120, 180, bands: 3);
        for (var y = 0; y < colour.Height; y++)
        for (var x = 0; x < colour.Width; x++)
        {
            colour[x, y] = new Rgba((byte)(x * 2 % 256), (byte)(y % 256), (byte)((x + y) % 256));
        }

        byte[] orientedJpeg;
        using (var raw = VipsImage.NewFromMemory(colour.Pixels, colour.Width, colour.Height, 3, Enums.BandFormat.Uchar))
        using (var srgb = raw.Copy(interpretation: Enums.Interpretation.Srgb))
        using (var oriented = srgb.Mutate(m => m.Set(GValue.GIntType, "orientation", 6)))
        {
            orientedJpeg = oriented.JpegsaveBuffer(q: 90);
        }

        byte[] greyJpeg;
        using (var raw = VipsImage.NewFromMemory(UpscalePixels.ToSingleBand(colour.Pixels), colour.Width, colour.Height, 1, Enums.BandFormat.Uchar))
        using (var bw = raw.Copy(interpretation: Enums.Interpretation.Bw))
        {
            greyJpeg = bw.JpegsaveBuffer(q: 90, keep: Enums.ForeignKeep.None);
        }

        var rgba = new Raster(64, 48, new Rgba(100, 150, 200, 128), bands: 4);

        byte[][] samples =
        [
            colour.EncodeJpeg(90),
            colour.EncodePng(1),
            colour.EncodeWebp(88),
            orientedJpeg,
            greyJpeg,
            rgba.EncodePng(1),
        ];

        foreach (var sample in samples)
        foreach (var preserveGrey in new[] { false, true })
        {
            var (managed, managedSkip) = ImageCodec.DecodeForUpscale(sample, preserveGrey);
            var (native, nativeSkip) = ImageCodec.DecodeForUpscaleNative(sample, preserveGrey);
            using (native)
            {
                Assert.Null(managedSkip);
                Assert.Null(nativeSkip);
                Assert.NotNull(managed);
                Assert.NotNull(native);
                Assert.Equal((managed.Width, managed.Height, managed.Bands), (native.Width, native.Height, native.Bands));
                Assert.True(managed.Pixels.AsSpan().SequenceEqual(native.Span));
            }
        }

        // Oriented JPEG must actually be rotated (180x120 instead of 120x180).
        var (rotNative, _) = ImageCodec.DecodeForUpscaleNative(orientedJpeg);
        using (rotNative)
        {
            Assert.Equal((180, 120, 3), (rotNative!.Width, rotNative.Height, rotNative.Bands));
        }

        Assert.Equal((null, UpscaleReasons.Unreadable), ImageCodec.DecodeForUpscaleNative("not an image"u8.ToArray()));
    }

    [JpegXlFact]
    public void DecodeForUpscaleNative_matches_DecodeForUpscale_for_jpeg_xl()
    {
        var rgb = Pattern(90, 110, 3);
        var grey = Pattern(90, 110, 1);
        byte[][] jxls =
        [
            JpegXl.Encode(rgb, 90, 110, 3, 1.5f, 3),
            JpegXl.Encode(grey, 90, 110, 1, 1.5f, 3),
        ];

        foreach (var jxl in jxls)
        foreach (var preserveGrey in new[] { false, true })
        {
            var (managed, _) = ImageCodec.DecodeForUpscale(jxl, preserveGrey);
            var (native, _) = ImageCodec.DecodeForUpscaleNative(jxl, preserveGrey);
            using (native)
            {
                Assert.NotNull(managed);
                Assert.NotNull(native);
                Assert.Equal((managed.Width, managed.Height, managed.Bands), (native.Width, native.Height, native.Bands));
                Assert.True(managed.Pixels.AsSpan().SequenceEqual(native.Span));
            }
        }
    }

    [Fact]
    public void UpscaleColourRows_over_native_raster_matches_whole_page_pass()
    {
        var png = new Raster(64, 96, new Rgba(120, 80, 200), bands: 3);
        for (var y = 0; y < png.Height; y++)
        for (var x = 0; x < png.Width; x++)
        {
            png[x, y] = new Rgba((byte)((x * 5 + y) % 256), (byte)((x + y * 3) % 256), (byte)((x * y) % 256));
        }

        var encoded = png.EncodePng(1);
        var (managed, _) = ImageCodec.DecodeForUpscale(encoded);
        var (native, _) = ImageCodec.DecodeForUpscaleNative(encoded);
        using (native)
        {
            var width = managed!.Width * 2;
            var height = managed.Height * 2;
            var expected = Pattern(width, height, 3);
            var actual = (byte[])expected.Clone();

            UpscalePixels.TakeColourFrom(expected, width, height, managed.Pixels, managed.Width, managed.Height, 2);
            using var colour = new UpscaleColourRows(native!, 2);
            UpscaleColourRows.OutputRow row = y => actual.AsSpan(y * width * 3, width * 3);
            for (var c = 0; c < height;)
            {
                var end = Math.Min(height, c + 64);
                colour.AddGuide(colour.RowsNeededFor(end), row);
                colour.Colour(c, end, row, 2);
                c = end;
            }

            Assert.Equal(expected, actual);
        }
    }
}
